using Cvolo.Analysis.Effects;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Verifies the closed ownership and effect permission tables. Every active
/// operation requires complete evidence, unknown permissions fail closed and
/// the shared borrowing seam remains disabled.
/// </summary>
public sealed class PolicyGateTests
{
	[Fact]
	public void EveryRegisteredOperationHasClosedPermissionRow()
	{
		Assert.NotEmpty(OwnershipPolicyTable.Rows);
		Assert.NotEmpty(EffectPolicyTable.Rows);
		Assert.Equal(Enum.GetValues<OwnershipOperationFamily>().Length - 1, OwnershipPolicyTable.Rows.Length);
		Assert.Equal(Enum.GetValues<EffectOperationFamily>().Length - 1, EffectPolicyTable.Rows.Length);
		Assert.Equal(OwnershipPolicyTable.Rows.Length, OwnershipPolicyTable.Rows.Select(row => row.Operation).Distinct().Count());
		Assert.Equal(EffectPolicyTable.Rows.Length, EffectPolicyTable.Rows.Select(row => row.Operation).Distinct().Count());

		Assert.All(OwnershipPolicyTable.Rows, row =>
		{
			Assert.True(row.IsClosed(), $"Ownership row for {row.Operation} is incomplete.");
			Assert.NotEqual(OwnershipOperationFamily.None, row.Operation);
			Assert.NotEqual(OwnershipNormativeBasis.None, row.Basis);
			Assert.False(string.IsNullOrWhiteSpace(row.NormativeReference));
			Assert.False(string.IsNullOrWhiteSpace(row.Precondition));
			Assert.False(string.IsNullOrWhiteSpace(row.Transition));
			Assert.False(string.IsNullOrWhiteSpace(row.Diagnostic));
			Assert.Equal(row.Active && row.Status == OwnershipPermissionStatus.Approved,
				OwnershipPolicyTable.IsPermitted(row.Operation));
		});

		Assert.All(EffectPolicyTable.Rows, row =>
		{
			Assert.True(row.IsClosed(), $"Effect row for {row.Operation} is incomplete.");
			Assert.NotEqual(EffectOperationFamily.None, row.Operation);
			Assert.NotEqual(EffectNormativeBasis.None, row.Basis);
			Assert.False(string.IsNullOrWhiteSpace(row.NormativeReference));
			Assert.False(string.IsNullOrWhiteSpace(row.Precondition));
			Assert.False(string.IsNullOrWhiteSpace(row.Transition));
			Assert.False(string.IsNullOrWhiteSpace(row.Diagnostic));
			Assert.Equal(row.Active && row.Status == OwnershipPermissionStatus.Approved,
				EffectPolicyTable.IsPermitted(row.Operation));
		});

		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
	}

	[Fact]
	public void UnknownAndUnresolvedPermissionsAreNotAdmitted()
	{
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.None));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.None));
		Assert.False(OwnershipPolicyTable.TryGet((OwnershipOperationFamily)999, out _));
		Assert.False(EffectPolicyTable.TryGet((EffectOperationFamily)999, out _));
		Assert.False(OwnershipPolicyTable.IsPermitted((OwnershipOperationFamily)999));
		Assert.False(EffectPolicyTable.IsPermitted((EffectOperationFamily)999));
		Assert.True(OwnershipPolicyTable.TryGet(OwnershipOperationFamily.PlaceStorage, out var ownership));
		Assert.True(EffectPolicyTable.TryGet(EffectOperationFamily.StorageFlow, out var effect));
		Assert.True(ownership.IsApproved);
		Assert.True(effect.IsApproved);
	}

	[Theory]
	[InlineData("Ownership", "Flow")]
	[InlineData("Ownership", "Copy")]
	[InlineData("Ownership", "Shared")]
	[InlineData("Flow", "Copy")]
	[InlineData("Flow", "Shared")]
	[InlineData("Copy", "Shared")]
	public void PolicyGatesRemainDistinct(string first, string second)
	{
		Assert.NotEqual(Enum.Parse<OwnershipPolicyGate>(first), Enum.Parse<OwnershipPolicyGate>(second));
	}

	[Fact]
	public void SharedPolicyRemainsUnactivated()
	{
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.All(OwnershipPolicyTable.Rows.Where(row => row.Gate == OwnershipPolicyGate.Shared),
			row => Assert.False(row.IsApproved));
		Assert.All(EffectPolicyTable.Rows.Where(row => row.Gate == OwnershipPolicyGate.Shared),
			row => Assert.False(row.IsApproved));
		Assert.Contains(OwnershipPolicyTable.Rows, row => row.Operation == OwnershipOperationFamily.SharedBorrow
			&& row.Gate == OwnershipPolicyGate.Shared
			&& row.Status == OwnershipPermissionStatus.Disabled
			&& !row.Active);
		Assert.Contains(EffectPolicyTable.Rows, row => row.Operation == EffectOperationFamily.SharedBorrowEffect
			&& row.Gate == OwnershipPolicyGate.Shared
			&& row.Status == OwnershipPermissionStatus.Disabled
			&& !row.Active);
	}
}
