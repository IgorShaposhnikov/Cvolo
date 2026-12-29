using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirVerifierTests : CompilerTestBase
{
	private const string File = "DefiniteAssignment/ScalarMirBranch.cvl";

	/// <summary>
	/// The actual bound body supplies the selected invocation and effective
	/// default. Each branch has independent storage and explicit exit edges.
	/// </summary>
	[Fact]
	public void LoweringRetainsSelectedCallsAndLexicalEdges()
	{
		var (hir, mir) = LowerChoose();
		Assert.True(MirStructuralVerifier.IsValid(mir));
		Assert.Same(hir.Revision, mir.SourceRevision);
		Assert.Equal(hir.Signature, mir.Signature);

		var entry = mir.Blocks[mir.Entry.Ordinal];
		var branch = Assert.IsType<MirBranch>(entry.Terminator);
		var call = Assert.Single(entry.Instructions.OfType<MirInvoke>());
		Assert.Same(hir.Operations.OfType<HirCall>().First().Selection, call.Selection);
		Assert.Equal(2, call.Arguments.Length);
		var defaultValue = Assert.IsType<MirDefaultConstant>(entry.Instructions[call.Arguments[1].Ordinal]);
		Assert.Equal("5", defaultValue.Value.Value);
		Assert.Equal(1, defaultValue.Origin.DefaultParameter);
		Assert.True(call.Arguments[0].Ordinal < call.Arguments[1].Ordinal);

		var thenBlock = mir.Blocks[branch.WhenTrue.Target.Ordinal];
		var elseBlock = mir.Blocks[branch.WhenFalse.Target.Ordinal];
		Assert.Equal(thenBlock.Scope, Assert.Single(branch.WhenTrue.EnteredScopes));
		Assert.Equal(elseBlock.Scope, Assert.Single(branch.WhenFalse.EnteredScopes));
		Assert.Empty(branch.WhenTrue.ExitedScopes);
		Assert.Single(thenBlock.Instructions.OfType<MirInvoke>());
		Assert.Single(thenBlock.Instructions.OfType<MirStore>());
		var join = Assert.IsType<MirGoto>(thenBlock.Terminator);
		Assert.Equal(thenBlock.Scope, Assert.Single(join.Edge.ExitedScopes));
		Assert.Equal(mir.RootScope, mir.Blocks[join.Edge.Target.Ordinal].Scope);

		var returned = Assert.IsType<MirReturn>(elseBlock.Terminator);
		Assert.Equal(new[] { elseBlock.Scope, mir.RootScope }, returned.ExitedScopes);
		Assert.Equal(elseBlock.Id, returned.Value!.Value.Block);
	}

	/// <summary>
	/// A graph cannot accept an operand or edge from a different revision,
	/// a forward operand, an invalid scalar type, or a missing scope exit.
	/// </summary>
	[Theory]
	[InlineData("foreign-block")]
	[InlineData("foreign-value")]
	[InlineData("forward-value")]
	[InlineData("wrong-condition")]
	[InlineData("wrong-call-argument")]
	[InlineData("foreign-local")]
	[InlineData("missing-scope-entry")]
	[InlineData("missing-return-exit")]
	[InlineData("stale-revision")]
	public void RejectsMalformedGraph(string fault)
	{
		var (_, mir) = LowerChoose();
		var entry = mir.Blocks[mir.Entry.Ordinal];
		var branch = Assert.IsType<MirBranch>(entry.Terminator);
		var foreignBlock = new MirBlockId(new MirGraphRevision(), entry.Id.Ordinal);
		var call = Assert.Single(entry.Instructions.OfType<MirInvoke>());
		var callIndex = entry.Instructions.IndexOf(call);

		switch (fault)
		{
			case "foreign-block":
				entry = entry with { Terminator = branch with { WhenTrue = branch.WhenTrue with { Target = foreignBlock } } };
				break;

			case "foreign-value":
				entry = entry with { Terminator = branch with { Condition = new MirValueId(foreignBlock, branch.Condition.Ordinal) } };
				break;

			case "forward-value":
				entry = entry with { Terminator = branch with { Condition = new MirValueId(entry.Id, entry.Instructions.Length) } };
				break;

			case "wrong-condition":
				entry = entry with { Terminator = branch with { Condition = new MirValueId(entry.Id, callIndex) } };
				break;

			case "wrong-call-argument":
				var wrongDefault = call.Arguments.SetItem(1, call.Arguments[0]);
				entry = entry with { Instructions = entry.Instructions.SetItem(callIndex, call with { Arguments = wrongDefault }) };
				break;

			case "foreign-local":
				var begin = Assert.Single(entry.Instructions.OfType<MirStorageBegin>());
				var foreignLocal = new HirLocalId(new HirBodyRevision(), begin.Local.Ordinal);
				entry = entry with { Instructions = entry.Instructions.SetItem(entry.Instructions.IndexOf(begin), begin with { Local = foreignLocal }) };
				break;

			case "missing-scope-entry":
				entry = entry with { Terminator = branch with { WhenTrue = branch.WhenTrue with { EnteredScopes = [] } } };
				break;

			case "missing-return-exit":
				var alternative = mir.Blocks[branch.WhenFalse.Target.Ordinal];
				var returned = Assert.IsType<MirReturn>(alternative.Terminator);
				mir = mir with { Blocks = mir.Blocks.SetItem(alternative.Id.Ordinal, alternative with { Terminator = returned with { ExitedScopes = [] } }) };
				break;

			case "stale-revision":
				mir = mir with { Revision = new MirGraphRevision() };
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		mir = mir with { Blocks = mir.Blocks.SetItem(entry.Id.Ordinal, entry) };
		Assert.False(MirStructuralVerifier.IsValid(mir));
	}

	/// <summary>
	/// Changing a scalar operation's type must fail the shared typed
	/// primitive contract instead of reaching a backend with a guessed type.
	/// </summary>
	[Fact]
	public void RejectsInvalidPrimitiveResult()
	{
		var (_, mir) = LowerChoose();
		var block = Assert.Single(mir.Blocks, candidate => candidate.Instructions.OfType<MirScalarBinary>().Any(binary => binary.Operator == "+"));
		var binary = Assert.Single(block.Instructions.OfType<MirScalarBinary>());
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(binary), binary with { Type = TypeSymbol.Bool.Identity }) };
		Assert.False(MirStructuralVerifier.IsValid(mir with { Blocks = mir.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Construction cannot publish a block with no terminator, append after
	/// a terminator, or mutate a graph after freezing.
	/// </summary>
	[Fact]
	public void BuilderEnforcesGraphLifecycle()
	{
		var (hir, _) = LowerChoose();
		var builder = new MirBuilder(hir);
		builder.AddScope(hir.Root, null);
		var entry = builder.CreateBlock(hir.Root.Id);
		builder.SelectBlock(entry);
		Assert.Throws<InvalidOperationException>(() => builder.Freeze(entry));
		builder.Terminate(new MirReturn(hir.Root.Origin, null, builder.ExitPath()));
		Assert.Throws<InvalidOperationException>(() => builder.Append(new MirStorageBegin(hir.Root.Origin, hir.Locals[0].Id)));
		Assert.Throws<InvalidOperationException>(() => builder.SelectBlock(entry));
		var graph = builder.Freeze(entry);
		Assert.False(MirStructuralVerifier.IsValid(graph));
		Assert.Throws<InvalidOperationException>(() => builder.CreateBlock(hir.Root.Id));
	}

	/// <summary>
	/// Previously unavailable guarded scalar expressions now produce a
	/// complete graph with explicit failure edges and a typed merge.
	/// </summary>
	[Fact]
	public void GuardedScalarFamilyPublishesCompleteGraph()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarNumericBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		Assert.Equal(2, graph.Blocks.Count(block => block.Terminator is MirIntegerBranch));
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirBlockParameter>()));
	}

	/// <summary>
	/// Recovery and dependent bodies retain their original status and
	/// diagnostics. Only concrete, structurally valid HIR enters lowering.
	/// </summary>
	[Fact]
	public void RecoveryCannotBecomeMir()
	{
		var (units, context) = AnalyzeProject("Generics/BoundRecoveryBodies.cvl");
		var unit = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<Cvolo.Core.AST.Base.CompilationUnitSyntax>>(units),
			candidate => Path.GetFileName(candidate.Context.FilePath) == "BoundRecoveryBodies.cvl");
		var declarations = unit.Members.OfType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>().ToDictionary(function => function.Name);
		foreach (var name in new[] { "InvalidBoundBody", "BoundRecoveryIdentity" })
		{
			var input = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declarations[name]));
			var result = Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(input));
			Assert.Equal(MirUnavailableKind.UnavailableHir, result.Kind);
			Assert.Same(input, result.Source);
		}
	}

	/// <summary>
	/// Previously unrepresented reusable HIR families lower to structurally
	/// verified graphs with their selected operations intact.
	/// </summary>
	[Theory]
	[InlineData("Collections/ArrayReplication.cvl", "main")]
	[InlineData("Optionals/OptionalRefNpo.cvl", "main")]
	[InlineData("Optionals/OptionalIsPattern.cvl", "main")]
	[InlineData("NPO/NpoIsPattern.cvl", "main")]
	[InlineData("Finally/BoundResultCleanupOnExit.cvl", "Compute")]
	public void ExpandedHirFamiliesLowerToVerifiedGraph(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var lowered = Assert.IsType<MirLoweredBody>(result);
		Assert.True(MirStructuralVerifier.IsValid(lowered.Body));
	}

	/// <summary>
	/// No instruction can be appended or emitted after a terminator, and
	/// terminated blocks cannot be reopened for insertion.
	/// </summary>
	[Fact]
	public void BuilderRejectsTerminatedBlockEmission()
	{
		var (hir, _) = LowerChoose();
		var builder = new MirBuilder(hir);
		builder.BeginBody();
		builder.AddScope(hir.Root, null);
		var entry = builder.CreateBlock(hir.Root.Id);
		builder.SetInsertionBlock(entry);
		var constant = builder.EmitOperation(new MirIntegerConstant(hir.Root.Origin, TypeSymbol.Int.Identity, 1));
		Assert.False(constant.Terminated);
		Assert.NotNull(constant.Value);
		builder.Terminate(new MirReturn(hir.Root.Origin, constant.Value, builder.ExitPath()));

		Assert.Throws<InvalidOperationException>(() =>
			builder.EmitOperation(new MirIntegerConstant(hir.Root.Origin, TypeSymbol.Int.Identity, 2)));
		Assert.Throws<InvalidOperationException>(() =>
			builder.Append(new MirIntegerConstant(hir.Root.Origin, TypeSymbol.Int.Identity, 3)));
		Assert.Throws<InvalidOperationException>(() => builder.SetInsertionBlock(entry));
		Assert.Throws<InvalidOperationException>(() =>
			builder.Terminate(new MirTrap(hir.Root.Origin, MirTrapKind.Bounds)));
	}

	/// <summary>
	/// Typed block parameters require an incoming edge argument of the exact
	/// parameter type; the builder never invents a zero/default merge input.
	/// </summary>
	[Fact]
	public void BuilderRequiresTypedMergeInputs()
	{
		var (hir, _) = LowerChoose();
		var parameter = new MirBlockParameter(hir.Root.Origin, TypeSymbol.Int.Identity);
		var missing = new MirBuilder(hir);
		missing.AddScope(hir.Root, null);
		var missingEntry = missing.CreateBlock(hir.Root.Id);
		var missingMerge = missing.CreateBlock(hir.Root.Id, [parameter]);
		missing.SelectBlock(missingMerge);
		missing.Terminate(new MirReturn(hir.Root.Origin, new MirValueId(missingMerge, 0), missing.ExitPath()));
		missing.SelectBlock(missingEntry);
		missing.AppendValue(new MirIntegerConstant(hir.Root.Origin, TypeSymbol.Int.Identity, 1));
		missing.Terminate(new MirGoto(hir.Root.Origin, missing.Edge(missingMerge)));
		Assert.Throws<InvalidOperationException>(() => missing.SealGraph(missingEntry));

		var wrongType = new MirBuilder(hir);
		wrongType.AddScope(hir.Root, null);
		var wrongEntry = wrongType.CreateBlock(hir.Root.Id);
		var wrongMerge = wrongType.CreateBlock(hir.Root.Id, [parameter]);
		wrongType.SelectBlock(wrongMerge);
		wrongType.Terminate(new MirReturn(hir.Root.Origin, new MirValueId(wrongMerge, 0), wrongType.ExitPath()));
		wrongType.SelectBlock(wrongEntry);
		var wrongValue = wrongType.AppendValue(new MirBooleanConstant(hir.Root.Origin, TypeSymbol.Bool.Identity, true));
		wrongType.Terminate(new MirGoto(hir.Root.Origin, wrongType.Edge(wrongMerge) with { Arguments = [wrongValue] }));
		Assert.Throws<InvalidOperationException>(() => wrongType.SealGraph(wrongEntry));

		var valid = new MirBuilder(hir);
		valid.AddScope(hir.Root, null);
		var entry = valid.CreateBlock(hir.Root.Id);
		var merge = valid.CreateBlock(hir.Root.Id, [parameter]);
		valid.SelectBlock(merge);
		valid.Terminate(new MirReturn(hir.Root.Origin, new MirValueId(merge, 0), valid.ExitPath()));
		valid.SelectBlock(entry);
		var value = valid.AppendValue(new MirIntegerConstant(hir.Root.Origin, TypeSymbol.Int.Identity, 1));
		valid.Terminate(new MirGoto(hir.Root.Origin, valid.Edge(merge) with { Arguments = [value] }));
		var graph = valid.SealGraph(entry);
		Assert.Equal(MirGraphState.Built, graph.GraphState);
	}

	/// <summary>
	/// A sealed graph is immutable, keeps exact body/environment identity,
	/// and a revision remap cannot alias the old graph or its IDs.
	/// </summary>
	[Fact]
	public void SealedGraphIsImmutableAcrossRevisions()
	{
		var (hir, _) = LowerChoose();
		var builder = new MirBuilder(hir);
		builder.AddScope(hir.Root, null);
		var entry = builder.CreateBlock(hir.Root.Id);
		builder.SelectBlock(entry);
		var value = builder.AppendValue(new MirIntegerConstant(hir.Root.Origin, TypeSymbol.Int.Identity, 1));
		builder.Terminate(new MirReturn(hir.Root.Origin, value, builder.ExitPath()));
		var graph = builder.SealGraph(entry);

		Assert.Equal(MirGraphState.Built, graph.GraphState);
		Assert.NotNull(graph.BodyInstanceId);
		Assert.Same(graph.Revision, graph.BodyInstanceId!.Revision);
		Assert.Equal(hir.BodyInstanceId, graph.BodyInstanceId.Source);
		Assert.NotNull(graph.EnvironmentId);
		Assert.Equal(hir.EnvironmentId, graph.EnvironmentId!.Source);
		Assert.Null(MirFunction.Create(graph));
		Assert.Throws<InvalidOperationException>(() => builder.SealGraph(entry));
		Assert.Throws<InvalidOperationException>(() =>
			builder.Append(new MirBooleanConstant(hir.Root.Origin, TypeSymbol.Bool.Identity, false)));

		var remapped = MirGraphRemap.RemapRevision(graph);
		Assert.NotSame(graph.Revision, remapped.Revision);
		Assert.NotSame(graph.BodyInstanceId, remapped.BodyInstanceId);
		Assert.Same(remapped.Revision, remapped.BodyInstanceId!.Revision);
		Assert.Equal(graph.BodyInstanceId.Source, remapped.BodyInstanceId.Source);
		Assert.Equal(graph.Blocks.Length, remapped.Blocks.Length);
		Assert.Same(graph.Revision, graph.Blocks[0].Id.Revision);
		Assert.Same(remapped.Revision, remapped.Blocks[0].Id.Revision);
	}

	/// <summary>
	/// Deterministic MIR inspection text is stable across independent
	/// rebuilds and reports the verified lifecycle state.
	/// </summary>
	[Fact]
	public void DeterministicMirDumpStableAcrossRebuilds()
	{
		var (_, first) = LowerChoose();
		var (_, second) = LowerChoose();
		var firstDump = MirDump.Write(first);
		var secondDump = MirDump.Write(second);

		Assert.Equal(firstDump, secondDump);
		Assert.Contains("MIR body ", firstDump, StringComparison.Ordinal);
		Assert.Contains("state=Verified", firstDump, StringComparison.Ordinal);
		Assert.Contains("status=verified concrete=true verified=true", firstDump, StringComparison.Ordinal);
		Assert.Contains("blocks [", firstDump, StringComparison.Ordinal);
		Assert.Contains("origin(", firstDump, StringComparison.Ordinal);
		Assert.DoesNotContain("System.Object", firstDump, StringComparison.Ordinal);
		var firstCfg = MirControlFlowDump.Write(first);
		var secondCfg = MirControlFlowDump.Write(second);
		Assert.Equal(firstCfg, secondCfg);
		Assert.Contains("CFG body ", firstCfg, StringComparison.Ordinal);
		Assert.Contains("status=verified concrete=true verified=true", firstCfg, StringComparison.Ordinal);
		Assert.Contains("edge \"true\" target=B", firstCfg, StringComparison.Ordinal);
		Assert.Contains("origin(", firstCfg, StringComparison.Ordinal);
	}

	/// <summary>
	/// A call result must match its selected return type and carry every
	/// effective argument, including bound defaults.
	/// </summary>
	[Theory]
	[InlineData("wrong-return-type")]
	[InlineData("missing-default")]
	public void RejectsCallReturnAndEffectiveArgumentMismatch(string fault)
	{
		var (_, mir) = LowerChoose();
		var entry = mir.Blocks[mir.Entry.Ordinal];
		var call = Assert.Single(entry.Instructions.OfType<MirInvoke>());
		var callIndex = entry.Instructions.IndexOf(call);
		var invalid = fault == "wrong-return-type"
			? call with { Type = TypeSymbol.Bool.Identity }
			: call with { Arguments = call.Arguments.RemoveAt(call.Arguments.Length - 1) };
		entry = entry with { Instructions = entry.Instructions.SetItem(callIndex, invalid) };
		var changed = mir with { Blocks = mir.Blocks.SetItem(entry.Id.Ordinal, entry) };

		Assert.False(MirStructuralVerifier.IsStructurallyValid(changed));
		Assert.False(MirSemanticVerifier.IsValid(changed));
	}

	/// <summary>
	/// Boolean, integer and floating guards must use the exact scalar
	/// operand kinds expected by their selected branch terminator.
	/// </summary>
	[Fact]
	public void RejectsInvalidGuardedScalarBranch()
	{
		var graph = LowerNamed("NumericConversions/BoundMirNumericDomains.cvl", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirFloatCastBranch);
		var guard = Assert.IsType<MirFloatCastBranch>(block.Terminator);
		var invalidBlock = block with { Terminator = guard with { Target = TypeSymbol.Bool.Identity } };
		var changed = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.False(MirStructuralVerifier.IsStructurallyValid(changed));
		Assert.False(MirSemanticVerifier.IsValid(changed));
	}

	/// <summary>
	/// Integer guards require valid scalar operand types and a legal failure
	/// path; a boolean or wrong-width guard cannot authorize the operation.
	/// </summary>
	[Theory]
	[InlineData("missing-checks")]
	[InlineData("wrong-shift-width")]
	public void RejectsMalformedIntegerGuard(string fault)
	{
		var graph = LowerNamed("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", "Shift");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirIntegerBranch);
		var guard = Assert.IsType<MirIntegerBranch>(block.Terminator);
		var success = graph.Blocks[guard.Valid.Target.Ordinal];
		var operation = Assert.IsType<MirScalarBinary>(success.Instructions[0]);
		switch (fault)
		{
			case "missing-checks":
				success = success with { Instructions = success.Instructions.SetItem(0, operation with { EdgeChecks = default }) };
				break;
			case "wrong-shift-width":
				var checks = guard.Checks with { ValueBitWidth = 64 };
				block = block with { Terminator = guard with { Checks = checks } };
				success = success with { Instructions = success.Instructions.SetItem(0, operation with { EdgeChecks = checks }) };
				break;
			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block).SetItem(success.Id.Ordinal, success) };
		Assert.False(MirStructuralVerifier.IsStructurallyValid(graph));
		Assert.False(MirSemanticVerifier.IsValid(graph));
	}

	private MirBody LowerNamed(string fixture, string name)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}

	private (HirBody Hir, MirBody Mir) LowerChoose()
	{
		var (_, context) = AnalyzeProject(File);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? $"{unavailable.Kind}: {unavailable.Reason}" : "Unexpected lowering result.");
		return (input.Body, Assert.IsType<MirLoweredBody>(result).Body);
	}
}
