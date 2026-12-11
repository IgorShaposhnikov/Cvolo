using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirBackingTests : CompilerTestBase
{
	/// <summary>
	/// A safe slice subscript checks the captured original-width index and
	/// the same descriptor used by its projection. Iteration captures the
	/// descriptor and its extent once instead of checking a new source.
	/// </summary>
	[Fact]
	public void SliceAccessAndIterationRetainBackingAndBounds()
	{
		var (hir, graph) = Lower("Collections/BoundSlicePlaces.cvl", "SumSlice");
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceBoundsBranch>());
		var address = Assert.Single(graph.Blocks[guard.Valid.Target.Ordinal].Instructions.OfType<MirSliceAddress>());
		Assert.Equal(guard.Slice, address.Slice);
		Assert.Equal(guard.Index, address.Index);
		Assert.Equal(guard.Length, address.Length);
		Assert.Equal(TypeSymbol.Long.Identity, Assert.IsAssignableFrom<MirValueInstruction>(Instruction(graph, guard.Index)).Type);
		Assert.Equal(guard.Slice, Assert.IsType<MirSliceLength>(Instruction(graph, guard.Length)).Slice);
		Assert.Equal(MirTrapKind.Bounds, Assert.IsType<MirTrap>(graph.Blocks[guard.Invalid.Target.Ordinal].Terminator).Kind);

		var loop = Assert.Single(hir.Operations.OfType<HirForeach>());
		var iteration = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceIterationBranch>());
		var item = graph.Blocks[iteration.InRange.Target.Ordinal];
		var projection = Assert.Single(item.Instructions.OfType<MirSliceAddress>());
		Assert.Equal(iteration.Slice, projection.Slice);
		Assert.Equal(iteration.Index, projection.Index);
		Assert.Equal(iteration.Length, projection.Length);
		Assert.Equal(loop.Body.Id, item.Scope);
		Assert.Contains(loop.LoopScope, iteration.Exhausted.ExitedScopes);
		Assert.Equal(iteration.Slice, Assert.IsType<MirSliceLength>(Instruction(graph, iteration.Length)).Slice);

		var (_, caller) = Lower("Collections/BoundSlicePlaces.cvl", "RunSlice");
		var view = Assert.Single(caller.Blocks.SelectMany(block => block.Instructions.OfType<MirSliceView>()));
		Assert.Equal(3, view.Extent);
		var invoke = Assert.Single(caller.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.Same(view, Instruction(caller, invoke.Arguments[0]));
	}

	/// <summary>
	/// Heap objects reserve backing storage before initializing fields.
	/// Heap arrays use the evaluated count, publish uninitialized elements,
	/// and both backing owners belong to reverse lexical exit cleanup.
	/// </summary>
	[Fact]
	public void HeapReservationAndPublicationRetainExactBackingOwners()
	{
		var (hir, graph) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var declarations = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, declarations.Length);
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		var reserves = instructions.OfType<MirHeapReserve>().ToArray();
		Assert.Equal(2, reserves.Length);
		var objectReservation = Assert.Single(reserves, reserve => reserve.Kind == HirHeapKind.Object);
		var arrayReservation = Assert.Single(reserves, reserve => reserve.Kind == HirHeapKind.Array);
		Assert.Equal(declarations[0].Local, objectReservation.Local);
		Assert.Equal(declarations[1].Local, arrayReservation.Local);
		Assert.Null(objectReservation.Count);
		var fields = instructions.OfType<MirHeapInitializeField>().ToArray();
		Assert.Equal(new[] { 0, 1 }, fields.Select(field => field.FieldOrdinal));
		Assert.All(fields, field => Assert.Same(objectReservation, graph.Blocks[field.Allocation.Block.Ordinal].Instructions[field.Allocation.Ordinal]));
		var objectIndex = Array.IndexOf(instructions, objectReservation);
		Assert.All(fields, field => Assert.True(objectIndex < Array.IndexOf(instructions, Instruction(graph, field.Value))));
		var count = Assert.IsType<MirInvoke>(Instruction(graph, arrayReservation.Count!.Value));
		var selectedCount = Assert.IsType<HirCall>(hir.GetOperation(declarations[1].Operand));
		Assert.Same(selectedCount.Selection, count.Selection);
		Assert.True(Array.IndexOf(instructions, count) < Array.IndexOf(instructions, arrayReservation));
		var publications = instructions.OfType<MirHeapPublish>().ToArray();
		Assert.Equal(2, publications.Length);
		Assert.All(fields, field => Assert.True(Array.IndexOf(instructions, field) < Array.IndexOf(instructions, publications[0])));
		Assert.Equal(new[] { arrayReservation.Local, objectReservation.Local }, graph.Scopes.Single(scope => scope.Id == graph.RootScope).OwnedCleanup);
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		var releases = returned.CleanupOperations.Where(operation => operation.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
		Assert.Equal(new HirLocalId?[] { arrayReservation.Local, objectReservation.Local }, releases.Select(operation => operation.Local));
		foreach (var release in releases)
		{
			Assert.Equal(MirDropStepKind.GuardBacking, returned.CleanupOperations[release.Step.Parent].Step.Kind);
			var reservation = release.Reservation!.Value;
			Assert.Equal(release.Local, Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local);
		}
	}

	/// <summary>
	/// A dynamic bounds proof cannot authorize another descriptor's
	/// extent. Removing backing publication or initializing a field twice
	/// must also fail structural verification.
	/// </summary>
	[Theory]
	[InlineData("wrong-length")]
	[InlineData("missing-publication")]
	[InlineData("duplicate-field")]
	public void RejectsMalformedBackingGraph(string fault)
	{
		if (fault == "wrong-length")
		{
			var (_, graph) = Lower("Collections/BoundSlicePlaces.cvl", "SumSlice");
			var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceBoundsBranch>());
			var block = graph.Blocks[guard.Valid.Target.Ordinal];
			var address = Assert.Single(block.Instructions.OfType<MirSliceAddress>());
			block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(address), address with { Length = guard.Index }) };
			Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
			return;
		}

		var (_, heap) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var entry = heap.Blocks[heap.Entry.Ordinal];
		if (fault == "missing-publication")
		{
			var publication = entry.Instructions.OfType<MirHeapPublish>().First();
			entry = entry with { Instructions = entry.Instructions.SetItem(entry.Instructions.IndexOf(publication),
				new MirIntegerConstant(publication.Origin, TypeSymbol.Int.Identity, 0)) };
		}
		else
		{
			var fields = entry.Instructions.OfType<MirHeapInitializeField>().ToArray();
			entry = entry with { Instructions = entry.Instructions.SetItem(entry.Instructions.IndexOf(fields[1]), fields[1] with { FieldOrdinal = fields[0].FieldOrdinal }) };
		}

		Assert.False(MirStructuralVerifier.IsValid(heap with { Blocks = heap.Blocks.SetItem(entry.Id.Ordinal, entry) }));
	}

	/// <summary>
	/// For initializer backing has a distinct lifetime. Continue retains
	/// the allocation; exhaustion, break and return release it exactly once.
	/// </summary>
	[Theory]
	[InlineData("RunHeapObjectLoop", false)]
	[InlineData("RunHeapArrayLoop", true)]
	public void ForInitializerRetainsBackingOnContinue(string function, bool array)
	{
		var (hir, graph) = Lower("Memory/BoundHeapLoops.cvl", function);
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var allocation = Assert.IsType<HirHeapDeclaration>(hir.GetOperation(loop.Initializer));
		Assert.Equal(array ? HirHeapKind.Array : HirHeapKind.Object, allocation.Kind);
		var scope = Assert.Single(graph.Scopes, candidate => candidate.Id == loop.InitializerScope);
		Assert.Equal(allocation.Local, Assert.Single(scope.OwnedCleanup));

		var reserve = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirHeapReserve>()));
		Assert.Equal(allocation.Local, reserve.Local);
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(header.Terminator);
		var exhausted = Assert.Single(graph.ExitCleanup[new MirExitSite(header.Id, condition.WhenFalse.Target)]);
		Assert.Equal(allocation.Local, exhausted.Local);
		Assert.True(exhausted.ReleasesBacking);

		foreach (var jump in hir.Operations.OfType<HirJump>())
		{
			var source = Assert.Single(graph.Blocks, block => block.Terminator is MirGoto transfer && transfer.Origin == jump.Origin);
			var edge = Assert.IsType<MirGoto>(source.Terminator).Edge;
			if (jump.IsContinue)
			{
				Assert.DoesNotContain(loop.InitializerScope, edge.ExitedScopes);
				Assert.False(graph.ExitCleanup.TryGetValue(new MirExitSite(source.Id, edge.Target), out var cleanup)
					&& cleanup.Any(step => step.Local == allocation.Local));
			}
			else
			{
				Assert.Equal(exhausted, Assert.Single(graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)]));
			}
		}

		var returned = Assert.Single(graph.ExitCleanup, pair => pair.Key.Target is null && pair.Value.Contains(exhausted));
		Assert.Single(returned.Value);
		var returnBlock = graph.Blocks[returned.Key.Source.Ordinal];
		var release = Assert.Single(Assert.IsType<MirReturn>(returnBlock.Terminator).CleanupOperations,
			step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
		Assert.Equal(allocation.Local, release.Local);
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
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
