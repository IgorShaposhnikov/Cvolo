using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Language-approved baseline guarantees that remain available when precise
/// implementation-bound effects are unavailable. The current baseline keeps
/// established non-escaping rules but never grants alias proofs, thread
/// authorization or shared-borrow activation.
/// </summary>
internal sealed record EffectBaselineFacts(
	bool PreservesFrozenNonEscapingDelegate,
	ImmutableArray<string> ApprovedGuarantees)
{
	internal static EffectBaselineFacts Current { get; } = new(true, ["preserve-parameter:0:frozen-non-escaping-delegate"]);

	internal bool PermitsConservativeFallback => true;

	internal bool GrantsNoAlias => false;

	internal bool GrantsThreadAuthorization => false;

	internal bool GrantsSharedBorrow => false;
}

/// <summary>
/// Runtime provider binding relied on by a stronger-than-baseline effect
/// guarantee. Replacing the selected provider invalidates that guarantee.
/// </summary>
internal sealed record EffectRuntimeProviderExpectation(
	string HookFamily,
	string ProviderIdentity,
	string SymbolIdentity,
	string AbiKey,
	int ContractRevision)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(HookFamily)
		&& !string.IsNullOrWhiteSpace(ProviderIdentity)
		&& !string.IsNullOrWhiteSpace(SymbolIdentity)
		&& !string.IsNullOrWhiteSpace(AbiKey)
		&& ContractRevision > 0;

	/// <summary>
	/// Generated adapter identity selected for this provider hook.
	/// </summary>
	internal string? AdapterIdentity { get; init; }

	/// <summary>
	/// Exact provider/allocation plan identity relied on by this expectation.
	/// </summary>
	internal string? ProviderPlanIdentity { get; init; }

	/// <summary>
	/// Exact final runtime input revision bound to this expectation.
	/// </summary>
	internal string? RuntimeInputRevision { get; init; }
}

/// <summary>
/// One implementation-specific guarantee assumption with canonical dependency
/// edges and selected runtime provider expectations.
/// </summary>
internal sealed record EffectGuaranteeAssumption(
	string GuaranteeId,
	string SubjectKey,
	ImmutableArray<EffectDependencyEdge> Edges,
	ImmutableArray<EffectDependencyRecord> RequiredDependencies,
	ImmutableArray<EffectRuntimeProviderExpectation> RuntimeProviders)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(GuaranteeId)
		&& !string.IsNullOrWhiteSpace(SubjectKey)
		&& !Edges.IsDefault && Edges.All(edge => edge is not null && edge.IsClosed)
		&& !RequiredDependencies.IsDefault && RequiredDependencies.All(dependency => dependency is { IsClosed: true })
		&& !RuntimeProviders.IsDefault && RuntimeProviders.All(provider => provider is not null && provider.IsClosed);
}

/// <summary>
/// Canonical query cache key for facts resolved through the boundary contract.
/// Any implementation, artifact, target, schema, policy, evidence or closure
/// change produces a different key and invalidates dependent proofs.
/// </summary>
internal sealed record EffectQueryDependencyKey(string Scope, string Identity, string Revision);

/// <summary>
/// Outcome of resolving a callable boundary contract for one exact snapshot.
/// Conservative baseline use is explicit and never fabricates guarantees.
/// </summary>
internal sealed record EffectBoundaryResolution(
	bool Accepted,
	bool IsPrecise,
	bool UsedConservativeBaseline,
	EffectSummary? Summary,
	ImmutableArray<string> Errors,
	ImmutableArray<EffectQueryDependencyKey> DependencyKeys,
	ImmutableArray<string> BaselineGuarantees)
{
	internal static EffectBoundaryResolution Rejected(IEnumerable<string> errors)
	{
		return new EffectBoundaryResolution(false, false, false, null, errors.ToImmutableArray(), [], []);
	}
}

/// <summary>
/// Result of reconciling implementation-specific guarantee assumptions with
/// actual final-link bindings. No receipt or old summary is patched in place.
/// </summary>
internal sealed record EffectLinkReconciliation(
	bool IsValid,
	ImmutableArray<string> PreservedGuarantees,
	ImmutableArray<string> InvalidatedGuarantees,
	ImmutableArray<string> Errors)
{
	internal void RequireValid()
	{
		if (!IsValid)
			throw new InvalidOperationException(string.Join(Environment.NewLine, Errors));
	}
}

