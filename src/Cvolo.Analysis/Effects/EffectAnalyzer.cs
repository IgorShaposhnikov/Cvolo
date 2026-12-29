using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Result of effect-summary validation and all-outcome analysis.
/// </summary>
internal sealed record EffectValidationResult(bool IsValid, ImmutableArray<string> Errors, EffectOutcomePartition Partition)
{
	/// <summary>
	/// Throws when the summary validation produced any error.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The validation result is invalid.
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
/// Validates effect summary identity/trust and executes the all-outcome
/// algorithm: entry transfers once, callback effects before outcome
/// refinement, dependency invalidation before postconditions, strict coverage,
/// and independent failure/termination partitions without invented successors.
/// </summary>
internal static class EffectAnalyzer
{
	/// <summary>
	/// Validates effect summary identity and trust, then analyzes every feasible
	/// outcome end to end.
	/// </summary>
	/// <param name="summary">
	/// The summary to validate; a missing summary is rejected as absent.
	/// </param>
	/// <param name="expected">
	/// Optional expected trust context used to verify the summary binding.
	/// </param>
	/// <param name="requireExactCoverage">
	/// Whether incomplete outcome coverage must be reported as an error.
	/// </param>
	/// <param name="requireCompleteComposite">
	/// Whether composite results require complete projection coverage.
	/// </param>
	/// <returns>
	/// The validation result and the partitioned outcome analysis.
	/// </returns>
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
		{
			errors.Add("Effect summary is not closed or well-formed.");
		}

		if (summary.Subject is not null && summary.Trust is not null)
		{
			if (summary.Trust.Subject != summary.Subject)
			{
				errors.Add("Effect summary subject differs from its trust record subject.");
			}

			if (!summary.Trust.IsClosed)
			{
				errors.Add("Effect trust evidence is incomplete or unverified.");
			}

			if (HasIncompatibleTrustRevisions(summary.Trust))
			{
				errors.Add("Effect trust schema revision is incompatible.");
			}

			if (!ValidateSubjectCanonicalFields(summary))
			{
				errors.Add("Effect subject canonical implementation, target, ABI, policy, schema or authority identity disagrees with its trust record.");
			}

			if (summary.ThreadAuthorization.IsEstablished)
			{
				errors.Add("Thread authorization is not established by effect summaries or trust metadata.");
			}

			if (HasMismatchedArtifactTarget(summary.Trust))
			{
				errors.Add("Effect trust target or ABI pointer width disagrees with the artifact identity.");
			}

			if (HasMismatchedProofDigest(summary))
			{
				errors.Add("Effect summary fact digest does not match the bound trust record.");
			}

			if (expected is not null)
			{
				ValidateAgainstContext(summary, expected, errors);
			}
		}

		var outcomes = summary.Outcomes ?? ImmutableDictionary<OutcomeKey, OutcomeFacts>.Empty;
		var coverage = summary.OutcomeCoverage ?? EffectOutcomeCoverage.Partial();
		var hasUncovered = HasUncoveredOutcomes(coverage, outcomes);
		if (requireExactCoverage && hasUncovered)
		{
			errors.Add("Effect summary outcome coverage is incomplete; missing outcomes cannot establish nonreturn, purity or absence of failure.");
		}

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
			{
				guaranteesValid = false;
			}

			foreach (var transfer in facts.OwnerTransfers.Transfers)
			{
				var hasEntryTransferForOwner = summary.EntryTransfers.Effects
					.OfType<Move>()
					.SelectMany(move => move.SourceOwners.Owners)
					.Any(owner => owner == transfer.Owner);
				if (hasEntryTransferForOwner && !facts.RestoresEntryTransfer)
				{
					errors.Add($"Outcome '{key}' duplicates an entry owner transfer for '{transfer.Owner}'.");
					guaranteesValid = false;
				}

				if (hasEntryTransferForOwner && facts.RestoresEntryTransfer)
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

				if (summary.Trust?.Authority == EffectTrustAuthority.ExplicitUnsafeContract)
				{
					errors.Add($"Outcome '{key}' guarantee '{postcondition.Fact}' cannot be published by an explicit unsafe contract.");
					guaranteesValid = false;
				}

				if (IsPostconditionInvalidatedByWrite(postcondition, outcomeWrites, facts))
				{
					guaranteesValid = false;
				}
			}

