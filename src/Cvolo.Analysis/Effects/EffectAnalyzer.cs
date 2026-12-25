using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Result of effect-summary validation and all-outcome analysis.
/// </summary>
internal sealed record EffectValidationResult(bool IsValid, ImmutableArray<string> Errors, EffectOutcomePartition Partition)
{
	internal void RequireValid()
	{
		if (!IsValid)
			throw new InvalidOperationException(string.Join(Environment.NewLine, Errors));
	}
}

/// <summary>
/// Validates effect summary identity/trust and executes the all-outcome
/// algorithm: entry transfers once, callback effects before outcome
/// refinement, dependency invalidation before postconditions, strict coverage,
/// and independent failure/termination partitions without invented successors.
/// </summary>
internal static class EffectAnalyzer
{
	internal static EffectValidationResult Analyze(EffectSummary? summary, EffectTrustContext? expected = null,
		bool requireExactCoverage = true, bool requireCompleteComposite = true)
	{
		var errors = new List<string>();
		if (summary is null)
		{
			errors.Add("Effect summary is absent; absence cannot prove no-return, purity or clean cleanliness.");
			return Invalid(errors);
		}

		if (!summary.IsWellFormed)
			errors.Add("Effect summary is not closed or well-formed.");

		if (summary.Subject is not null && summary.Trust is not null)
		{
			if (summary.Trust.Subject != summary.Subject)
				errors.Add("Effect summary subject differs from its trust record subject.");

			if (!summary.Trust.IsClosed)
				errors.Add("Effect trust evidence is incomplete or unverified.");

			if (summary.Trust.RecordVersion != EffectTrustEvidence.CurrentRecordVersion
				|| summary.Trust.EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision)
				errors.Add("Effect trust schema revision is incompatible.");

			if (!ValidateSubjectCanonicalFields(summary))
				errors.Add("Effect subject canonical implementation, target, ABI, policy, schema or authority identity disagrees with its trust record.");

			if (summary.ThreadAuthorization.IsEstablished)
				errors.Add("Thread authorization is not established by effect summaries or trust metadata.");

			if (!summary.Trust.Artifact.TargetTriple.Equals(summary.Trust.TargetTriple, StringComparison.Ordinal)
				|| summary.Trust.Artifact.PointerBytes != summary.Trust.PointerBytes)
				errors.Add("Effect trust target or ABI pointer width disagrees with the artifact identity.");

			if (!EffectTrustEvidence.IsDigest(summary.Trust.ProofDigest)
				|| summary.Trust.ProofDigest != EffectCanonical.FactDigest(summary))
				errors.Add("Effect summary fact digest does not match the bound trust record.");

			if (expected is not null)
				ValidateAgainstContext(summary, expected, errors);
		}

		var outcomes = summary.Outcomes ?? ImmutableDictionary<OutcomeKey, OutcomeFacts>.Empty;
		var coverage = summary.OutcomeCoverage ?? EffectOutcomeCoverage.Partial();
		var hasUncovered = !coverage.IsExhaustive || !coverage.Uncovered.IsDefaultOrEmpty
			|| outcomes.IsEmpty;
		if (requireExactCoverage && hasUncovered)
			errors.Add("Effect summary outcome coverage is incomplete; missing outcomes cannot establish nonreturn, purity or absence of failure.");

		var common = summary.EntryTransfers.Union(summary.MayEffects);
		var callbackResolution = ResolveReachableCallbackEffects(summary);
		var aliasWidened = callbackResolution.AliasWidened;
		var invalidated = common.InvalidatedDependencies.Union(callbackResolution.Effects.InvalidatedDependencies);
		var callbackWrites = callbackResolution.Effects.WrittenOrDestroyedOrigins;
		var analyzed = ImmutableArray.CreateBuilder<AnalyzedOutcome>();
		var ordinary = ImmutableArray.CreateBuilder<AnalyzedOutcome>();
		var failures = ImmutableArray.CreateBuilder<AnalyzedOutcome>();
		var terminations = ImmutableArray.CreateBuilder<AnalyzedOutcome>();

		foreach (var pair in outcomes.OrderBy(entry => entry.Key.ToString(), StringComparer.Ordinal))
		{
			var key = pair.Key;
			var facts = pair.Value;
			var outcomeInvalidated = invalidated.Union(facts.AdditionalMayEffects.InvalidatedDependencies);
			var outcomeWrites = facts.AdditionalMayEffects.WrittenOrDestroyedOrigins;
			var effectiveEffects = common.Union(facts.AdditionalMayEffects).Union(callbackResolution.Effects);
			var guaranteesValid = true;

			if (key.Kind == EffectOutcomeKind.ApprovedFailure)
			{
				if (string.IsNullOrWhiteSpace(facts.ApprovedFailureEdge))
				{
					errors.Add($"ApprovedFailure '{key.Descriptor}' requires an explicit approved failure edge.");
					guaranteesValid = false;
				}

				if (!summary.Termination.AllowsApprovedFailure)
				{
					errors.Add($"ApprovedFailure '{key.Descriptor}' is not allowed by the termination contract.");
					guaranteesValid = false;
				}

				if (facts.ReturnValueFacts is not NoValue)
				{
					errors.Add($"ApprovedFailure '{key.Descriptor}' cannot publish a normal return value.");
					guaranteesValid = false;
				}
			}

			if (key.Kind == EffectOutcomeKind.NonReturn)
			{
				if (facts.ReturnValueFacts is not NoValue)
				{
					errors.Add($"NonReturn '{key.Descriptor}' cannot carry a return value.");
					guaranteesValid = false;
				}

				if (!summary.Termination.AllowsNonReturn)
				{
					errors.Add($"NonReturn '{key.Descriptor}' is not allowed by the termination contract.");
					guaranteesValid = false;
				}
			}

			if (!ValidateOutcomeFacts(summary, key, facts, errors, requireCompleteComposite))
				guaranteesValid = false;

			foreach (var transfer in facts.OwnerTransfers.Transfers)
			{
				var sharedIds = summary.EntryTransfers.Effects
					.OfType<Move>()
					.SelectMany(move => move.SourceOwners.Owners)
					.Any(owner => owner == transfer.Owner);
				if (sharedIds && !facts.RestoresEntryTransfer)
				{
					errors.Add($"Outcome '{key}' duplicates an entry owner transfer for '{transfer.Owner}'.");
					guaranteesValid = false;
				}

				if (summary.EntryTransfers.Effects.OfType<Move>().SelectMany(move => move.SourceOwners.Owners).Any(owner => owner == transfer.Owner)
					&& facts.RestoresEntryTransfer)
				{
					errors.Add($"Outcome '{key}' cannot duplicate an entry transfer even when restoring a responsibility.");
					guaranteesValid = false;
				}
			}

			foreach (var postcondition in facts.GuaranteedPostconditions)
			{
				if (postcondition.RequiredDependencies.Intersects(outcomeInvalidated))
				{
					errors.Add($"Outcome '{key}' postcondition '{postcondition.Fact}' depends on invalidated facts.");
					guaranteesValid = false;
				}

				if (callbackWrites.Any(callbackOrigin => postcondition.Subjects.Paths.Any(callbackOrigin.Overlaps)))
				{
					errors.Add($"Outcome '{key}' postcondition '{postcondition.Fact}' is invalidated by reachable callback effects.");
					guaranteesValid = false;
				}

				if (aliasWidened)
				{
					errors.Add($"Outcome '{key}' postcondition '{postcondition.Fact}' cannot survive callback alias widening.");
					guaranteesValid = false;
				}

				if (summary.Trust.Authority == EffectTrustAuthority.ExplicitUnsafeContract)
				{
					errors.Add($"Outcome '{key}' guarantee '{postcondition.Fact}' cannot be published by an explicit unsafe contract.");
					guaranteesValid = false;
				}

				if (outcomeWrites.Any(origin => postcondition.Subjects.Paths.Any(origin.Overlaps))
					&& facts.AdditionalMayEffects.Effects.OfType<Invalidate>().Any())
				{
					guaranteesValid = false;
				}
			}

			var suppressed = key.Kind == EffectOutcomeKind.NonReturn;
			var result = new AnalyzedOutcome(key, facts, effectiveEffects, outcomeInvalidated, guaranteesValid, suppressed);
			analyzed.Add(result);
			if (key.Kind is EffectOutcomeKind.NormalReturn or EffectOutcomeKind.ResultVariant)
				ordinary.Add(result);
			else if (key.Kind == EffectOutcomeKind.ApprovedFailure)
				failures.Add(result);
			else if (key.Kind == EffectOutcomeKind.NonReturn)
				terminations.Add(result);
		}

		var allTerminate = !hasUncovered && outcomes.Count > 0
			&& outcomes.Keys.All(key => key.Kind == EffectOutcomeKind.NonReturn);
		var partition = new EffectOutcomePartition(analyzed.ToImmutable(), ordinary.ToImmutable(), failures.ToImmutable(),
			terminations.ToImmutable(), hasUncovered, allTerminate && errors.Count == 0, aliasWidened,
			common.Union(callbackResolution.Effects), invalidated, errors.ToImmutableArray());
		return new EffectValidationResult(errors.Count == 0, errors.ToImmutableArray(), partition);
	}

