namespace Cvolo.Analysis.Effects;

/// <summary>
/// Origin of a noalias proof fact. Explicit unsafe assertions are kept distinct
/// from semantic definition proofs.
/// </summary>
internal enum NoAliasProofSource
{
	/// <summary>
	/// No proof source is established for the fact.
	/// </summary>
	None,

	/// <summary>
	/// The fact comes from a semantic definition proof over canonical origins.
	/// </summary>
	DefinitionProof,

	/// <summary>
	/// The fact comes from an explicit unsafe programmer assertion.
	/// </summary>
	ExplicitAssertion
}

/// <summary>
/// Alias relation between two evaluated origin sets.
/// </summary>
internal enum NoAliasRelationKind
{
	/// <summary>
	/// Disjointness cannot be decided from the available origin evidence.
	/// </summary>
	Unknown,

	/// <summary>
	/// Both origin sets are finite closed and share no overlapping path.
	/// </summary>
	Disjoint,

	/// <summary>
	/// At least one path from each origin set overlaps the other set.
	/// </summary>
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
	/// <summary>
	/// Classifies the alias relation between two evaluated origin sets.
	/// </summary>
	/// <param name="left">
	/// The first origin set; read but not mutated.
	/// </param>
	/// <param name="right">
	/// The second origin set; read but not mutated.
	/// </param>
	/// <returns>
	/// <see cref="NoAliasRelationKind.Unknown"/> when either set is unknown or
	/// empty, <see cref="NoAliasRelationKind.Overlapping"/> when any paths overlap,
	/// and <see cref="NoAliasRelationKind.Disjoint"/> for closed disjoint sets.
	/// </returns>
	internal static NoAliasRelation Classify(OriginSet left, OriginSet right)
	{
		ArgumentNullException.ThrowIfNull(left);
		ArgumentNullException.ThrowIfNull(right);

		if (HasNoFiniteOriginEvidence(left, right))
		{
			return new NoAliasRelation(left, right, NoAliasRelationKind.Unknown);
		}

		if (left.Paths.Any(leftPath => right.Paths.Any(rightPath => leftPath.Overlaps(rightPath))))
		{
			return new NoAliasRelation(left, right, NoAliasRelationKind.Overlapping);
		}

		return new NoAliasRelation(left, right, NoAliasRelationKind.Disjoint);
	}

	/// <summary>
	/// Checks whether a definition proof supports an inferred noalias attribute.
	/// </summary>
	/// <param name="proof">
	/// The candidate proof evidence; a missing or weaker proof blocks the attribute.
	/// </param>
	/// <param name="facts">
	/// The current place facts; they must be closed, live, unaliased and unescaped.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the proof is independent and all place facts hold;
	/// otherwise <see langword="false"/>.
	/// </returns>
	internal static bool CanEmitInferredAttribute(NoAliasProofEvidence? proof, PlaceOwnerResourceFacts facts)
	{
		ArgumentNullException.ThrowIfNull(facts);

		if (proof is not { Source: NoAliasProofSource.DefinitionProof, IndependentProof: true })
		{
			return false;
		}

		if (proof.Target is null)
		{
			return false;
		}

		if (proof.Scope.Length == 0)
		{
			return false;
		}

		if (!facts.IsClosed)
		{
			return false;
		}

		if (!facts.Live)
		{
			return false;
		}

		if (facts.MayBeAliased)
		{
			return false;
		}

		return !facts.Escaped;
	}

	/// <summary>
	/// Determines whether ownership policy facts imply a noalias proof.
	/// </summary>
	/// <param name="facts">
	/// The current place facts; read but not mutated.
	/// </param>
	/// <returns>
	/// Always <see langword="false"/> because policy predicates never establish
	/// disjoint native parameters.
	/// </returns>
	/// <remarks>
	/// Readonly capability, exclusive policy and mutability are independent
	/// predicates and never prove disjoint native parameters.
	/// </remarks>
	internal static bool InferFromPolicy(PlaceOwnerResourceFacts facts)
	{
		ArgumentNullException.ThrowIfNull(facts);

		return false;
	}

	/// <summary>
	/// Creates proof evidence for an explicit unsafe noalias assertion.
	/// </summary>
	/// <param name="name">
	/// The parameter name used to identify the asserted target origin.
	/// </param>
	/// <returns>
	/// Evidence marked as an explicit programmer assertion whose caller
	/// obligations remain.
	/// </returns>
	internal static NoAliasProofEvidence ExplicitAssertion(string name)
	{
		return new NoAliasProofEvidence(
			NoAliasProofSource.ExplicitAssertion,
			null,
			OriginPath.Parameter(0, name),
			"unsafe-assertion",
			false,
			"explicit unsafe programmer assertion; caller obligations remain");
	}

	/// <summary>
	/// Resolves the relation between parameter origins and relation origins.
	/// </summary>
	/// <param name="parameterOrigins">
	/// The parameter origin set to classify.
	/// </param>
	/// <param name="relationOrigins">
	/// The origin set compared against the parameter origins.
	/// </param>
	/// <returns>
	/// The classified relation between the two origin sets.
	/// </returns>
	internal static NoAliasRelation RequireParameterTargetRelation(OriginSet parameterOrigins, OriginSet relationOrigins)
	{
		var relation = Classify(parameterOrigins, relationOrigins);

		return relation;
	}

	/// <summary>
	/// Checks whether either origin set cannot provide finite disjointness evidence.
	/// </summary>
	/// <param name="left">
	/// The first origin set to inspect; read but not mutated.
	/// </param>
	/// <param name="right">
	/// The second origin set to inspect; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when either set is unknown or empty.
	/// </returns>
	private static bool HasNoFiniteOriginEvidence(OriginSet left, OriginSet right)
	{
		if (left.IsUnknown)
		{
			return true;
		}

		if (right.IsUnknown)
		{
			return true;
		}

		if (left.IsEmpty)
		{
			return true;
		}

		return right.IsEmpty;
	}
}
