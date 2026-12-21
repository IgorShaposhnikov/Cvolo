using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Contracts;

/// <summary>
/// Evaluates structural protocol conformance and protocol requires-clause constraints.
/// </summary>
/// <remarks>
/// The implementation preserves the validation pass's existing canonical-token matching,
/// deferred semantic type comparison, width-lock rules, inherited defaults, and ambiguity rules.
/// It does not perform AST traversal or instantiate protocol-parameterized functions.
/// </remarks>
internal sealed class ProtocolConformance(BindingContext context, InterfaceConformance interfaces)
{
	/// <summary>
	/// Returns whether a concrete type structurally satisfies every effective member of a protocol.
	/// </summary>
	/// <param name="enforceWidthLock">
	/// When <see langword="false"/>, skips the generic-width topology lock. The lock proves a
	/// protocol's shape before a dispatch slot is written (layout safety for protocol-typed
	/// parameters and refvars); a compile-time <c>where</c>-bound check substitutes its type
	/// argument and monomorphizes to direct calls, so it evaluates structural capability alone.
	/// </param>
	public bool Conforms(TypeSymbol type, ProtocolTypeSymbol protocol, bool enforceWidthLock = true)
	{
		return Evaluate(type, protocol, enforceWidthLock, out _);
	}

	/// <summary>
	/// Resolves every required member against the same candidate lookup and signature
	/// queries as dispatch conformance. A successful proof identifies the actual member
	/// or declared default, not just the existence of a matching name.
	/// </summary>
	internal bool TryResolveEvidence(TypeSymbol type, ProtocolTypeSymbol protocol, bool enforceWidthLock, out ProtocolConformanceEvidence? evidence)
	{
		return Evaluate(type, protocol, enforceWidthLock, out evidence) && evidence is { IsAmbiguous: false };
	}

	/// <summary>
	/// Finds only evidence for the exact required contract and concrete subject.
	/// Conflicting forwarded witnesses cannot be resolved by choosing the first.
	/// </summary>
	internal static bool TryFindForwardedEvidence(TypeSymbol subject, ProtocolTypeSymbol protocol,
		IReadOnlyList<ProtocolConformanceEvidence>? forwarded, out ProtocolConformanceEvidence? evidence)
	{
		evidence = null;
		if (subject is PointerTypeSymbol pointer)
			subject = pointer.ReferencedType;

		if (forwarded is null)
			return false;

		foreach (var proof in forwarded)
		{
			if (!proof.Subject.Equals(subject.Identity) || !proof.Requirement.Equals(protocol.Identity))
				continue;

			if (evidence is null)
			{
				evidence = proof;
			}
			else if (proof.IsAmbiguous || !evidence.Members.SequenceEqual(proof.Members))
			{
				evidence = evidence with { IsAmbiguous = true };
			}
		}

		return evidence is not null;
	}

	/// <summary>
	/// Consumes the selected proof carried by a forwarded parameter when present.
	/// Dispatch still enforces its own width lock; unrelated values never acquire evidence.
	/// </summary>
	internal bool TryResolveDispatchEvidence(TypeSymbol type, ProtocolTypeSymbol protocol,
		IReadOnlyList<ProtocolConformanceEvidence> forwarded, out ProtocolConformanceEvidence? evidence)
	{
		var subject = type is PointerTypeSymbol pointer ? pointer.ReferencedType : type;
		if (protocol.GenericParameters.Count > 0 && GetConcreteGenericArity(subject) != protocol.GenericParameters.Count)
		{
			evidence = null;
			return false;
		}

		if (TryFindForwardedEvidence(subject, protocol, forwarded, out evidence))
			return evidence is { IsAmbiguous: false };

		return TryResolveEvidence(subject, protocol, enforceWidthLock: true, out evidence);
	}