	internal static void RequireValid(EffectSummary? summary, EffectTrustContext? expected = null,
		bool requireExactCoverage = true, bool requireCompleteComposite = true)
	{
		Analyze(summary, expected, requireExactCoverage, requireCompleteComposite).RequireValid();
	}

	internal static CallbackResolution ResolveReachableCallbackEffects(EffectSummary summary)
	{
		var result = EffectSet.Empty;
		var widened = !summary.CallbackClosureComplete;
		foreach (var callback in summary.CallbackEffects)
		{
			var mayBeUnknown = callback.MayBeUnknown || callback.Target is not { IsValid: true }
				|| callback.Effects.IsEmpty && !callback.InvokedSynchronously
				|| callback.Retained || !callback.InvokedSynchronously;
			if (mayBeUnknown || callback.Effects.IsEmpty)
			{
				var origins = callback.AccessibleOrigins.IsEmpty ? summary.MayEffects.Effects.SelectMany(effect => effect.Targets.Paths).ToArray() : [];
				var accessible = callback.AccessibleOrigins.IsEmpty ? OriginSet.Of(origins) : callback.AccessibleOrigins;
				if (accessible.IsEmpty)
					accessible = OriginSet.Unknown;
				result = result.Union(new Unknown(accessible));
				widened = true;
			}

			result = result.Union(callback.Effects);
		}

		return new CallbackResolution(widened ? result.Union(new Unknown(AccessibleEffectOrigins(summary))) : result, widened);
	}

