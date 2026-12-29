using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies that every operation observed in representative ownership and
/// effect graphs consumes the same closed permission tables. No operation
/// family receives an implicit or shared-gate allowance.
/// </summary>
public sealed class MirPolicyMatrixTests : CompilerTestBase
{
	[Theory]
	[InlineData("Memory/DirectHeapReturnCleanup.cvl", "Choose", "PlaceStorage,HeapOwnerAcquisition,OwnerReturnTransfer", "StorageFlow,ExitProjection")]
	[InlineData("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate", "PlaceFieldProjection,OwnerStageMove,OwnerReplacement,OwnerDestruction", "OwnerMoveEffect,ExitProjection")]
	public void ObservedOperationFamiliesConsumeSharedPermissionTables(string fixture, string name,
		string requiredOwnership, string requiredEffects)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var source = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var lowered = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(new HirConcreteBody(source.Body), effects));
		var graph = lowered.Body;

		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.True(MirOwnershipPolicyVerifier.IsValid(graph));
		var observed = new HashSet<OwnershipOperationFamily>();
		var observedEffects = new HashSet<EffectOperationFamily>();
		foreach (var block in graph.Blocks)
		{
			foreach (var operation in block.Instructions.Select(instruction => (
				Ownership: OwnershipPolicyTable.Classify(instruction),
				Effect: EffectPolicyTable.Classify(instruction))).Append((
					Ownership: OwnershipPolicyTable.Classify(block.Terminator),
					Effect: EffectPolicyTable.Classify(block.Terminator))))
			{
				Assert.True(OwnershipPolicyTable.TryGet(operation.Ownership, out var ownership),
					$"Missing ownership policy row for {operation.Ownership}.");
				Assert.NotEqual(OwnershipPolicyGate.Shared, ownership.Gate);
				Assert.True(ownership.IsApproved);
				Assert.True(OwnershipPolicyTable.IsPermitted(operation.Ownership));
				observed.Add(operation.Ownership);

				Assert.True(EffectPolicyTable.TryGet(operation.Effect, out var effectRow),
					$"Missing effect policy row for {operation.Effect}.");
				Assert.NotEqual(OwnershipPolicyGate.Shared, effectRow.Gate);
				Assert.True(effectRow.IsApproved);
				Assert.True(EffectPolicyTable.IsPermitted(operation.Effect));
				observedEffects.Add(operation.Effect);
			}
		}

		Assert.NotEmpty(observed);
		Assert.NotEmpty(observedEffects);
		foreach (var family in requiredOwnership.Split(','))
		{
			Assert.Contains(Enum.Parse<OwnershipOperationFamily>(family), observed);
		}

		foreach (var family in requiredEffects.Split(','))
		{
			Assert.Contains(Enum.Parse<EffectOperationFamily>(family), observedEffects);
		}
	}
}
