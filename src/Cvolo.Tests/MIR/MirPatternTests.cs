using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirPatternTests : CompilerTestBase
{
	/// <summary>
	/// Dispatch keeps the evaluated subject, logical variants and exact
	/// unmatched policy. A promoted payload belongs to its matched arm.
	/// </summary>
	[Theory]
	[InlineData("Unions/BoundUnionDispatch.cvl", "Read", false)]
	[InlineData("Unions/BoundUnionDispatch.cvl", "ReadState", true)]
	[InlineData("Unions/BoundReferenceSwitch.cvl", "Update", false)]
	[InlineData("Unions/BoundReferenceSwitch.cvl", "ReadPayload", false)]
	[InlineData("NPO/BoundNullablePatterns.cvl", "Dispatch", false)]
	public void SwitchRetainsSelectionAndMatchedBindings(string file, string function, bool traps)
	{
		var (hir, graph) = Lower(file, function);
		var selected = Assert.Single(hir.Operations.OfType<HirSwitch>());
		var dispatch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSwitch>());
		Assert.Equal(selected.SubjectType, dispatch.Owner);
		Assert.Equal(traps, dispatch.TrapUnmatched);
		Assert.Equal(selected.Arms.Where(arm => arm.VariantOrdinal.HasValue).Select(arm => arm.VariantOrdinal!.Value),
			dispatch.Cases.Select(arm => arm.VariantOrdinal));
		if (traps)
			Assert.Equal(MirTrapKind.UnmatchedEnum, Assert.IsType<MirTrap>(graph.Blocks[dispatch.Otherwise.Target.Ordinal].Terminator).Kind);

		foreach (var arm in selected.Arms.Where(arm => arm.Binding.HasValue))
		{
			var edge = Assert.Single(dispatch.Cases, item => item.VariantOrdinal == arm.VariantOrdinal).Edge;
			var matched = graph.Blocks[edge.Target.Ordinal];
			var payload = Assert.Single(matched.Instructions.OfType<MirPatternPayload>());
			Assert.Equal(dispatch.Subject, payload.Subject);
			Assert.Equal(dispatch.Owner, payload.Owner);
			Assert.Equal(arm.VariantOrdinal, payload.VariantOrdinal);
			Assert.Equal(hir.Locals[arm.Binding!.Value.Ordinal].Type, payload.Type);
			Assert.Equal(arm.Binding.Value, Assert.Single(matched.Instructions.OfType<MirInitialize>()).Local);
		}
	}

	/// <summary>
	/// A nullable reference pattern retains the inner reference identity
	/// and only initializes the binding on the true edge.
	/// </summary>
	[Fact]
	public void NullablePatternRetainsInnerLoan()
	{
		var (hir, graph) = Lower("NPO/BoundNullablePatterns.cvl", "Match");
		var selection = Assert.Single(hir.Operations.OfType<HirIf>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var test = Assert.IsType<MirVariantTest>(Instruction(graph, branch.Condition));
		var matched = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var payload = Assert.Single(matched.Instructions.OfType<MirPatternPayload>());
		Assert.Equal(test.Operand, payload.Subject);
		var option = Assert.IsType<HirOptionShape>(graph.StorageShapes[payload.Owner]);
		Assert.True(option.IsNpo);
		Assert.Equal(option.Payload, payload.Type);
		Assert.Equal(selection.PatternBinding, Assert.Single(matched.Instructions.OfType<MirInitialize>()).Local);
		Assert.Empty(graph.Blocks[branch.WhenFalse.Target.Ordinal].Instructions.OfType<MirPatternPayload>());
	}

	/// <summary>
	/// The guard uses the actual optional receiver. Arguments and the
	/// selected member execute only in Some. Void has no merge value;
	/// nonvoid results preserve an additional nominal Option layer.
	/// </summary>
	[Theory]
	[InlineData("ReadChainField", false, false)]
	[InlineData("ReadChainMethod", true, false)]
	[InlineData("RunChainVoid", true, true)]
	public void OptionalChainOnlyEvaluatesSelectedMember(string function, bool method, bool isVoid)
	{
		var (hir, graph) = Lower("OptionalChaining/BoundChain/BoundChain.cvl", function);
		var chain = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var payload = Assert.Single(some.Instructions.OfType<MirOptionPayload>());
		Assert.Equal(branch.Option, payload.Option);
		Assert.Empty(none.Instructions.OfType<MirOptionalInvoke>());
		Assert.Empty(none.Instructions.OfType<MirInvoke>());
		if (method)
		{
			var selected = Assert.IsType<HirOptionalMethod>(chain.Member);
			var invoke = Assert.Single(some.Instructions.OfType<MirOptionalInvoke>());
			Assert.Equal(selected.Signature, invoke.Signature);
			Assert.Same(payload, Instruction(graph, invoke.Receiver));
			Assert.IsType<MirInvoke>(Instruction(graph, Assert.Single(invoke.Arguments)));
		}
		else
		{
			var field = Assert.Single(some.Instructions.OfType<MirValueField>());
			Assert.Equal(Assert.IsType<HirOptionalField>(chain.Member).Ordinal, field.FieldOrdinal);
		}

		var present = Assert.IsType<MirGoto>(some.Terminator).Edge;
		var absent = Assert.IsType<MirGoto>(none.Terminator).Edge;
		Assert.Equal(present.Target, absent.Target);
		var join = graph.Blocks[present.Target.Ordinal];
		if (isVoid)
		{
			Assert.Empty(present.Arguments);
			Assert.Empty(absent.Arguments);
			Assert.Empty(join.Instructions.OfType<MirBlockParameter>());
		}
		else
		{
			var shape = Assert.IsType<HirOptionShape>(graph.StorageShapes[chain.Type]);
			var wrapped = Assert.IsType<MirTaggedValue>(Instruction(graph, Assert.Single(present.Arguments)));
			var missing = Assert.IsType<MirTaggedValue>(Instruction(graph, Assert.Single(absent.Arguments)));
			Assert.Equal(shape.SomeOrdinal, wrapped.VariantOrdinal);
			Assert.Equal(shape.NoneOrdinal, missing.VariantOrdinal);
			Assert.Null(missing.Payload);
			Assert.Equal(chain.MemberType, shape.Payload);
			Assert.Equal(chain.Type, Assert.Single(join.Instructions.OfType<MirBlockParameter>()).Type);
		}
	}

	/// <summary>
	/// Reject duplicate cases, incompatible variant bindings and an
	/// unmatched enum route that no longer reaches its selected trap.
	/// </summary>
	[Theory]
	[InlineData("duplicate-case")]
	[InlineData("wrong-payload")]
	[InlineData("missing-trap")]
	public void RejectsMalformedDispatch(string fault)
	{
		var (_, graph) = Lower("Unions/BoundUnionDispatch.cvl", fault == "missing-trap" ? "ReadState" : "Read");
		var source = Assert.Single(graph.Blocks, block => block.Terminator is MirSwitch);
		var dispatch = Assert.IsType<MirSwitch>(source.Terminator);
		switch (fault)
		{
			case "duplicate-case":
				source = source with { Terminator = dispatch with { Cases = dispatch.Cases.Add(dispatch.Cases[0]) } };
				break;

			case "wrong-payload":
			{
				var target = graph.Blocks[dispatch.Cases[0].Edge.Target.Ordinal];
				var payload = Assert.Single(target.Instructions.OfType<MirPatternPayload>());
				target = target with { Instructions = target.Instructions.SetItem(target.Instructions.IndexOf(payload), payload with { VariantOrdinal = dispatch.Cases[1].VariantOrdinal }) };
				graph = graph with { Blocks = graph.Blocks.SetItem(target.Id.Ordinal, target) };
				break;
			}

			case "missing-trap":
				source = source with { Terminator = dispatch with { TrapUnmatched = false } };
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		graph = graph with { Blocks = graph.Blocks.SetItem(source.Id.Ordinal, source) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private static MirInstruction Instruction(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