	private bool Evaluate(TypeSymbol type, ProtocolTypeSymbol protocol, bool enforceWidthLock, out ProtocolConformanceEvidence? evidence)
	{
		evidence = null;
		var baseType = type is PointerTypeSymbol pointer ? pointer.ReferencedType : type;
		if (baseType is ProtocolTypeSymbol or InterfaceTypeSymbol)
			return false;

		// Generic Contracts spec §6.A: a protocol — bare template or instantiated — only matches
		// a concrete type with the same generic-width topology. Instantiated protocols retain
		// their template's declared parameters (width-lock arity), so `IContainer<int>` still
		// requires a width-1 conformer; a flat type with coincidentally matching members is a
		// layout surprise at the dispatch slot and is rejected.
		if (enforceWidthLock
			&& protocol.GenericParameters.Count > 0
			&& GetConcreteGenericArity(baseType) != protocol.GenericParameters.Count)
		{
			return false;
		}

		var environmentUnit = context.CurrentResolution.DeclaringUnit;
		var environmentKey = context.CurrentResolution.Key;
		var requirements = new List<RequirementKey>();
		var witnesses = new List<ProtocolMemberWitness>();
		var dependencies = new List<ConstraintDependency>();
		var ambiguous = false;
		foreach (var member in protocol.Members)
		{
			var candidates = context.GetExtensionMethodCandidates(baseType, environmentUnit, member.Name, out var lookup);
			var probes = new List<MemberMatchKey>();
			var matches = new List<FunctionSymbol>();
			foreach (var candidate in candidates.Select(entry => entry.Function).Where(candidate => !context.IsMaterializedProtocolImplementation(candidate)).Distinct())
			{
				var probe = CaptureMemberMatch(member, candidate, protocol, baseType, environmentUnit);
				probes.Add(probe);
				if (context.SemanticQueries.Get(MemberMatch, probe))
				{
					matches.Add(candidate);
				}
				else
				{
					dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.NegativeLookup,
						"protocol.member:" + member.Name + ":" + candidate.Name + ":" + candidate.ReturnType.Name,
						false, "member match rejected"));
				}
			}

