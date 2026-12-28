using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Contracts;

/// <summary>
/// Typed outcome of evaluating one substituted generic constraint.
/// Dependent obligations are not satisfied proofs; invalid results carry
/// unknown-contract or malformed-requirement diagnostics.
/// </summary>
internal enum ConstraintResultKind
{
	/// <summary>
	/// The constraint was proved for the concrete substitution.
	/// </summary>
	Satisfied,
	/// <summary>
	/// The constraint failed for the concrete substitution.
	/// </summary>
	Unsatisfied,
	/// <summary>
	/// The constraint remains an obligation for an enclosing instantiation.
	/// </summary>
	Dependent,
	/// <summary>
	/// The requirement itself is malformed or could not be resolved.
	/// </summary>
	Invalid
}

/// <summary>
/// Stable category of a recorded semantic dependency.
/// </summary>
internal enum ConstraintDependencyKind
{
	/// <summary>
	/// A successful lookup of a named semantic entity.
	/// </summary>
	PositiveLookup,
	/// <summary>
	/// A rejected or absent lookup of a named semantic entity.
	/// </summary>
	NegativeLookup,
	/// <summary>
	/// Selection of a concrete implementation or default witness.
	/// </summary>
	SelectedImplementation,
	/// <summary>
	/// Dependence on nominal interface conformance.
	/// </summary>
	InterfaceConformance,
	/// <summary>
	/// Dependence on the active resolution environment.
	/// </summary>
	ResolutionEnvironment,
	/// <summary>
	/// Dependence on a cached type fact.
	/// </summary>
	TypeFact
}

/// <summary>
/// One lookup, implementation or type fact consulted while proving a constraint.
/// Consumers include these records in specialization and invalidation keys.
/// </summary>
internal sealed record ConstraintDependency(
	ConstraintDependencyKind Kind,
	string Key,
	bool Positive,
	string Detail);

/// <summary>
/// A pure proof fact such as a scalar identity predicate, representability rule
/// or trivial-copy fact. Scalar facts never fabricate a runtime dispatch witness.
/// </summary>
internal sealed record ConstraintProofFact(string Kind, string Key, string Detail);

/// <summary>
/// A deferred obligation carried by a dependent constraint. Each obligation names
/// the subject and requirement without asserting that the proof is satisfied.
/// </summary>
internal sealed record ConstraintObligation(
	string ParameterName,
	string RequirementText,
	TypeIdentity? Subject,
	TypeIdentity? Requirement,
	string SubstitutionKey,
	string EnvironmentKey);

/// <summary>
/// Selected nominal interface method bound to a contract requirement.
/// </summary>
internal sealed record InterfaceMemberWitness(
	InterfaceMethodDeclarationSyntax Requirement,
	FunctionDeclarationSyntax Implementation,
	FunctionSymbol? Symbol,
	TypeIdentity ImplementationIdentity,
	string ExactSignature,
	CompilationUnitSyntax? OriginUnit);

/// <summary>
/// Selected-member proof for a nominal interface constraint. An ambiguous proof is
/// retained for diagnostics but can never authorize a satisfied result.
/// </summary>
internal sealed record InterfaceConformanceEvidence(
	TypeIdentity Subject,
	TypeIdentity Requirement,
	IReadOnlyList<InterfaceMemberWitness> Members,
	bool IsAmbiguous,
	string EnvironmentKey,
	string ExactConstructedSignature,
	IReadOnlyList<ConstraintDependency> Dependencies);

/// <summary>
/// Complete typed evidence for an accepted constraint proof. Protocol and interface
/// witnesses are retained together with environment, substitution, signature,
/// conversions and dependency information.
/// </summary>
internal sealed record ConstraintEvidence(
	TypeIdentity? Requirement,
	TypeIdentity? Subject,
	string CanonicalRequirementId,
	string ExactConstructedSignature,
	string SubstitutionKey,
	string EnvironmentKey,
	string UseSiteEnvironmentKey,
	string ProofOrigin,
	string ExistingDispatchKind,
	IReadOnlyList<ConstraintProofFact> ProofFacts,
	IReadOnlyList<ConstraintDependency> Dependencies,
	IReadOnlyList<string> ApplicableConversions,
	ProtocolConformanceEvidence? Protocol,
	InterfaceConformanceEvidence? Interface,
	IReadOnlyList<ConstraintEvidence> Nested);

