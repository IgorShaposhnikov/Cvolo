using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Common Place/Owner/Resource facts shared by mandatory validity and any future
/// borrowing policy. Validity never depends on exclusivity.
/// </summary>
internal sealed record PlaceOwnerResourceFacts(
	OriginPath Place,
	OwnerIdentity? Owner,
	ResourceIdentity? Resource,
	bool StorageValid,
	bool Initialized,
	bool Live,
	bool ReadOnlyCapability,
	bool ExclusiveAccess,
	bool MayBeAliased,
	bool Escaped)
{
	internal bool IsClosed => Place is { IsValid: true };
}

/// <summary>
/// Separate mandatory validity result. Policy choices cannot override failure.
/// </summary>
internal sealed record MandatoryValidityFacts(bool AllValid, ImmutableArray<string> Violations)
{
	internal bool IsIndependentOfExclusivity => true;
}

/// <summary>
/// One row of the Shared borrowing crosswalk B0-B8. All rows remain inactive
/// until separately approved policy and runtime support exist.
/// </summary>
internal sealed record SharedPolicyCrosswalkRow(string Boundary, string Requirement, bool Activated);

/// <summary>
/// A policy decision over common place/owner/resource facts. Mandatory
/// validity is reported independently from permission.
/// </summary>
internal sealed record SharedPolicyDecision(bool MandatoryValiditySatisfied, bool SharedPermissionEstablished, bool IsActivated, string Reason);

/// <summary>
/// Future Shared borrowing policy seam. It is representable and inspectable
/// but not activated by current ownership, flow or copy permissions.
/// </summary>
internal static class SharedPolicySeam
{
	internal const bool Activated = false;

	internal static ImmutableArray<SharedPolicyCrosswalkRow> Crosswalk { get; } =
	[
		new("B0", "No shared source syntax or public policy activation", false),
		new("B1", "Mandatory storage validity proved independently of exclusivity", false),
		new("B2", "Owner/resource obligation remains exact under any policy", false),
		new("B3", "Exclusive and shared permissions are distinct predicates", false),
		new("B4", "Borrow dependency and retention evidence is explicit", false),
		new("B5", "Callbacks and foreign boundaries require separate authorization", false),
		new("B6", "Mandatory invalidation/destruction precedence is unchanged", false),
		new("B7", "No runtime lock, refcount, GC or hidden borrow table", false),
		new("B8", "Cross-thread authorization remains a separate domain", false)
	];

	internal static bool IsActivated
	{
		get => Activated;
	}

	/// <summary>
	/// Collects every mandatory place, owner and resource validity violation.
	/// </summary>
	/// <param name="facts">
	/// The place facts to validate; read but not mutated.
	/// </param>
	/// <returns>
	/// A result whose violations are empty when every mandatory fact is valid.
	/// </returns>
	internal static MandatoryValidityFacts ValidateMandatory(PlaceOwnerResourceFacts facts)
	{
		ArgumentNullException.ThrowIfNull(facts);
		var violations = ImmutableArray.CreateBuilder<string>();

		if (!facts.IsClosed)
		{
			violations.Add("place identity is invalid");
		}

		if (!facts.StorageValid)
		{
			violations.Add("storage is not valid");
		}

		if (!facts.Initialized)
		{
			violations.Add("storage is not initialized");
		}

		if (!facts.Live)
		{
			violations.Add("owner is not live");
		}

		if (facts.Owner is { IsValid: false })
		{
			violations.Add("owner identity is invalid");
		}

		if (facts.Resource is { IsValid: false })
		{
			violations.Add("resource identity is invalid");
		}

		return new MandatoryValidityFacts(violations.Count == 0, violations.ToImmutable());
	}

	/// <summary>
	/// Evaluates the shared-policy seam for one set of place facts.
	/// </summary>
	/// <param name="facts">
	/// The place facts to evaluate; read but not mutated.
	/// </param>
	/// <returns>
	/// A decision that reports mandatory validity independently from shared
	/// permission, which remains unestablished until activation.
	/// </returns>
	internal static SharedPolicyDecision Evaluate(PlaceOwnerResourceFacts facts)
	{
		var validity = ValidateMandatory(facts);
		if (!validity.AllValid)
		{
			return new SharedPolicyDecision(false, false, false, "Mandatory validity failed; policy cannot authorize access.");
		}

		return new SharedPolicyDecision(true, false, false, "Shared borrowing policy is not activated.");
	}

	/// <summary>
	/// Attempts to authorize a shared borrow through the inactive policy seam.
	/// </summary>
	/// <param name="facts">
	/// The place facts to evaluate; read but not mutated.
	/// </param>
	/// <param name="reason">
	/// Receives the decision reason explaining why authorization succeeded or failed.
	/// </param>
	/// <returns>
	/// Always <see langword="false"/> while the shared borrowing policy is inactive.
	/// </returns>
	internal static bool TryAuthorizeSharedBorrow(PlaceOwnerResourceFacts facts, out string reason)
	{
		var decision = Evaluate(facts);
		reason = decision.Reason;

		return Activated && decision.MandatoryValiditySatisfied && decision.SharedPermissionEstablished;
	}

	/// <summary>
	/// Exclusive or readonly policy is not a noalias proof. This predicate is
	/// intentionally independent of any inferred NoAlias metadata.
	/// </summary>
	internal static bool PolicyImpliesNoAlias(PlaceOwnerResourceFacts facts)
	{
		ArgumentNullException.ThrowIfNull(facts);

		return false;
	}

	/// <summary>
	/// Checks that the shared-policy crosswalk contains the exact B0-B8 rows
	/// and that no row is activated.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the crosswalk has all nine inactive rows in order.
	/// </returns>
	internal static bool IsCrosswalkClosed()
	{
		if (Crosswalk.Length != 9)
		{
			return false;
		}

		var boundariesMatch = Crosswalk
			.Select((row, index) => row.Boundary == "B" + index)
			.All(match => match);
		if (!boundariesMatch)
		{
			return false;
		}

		return Crosswalk.All(row => !row.Activated && !string.IsNullOrWhiteSpace(row.Requirement));
	}
}
