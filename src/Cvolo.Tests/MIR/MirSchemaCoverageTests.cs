using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirSchemaCoverageTests : CompilerTestBase
{
	private sealed record UnknownMirOperation(HirOrigin Origin) : MirInstruction(Origin);

	/// <summary>
	/// Every admitted concrete operation and terminator has exactly one
	/// closed schema with an explicit transfer owner and effect contract.
	/// </summary>
	[Fact]
	public void EveryAdmittedOperationHasClosedSchema()
	{
		var assembly = typeof(MirBody).Assembly;
		var types = assembly.GetTypes()
			.Where(type => type.Namespace == typeof(MirBody).Namespace && !type.IsAbstract
				&& (typeof(MirInstruction).IsAssignableFrom(type) || typeof(MirTerminator).IsAssignableFrom(type)))
			.ToArray();

		Assert.NotEmpty(types);
		Assert.Equal(types.Length, MirInstructionSchema.All.Length);
		Assert.Equal(types.Length, MirInstructionSchema.All.Select(schema => schema.OperationType).Distinct().Count());
		foreach (var type in types)
		{
			Assert.True(MirInstructionSchema.TryGet(type, out var schema), type.Name);
			Assert.True(schema.IsClosed, type.Name);
			Assert.Same(type, schema.OperationType);
			Assert.True(Enum.IsDefined(schema.TransferOwner));
			Assert.True(Enum.IsDefined(schema.Termination.Kind));
			Assert.NotEmpty(schema.SelectedPlans.Refs);
			Assert.NotEmpty(schema.Events.OrderedEvents);
			Assert.NotEmpty(schema.Obligations.Obligations);
		}

		Assert.All(MirInstructionSchema.All, schema =>
			Assert.Single(MirInstructionSchema.All, candidate => candidate.OperationType == schema.OperationType));
	}

	/// <summary>
	/// An unknown operation type cannot enter a built graph or a sealed
	/// graph; neither the builder nor structural verification guesses it.
	/// </summary>
	[Fact]
	public void UnknownOperationCannotEnterSealedGraph()
	{
		var (hir, mir) = LowerChoose();
		var unknown = new UnknownMirOperation(hir.Root.Origin);
		var builder = new MirBuilder(hir);
		builder.AddScope(hir.Root, null);
		var entry = builder.CreateBlock(hir.Root.Id);
		builder.SelectBlock(entry);
		Assert.Throws<InvalidOperationException>(() => builder.Append(unknown));
		Assert.Throws<InvalidOperationException>(() => builder.EmitOperation(unknown));

		var block = mir.Blocks[mir.Entry.Ordinal];
		var changed = mir with
		{
			Blocks = mir.Blocks.SetItem(block.Id.Ordinal,
				block with { Instructions = block.Instructions.Add(unknown) })
		};
		Assert.False(MirStructuralVerifier.IsValid(changed));
	}

	/// <summary>
	/// Cleanup elaboration publishes a new graph revision and state; a
	/// receipt or body retaining the previous revision is rejected.
	/// </summary>
	[Fact]
	public void GraphRevisionRejectsStaleElaboration()
	{
		var (_, mir) = LowerChoose();
		Assert.Equal(MirGraphState.Verified, mir.GraphState);
		var originalRevision = mir.Revision;
		var elaborated = new MirCleanupElaboration(mir).Elaborate();

		Assert.NotSame(originalRevision, elaborated.Revision);
		Assert.Equal(MirGraphState.CleanupElaborated, elaborated.GraphState);
		Assert.NotNull(elaborated.BodyInstanceId);
		Assert.Same(elaborated.Revision, elaborated.BodyInstanceId!.Revision);
		Assert.True(MirStructuralVerifier.IsValid(elaborated));
		var stale = elaborated with { Revision = originalRevision };
		Assert.False(MirStructuralVerifier.IsValid(stale));
	}

	private (HirBody Hir, MirBody Mir) LowerChoose()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return (input.Body, Assert.IsType<MirLoweredBody>(result).Body);
	}
}
