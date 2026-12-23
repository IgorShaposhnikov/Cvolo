namespace Cvolo.Analysis.Effects;

internal enum NoAliasProofSource
{
	None,
	DefinitionProof,
	ExplicitAssertion
}

internal enum NoAliasRelationKind
{
	Unknown,
	Disjoint,
	Overlapping
}

/// <summary>
/// Actual relation between two evaluated origin sets for native alias proof.
/// Disjointness requires complete finite target evidence; unknown is not disjoint.
/// </summary>
internal sealed record NoAliasRelation(OriginSet Left, OriginSet Right, NoAliasRelationKind Kind)
{
	internal bool IsProvenIndependent => Kind == NoAliasRelationKind.Disjoint;
}

/// <summary>
/// Distinct provenance of a noalias fact. Explicit unsafe assertions are not
/// definition proofs and are never upgraded into safe semantic evidence.
/// </summary>
internal sealed record NoAliasProofEvidence(
	NoAliasProofSource Source,
	int? ParameterOrdinal,
	OriginPath? Target,
	string Scope,
	bool IndependentProof,
	string Reason);

/// <summary>
/// NoAlias proof and assertion discipline over canonical origins, scope and
/// placement facts. Policy, readonly capability and mutability never imply noalias.
/// </summary>
internal static class NoAliasPolicy
{
	internal static NoAliasRelation Classify(OriginSet left, OriginSet right)
	{
		ArgumentNullException.ThrowIfNull(left);
		ArgumentNullException.ThrowIfNull(right);
		if (left.IsUnknown || right.IsUnknown || left.IsEmpty || right.IsEmpty)
			return new NoAliasRelation(left, right, NoAliasRelationKind.Unknown);
		if (left.Paths.Any(leftPath => right.Paths.Any(rightPath => leftPath.Overlaps(rightPath))))
			return new NoAliasRelation(left, right, NoAliasRelationKind.Overlapping);
		return new NoAliasRelation(left, right, NoAliasRelationKind.Disjoint);
	}

	internal static bool CanEmitInferredAttribute(NoAliasProofEvidence? proof, PlaceOwnerResourceFacts facts)
	{
		ArgumentNullException.ThrowIfNull(facts);
		return proof is { Source: NoAliasProofSource.DefinitionProof, IndependentProof: true }
			&& proof.Target is not null && proof.Scope.Length > 0
			&& facts.IsClosed && facts.Live && !facts.MayBeAliased && !facts.Escaped;
	}

	internal static bool InferFromPolicy(PlaceOwnerResourceFacts facts)
	{
		// Readonly capability, exclusive policy and mutability are independent
		// predicates and never prove disjoint native parameters.
		ArgumentNullException.ThrowIfNull(facts);
		return false;
	}

	internal static NoAliasProofEvidence ExplicitAssertion(string name)
	{
		return new NoAliasProofEvidence(NoAliasProofSource.ExplicitAssertion, null,
			OriginPath.Parameter(0, name), "unsafe-assertion", false,
			"explicit unsafe programmer assertion; caller obligations remain");
	}

	internal static NoAliasRelation RequireParameterTargetRelation(OriginSet parameterOrigins, OriginSet relationOrigins)
	{
		var relation = Classify(parameterOrigins, relationOrigins);
		return relation;
	}
}