			var suppressed = key.Kind == EffectOutcomeKind.NonReturn;
			var result = new AnalyzedOutcome(key, facts, effectiveEffects, outcomeInvalidated, guaranteesValid, suppressed);
			analyzed.Add(result);

			if (key.Kind is EffectOutcomeKind.NormalReturn or EffectOutcomeKind.ResultVariant)
			{
				ordinary.Add(result);
			}
			else if (key.Kind == EffectOutcomeKind.ApprovedFailure)
			{
				failures.Add(result);
			}
			else if (key.Kind == EffectOutcomeKind.NonReturn)
			{
				terminations.Add(result);
			}
		}

		var allTerminate = AreAllOutcomesNonReturn(hasUncovered, outcomes);
		var partition = new EffectOutcomePartition(
			analyzed.ToImmutable(),
			ordinary.ToImmutable(),
			failures.ToImmutable(),
			terminations.ToImmutable(),
			hasUncovered,
			allTerminate && errors.Count == 0,
			aliasWidened,
			common.Union(callbackResolution.Effects),
			invalidated,
			errors.ToImmutableArray());

		return new EffectValidationResult(errors.Count == 0, errors.ToImmutableArray(), partition);
	}

	/// <summary>
	/// Analyzes a summary and throws when the resulting validation has errors.
	/// </summary>
	/// <param name="summary">
	/// The summary to validate.
	/// </param>
	/// <param name="expected">
	/// Optional expected trust context used to verify the summary binding.
	/// </param>
	/// <param name="requireExactCoverage">
	/// Whether incomplete outcome coverage must be reported as an error.
	/// </param>
	/// <param name="requireCompleteComposite">
	/// Whether composite results require complete projection coverage.
	/// </param>
	/// <exception cref="InvalidOperationException">
	/// The summary validation failed.
	/// </exception>
	internal static void RequireValid(EffectSummary? summary, EffectTrustContext? expected = null,
		bool requireExactCoverage = true, bool requireCompleteComposite = true)
	{
		Analyze(summary, expected, requireExactCoverage, requireCompleteComposite).RequireValid();
	}

	/// <summary>
	/// Resolves callback effects into the conservative reachable effect set.
	/// </summary>
	/// <param name="summary">
	/// The summary whose callbacks are resolved; read but not mutated.
	/// </param>
	/// <returns>
	/// The resolved callback effects and whether alias widening occurred.
	/// </returns>
	internal static CallbackResolution ResolveReachableCallbackEffects(EffectSummary summary)
	{
		var result = EffectSet.Empty;
		var widened = !summary.CallbackClosureComplete;

		foreach (var callback in summary.CallbackEffects)
		{
			var mayBeUnknown = MayWidenCallback(callback);
			if (mayBeUnknown || callback.Effects.IsEmpty)
			{
				var origins = callback.AccessibleOrigins.IsEmpty
					? summary.MayEffects.Effects
						.SelectMany(effect => effect.Targets.Paths)
						.ToArray()
					: [];
				var accessible = callback.AccessibleOrigins.IsEmpty
					? OriginSet.Of(origins)
					: callback.AccessibleOrigins;
				if (accessible.IsEmpty)
				{
					accessible = OriginSet.Unknown;
				}

				result = result.Union(new Unknown(accessible));
				widened = true;
			}

			result = result.Union(callback.Effects);
		}

		var resolved = widened
			? result.Union(new Unknown(AccessibleEffectOrigins(summary)))
			: result;

		return new CallbackResolution(resolved, widened);
	}

	/// <summary>
	/// Resolved reachable callback effects and whether alias widening applied.
	/// </summary>
	internal sealed record CallbackResolution(EffectSet Effects, bool AliasWidened);

	/// <summary>
	/// Checks whether a callback contract may widen into an unknown effect.
	/// </summary>
	/// <param name="callback">
	/// The callback contract to classify; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the callback target, retention or synchronous
	/// invocation leaves the reachable effect uncertain.
	/// </returns>
	private static bool MayWidenCallback(CallbackEffectContract callback)
	{
		if (callback.MayBeUnknown)
		{
			return true;
		}

		if (callback.Target is not { IsValid: true })
		{
			return true;
		}

		if (callback.Effects.IsEmpty && !callback.InvokedSynchronously)
		{
			return true;
		}

		if (callback.Retained)
		{
			return true;
		}

		return !callback.InvokedSynchronously;
	}

	/// <summary>
	/// Checks whether trust record and effect schema revisions are compatible.
	/// </summary>
	/// <param name="trust">
	/// The trust evidence to inspect; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when either revision disagrees with the current revision.
	/// </returns>
	private static bool HasIncompatibleTrustRevisions(EffectTrustEvidence trust)
	{
		if (trust.RecordVersion != EffectTrustEvidence.CurrentRecordVersion)
		{
			return true;
		}

		return trust.EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision;
	}

	/// <summary>
	/// Checks whether the artifact identity disagrees with the trust target facts.
	/// </summary>
	/// <param name="trust">
	/// The trust evidence to inspect; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the target triple or pointer width differs.
	/// </returns>
	private static bool HasMismatchedArtifactTarget(EffectTrustEvidence trust)
	{
		if (!trust.Artifact.TargetTriple.Equals(trust.TargetTriple, StringComparison.Ordinal))
		{
			return true;
		}

		return trust.Artifact.PointerBytes != trust.PointerBytes;
	}

	/// <summary>
	/// Checks whether the bound proof digest is malformed or disagrees with the summary.
	/// </summary>
	/// <param name="summary">
	/// The summary whose bound trust digest is verified.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the digest is not closed or does not match the facts.
	/// </returns>
	private static bool HasMismatchedProofDigest(EffectSummary summary)
	{
		if (!EffectTrustEvidence.IsDigest(summary.Trust.ProofDigest))
		{
			return true;
		}

		return summary.Trust.ProofDigest != EffectCanonical.FactDigest(summary);
	}

	/// <summary>
	/// Checks whether declared coverage leaves any feasible outcome uncovered.
	/// </summary>
	/// <param name="coverage">
	/// The declared outcome coverage.
	/// </param>
	/// <param name="outcomes">
	/// The declared outcome facts.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when coverage is partial, lists uncovered keys or is empty.
	/// </returns>
	private static bool HasUncoveredOutcomes(EffectOutcomeCoverage coverage, ImmutableDictionary<OutcomeKey, OutcomeFacts> outcomes)
	{
		if (!coverage.IsExhaustive)
		{
			return true;
		}

		if (!coverage.Uncovered.IsDefaultOrEmpty)
		{
			return true;
		}

		return outcomes.IsEmpty;
	}

	/// <summary>
	/// Checks whether an outcome postcondition is invalidated by its write effects
	/// when additional invalidations are also present.
	/// </summary>
	/// <param name="postcondition">
	/// The guaranteed postcondition to check.
	/// </param>
	/// <param name="outcomeWrites">
	/// The origins written or destroyed by the outcome.
	/// </param>
	/// <param name="facts">
	/// The outcome facts supplying additional may effects.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a write overlaps the postcondition subjects and
	/// the outcome also carries an explicit invalidation.
	/// </returns>
	private static bool IsPostconditionInvalidatedByWrite(Postcondition postcondition,
		ImmutableArray<OriginPath> outcomeWrites, OutcomeFacts facts)
	{
		if (!outcomeWrites.Any(origin => postcondition.Subjects.Paths.Any(origin.Overlaps)))
		{
			return false;
		}

		return facts.AdditionalMayEffects.Effects
			.OfType<Invalidate>()
			.Any();
	}

	/// <summary>
	/// Checks whether a summary has complete coverage and only non-return outcomes.
	/// </summary>
	/// <param name="hasUncovered">
	/// Whether any outcome coverage is missing.
	/// </param>
	/// <param name="outcomes">
	/// The declared outcome facts.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when coverage is present and every outcome is non-returning.
	/// </returns>
	private static bool AreAllOutcomesNonReturn(bool hasUncovered, ImmutableDictionary<OutcomeKey, OutcomeFacts> outcomes)
	{
		if (hasUncovered)
		{
			return false;
		}

		if (outcomes.Count == 0)
		{
			return false;
		}

		return outcomes.Keys.All(key => key.Kind == EffectOutcomeKind.NonReturn);
	}

	/// <summary>
	/// Computes the conservative accessible origins of all summary effects and inputs.
	/// </summary>
	/// <param name="summary">
	/// The summary whose accessible origins are collected.
	/// </param>
	/// <returns>
	/// An unknown set when no origin paths exist; otherwise the finite path set.
	/// </returns>
	private static OriginSet AccessibleEffectOrigins(EffectSummary summary)
	{
		var paths = summary.Inputs
			.Select(input => OriginPath.RootOnly(input.Root))
			.Concat(summary.EntryTransfers.Effects.SelectMany(effect => effect.Targets.Paths))
			.Concat(summary.MayEffects.Effects.SelectMany(effect => effect.Targets.Paths))
			.Concat(summary.Outcomes.Values.SelectMany(
				facts => facts.AdditionalMayEffects.Effects.SelectMany(effect => effect.Targets.Paths)))
			.Distinct()
			.ToArray();

		return paths.Length == 0 ? OriginSet.Unknown : OriginSet.Of(paths);
	}

	/// <summary>
	/// Validates outcome facts, including composite projection ownership and coverage.
	/// </summary>
	/// <param name="summary">
	/// The owning summary supplying summary-level retention dependencies.
	/// </param>
	/// <param name="key">
	/// The outcome key used in diagnostic messages.
	/// </param>
	/// <param name="facts">
	/// The outcome facts to validate; read but not mutated.
	/// </param>
	/// <param name="errors">
	/// The error list receiving validation diagnostics.
	/// </param>
	/// <param name="requireCompleteComposite">
	/// Whether composite results require complete projection coverage.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when all outcome facts are valid.
	/// </returns>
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
				.GroupBy(item => item.Transfer)
				.FirstOrDefault(group => group.Count() > 1);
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

	/// <summary>
	/// Validates a summary and its trust record against an expected trust context.
	/// </summary>
	/// <param name="summary">
	/// The summary whose trust binding is validated.
	/// </param>
	/// <param name="expected">
	/// The expected trust context to compare against.
	/// </param>
	/// <param name="errors">
	/// The error list receiving validation diagnostics.
	/// </param>
	private static void ValidateAgainstContext(EffectSummary summary, EffectTrustContext expected, List<string> errors)
	{
		if (!expected.IsClosed)
		{
			errors.Add("Effect trust expectation is incomplete.");

			return;
		}

		var trust = summary.Trust;
		if (trust.Subject != expected.ExpectedSubject)
		{
			errors.Add("Effect trust subject or effective signature does not match the expected implementation.");
		}

		if (trust.Artifact != expected.ExpectedArtifact)
		{
			errors.Add("Effect trust artifact identity does not match the expected producer artifact.");
		}

		if (HasMismatchedExpectedTarget(trust, expected))
		{
			errors.Add("Effect trust target, ABI or pointer width does not match the expected boundary.");
		}

		if (!trust.SemanticPolicyRevision.Equals(expected.SemanticPolicyRevision, StringComparison.Ordinal))
		{
			errors.Add("Effect trust semantic policy revision is stale or foreign.");
		}

		if (trust.EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision)
		{
			errors.Add("Effect trust schema revision is incompatible.");
		}

		if (!DependenciesEqual(trust.Dependencies, expected.ExpectedDependencies))
		{
			errors.Add("Effect trust transitive dependency closure differs from the expected producer closure.");
		}

		if (!RootEdgesEqual(trust.RootEdges, expected.ExpectedRootEdges))
		{
			errors.Add("Effect trust root guarantee edges differ from the expected producer root edges.");
		}

		if (!trust.RootEdges.IsDefaultOrEmpty)
		{
			var closure = EffectTrustClosure.Validate(trust.Subject, trust.Dependencies, trust.RootEdges);
			if (!closure.IsValid)
			{
				var message = "Effect trust guarantee closure is not closed: " + string.Join("; ", closure.Errors);
				errors.Add(message);
			}
		}
	}

	/// <summary>
	/// Checks whether the trust target, pointer width or ABI revision differs
	/// from the expected boundary context.
	/// </summary>
	/// <param name="trust">
	/// The trust evidence to inspect; read but not mutated.
	/// </param>
	/// <param name="expected">
	/// The expected boundary context.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when any expected target fact disagrees.
	/// </returns>
	private static bool HasMismatchedExpectedTarget(EffectTrustEvidence trust, EffectTrustContext expected)
	{
		if (!trust.TargetTriple.Equals(expected.TargetTriple, StringComparison.Ordinal))
		{
			return true;
		}

		if (trust.PointerBytes != expected.PointerBytes)
		{
			return true;
		}

		return trust.AbiRevision != expected.AbiRevision;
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

		if (subject.TargetKey is { } target)
		{
			if (!string.Equals(target, targetKey, StringComparison.Ordinal))
			{
				return false;
			}
		}

		if (subject.AbiPlanIdentity is { } abi)
		{
			if (!string.Equals(abi, abiPlan, StringComparison.Ordinal))
			{
				return false;
			}
		}

		if (subject.SemanticPolicyRevision is { } policy)
		{
			if (!string.Equals(policy, trust.SemanticPolicyRevision, StringComparison.Ordinal))
			{
				return false;
			}
		}

		if (subject.EffectSchemaRevision is { } schema && schema != trust.EffectSchemaRevision)
		{
			return false;
		}

		if (subject.TrustAuthorityIdentity is { } authority)
		{
			if (!string.Equals(authority, trust.Authority.ToString(), StringComparison.Ordinal))
			{
				return false;
			}
		}

		if (subject.Implementation is { } implementation)
		{
			if (!implementation.IsClosed)
			{
				return false;
			}

			if (!string.Equals(implementation.TargetKey, targetKey, StringComparison.Ordinal))
			{
				return false;
			}

			if (!string.Equals(implementation.AbiPlanIdentity, abiPlan, StringComparison.Ordinal))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Checks whether two root edge collections contain the same edges in any order.
	/// </summary>
	/// <param name="left">
	/// The first root edge collection.
	/// </param>
	/// <param name="right">
	/// The second root edge collection.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both collections are defined and contain the
	/// same edges after deterministic ordering.
	/// </returns>
	private static bool RootEdgesEqual(ImmutableArray<EffectDependencyEdge> left, ImmutableArray<EffectDependencyEdge> right)
	{
		if (left.IsDefault || right.IsDefault || left.Length != right.Length)
		{
			return false;
		}

		var orderedLeft = left
			.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);
		var orderedRight = right
			.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);

		return orderedLeft.SequenceEqual(orderedRight);
	}

	/// <summary>
	/// Checks whether two dependency closures contain the same records in any order.
	/// </summary>
	/// <param name="left">
	/// The first dependency closure.
	/// </param>
	/// <param name="right">
	/// The second dependency closure.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both closures contain the same records after
	/// deterministic ordering.
	/// </returns>
	private static bool DependenciesEqual(ImmutableList<EffectDependencyRecord> left, ImmutableList<EffectDependencyRecord> right)
	{
		if (left.Count != right.Count)
		{
			return false;
		}

		var orderedLeft = left
			.OrderBy(item => item.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(item => item.ClosureKey, StringComparer.Ordinal);
		var orderedRight = right
			.OrderBy(item => item.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(item => item.ClosureKey, StringComparer.Ordinal);

		return orderedLeft.SequenceEqual(orderedRight);
	}

	/// <summary>
	/// Builds the rejected validation result for an absent summary.
	/// </summary>
	/// <param name="errors">
	/// The errors explaining why the summary was rejected.
	/// </param>
	/// <returns>
	/// An invalid validation result with an empty partition.
	/// </returns>
	private static EffectValidationResult Invalid(List<string> errors)
	{
		var partition = new EffectOutcomePartition(
			[],
			[],
			[],
			[],
			true,
			false,
			false,
			EffectSet.Empty,
			DependencySet.Empty,
			errors.ToImmutableArray());

		return new EffectValidationResult(false, errors.ToImmutableArray(), partition);
	}
}