/// <summary>
/// Resolves a boundary call to its actual selected implementation and validated
/// guarantee closure. Missing precise evidence uses the approved conservative
/// baseline where permitted, otherwise the request is rejected.
/// </summary>
internal static class EffectBoundaryResolver
{
	internal static EffectBoundaryResolution ResolveBoundaryContract(EffectSummary? candidate, EffectTrustContext expected,
		bool preciseRequested, bool permitConservativeBaseline = true, EffectBaselineFacts? baseline = null)
	{
		ArgumentNullException.ThrowIfNull(expected);
		baseline ??= EffectBaselineFacts.Current;
		if (!expected.IsClosed)
			return EffectBoundaryResolution.Rejected(["Effect boundary expectation is not closed."]);

		if (candidate is null)
			return BaselineOrReject(expected, permitConservativeBaseline, baseline, "Selected implementation has no precise effect evidence.");

		var validation = EffectAnalyzer.Analyze(candidate, expected, requireExactCoverage: preciseRequested);
		var authorityAllowed = candidate.Trust.Authority is not (EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract);
		var unknownWidened = candidate.MayEffects.ContainsUnknown || !candidate.CallbackClosureComplete
			|| candidate.CallbackEffects.Any(callback => callback.MayBeUnknown)
			|| candidate.Outcomes.Values.Any(facts => facts.AdditionalMayEffects.ContainsUnknown);
		var hasStrongerGuarantees = HasStrongerThanBaselineGuarantees(candidate);
		var guaranteeEdgesRequired = hasStrongerGuarantees && candidate.Trust.RootEdges.IsDefaultOrEmpty;
		var precise = validation.IsValid && authorityAllowed && !unknownWidened && !guaranteeEdgesRequired;
		if (precise)
		{
			return new EffectBoundaryResolution(true, true, false, candidate, [], BuildDependencyKeys(candidate, expected),
				baseline.ApprovedGuarantees);
		}

		if (!preciseRequested)
		{
			return new EffectBoundaryResolution(true, false, false, candidate,
				validation.IsValid ? [] : validation.Errors,
				BuildDependencyKeys(candidate, expected), baseline.ApprovedGuarantees);
		}

		var reasons = validation.Errors.IsDefaultOrEmpty ? [] : validation.Errors.ToList();
		if (!authorityAllowed)
			reasons.Add("Trust authority cannot establish precise implementation guarantees.");
		if (unknownWidened)
			reasons.Add("Unknown or unreviewed callbacks widen effects; precise guarantees are unavailable.");
		if (guaranteeEdgesRequired)
			reasons.Add("Stronger-than-baseline guarantees require explicit dependency edges.");
		return BaselineOrReject(expected, permitConservativeBaseline, baseline, string.Join(" ", reasons));
	}

	private static EffectBoundaryResolution BaselineOrReject(EffectTrustContext expected, bool permitted,
		EffectBaselineFacts baseline, string reason)
	{
		if (!permitted || !baseline.PermitsConservativeFallback)
			return EffectBoundaryResolution.Rejected([reason]);

		var baselineSubject = expected.ExpectedSubject with
		{
			TrustAuthorityIdentity = EffectTrustAuthority.ApprovedLanguageBoundary.ToString(),
		};
		var baselineContext = expected with { ExpectedSubject = baselineSubject, ExpectedRootEdges = [] };
		var conservative = ExternalEffectSummaryTrust.CreateConservativeUnknownSummary(baselineSubject, baselineContext);
		var validation = EffectAnalyzer.Analyze(conservative, baselineContext, requireExactCoverage: false);
		if (!validation.IsValid)
			return EffectBoundaryResolution.Rejected(validation.Errors.Add(reason));

		return new EffectBoundaryResolution(true, false, true, conservative,
			[reason], BuildDependencyKeys(conservative, baselineContext), baseline.ApprovedGuarantees);
	}

	private static bool HasStrongerThanBaselineGuarantees(EffectSummary summary)
	{
		return summary.Outcomes.Values.Any(facts => !facts.GuaranteedPostconditions.IsEmpty
			|| !facts.OwnerTransfers.Transfers.IsEmpty
			|| !facts.DispositionFacts.IsEmpty
			|| !facts.RetentionDependencies.Dependencies.IsEmpty);
	}