	internal sealed record CallbackResolution(EffectSet Effects, bool AliasWidened);

	private static OriginSet AccessibleEffectOrigins(EffectSummary summary)
	{
		var paths = summary.Inputs.Select(input => OriginPath.RootOnly(input.Root))
			.Concat(summary.EntryTransfers.Effects.SelectMany(effect => effect.Targets.Paths))
			.Concat(summary.MayEffects.Effects.SelectMany(effect => effect.Targets.Paths))
			.Concat(summary.Outcomes.Values.SelectMany(facts => facts.AdditionalMayEffects.Effects.SelectMany(effect => effect.Targets.Paths)))
			.Distinct().ToArray();
		return paths.Length == 0 ? OriginSet.Unknown : OriginSet.Of(paths);
	}

	private static bool ValidateOutcomeFacts(EffectSummary summary, OutcomeKey key, OutcomeFacts facts,
		List<string> errors, bool requireCompleteComposite)
	{
		var valid = true;
		if (!facts.IsClosed)
		{
			errors.Add($"Outcome '{key}' facts are not closed.");
			valid = false;
		}

		if (facts.ReturnValueFacts is CompositeResult composite)
		{
			if (!composite.IsClosed)
			{
				errors.Add($"Outcome '{key}' composite result is not closed.");
				valid = false;
			}

			if (!composite.HasCompleteCoverage && requireCompleteComposite)
			{
				errors.Add($"Outcome '{key}' composite result requires complete projection coverage with no unknown regions.");
				valid = false;
			}

			var owned = composite.OwnedTransfers;
			foreach (var transfer in owned)
			{
				if (!facts.OwnerTransfers.ContainsTransfer(transfer))
				{
					errors.Add($"Outcome '{key}' composite projection references unaccounted owner transfer '{transfer.Key}'.");
					valid = false;
				}
			}

			var borrowed = composite.BorrowedRetentions;
			foreach (var retention in borrowed)
			{
				if (facts.RetentionDependencies.Find(retention) is null && summary.RetentionDependencies.Find(retention) is null)
				{
					errors.Add($"Outcome '{key}' composite projection references unknown retention dependency '{retention.Key}'.");
					valid = false;
				}
			}

			var duplicateOwnership = composite.Projections
				.SelectMany(projection => projection.OwnedResources.Select(transfer => (projection.Projection, Transfer: transfer)))
				.GroupBy(item => item.Transfer).FirstOrDefault(group => group.Count() > 1);
			if (duplicateOwnership is not null)
			{
				errors.Add($"Outcome '{key}' composite result duplicates owner transfer '{duplicateOwnership.Key.Key}' across projections.");
				valid = false;
			}

			if (composite.ProvesProvenanceFree && composite.Projections.Any(projection => projection.Coverage != ProjectionCoverage.Complete))
			{
				errors.Add($"Outcome '{key}' composite provenance-free claim requires complete coverage for every projection.");
				valid = false;
			}
		}

		return valid;
	}

