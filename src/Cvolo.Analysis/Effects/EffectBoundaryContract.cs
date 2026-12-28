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
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(HookFamily))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ProviderIdentity))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SymbolIdentity))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(AbiKey))
			{
				return false;
			}

			return ContractRevision > 0;
		}
	}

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
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(GuaranteeId))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SubjectKey))
			{
				return false;
			}

			if (Edges.IsDefault)
			{
				return false;
			}

			if (!Edges.All(edge => edge is not null && edge.IsClosed))
			{
				return false;
			}

			if (RequiredDependencies.IsDefault)
			{
				return false;
			}

			if (!RequiredDependencies.All(dependency => dependency is { IsClosed: true }))
			{
				return false;
			}

			if (RuntimeProviders.IsDefault)
			{
				return false;
			}

			return RuntimeProviders.All(provider => provider is not null && provider.IsClosed);
		}
	}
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
	/// <summary>
	/// Creates a rejected resolution carrying the supplied errors and no evidence.
	/// </summary>
	/// <param name="errors">
	/// The diagnostics explaining why the boundary contract was rejected.
	/// </param>
	/// <returns>
	/// A rejected resolution with no summary or dependency keys.
	/// </returns>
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
	/// <summary>
	/// Throws when link reconciliation produced any error.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The reconciliation is invalid.
	/// </exception>
	internal void RequireValid()
	{
		if (!IsValid)
		{
			throw new InvalidOperationException(string.Join(Environment.NewLine, Errors));
		}
	}
}

/// <summary>
/// Resolves a boundary call to its actual selected implementation and validated
/// guarantee closure. Missing precise evidence uses the approved conservative
/// baseline where permitted, otherwise the request is rejected.
/// </summary>
internal static class EffectBoundaryResolver
{
	/// <summary>
	/// Resolves a candidate boundary summary against the expected trust context.
	/// </summary>
	/// <param name="candidate">
	/// The candidate summary; when missing, the conservative baseline may be used.
	/// </param>
	/// <param name="expected">
	/// The exact expected implementation, artifact, target and trust context.
	/// </param>
	/// <param name="preciseRequested">
	/// Whether precise guarantees were requested instead of a conservative fallback.
	/// </param>
	/// <param name="permitConservativeBaseline">
	/// Whether the approved conservative baseline may be used when precise evidence is absent.
	/// </param>
	/// <param name="baseline">
	/// The baseline facts to use; defaults to <see cref="EffectBaselineFacts.Current"/>.
	/// </param>
	/// <returns>
	/// An accepted precise, accepted conservative or rejected boundary resolution.
	/// </returns>
	internal static EffectBoundaryResolution ResolveBoundaryContract(EffectSummary? candidate, EffectTrustContext expected,
		bool preciseRequested, bool permitConservativeBaseline = true, EffectBaselineFacts? baseline = null)
	{
		ArgumentNullException.ThrowIfNull(expected);
		baseline ??= EffectBaselineFacts.Current;

		if (!expected.IsClosed)
		{
			return EffectBoundaryResolution.Rejected(["Effect boundary expectation is not closed."]);
		}

		if (candidate is null)
		{
			return BaselineOrReject(expected, permitConservativeBaseline, baseline, "Selected implementation has no precise effect evidence.");
		}

		var validation = EffectAnalyzer.Analyze(candidate, expected, requireExactCoverage: preciseRequested);
		var authorityAllowed = candidate.Trust.Authority is not (EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract);
		var unknownWidened = HasUnknownOrUnreviewedEffects(candidate);
		var hasStrongerGuarantees = HasStrongerThanBaselineGuarantees(candidate);
		var guaranteeEdgesRequired = hasStrongerGuarantees && candidate.Trust.RootEdges.IsDefaultOrEmpty;
		var precise = validation.IsValid && authorityAllowed && !unknownWidened && !guaranteeEdgesRequired;
		if (precise)
		{
			return new EffectBoundaryResolution(
				true,
				true,
				false,
				candidate,
				[],
				BuildDependencyKeys(candidate, expected),
				baseline.ApprovedGuarantees);
		}

		if (!preciseRequested)
		{
			return new EffectBoundaryResolution(
				true,
				false,
				false,
				candidate,
				validation.IsValid ? [] : validation.Errors,
				BuildDependencyKeys(candidate, expected),
				baseline.ApprovedGuarantees);
		}

		var reasons = validation.Errors.IsDefaultOrEmpty ? [] : validation.Errors.ToList();

		if (!authorityAllowed)
		{
			reasons.Add("Trust authority cannot establish precise implementation guarantees.");
		}

		if (unknownWidened)
		{
			reasons.Add("Unknown or unreviewed callbacks widen effects; precise guarantees are unavailable.");
		}

		if (guaranteeEdgesRequired)
		{
			reasons.Add("Stronger-than-baseline guarantees require explicit dependency edges.");
		}

		return BaselineOrReject(expected, permitConservativeBaseline, baseline, string.Join(" ", reasons));
	}