/// <summary>
/// Typed constraint evaluation result. <see cref="ConstraintResultKind.Satisfied"/>
/// requires evidence; failures carry an explanation and invalid contracts carry a
/// stable diagnostic identity.
/// </summary>
internal sealed record ConstraintResult(
	ConstraintResultKind Kind,
	string RequirementText,
	string RequirementSignature,
	TypeIdentity? Requirement,
	TypeIdentity? Subject,
	string SubstitutionKey,
	string EnvironmentKey,
	ConstraintEvidence? Evidence,
	IReadOnlyList<ConstraintObligation> Obligations,
	string? Reason = null,
	string? DiagnosticId = null)
{
	/// <summary>
	/// True only for a concrete satisfied proof.
	/// </summary>
	public bool IsSatisfied => Kind == ConstraintResultKind.Satisfied;

	/// <summary>
	/// True while proof is deferred to an enclosing concrete instantiation.
	/// </summary>
	public bool IsDependent => Kind == ConstraintResultKind.Dependent;

	/// <summary>
	/// True when the requirement name itself could not be resolved.
	/// </summary>
	public bool IsInvalid => Kind == ConstraintResultKind.Invalid;

	/// <summary>
	/// Candidate applicability accepts both satisfied and dependent constraints;
	/// concrete instantiation must still discharge dependent obligations.
	/// </summary>
	public bool IsAccepted => Kind is ConstraintResultKind.Satisfied or ConstraintResultKind.Dependent;

	/// <summary>
	/// All dependencies recorded directly or through evidence.
	/// </summary>
	public IReadOnlyList<ConstraintDependency> Dependencies
	{
		get => Evidence?.Dependencies ?? [];
	}

	/// <summary>
	/// Aggregates independently evaluated constraints into one proof carrying the
	/// combined facts and dependencies without discarding any failure.
	/// </summary>
	public static ConstraintResult Combine(IReadOnlyList<ConstraintResult> results)
	{
		if (results.Count == 0)
		{
			return new ConstraintResult(
				ConstraintResultKind.Satisfied,
				string.Empty,
				string.Empty,
				null,
				null,
				string.Empty,
				string.Empty,
				new ConstraintEvidence(
					null,
					null,
					string.Empty,
					string.Empty,
					string.Empty,
					string.Empty,
					string.Empty,
					"combined",
					"none",
					[],
					[],
					[],
					null,
					null,
					[]),
				[],
				"No constraints");
		}

		var invalid = results.FirstOrDefault(result => result.Kind == ConstraintResultKind.Invalid);
		if (invalid is not null)
			return invalid;

		var unsatisfied = results.FirstOrDefault(result => result.Kind == ConstraintResultKind.Unsatisfied);
		if (unsatisfied is not null)
			return unsatisfied;

		var firstResult = results[0];
		var dependentResults = results
			.Where(result => result.Kind == ConstraintResultKind.Dependent)
			.ToArray();
		if (dependentResults.Length > 0)
		{
			var obligations = results
				.SelectMany(result => result.Obligations)
				.ToArray();

			return new ConstraintResult(
				ConstraintResultKind.Dependent,
				string.Join(", ", results.Select(result => result.RequirementText)),
				string.Join(",", results.Select(result => result.RequirementSignature)),
				firstResult.Requirement,
				firstResult.Subject,
				firstResult.SubstitutionKey,
				firstResult.EnvironmentKey,
				null,
				obligations,
				"Dependent combined constraints");
		}

		var facts = new List<ConstraintProofFact>();
		var dependencies = new List<ConstraintDependency>();
		var conversions = new List<string>();
		var nested = new List<ConstraintEvidence>();

		foreach (var result in results)
		{
			if (result.Evidence is not { } evidence)
				continue;

			facts.AddRange(evidence.ProofFacts);
			dependencies.AddRange(evidence.Dependencies);
			conversions.AddRange(evidence.ApplicableConversions);
			nested.Add(evidence);
		}

		var combined = new ConstraintEvidence(
			firstResult.Requirement,
			firstResult.Subject,
			string.Join("&", results.Select(result => result.RequirementSignature)),
			string.Join(",", results.Select(result => result.RequirementSignature)),
			firstResult.SubstitutionKey,
			firstResult.EnvironmentKey,
			firstResult.Evidence?.UseSiteEnvironmentKey ?? string.Empty,
			"combined",
			"combined",
			facts.AsReadOnly(),
			[.. dependencies.Distinct()],
			[.. conversions.Distinct(StringComparer.Ordinal)],
			null,
			null,
			nested.AsReadOnly());

		return new ConstraintResult(
			ConstraintResultKind.Satisfied,
			string.Join(", ", results.Select(result => result.RequirementText)),
			string.Join(",", results.Select(result => result.RequirementSignature)),
			firstResult.Requirement,
			firstResult.Subject,
			firstResult.SubstitutionKey,
			firstResult.EnvironmentKey,
			combined,
			[]);
	}
}

/// <summary>
/// Builds canonical, environment-independent requirement signatures for evidence keys.
/// </summary>
internal static class ConstraintSignature
{
	/// <summary>
	/// Renders the exact contract identity including ordered arguments, receiver mode
	/// and nominal owner, using stable declaration keys when available.
	/// </summary>
	public static string Describe(TypeSymbol type)
	{
		return type switch
		{
			PointerTypeSymbol pointer => (pointer.IsMutable ? "refvar " : "ref ") + Describe(pointer.ReferencedType),
			SliceTypeSymbol slice => "slice(" + Describe(slice.ElementType) + ")",
			ArrayTypeSymbol array => "array(" + Describe(array.ElementType) + "," + array.Size + ")",
			RawPointerTypeSymbol raw => "rawptr(" + Describe(raw.ElementType) + ")",
			DelegateTypeSymbol { IsInstantiation: true } instantiated =>
				Describe(instantiated.OpenApplication?.Definition ?? instantiated)
				+ "<"
				+ string.Join(",", instantiated.GenericTypeArguments.Select(Describe))
				+ ">",
			InterfaceTypeSymbol interfaceType when interfaceType.TypeArguments.Count > 0 =>
				DescribeNominal(interfaceType)
				+ "<"
				+ string.Join(",", interfaceType.TypeArguments.Select(Describe))
				+ ">",
			ProtocolTypeSymbol { BoundTypeArguments: { } arguments } protocol =>
				DescribeNominal(protocol)
				+ "<"
				+ string.Join(",", arguments.Select(Describe))
				+ ">",
			_ => DescribeNominal(type)
		};
	}

	/// <summary>
	/// Describes a nominal type using its stable declaration key when available, or its
	/// declared name for unresolved identities.
	/// </summary>
	private static string DescribeNominal(TypeSymbol type)
	{
		if (type.Identity.DeclarationKey is { } declarationKey)
		{
			return declarationKey.Module.PackageId
				+ "@"
				+ declarationKey.Module.Version
				+ ":"
				+ declarationKey.Kind
				+ ":"
				+ declarationKey.QualifiedName;
		}

		return type.Name;
	}
}