	internal static ImmutableArray<EffectQueryDependencyKey> BuildDependencyKeys(EffectSummary summary, EffectTrustContext context)
	{
		var keys = ImmutableArray.CreateBuilder<EffectQueryDependencyKey>();
		keys.Add(new("subject", summary.Subject.ImplementationId, summary.Subject.Revision));
		keys.Add(new("signature", summary.Subject.EffectiveSignature, summary.Subject.CanonicalKey));
		if (summary.Subject.Implementation is { } implementation)
			keys.Add(new("implementation", implementation.ImplementationBinding, implementation.CanonicalKey));
		keys.Add(new("artifact", context.ExpectedArtifact.PackageId + "@" + context.ExpectedArtifact.Version,
			context.ExpectedArtifact.ArchiveFingerprint + ":" + context.ExpectedArtifact.BitcodeFingerprint));
		keys.Add(new("target", context.TargetTriple + "/" + context.PointerBytes, "abi-rev:" + context.AbiRevision));
		keys.Add(new("policy", context.SemanticPolicyRevision, "schema:" + EffectTrustEvidence.CurrentSchemaRevision));
		keys.Add(new("trust", summary.Trust.Authority.ToString(), summary.Trust.ProofDigest));
		foreach (var dependency in summary.Trust.Dependencies.OrderBy(item => item.PackageId, StringComparer.OrdinalIgnoreCase))
			keys.Add(new("dependency", dependency.SubjectKey, dependency.ClosureKey));
		var targetSet = string.Join(";", summary.CallbackEffects
			.Select(callback => callback.Target?.CanonicalKey ?? "*")
			.OrderBy(text => text, StringComparer.Ordinal));
		keys.Add(new("indirect-targets", targetSet, summary.CallbackClosureComplete ? "complete" : "incomplete"));
		return keys.ToImmutable();
	}
}