	/// <summary>
	/// Checks whether unknown or unreviewed callback effects widen the summary.
	/// </summary>
	/// <param name="summary">
	/// The candidate summary to inspect; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when may effects are unknown, closure is incomplete
	/// or any callback or outcome widens the effects.
	/// </returns>
	private static bool HasUnknownOrUnreviewedEffects(EffectSummary summary)
	{
		if (summary.MayEffects.ContainsUnknown)
		{
			return true;
		}

		if (!summary.CallbackClosureComplete)
		{
			return true;
		}

		if (summary.CallbackEffects.Any(callback => callback.MayBeUnknown))
		{
			return true;
		}

		return summary.Outcomes.Values.Any(facts => facts.AdditionalMayEffects.ContainsUnknown);
	}

	/// <summary>
	/// Falls back to the approved conservative unknown summary or rejects the request.
	/// </summary>
	/// <param name="expected">
	/// The expected trust context used to build the conservative baseline.
	/// </param>
	/// <param name="permitted">
	/// Whether conservative fallback is permitted for this request.
	/// </param>
	/// <param name="baseline">
	/// The baseline facts whose fallback permission and guarantees apply.
	/// </param>
	/// <param name="reason">
	/// The reason recorded on the conservative resolution or rejection.
	/// </param>
	/// <returns>
	/// An accepted conservative resolution or a rejection carrying the reason.
	/// </returns>
	private static EffectBoundaryResolution BaselineOrReject(EffectTrustContext expected, bool permitted,
		EffectBaselineFacts baseline, string reason)
	{
		if (!permitted || !baseline.PermitsConservativeFallback)
		{
			return EffectBoundaryResolution.Rejected([reason]);
		}

		var baselineSubject = expected.ExpectedSubject with
		{
			TrustAuthorityIdentity = EffectTrustAuthority.ApprovedLanguageBoundary.ToString(),
		};
		var baselineContext = expected with { ExpectedSubject = baselineSubject, ExpectedRootEdges = [] };
		var conservative = ExternalEffectSummaryTrust.CreateConservativeUnknownSummary(baselineSubject, baselineContext);
		var validation = EffectAnalyzer.Analyze(conservative, baselineContext, requireExactCoverage: false);
		if (!validation.IsValid)
		{
			return EffectBoundaryResolution.Rejected(validation.Errors.Add(reason));
		}

		return new EffectBoundaryResolution(
			true,
			false,
			true,
			conservative,
			[reason],
			BuildDependencyKeys(conservative, baselineContext),
			baseline.ApprovedGuarantees);
	}

	/// <summary>
	/// Checks whether any outcome carries a guarantee stronger than the baseline.
	/// </summary>
	/// <param name="summary">
	/// The candidate summary whose outcomes are inspected.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an outcome publishes postconditions, transfers,
	/// dispositions or retention dependencies.
	/// </returns>
	private static bool HasStrongerThanBaselineGuarantees(EffectSummary summary)
	{
		return summary.Outcomes.Values.Any(HasStrongerGuarantees);
	}

	/// <summary>
	/// Checks whether one outcome publishes facts beyond the conservative baseline.
	/// </summary>
	/// <param name="facts">
	/// The outcome facts to inspect; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when any guarantee collection is non-empty.
	/// </returns>
	private static bool HasStrongerGuarantees(OutcomeFacts facts)
	{
		if (!facts.GuaranteedPostconditions.IsEmpty)
		{
			return true;
		}

		if (!facts.OwnerTransfers.Transfers.IsEmpty)
		{
			return true;
		}

		if (!facts.DispositionFacts.IsEmpty)
		{
			return true;
		}

		return !facts.RetentionDependencies.Dependencies.IsEmpty;
	}

