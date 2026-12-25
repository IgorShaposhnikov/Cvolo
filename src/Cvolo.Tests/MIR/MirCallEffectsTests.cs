using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;
using Cvolo.Tests.Ownership;

namespace Cvolo.Tests.MIR;

public sealed class MirCallEffectsTests : CompilerTestBase
{
	/// <summary>
	/// Independent lowering is reused only for the exact frozen HIR
	/// publication in its own cache. A record copy with the same revision
	/// is not the same proof subject, and failed lowering stays failed.
	/// </summary>
	[Fact]
	public void IndependentCandidateLoweringUsesExactBodyIdentity()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration)).Body;
		var cache = context.EffectCandidateLowering;
		var first = Assert.IsType<MirLoweredBody>(cache.Lower(body));
		Assert.Same(first, cache.Lower(body));

		var copy = body with { };
		var second = Assert.IsType<MirLoweredBody>(cache.Lower(copy));
		Assert.NotSame(first.Body.Revision, second.Body.Revision);
		Assert.Same(body.Revision, second.Body.SourceRevision);

		var invalid = body with { Operations = [] };
		var rejected = Assert.IsType<MirUnavailableBody>(cache.Lower(invalid));
		Assert.Same(rejected, cache.Lower(invalid));
		Assert.Same(first, cache.Lower(body));

		var independent = Assert.IsType<MirLoweredBody>(new IndependentMirLoweringCache().Lower(body));
		Assert.NotSame(first.Body.Revision, independent.Body.Revision);
	}

	/// <summary>
	/// Nested tagged values can establish detached storage only if
	/// every constituent is independently copyable and non-borrowing.
	/// The existing callable transport domain remains unchanged.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	[InlineData(5)]
	public void DetachedStorageRejectsInvalidNestedPayload(int mutation)
	{
		var (_, context) = AnalyzeProject("Memory/NestedDetachedSnapshotHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Observe");
		var body = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration)).Body;
		var type = body.Signature.ReturnType;
		var shapes = body.StorageShapes;
		var option = Assert.IsType<HirOptionShape>(shapes[type]);
		var outer = Assert.IsType<HirStructShape>(shapes[option.Payload]);
		var field = Assert.Single(outer.Fields);
		var inner = Assert.IsType<HirStructShape>(shapes[field.Type]);
		Assert.True(HirCopyableCallValue.SupportsDetachedStorage(type, shapes));
		Assert.False(HirCopyableCallValue.Supports(type, shapes));
		Assert.True(MirCallEffects.IsDetachedResult(type, shapes));
		Assert.True(outer.SupportsHeapFormation(shapes));

		var invalid = mutation switch
		{
			0 => shapes.Remove(inner.Type),
			1 => shapes.SetItem(inner.Type, inner with { Destructor = body.Signature.Callable }),
			2 => shapes.SetItem(inner.Type, inner with { Fields = [new HirStorageField("cycle", outer.Type)] }),
			3 => shapes.SetItem(type, option with { IsNpo = true }),
			4 => shapes.SetItem(inner.Type, inner with { Fields = [new HirStorageField("opaque", Cvolo.Analysis.Symbols.Base.TypeSymbol.String.Identity)] }),
			5 => shapes.SetItem(inner.Type, inner with { Type = outer.Type }),
			_ => throw new ArgumentOutOfRangeException(nameof(mutation))
		};

		Assert.False(HirCopyableCallValue.SupportsDetachedStorage(type, invalid));
		Assert.False(MirCallEffects.IsDetachedResult(type, invalid));
		if (mutation != 3)
			Assert.False(outer.SupportsHeapFormation(invalid));
	}

	/// <summary>
	/// A proved scalar source call preserves caller facts, including
	/// transitive calls and recursion. Opaque leaves remain barriers.
	/// The same transfer without the body evidence is conservative.
	/// </summary>
	[Fact]
	public void VerifiedCallClosurePreservesOnlyProvedFacts()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declarations = context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name is
			"Leaf" or "Relay" or "Recurse" or "ExternalEffect" or "RelayEffect" or "Calculate").ToArray();
		Assert.Equal(6, declarations.Length);
		var effects = MirCallEffects.Analyze(context, declarations);
		var missingLeaf = MirCallEffects.Analyze(context, declarations.Where(declaration => declaration.Name != "Leaf"));
		var graph = Lower(context, "Calculate");
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		var local = Assert.Single(graph.Locals).Id;
		var initial = MirArrayStateFlow.Snapshot.Empty;
		initial = initial with
		{
			Locals = initial.Locals.Add(local, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(local)
		};
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var proved = new MirArrayStateFlow(graph, scopes, effects: effects);
		var opaque = new MirArrayStateFlow(graph, scopes);
		var targets = new[] { "Relay", "Recurse", "RelayEffect" }
			.ToDictionary(name => Lower(context, name).Signature.Callable, name => name);
		var observed = new HashSet<string>();

		foreach (var block in graph.Blocks)
		{
			foreach (var call in block.Instructions.OfType<MirInvoke>())
			{
				var name = targets[call.Selection.Signature.Callable];
				observed.Add(name);
				var preserves = name is "Relay" or "Recurse";
				Assert.Equal(preserves, effects.PreservesLocalFacts(graph, call));
				Assert.Equal(name == "Recurse", missingLeaf.PreservesLocalFacts(graph, call));
				var ordinal = block.Instructions.IndexOf(call);
				var state = initial;
				Assert.True(proved.Apply(block, ordinal, [], ref state, true));
				Assert.Equal(preserves ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown, state.Locals[local].At(0));
				state = initial;
				Assert.True(opaque.Apply(block, ordinal, [], ref state, true));
				Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[local].At(0));
			}
		}

		Assert.True(observed.SetEquals(new[] { "Relay", "Recurse", "RelayEffect" }));
	}

	/// <summary>
	/// The lowering consumer uses one publication-local evidence set for
	/// symbolic and elaborated verification. Independently generated
	/// graphs cannot turn a signature match into an implementation proof.
	/// </summary>
	[Theory]
	[InlineData("DefiniteAssignment/BoundCallEffects.cvl")]
	[InlineData("TryCatch/BoundResultCallEffects.cvl")]
	[InlineData("OwnershipMovePaths/BoundLocalDestructorEffects.cvl")]
	public void LoweringRechecksElaboratedGraphWithActualEvidence(string fixture)
	{
		var (_, context) = AnalyzeProject(fixture);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		Assert.True(effects.AppliesTo(input.Body));
		Assert.False(effects.AppliesTo(input.Body with { }));

		var independent = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.Same(input.Body.Revision, graph.SourceRevision);
		Assert.NotSame(independent.Revision, graph.Revision);
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		Assert.True(MirStructuralVerifier.IsValid(independent));
		Assert.Equal(independent.ExitCleanup.Count, graph.ExitCleanup.Count);

		var (_, otherContext) = AnalyzeProject(fixture);
		var otherDeclaration = Assert.Single(otherContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var other = Assert.IsType<HirConcreteBody>(otherContext.GetHirBodyResult(otherDeclaration));
		Assert.False(effects.AppliesTo(other.Body));
		var conservative = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(other, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(conservative));
		Assert.All(conservative.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			call => Assert.Null(effects.WrittenParameters(conservative, call)));
	}

	/// <summary>
	/// A verified callback consumes its actual formation and exact source
	/// body evidence. Unknown or exposed descriptor storage remains opaque.
	/// The same target proof participates in the direct-call closure.
	/// </summary>
	[Theory]
	[InlineData("BoundDelegateCalls", "InvokeKnown", true)]
	[InlineData("BoundDelegateCalls", "Apply", false)]
	[InlineData("BoundMethodHir", "FromLocal", true)]
	[InlineData("BoundMethodHir", "FromReference", true)]
	[InlineData("BoundLambdaBodies", "NoCapture", true)]
	[InlineData("BoundLambdaBodies", "Snapshot", true)]
	[InlineData("BoundLambdaBodies", "MovedScalar", true)]
	[InlineData("BoundLambdaBodies", "Borrowed", true)]
	[InlineData("BoundLambdaBodies", "BlockBody", true)]
	public void CallbackEffectsRequireActualFormation(string fixture, string name, bool preserves)
	{
		var (_, context) = AnalyzeProject($"Delegates/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var graph = Lower(context, name);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDelegateInvoke>().Any());
		var callback = Assert.Single(block.Instructions.OfType<MirDelegateInvoke>());
		var read = Assert.IsType<MirRead>(graph.Blocks[callback.Callable.Block.Ordinal].Instructions[callback.Callable.Ordinal]);
		var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]).Local;
		var origins = MirReferenceOrigins.Empty;
		for (var ordinal = 0; ordinal < block.Instructions.IndexOf(callback); ordinal++)
		{
			origins = origins.Apply(graph, block, ordinal);
		}

		Assert.Equal(preserves, effects.PreservesLocalFacts(graph, callback, origins));
		Assert.False(effects.PreservesLocalFacts(graph, callback, origins with { ExposedStorage = ImmutableHashSet.Create(slot) }));
		var missingEvidence = MirCallEffects.Analyze(context, []);
		Assert.False(missingEvidence.PreservesLocalFacts(graph, callback, origins));

		var state = MirArrayStateFlow.Snapshot.Empty;
		state = state with
		{
			Locals = state.Locals.Add(slot, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(slot),
			Origins = origins
		};
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(callback), [], ref state, true));
		Assert.Equal(preserves ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown, state.Locals[slot].At(0));
	}

	/// <summary>
	/// Non-retention is narrower than preserving local facts. Captured
	/// snapshots and exact readonly receivers can prove it; a borrowed
	/// closure or incomplete receiver cannot reuse that proof.
	/// </summary>
	[Theory]
	[InlineData("BoundLambdaBodies", "NoCapture", true)]
	[InlineData("BoundLambdaBodies", "Snapshot", true)]
	[InlineData("BoundLambdaBodies", "MovedScalar", true)]
	[InlineData("BoundLambdaBodies", "Borrowed", false)]
	[InlineData("BoundMethodHir", "FromLocal", true)]
	[InlineData("BoundMethodHir", "FromReference", false)]
	public void CallbackBackingEffectsRequireExactRetentionEvidence(string fixture, string name, bool preserves)
	{
		var (_, context) = AnalyzeProject($"Delegates/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var graph = Lower(context, name);
		var effects = MirCallEffects.Analyze(context);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDelegateInvoke>().Any());
		var callback = Assert.Single(block.Instructions.OfType<MirDelegateInvoke>());
		var read = Assert.IsType<MirRead>(graph.Blocks[callback.Callable.Block.Ordinal].Instructions[callback.Callable.Ordinal]);
		var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]).Local;
		var origins = MirReferenceOrigins.Empty;
		for (var ordinal = 0; ordinal < block.Instructions.IndexOf(callback); ordinal++)
		{
			origins = origins.Apply(graph, block, ordinal);
		}

		Assert.Equal(preserves, effects.ProvesBackingPreservingCall(graph, callback, origins));
		Assert.False(effects.ProvesBackingPreservingCall(graph, callback, origins with { ExposedStorage = origins.ExposedStorage.Add(slot) }));
		Assert.False(MirCallEffects.Analyze(context, []).ProvesBackingPreservingCall(graph, callback, origins));

		if (name == "FromLocal")
		{
			var retained = origins.Values[callback.Callable];
			var expired = origins with { Values = origins.Values.SetItem(callback.Callable, retained with { MayBeExpired = true }) };
			Assert.False(effects.ProvesBackingPreservingCall(graph, callback, expired));
			var incomplete = origins with { Values = origins.Values.SetItem(callback.Callable, retained with { HasCompleteBackingOrigins = false }) };
			Assert.False(effects.ProvesBackingPreservingCall(graph, callback, incomplete));
			var unrelated = origins with { Values = origins.Values.SetItem(callback.Callable, MirOriginFact.Independent) };
			Assert.False(effects.ProvesBackingPreservingCall(graph, callback, unrelated));
		}
	}

	/// <summary>
	/// Read-only capture effects use the evaluated callable's complete
	/// retention fact, not the source variable or a new stack generation.
	/// </summary>
	[Fact]
	public void BorrowedCallbackRejectsIncompleteOrExpiredCaptureEvidence()
	{
		var (_, context) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var graph = Lower(context, "Borrowed");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDelegateInvoke>().Any());
		var callback = Assert.Single(block.Instructions.OfType<MirDelegateInvoke>());
		var origins = MirReferenceOrigins.Empty;
		for (var ordinal = 0; ordinal < block.Instructions.IndexOf(callback); ordinal++)
		{
			origins = origins.Apply(graph, block, ordinal);
		}

		var retained = origins.Values[callback.Callable];
		var root = Assert.Single(retained.Roots);
		Assert.True(retained.IsComplete);
		Assert.False(retained.MayBeExpired);
		Assert.True(effects.PreservesLocalFacts(graph, callback, origins));

		var incomplete = origins with { Values = origins.Values.SetItem(callback.Callable, retained with { IsComplete = false }) };
		Assert.False(effects.PreservesLocalFacts(graph, callback, incomplete));
		var missing = origins with { Values = origins.Values.Remove(callback.Callable) };
		Assert.False(effects.PreservesLocalFacts(graph, callback, missing));
		var unrelated = origins with { Values = origins.Values.SetItem(callback.Callable, MirOriginFact.Independent) };
		Assert.False(effects.PreservesLocalFacts(graph, callback, unrelated));
		var ended = ImmutableHashSet.Create(root);
		var expired = origins.EndStorage(ended, ended);
		Assert.True(expired.Values[callback.Callable].MayBeExpired);
		Assert.False(effects.PreservesLocalFacts(graph, callback, expired));
	}

	/// <summary>
	/// Known free-function callback effects compose through ordinary
	/// callers, but missing target bodies invalidate the closed subset.
	/// </summary>
	[Fact]
	public void ClosedCallbackParticipatesInDirectCallClosure()
	{
		var (_, context) = AnalyzeProject("Delegates/BoundDelegateCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var graph = Lower(context, "RelayKnown");
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		var effects = MirCallEffects.Analyze(context);
		Assert.True(effects.PreservesLocalFacts(graph, call));
		var missing = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Increment"));
		Assert.False(missing.PreservesLocalFacts(graph, call));
	}

	/// <summary>
	/// Architecture boundary regression: a source-shaped imported unit
	/// cannot supply a local implementation proof even if its HIR exists.
	/// The artifact fingerprint identifies bytes, not effect authority.
	/// </summary>
	[Fact]
	public void ImportedImplementationDoesNotSupplyLocalEffects()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundArtifactEffects");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var graph = Lower(context, "Calculate");
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.True(MirCallEffects.Analyze(context).PreservesLocalFacts(graph, call));

		var producer = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "ArtifactLeaf").Value.DeclaringUnit!;
		context.RegisterPackageUnit(producer.Context, "Effect.Producer", "1.0.0", "artifact-fingerprint");
		context.ExternalPackageUnits.Add(producer);
		Assert.False(MirCallEffects.Analyze(context).PreservesLocalFacts(graph, call));
	}

	/// <summary>
	/// Package producer binding may see the exact SDK source without
	/// compiling its definition. Such a body cannot supply an effect
	/// summary even before the external emission schedule is created.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DeferredSdkSourceDoesNotSupplyLocalEffects(bool deferred)
	{
		var binder = new Binder();
		var parser = new AntlrSyntaxParser();
		var sdkFile = new CompilationContext("int Leaf(int value) { return value + 1; }", "sdk.cvl") { Origin = SourceOrigin.SystemSdk };
		var file = new CompilationContext("int Calculate(int value) { return Leaf(value); }", "project.cvl");
		var sdk = Assert.IsType<CompilationUnitSyntax>(parser.Parse(sdkFile));
		var project = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(sdk, sdkFile);
		binder.Context.FileContexts.Add(project, file);
		var definitions = new HashSet<CompilationUnitSyntax> { project };
		var units = binder.PrepareExecutableSources([sdk, project], parser, false, definitions);
		if (deferred)
			binder.ConfigurePackageDefinitionScope(units, definitions);

		binder.BindAndValidateImports(units);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		Assert.Empty(binder.Context.ExternalPackageUnits);
		var graph = Lower(binder.Context, "Calculate");
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		var effects = MirCallEffects.Analyze(binder.Context);
		Assert.Equal(!deferred, effects.PreservesLocalFacts(graph, call));
		Assert.Throws<InvalidOperationException>(() => binder.ConfigurePackageDefinitionScope(units, definitions));

		var source = Assert.Single(binder.Context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Leaf").Value.DeclaringUnit!;
		Assert.Equal(deferred, binder.Context.IsDeferredImplementation(source));
	}

	/// <summary>
	/// Effect subjects must be part of the actual admitted closure, not
	/// simply a selected symbol with the same name and transport.
	/// </summary>
	[Fact]
	public void EffectClosureRejectsMissingOrReplacedImplementation()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundArtifactEffects");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var caller = Lower(context, "Calculate");
		var leaf = Lower(context, "ArtifactLeaf");
		var identity = leaf.Signature.Callable;
		var definitions = new Dictionary<Cvolo.Analysis.Symbols.Base.TypeIdentity, MirBody>
		{
			[caller.Signature.Callable] = caller,
			[identity] = leaf
		};

		Assert.True(effects.MatchesImplementationClosure([caller.Signature.Callable], definitions));
		definitions.Remove(identity);
		Assert.False(effects.MatchesImplementationClosure([caller.Signature.Callable], definitions));
		definitions.Add(identity, leaf with { SourceRevision = new HirBodyRevision() });
		Assert.False(effects.MatchesImplementationClosure([caller.Signature.Callable], definitions));
	}

	/// <summary>
	/// Equal source spelling in another binding universe cannot reuse
	/// the earlier body's effect evidence.
	/// </summary>
	[Fact]
	public void EffectEvidenceDoesNotCrossBindingUniverses()
	{
		var (_, first) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		var (_, second) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		var effects = MirCallEffects.Analyze(first, first.DeclaredFunctionSymbols.Keys);
		var graph = Lower(second, "Calculate");
		Assert.All(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			call => Assert.False(effects.PreservesLocalFacts(graph, call)));
	}

	/// <summary>
	/// The transitive summary follows the selected argument ordinal.
	/// Complete origins preserve unrelated facts; incomplete origins
	/// invalidate all possible exposed targets.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void BorrowedCallEffectsFollowActualArgument(bool complete)
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundBorrowedCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		// Require actual represented bodies, rather than attributing a
		// missing summary to the caller's alias substitution.
		var target = Lower(context, "Update");
		var forwarding = Lower(context, "Forward");
		var forwarded = Assert.Single(forwarding.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.Equal(target.Signature.Callable, forwarded.Selection.Signature.Callable);
		var forwardedArgument = Assert.Single(forwarded.Arguments);
		var reborrow = Assert.IsType<MirBorrow>(forwarding.Blocks[forwardedArgument.Block.Ordinal].Instructions[forwardedArgument.Ordinal]);
		var referent = Assert.IsType<MirDereferenceAddress>(forwarding.Blocks[reborrow.Place.Block.Ordinal].Instructions[reborrow.Place.Ordinal]);
		var descriptor = Assert.IsType<MirRead>(forwarding.Blocks[referent.Reference.Block.Ordinal].Instructions[referent.Reference.Ordinal]);
		var slot = Assert.IsType<MirLocalAddress>(forwarding.Blocks[descriptor.Place.Block.Ordinal].Instructions[descriptor.Place.Ordinal]);
		Assert.Equal(1, slot.Local.Ordinal);
		Assert.True(reborrow.IsMutable);
		var effects = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys);
		Assert.Equal(0, Assert.Single(effects.WrittenParameters(forwarding, forwarded)!));
		var graph = Lower(context, "Calculate");
		var block = Assert.Single(graph.Blocks);
		var call = Assert.Single(block.Instructions.OfType<MirInvoke>());
		var written = effects.WrittenParameters(graph, call);
		Assert.NotNull(written);
		Assert.Equal(1, Assert.Single(written));
		var roots = call.Arguments.Select(argument =>
		{
			var borrow = Assert.IsType<MirBorrow>(graph.Blocks[argument.Block.Ordinal].Instructions[argument.Ordinal]);
			return Assert.IsType<MirLocalAddress>(graph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]).Local;
		}).ToArray();
		Assert.NotEqual(roots[0], roots[1]);
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var first = new MirOriginFact(ImmutableHashSet.Create(roots[0]));
		var second = new MirOriginFact(ImmutableHashSet.Create(roots[1]), complete);
		var state = empty with
		{
			Locals = empty.Locals.Add(roots[0], MirArrayStateFlow.Mask.Live).Add(roots[1], MirArrayStateFlow.Mask.Live),
			Exposed = roots.ToImmutableHashSet(),
			Origins = empty.Origins with
			{
				Values = empty.Origins.Values.Add(call.Arguments[0], first).Add(call.Arguments[1], second),
				Locals = empty.Origins.Locals.Add(roots[0], first).Add(roots[1], second),
				ExposedStorage = roots.ToImmutableHashSet()
			}
		};
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(call), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[roots[1]].At(0));
		Assert.Equal(complete ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown, state.Locals[roots[0]].At(0));
		// A may write loses exact content evidence, not the possibility
		// that the original descriptor remains. A definite overwrite
		// would require a stronger contract than WrittenParameters.
		Assert.False(state.Origins.Locals[roots[1]].IsComplete);
		Assert.Contains(roots[1], state.Origins.Locals[roots[1]].Roots);
		Assert.Equal(complete, state.Origins.Locals[roots[0]].IsComplete);
		Assert.Contains(roots[0], state.Origins.Locals[roots[0]].Roots);
		Assert.True(state.Origins.Values[call.Arguments[1]].Equivalent(second));
	}

	/// <summary>
	/// A read-only forwarded parameter retains its original capability
	/// and the selected read-only callee preserves all caller facts.
	/// </summary>
	[Fact]
	public void ReadOnlyForwardingRetainsParameterCapability()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundBorrowedCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var graph = Lower(context, "ForwardRead");
		var target = Lower(context, "Read");
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.Equal(target.Signature.Callable, call.Selection.Signature.Callable);
		var argument = Assert.Single(call.Arguments);
		var borrow = Assert.IsType<MirBorrow>(graph.Blocks[argument.Block.Ordinal].Instructions[argument.Ordinal]);
		Assert.False(borrow.IsMutable);
		var referent = Assert.IsType<MirDereferenceAddress>(graph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]);
		Assert.False(referent.IsWritable);
		var read = Assert.IsType<MirRead>(graph.Blocks[referent.Reference.Block.Ordinal].Instructions[referent.Reference.Ordinal]);
		var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]);
		Assert.Equal(0, slot.Local.Ordinal);
		var effects = MirCallEffects.Analyze(context);
		Assert.True(effects.PreservesLocalFacts(graph, call));
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
	}

	/// <summary>
	/// Returning a scalar from a reference parameter reads its referent,
	/// not the reference descriptor. This definition must be available
	/// to the non-retaining call proof for a confined field loan.
	/// </summary>
	[Fact]
	public void ScalarReferenceReturnPublishesReferentRead()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateBackingAccessCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "ReadField");
		var sourceReturn = Assert.Single(declaration.Body!.Statements.OfType<Cvolo.Core.AST.Statements.ReturnStatementSyntax>());
		Assert.True(context.TryGetResolvedValueConversion(sourceReturn, out var selected));
		Assert.True(selected.Dereference);
		Assert.Equal(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, selected.ValueType);
		Assert.Equal(Cvolo.Analysis.Semantics.BinaryNumericConversionKind.None, selected.NumericKind);
		var graph = Lower(context, "ReadField");
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		var result = Assert.IsType<MirValueId>(returned.Value);
		var read = Assert.IsType<MirRead>(graph.Blocks[result.Block.Ordinal].Instructions[result.Ordinal]);
		var referent = Assert.IsType<MirDereferenceAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]);
		Assert.False(referent.IsWritable);
		Assert.Equal(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int.Identity, read.Type);
		var descriptor = Assert.IsType<MirRead>(graph.Blocks[referent.Reference.Block.Ordinal].Instructions[referent.Reference.Ordinal]);
		var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[descriptor.Place.Block.Ordinal].Instructions[descriptor.Place.Ordinal]);
		Assert.Equal(0, slot.Local.Ordinal);
		Assert.True(MirStructuralVerifier.IsValid(graph, MirCallEffects.Analyze(context)));
	}

	/// <summary>
	/// Explicit scalar locals materialize a referent read before any
	/// selected numeric adjustment, without retaining the descriptor.
	/// </summary>
	[Theory]
	[InlineData("ReadLocal", false)]
	[InlineData("ReadWide", true)]
	public void ScalarReferenceLocalPublishesReferentRead(string name, bool widened)
	{
		var (_, context) = AnalyzeProject("Memory/ScalarReferenceLocalCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var local = Assert.Single(declaration.Body!.Statements.OfType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>());
		Assert.True(context.TryGetResolvedValueConversion(local, out var selected));
		Assert.True(selected.Dereference);
		Assert.Equal(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, selected.ValueType);
		Assert.Equal(widened ? Cvolo.Analysis.Semantics.BinaryNumericConversionKind.IntegerWidth : Cvolo.Analysis.Semantics.BinaryNumericConversionKind.None, selected.NumericKind);

		var graph = Lower(context, name);
		var read = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirRead>()),
			candidate => graph.Blocks[candidate.Place.Block.Ordinal].Instructions[candidate.Place.Ordinal] is MirDereferenceAddress);
		Assert.Equal(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int.Identity, read.Type);
		Assert.False(Assert.IsType<MirDereferenceAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]).IsWritable);
		Assert.True(MirStructuralVerifier.IsValid(graph, MirCallEffects.Analyze(context)));
	}

	/// <summary>
	/// Receiver writes use the callee's synthetic parameter slot zero,
	/// not the first declared argument. Forwarding an implicit receiver
	/// through another selected extension retains the receiver ordinal.
	/// </summary>
	[Fact]
	public void SelectedReceiverEffectsMapToActualStorage()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundBorrowedCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var graph = Lower(context, "CalculateReceiver");
		var block = Assert.Single(graph.Blocks);
		var calls = block.Instructions.OfType<MirInvoke>().ToArray();
		Assert.Equal(3, calls.Length);
		var read = Assert.Single(calls, call => call.Selection.Receiver?.PassingMode == HirPassingMode.ReadOnlyReference);
		var writes = calls.Where(call => call.Selection.Receiver?.PassingMode == HirPassingMode.MutableReference).ToArray();
		Assert.Equal(2, writes.Length);
		var write = writes[0];
		var forward = writes[1];

		Assert.Empty(effects.WrittenParameters(graph, read)!);
		Assert.Equal(0, Assert.Single(effects.WrittenParameters(graph, write)!));
		Assert.Equal(0, Assert.Single(effects.WrittenParameters(graph, forward)!));
		Assert.All(calls, call =>
		{
			Assert.True(effects.ProvesBackingPreservingCall(graph, call));
			Assert.False(effects.ProvesBackingPreservingCall(call.Selection));
			Assert.False(effects.ProvesBackingPreservingCall(graph, call with { Receiver = null }));
		});

		var firstPlace = read.Receiver!.Value;
		var secondPlace = write.Receiver!.Value;
		var first = Assert.IsType<MirLocalAddress>(graph.Blocks[firstPlace.Block.Ordinal].Instructions[firstPlace.Ordinal]).Local;
		var second = Assert.IsType<MirLocalAddress>(graph.Blocks[secondPlace.Block.Ordinal].Instructions[secondPlace.Ordinal]).Local;
		Assert.NotEqual(first, second);

		var empty = MirArrayStateFlow.Snapshot.Empty;
		var initial = empty with
		{
			Locals = empty.Locals.Add(first, MirArrayStateFlow.Mask.Live).Add(second, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(first, second)
		};
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		var state = initial;
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(read), [], ref state, true));
		Assert.True(initial.Equivalent(state));

		Assert.True(flow.Apply(block, block.Instructions.IndexOf(write), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[second].At(0));

		state = initial;
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(forward), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[second].At(0));

		var opaque = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		state = initial;
		Assert.True(opaque.Apply(block, block.Instructions.IndexOf(write), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[second].At(0));
	}

	/// <summary>
	/// Common writes are present on both ordinary outcomes. A selected
	/// Result edge preserves only facts outside its actual may-target
	/// set. Joined, stale and opaque results cannot restore old facts.
	/// </summary>
	[Fact]
	public void ImmediateResultDiscriminatorRefinesVerifiedWrites()
	{
		var (_, context) = AnalyzeProject("TryCatch/BoundResultCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var graph = Lower(context, "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirResultBranch);
		var branch = Assert.IsType<MirResultBranch>(block.Terminator);
		var call = Assert.IsType<MirInvoke>(block.Instructions[^1]);
		Assert.Equal(new MirValueId(block.Id, block.Instructions.Length - 1), branch.Result);
		Assert.True(effects.ProvesBackingPreservingCall(graph, call));
		Assert.False(effects.ProvesNonRetainingLoanCall(graph, call));
		var missing = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(candidate => candidate.Name != "Update"));
		Assert.False(missing.ProvesBackingPreservingCall(graph, call));
		var outcomes = Assert.IsType<MirResultWriteEffects>(effects.ResultWrites(graph, call));
		Assert.True(outcomes.Ok.SetEquals(new[] { 0, 1 }));
		Assert.True(outcomes.Err.SetEquals(new[] { 0, 2 }));
		Assert.True(effects.WrittenParameters(graph, call)!.SetEquals(new[] { 0, 1, 2 }));

		var roots = call.Arguments.Take(3).Select(argument =>
		{
			var borrow = Assert.IsType<MirBorrow>(graph.Blocks[argument.Block.Ordinal].Instructions[argument.Ordinal]);
			return Assert.IsType<MirLocalAddress>(graph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]).Local;
		}).ToArray();
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var before = empty with
		{
			Locals = roots.ToImmutableDictionary(root => root, _ => MirArrayStateFlow.Mask.Live),
			Exposed = roots.ToImmutableHashSet(),
			Origins = empty.Origins with
			{
				Values = call.Arguments.Take(3).Select((argument, index) => (argument, root: roots[index]))
					.ToImmutableDictionary(pair => pair.argument, pair => new MirOriginFact(ImmutableHashSet.Create(pair.root))),
				Locals = roots.ToImmutableDictionary(root => root, root => new MirOriginFact(ImmutableHashSet.Create(root)))
			}
		};
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		var joined = before;
		Assert.True(flow.Apply(block, block.Instructions.Length - 1, [], ref joined, true));
		Assert.All(roots, root => Assert.Equal(MirArrayStateFlow.Availability.Unknown, joined.Locals[root].At(0)));

		var ok = flow.Refine(branch, branch.Ok, joined, before);
		var err = flow.Refine(branch, branch.Err, joined, before);
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, ok.Locals[roots[0]].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, err.Locals[roots[0]].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, ok.Locals[roots[1]].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Live, ok.Locals[roots[2]].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Live, err.Locals[roots[1]].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, err.Locals[roots[2]].At(0));
		Assert.True(ok.Origins.Locals[roots[2]].IsComplete);
		Assert.True(err.Origins.Locals[roots[1]].IsComplete);
		Assert.False(ok.Origins.Locals[roots[0]].IsComplete);
		Assert.False(err.Origins.Locals[roots[0]].IsComplete);
		Assert.False(ok.Origins.Locals[roots[1]].IsComplete);
		Assert.False(err.Origins.Locals[roots[2]].IsComplete);
		Assert.True(joined.Equivalent(ok.Join(err)));
		Assert.False(joined.Origins.Locals[roots[0]].IsComplete);
		Assert.Contains(roots[0], joined.Origins.Locals[roots[0]].Roots);
		Assert.False(joined.Origins.Locals[roots[1]].IsComplete);
		Assert.False(joined.Origins.Locals[roots[2]].IsComplete);
		Assert.Contains(roots[1], joined.Origins.Locals[roots[1]].Roots);
		Assert.Contains(roots[2], joined.Origins.Locals[roots[2]].Roots);

		Assert.True(joined.Equivalent(flow.Refine(branch, branch.Ok, joined)));
		var unrelated = branch with { Result = call.Arguments[0] };
		Assert.True(joined.Equivalent(flow.Refine(unrelated, unrelated.Ok, joined, before)));
		var opaque = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		Assert.True(joined.Equivalent(opaque.Refine(branch, branch.Ok, joined, before)));
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
	}

	/// <summary>
	/// Symbolic and elaborated cleanup agree on the selected source
	/// destructor's external effects. Missing body evidence restores
	/// the conservative barrier, without changing the drop recipe.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void VerifiedLocalDestructorPreservesIndependentOwners(bool elaborated)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundLocalDestructorEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var graph = Lower(context, "Calculate");
		var resource = Assert.Single(graph.StorageShapes.Values.OfType<HirStructShape>(), shape => shape.Destructor is not null);
		var step = Assert.Single(graph.DropRecipes[resource.Type], candidate => candidate.Kind == MirDropStepKind.InvokeDestructor);
		Assert.True(effects.DestructorPreservesExternalFacts(graph, step));
		Assert.False(effects.DestructorPreservesExternalFacts(graph, step with { Callable = graph.Signature.Callable }));

		var local = Assert.Single(graph.Locals, candidate => graph.StorageShapes.GetValueOrDefault(candidate.Type) is HirArrayShape).Id;
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var initial = empty with
		{
			Locals = empty.Locals.Add(local, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(local)
		};
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var proved = new MirArrayStateFlow(graph, scopes, elaborated, effects);
		var opaque = new MirArrayStateFlow(graph, scopes, elaborated);
		var checkedInstructions = 0;
		foreach (var block in graph.Blocks)
		{
			foreach (var instruction in block.Instructions.Where(instruction => instruction is MirDestroyOld or MirDiscardOwner))
			{
				var state = initial;
				var ordinal = block.Instructions.IndexOf(instruction);
				Assert.True(proved.Apply(block, ordinal, [], ref state, true));
				Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[local].At(0));
				state = initial;
				Assert.True(opaque.Apply(block, ordinal, [], ref state, true));
				Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[local].At(0));
				checkedInstructions++;
			}
		}

		Assert.Equal(2, checkedInstructions);
		var edge = Assert.Single(graph.Blocks.SelectMany(block => MirControlFlow.Successors(block.Terminator)),
			candidate => candidate.CleanupOperations.Any(operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor));
		var source = Assert.Single(graph.Blocks, block => MirControlFlow.Successors(block.Terminator).Contains(edge));
		var obligations = graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)];
		Assert.Equal(MirArrayStateFlow.Availability.Live, proved.Follow(edge, initial, obligations).Locals[local].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, opaque.Follow(edge, initial, obligations).Locals[local].At(0));
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
	}

	/// <summary>
	/// Existing approved reference returns are summarized from their
	/// actual normal exits. One selected parameter is a must dependency;
	/// two possible parameters are not a singleton or a new loan site.
	/// </summary>
	[Theory]
	[InlineData("Provenance/ParamOriginReturn.cvl", "ChooseFirst", false)]
	[InlineData("Provenance/ReassignedRefParamReturn.cvl", "ChooseMax", true)]
	public void ReturnedReferenceUsesActualArgumentOrigins(string fixture, string target, bool either)
	{
		var (_, context) = AnalyzeProject(fixture);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var body = Lower(context, "main");
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.OfType<MirInvoke>()
			.Any(call => call.Selection.Signature.Callable.Equals(Lower(context, target).Signature.Callable)));
		var selected = Lower(context, target);
		var call = Assert.Single(block.Instructions.OfType<MirInvoke>(), candidate => candidate.Selection.Signature.Callable.Equals(selected.Signature.Callable));
		var ordinal = block.Instructions.IndexOf(call);
		var flow = new MirArrayStateFlow(body, body.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		var state = flow.Entry();
		for (var index = 0; index < ordinal; index++)
		{
			Assert.True(flow.Apply(block, index, [], ref state, true));
		}

		var first = Assert.Single(state.Origins.Values[call.Arguments[0]].Roots);
		var second = Assert.Single(state.Origins.Values[call.Arguments[1]].Roots);
		Assert.NotEqual(first, second);
		var origin = Assert.IsType<MirOriginFact>(effects.ReturnOrigin(body, call, state.Origins));
		Assert.True(origin.IsComplete);
		Assert.True(origin.HasCompleteBackingOrigins);
		Assert.True(origin.Roots.SetEquals(either ? new[] { first, second } : [first]));
		Assert.True(origin.RequiredRoots.SetEquals(either ? Array.Empty<HirLocalId>() : [first]));
		Assert.Empty(origin.LoanSites);
		Assert.True(effects.PreservesLocalFacts(body, call));
		Assert.False(effects.ProvesBackingPreservingCall(body, call));
		Assert.False(effects.ProvesNonRetainingLoanCall(body, call));

		var missing = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != target));
		Assert.Null(missing.ReturnOrigin(body, call, state.Origins));
		Assert.False(missing.PreservesLocalFacts(body, call));

		var id = new MirValueId(block.Id, ordinal);
		Assert.True(flow.Apply(block, ordinal, [], ref state, true));
		Assert.True(state.Origins.Values[id].Equivalent(origin));
		Assert.False(state.Origins.CanReturn(id, ImmutableHashSet.Create(first, second)));
		Assert.True(state.Origins.ExposedStorage.IsSupersetOf(origin.Roots));
	}

	/// <summary>
	/// Compose a known forwarding call before substituting the actual
	/// arguments. Result evidence is bound to the real implementation
	/// closure, not only the outer selected signature.
	/// </summary>
	[Fact]
	public void ReturnOriginClosureRequiresEveryForwardedImplementation()
	{
		var (_, context) = AnalyzeProject("Provenance/BoundReturnedOrigins.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var body = Lower(context, "ReadForwarded");
		var forward = Lower(context, "Forward");
		var leaf = Lower(context, "First");
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.OfType<MirInvoke>().Any());
		var call = Assert.Single(block.Instructions.OfType<MirInvoke>());
		Assert.Equal(forward.Signature.Callable, call.Selection.Signature.Callable);
		var root = body.Locals.First(local => !local.IsParameter).Id;
		var other = body.Locals.First(local => local.Id != root && local.Type.Equals(body.Locals[root.Ordinal].Type)).Id;
		var origins = MirReferenceOrigins.Empty with
		{
			Values = MirReferenceOrigins.Empty.Values.Add(call.Arguments[0], new MirOriginFact(ImmutableHashSet.Create(root)))
				.Add(call.Arguments[1], new MirOriginFact(ImmutableHashSet.Create(other)))
		};
		var effects = MirCallEffects.Analyze(context);
		var fact = Assert.IsType<MirOriginFact>(effects.ReturnOrigin(body, call, origins));
		Assert.Equal(root, Assert.Single(fact.Roots));
		Assert.Equal(root, Assert.Single(fact.RequiredRoots));
		var incomplete = origins with { Values = origins.Values.SetItem(call.Arguments[0], MirOriginFact.Unknown) };
		Assert.False(Assert.IsType<MirOriginFact>(effects.ReturnOrigin(body, call, incomplete)).HasCompleteBackingOrigins);
		var expired = origins with
		{
			Values = origins.Values.SetItem(call.Arguments[0], origins.Values[call.Arguments[0]] with { MayBeExpired = true })
		};
		Assert.True(Assert.IsType<MirOriginFact>(effects.ReturnOrigin(body, call, expired)).MayBeExpired);

		var definitions = new Dictionary<Cvolo.Analysis.Symbols.Base.TypeIdentity, MirBody>
		{
			[body.Signature.Callable] = body,
			[forward.Signature.Callable] = forward,
			[leaf.Signature.Callable] = leaf
		};
		Assert.True(effects.MatchesImplementationClosure([forward.Signature.Callable], definitions));
		definitions.Remove(leaf.Signature.Callable);
		Assert.False(effects.MatchesImplementationClosure([forward.Signature.Callable], definitions));
		definitions.Add(leaf.Signature.Callable, leaf with { SourceRevision = new HirBodyRevision() });
		Assert.False(effects.MatchesImplementationClosure([forward.Signature.Callable], definitions));

		var missingLeaf = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "First"));
		Assert.Null(missingLeaf.ReturnOrigin(body, call, origins));
	}

	/// <summary>
	/// Returned nullable alternatives preserve the selected payload's
	/// may dependencies without treating the absent alternative as an
	/// unknown backing or an unconditional owner transfer.
	/// </summary>
	[Fact]
	public void NullableReturnOriginRetainsPayloadCoverage()
	{
		var (_, context) = AnalyzeProject("Provenance/BoundReturnedOrigins.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var body = Lower(context, "ReadOptional");
		var callee = Lower(context, "Maybe");
		var call = Assert.Single(body.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			candidate => candidate.Selection.Signature.Callable.Equals(callee.Signature.Callable));
		var shape = Assert.IsType<HirOptionShape>(body.StorageShapes[call.Type]);
		var root = body.Locals.First(local => !local.IsParameter).Id;
		var origins = MirReferenceOrigins.Empty with
		{
			Values = MirReferenceOrigins.Empty.Values.Add(call.Arguments[0], new MirOriginFact(ImmutableHashSet.Create(root)))
		};
		var effects = MirCallEffects.Analyze(context);
		var fact = Assert.IsType<MirOriginFact>(effects.ReturnOrigin(body, call, origins));
		Assert.True(fact.HasCompleteBackingOrigins);
		Assert.Equal(root, Assert.Single(fact.Roots));
		Assert.Empty(fact.RequiredRoots);
		var payload = fact.Select(shape.SomeOrdinal);
		Assert.True(payload.HasCompleteBackingOrigins);
		Assert.Equal(root, Assert.Single(payload.Roots));
		Assert.Empty(payload.RequiredRoots);
		Assert.False(effects.ProvesBackingPreservingCall(body, call));
	}

	/// <summary>
	/// The actual copied function delegate can be resolved across
	/// dominating blocks. Exposing either the original or copied
	/// descriptor blocks the proof. A parameter remains opaque.
	/// </summary>
	[Theory]
	[InlineData("Copied", true)]
	[InlineData("AcrossBranch", true)]
	[InlineData("Opaque", false)]
	public void ImmutableCallbackCopiesRequireEveryUnexposedSlot(string function, bool expected)
	{
		var (_, context) = AnalyzeProject("Delegates/BoundCopiedCallbackEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var body = Lower(context, function);
		var callback = Assert.Single(body.Blocks.SelectMany(block => block.Instructions.OfType<MirDelegateInvoke>()));
		var effects = MirCallEffects.Analyze(context);
		var origins = MirReferenceOrigins.Empty;
		Assert.Equal(expected, effects.PreservesLocalFacts(body, callback, origins));
		Assert.Equal(expected, effects.ProvesBackingPreservingCall(body, callback, origins));
		if (!expected)
			return;

		var slots = body.Locals.Where(local => body.StorageShapes.GetValueOrDefault(local.Type) is HirDelegateShape).Select(local => local.Id).ToArray();
		Assert.Equal(2, slots.Length);
		foreach (var slot in slots)
		{
			var exposed = origins with { ExposedStorage = ImmutableHashSet.Create(slot) };
			Assert.False(effects.PreservesLocalFacts(body, callback, exposed));
			Assert.False(effects.ProvesBackingPreservingCall(body, callback, exposed));
		}

		var missingTarget = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Increment"));
		Assert.False(missingTarget.PreservesLocalFacts(body, callback, origins));
	}

	/// <summary>
	/// Parameter substitution does not identify a formal callee root
	/// with a caller-local identity. The result retains per-component
	/// coverage, must intersections and actual argument expiration.
	/// </summary>
	[Fact]
	public void CompositeReturnSubstitutionPreservesMayAndMustDependencies()
	{
		var (_, context) = AnalyzeProject("Provenance/ParamOriginReturn.cvl");
		var callee = Lower(context, "ChooseFirst");
		var caller = Lower(context, "main");
		var formal = callee.Locals.Where(local => local.IsParameter).Select(local => local.Id).ToArray();
		var actual = caller.Locals.Take(2).Select(local => local.Id).ToArray();
		var first = new MirOriginFact(ImmutableHashSet.Create(formal[0]));
		var second = new MirOriginFact(ImmutableHashSet.Create(formal[1]));
		var composite = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, first.Join(second)).Add(1, first));
		var substituted = composite.SubstituteParameters(root => root == formal[0]
			? new MirOriginFact(ImmutableHashSet.Create(actual[0]))
			: new MirOriginFact(ImmutableHashSet.Create(actual[1]), false, true));
		Assert.True(substituted.Roots.SetEquals(actual));
		Assert.Equal(actual[0], Assert.Single(substituted.RequiredRoots));
		Assert.False(substituted.IsComplete);
		Assert.True(substituted.MayBeExpired);
		Assert.True(substituted.Select(0).MayBeExpired);
		Assert.Empty(substituted.Select(0).RequiredRoots);
		Assert.False(substituted.Select(1).MayBeExpired);
		Assert.Equal(actual[0], Assert.Single(substituted.Select(1).RequiredRoots));
		Assert.Empty(substituted.LoanSites);
	}

	/// <summary>
	/// Summary identity and artifact binding reject substituted subjects even
	/// when every digest is well-formed.
	/// </summary>
	[Fact]
	public void EffectIdentityMismatch()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var otherContext = EffectTestFixture.Context(EffectTestFixture.Subject(implementation: "Other.Effect"));
		var result = MirCallEffects.ValidateEffectSummary(summary, otherContext);
		Assert.False(result.IsValid);
		Assert.Contains(result.Errors, error => error.Contains("subject", StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>
	/// Package artifact identity is checked together with subject and ABI
	/// context; a valid digest does not make another artifact's facts trusted.
	/// </summary>
	[Fact]
	public void EffectSummaryTrustArtifactMismatchRejected()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var foreignContext = EffectTestFixture.Context(artifact: EffectTestFixture.Artifact("ForeignLibrary", "2.0.0"));
		var result = MirCallEffects.ValidateEffectSummary(summary, foreignContext);
		Assert.False(result.IsValid);
		Assert.Contains(result.Errors, error => error.Contains("artifact", StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>
	/// Missing or rejected package effect facts remain opaque over accessible
	/// origins and never establish purity or nonreturn.
	/// </summary>
	[Fact]
	public void UnknownExternalSummaryIsConservative()
	{
		var context = EffectTestFixture.Context();
		var summary = MirCallEffects.CreateConservativeExternalSummary(EffectTestFixture.Subject(), context);
		Assert.True(summary.MayEffects.ContainsUnknown);
		Assert.False(summary.OutcomeCoverage.IsExhaustive);
		var conservative = MirCallEffects.ValidateEffectSummary(summary, context, requireExactCoverage: false);
		Assert.True(conservative.IsValid, string.Join(Environment.NewLine, conservative.Errors));
		Assert.False(conservative.Partition.ProvesNoReturn);
		Assert.False(MirCallEffects.ValidateEffectSummary(summary, context).IsValid);
		Assert.False(MirCallEffects.TryBindPackageSummary(null, context, out _));
	}

	/// <summary>
	/// Imported implementation evidence remains a conservative language
	/// boundary contract and never claims local verified-body precision.
	/// </summary>
	[Fact]
	public void ImportedImplementationConservativeSummaryDoesNotSupplyLocalEffects()
	{
		var context = EffectTestFixture.Context();
		var summary = MirCallEffects.CreateConservativeExternalSummary(
			EffectTestFixture.Subject(), context, EffectTrustAuthority.ApprovedLanguageBoundary);
		Assert.Equal(EffectTrustAuthority.ApprovedLanguageBoundary, summary.Trust.Authority);
		Assert.NotEqual(EffectTrustAuthority.LocalVerifiedBody, summary.Trust.Authority);
		Assert.True(summary.MayEffects.ContainsUnknown);
		Assert.False(summary.OutcomeCoverage.IsExhaustive);
		Assert.All(summary.Outcomes.Values, facts => Assert.Empty(facts.GuaranteedPostconditions));
		Assert.False(MirCallEffects.ValidateEffectSummary(summary, context).IsValid);
		Assert.True(MirCallEffects.ValidateEffectSummary(summary, context, requireExactCoverage: false).IsValid);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAliasInferenceRunsAtBothOptimizationLevels(string optimization)
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("NoAliasInferredSingleWrite", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("42", runStdout, StringComparison.Ordinal);
	}

	[Fact]
	public void NoAliasExplicitAssertionWarningIsCompileOnly()
	{
		const string fileName = "Attributes/NoAliasProvenViolation.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		Assert.Equal(0, exitCode);
		Assert.Contains("CVL1016", stderr, StringComparison.Ordinal);
		Assert.Contains("noalias", ir, StringComparison.Ordinal);
	}

	[Fact]
	public void BoundaryContractResolvesSelectedImplementationAndBaseline()
	{
		var context = EffectTestFixture.Context();
		var subject = EffectTestFixture.Subject() with
		{
			TargetKey = EffectTestFixture.TargetTriple + "/" + EffectTestFixture.PointerBytes,
			AbiPlanIdentity = "abi-rev:" + EffectTestFixture.AbiRevision,
			SemanticPolicyRevision = EffectTestFixture.PolicyRevision,
			EffectSchemaRevision = EffectTrustEvidence.CurrentSchemaRevision,
			TrustAuthorityIdentity = EffectTrustAuthority.LocalVerifiedBody.ToString(),
		};
		var preciseContext = EffectTestFixture.Context(subject);
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], preciseContext);
		var precise = EffectBoundaryResolver.ResolveBoundaryContract(summary, preciseContext, preciseRequested: true);
		Assert.True(precise.Accepted);
		Assert.True(precise.IsPrecise);
		Assert.False(precise.UsedConservativeBaseline);
		var baseline = EffectBoundaryResolver.ResolveBoundaryContract(null, context, preciseRequested: true);
		Assert.True(baseline.Accepted);
		Assert.True(baseline.UsedConservativeBaseline);
		Assert.False(baseline.IsPrecise);
		Assert.Contains(baseline.DependencyKeys, key => key.Scope == "trust");
		Assert.Contains(baseline.DependencyKeys, key => key.Scope == "indirect-targets");
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(summary.Trust.Authority, "local"));
	}

	private static MirBody Lower(BindingContext context, string name)
	{
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var bound = context.GetHirBodyResult(declaration);
		Assert.True(bound is HirConcreteBody, bound is HirUnavailableBody unavailableHir
			? $"HIR for '{name}' is unavailable: {unavailableHir.Kind}; binding: {context.GetBodyBindingObservation(declaration)?.Mode}."
			: $"Missing HIR for '{name}'.");
		var input = Assert.IsType<HirConcreteBody>(bound);
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