			IReadOnlyList<FunctionDeclarationSyntax> defaults = [];
			var defaultKey = matches.Count > 0 ? null : CaptureDefault(member, protocol, baseType, environmentUnit, out defaults);
			if (matches.Count == 1)
			{
				witnesses.Add(new ProtocolMemberWitness(member, matches[0], null));
				dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.SelectedImplementation,
					"protocol.member:" + member.Name + ":" + matches[0].Name + ":" + ConstraintSignature.Describe(matches[0].ReturnType),
					true, "selected implementation"));
			}
			else if (matches.Count == 0 && defaults.Count == 1)
			{
				witnesses.Add(new ProtocolMemberWitness(member, null, defaults[0]));
				dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.SelectedImplementation,
					"protocol.default:" + member.Name + ":" + defaults[0].Name, true, "selected default"));
			}
			else if (matches.Count > 1 || defaults.Count > 1)
			{
				ambiguous = true;
			}
			var requirement = new RequirementKey(lookup, new EvidenceList<MemberMatchKey>(probes), defaultKey);
			requirements.Add(requirement);
			if (!context.SemanticQueries.Get(RequirementMatch, requirement))
				break;
		}

		dependencies.Add(new ConstraintDependency(ConstraintDependencyKind.ResolutionEnvironment, environmentKey, true,
			"protocol.conformance"));
		var key = new ConformanceKey(baseType.Identity, protocol.Identity, enforceWidthLock, protocol.Members.Count, new EvidenceList<RequirementKey>(requirements), environmentKey);
		if (!context.SemanticQueries.Get(StructuralConformance, key))
			return false;

		evidence = new ProtocolConformanceEvidence(baseType.Identity, protocol.Identity, witnesses.AsReadOnly(), ambiguous,
			environmentKey, ConstraintSignature.Describe(protocol), dependencies.AsReadOnly());
		return true;
	}

	/// <summary>
	/// Conformance consumes the actual consulted lookup sets, candidate matches and
	/// fallback defaults. Incomplete requirement prefixes can only represent failure.
	/// The owner and contract identities are local to the current semantic universe.
	/// </summary>
	private sealed record ConformanceKey(TypeIdentity Subject, TypeIdentity Protocol, bool WidthLock, int RequirementCount, EvidenceList<RequirementKey> Requirements, string EnvironmentKey);

	private sealed record RequirementKey(BindingContext.MemberLookupKey Lookup, EvidenceList<MemberMatchKey> Candidates, DefaultMatchKey? Default);

	private static readonly QueryDefinition<ConformanceKey, bool> StructuralConformance = new("conformance.protocol", (query, key) =>
	{
		foreach (var requirement in key.Requirements.Items)
		{
			if (!query.Require(RequirementMatch, requirement))
				return false;
		}

		return key.Requirements.Items.Count == key.RequirementCount;
	});

	private static readonly QueryDefinition<RequirementKey, bool> RequirementMatch = new("conformance.protocol.requirement", (query, key) =>
	{
		query.Require(BindingContext.MemberLookup, key.Lookup);
		foreach (var candidate in key.Candidates.Items)
		{
			if (query.Require(MemberMatch, candidate))
				return true;
		}

		return key.Default is not null && query.Require(DefaultMemberMatch, key.Default);
	});

	private sealed class EvidenceList<T>(IEnumerable<T> items) : IEquatable<EvidenceList<T>>
	{
		public IReadOnlyList<T> Items { get; } = Array.AsReadOnly(items.ToArray());

		public bool Equals(EvidenceList<T>? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		public override bool Equals(object? obj)
		{
			return obj is EvidenceList<T> other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var item in Items)
				hash.Add(item);

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Returns whether a concrete type satisfies a protocol <c>for ...</c> requires-clause.
	/// </summary>
	/// <remarks>
	/// Nominal interface constraints use the registered interface-conformance relation, while
	/// protocol constraints recursively use structural conformance. Unknown contracts fail closed.
	/// </remarks>
	public bool SatisfiesConstraint(TypeSymbol concrete, string constraintText, ProtocolTypeSymbol requiringProtocol)
	{
		var contract = ResolveRequiredContract(constraintText, concrete, requiringProtocol);
		return contract switch
		{
			ProtocolTypeSymbol protocol when protocol.GenericParameters.Count == 0 || protocol.GenericTypeArguments is not null
				=> Conforms(concrete, protocol),
			InterfaceTypeSymbol interfaceType when interfaceType.IsClosed => interfaces.Conforms(concrete, interfaceType),
			_ => false,
		};
	}

	/// <summary>
	/// Finds a protocol member for which more than one distinct extension implementation matches the
	/// same concrete type. Returns <see langword="true"/> when dispatch would be ambiguous.
	/// </summary>
	public bool TryFindAmbiguousMember(TypeSymbol concrete, ProtocolTypeSymbol protocol, out string? memberName)
	{
		var environmentUnit = context.CurrentResolution.DeclaringUnit;
		foreach (var member in protocol.Members)
		{
			var matches = context.GetExtensionMethodCandidates(concrete, environmentUnit, member.Name)
				.Select(candidate => candidate.Function)
				.Where(candidate => !context.IsMaterializedProtocolImplementation(candidate))
				.Where(candidate => MemberMatches(member, candidate, protocol, concrete))
				.Distinct()
				.Count();

			if (matches > 1)
			{
				memberName = member.Name;
				return true;
			}
		}

		memberName = null;
		return false;
	}

	/// <summary>
	/// Returns whether the protocol or the owning base protocol supplies a canonical default
	/// implementation for the requested member.
	/// </summary>
	private DefaultMatchKey CaptureDefault(ProtocolMethodDeclarationSyntax member, ProtocolTypeSymbol protocol, TypeSymbol subject, CompilationUnitSyntax? environmentUnit, out IReadOnlyList<FunctionDeclarationSyntax> matches)
	{
		var selected = new List<FunctionDeclarationSyntax>();
		matches = selected.AsReadOnly();
		var protocolName = protocol.TemplateName;

		var ownerName = protocolName;
		var ownerGenerics = protocol.GenericParameters;
		if (context.ProtocolEffectiveMembers.TryGetValue(protocolName, out var effective))
		{
			var owner = effective.FirstOrDefault(entry => ReferenceEquals(entry.Member, member));
			if (owner != default)
			{
				ownerName = owner.OwnerProtocol;
				if (context.ProtocolTemplates.TryGetValue(owner.OwnerProtocol, out var ownerDeclaration))
					ownerGenerics = ownerDeclaration.GenericParameters;
			}
		}

		if (!context.ProtocolDefaults.TryGetValue(ownerName, out var defaults))
		{
			return new DefaultMatchKey(ownerName, member.Name, null, new CanonicalSignatureSet([]));
		}

		// A closed requirement and its default each bind in their own declaration
		// environment. The registered default signature already retains its exact types.
		if (protocol.GenericParameters.Count == 0 || protocol.BoundTypeArguments is not null || protocol.OpenApplication is not null)
		{
			var probes = new List<MemberMatchKey>();
			foreach (var (defaultName, declaration) in defaults)
			{
				if (defaultName != member.Name || context.FindDeclaredExtensionSymbol(declaration) is not { } symbol)
					continue;

				var probe = CaptureMemberMatch(member, symbol, protocol, subject, environmentUnit);
				if (!probe.HasBoundRequirement)
					continue;

				probes.Add(probe);
				if (context.SemanticQueries.Get(MemberMatch, probe))
					selected.Add(declaration);
			}

			return new DefaultMatchKey(ownerName, member.Name, null, new CanonicalSignatureSet([]), new EvidenceList<MemberMatchKey>(probes));
		}

		// Preserve the existing topology check for an unapplied generic definition.
		var memberToken = ProtocolCanonicalizer.BuildMemberToken(
			member, ownerGenerics, context, selfReplacement: null, protocol.GenericTypeArguments);
		var tokens = new List<string>();
		foreach (var (defaultName, declaration) in defaults)
		{
			if (defaultName != member.Name)
				continue;

			var token = ProtocolCanonicalizer.BuildFunctionToken(declaration, ownerGenerics, context, protocol.GenericTypeArguments);
			tokens.Add(token);
			if (token == memberToken)
				selected.Add(declaration);
		}

		var signatures = new CanonicalSignatureSet(tokens);
		return new DefaultMatchKey(ownerName, member.Name, memberToken, signatures);
	}

	private sealed record DefaultMatchKey(string Owner, string Member, string? RequiredToken, CanonicalSignatureSet Signatures, EvidenceList<MemberMatchKey>? BoundCandidates = null);

	/// <summary>
	/// Determines default applicability from the observed signature set, including
	/// an empty set. A change in an inherited default's signature changes the key.
	/// No default body or declaration from another universe is retained.
	/// </summary>
	private static readonly QueryDefinition<DefaultMatchKey, bool> DefaultMemberMatch = new("conformance.protocol.default", (query, key) =>
	{
		if (key.BoundCandidates is { } candidates)
			return candidates.Items.Any(candidate => query.Require(MemberMatch, candidate));

		return key.RequiredToken is not null && key.Signatures.Tokens.Contains(key.RequiredToken, StringComparer.Ordinal);
	});

	/// <summary>
	/// Returns the declared generic arity of a concrete generic struct or union instance.
	/// Flat types return zero.
	/// </summary>
	private int GetConcreteGenericArity(TypeSymbol baseType)
	{
		return baseType is StructTypeSymbol or UnionTypeSymbol ? baseType.Identity.ConstructedArity : 0;
	}

	/// <summary>
	/// Returns whether one resolved concrete extension method satisfies a protocol member exactly
	/// under canonical-token and deferred semantic comparison rules.
	/// </summary>
	private bool MemberMatches(ProtocolMethodDeclarationSyntax member, FunctionSymbol candidate, ProtocolTypeSymbol protocol, TypeSymbol baseType)
	{
		return context.SemanticQueries.Get(MemberMatch, CaptureMemberMatch(member, candidate, protocol, baseType, context.CurrentResolution.DeclaringUnit));
	}

	private sealed record TypeComparison(TypeIdentity? Required, TypeIdentity Actual, bool AllowUnresolved);

	private sealed record MemberMatchKey(CanonicalMatchKey? Canonical, bool MatchesSelf, EvidenceList<TypeComparison> Comparisons, bool HasBoundRequirement = false);

	private static readonly QueryDefinition<MemberMatchKey, bool> MemberMatch = new("conformance.protocol.member", (query, key) =>
	{
		if (!key.HasBoundRequirement)
		{
			if (key.Canonical is null)
				return false;

			if (query.Require(CanonicalMemberMatch, key.Canonical) || key.MatchesSelf)
				return true;
		}

		return key.Comparisons.Items.All(comparison =>
			comparison.Required is null ? comparison.AllowUnresolved : comparison.Required.Equals(comparison.Actual));
	});

	/// <summary>
	/// Captures deferred type comparisons in the current binding context. Stop at
	/// the first mismatch as before; a speculative candidate must not resolve
	/// further types or introduce unrelated diagnostics.
	/// </summary>
	private MemberMatchKey CaptureMemberMatch(ProtocolMethodDeclarationSyntax member, FunctionSymbol candidate, ProtocolTypeSymbol protocol, TypeSymbol baseType, CompilationUnitSyntax? environmentUnit)
	{
		if (candidate.Parameters.Count == 0 || candidate.Parameters[0].Name != "this" || candidate.Parameters.Count - 1 != member.Parameters.Count)
			return new MemberMatchKey(null, false, new EvidenceList<TypeComparison>([]));

		var substitution = context.BindProtocolRequirement(protocol, member, baseType, out var unit);
		if (substitution is not null)
		{
			var boundComparisons = new List<TypeComparison>();
			for (var index = 0; index < member.Parameters.Count; index++)
			{
				var required = context.ResolveDeclaredTypeInUnit(member.Parameters[index].Type, unit, substitution);
				var actual = candidate.Parameters[index + 1].Type;
				boundComparisons.Add(new TypeComparison(required?.Identity, actual.Identity, false));
				if (required is null || !required.Identity.Equals(actual.Identity))
					return new MemberMatchKey(null, false, new EvidenceList<TypeComparison>(boundComparisons), HasBoundRequirement: true);
			}

			var requiredReturn = context.ResolveDeclaredTypeInUnit(member.ReturnType, unit, substitution);
			boundComparisons.Add(new TypeComparison(requiredReturn?.Identity, candidate.ReturnType.Identity, false));
			return new MemberMatchKey(null, false, new EvidenceList<TypeComparison>(boundComparisons), HasBoundRequirement: true);
		}

		// Unapplied generic protocol definitions retain their existing topology checks.
		// Closed applications must never fall back to matching a different requirement.
		if (protocol.BoundTypeArguments is not null)
			return new MemberMatchKey(null, false, new EvidenceList<TypeComparison>([]));

		var concreteToken = BuildConcreteCanonicalToken(candidate, member.Name);
		var canonical = new CanonicalMatchKey(new CanonicalSignatureSet(protocol.CanonicalMembers), concreteToken);
		if (context.SemanticQueries.Get(CanonicalMemberMatch, canonical))
			return new MemberMatchKey(canonical, false, new EvidenceList<TypeComparison>([]));

		var matchesSelf = MemberReferencesSelf(member)
			&& ProtocolCanonicalizer.BuildMemberToken(member, protocol.GenericParameters, context, baseType.Name, protocol.GenericTypeArguments) == concreteToken;

		if (matchesSelf)
			return new MemberMatchKey(canonical, true, new EvidenceList<TypeComparison>([]));

		var protocolUnit = context.SymbolUnits.GetValueOrDefault(protocol.TemplateName) ?? environmentUnit;
		var comparisons = new List<TypeComparison>();
		for (var i = 0; i < member.Parameters.Count; i++)
		{
			var required = ResolveMemberType(member.Parameters[i].Type, baseType, protocol, protocolUnit);
			var actual = candidate.Parameters[i + 1].Type;
			comparisons.Add(new TypeComparison(required?.Identity, actual.Identity, false));
			if (required is null || !required.Equals(actual))
				return new MemberMatchKey(canonical, false, new EvidenceList<TypeComparison>(comparisons));
		}

		var returnType = ResolveMemberType(member.ReturnType, baseType, protocol, protocolUnit);
		comparisons.Add(new TypeComparison(returnType?.Identity, candidate.ReturnType.Identity, true));
		return new MemberMatchKey(canonical, false, new EvidenceList<TypeComparison>(comparisons));
	}

	/// <summary>
	/// Canonical signature matching uses the complete set of protocol signature tokens.
	/// Negative matches are reusable only for equal immutable signature evidence.
	/// Deferred semantic type matching still runs in the current binding context.
	/// </summary>
	private static readonly QueryDefinition<CanonicalMatchKey, bool> CanonicalMemberMatch = new("conformance.protocol.canonical", (_, key) =>
	{
		return key.Signatures.Tokens.Contains(key.Candidate, StringComparer.Ordinal);
	}, revisionIndependent: true);

	private sealed record CanonicalMatchKey(CanonicalSignatureSet Signatures, string Candidate);

	private sealed class CanonicalSignatureSet(IEnumerable<string> tokens) : IEquatable<CanonicalSignatureSet>
	{
		public IReadOnlyList<string> Tokens { get; } = Array.AsReadOnly(tokens.OrderBy(token => token, StringComparer.Ordinal).ToArray());

		public bool Equals(CanonicalSignatureSet? other)
		{
			return other is not null && Tokens.SequenceEqual(other.Tokens, StringComparer.Ordinal);
		}

		public override bool Equals(object? obj)
		{
			return obj is CanonicalSignatureSet other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var token in Tokens)
				hash.Add(token, StringComparer.Ordinal);

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Resolves a protocol member type for deferred semantic matching, substituting <c>Self</c> and
	/// instantiated protocol type parameters while preserving ref/refvar wrappers.
	/// </summary>
	private TypeSymbol? ResolveMemberType(string typeText, TypeSymbol baseType, ProtocolTypeSymbol protocol, CompilationUnitSyntax? protocolUnit)
	{
		var typeToken = typeText.Trim();
		var prefix = "";
		if (typeToken.StartsWith("refvar ", StringComparison.Ordinal))
		{
			prefix = "refvar ";
			typeToken = typeToken[7..];
		}
		else if (typeToken.StartsWith("ref ", StringComparison.Ordinal))
		{
			prefix = "ref ";
			typeToken = typeToken[4..];
		}

		if (ProtocolCanonicalizer.StripWrappers(typeToken) == "Self")
			return WrapReference(baseType, prefix);

		if (protocol.OpenApplication is { } open)
		{
			for (var index = 0; index < protocol.GenericParameters.Count; index++)
			{
				if (typeToken == protocol.GenericParameters[index])
					return WrapReference(open.Arguments[index], prefix);
			}
		}

		if (protocol.GenericTypeArguments is not null)
		{
			for (var i = 0; i < protocol.GenericParameters.Count; i++)
			{
				if (typeToken != protocol.GenericParameters[i])
					continue;

				var argumentType = context.ResolveDeclaredTypeInUnit(protocol.GenericTypeArguments[i], protocolUnit);
				return argumentType is null ? null : WrapReference(argumentType, prefix);
			}
		}

		return context.ResolveDeclaredTypeInUnit(typeText, protocolUnit);
	}

	/// <summary>
	/// Applies the parsed ref/refvar wrapper represented by <paramref name="prefix"/> to a semantic
	/// type, or returns the original type when no wrapper is present.
	/// </summary>
	private static TypeSymbol WrapReference(TypeSymbol type, string prefix)
	{
		return prefix switch
		{
			"refvar " => new PointerTypeSymbol(type, isMutable: true),
			"ref " => new PointerTypeSymbol(type, isMutable: false),
			_ => type,
		};
	}

	/// <summary>
	/// Returns whether a protocol member signature contains a <c>Self</c> anchor.
	/// </summary>
	private static bool MemberReferencesSelf(ProtocolMethodDeclarationSyntax member)
	{
		return ReferencesSelf(member.ReturnType) || member.Parameters.Any(parameter => ReferencesSelf(parameter.Type));
	}

	/// <summary>
	/// Returns whether a type token denotes <c>Self</c> after protocol wrapper syntax is removed.
	/// </summary>
	private static bool ReferencesSelf(string typeText)
	{
		return ProtocolCanonicalizer.StripWrappers(typeText) == "Self";
	}

	/// <summary>
	/// Builds the canonical resolved signature token for a concrete extension method, excluding its
	/// implicit <c>this</c> receiver.
	/// </summary>
	private static string BuildConcreteCanonicalToken(FunctionSymbol candidate, string memberName)
	{
		var parameterTokens = new List<string>();
		for (var i = 1; i < candidate.Parameters.Count; i++)
			parameterTokens.Add(candidate.Parameters[i].Type.Name);

		return $"{candidate.ReturnType.Name}:{memberName}({string.Join(",", parameterTokens)})";
	}

	/// <summary>
	/// Resolves the entire requires-clause reference in the requiring protocol's declaration
	/// context, substituting Self and its concrete generic arguments in one pass.
	/// </summary>
	private TypeSymbol? ResolveRequiredContract(string constraintText, TypeSymbol concrete, ProtocolTypeSymbol requiringProtocol)
	{
		var templateName = requiringProtocol.TemplateName;
		if (!context.ProtocolTemplates.TryGetValue(templateName, out var declaration))
			return null;

		var unit = context.SymbolUnits.GetValueOrDefault(templateName);
		var arguments = requiringProtocol.BoundTypeArguments ?? requiringProtocol.OpenApplication?.Arguments;
		BindingContext.GenericSubstitution substitution;
		if (arguments is null)
		{
			// An unapplied protocol has no concrete generic arguments to forward.
			substitution = context.CreateGenericSubstitution(declaration, ["Self"], [concrete]);
		}
		else
		{
			if (arguments.Count != declaration.GenericParameters.Count)
				return null;

			substitution = context.CreateGenericSubstitution(declaration, [.. declaration.GenericParameters, "Self"], [.. arguments, concrete]);
		}

		return context.ResolveDeclaredTypeInUnit(constraintText, unit, substitution);
	}
}

/// <summary>
/// Snapshot-local evidence for a structural requirement. A concrete witness points to
/// the exact implementation symbol or the exact inherited default declaration.
/// </summary>
internal sealed record ProtocolMemberWitness(ProtocolMethodDeclarationSyntax Requirement, FunctionSymbol? Implementation, FunctionDeclarationSyntax? Default);

/// <summary>
/// Complete structural proof; ambiguous evidence cannot authorize a constrained instance.
/// Environment, exact requirement signature and dependency records participate in
/// specialization identity and invalidation.
/// </summary>
internal sealed record ProtocolConformanceEvidence(
	TypeIdentity Subject,
	TypeIdentity Requirement,
	IReadOnlyList<ProtocolMemberWitness> Members,
	bool IsAmbiguous,
	string EnvironmentKey = "",
	string RequirementSignature = "",
	IReadOnlyList<ConstraintDependency>? Dependencies = null);