	/// <summary>
	/// Builds the canonical query cache keys bound to one boundary summary and context.
	/// </summary>
	/// <param name="summary">
	/// The resolved effect summary whose identity participates in the keys.
	/// </param>
	/// <param name="context">
	/// The expected artifact, target, policy and trust context.
	/// </param>
	/// <returns>
	/// The ordered dependency keys that invalidate cached boundary proofs.
	/// </returns>
	internal static ImmutableArray<EffectQueryDependencyKey> BuildDependencyKeys(EffectSummary summary, EffectTrustContext context)
	{
		var keys = ImmutableArray.CreateBuilder<EffectQueryDependencyKey>();
		keys.Add(new("subject", summary.Subject.ImplementationId, summary.Subject.Revision));
		keys.Add(new("signature", summary.Subject.EffectiveSignature, summary.Subject.CanonicalKey));

		if (summary.Subject.Implementation is { } implementation)
		{
			keys.Add(new("implementation", implementation.ImplementationBinding, implementation.CanonicalKey));
		}

		keys.Add(new(
			"artifact",
			context.ExpectedArtifact.PackageId + "@" + context.ExpectedArtifact.Version,
			context.ExpectedArtifact.ArchiveFingerprint + ":" + context.ExpectedArtifact.BitcodeFingerprint));
		keys.Add(new("target", context.TargetTriple + "/" + context.PointerBytes, "abi-rev:" + context.AbiRevision));
		keys.Add(new("policy", context.SemanticPolicyRevision, "schema:" + EffectTrustEvidence.CurrentSchemaRevision));
		keys.Add(new("trust", summary.Trust.Authority.ToString(), summary.Trust.ProofDigest));

		foreach (var dependency in summary.Trust.Dependencies.OrderBy(item => item.PackageId, StringComparer.OrdinalIgnoreCase))
		{
			keys.Add(new("dependency", dependency.SubjectKey, dependency.ClosureKey));
		}

		var targetSet = string.Join(
			";",
			summary.CallbackEffects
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
	/// <summary>
	/// Reconciles recorded guarantee assumptions against actual final-link
	/// dependencies and runtime provider expectations.
	/// </summary>
	/// <param name="assumptions">
	/// The recorded guarantee assumptions to check.
	/// </param>
	/// <param name="actualDependencies">
	/// The actual final-link dependency records.
	/// </param>
	/// <param name="actualRuntimeProviders">
	/// The actual selected runtime provider expectations.
	/// </param>
	/// <returns>
	/// The reconciliation result containing preserved and invalidated guarantee IDs.
	/// </returns>
	internal static EffectLinkReconciliation Reconcile(IEnumerable<EffectGuaranteeAssumption> assumptions,
		IEnumerable<EffectDependencyRecord> actualDependencies,
		IEnumerable<EffectRuntimeProviderExpectation> actualRuntimeProviders)
	{
		var preserved = ImmutableArray.CreateBuilder<string>();
		var invalidated = ImmutableArray.CreateBuilder<string>();
		var errors = ImmutableArray.CreateBuilder<string>();
		IEnumerable<EffectDependencyRecord> dependencyInput = actualDependencies ?? [];
		IEnumerable<EffectRuntimeProviderExpectation> providerInput = actualRuntimeProviders ?? [];
		var dependencies = dependencyInput
			.Where(dependency => dependency is not null)
			.ToArray();
		var providers = providerInput
			.Where(provider => provider is not null)
			.ToArray();
		var bySubject = dependencies
			.GroupBy(dependency => dependency.SubjectKey, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(
				group => group.Key,
				group => group.ToArray(),
				StringComparer.OrdinalIgnoreCase);
		IEnumerable<EffectGuaranteeAssumption> assumptionInput = assumptions ?? [];

		foreach (var assumption in assumptionInput)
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

		return new EffectLinkReconciliation(
			errors.Count == 0,
			preserved.ToImmutable(),
			invalidated.ToImmutable(),
			errors.ToImmutable());
	}

	/// <summary>
	/// Validates one guarantee assumption against resolved dependencies and providers.
	/// </summary>
	/// <param name="assumption">
	/// The guarantee assumption to validate; read but not mutated.
	/// </param>
	/// <param name="dependencies">
	/// The materialized actual dependency records.
	/// </param>
	/// <param name="bySubject">
	/// The dependency records indexed by normalized subject key.
	/// </param>
	/// <param name="providers">
	/// The materialized actual runtime provider expectations.
	/// </param>
	/// <returns>
	/// A failure reason when the assumption is invalidated; otherwise <see langword="null"/>.
	/// </returns>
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
			{
				return resolution.Error;
			}

			var target = resolution.Record!;
			if (!reached.Add(target.ClosureKey))
			{
				continue;
			}

			foreach (var nested in target.DependencyEdges)
			{
				pending.Enqueue(nested);
			}
		}

		foreach (var expected in assumption.RuntimeProviders)
		{
			var match = providers.Any(actual => MatchesRuntimeProvider(expected, actual));
			if (!match)
			{
				return $"runtime provider '{expected.HookFamily}' changed or is unavailable.";
			}
		}

		return null;
	}

	/// <summary>
	/// Checks whether an actual provider expectation matches the recorded one.
	/// </summary>
	/// <param name="expected">
	/// The recorded provider expectation.
	/// </param>
	/// <param name="actual">
	/// The actual provider expectation to compare.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when every required provider binding matches.
	/// </returns>
	private static bool MatchesRuntimeProvider(EffectRuntimeProviderExpectation expected,
		EffectRuntimeProviderExpectation actual)
	{
		if (!string.Equals(actual.HookFamily, expected.HookFamily, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(actual.ProviderIdentity, expected.ProviderIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(actual.SymbolIdentity, expected.SymbolIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(actual.AbiKey, expected.AbiKey, StringComparison.Ordinal))
		{
			return false;
		}

		if (actual.ContractRevision != expected.ContractRevision)
		{
			return false;
		}

		if (!MatchesOptional(expected.AdapterIdentity, actual.AdapterIdentity))
		{
			return false;
		}

		if (!MatchesOptional(expected.ProviderPlanIdentity, actual.ProviderPlanIdentity))
		{
			return false;
		}

		return MatchesOptional(expected.RuntimeInputRevision, actual.RuntimeInputRevision);
	}

	/// <summary>
	/// Checks an optional recorded binding against an actual value.
	/// </summary>
	/// <param name="expected">
	/// The optional recorded value; blank values impose no constraint.
	/// </param>
	/// <param name="actual">
	/// The actual value to compare when the expected value is present.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the expected value is blank or matches exactly.
	/// </returns>
	private static bool MatchesOptional(string? expected, string? actual)
	{
		if (string.IsNullOrWhiteSpace(expected))
		{
			return true;
		}

		return string.Equals(expected, actual, StringComparison.Ordinal);
	}

	/// <summary>
	/// Resolves one dependency edge to its unique matching dependency record.
	/// </summary>
	/// <param name="edge">
	/// The dependency edge to resolve.
	/// </param>
	/// <param name="dependencies">
	/// The materialized actual dependency records.
	/// </param>
	/// <param name="bySubject">
	/// The dependency records indexed by normalized subject key.
	/// </param>
	/// <returns>
	/// The unique matching record, or an error describing why resolution failed.
	/// </returns>
	private static (EffectDependencyRecord? Record, string? Error) Resolve(EffectDependencyEdge edge,
		IReadOnlyList<EffectDependencyRecord> dependencies,
		IReadOnlyDictionary<string, EffectDependencyRecord[]> bySubject)
	{
		if (!HasDependencySubject(edge.DependencySubject, dependencies, bySubject))
		{
			return (null, $"dependency '{edge.DependencySubject}' is unresolved.");
		}

		var matched = dependencies
			.Where(dependency => Match(edge, dependency))
			.ToArray();
		if (matched.Length != 1)
		{
			return (null, $"dependency edge for '{edge.DependencySubject}' has {matched.Length} matching bindings instead of one.");
		}

		return (matched[0], null);
	}

	/// <summary>
	/// Checks whether any dependency record can match the requested subject key.
	/// </summary>
	/// <param name="subject">
	/// The dependency subject key to resolve.
	/// </param>
	/// <param name="dependencies">
	/// The materialized actual dependency records.
	/// </param>
	/// <param name="bySubject">
	/// The dependency records indexed by normalized subject key.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a subject record exists by key or package ID.
	/// </returns>
	private static bool HasDependencySubject(string subject,
		IReadOnlyList<EffectDependencyRecord> dependencies,
		IReadOnlyDictionary<string, EffectDependencyRecord[]> bySubject)
	{
		if (bySubject.ContainsKey(subject))
		{
			return true;
		}

		return dependencies.Any(dependency => string.Equals(dependency.PackageId, subject, StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>
	/// Checks whether one dependency record matches the edge subject and binding.
	/// </summary>
	/// <param name="edge">
	/// The dependency edge to match.
	/// </param>
	/// <param name="dependency">
	/// The candidate dependency record.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the subject and binding both match.
	/// </returns>
	private static bool Match(EffectDependencyEdge edge, EffectDependencyRecord dependency)
	{
		var subjectMatch = string.Equals(dependency.SubjectKey, edge.DependencySubject, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(dependency.PackageId, edge.DependencySubject, StringComparison.OrdinalIgnoreCase);
		if (!subjectMatch)
		{
			return false;
		}

		if (string.Equals(edge.ExpectedBinding, dependency.ClosureKey, StringComparison.Ordinal))
		{
			return true;
		}

		if (string.Equals(edge.ExpectedBinding, dependency.ImplementationRevision, StringComparison.Ordinal))
		{
			return true;
		}

		return string.Equals(edge.ExpectedBinding, dependency.SubjectKey + ":" + dependency.ImplementationRevision, StringComparison.Ordinal);
	}
}

/// <summary>
/// Policy separation for trust metadata. No trust authority, provider binding
/// or package record grants NoAlias proof, thread authorization or shared
/// borrowing permission.
/// </summary>
internal static class EffectTrustPolicy
{
	/// <summary>
	/// Checks whether trust metadata may grant a noalias proof.
	/// </summary>
	/// <param name="authority">
	/// The trust authority requesting the grant.
	/// </param>
	/// <param name="trustIdentity">
	/// The optional trust identity of the producer.
	/// </param>
	/// <returns>
	/// Always <see langword="false"/>; trust metadata never grants noalias proof.
	/// </returns>
	internal static bool CanGrantNoAlias(EffectTrustAuthority authority, string? trustIdentity = null)
	{
		_ = authority;
		_ = trustIdentity;

		return false;
	}

	/// <summary>
	/// Checks whether trust metadata may grant thread authorization.
	/// </summary>
	/// <param name="authority">
	/// The trust authority requesting the grant.
	/// </param>
	/// <param name="trustIdentity">
	/// The optional trust identity of the producer.
	/// </param>
	/// <returns>
	/// Always <see langword="false"/>; trust metadata never grants thread authorization.
	/// </returns>
	internal static bool CanGrantThreadAuthorization(EffectTrustAuthority authority, string? trustIdentity = null)
	{
		_ = authority;
		_ = trustIdentity;

		return false;
	}

	/// <summary>
	/// Checks whether trust metadata may grant shared borrowing permission.
	/// </summary>
	/// <param name="authority">
	/// The trust authority requesting the grant.
	/// </param>
	/// <param name="trustIdentity">
	/// The optional trust identity of the producer.
	/// </param>
	/// <returns>
	/// Always <see langword="false"/>; trust metadata never grants shared borrow permission.
	/// </returns>
	internal static bool CanGrantSharedBorrow(EffectTrustAuthority authority, string? trustIdentity = null)
	{
		_ = authority;
		_ = trustIdentity;

		return false;
	}

	/// <summary>
	/// Checks whether a trust authority may carry metadata authority for a trust identity.
	/// </summary>
	/// <param name="authority">
	/// The trust authority to inspect.
	/// </param>
	/// <param name="trustIdentity">
	/// The optional producer trust identity; must be non-blank for metadata authority.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the authority is defined, not unverified or
	/// explicitly unsafe, and the trust identity is non-blank.
	/// </returns>
	internal static bool AllowsMetadataAuthority(EffectTrustAuthority authority, string? trustIdentity)
	{
		if (!Enum.IsDefined(authority))
		{
			return false;
		}

		if (authority is EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract)
		{
			return false;
		}

		return !string.IsNullOrWhiteSpace(trustIdentity);
	}
}
