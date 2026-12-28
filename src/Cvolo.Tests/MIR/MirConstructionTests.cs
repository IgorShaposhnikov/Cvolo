using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirConstructionTests : CompilerTestBase
{
	/// <summary>
	/// Fresh construction reserves its destination before the effective
	/// argument list, then initializes the local with the constructed value.
	/// The receiver for the later method invocation remains a place.
	/// </summary>
	[Fact]
	public void ConstructorsAndInstanceCallKeepSelectedReceivers()
	{
		var (hir, graph) = Lower("Objects/BoundConstructorCalls.cvl", "Calculate");
		var constructors = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirConstruct>()).ToArray();
		Assert.Equal(2, constructors.Length);
		foreach (var construct in constructors)
		{
			Assert.IsType<MirConstructionAddress>(Place(graph, construct.Destination));
			Assert.All(construct.Arguments, argument =>
			{
				Assert.Equal(construct.Destination.Block, argument.Block);
				Assert.True(construct.Destination.Ordinal < argument.Ordinal);
			});
			Assert.Same(Assert.Single(hir.Operations.OfType<HirCall>(), call => call.Origin == construct.Origin).Selection, construct.Selection);
		}

		Assert.Equal(2, Assert.IsType<MirDefaultConstant>(Value(graph, constructors[0].Arguments[1])).Origin.DefaultParameter);
		var invocation = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			call => call.Receiver.HasValue);
		Assert.IsType<MirLocalAddress>(Place(graph, invocation.Receiver!.Value));
		Assert.Equal(HirReceiverKind.ExplicitValue, invocation.Selection.Receiver!.Source.Kind);
	}

	/// <summary>
	/// Both constructor bodies retain their caller-owned destination.
	/// Delegation invokes the selected constructor on that destination,
	/// not a fresh temporary with a separate lifetime.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ConstructorBodyRetainsDestinationAndDelegation(bool delegates)
	{
		var (units, context) = AnalyzeProject("Objects/BoundConstructorCalls.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(units!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(),
			candidate => candidate.ExtendedTypeName == "Counter");
		var declaration = Assert.Single(extension.Constructors, candidate => candidate.HasConstructorInitializer == delegates);
		var hir = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var graph = Lower(hir);
		Assert.Equal(hir.ConstructorOwner, graph.ConstructorOwner);
		Assert.Equal(hir.Receiver, graph.Receiver);
		Assert.True(graph.Signature.ReturnType.Equals(TypeSymbol.Void.Identity));
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirConstructionAddress>()));
		Assert.Equal(delegates, graph.HasDelegation);
		var invocations = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		if (delegates)
		{
			var invocation = Assert.Single(invocations);
			Assert.Equal(HirReceiverKind.DelegatingDestination, invocation.Selection.Receiver!.Source.Kind);
			Assert.IsType<MirDereferenceAddress>(Place(graph, invocation.Receiver!.Value));
			Assert.Equal(TypeSymbol.Void.Identity, invocation.Type);
		}
		else
		{
			Assert.Empty(invocations);
		}
	}

	/// <summary>
	/// The new constructor's argument is evaluated while the old owner
	/// still exists. Only after the old cleanup phase may the selected
	/// constructor execute on the captured destination.
	/// </summary>
	[Fact]
	public void InPlaceReplacementStagesArgumentsBeforeDestroy()
	{
		var (hir, graph) = Lower("Objects/BoundMirConstructorReplacement.cvl", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var begin = Assert.Single(block.Instructions.OfType<MirBeginConstructorReplacement>());
		var argument = Assert.IsType<MirInvoke>(Value(graph, Assert.Single(begin.Arguments)));
		var index = block.Instructions.IndexOf(begin);
		Assert.True(block.Instructions.IndexOf(argument) < index);
		Assert.Equal(DestinationCleanupPlan.WholeLive, begin.Cleanup);
		Assert.Equal(begin.Destination, Assert.IsType<MirDestroyOld>(block.Instructions[index + 1]).Destination);
		var construct = Assert.IsType<MirConstructInto>(block.Instructions[index + 2]);
		Assert.Equal(begin.Destination, construct.Destination);
		Assert.Equal(begin.Arguments.ToArray(), construct.Arguments.ToArray());
		Assert.Same(begin.Selection, construct.Selection);
		Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(block.Instructions[index + 3]).Destination);
		Assert.Single(block.Instructions.OfType<MirConstruct>());
		var replacement = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		Assert.Same(Assert.IsType<HirCall>(hir.GetOperation(replacement.Value)).Selection, begin.Selection);

		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(index + 1, construct)
				.SetItem(index + 2, block.Instructions[index + 1])
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// Rebinding a reference slot and storing through a referent are
	/// separate typed operations; neither changes the selected capability.
	/// </summary>
	[Fact]
	public void ReferenceSlotAndReferentRemainDistinct()
	{
		var (_, graph) = Lower("DefiniteAssignment/BoundReferenceAssignments.cvl", "UpdateReference");
		var block = Assert.Single(graph.Blocks);
		var rebind = Assert.Single(block.Instructions.OfType<MirRebindReference>());
		var slot = Assert.IsType<MirLocalAddress>(Place(graph, rebind.Slot));
		Assert.IsType<HirReferenceShape>(graph.StorageShapes[slot.Type]);
		Assert.IsType<MirBorrow>(Value(graph, rebind.Value));
		var store = Assert.Single(block.Instructions.OfType<MirStore>());
		var referent = Assert.IsType<MirDereferenceAddress>(Place(graph, store.Place));
		Assert.IsType<HirStructShape>(graph.StorageShapes[referent.Type]);
		Assert.True(referent.IsWritable);
		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(rebind),
			new MirStore(rebind.Origin, rebind.Slot, rebind.Value))
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// Recursive default formation retains the actual aggregate element
	/// and its canonical tagged Option, not a scalar zero-filled array.
	/// </summary>
	[Fact]
	public void AggregateArrayDefaultRetainsLogicalElementShape()
	{
		var (hir, graph) = Lower("ContextualDefault/BoundAggregateArray.cvl", "Calculate");
		var source = Assert.Single(hir.Operations.OfType<HirFormDefault>());
		var formation = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirFormDefault>()));
		Assert.Equal(source.Type, formation.Type);
		Assert.Equal(source.Formation, formation.Formation);
		var array = Assert.IsType<HirArrayShape>(graph.StorageShapes[formation.Type]);
		Assert.Equal(3, array.Extent);
		var element = Assert.IsType<HirStructShape>(graph.StorageShapes[array.Element]);
		Assert.IsType<HirOptionShape>(graph.StorageShapes[element.Fields[0].Type]);
		Assert.True(HirDefaultRecipe.IsSupported(array.Type, graph.StorageShapes));
		var indices = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirIndexAddress>()).ToArray();
		Assert.NotEmpty(indices);
		Assert.All(indices, index =>
		{
			Assert.Equal(array.Element, index.Type);
			Assert.Equal(array.Extent, index.Extent);
		});
	}

	/// <summary>
	/// Nominal enum array elements are formed and projected with their
	/// declaration identity rather than the underlying integer type.
	/// </summary>
	[Fact]
	public void EnumArrayRetainsNominalElementType()
	{
		var (_, graph) = Lower("ContextualDefault/BoundAggregateArray.cvl", "SelectEnum");
		var array = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirArrayValue>()));
		var shape = Assert.IsType<HirArrayShape>(graph.StorageShapes[array.Type]);
		Assert.IsType<HirEnumShape>(graph.StorageShapes[shape.Element]);
		Assert.All(array.Elements, operand =>
			Assert.Equal(shape.Element, Assert.IsType<MirEnumConstant>(Value(graph, operand)).Type));
		var projection = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirIndexAddress>()));
		Assert.Equal(shape.Element, projection.Type);
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var hir = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		return (hir, Lower(hir));
	}

	private static MirBody Lower(HirBody hir)
	{
		var result = MirLowerer.Lower(new HirConcreteBody(hir));
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return graph;
	}

	private static MirInstruction Place(MirBody graph, MirPlaceId id)
	{
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}

	private static MirInstruction Value(MirBody graph, MirValueId id)
	{
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