/// <summary>
/// Reconciles recorded implementation-specific guarantees with the actual
/// final-link dependency closure and runtime provider bindings. Unrelated
/// dependency changes do not invalidate independent guarantees.
/// </summary>
internal static class EffectLinkReconciler
{
	internal static EffectLinkReconciliation Reconcile(IEnumerable<EffectGuaranteeAssumption> assumptions,
		IEnumerable<EffectDependencyRecord> actualDependencies,
		IEnumerable<EffectRuntimeProviderExpectation> actualRuntimeProviders)
	{
		var preserved = ImmutableArray.CreateBuilder<string>();
		var invalidated = ImmutableArray.CreateBuilder<string>();
		var errors = ImmutableArray.CreateBuilder<string>();
		var dependencies = actualDependencies?.Where(dependency => dependency is not null).ToArray() ?? [];
		var providers = actualRuntimeProviders?.Where(provider => provider is not null).ToArray() ?? [];
		var bySubject = dependencies.GroupBy(dependency => dependency.SubjectKey, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
		foreach (var assumption in assumptions ?? [])
		{
			if (assumption is null || !assumption.IsClosed)
			{
				errors.Add("Guarantee assumption is not closed.");
				continue;
			}

			var failure = ValidateAssumption(assumption, dependencies, bySubject, providers);
			if (failure is null)
			{
				preserved.Add(assumption.GuaranteeId);
				continue;
			}

			invalidated.Add(assumption.GuaranteeId);
			errors.Add($"Guarantee '{assumption.GuaranteeId}' is invalidated: {failure}");
		}

		return new EffectLinkReconciliation(errors.Count == 0, preserved.ToImmutable(), invalidated.ToImmutable(), errors.ToImmutable());
	}

	private static string? ValidateAssumption(EffectGuaranteeAssumption assumption,
		IReadOnlyList<EffectDependencyRecord> dependencies,
		IReadOnlyDictionary<string, EffectDependencyRecord[]> bySubject,
		IReadOnlyList<EffectRuntimeProviderExpectation> providers)
	{
		var reached = new HashSet<string>(StringComparer.Ordinal);
		var pending = new Queue<EffectDependencyEdge>(assumption.Edges);
		while (pending.TryDequeue(out var edge))
		{
			var resolution = Resolve(edge, dependencies, bySubject);
			if (resolution.Error is not null)
				return resolution.Error;
			var target = resolution.Record!;
			if (!reached.Add(target.ClosureKey))
				continue;

			foreach (var nested in target.DependencyEdges)
				pending.Enqueue(nested);
		}

		foreach (var expected in assumption.RuntimeProviders)
		{
			var match = providers.Any(actual => string.Equals(actual.HookFamily, expected.HookFamily, StringComparison.Ordinal)
				&& string.Equals(actual.ProviderIdentity, expected.ProviderIdentity, StringComparison.Ordinal)
				&& string.Equals(actual.SymbolIdentity, expected.SymbolIdentity, StringComparison.Ordinal)
				&& string.Equals(actual.AbiKey, expected.AbiKey, StringComparison.Ordinal)
				&& actual.ContractRevision == expected.ContractRevision
				&& MatchesOptional(expected.AdapterIdentity, actual.AdapterIdentity)
				&& MatchesOptional(expected.ProviderPlanIdentity, actual.ProviderPlanIdentity)
				&& MatchesOptional(expected.RuntimeInputRevision, actual.RuntimeInputRevision));
			if (!match)
				return $"runtime provider '{expected.HookFamily}' changed or is unavailable.";
		}

		return null;
	}

	private static bool MatchesOptional(string? expected, string? actual)
	{
		if (string.IsNullOrWhiteSpace(expected))
			return true;

		return string.Equals(expected, actual, StringComparison.Ordinal);
	}

	private static (EffectDependencyRecord? Record, string? Error) Resolve(EffectDependencyEdge edge,
		IReadOnlyList<EffectDependencyRecord> dependencies,
		IReadOnlyDictionary<string, EffectDependencyRecord[]> bySubject)
	{
		if (!bySubject.TryGetValue(edge.DependencySubject, out var candidates)
			&& !dependencies.Any(dependency => string.Equals(dependency.PackageId, edge.DependencySubject, StringComparison.OrdinalIgnoreCase)))
			return (null, $"dependency '{edge.DependencySubject}' is unresolved.");

		var matched = dependencies.Where(dependency => Match(edge, dependency)).ToArray();
		if (matched.Length != 1)
			return (null, $"dependency edge for '{edge.DependencySubject}' has {matched.Length} matching bindings instead of one.");

		return (matched[0], null);
	}

	private static bool Match(EffectDependencyEdge edge, EffectDependencyRecord dependency)
	{
		var subjectMatch = string.Equals(dependency.SubjectKey, edge.DependencySubject, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(dependency.PackageId, edge.DependencySubject, StringComparison.OrdinalIgnoreCase);
		if (!subjectMatch)
			return false;

		return string.Equals(edge.ExpectedBinding, dependency.ClosureKey, StringComparison.Ordinal)
			|| string.Equals(edge.ExpectedBinding, dependency.ImplementationRevision, StringComparison.Ordinal)
			|| string.Equals(edge.ExpectedBinding, dependency.SubjectKey + ":" + dependency.ImplementationRevision, StringComparison.Ordinal);
	}
}

/// <summary>
/// Policy separation for trust metadata. No trust authority, provider binding
/// or package record grants NoAlias proof, thread authorization or shared
/// borrowing permission.
/// </summary>
internal static class EffectTrustPolicy
{
	internal static bool CanGrantNoAlias(EffectTrustAuthority authority, string? trustIdentity = null)
	{
		_ = authority;
		_ = trustIdentity;
		return false;
	}

	internal static bool CanGrantThreadAuthorization(EffectTrustAuthority authority, string? trustIdentity = null)
	{
		_ = authority;
		_ = trustIdentity;
		return false;
	}

	internal static bool CanGrantSharedBorrow(EffectTrustAuthority authority, string? trustIdentity = null)
	{
		_ = authority;
		_ = trustIdentity;
		return false;
	}

	internal static bool AllowsMetadataAuthority(EffectTrustAuthority authority, string? trustIdentity)
	{
		return Enum.IsDefined(authority)
			&& authority is not (EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract)
			&& !string.IsNullOrWhiteSpace(trustIdentity);
	}
}
