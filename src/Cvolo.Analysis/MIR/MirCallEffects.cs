using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Revision-local may-write evidence for closed source bodies. The
/// supported subset has private scalar locals, stable borrowed parameter
/// slots, direct selected calls and locally proved callback targets.
/// Writes are summarized by the source
/// parameter ordinal, not linkage name or physical address. This is
/// not a termination, escape, general purity or artifact-trust proof.
/// </summary>
internal sealed class MirCallEffects
{
	/// <summary>
	/// Declares the finite may-write result domain consumed by effect queries.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"mir.call-effects.result-writes",
		"ImmutableHashSet<int> result parameter ordinals",
		"May-union subset order with the full parameter universe as top",
		"Empty write set",
		"All parameter ordinals",
		"Union of may-write evidence across joined paths",
		"Closed call-graph result-write transfer",
		"Drop cached closure facts when the effect revision changes",
		"MirCallEffects query consumers",
		"mir.call-effects.v1");

	/// <summary>
	/// Decides whether a persisted package effect-summary record exactly binds
	/// the expected subject, artifact, target/ABI, schema revision and closure.
	/// </summary>
	internal static bool TryBindPackageSummary(PackageEffectSummaryTrustRecord? record, EffectTrustContext expected,
		out EffectTrustEvidence evidence)
	{
		return ExternalEffectSummaryTrust.TryBind(record, expected, out evidence);
	}

	/// <summary>
	/// Produces an explicitly conservative unknown external summary. Absence or
	/// rejection of trusted metadata is never lowered to empty effects or purity.
	/// </summary>
	internal static EffectSummary CreateConservativeExternalSummary(EffectSubject subject, EffectTrustContext context,
		EffectTrustAuthority authority = EffectTrustAuthority.ApprovedLanguageBoundary)
	{
		return ExternalEffectSummaryTrust.CreateConservativeUnknownSummary(subject, context, authority);
	}

	internal static EffectValidationResult ValidateEffectSummary(EffectSummary? summary, EffectTrustContext? expected = null,
		bool requireExactCoverage = true, bool requireCompleteComposite = true)
	{
		return EffectAnalyzer.Analyze(summary, expected, requireExactCoverage, requireCompleteComposite);
	}

	/// <summary>
	/// Definition-only NoAlias evidence. Any callback, intrinsic, native or
	/// foreign boundary outside the closed scalar body makes the proof unavailable.
	/// </summary>
	internal NoAliasProofEvidence? ProveDefinitionNoAliasEvidence(HirBody body)
	{
		var ordinal = ProveDefinitionNoAlias(body);
		if (ordinal is null)
			return null;
		var parameter = body.Signature.Parameters[ordinal.Value];
		return new NoAliasProofEvidence(NoAliasProofSource.DefinitionProof, ordinal,
			OriginPath.Parameter(ordinal.Value, "parameter" + ordinal.Value),
			"closed-mir-definition:" + body.Revision,
			true, "single actual mutable reference access path proven from closed verified body");
	}

	private const int ReadOnlyCapture = -2;

	private readonly ImmutableDictionary<TypeIdentity, MirBody> _candidates;
	private readonly ImmutableHashSet<TypeIdentity> _nonRetaining;
	private readonly ImmutableDictionary<TypeIdentity, MirBody> _childDestructors;
	private readonly ImmutableDictionary<TypeIdentity, MirBody> _consoleWrites;
	private readonly ImmutableDictionary<HirBodyRevision, HirBody> _sources;
	private readonly IndependentMirLoweringCache _independentLowering;
	private readonly Lazy<ILookup<TypeIdentity, HirBody>> _sourcesByCallable;
	private readonly ImmutableDictionary<TypeIdentity, ImmutableHashSet<int>> _writes;
	private readonly ImmutableDictionary<TypeIdentity, ImmutableHashSet<int>> _accesses;
	private readonly ImmutableDictionary<TypeIdentity, MirResultWriteEffects> _results;
	private readonly ImmutableDictionary<TypeIdentity, MirBody> _returnBodies;
	private readonly ImmutableDictionary<TypeIdentity, MirOriginFact> _returnOrigins;

	private MirCallEffects(ImmutableDictionary<TypeIdentity, MirBody> candidates, ImmutableDictionary<TypeIdentity, MirBody> childDestructors,
		ImmutableDictionary<TypeIdentity, MirBody> consoleWrites, ImmutableDictionary<HirBodyRevision, HirBody> sources,
		ImmutableDictionary<TypeIdentity, ImmutableHashSet<int>> writes, ImmutableDictionary<TypeIdentity, ImmutableHashSet<int>> accesses,
		ImmutableDictionary<TypeIdentity, MirResultWriteEffects> results, ImmutableHashSet<TypeIdentity> nonRetaining,
		ImmutableDictionary<TypeIdentity, MirBody> returnBodies, ImmutableDictionary<TypeIdentity, MirOriginFact> returnOrigins,
		IndependentMirLoweringCache independentLowering)
	{
		_candidates = candidates;
		_nonRetaining = nonRetaining;
		_childDestructors = childDestructors;
		_consoleWrites = consoleWrites;
		_sources = sources;
		_independentLowering = independentLowering;
		_sourcesByCallable = new Lazy<ILookup<TypeIdentity, HirBody>>(() => sources.Values.ToLookup(source => source.Signature.Callable));
		_writes = writes;
		_accesses = accesses;
		_results = results;
		_returnBodies = returnBodies;
		_returnOrigins = returnOrigins;
	}

	/// <summary>
	/// Builds evidence only from actual published source bodies in the
	/// completed binding universe. Missing or ambiguous targets stay
	/// opaque. Each candidate is lowered and independently verified
	/// without any inferred call effect assumptions.
	/// </summary>
	internal static MirCallEffects Analyze(BindingContext context, IEnumerable<FunctionDeclarationSyntax>? declarations = null)
	{
		var candidates = new Dictionary<TypeIdentity, MirBody>();
		var returnCandidates = new Dictionary<TypeIdentity, MirBody>();
		var ambiguousReturns = new HashSet<TypeIdentity>();
		var childDestructors = new Dictionary<TypeIdentity, MirBody>();
		var destructorSources = new List<HirBody>();
		var consoleWrites = new Dictionary<TypeIdentity, MirBody>();
		var ambiguous = new HashSet<TypeIdentity>();
		var safeDefinitions = new HashSet<TypeIdentity>();
		var ambiguousConsole = new HashSet<TypeIdentity>();
		var sources = ImmutableDictionary.CreateBuilder<HirBodyRevision, HirBody>();
		if (!context.Diagnostics.HasErrors)
		{
			var publications = declarations is null
				? context.GetPublishedFunctionDeclarations().Cast<SyntaxNode>().Concat(context.GetPublishedDestructorDeclarations())
				: declarations.Cast<SyntaxNode>();
			foreach (var declaration in publications.Distinct())
			{
				var symbol = declaration switch
				{
					FunctionDeclarationSyntax function => context.DeclaredFunctionSymbols.GetValueOrDefault(function) ?? context.FindDeclaredExtensionSymbol(function),
					DestructorDeclarationSyntax destructor => context.FindDeclaredDestructor(destructor),
					_ => null
				};
				var generated = symbol is null ? context.FindGeneratedFunctionSymbol(declaration) : null;
				symbol ??= generated;
				if (symbol is null || symbol.IsExtern || symbol.IsNativeAbi || symbol.IsExported
					|| declaration is FunctionDeclarationSyntax && symbol.CallableKind is not (CallableKind.Free or CallableKind.InstanceExtension or CallableKind.Associated)
					|| !context.HasLocalEffectImplementation(symbol.DeclaringUnit)
					|| context.GetHirBodyResult(declaration) is not HirConcreteBody input)
					continue;

				if (generated is not null && context.GetMonomorphizationState(generated) != MonomorphizationState.Ready)
					continue;

				sources[input.Body.Revision] = input.Body;
				// Receiver replacement can require the verified leaf effect
				// before its first strict lowering. Collect the checked input,
				// never a provisional graph, for the later fixed point.
				if (declaration is DestructorDeclarationSyntax { IsBuiltin: false, IsDeclarationOnly: false }
					&& input.Body.DestructorOwner is { } owner
					&& input.Body.StorageShapes.GetValueOrDefault(owner) is HirStructShape shape
					&& shape.Fields.Any(field => MirTypeContracts.IsOwned(field.Type, input.Body.StorageShapes)))
				{
					destructorSources.Add(input.Body);
				}

				// Generated and associated callers need their actual revision for
				// strict backing verification. This does not extend the closed
				// callee summary family or authorize effects at their call sites.
				if (generated is not null || symbol.CallableKind == CallableKind.Associated
					|| context.EffectCandidateLowering.Lower(input.Body) is not MirLoweredBody lowered)
					continue;

				var graph = lowered.Body;

				if (declaration is FunctionDeclarationSyntax consoleDeclaration && IsRuntimeConsoleWrite(context, consoleDeclaration, symbol, graph)
					&& !consoleWrites.TryAdd(graph.Signature.Callable, graph))
				{
					ambiguousConsole.Add(graph.Signature.Callable);
				}

				if (symbol.SafetyTier == SafetyTier.Safe && MirReferenceOrigins.CarriesOrigin(graph, graph.Signature.ReturnType)
					&& !returnCandidates.TryAdd(graph.Signature.Callable, graph))
					ambiguousReturns.Add(graph.Signature.Callable);

				if (IsCandidate(graph))
				{
					if (!candidates.TryAdd(graph.Signature.Callable, graph))
						ambiguous.Add(graph.Signature.Callable);
					else if (symbol.SafetyTier == SafetyTier.Safe)
						safeDefinitions.Add(graph.Signature.Callable);
				}
			}
		}

		foreach (var identity in ambiguous)
		{
			candidates.Remove(identity);
		}

		foreach (var identity in ambiguousConsole)
		{
			consoleWrites.Remove(identity);
		}

		// Greatest closed subset of the locally verified candidates.
		// Recursive SCCs are permitted: any normally returning execution
		// uses only private storage or the admitted parameter accesses. An opaque dependency removes
		// every transitive caller, without an arbitrary iteration limit.
		bool changed;
		do
		{
			changed = false;
			foreach (var (identity, graph) in candidates.ToArray())
			{
				if (graph.Blocks.SelectMany(block => block.Instructions).All(instruction => instruction switch
				{
					MirInvoke call => Matches(candidates, call),
					MirDelegateInvoke callback => MatchesClosedFunctionCallback(candidates, graph, callback),
					_ => true
				}))
					continue;

				candidates.Remove(identity);
				changed = true;
			}
		}
		while (changed);

		// Non-retention needs a stricter closed vocabulary than may-write.
		// A private immutable free-function delegate carries no captured
		// storage. Its verified thunk and actual scalar-only invocation
		// must belong to the same closed safe dependency graph. Intrinsics
		// still have no general retention contract.
		var nonRetaining = candidates.Where(pair => safeDefinitions.Contains(pair.Key)
			&& pair.Value.Blocks.SelectMany(block => block.Instructions).All(instruction => instruction is not MirIntrinsic))
			.Select(pair => pair.Key).ToHashSet();
		do
		{
			changed = false;
			foreach (var identity in nonRetaining.ToArray())
			{
				var graph = candidates[identity];
				if (graph.Blocks.SelectMany(block => block.Instructions).All(instruction => instruction switch
				{
					MirInvoke call => nonRetaining.Contains(call.Selection.Signature.Callable),
					MirFunctionDelegate formation => HasNonRetainingTarget(formation),
					MirDelegateInvoke callback => ResolveCallback(graph, callback) is { Formation: MirFunctionDelegate function }
						&& HasNonRetainingTarget(function),
					_ => true
				}))
					continue;

				nonRetaining.Remove(identity);
				changed = true;
			}
		}
		while (changed);

		bool HasNonRetainingTarget(MirFunctionDelegate formation)
		{
			return formation.Target.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value
				&& ScalarPrimitiveFacts.IsScalar(parameter.Type))
				&& ForwardedCall(formation) is { Receiver: null } target
				&& Matches(candidates, target) && nonRetaining.Contains(target.Selection.Signature.Callable);
		}

		// Compose both may-write and may-access evidence through the same
		// closed dependency graph. The latter includes reads and must not
		// be replaced by the former at a definition-level alias consumer.
		var writes = candidates.ToDictionary(pair => pair.Key, pair => DirectWrites(pair.Value));
		var accesses = candidates.ToDictionary(pair => pair.Key, pair => DirectAccesses(pair.Value, writes[pair.Key]));
		do
		{
			changed = false;
			foreach (var (identity, graph) in candidates)
			{
				var nextWrites = writes[identity];
				var nextAccesses = accesses[identity];
				foreach (var call in graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()))
				{
					var target = call.Selection.Signature.Callable;
					nextWrites = IncludeParameterEffects(graph, call, nextWrites, writes[target]);
					nextAccesses = IncludeParameterEffects(graph, call, nextAccesses, accesses[target]);
				}

				if (!nextWrites.SetEquals(writes[identity]) || !nextAccesses.SetEquals(accesses[identity]))
				{
					writes[identity] = nextWrites;
					accesses[identity] = nextAccesses;
					changed = true;
				}
			}
		}
		while (changed);

		var results = ImmutableDictionary.CreateBuilder<TypeIdentity, MirResultWriteEffects>();
		foreach (var (identity, graph) in candidates)
		{
			if (ComputeResultWrites(graph, writes) is { } result)
				results.Add(identity, result);
		}

		// Returned dependencies are separate from the non-retaining
		// scalar family. Only closed, independently verified local bodies
		// can publish these internal facts. Recursive interprocedural
		// components without an established summary remain opaque.
		foreach (var identity in ambiguousReturns)
		{
			returnCandidates.Remove(identity);
		}

		var returnOrigins = new Dictionary<TypeIdentity, MirOriginFact>();
		do
		{
			changed = false;
			foreach (var (identity, graph) in returnCandidates)
			{
				if (returnOrigins.ContainsKey(identity) || MirReturnedOrigins.Analyze(graph, IsReadOnlyCall, ReturnAtCall) is not { } fact)
					continue;

				returnOrigins.Add(identity, fact);
				changed = true;
			}
		}
		while (changed);

		var returnBodies = returnCandidates.Where(pair => returnOrigins.ContainsKey(pair.Key)).ToImmutableDictionary();

		bool IsReadOnlyCall(MirInvoke call)
		{
			var target = call.Selection.Signature.Callable;
			return returnOrigins.ContainsKey(target) && Matches(returnCandidates, call)
				|| nonRetaining.Contains(target) && Matches(candidates, call) && writes[target].IsEmpty;
		}

		MirOriginFact? ReturnAtCall(MirBody caller, MirInvoke call, MirReferenceOrigins origins)
		{
			return Matches(returnCandidates, call) && returnOrigins.TryGetValue(call.Selection.Signature.Callable, out var fact)
				? MirReturnedOrigins.Instantiate(caller, call, origins, fact) : null;
		}

		// Resolve nested destructor obligations from the leaves outward.
		// Only the actual epilogue must be closed: the definition's own
		// unused receiver recipe can still contain its pending obligation.
		var pendingDestructors = destructorSources.GroupBy(source => source.Signature.Callable)
			.Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
		var definitions = CreateEvidence();
		do
		{
			changed = false;
			foreach (var source in pendingDestructors)
			{
				if (childDestructors.ContainsKey(source.Signature.Callable))
					continue;

				if (MirLowerer.Lower(new HirConcreteBody(source), definitions) is not MirLoweredBody lowered)
				{
					continue;
				}

				if (!PreservesDestructorChildren(lowered.Body, definitions))
				{
					continue;
				}

				if (lowered.Body.Blocks.Select(block => block.Terminator).OfType<MirReturn>()
					.SelectMany(returned => returned.CleanupOperations)
					.Any(operation => operation.Step.Kind == MirDropStepKind.RequiresChildAuthority))
				{
					continue;
				}

				childDestructors.Add(source.Signature.Callable, lowered.Body);
				changed = true;
			}

			if (changed)
				definitions = CreateEvidence();
		}
		while (changed && childDestructors.Count < pendingDestructors.Length);

		return definitions;

		MirCallEffects CreateEvidence()
		{
			return new MirCallEffects(candidates.ToImmutableDictionary(), childDestructors.ToImmutableDictionary(),
				consoleWrites.ToImmutableDictionary(), sources.ToImmutable(), writes.ToImmutableDictionary(),
				accesses.ToImmutableDictionary(), results.ToImmutable(), nonRetaining.ToImmutableHashSet(),
				returnBodies, returnOrigins.ToImmutableDictionary(), context.EffectCandidateLowering);
		}
	}

	/// <summary>
	/// Composes an admitted callee's parameter-relative effects over the
	/// caller's actual evaluated references. Private storage has no caller
	/// parameter ordinal; an unclassified target is excluded by admission.
	/// </summary>
	private static ImmutableHashSet<int> IncludeParameterEffects(MirBody body, MirInvoke call, ImmutableHashSet<int> current, ImmutableHashSet<int> effects)
	{
		foreach (var ordinal in effects)
		{
			var target = ParameterTarget(body, call, ordinal);
			if (target is >= 0)
				current = current.Add(target.Value);
		}

		return current;
	}

	/// <summary>
	/// Records external payload reads in addition to writes. Reading a
	/// compiler-private reference descriptor does not access its referent.
	/// </summary>
	private static ImmutableHashSet<int> DirectAccesses(MirBody body, ImmutableHashSet<int> writes)
	{
		var accesses = writes;
		foreach (var read in body.Blocks.SelectMany(block => block.Instructions.OfType<MirRead>()))
		{
			if (!ScalarPrimitiveFacts.IsScalar(read.Type))
				continue;

			var parameter = PlaceTarget(body, read.Place);
			if (parameter is >= 0)
				accesses = accesses.Add(parameter.Value);
		}

		return accesses;
	}

	/// <summary>
	/// Validates the local implementation subjects that this evidence
	/// environment could use for the admitted module. Follow their own
	/// dependency closure as well as the final graphs: equal callable
	/// identities with a different source revision never suffice.
	/// Unknown targets remain opaque; this does not create a summary.
	/// </summary>
	internal bool MatchesImplementationClosure(IEnumerable<TypeIdentity> demand, IReadOnlyDictionary<TypeIdentity, MirBody> definitions)
	{
		var seen = new HashSet<TypeIdentity>();
		var pending = new Queue<TypeIdentity>(demand);
		while (pending.TryDequeue(out var identity))
		{
			if (!seen.Add(identity))
				continue;

			if (!MatchesSubject(_candidates.GetValueOrDefault(identity))
				|| !MatchesSubject(_childDestructors.GetValueOrDefault(identity))
				|| !MatchesSubject(_consoleWrites.GetValueOrDefault(identity))
				|| !MatchesSubject(_returnBodies.GetValueOrDefault(identity)))
				return false;
		}

		return true;

		bool MatchesSubject(MirBody? subject)
		{
			if (subject is null)
				return true;

			if (!definitions.TryGetValue(subject.Signature.Callable, out var actual)
				|| !ReferenceEquals(subject.SourceRevision, actual.SourceRevision)
				|| !ReferenceEquals(subject.Signature, actual.Signature))
				return false;

			foreach (var dependency in PreparedDependencyGraph.CaptureRequests(subject))
			{
				if (dependency.Kind != PreparedDependencyKind.GlobalStorage)
					pending.Enqueue(dependency.Target);
			}

			return true;
		}
	}

	/// <summary>
	/// Evidence belongs to the exact immutable checked publication, not
	/// a reconstructed body with the same signature or revision label.
	/// </summary>
	internal bool AppliesTo(HirBody body)
	{
		return ReferenceEquals(_sources.GetValueOrDefault(body.Revision), body);
	}

	/// <summary>
	/// Binds existing definition evidence to the exact provisional or
	/// finalized inference caller. The caller is not added to the set
	/// of proved definitions and cannot supply its own effect summary.
	/// Only the ordinary graph verification may consume this evidence.
	/// </summary>
	internal MirCallEffects ForBackingInferenceCaller(HirBody caller)
	{
		return new MirCallEffects(_candidates, _childDestructors, _consoleWrites, _sources.SetItem(caller.Revision, caller),
			_writes, _accesses, _results, _nonRetaining, _returnBodies, _returnOrigins, _independentLowering);
	}

	/// <summary>
	/// Independent definition-level alias proof over the actual closed
	/// implementation and its dependencies. All external memory accesses
	/// must be based on the same original mutable reference parameter,
	/// with at least one possible write. Missing callees remain opaque.
	/// </summary>
	internal int? ProveDefinitionNoAlias(HirBody body)
	{
		var identity = body.Signature.Callable;
		if (!AppliesTo(body) || !_candidates.TryGetValue(identity, out var graph) || !ReferenceEquals(graph.SourceRevision, body.Revision)
			|| graph.Receiver is not null || graph.DestructorOwner is not null
			|| !graph.Signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			|| !graph.GlobalStorage.IsEmpty || !graph.CleanupActions.IsEmpty
			|| graph.Scopes.Any(scope => scope.IsUnsafe || !scope.OwnedCleanup.IsEmpty)
			|| graph.ExitCleanup.Values.Any(owners => !owners.IsEmpty)
			|| graph.Locals.Any(local => local.IsHeapAllocated)
			|| _writes[identity].Count != 1)
			return null;

		var parameter = _writes[identity].Single();
		if (!_accesses[identity].SetEquals(_writes[identity])
			|| graph.Signature.Parameters[parameter].PassingMode != HirPassingMode.MutableReference)
			return null;

		// Callbacks, indirect calls, intrinsics, native/foreign boundaries and
		// hidden capture effects cannot inherit a definition proof from a
		// nominal signature. Reject the whole closed subset if any is present.
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		if (instructions.Any(instruction => instruction is MirDelegateInvoke or MirFunctionDelegate or MirBoundMethodDelegate
			or MirLambda or MirIntrinsic or MirNativeInvoke or MirInlineAsm or MirFormatSink or MirFormatText or MirFormatPart))
			return null;
		if (instructions.OfType<MirInvoke>().Any(call => !Matches(_candidates, call)))
			return null;

		// The independent graph already passed symbolic verification
		// and elaboration without inferred effects. Recheck the actual
		// final graph under the evidence consumed by this ABI decision.
		return MirSemanticVerifier.IsValid(graph, this) ? parameter : null;
	}

	/// <summary>
	/// Evidence applies only to a caller from the analyzed source
	/// publication and to the exact selected callable and signature.
	/// A spelling, scalar argument list or native ABI is not evidence.
	/// </summary>
	internal bool PreservesLocalFacts(MirBody caller, MirInvoke call)
	{
		return WrittenParameters(caller, call) is { IsEmpty: true };
	}

	/// <summary>
	/// A known safe callback preserves caller storage only with an exact
	/// formation, an unexposed descriptor slot and verified body evidence.
	/// A nominal delegate signature alone establishes no effect guarantee.
	/// </summary>
	internal bool PreservesLocalFacts(MirBody caller, MirDelegateInvoke callback, MirReferenceOrigins origins)
	{
		if (!_sources.ContainsKey(caller.SourceRevision)
			|| ResolveCallback(caller, callback) is not { } resolved || origins.ExposedStorage.Overlaps(resolved.Slots))
			return false;

		if (resolved.Formation is MirLambda lambda)
		{
			var implementation = lambda.Implementation;
			return HirOrigin.IsGeneratedFrom(implementation.LambdaOrigin, lambda.Origin,
					HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody)
				&& MirSemanticVerifier.IsValid(implementation)
				&& MatchesCaptureContext(caller, callback, lambda, origins)
				&& IsCandidate(implementation, allowLambda: true)
				&& DirectWrites(implementation).IsEmpty
				&& implementation.Blocks.SelectMany(block => block.Instructions).All(instruction => instruction switch
				{
					MirInvoke call => Matches(_candidates, call)
						&& _writes[call.Selection.Signature.Callable].All(ordinal => ParameterTarget(implementation, call, ordinal) == -1),
					MirDelegateInvoke => false,
					_ => true
				});
		}

		return ForwardedCall(resolved.Formation) is { } target && Matches(_candidates, target)
			&& _writes[target.Selection.Signature.Callable].IsEmpty;
	}

	/// <summary>
	/// Checks the actual detached snapshots and read-only loans.
	/// The evaluated callable must retain exactly the expected live local
	/// roots for reference captures. No mutable capture or opaque alias
	/// acquires a preserving summary from the nominal delegate signature.
	/// </summary>
	private static bool MatchesCaptureContext(MirBody caller, MirDelegateInvoke callback, MirLambda lambda, MirReferenceOrigins origins)
	{
		var slots = lambda.Implementation.CaptureSlots;
		if (lambda.Captures.IsDefault || slots.Length != lambda.Captures.Length)
			return false;

		var roots = ImmutableHashSet.CreateBuilder<HirLocalId>();
		for (var index = 0; index < slots.Length; index++)
		{
			var slot = slots[index];
			var capture = Instruction(caller, lambda.Captures[index]);
			if (!HirCopyableCallValue.SupportsDetachedStorage(slot.Type, caller.StorageShapes)
				|| !HirCopyableCallValue.SupportsDetachedStorage(slot.Type, lambda.Implementation.StorageShapes))
				return false;

			if (slot.Mode == LambdaCaptureMode.Ref)
			{
				if (capture is not MirBorrow { IsMutable: false } borrow || !borrow.Type.MatchesReference(slot.Type, false)
					|| MirDirectPlace.Resolve(caller, borrow.Place) is not { Projections.IsEmpty: true } direct
					|| !direct.RootType.Equals(slot.Type))
					return false;

				roots.Add(direct.Local);
			}
			else if (slot.Mode is not (LambdaCaptureMode.Default or LambdaCaptureMode.Move)
				|| capture is not MirRead read || !read.Type.Equals(slot.Type)
				|| Instruction(caller, read.Place) is not MirLocalAddress)
			{
				return false;
			}
		}

		if (roots.Count == 0)
			return true;

		return origins.Values.TryGetValue(callback.Callable, out var fact)
			&& fact.IsComplete && !fact.MayBeExpired && fact.Roots.SetEquals(roots);
	}

	/// <summary>
	/// Resolves the actual evaluated delegate from a same-block immutable
	/// local initialization. Parameters, globals, mutable slots, copied
	/// handles and joined definitions deliberately remain unknown.
	/// The caller's flow must additionally exclude descriptor exposure.
	/// </summary>
	private static (ImmutableHashSet<HirLocalId> Slots, MirValueInstruction Formation)? ResolveCallback(MirBody body, MirDelegateInvoke callback)
	{
		if (ResolveSameBlockCallback(body, callback) is { } local)
			return (ImmutableHashSet.Create(local.Slot), local.Formation);

		return ResolveFreeFunctionCopy(body, callback);
	}

	/// <summary>
	/// Free-function delegates carry no captured context. Follow their
	/// actual immutable descriptor copies across dominating definitions,
	/// checking every source slot for exposure at the flow consumer.
	/// A repeated cross-block storage activation, ambiguous initializer
	/// or mutable slot cannot authorize a target.
	/// </summary>
	private static (ImmutableHashSet<HirLocalId> Slots, MirValueInstruction Formation)? ResolveFreeFunctionCopy(MirBody body, MirDelegateInvoke callback)
	{
		if (body.AllowsUnsafe || body.Scopes.Any(scope => scope.IsUnsafe)
			|| callback.NativeAbi is not null || callback.Selection.IsNative || !callback.Selection.IsDelegate
			|| callback.Selection.DelegateGlobal is not null
			|| body.StorageShapes.GetValueOrDefault(callback.Selection.Signature.Callable) is not HirDelegateShape { NativeAbi: null } shape
			|| !MirTypeContracts.MatchesDelegateSignature(shape, callback.Selection.Signature)
			|| MirControlFlow.Create(body) is not { } flow)
			return null;

		var invocationBlock = body.Blocks.SingleOrDefault(block => block.Instructions.Any(instruction => ReferenceEquals(instruction, callback)));
		if (invocationBlock is null)
			return null;

		var use = new MirValueId(invocationBlock.Id, invocationBlock.Instructions.IndexOf(callback));
		var operand = callback.Callable;
		var slots = ImmutableHashSet.CreateBuilder<HirLocalId>();
		while (Before(operand, use))
		{
			if (Instruction(body, operand) is MirFunctionDelegate formation && formation.Type.Equals(shape.Type)
				&& MirTypeContracts.MatchesDelegateSignature(shape, formation.Target))
				return (slots.ToImmutable(), formation);

			if (Instruction(body, operand) is not MirRead read || !read.Type.Equals(shape.Type)
				|| Instruction(body, read.Place) is not MirLocalAddress address || !address.Type.Equals(shape.Type)
				|| body.Locals[address.Local.Ordinal] is not { IsParameter: false, IsMutable: false, IsHeapAllocated: false }
				|| !slots.Add(address.Local))
				return null;

			var activations = body.Blocks.SelectMany(block => block.Instructions.Select((instruction, ordinal) => (block.Id, ordinal, instruction)))
				.Where(entry => entry.instruction is MirStorageBegin begin && begin.Local == address.Local).ToArray();
			var initializers = body.Blocks.SelectMany(block => block.Instructions.Select((instruction, ordinal) => (block.Id, ordinal, instruction)))
				.Where(entry => entry.instruction is MirInitialize initialize && initialize.Local == address.Local).ToArray();
			if (activations.Length != 1 || initializers.Length != 1)
				return null;

			var activation = new MirValueId(activations[0].Id, activations[0].ordinal);
			var initialization = new MirValueId(initializers[0].Id, initializers[0].ordinal);
			var addressPosition = new MirValueId(read.Place.Block, read.Place.Ordinal);
			var initializer = (MirInitialize)initializers[0].instruction;
			if (!Before(activation, initialization) || !Before(initialization, addressPosition) || !Before(addressPosition, operand)
				|| !Before(initializer.Value, initialization) || CanReactivate(activation.Block))
				return null;

			operand = initializer.Value;
			use = initialization;
		}

		return null;

		bool Before(MirValueId definition, MirValueId consumer)
		{
			return ReferenceEquals(definition.Block.Revision, body.Revision) && ReferenceEquals(consumer.Block.Revision, body.Revision)
				&& (definition.Block == consumer.Block ? definition.Ordinal < consumer.Ordinal : flow.Dominates(definition.Block, consumer.Block));
		}

		bool CanReactivate(MirBlockId activation)
		{
			var pending = new Queue<MirBlockId>(MirControlFlow.Successors(body.Blocks[activation.Ordinal].Terminator).Select(edge => edge.Target));
			var seen = new HashSet<MirBlockId>();
			while (pending.TryDequeue(out var next))
			{
				if (next == activation)
					return true;

				if (!seen.Add(next))
					continue;

				foreach (var edge in MirControlFlow.Successors(body.Blocks[next.Ordinal].Terminator))
				{
					pending.Enqueue(edge.Target);
				}
			}

			return false;
		}
	}

	/// <summary>
	/// Captured callback contexts retain the original same-block proof.
	/// It does not infer their environment identity across copies or
	/// repeated activations from a nominal delegate signature.
	/// </summary>
	private static (HirLocalId Slot, MirValueInstruction Formation)? ResolveSameBlockCallback(MirBody body, MirDelegateInvoke callback)
	{
		if (body.AllowsUnsafe || body.Scopes.Any(scope => scope.IsUnsafe)
			|| callback.NativeAbi is not null || callback.Selection.IsNative || !callback.Selection.IsDelegate
			|| callback.Selection.DelegateGlobal is not null
			|| body.StorageShapes.GetValueOrDefault(callback.Selection.Signature.Callable) is not HirDelegateShape { NativeAbi: null } shape
			|| !MirTypeContracts.MatchesDelegateSignature(shape, callback.Selection.Signature)
			|| Instruction(body, callback.Callable) is not MirRead read
			|| read.Place.Block != callback.Callable.Block || Instruction(body, read.Place) is not MirLocalAddress address
			|| !read.Type.Equals(shape.Type) || !address.Type.Equals(shape.Type)
			|| body.Locals[address.Local.Ordinal] is not { IsParameter: false, IsMutable: false, IsHeapAllocated: false })
			return null;

		var instructions = body.Blocks[callback.Callable.Block.Ordinal].Instructions;
		if (instructions.IndexOf(callback) <= callback.Callable.Ordinal)
			return null;

		// A same-block storage activation followed by initialization
		// establishes this instance even when the block executes in a loop.
		for (var index = read.Place.Ordinal - 1; index >= 0; index--)
		{
			if (instructions[index] is MirStorageBegin begin && begin.Local == address.Local)
				return null;

			if (instructions[index] is not MirInitialize initialize || initialize.Local != address.Local)
				continue;

			if (initialize.Value.Block != callback.Callable.Block || initialize.Value.Ordinal >= index
				|| Instruction(body, initialize.Value) is not MirValueInstruction formation || !formation.Type.Equals(shape.Type)
				|| !instructions.Take(initialize.Value.Ordinal).OfType<MirStorageBegin>().Any(storage => storage.Local == address.Local))
				return null;

			return formation switch
			{
				MirFunctionDelegate function when MirTypeContracts.MatchesDelegateSignature(shape, function.Target) => (address.Local, formation),
				MirBoundMethodDelegate method when !method.Target.Parameters.IsEmpty
					&& method.Target.Parameters[0].PassingMode == HirPassingMode.ReadOnlyReference
					&& MirTypeContracts.MatchesDelegateSignature(shape, method.Target with { Parameters = method.Target.Parameters.RemoveAt(0) }) => (address.Local, formation),
				MirLambda lambda when MirTypeContracts.MatchesDelegateSignature(shape, lambda.Implementation.Signature) => (address.Local, formation),
				_ => null
			};
		}

		return null;
	}

	/// <summary>
	/// Consumes the verified forwarding body rather than equating a nominal
	/// delegate type with a concrete function. The receiver, if any, belongs
	/// to the captured context, not the delegate's declared argument vector.
	/// </summary>
	private static MirInvoke? ForwardedCall(MirValueInstruction formation)
	{
		var thunk = formation switch
		{
			MirFunctionDelegate function => function.Thunk,
			MirBoundMethodDelegate method => method.Thunk,
			_ => null
		};
		var signature = formation switch
		{
			MirFunctionDelegate function => function.Target,
			MirBoundMethodDelegate method => method.Target,
			_ => null
		};
		if (thunk is null || signature is null || thunk.ForwardingThunk is not { } forwarding
			|| !forwarding.DelegateType.Equals(formation.Type) || !forwarding.Target.Callable.Equals(signature.Callable)
			|| !forwarding.Target.ReturnType.Equals(signature.ReturnType) || !forwarding.Target.Parameters.SequenceEqual(signature.Parameters)
			|| forwarding.ContextReceiver.HasValue != (formation is MirBoundMethodDelegate)
			|| !MirSemanticVerifier.IsValid(thunk))
			return null;

		return thunk.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).Single();
	}

	/// <summary>
	/// The closed scalar source family admits local free-function
	/// callbacks transitively. Its operation whitelist prevents exposing
	/// the delegate slot, and value-only scalar signatures cannot map
	/// writes to a caller parameter. Other contexts use the flow proof.
	/// </summary>
	private static bool MatchesClosedFunctionCallback(IReadOnlyDictionary<TypeIdentity, MirBody> candidates, MirBody body, MirDelegateInvoke callback)
	{
		return ResolveCallback(body, callback) is { Formation: MirFunctionDelegate function }
			&& function.Target.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type))
			&& ForwardedCall(function) is { Receiver: null } call && Matches(candidates, call);
	}

	/// <summary>
	/// Null is an opaque call; an empty set preserves caller storage.
	/// A nonempty set permits targeted invalidation of evaluated arguments.
	/// </summary>
	internal ImmutableHashSet<int>? WrittenParameters(MirBody caller, MirInvoke call)
	{
		if (!_sources.ContainsKey(caller.SourceRevision))
			return null;

		if (Matches(_candidates, call))
			return _writes[call.Selection.Signature.Callable];

		return Matches(_returnBodies, call) ? ImmutableHashSet<int>.Empty : null;
	}

	/// <summary>
	/// Instantiates the result's verified dependencies using the actual
	/// evaluated receiver and arguments, before any caller-side effect
	/// invalidation. This is neither an escape permission nor a
	/// backing-preservation/non-retention guarantee.
	/// </summary>
	internal MirOriginFact? ReturnOrigin(MirBody caller, MirInvoke call, MirReferenceOrigins origins)
	{
		return _sources.ContainsKey(caller.SourceRevision) && Matches(_returnBodies, call)
			&& _returnOrigins.TryGetValue(call.Selection.Signature.Callable, out var fact)
			? MirReturnedOrigins.Instantiate(caller, call, origins, fact) : null;
	}

	/// <summary>
	/// The existing closed return proof has no externally published
	/// retention. For a direct reference result, expose its finite
	/// formal dependencies to the release-only complete-use graph.
	/// Receiver and composite result mappings require a separate proof;
	/// an incomplete formal set cannot authorize loan confinement.
	/// </summary>
	internal ImmutableHashSet<int>? ReturnedReferenceParameters(MirBody caller, MirInvoke call)
	{
		if (!_sources.ContainsKey(caller.SourceRevision) || call.Receiver is not null
			|| call.Selection.ReceiverParameterCount != 0 || !Matches(_returnBodies, call)
			|| caller.StorageShapes.GetValueOrDefault(call.Type) is not HirReferenceShape
			|| !_returnOrigins.TryGetValue(call.Selection.Signature.Callable, out var fact)
			|| !fact.IsComplete || !fact.HasCompleteBackingOrigins || fact.MayBeExpired || fact.Roots.IsEmpty)
			return null;

		var target = _returnBodies[call.Selection.Signature.Callable];
		if (fact.Roots.Any(root => !ReferenceEquals(root.Revision, target.SourceRevision)
			|| root.Ordinal < 0 || root.Ordinal >= call.Arguments.Length
			|| target.Signature.Parameters[root.Ordinal].PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
			|| caller.StorageShapes.GetValueOrDefault(call.Selection.Signature.Parameters[root.Ordinal].Type) is not HirReferenceShape))
			return null;

		return fact.Roots.Select(root => root.Ordinal).ToImmutableHashSet();
	}

	/// <summary>
	/// Returns precise ordinary outcome alternatives only when both
	/// canonical Result variants have independently verified coverage.
	/// The ordinary may-write summary still includes all reachable effects,
	/// including paths that trap or never return.
	/// </summary>
	internal MirResultWriteEffects? ResultWrites(MirBody caller, MirInvoke call)
	{
		return WrittenParameters(caller, call) is not null
			? _results.GetValueOrDefault(call.Selection.Signature.Callable) : null;
	}

	private static MirResultWriteEffects? ComputeResultWrites(MirBody body, IReadOnlyDictionary<TypeIdentity, ImmutableHashSet<int>> writes)
	{
		if (body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is not HirResultShape result)
			return null;

		var worklist = new FlowWorklist<MirBlockId, ImmutableHashSet<int>>((previous, next) =>
		{
			var joined = previous.Union(next);
			return previous.SetEquals(joined) ? previous : joined;
		});
		worklist.TryPropagate(body.Entry, ImmutableHashSet<int>.Empty);
		var ok = ImmutableHashSet<int>.Empty;
		var err = ImmutableHashSet<int>.Empty;
		var sawOk = false;
		var sawErr = false;
		while (worklist.TryDequeue(out var id))
		{
			var block = body.Blocks[id.Ordinal];
			var reachableWrites = worklist.States[id];
			foreach (var instruction in block.Instructions)
			{
				switch (instruction)
				{
					case MirStore store when PlaceTarget(body, store.Place) is { } parameter && parameter >= 0:
						reachableWrites = reachableWrites.Add(parameter);
						break;

					case MirInvoke call:
						foreach (var ordinal in writes[call.Selection.Signature.Callable])
						{
							var target = ParameterTarget(body, call, ordinal);
							if (target is >= 0)
								reachableWrites = reachableWrites.Add(target.Value);
						}

						break;
				}
			}

			if (block.Terminator is MirReturn returned)
			{
				// Transported or merged result tags are not assumed to
				// be known. Fall back to the joined summary for them.
				if (returned.Value is not { } value || Instruction(body, value) is not MirResultValue formed
					|| !formed.Type.Equals(result.Type))
					return null;

				if (formed.VariantOrdinal == result.Ok.Ordinal)
				{
					sawOk = true;
					ok = ok.Union(reachableWrites);
				}
				else if (formed.VariantOrdinal == result.Err.Ordinal)
				{
					sawErr = true;
					err = err.Union(reachableWrites);
				}
				else
				{
					return null;
				}
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				worklist.TryPropagate(edge.Target, reachableWrites);
			}
		}

		return sawOk && sawErr ? new MirResultWriteEffects(result.Type, ok, err) : null;
	}

	/// <summary>
	/// A verified scalar-field destructor may read or write only its
	/// own receiver or private scalar storage. The surrounding cleanup
	/// operation still discharges the actual owner; this proof concerns
	/// additional effects on external storage, not drop authority.
	/// </summary>
	internal bool DestructorPreservesExternalFacts(MirBody caller, MirDropStep step)
	{
		if (!_sources.ContainsKey(caller.SourceRevision) || step.Kind != MirDropStepKind.InvokeDestructor
			|| step.Callable is not { } callable || !_candidates.TryGetValue(callable, out var target)
			|| !Equals(target.DestructorOwner, step.Type) || !HasScalarDestructorShape(target, step.Type)
			|| caller.StorageShapes.GetValueOrDefault(step.Type) is not HirStructShape shape
			|| !Equals(shape.Destructor, callable)
			|| !shape.Fields.SequenceEqual(((HirStructShape)target.StorageShapes[step.Type]).Fields))
			return false;

		return _writes[callable].All(ordinal => ordinal == 0);
	}

	/// <summary>
	/// Proves that the checked user body leaves the receiver's child owners
	/// available on every normal exit. Only independent fresh local owners
	/// and checked child replacements have additional cleanup authority.
	/// Raw access and reference publication remain excluded. Closed
	/// scalar void calls preserve child responsibility without receiving
	/// cleanup authority. Primitive console formatting is admitted without
	/// granting external purity.
	/// A direct runtime wrapper additionally requires the checked definition
	/// and the compiler's existing console runtime boundary.
	/// </summary>
	internal static bool PreservesDestructorChildren(HirBody source, MirCallEffects? effects = null)
	{
		return source.DestructorOwner is not null
			&& MirLowerer.Lower(new HirConcreteBody(source), effects) is MirLoweredBody lowered
			&& PreservesDestructorChildren(lowered.Body, effects);
	}

	/// <summary>
	/// Identifies the scalar SDK wrapper of the compiler's existing console
	/// runtime sink. Check the actual complete verified body, not the spelling
	/// of a call at the use site. Only the fixed int format and the exact
	/// selected SDK CRT declaration are supported. There is no arbitrary FFI
	/// purity, noalias, or retention summary here.
	/// </summary>
	private static bool IsRuntimeConsoleWrite(BindingContext context, FunctionDeclarationSyntax declaration, FunctionSymbol symbol, MirBody graph)
	{
		if (symbol.DeclaringUnit is not { } unit || unit.Context.Origin != SourceOrigin.SystemSdk
			|| unit.NamespaceDeclaration?.Name != "System.Console" || declaration.Name is not ("Write" or "WriteLine")
			|| symbol.IsUnsafeBody || symbol.SafetyTier != SafetyTier.Safe || symbol.IsVariadic
			|| graph.Receiver is not null || graph.AllowsUnsafe || graph.NativeExport is not null
			|| graph.Signature.Parameters.Length != 1 || graph.Locals.Length != 1
			|| graph.Signature.Parameters[0] is not { PassingMode: HirPassingMode.Value, Default: null } parameter
			|| !parameter.Type.Equals(TypeSymbol.Int.Identity) || !graph.Signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			|| !graph.GlobalStorage.IsEmpty || !graph.CleanupActions.IsEmpty || !graph.ExitCleanup.IsEmpty
			|| context.Globals.Lookup("printf") is not FunctionSymbol
			{
				IsExtern: true, IsVariadic: true, LibraryName: null,
				ImportName: null, CallingConvention: "C"
			} runtime || !ReferenceEquals(runtime.DeclaringUnit, unit))
			return false;

		// The same CRT symbol is used by the compiler-generated console
		// sink. A competing source export/import is not that runtime binding.
		if (context.DeclaredFunctionSymbols.Values.Any(candidate => candidate.IsExported && candidate.ExposeName == "printf")
			|| context.OverloadedFunctions.Values.SelectMany(candidates => candidates).Any(candidate => !ReferenceEquals(candidate, runtime)
				&& candidate.IsExtern && (candidate.ImportName ?? candidate.Name) == "printf"))
			return false;

		// The foreign invocation must be explicitly authorized by a
		// lexical unsafe scope inside an otherwise safe wrapper. Check
		// the entire linear control path, not just the native call site.
		if (graph.Blocks.Length != 3 || graph.Scopes.Length != 2
			|| graph.Scopes.Any(scope => !scope.OwnedCleanup.IsEmpty)
			|| graph.Scopes.SingleOrDefault(scope => scope.IsUnsafe) is not { } nativeScope
			|| nativeScope.Parent != graph.RootScope)
			return false;

		var entry = graph.Blocks[graph.Entry.Ordinal];
		if (entry.Scope != graph.RootScope || !entry.Instructions.IsEmpty || entry.Terminator is not MirGoto enter)
			return false;

		var invoke = graph.Blocks[enter.Edge.Target.Ordinal];
		if (invoke.Scope != nativeScope.Id || invoke.Terminator is not MirGoto leave)
			return false;

		var exit = graph.Blocks[leave.Edge.Target.Ordinal];
		if (exit.Scope != graph.RootScope || !exit.Instructions.IsEmpty || exit.Terminator is not MirReturn { Value: null })
			return false;

		var instructions = invoke.Instructions;
		var expectedFormat = declaration.Name == "WriteLine" ? "%d\n" : "%d";
		if (instructions.Length is not (4 or 5)
			|| instructions.Any(instruction => instruction is not (MirStringConstant or MirLocalAddress or MirRead or MirNativeInvoke or MirRawCast))
			|| instructions.OfType<MirNativeInvoke>().SingleOrDefault() is not { } call
			|| !call.Selection.Signature.Callable.Equals(context.GetSelectedCallableIdentity(runtime))
			|| !call.Type.Equals(TypeSymbol.Void.Identity) || !call.Selection.IsVariadic || call.Arguments.Length != 2
			|| !MatchesFormat(graph, call.Arguments[0], expectedFormat)
			|| Instruction(graph, call.Arguments[1]) is not MirRead read || !read.Type.Equals(TypeSymbol.Int.Identity)
			|| Instruction(graph, read.Place) is not MirLocalAddress address || address.Local != graph.Locals[0].Id)
			return false;

		return true;

		static bool MatchesFormat(MirBody graph, MirValueId argument, string expected)
		{
			return Instruction(graph, argument) switch
			{
				MirStringConstant format => format.Value == expected,
				MirRawCast { Kind: HirRawCastKind.Reinterpret, SourceType: { Primitive: PrimitiveKind.String } sourceType } cast
					when cast.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity)
						&& Instruction(graph, cast.Operand) is MirStringConstant format => format.Value == expected,
				_ => false
			};
		}
	}

	/// <summary>
	/// A verified SDK console wrapper receives only a scalar snapshot,
	/// never a pending resource, local backing or callback. This is
	/// separate from the closed definition and may-write summaries:
	/// ordinary external facts still follow the opaque-effect path.
	/// </summary>
	internal bool ProvesScalarConsoleCall(MirBody body, MirInvoke call)
	{
		return _sources.ContainsKey(body.SourceRevision) && Matches(_consoleWrites, call);
	}

	/// <summary>
	/// A closed scalar or void call may receive scalar snapshots or loans
	/// of scalar payloads. A selected instance method may also observe or
	/// mutate a still-live scalar-field child through its ordinary receiver.
	/// The pending parent itself and ownership-changing callees remain excluded.
	/// </summary>
	private bool PreservesReceiverAtClosedCall(MirBody body, MirInvoke call)
	{
		if (!(ScalarPrimitiveFacts.IsScalar(call.Type) || call.Type.Equals(TypeSymbol.Void.Identity))
			|| !ProvesBackingPreservingCall(body, call) || !IsLocalOperation(body, call))
			return false;

		if (call.Receiver is { } receiver && !IsClosedDestructorChildReceiver(body, call, receiver))
			return false;

		return call.Selection.Signature.Parameters.All(parameter =>
			parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type)
			|| parameter.PassingMode is HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference
				&& body.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference
				&& ScalarPrimitiveFacts.IsScalar(reference.Referent));
	}

	/// <summary>
	/// Checks the evaluated projection of a live child, not the spelling
	/// of the receiver. The pending parent cannot be passed as a receiver.
	/// The selected method must have the same finite scalar-field shape
	/// in its independently verified definition.
	/// </summary>
	private bool IsClosedDestructorChildReceiver(MirBody body, MirInvoke call, MirPlaceId receiver)
	{
		if (Instruction(body, receiver) is not MirFieldAddress field || PlaceTarget(body, receiver) != 0
			|| field.Type.Equals(body.DestructorOwner)
			|| body.StorageShapes.GetValueOrDefault(field.Type) is not HirStructShape actual
			|| !actual.Fields.All(member => ScalarPrimitiveFacts.IsScalar(member.Type))
			|| !_candidates.TryGetValue(call.Selection.Signature.Callable, out var target)
			|| target.Receiver is null
			|| target.StorageShapes.GetValueOrDefault(field.Type) is not HirStructShape expected)
			return false;

		return Equals(actual.Destructor, expected.Destructor)
			&& actual.IsSequentialLayout == expected.IsSequentialLayout
			&& actual.Fields.SequenceEqual(expected.Fields);
	}

	/// <summary>
	/// Identifies a direct, writable logical child of the actual
	/// destructor receiver. An alias or a nested owning projection
	/// cannot establish the whole-live receiver entry invariant.
	/// </summary>
	internal static bool IsDestructorChildReplacementPlace(MirBody body, MirPlaceId place)
	{
		return body.DestructorOwner is { } owner && body.Receiver is { } receiver
			&& Instruction(body, place) is MirFieldAddress { IsWritable: true } field
			&& Instruction(body, field.Receiver) is MirDereferenceAddress { IsWritable: true } parent
			&& parent.Type.Equals(owner)
			&& Instruction(body, parent.Reference) is MirRead reference
			&& Instruction(body, reference.Place) is MirLocalAddress slot && slot.Local == receiver
			&& !field.Type.Equals(owner)
			&& body.StorageShapes.GetValueOrDefault(field.Type) is HirStructShape { Destructor: not null } leaf
			&& leaf.Fields.All(member => ScalarPrimitiveFacts.IsScalar(member.Type));
	}

	/// <summary>
	/// Old-child destruction and fresh RHS production must have actual
	/// local definitions with matching leaf shape and closed effects.
	/// Nominal identity alone excludes neither reentry nor retention.
	/// </summary>
	private bool PreservesReceiverAtChildReplacement(MirBody body, MirBeginReplacement replacement)
	{
		if (!_sources.ContainsKey(body.SourceRevision)
			|| !IsDestructorChildReplacementPlace(body, replacement.Destination)
			|| replacement.PreviousState != DestinationOwnershipState.WholeLive
			|| replacement.Cleanup != DestinationCleanupPlan.WholeLive
			|| Instruction(body, replacement.Destination) is not MirFieldAddress field
			|| Instruction(body, replacement.Staged) is not MirValueInstruction fresh || !fresh.Type.Equals(field.Type)
			|| body.StorageShapes.GetValueOrDefault(field.Type) is not HirStructShape actual
			|| !Equals(actual.Destructor, replacement.Destructor))
			return false;

		return PreservesReceiverAtIndependentValue(body, fresh);
	}

	/// <summary>
	/// An independent local drop or checked child replacement invokes
	/// the same finite leaf contract. The leaf proof cannot recursively
	/// admit independent owners of its own or delegate receiver authority.
	/// </summary>
	private bool PreservesReceiverAtLeafDrop(MirBody body, TypeIdentity type)
	{
		if (!_sources.ContainsKey(body.SourceRevision) || type.Equals(body.DestructorOwner)
			|| body.StorageShapes.GetValueOrDefault(type) is not HirStructShape { Destructor: { } callable } actual
			|| !actual.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
		{
			return false;
		}

		var definitions = _sourcesByCallable.Value[callable].Where(source => Equals(source.DestructorOwner, type)).Take(2).ToArray();
		if (definitions.Length != 1
			|| definitions[0].StorageShapes.GetValueOrDefault(type) is not HirStructShape expected
			|| !Equals(actual.Destructor, expected.Destructor) || actual.IsSequentialLayout != expected.IsSequentialLayout
			|| !actual.Fields.SequenceEqual(expected.Fields)
			|| _independentLowering.Lower(definitions[0]) is not MirLoweredBody lowered
			|| !HasScalarDestructorShape(lowered.Body, type))
		{
			return false;
		}

		if (!IsCandidate(lowered.Body, allowChildDestructor: true, childEffects: this))
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Proves that an independent value is freshly formed and that its
	/// eventual drop cannot observe the enclosing destroying receiver.
	/// Factory authority is separate from general callable effect summaries.
	/// </summary>
	private bool PreservesReceiverAtIndependentValue(MirBody body, MirValueInstruction value)
	{
		if (!PreservesReceiverAtLeafDrop(body, value.Type))
			return false;

		if (value is MirStructValue)
			return true;

		return value is MirInvoke call && ProvesFreshFactory(body, call);
	}

	/// <summary>
	/// Validates every selected owning-result producer before admitting
	/// the outer call. A returned factory result is still one staged
	/// owner; it is not a scalar non-retention summary. Reject recursive
	/// producer cycles conservatively and reuse completed definitions
	/// within this proof, without recursive CLR stack growth.
	/// </summary>
	private bool ProvesFreshFactory(MirBody caller, MirInvoke call)
	{
		var active = new HashSet<TypeIdentity>();
		var proved = new HashSet<TypeIdentity>();
		var pending = new Stack<(MirBody Caller, MirInvoke Call, bool Complete)>();
		pending.Push((caller, call, false));
		while (pending.TryPop(out var request))
		{
			var identity = request.Call.Selection.Signature.Callable;
			if (request.Complete)
			{
				active.Remove(identity);
				proved.Add(identity);
				continue;
			}

			// Validate every invocation's signature and storage contract,
			// including calls to a definition already visited in this proof.
			if (ResolveFreshFactory(request.Caller, request.Call) is not { } source)
				return false;

			if (proved.Contains(identity))
				continue;

			if (!active.Add(identity)
				|| _independentLowering.Lower(source) is not MirLoweredBody lowered
				|| !TryCollectFreshFactoryCalls(lowered.Body, request.Call.Type, out var dependencies))
				return false;

			pending.Push((request.Caller, request.Call, true));
			foreach (var dependency in dependencies)
			{
				pending.Push((lowered.Body, dependency, false));
			}
		}

		return true;
	}

	/// <summary>
	/// Resolves one exact local source subject with the same scalar-only
	/// calling contract and complete resource shape as the staged result.
	/// No receiver, reference argument, native or indirect trust is used.
	/// </summary>
	private HirBody? ResolveFreshFactory(MirBody body, MirInvoke call)
	{
		if (!_sources.ContainsKey(body.SourceRevision) || call.Receiver is not null
			|| call.Selection is not { Kind: CallableKind.Free, IsNative: false, IsDelegate: false, IsVariadic: false, Intrinsic: null, Receiver: null }
			|| !IsLocalOperation(body, call)
			|| !call.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type)))
			return null;

		var sources = _sourcesByCallable.Value[call.Selection.Signature.Callable].Take(2).ToArray();
		if (sources.Length != 1 || sources[0] is not { Receiver: null, DestructorOwner: null, ConstructorOwner: null } source
			|| source.AllowsUnsafe || source.NativeExport is not null || source.LambdaOrigin is not null || source.ForwardingThunk is not null
			|| !source.Signature.ReturnType.Equals(call.Type) || !Equals(source.Signature.ReturnArrayState, call.Selection.Signature.ReturnArrayState)
			|| !source.Signature.Parameters.SequenceEqual(call.Selection.Signature.Parameters)
			|| body.StorageShapes.GetValueOrDefault(call.Type) is not HirStructShape actual
			|| source.StorageShapes.GetValueOrDefault(call.Type) is not HirStructShape expected
			|| !Equals(actual.Destructor, expected.Destructor) || actual.IsSequentialLayout != expected.IsSequentialLayout
			|| !actual.Fields.SequenceEqual(expected.Fields))
			return null;

		return source;
	}

	/// <summary>
	/// The producer may compute private scalar values and forward an
	/// exact fresh resource on each normal return. It cannot retain an
	/// owning local, discard another owner, read global storage or route
	/// cleanup. The separately verified owning-result call dependencies
	/// are collected only from actual directly returned SSA values.
	/// </summary>
	private bool TryCollectFreshFactoryCalls(MirBody producer, TypeIdentity type, out List<MirInvoke> dependencies)
	{
		dependencies = [];
		if (!producer.GlobalStorage.IsEmpty || !producer.CleanupActions.IsEmpty || !producer.ExitCleanup.IsEmpty
			|| producer.Scopes.Any(scope => scope.IsUnsafe || !scope.OwnedCleanup.IsEmpty)
			|| producer.Locals.Any(local => local.IsHeapAllocated || !ScalarPrimitiveFacts.IsScalar(local.Type)))
			return false;

		var returnedValues = new HashSet<MirInstruction>(ReferenceEqualityComparer.Instance);
		foreach (var returned in producer.Blocks.Select(block => block.Terminator).OfType<MirReturn>())
		{
			if (returned.Value is not { } result || Instruction(producer, result) is not MirValueInstruction fresh
				|| fresh is not (MirStructValue or MirInvoke) || !fresh.Type.Equals(type))
				return false;

			returnedValues.Add(fresh);
		}

		if (returnedValues.Count == 0)
			return false;

		foreach (var block in producer.Blocks)
		{
			if (block.Terminator is not (MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch or MirReturn or MirTrap))
				return false;

			foreach (var instruction in block.Instructions)
			{
				switch (instruction)
				{
					case MirStructValue fresh when returnedValues.Contains(fresh):
						break;

					case MirInvoke dependency when returnedValues.Contains(dependency):
						dependencies.Add(dependency);
						break;

					case MirInvoke helper when helper.Receiver is null && helper.Selection.Kind == CallableKind.Free
						&& (ScalarPrimitiveFacts.IsScalar(helper.Type) || helper.Type.Equals(TypeSymbol.Void.Identity))
						&& helper.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type))
						&& IsLocalOperation(producer, helper) && ProvesBackingPreservingCall(producer, helper):
						break;

					case MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant
						or MirDefaultConstant or MirFormDefault or MirBlockParameter or MirIntegerConvert or MirFloatingConvert
						or MirScalarUnary or MirScalarBinary or MirStorageBegin or MirInitialize or MirLocalAddress or MirRead or MirStore:
						if (!IsLocalOperation(producer, instruction))
							return false;

						break;

					default:
						return false;
				}
			}
		}

		return true;
	}

	/// <summary>
	/// A context-free function delegate can only carry scalar snapshots.
	/// The same verified forwarding thunk and transitive non-retention
	/// evidence used by ordinary calls must identify its actual target.
	/// No owning receiver, reference argument or captured authority is passed.
	/// </summary>
	private bool PreservesReceiverAtFunctionFormation(MirBody body, MirFunctionDelegate formation)
	{
		return _sources.ContainsKey(body.SourceRevision)
			&& formation.Target.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type))
			&& ForwardedCall(formation) is { Receiver: null } target
			&& (ScalarPrimitiveFacts.IsScalar(target.Type) || target.Type.Equals(TypeSymbol.Void.Identity))
			&& ProvesBackingPreservingSelection(target.Selection, hasReceiver: false);
	}

	/// <summary>
	/// Resolve the actual immutable same-block descriptor. The surrounding
	/// local-operation whitelist excludes descriptor exposure, replacement,
	/// and reference-bearing calls, so no additional alias permission follows.
	/// </summary>
	private bool PreservesReceiverAtClosedCallback(MirBody body, MirDelegateInvoke callback)
	{
		return (ScalarPrimitiveFacts.IsScalar(callback.Type) || callback.Type.Equals(TypeSymbol.Void.Identity))
			&& IsLocalOperation(body, callback)
			&& ResolveCallback(body, callback) is { Formation: MirFunctionDelegate formation }
			&& PreservesReceiverAtFunctionFormation(body, formation);
	}

	/// <summary>
	/// Checks authority against the exact published source revision.
	/// </summary>
	internal bool HasDestructorChildAuthority(HirBody body)
	{
		return AppliesTo(body) && _childDestructors.TryGetValue(body.Signature.Callable, out var definition)
			&& ReferenceEquals(definition.SourceRevision, body.Revision);
	}

	/// <summary>
	/// Exports only the common, verified receiver-child projections on
	/// normal exits. LLVM's shared epilogue can consume this finite plan
	/// without selecting child ownership again. A varying exit plan would
	/// require an edge-specific lowering contract instead.
	/// </summary>
	internal ImmutableArray<(int Ordinal, TypeIdentity Type)>? GetDestructorChildPlan(HirBody body)
	{
		if (!HasDestructorChildAuthority(body))
			return null;

		var definition = _childDestructors[body.Signature.Callable];
		var returns = definition.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		if (returns.Length == 0)
			return null;

		var selected = Select(returns[0]);
		if (selected.IsEmpty || returns.Skip(1).Any(returned => !Select(returned).SequenceEqual(selected)))
		{
			return null;
		}

		return selected;

		static ImmutableArray<(int Ordinal, TypeIdentity Type)> Select(MirReturn returned)
		{
			return returned.CleanupOperations.Where(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)
				.Select(operation => (operation.Step.Slot!.Value, operation.Step.Type)).ToImmutableArray();
		}
	}

	/// <summary>
	/// Rechecks the actual user operations independently of the generated
	/// return epilogue. This predicate never grants external-effect purity.
	/// </summary>
	internal static bool PreservesDestructorChildren(MirBody body, MirCallEffects? effects = null)
	{
		if (body.DestructorOwner is not { } owner
			|| body.StorageShapes.GetValueOrDefault(owner) is not HirStructShape structure
			|| !Equals(structure.Destructor, body.Signature.Callable)
			|| !structure.Fields.Any(field => MirTypeContracts.IsOwned(field.Type, body.StorageShapes)))
		{
			return false;
		}

		var candidate = IsCandidate(body, allowChildDestructor: true, childEffects: effects, allowIndependentResources: true);
		return candidate;
	}

	/// <summary>
	/// A caller may discharge its child obligation through the selected
	/// definition only with evidence from this binding universe. The
	/// independently verified epilogue executes inside the definition.
	/// Matching the complete finite receiver shape prevents substitution
	/// of a different child layout or destructor under the same type.
	/// </summary>
	internal bool DestructorDischargesChildren(MirBody caller, TypeIdentity owner, TypeIdentity callable)
	{
		if (!_sources.ContainsKey(caller.SourceRevision)
			|| !_childDestructors.TryGetValue(callable, out var target)
			|| !Equals(target.DestructorOwner, owner))
			return false;

		var matched = new HashSet<TypeIdentity>();
		return MatchesShape(owner);

		bool MatchesShape(TypeIdentity type)
		{
			if (ScalarPrimitiveFacts.IsScalar(type) || type.Equals(TypeSymbol.Void.Identity) || type.Equals(TypeSymbol.String.Identity) || !matched.Add(type))
				return true;

			var actual = caller.StorageShapes.GetValueOrDefault(type);
			var expected = target.StorageShapes.GetValueOrDefault(type);
			return (actual, expected) switch
			{
				(HirStructShape left, HirStructShape right) => Equals(left.Destructor, right.Destructor)
					&& left.IsSequentialLayout == right.IsSequentialLayout && left.Fields.SequenceEqual(right.Fields)
					&& left.Fields.All(field => MatchesShape(field.Type)),
				(HirArrayShape left, HirArrayShape right) => left == right && MatchesShape(left.Element),
				(HirUnionShape left, HirUnionShape right) => left.Variants.SequenceEqual(right.Variants)
					&& left.Variants.All(variant => MatchesShape(variant.Type)),
				(HirOptionShape { IsNpo: false } left, HirOptionShape right) => left == right && MatchesShape(left.Payload),
				(HirResultShape left, HirResultShape right) => left == right
					&& MatchesShape(left.Ok.Payload) && MatchesShape(left.Err.Payload),
				(HirEnumShape left, HirEnumShape right) => left.Storage.Equals(right.Storage)
					&& left.IsFlags == right.IsFlags && left.HasExplicitStorageType == right.HasExplicitStorageType
					&& left.Values.SequenceEqual(right.Values),
				_ => false
			};
		}
	}

	private static bool HasScalarDestructorShape(MirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirStructShape structure
			&& Equals(structure.Destructor, body.Signature.Callable)
			&& structure.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	/// <summary>
	/// The closed scalar operation vocabulary cannot publish a reference
	/// or retain it across the call. Require an exact, ordinary free-call
	/// signature and no possible external writes before admitting a
	/// captured loan argument in the source safety pass.
	/// </summary>
	internal bool ProvesNonRetainingLoanCall(HirCallSelection selection)
	{
		return selection.Signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			&& ProvesBackingPreservingCall(selection) && _writes[selection.Signature.Callable].IsEmpty;
	}

	/// <summary>
	/// A selected closed safe call may read or write scalar payloads
	/// through its parameters, but cannot replace, publish or consume a
	/// reference descriptor or its backing. Scalar results and closed
	/// Result values with scalar or enum payloads carry no returned
	/// retention. This is not a purity proof; callers must
	/// independently establish actual argument provenance.
	/// </summary>
	internal bool ProvesBackingPreservingCall(HirCallSelection selection)
	{
		return selection.Kind == CallableKind.Free && selection.ReceiverParameterCount == 0
			&& ProvesBackingPreservingSelection(selection, hasReceiver: false);
	}

	/// <summary>
	/// Revalidates a backing-preserving invocation against the analyzed
	/// caller publication and its actual receiver convention. The source
	/// overload retains its narrower free-call contract.
	/// </summary>
	internal bool ProvesBackingPreservingCall(MirBody caller, MirInvoke call)
	{
		return _sources.ContainsKey(caller.SourceRevision)
			&& ProvesBackingPreservingSelection(call.Selection, call.Receiver.HasValue);
	}

	/// <summary>
	/// Structural iteration uses the actual selected receiver-only
	/// definitions, including the scalar-field iterator value returned
	/// by GetEnumerator. No name-based or opaque iterator proof is used.
	/// </summary>
	internal bool ProvesBackingPreservingIterator(MirBody caller, MirIteratorInvoke iteration, MirReferenceOrigins origins)
	{
		var signature = iteration.Phase switch
		{
			MirIteratorPhase.GetEnumerator => iteration.Selection.GetEnumerator,
			MirIteratorPhase.MoveNext => iteration.Selection.MoveNext,
			MirIteratorPhase.Current => iteration.Selection.Current,
			_ => null
		};
		return signature is not null && _sources.ContainsKey(caller.SourceRevision)
			&& signature.Parameters.Length == 1 && signature.ReturnType.Equals(iteration.Type)
			&& _nonRetaining.Contains(signature.Callable)
			&& _candidates.TryGetValue(signature.Callable, out var target) && target.Receiver is not null
			&& target.Signature.Parameters.SequenceEqual(signature.Parameters)
			&& target.Signature.ReturnType.Equals(signature.ReturnType)
			&& Equals(target.Signature.ReturnArrayState, signature.ReturnArrayState)
			&& SupportsReturn(target, signature.ReturnType)
			&& origins.Resolve(caller, iteration.Receiver) is { Count: 1 };
	}

	/// <summary>
	/// Checks the actual transport and caller revision of an opaque
	/// invocation that receives no local storage. Its caller must also
	/// prove that no backing is active at this position. This is not a
	/// callee effect summary: ordinary unknown-call invalidation remains.
	/// </summary>
	internal bool IsIsolatedScalarInvocation(MirBody caller, MirInvoke call, MirReferenceOrigins origins)
	{
		return _sources.ContainsKey(caller.SourceRevision)
			&& !caller.AllowsUnsafe && caller.Scopes.All(scope => !scope.IsUnsafe)
			&& origins.ExposedStorage.IsEmpty
			&& caller.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type))
			&& call.Receiver is null && call.Selection.Kind == CallableKind.Free
			&& !call.Selection.IsNative && !call.Selection.IsDelegate && !call.Selection.IsVariadic
			&& call.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type))
			&& (ScalarPrimitiveFacts.IsScalar(call.Type) || call.Type.Equals(TypeSymbol.Void.Identity));
	}

	/// <summary>
	/// An opaque local invocation can receive detached value snapshots,
	/// exact scalar stack loans or references to detached external scalar
	/// payloads without reaching an acquired local heap backing.
	/// Its result must also be detached from reference-bearing storage.
	/// Every other exposed storage remains a barrier. This establishes
	/// backing isolation, not a non-retention or may-write summary.
	/// </summary>
	internal bool IsDisjointScalarInvocation(MirBody caller, MirInvoke call, MirReferenceOrigins origins)
	{
		if (!_sources.ContainsKey(caller.SourceRevision) || caller.AllowsUnsafe || caller.Scopes.Any(scope => scope.IsUnsafe)
			|| caller.Signature.Parameters.Any(parameter => !IsDetachedSnapshot(caller, parameter) && !IsScalarReferenceParameter(caller, parameter))
			|| call.Selection.IsNative || call.Selection.IsDelegate || call.Selection.IsVariadic || call.Selection.Intrinsic is not null
			|| !IsDetachedResult(call.Type, caller.StorageShapes)
			|| origins.ExposedStorage.Any(local => !IsPrivateScalar(local)))
			return false;

		if (!HasLocalOpaqueTarget(call))
			return false;

		if (call.Receiver is { } receiver && (!IsScalarBackingReceiver(caller, call.Selection, receiver) || !origins.HasExternalBacking(caller, receiver)))
			return false;

		var signature = call.Selection.Signature;
		for (var index = 0; index < signature.Parameters.Length; index++)
		{
			var parameter = signature.Parameters[index];
			if (IsDetachedSnapshot(caller, parameter))
				continue;

			if (!IsScalarReferenceParameter(caller, parameter) || !origins.Values.TryGetValue(call.Arguments[index], out var fact))
				return false;

			if (fact.IsExternalBacking)
				continue;

			if (!IsExactLocalLoan(fact) || !IsPrivateScalar(fact.Roots.Single()) || !origins.ExposedStorage.Contains(fact.Roots.Single()))
				return false;
		}

		return true;

		bool IsPrivateScalar(HirLocalId id)
		{
			var local = caller.Locals[id.Ordinal];
			return !local.IsParameter && !local.IsHeapAllocated && ScalarPrimitiveFacts.IsScalar(local.Type);
		}
	}

	/// <summary>
	/// A detached value snapshot cannot transport an address or an
	/// independently owned resource. Reuse the finite scalar-result
	/// storage contract, excluding void as an operand. The shape is
	/// captured by the checked graph, not inferred from a type name.
	/// </summary>
	internal static bool IsDetachedSnapshot(MirBody body, HirParameter parameter)
	{
		return parameter.PassingMode == HirPassingMode.Value
			&& HirCopyableCallValue.SupportsDetachedStorage(parameter.Type, body.StorageShapes);
	}

	private static bool IsScalarReferenceParameter(MirBody caller, HirParameter parameter)
	{
		return parameter.PassingMode is HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference
			&& caller.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference
			&& (ScalarPrimitiveFacts.IsScalar(reference.Referent) || IsScalarFieldValue(caller, reference.Referent));
	}

	/// <summary>
	/// A release-only proof admits an opaque local call with detached
	/// snapshots and results or loans disjoint from private candidates. External
	/// backing evidence accounts for local dependencies without granting
	/// alias completeness. Every actual published address is a barrier.
	/// </summary>
	internal bool IsPrivateBackingBoundary(MirBody caller, MirInvoke call, MirReferenceOrigins origins, ImmutableHashSet<HirLocalId> candidates)
	{
		if (!_sources.ContainsKey(caller.SourceRevision) || call.Selection.IsNative || call.Selection.IsDelegate
			|| call.Selection.IsVariadic || call.Selection.Intrinsic is not null
			|| !IsDetachedResult(call.Type, caller.StorageShapes)
			|| origins.ExposedStorage.Overlaps(candidates) || !HasLocalOpaqueTarget(call))
			return false;

		if (call.Receiver is { } receiver && (!IsScalarBackingReceiver(caller, call.Selection, receiver)
			|| !IsDisjointScalarBacking(origins.AddressOrigin(caller, receiver), candidates)))
			return false;

		for (var index = 0; index < call.Arguments.Length; index++)
		{
			var parameter = call.Selection.Signature.Parameters[index];
			if (IsDetachedSnapshot(caller, parameter))
				continue;

			if (!IsSupportedParameter(caller, parameter)
				|| !origins.Values.TryGetValue(call.Arguments[index], out var fact))
				return false;

			if (IsScalarReferenceParameter(caller, parameter) && IsDisjointScalarBacking(fact, candidates))
				continue;

			if (!IsExactLocalLoan(fact) || fact.Roots.Overlaps(candidates))
				return false;
		}

		return true;
	}

	/// <summary>
	/// A detached scalar referent can only expose its complete may set
	/// of local backings, or an independently proved external backing.
	/// Isolation of an unrelated allocation does not require a singleton.
	/// This grants no preservation, exact transfer or alias attribute.
	/// </summary>
	internal static bool IsDisjointScalarBacking(MirOriginFact fact, ImmutableHashSet<HirLocalId> candidates)
	{
		return fact.IsExternalBacking || fact.IsComplete && fact.HasCompleteBackingOrigins && !fact.MayBeExpired
			&& !fact.Roots.IsEmpty && !fact.Roots.Overlaps(candidates);
	}

	/// <summary>
	/// Local implementation identity and signature are required even
	/// when no non-retention or may-write summary can be derived.
	/// </summary>
	private bool HasLocalOpaqueTarget(MirInvoke call)
	{
		var selection = call.Selection;
		var hasReceiver = call.Receiver.HasValue;
		if (call.Arguments.Length != selection.Signature.Parameters.Length
			|| selection.Kind != (hasReceiver ? CallableKind.InstanceExtension : CallableKind.Free)
			|| selection.ReceiverParameterCount != (hasReceiver ? 1 : 0)
			|| (selection.Receiver is not null) != hasReceiver)
			return false;

		return HasLocalOpaqueTarget(selection.Signature, hasReceiver, selection.Receiver);
	}

	/// <summary>
	/// The selected method signature omits the synthetic receiver slot.
	/// Iterator selections already carry that slot in their signature.
	/// Match both against the actual published definition.
	/// </summary>
	private bool HasLocalOpaqueTarget(HirSignature signature, bool hasReceiver, HirReceiver? receiver = null)
	{
		var targets = _sourcesByCallable.Value[signature.Callable].Take(2).ToArray();
		if (targets.Length != 1 || targets[0] is not { AllowsUnsafe: false, NativeExport: null } target
			|| target.Receiver.HasValue != hasReceiver || target.DestructorOwner is not null || target.ConstructorOwner is not null
			|| target.Operations.OfType<HirBlock>().Any(block => block.IsUnsafe)
			|| !target.Signature.ReturnType.Equals(signature.ReturnType)
			|| !Equals(target.Signature.ReturnArrayState, signature.ReturnArrayState))
			return false;

		if (receiver is null)
			return target.Signature.Parameters.SequenceEqual(signature.Parameters);

		if (target.Signature.Parameters.IsEmpty)
			return false;

		var parameter = target.Signature.Parameters[0];
		return parameter.Type.Equals(receiver.ParameterType) && parameter.PassingMode == receiver.PassingMode
			&& target.Signature.Parameters.Skip(1).SequenceEqual(signature.Parameters);
	}

	/// <summary>
	/// Only scalar-field receiver payloads enter this boundary. The
	/// evaluated receiver is a place, not a materialized reference value.
	/// Validate its type and capability against the selected parameter;
	/// the caller need not have a storage shape for that reference type.
	/// The actual origin is checked separately at invocation.
	/// </summary>
	private static bool IsScalarBackingReceiver(MirBody caller, HirCallSelection selection, MirPlaceId place)
	{
		return selection.Receiver is { PassingMode: HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference } receiver
			&& Instruction(caller, place) is MirPlaceInstruction payload
			&& receiver.ParameterType.MatchesReference(payload.Type, receiver.PassingMode == HirPassingMode.MutableReference)
			&& (receiver.PassingMode != HirPassingMode.MutableReference || payload.IsWritable)
			&& IsScalarFieldValue(caller, payload.Type);
	}

	/// <summary>
	/// A selected local callback can have opaque effects without
	/// receiving any private allocation. The evaluated descriptor and
	/// its context must agree; no general non-retention summary or exact
	/// transfer selection is granted.
	/// </summary>
	internal bool IsPrivateBackingBoundary(MirBody caller, MirDelegateInvoke callback, MirReferenceOrigins origins, ImmutableHashSet<HirLocalId> candidates)
	{
		if (!_sources.ContainsKey(caller.SourceRevision) || origins.ExposedStorage.Overlaps(candidates)
			|| ResolveCallback(caller, callback) is not { } resolved || origins.ExposedStorage.Overlaps(resolved.Slots)
			|| callback.Selection.Signature.Parameters.Any(parameter => parameter.PassingMode != HirPassingMode.Value || !ScalarPrimitiveFacts.IsScalar(parameter.Type))
			|| !(ScalarPrimitiveFacts.IsScalar(callback.Type) || callback.Type.Equals(TypeSymbol.Void.Identity)))
			return false;

		if (resolved.Formation is MirLambda lambda)
		{
			return PrivateCaptureRoots(caller, lambda, origins, candidates) is { } roots
				&& MatchesCaptureContext(caller, callback, lambda, origins)
				&& origins.Values.TryGetValue(callback.Callable, out var context) && context.IsComplete
				&& context.HasCompleteBackingOrigins && !context.MayBeExpired
				&& context.Roots.SetEquals(roots) && context.RequiredRoots.SetEquals(roots);
		}

		if (ForwardedCall(resolved.Formation) is not { } target || target.Selection.IsNative || target.Selection.IsDelegate
			|| target.Selection.IsVariadic || target.Selection.Intrinsic is not null || !HasLocalOpaqueTarget(target))
			return false;

		if (resolved.Formation is MirFunctionDelegate)
			return target.Receiver is null;

		if (resolved.Formation is not MirBoundMethodDelegate method || target.Receiver is null
			|| Instruction(caller, method.Receiver) is not MirBorrow borrow
			|| !IsScalarBackingReceiver(caller, target.Selection, borrow.Place) || !HasExactBackingReceiver(caller, method, origins)
			|| !origins.Values.TryGetValue(callback.Callable, out var retained) || !IsExactLocalLoan(retained)
			|| !retained.Roots.SetEquals(origins.Values[method.Receiver].Roots))
			return false;

		return !retained.Roots.Overlaps(candidates);
	}

	/// <summary>
	/// A receiver-only iteration over a detached scalar-field collection
	/// and iterator cannot transport a private backing. The actual
	/// selected local definition is still required; ordinary invalidation
	/// and the full transfer verifier retain their existing contracts.
	/// </summary>
	internal bool IsPrivateBackingBoundary(MirBody caller, MirIteratorInvoke iteration, MirReferenceOrigins origins,
		ImmutableHashSet<HirLocalId> candidates)
	{
		if (!_sources.ContainsKey(caller.SourceRevision) || origins.ExposedStorage.Overlaps(candidates)
			|| origins.Resolve(caller, iteration.Receiver) is not { Count: 1 } roots || roots.Overlaps(candidates))
			return false;

		var local = caller.Locals[roots.Single().Ordinal];
		if (local.IsParameter || local.IsHeapAllocated
			|| !IsScalarFieldValue(caller, local.Type) && (local.Id != iteration.Iterator || !HasVerifiedIteratorDestructor(local.Type)))
			return false;

		var signature = iteration.Phase switch
		{
			MirIteratorPhase.GetEnumerator => iteration.Selection.GetEnumerator,
			MirIteratorPhase.MoveNext => iteration.Selection.MoveNext,
			MirIteratorPhase.Current => iteration.Selection.Current,
			_ => null
		};
		return signature is not null && signature.Parameters.Length == 1
			&& signature.ReturnType.Equals(iteration.Type)
			&& (iteration.Phase == MirIteratorPhase.GetEnumerator
				? IsScalarFieldValue(caller, iteration.Type) || HasVerifiedIteratorDestructor(iteration.Type)
				: ScalarPrimitiveFacts.IsScalar(iteration.Type))
			&& HasLocalOpaqueTarget(signature, hasReceiver: true);

		// The iterator's own scalar fields cannot carry a caller backing.
		// Its destruction is a separate call boundary: require the exact
		// closed safe definition, not just an owned return type.
		bool HasVerifiedIteratorDestructor(TypeIdentity type)
		{
			return caller.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: { } destructor } shape
				&& shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type))
				&& _nonRetaining.Contains(destructor)
				&& DestructorPreservesExternalFacts(caller, new MirDropStep(MirDropStepKind.InvokeDestructor, type, -1, Callable: destructor));
		}
	}

	/// <summary>
	/// An evaluated local delegate preserves backing only with a closed
	/// non-retaining implementation, unexposed descriptor slot and checked
	/// capture context. Scalar snapshot arguments cannot carry new loans.
	/// </summary>
	internal bool ProvesBackingPreservingCall(MirBody caller, MirDelegateInvoke callback, MirReferenceOrigins origins)
	{
		if (!_sources.ContainsKey(caller.SourceRevision)
			|| ResolveCallback(caller, callback) is not { } resolved
			|| origins.ExposedStorage.Overlaps(resolved.Slots)
			|| !callback.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type)))
			return false;

		if (resolved.Formation is MirLambda lambda)
		{
			var implementation = lambda.Implementation;
			return HasDetachedSnapshotCaptures(caller, lambda)
				&& MatchesCaptureContext(caller, callback, lambda, origins)
				&& HirOrigin.IsGeneratedFrom(implementation.LambdaOrigin, lambda.Origin,
					HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody) && MirSemanticVerifier.IsValid(implementation)
				&& IsCandidate(implementation, allowLambda: true)
				&& implementation.Blocks.SelectMany(block => block.Instructions).All(instruction => instruction switch
				{
					MirInvoke call => ProvesBackingPreservingSelection(call.Selection, call.Receiver.HasValue),
					MirIntrinsic or MirDelegateInvoke or MirFunctionDelegate => false,
					_ => true
				});
		}

		if (ForwardedCall(resolved.Formation) is not { } target)
			return false;

		if (resolved.Formation is MirBoundMethodDelegate method)
		{
			if (!HasExactBackingReceiver(caller, method, origins)
				|| !origins.Values.TryGetValue(callback.Callable, out var retained)
				|| !IsExactLocalLoan(retained) || !retained.Roots.SetEquals(origins.Values[method.Receiver].Roots)
				|| target.Receiver is null)
				return false;

			return ProvesBackingPreservingSelection(target.Selection, hasReceiver: true);
		}

		return resolved.Formation is MirFunctionDelegate && target.Receiver is null
			&& ProvesBackingPreservingSelection(target.Selection, hasReceiver: false);
	}

	/// <summary>
	/// Computes the complete local dependency set of a checked detached
	/// closure for release-only verification. Snapshot fields carry no
	/// origin; readonly captures must be exact loans of detached stack
	/// locals, disjoint from the independently selected allocations.
	/// The child is checked without granting it an effect summary.
	/// </summary>
	internal static ImmutableHashSet<HirLocalId>? PrivateCaptureRoots(MirBody caller, MirLambda lambda, MirReferenceOrigins origins,
		ImmutableHashSet<HirLocalId> candidates)
	{
		var child = lambda.Implementation;
		var slots = child.CaptureSlots;
		if (lambda.Captures.IsDefault || slots.IsDefault || slots.Length != lambda.Captures.Length
			|| !HirOrigin.IsGeneratedFrom(child.LambdaOrigin, lambda.Origin,
				HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody) || child.AllowsUnsafe || child.NativeExport is not null
			|| child.Scopes.Any(scope => scope.IsUnsafe) || !MirSemanticVerifier.IsValid(child))
			return null;

		var roots = ImmutableHashSet.CreateBuilder<HirLocalId>();
		for (var index = 0; index < slots.Length; index++)
		{
			var slot = slots[index];
			var capture = lambda.Captures[index];
			if (!HirCopyableCallValue.SupportsDetachedStorage(slot.Type, caller.StorageShapes)
				|| !HirCopyableCallValue.SupportsDetachedStorage(slot.Type, child.StorageShapes))
				return null;

			if (slot.Mode is LambdaCaptureMode.Default or LambdaCaptureMode.Move)
			{
				if (Instruction(caller, capture) is not MirRead read || !read.Type.Equals(slot.Type)
					|| Instruction(caller, read.Place) is not MirLocalAddress)
					return null;

				continue;
			}

			if (slot.Mode != LambdaCaptureMode.Ref || Instruction(caller, capture) is not MirBorrow { IsMutable: false } borrow
				|| !borrow.Type.MatchesReference(slot.Type, false)
				|| MirDirectPlace.Resolve(caller, borrow.Place) is not { Projections.IsEmpty: true } direct
				|| !direct.RootType.Equals(slot.Type)
				|| caller.Locals[direct.Local.Ordinal] is not { IsHeapAllocated: false, IsParameter: false }
				|| !origins.Values.TryGetValue(capture, out var fact) || !IsExactLocalLoan(fact)
				|| !fact.Roots.Contains(direct.Local) || candidates.Contains(direct.Local))
				return null;

			roots.Add(direct.Local);
		}

		return roots.ToImmutable();
	}

	/// <summary>
	/// A scalar value capture owns no caller backing. Borrowed and
	/// resource-bearing closure captures require a separate retention
	/// proof and cannot use this formation rule.
	/// </summary>
	internal static bool HasScalarSnapshotCaptures(MirLambda lambda)
	{
		return !lambda.Captures.IsDefault && lambda.Implementation.CaptureSlots.Length == lambda.Captures.Length
			&& lambda.Implementation.CaptureSlots.All(slot => ScalarPrimitiveFacts.IsScalar(slot.Type)
				&& slot.Mode is (LambdaCaptureMode.Default or LambdaCaptureMode.Move));
	}

	/// <summary>
	/// Both formation and implementation must agree on the detached
	/// snapshot domain. Unlike a borrowed capture, these values contain
	/// no reference origins or independent backing obligations.
	/// Structural verification establishes the matching read operands.
	/// </summary>
	internal static bool HasDetachedSnapshotCaptures(MirBody caller, MirLambda lambda)
	{
		var implementation = lambda.Implementation;
		return !lambda.Captures.IsDefault && implementation.CaptureSlots.Length == lambda.Captures.Length
			&& implementation.CaptureSlots.All(slot => slot.Mode is (LambdaCaptureMode.Default or LambdaCaptureMode.Move)
				&& HirCopyableCallValue.SupportsDetachedStorage(slot.Type, caller.StorageShapes)
				&& HirCopyableCallValue.SupportsDetachedStorage(slot.Type, implementation.StorageShapes));
	}

	/// <summary>
	/// Forming a readonly method delegate retains its actual receiver
	/// loan. An incomplete, expired or external origin cannot authorize
	/// backing transfer through this bounded local callback route.
	/// </summary>
	internal static bool HasExactBackingReceiver(MirBody caller, MirBoundMethodDelegate method, MirReferenceOrigins origins)
	{
		return Instruction(caller, method.Receiver) is MirBorrow { IsMutable: false }
			&& origins.Values.TryGetValue(method.Receiver, out var receiver) && IsExactLocalLoan(receiver);
	}

	/// <summary>
	/// Requires the same single live local dependency on every alternative.
	/// A possible receiver alone is not enough to authorize retention.
	/// </summary>
	private static bool IsExactLocalLoan(MirOriginFact fact)
	{
		return fact.IsComplete && fact.HasCompleteBackingOrigins && !fact.MayBeExpired
			&& fact.Roots.Count == 1 && fact.RequiredRoots.SetEquals(fact.Roots);
	}

	/// <summary>
	/// Both invocation forms require the same closed safe definition
	/// evidence, with the selected receiver mapped to parameter zero.
	/// </summary>
	private bool ProvesBackingPreservingSelection(HirCallSelection selection, bool hasReceiver)
	{
		return _nonRetaining.Contains(selection.Signature.Callable)
			&& _candidates.TryGetValue(selection.Signature.Callable, out var target)
			&& SupportsReturn(target, selection.Signature.ReturnType)
			&& Matches(_candidates, selection, hasReceiver);
	}

	/// <summary>
	/// The MIR consumer must belong to the same analyzed source revision.
	/// A selected signature alone cannot authorize a transformed caller.
	/// </summary>
	internal bool ProvesNonRetainingLoanCall(MirBody caller, MirInvoke call)
	{
		return _sources.ContainsKey(caller.SourceRevision) && call.Receiver is null
			&& ProvesNonRetainingLoanCall(call.Selection);
	}

	private static bool Matches(IReadOnlyDictionary<TypeIdentity, MirBody> candidates, MirInvoke call)
	{
		return Matches(candidates, call.Selection, call.Receiver.HasValue);
	}

	private static bool Matches(IReadOnlyDictionary<TypeIdentity, MirBody> candidates, HirCallSelection selected, bool hasReceiver)
	{
		if (selected.IsNative || selected.IsDelegate || selected.IsVariadic || selected.Intrinsic is not null
			|| selected.Kind is not (CallableKind.Free or CallableKind.InstanceExtension)
			|| !candidates.TryGetValue(selected.Signature.Callable, out var target) || target.DestructorOwner is not null)
			return false;

		var receiverCount = selected.ReceiverParameterCount;
		if ((selected.Kind == CallableKind.InstanceExtension) != target.Receiver.HasValue
			|| receiverCount != (target.Receiver.HasValue ? 1 : 0))
			return false;

		if (receiverCount == 1)
		{
			if (!hasReceiver || selected.Receiver is not { } receiver || target.Signature.Parameters.IsEmpty)
				return false;

			var parameter = target.Signature.Parameters[0];
			if (!parameter.Type.Equals(receiver.ParameterType) || parameter.PassingMode != receiver.PassingMode)
				return false;
		}
		else if (hasReceiver || selected.Receiver is not null)
		{
			return false;
		}

		var signature = selected.Signature;
		return target.Signature.ReturnType.Equals(signature.ReturnType)
			&& Equals(target.Signature.ReturnArrayState, signature.ReturnArrayState)
			&& target.Signature.Parameters.Skip(receiverCount).SequenceEqual(signature.Parameters);
	}

	/// <summary>
	/// Fails closed for every operation outside the proved scalar family.
	/// Global storage, raw access, allocation, opaque callbacks,
	/// formatting and foreign calls remain opaque. Stable reference
	/// parameters may access scalar contents or scalar fields. A selected
	/// destructor is admitted only for its scalar-field receiver.
	/// </summary>
	private static bool IsCandidate(MirBody body, bool allowLambda = false, bool allowChildDestructor = false, MirCallEffects? childEffects = null,
		bool allowIndependentResources = false)
	{
		var independentOwners = allowIndependentResources && allowChildDestructor && childEffects is not null
			? body.Locals.Where(local => !local.IsParameter && !local.IsHeapAllocated && local.Id != body.Receiver
				&& body.StorageShapes.GetValueOrDefault(local.Type) is HirStructShape { Destructor: not null }
				&& childEffects.PreservesReceiverAtLeafDrop(body, local.Type)).Select(local => local.Id).ToHashSet()
			: new HashSet<HirLocalId>();

		if (body.AllowsUnsafe || body.NativeExport is not null
			|| body.ConstructorOwner is not null || body.LambdaOrigin is not null && !allowLambda
			|| body.CaptureSlots.Any(slot => !HirCopyableCallValue.SupportsDetachedStorage(slot.Type, body.StorageShapes)
				|| slot.Mode is not (LambdaCaptureMode.Default or LambdaCaptureMode.Move or LambdaCaptureMode.Ref))
			|| body.DestructorOwner is { } destructor && !allowChildDestructor && !HasScalarDestructorShape(body, destructor)
			|| body.ForwardingThunk is not null || !body.CleanupActions.IsEmpty
			|| body.ExitCleanup.Values.Any(owners => owners.Any(owner => !independentOwners.Contains(owner.Local)
				|| !owner.DestroysValue || owner.ReleasesBacking))
			|| body.Scopes.Any(scope => scope.IsUnsafe || scope.OwnedCleanup.Any(local => !independentOwners.Contains(local)))
			|| body.Locals.Any(local => local.IsHeapAllocated || !ScalarPrimitiveFacts.IsScalar(local.Type)
				&& !(local.IsParameter && local.Id.Ordinal < body.Signature.Parameters.Length
					&& body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape)
				&& !IsPrivateDelegate(body, local) && !independentOwners.Contains(local.Id)
				&& !body.CaptureSlots.Any(slot => slot.Local == local.Id
					&& HirCopyableCallValue.SupportsDetachedStorage(slot.Type, body.StorageShapes)))
			|| !SupportsReturn(body, body.Signature.ReturnType)
			|| body.Signature.Parameters.Any(parameter => !IsSupportedParameter(body, parameter)))
			return false;

		var replacements = allowChildDestructor
			? body.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>().ToArray()
			: [];
		if (replacements.Length != 0
			&& (childEffects is null || !replacements.All(replacement => childEffects.PreservesReceiverAtChildReplacement(body, replacement))))
			return false;

		var independentInitializers = body.Blocks.SelectMany(block => block.Instructions.OfType<MirInitialize>())
			.Where(initializer => independentOwners.Contains(initializer.Local)).ToArray();
		if (independentInitializers.Length != independentOwners.Count
			|| independentInitializers.Select(initializer => initializer.Local).Distinct().Count() != independentOwners.Count
			|| independentInitializers.Any(initializer => Instruction(body, initializer.Value) is not MirValueInstruction fresh
				|| !fresh.Type.Equals(body.Locals[initializer.Local.Ordinal].Type)
				|| childEffects is null || !childEffects.PreservesReceiverAtIndependentValue(body, fresh)))
			return false;

		var independentDiscards = allowIndependentResources && allowChildDestructor && childEffects is not null
			? body.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>())
				.Where(discard => Instruction(body, discard.Value) is MirValueInstruction fresh
					&& childEffects.PreservesReceiverAtIndependentValue(body, fresh)).ToArray()
			: [];

		foreach (var block in body.Blocks)
		{
			if (block.Terminator is not (MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch or MirReturn or MirTrap))
				return false;

			foreach (var instruction in block.Instructions)
			{
				if (allowChildDestructor)
				{
					if (instruction is MirStorageBegin begin && independentOwners.Contains(begin.Local)
						|| instruction is MirInitialize initialize && independentOwners.Contains(initialize.Local)
						|| instruction is MirValueInstruction localValue && independentInitializers.Any(initializer =>
							ReferenceEquals(Instruction(body, initializer.Value), localValue)))
						continue;

					// The discarded SSA value is an independent fresh owner.
					// Structural verification checks its single consumption,
					// and elaboration binds the drop to that exact value.
					if (instruction is MirDiscardOwner discard && independentDiscards.Any(candidate => ReferenceEquals(candidate, discard))
						|| instruction is MirValueInstruction temporary && independentDiscards.Any(candidate =>
							ReferenceEquals(Instruction(body, candidate.Value), temporary)))
						continue;

					// Structural verification groups the four operations
					// into one transaction and verifies single consumption
					// of the staged owner. No other owner mutation is admitted.
					if (instruction is MirBeginReplacement
						|| instruction is MirValueInstruction staged && replacements.Any(replacement => ReferenceEquals(Instruction(body, replacement.Staged), staged))
						|| instruction is MirDestroyOld destroy && replacements.Any(replacement => replacement.Destination == destroy.Destination)
						|| instruction is MirInstallReplacement install && replacements.Any(replacement => replacement.Destination == install.Destination && replacement.Staged == install.Staged)
						|| instruction is MirPublishReplacement publish && replacements.Any(replacement => replacement.Destination == publish.Destination))
						continue;

					if (instruction is MirInvoke call && childEffects is not null
						&& (childEffects.ProvesScalarConsoleCall(body, call) || childEffects.PreservesReceiverAtClosedCall(body, call)))
						continue;

					if (instruction is MirFunctionDelegate formation && childEffects is not null
						&& childEffects.PreservesReceiverAtFunctionFormation(body, formation))
						continue;

					if (instruction is MirDelegateInvoke callback && childEffects is not null
						&& childEffects.PreservesReceiverAtClosedCallback(body, callback))
						continue;

					if (instruction is MirInvoke or MirDelegateInvoke or MirIntrinsic or MirFunctionDelegate)
						return false;

					if (instruction is MirFormatSink { Receiver: null, Context: FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine }
						or MirFormatPart { Selection: HirPrimitiveFormatting } or MirFormatText)
						continue;
				}

				if (allowChildDestructor && IsScalarGlobalAccess(body, instruction))
					continue;

				if (!IsLocalOperation(body, instruction))
					return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Result outcome proofs currently cover only non-owning scalar or
	/// enum payloads. Scalar-field values can be formed without carrying
	/// a loan or an independent cleanup obligation, including iterator
	/// formation. No by-value owner entry transfer is inferred here.
	/// </summary>
	private static bool SupportsReturn(MirBody body, TypeIdentity type)
	{
		if (ScalarPrimitiveFacts.IsScalar(type) || type.Equals(TypeSymbol.Void.Identity) || IsScalarFieldValue(body, type))
			return true;

		return body.StorageShapes.GetValueOrDefault(type) is HirResultShape result
			&& ScalarPayload(result.Ok.Payload) && ScalarPayload(result.Err.Payload);

		bool ScalarPayload(TypeIdentity payload)
		{
			return ScalarPrimitiveFacts.IsScalar(payload) || payload.Equals(TypeSymbol.Void.Identity)
				|| body.StorageShapes.GetValueOrDefault(payload) is HirEnumShape;
		}
	}

	/// <summary>
	/// Detached values cannot transport backing ownership through their
	/// payload. This weaker isolation fact does not extend the domain
	/// of the closed non-retention or write summaries above.
	/// </summary>
	internal static bool IsDetachedResult(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return type.Equals(TypeSymbol.Void.Identity) || HirCopyableCallValue.SupportsDetachedStorage(type, shapes);
	}

	/// <summary>
	/// A direct scalar-field value carries neither a reference origin
	/// nor resource ownership. Whole aggregate reads and stores still
	/// require their own operation rules.
	/// </summary>
	private static bool IsScalarFieldValue(MirBody body, TypeIdentity type)
	{
		return IsScalarFieldValue(type, body.StorageShapes);
	}

	private static bool IsScalarFieldValue(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return shapes.GetValueOrDefault(type) is HirStructShape { Destructor: null } structure
			&& structure.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
	}

	private static bool IsSupportedParameter(MirBody body, HirParameter parameter)
	{
		return parameter.PassingMode switch
		{
			HirPassingMode.Value => ScalarPrimitiveFacts.IsScalar(parameter.Type),
			HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference =>
				body.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference
				&& (ScalarPrimitiveFacts.IsScalar(reference.Referent) || body.StorageShapes.GetValueOrDefault(reference.Referent) is HirStructShape),
			_ => false
		};
	}

	private static bool IsPrivateDelegate(MirBody body, HirLocal local)
	{
		return !local.IsParameter && !local.IsMutable && !local.IsHeapAllocated
			&& body.StorageShapes.GetValueOrDefault(local.Type) is HirDelegateShape { NativeAbi: null };
	}

	private static bool IsScalarGlobalAccess(MirBody body, MirInstruction instruction)
	{
		return instruction switch
		{
			MirGlobalAddress address => IsScalarGlobalAddress(body, address),
			MirRead read => ScalarPrimitiveFacts.IsScalar(read.Type)
				&& Instruction(body, read.Place) is MirGlobalAddress readAddress && IsScalarGlobalAddress(body, readAddress),
			MirStore store => Instruction(body, store.Place) is MirGlobalAddress storeAddress && IsScalarGlobalAddress(body, storeAddress),
			_ => false
		};
	}

	private static bool IsScalarGlobalAddress(MirBody body, MirGlobalAddress address)
	{
		return ScalarPrimitiveFacts.IsScalar(address.Type)
			&& body.GlobalStorage.GetValueOrDefault(address.Global) is { IsForeign: false };
	}

	private static bool IsLocalOperation(MirBody body, MirInstruction instruction)
	{
		return instruction switch
		{
			MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant
				or MirDefaultConstant or MirFormDefault or MirBlockParameter or MirIntegerConvert or MirFloatingConvert
				or MirScalarUnary or MirScalarBinary => instruction is MirValueInstruction value && ScalarPrimitiveFacts.IsScalar(value.Type),
			MirEnumConstant constant => body.StorageShapes.GetValueOrDefault(constant.Type) is HirEnumShape,
			MirResultValue result => SupportsReturn(body, result.Type),
			MirStructValue structure => IsScalarFieldValue(body, structure.Type),
			MirStorageBegin begin => ScalarPrimitiveFacts.IsScalar(body.Locals[begin.Local.Ordinal].Type)
				|| IsPrivateDelegate(body, body.Locals[begin.Local.Ordinal]),
			MirInitialize initialize => ScalarPrimitiveFacts.IsScalar(body.Locals[initialize.Local.Ordinal].Type)
				|| IsPrivateDelegate(body, body.Locals[initialize.Local.Ordinal]),
			MirFunctionDelegate => true,
			MirDelegateInvoke callback => ResolveCallback(body, callback) is { Formation: MirFunctionDelegate }
				&& callback.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type)),
			MirLocalAddress => true,
			MirDereferenceAddress dereference => ReferenceTarget(body, dereference.Reference).HasValue,
			MirFieldAddress field => PlaceTarget(body, field.Receiver).HasValue,
			MirBorrow borrow => PlaceTarget(body, borrow.Place) is { } target && (!borrow.IsMutable || target != ReadOnlyCapture),
			MirQualifyReference qualify => ReferenceTarget(body, qualify.Operand).HasValue,
			MirRead read when body.StorageShapes.GetValueOrDefault(read.Type) is HirReferenceShape => ParameterSlot(body, read.Place).HasValue,
			MirRead read when body.StorageShapes.GetValueOrDefault(read.Type) is HirDelegateShape =>
				Instruction(body, read.Place) is MirLocalAddress slot && IsPrivateDelegate(body, body.Locals[slot.Local.Ordinal]),
			MirRead read => ScalarPrimitiveFacts.IsScalar(read.Type) && PlaceTarget(body, read.Place).HasValue,
			MirStore store => Instruction(body, store.Place) is MirPlaceInstruction place
				&& ScalarPrimitiveFacts.IsScalar(place.Type) && PlaceTarget(body, store.Place) is { } target && target != ReadOnlyCapture,
			MirIntrinsic intrinsic => intrinsic.Selection.Intrinsic is { } selected && selected.Matches(intrinsic.Selection),
			MirInvoke call => call.Arguments.Length == call.Selection.Signature.Parameters.Length
				&& (call.Receiver is not { } receiver || PlaceTarget(body, receiver).HasValue)
				&& call.Selection.Signature.Parameters.Select((parameter, index) => (parameter, index)).All(entry =>
					entry.parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(entry.parameter.Type)
					|| (entry.parameter.PassingMode is HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
						&& ReferenceTarget(body, call.Arguments[entry.index]).HasValue),
			_ => false
		};
	}

	/// <summary>
	/// Maps the target body's parameter ordinal to the caller's actual
	/// receiver place or evaluated argument. Receiver slot zero is not
	/// part of the declared argument vector in a selected instance call.
	/// </summary>
	private static int? ParameterTarget(MirBody body, MirInvoke call, int ordinal)
	{
		var receiverCount = call.Selection.ReceiverParameterCount;
		if (ordinal < receiverCount)
			return call.Receiver is { } receiver ? PlaceTarget(body, receiver) : null;

		return ReferenceTarget(body, call.Arguments[ordinal - receiverCount]);
	}

	private static ImmutableHashSet<int> DirectWrites(MirBody body)
	{
		var writes = ImmutableHashSet.CreateBuilder<int>();
		foreach (var store in body.Blocks.SelectMany(block => block.Instructions.OfType<MirStore>()))
		{
			var target = PlaceTarget(body, store.Place);
			if (target is >= 0)
				writes.Add(target.Value);
		}

		return writes.ToImmutable();
	}

	/// <summary>
	/// Resolves only stable parameter descriptor reads, qualifications
	/// and reborrows. No reference slot mutation or phi of references
	/// is admitted. Minus one denotes private scalar storage; read-only
	/// captured context has a separate identity and cannot receive writes.
	/// </summary>
	private static int? ReferenceTarget(MirBody body, MirValueId value)
	{
		return Instruction(body, value) switch
		{
			MirRead read => ParameterSlot(body, read.Place),
			MirQualifyReference qualify => ReferenceTarget(body, qualify.Operand),
			MirBorrow borrow => PlaceTarget(body, borrow.Place),
			_ => null
		};
	}

	private static int? PlaceTarget(MirBody body, MirPlaceId place)
	{
		return Instruction(body, place) switch
		{
			MirLocalAddress local when body.CaptureSlots.Any(slot => slot.Local == local.Local) => ReadOnlyCapture,
			MirLocalAddress local when ScalarPrimitiveFacts.IsScalar(local.Type) => -1,
			MirDereferenceAddress dereference => ReferenceTarget(body, dereference.Reference),
			MirFieldAddress field => PlaceTarget(body, field.Receiver),
			_ => null
		};
	}

	private static int? ParameterSlot(MirBody body, MirPlaceId place)
	{
		return Instruction(body, place) is MirLocalAddress local
			&& local.Local.Ordinal < body.Signature.Parameters.Length
			&& body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape
			? local.Local.Ordinal : null;
	}

	private static MirInstruction Instruction(MirBody body, MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

	private static MirInstruction Instruction(MirBody body, MirValueId value)
	{
		return body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal];
	}
}

/// <summary>
/// May-write alternatives on the exact canonical ordinary Result return.
/// Neither alternative is a postcondition, owner transfer or failure edge.
/// </summary>
internal sealed record MirResultWriteEffects(TypeIdentity Type, ImmutableHashSet<int> Ok, ImmutableHashSet<int> Err);