	private static void ValidateAgainstContext(EffectSummary summary, EffectTrustContext expected, List<string> errors)
	{
		if (!expected.IsClosed)
		{
			errors.Add("Effect trust expectation is incomplete.");
			return;
		}

		var trust = summary.Trust;
		if (trust.Subject != expected.ExpectedSubject)
			errors.Add("Effect trust subject or effective signature does not match the expected implementation.");
		if (trust.Artifact != expected.ExpectedArtifact)
			errors.Add("Effect trust artifact identity does not match the expected producer artifact.");
		if (!trust.TargetTriple.Equals(expected.TargetTriple, StringComparison.Ordinal)
			|| trust.PointerBytes != expected.PointerBytes || trust.AbiRevision != expected.AbiRevision)
			errors.Add("Effect trust target, ABI or pointer width does not match the expected boundary.");
		if (!trust.SemanticPolicyRevision.Equals(expected.SemanticPolicyRevision, StringComparison.Ordinal))
			errors.Add("Effect trust semantic policy revision is stale or foreign.");
		if (trust.EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision)
			errors.Add("Effect trust schema revision is incompatible.");
		if (!DependenciesEqual(trust.Dependencies, expected.ExpectedDependencies))
			errors.Add("Effect trust transitive dependency closure differs from the expected producer closure.");
		if (!RootEdgesEqual(trust.RootEdges, expected.ExpectedRootEdges))
			errors.Add("Effect trust root guarantee edges differ from the expected producer root edges.");
		if (!trust.RootEdges.IsDefaultOrEmpty)
		{
			var closure = EffectTrustClosure.Validate(trust.Subject, trust.Dependencies, trust.RootEdges);
			if (!closure.IsValid)
				errors.Add("Effect trust guarantee closure is not closed: " + string.Join("; ", closure.Errors));
		}
	}

	/// <summary>
	/// Canonical subject facts, when present, must agree with the artifact,
	/// target, ABI, schema, policy and authority evidence that bound them.
	/// </summary>
	private static bool ValidateSubjectCanonicalFields(EffectSummary summary)
	{
		var subject = summary.Subject;
		var trust = summary.Trust;
		var targetKey = trust.TargetTriple + "/" + trust.PointerBytes;
		var abiPlan = "abi-rev:" + trust.AbiRevision;
		if (subject.TargetKey is { } target && !string.Equals(target, targetKey, StringComparison.Ordinal))
			return false;
		if (subject.AbiPlanIdentity is { } abi && !string.Equals(abi, abiPlan, StringComparison.Ordinal))
			return false;
		if (subject.SemanticPolicyRevision is { } policy
			&& !string.Equals(policy, trust.SemanticPolicyRevision, StringComparison.Ordinal))
			return false;
		if (subject.EffectSchemaRevision is { } schema && schema != trust.EffectSchemaRevision)
			return false;
		if (subject.TrustAuthorityIdentity is { } authority
			&& !string.Equals(authority, trust.Authority.ToString(), StringComparison.Ordinal))
			return false;
		if (subject.Implementation is { } implementation)
		{
			var artifactBound = implementation.IsClosed
				&& string.Equals(implementation.TargetKey, targetKey, StringComparison.Ordinal)
				&& string.Equals(implementation.AbiPlanIdentity, abiPlan, StringComparison.Ordinal);
			if (!artifactBound)
				return false;
		}

		return true;
	}

	private static bool RootEdgesEqual(ImmutableArray<EffectDependencyEdge> left, ImmutableArray<EffectDependencyEdge> right)
	{
		if (left.IsDefault || right.IsDefault || left.Length != right.Length)
			return false;
		var orderedLeft = left.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);
		var orderedRight = right.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);
		return orderedLeft.SequenceEqual(orderedRight);
	}

	private static bool DependenciesEqual(ImmutableList<EffectDependencyRecord> left, ImmutableList<EffectDependencyRecord> right)
	{
		if (left.Count != right.Count)
			return false;
		var orderedLeft = left.OrderBy(item => item.PackageId, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.ClosureKey, StringComparer.Ordinal);
		var orderedRight = right.OrderBy(item => item.PackageId, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.ClosureKey, StringComparer.Ordinal);
		return orderedLeft.SequenceEqual(orderedRight);
	}

	private static EffectValidationResult Invalid(List<string> errors)
	{
		var partition = new EffectOutcomePartition([], [], [], [], true, false, false, EffectSet.Empty, DependencySet.Empty,
			errors.ToImmutableArray());
		return new EffectValidationResult(false, errors.ToImmutableArray(), partition);
	}
}
