using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Sequential composition and branch joins over effect summaries. Composition
/// preserves source order, never applies a later operation after a nonreturning
/// path, unions may effects and keeps only guarantees proven on every join path.
/// </summary>
internal static class EffectComposition
{
	/// <summary>
	/// Combines the may effects of two sequentially executed operations.
	/// </summary>
	/// <param name="first">
	/// The may effects of the first operation.
	/// </param>
	/// <param name="second">
	/// The may effects of the second operation.
	/// </param>
	/// <returns>
	/// The union of both effect sets in deterministic order.
	/// </returns>
	internal static EffectSet SequenceEffects(EffectSet first, EffectSet second)
	{
		ArgumentNullException.ThrowIfNull(first);
		ArgumentNullException.ThrowIfNull(second);

		return first.Union(second);
	}

	/// <summary>
	/// Composes two summaries sequentially so the second operation runs only on
	/// ordinary returns of the first.
	/// </summary>
	/// <param name="first">
	/// The summary of the operation that executes first.
	/// </param>
	/// <param name="second">
	/// The summary of the operation that executes after an ordinary return.
	/// </param>
	/// <returns>
	/// A summary preserving source order and retaining non-returning paths unchanged.
	/// </returns>
	internal static EffectSummary Sequence(EffectSummary first, EffectSummary second)
	{
		ArgumentNullException.ThrowIfNull(first);
		ArgumentNullException.ThrowIfNull(second);
		var outcomes = ImmutableDictionary.CreateBuilder<OutcomeKey, OutcomeFacts>();
		var secondOrdinary = second.Outcomes
			.Where(pair => pair.Key.IsOrdinaryReturn)
			.ToArray();

		foreach (var pair in first.Outcomes)
		{
			var key = pair.Key;
			var facts = pair.Value;

			if (key.Kind == EffectOutcomeKind.NonReturn)
			{
				outcomes[key] = facts;

				continue;
			}

			if (key.Kind == EffectOutcomeKind.ApprovedFailure)
			{
				outcomes[key] = facts;

				continue;
			}

			foreach (var next in secondOrdinary)
			{
				var isNormalReturn = next.Key.Kind == EffectOutcomeKind.NormalReturn
					&& key.Kind == EffectOutcomeKind.NormalReturn;
				var combinedKey = isNormalReturn ? OutcomeKey.NormalReturn : next.Key;
				var combined = facts with
				{
					AdditionalMayEffects = facts.AdditionalMayEffects.Union(next.Value.AdditionalMayEffects),
					GuaranteedPostconditions = facts.GuaranteedPostconditions
						.Concat(next.Value.GuaranteedPostconditions)
						.Distinct()
						.ToImmutableArray(),
					OwnerTransfers = OwnerTransferSet.From(
						facts.OwnerTransfers.Transfers
							.Concat(next.Value.OwnerTransfers.Transfers)
							.GroupBy(transfer => transfer.Transfer.Key, StringComparer.Ordinal)
							.Select(group => group.First())),
					RetentionDependencies = RetentionDependencySet.From(
						facts.RetentionDependencies.Dependencies
							.Concat(next.Value.RetentionDependencies.Dependencies)
							.GroupBy(dependency => dependency.Id.Key, StringComparer.Ordinal)
							.Select(group => group.First())),
					DispositionFacts = facts.DispositionFacts
						.Concat(next.Value.DispositionFacts)
						.Distinct()
						.ToImmutableArray(),
					ReturnValueFacts = next.Value.ReturnValueFacts,
					ApprovedFailureEdge = next.Value.ApprovedFailureEdge
				};
				outcomes[combinedKey] = combined;
			}
		}

		return first with
		{
			EntryTransfers = first.EntryTransfers,
			MayEffects = first.MayEffects.Union(second.EntryTransfers).Union(second.MayEffects),
			Outcomes = outcomes.ToImmutable(),
			CallbackEffects = first.CallbackEffects
				.Concat(second.CallbackEffects)
				.ToImmutableArray(),
			CallbackClosureComplete = first.CallbackClosureComplete && second.CallbackClosureComplete,
			RetentionDependencies = RetentionDependencySet.From(
				first.RetentionDependencies.Dependencies
					.Concat(second.RetentionDependencies.Dependencies)
					.GroupBy(dependency => dependency.Id.Key, StringComparer.Ordinal)
					.Select(group => group.First())),
			Termination = second.Termination
		};
	}

	/// <summary>
	/// Joins summaries across branch paths, keeping only facts proven on every path.
	/// </summary>
	/// <param name="inputs">
	/// The branch summaries to join; must contain at least one summary.
	/// </param>
	/// <returns>
	/// A summary over the common outcome keys with intersected guarantees and
	/// unioned may effects.
	/// </returns>
	/// <exception cref="ArgumentException">
	/// <paramref name="inputs"/> is empty.
	/// </exception>
	internal static EffectSummary Join(IReadOnlyList<EffectSummary> inputs)
	{
		ArgumentNullException.ThrowIfNull(inputs);

		if (inputs.Count == 0)
		{
			throw new ArgumentException("At least one effect summary is required for a join.", nameof(inputs));
		}

		var first = inputs[0];
		var commonKeys = inputs
			.Skip(1)
			.Aggregate(
				first.Outcomes.Keys.ToImmutableHashSet(),
				(current, next) => current.Intersect(next.Outcomes.Keys))
			.OrderBy(key => key.ToString(), StringComparer.Ordinal)
			.ToArray();
		var outcomes = ImmutableDictionary.CreateBuilder<OutcomeKey, OutcomeFacts>();

		foreach (var key in commonKeys)
		{
			var facts = inputs
				.Select(summary => summary.Outcomes[key])
				.ToArray();
			var postconditions = facts[0].GuaranteedPostconditions
				.Where(postcondition => AllRemainingMatch(
					facts,
					fact => fact.GuaranteedPostconditions.Contains(postcondition)))
				.ToImmutableArray();
			var returnValueFacts = facts.All(fact => fact.ReturnValueFacts.Equals(facts[0].ReturnValueFacts))
				? facts[0].ReturnValueFacts
				: NoValue.Instance;
			var ownerTransfers = OwnerTransferSet.From(
				facts[0].OwnerTransfers.Transfers
					.Where(transfer => AllRemainingMatch(
						facts,
						fact => fact.OwnerTransfers.ContainsTransfer(transfer.Transfer))));
			var retentionDependencies = RetentionDependencySet.From(
				facts[0].RetentionDependencies.Dependencies
					.Where(dependency => AllRemainingMatch(
						facts,
						fact => fact.RetentionDependencies.Find(dependency.Id) is not null)));
			var dispositionFacts = facts[0].DispositionFacts
				.Where(disposition => AllRemainingMatch(facts, fact => fact.DispositionFacts.Contains(disposition)))
				.ToImmutableArray();
			var approvedFailureEdge = facts.All(fact => fact.ApprovedFailureEdge == facts[0].ApprovedFailureEdge)
				? facts[0].ApprovedFailureEdge
				: null;

			outcomes[key] = new OutcomeFacts(
				EffectSet.From(facts.SelectMany(fact => fact.AdditionalMayEffects.Effects)),
				postconditions,
				returnValueFacts,
				ownerTransfers,
				retentionDependencies,
				dispositionFacts,
				approvedFailureEdge,
				facts.All(fact => fact.RestoresEntryTransfer));
		}

		var mayEffects = EffectSet.From(inputs.SelectMany(summary => summary.MayEffects.Effects));
		var entry = EffectSet.From(inputs.SelectMany(summary => summary.EntryTransfers.Effects));
		var callbacks = inputs
			.SelectMany(summary => summary.CallbackEffects)
			.GroupBy(callback => callback.ToString(), StringComparer.Ordinal)
			.Select(group => group.First())
			.ToImmutableArray();
		var retention = RetentionDependencySet.From(
			inputs
				.SelectMany(summary => summary.RetentionDependencies.Dependencies)
				.GroupBy(dependency => dependency.Id.Key, StringComparer.Ordinal)
				.Select(group => group.First()));
		var uncoveredKeys = commonKeys
			.Where(key => !first.Outcomes.ContainsKey(key))
			.ToArray();
		var coverage = inputs.All(summary => summary.OutcomeCoverage.IsExhaustive)
			? EffectOutcomeCoverage.Complete
			: EffectOutcomeCoverage.Partial(uncoveredKeys);

		return first with
		{
			EntryTransfers = entry,
			MayEffects = mayEffects,
			Outcomes = outcomes.ToImmutable(),
			CallbackEffects = callbacks,
			CallbackClosureComplete = inputs.All(summary => summary.CallbackClosureComplete),
			RetentionDependencies = retention,
			OutcomeCoverage = coverage
		};
	}

	/// <summary>
	/// Checks whether every branch after the first satisfies a predicate.
	/// </summary>
	/// <param name="facts">
	/// The branch facts; the first branch is the baseline and skipped.
	/// </param>
	/// <param name="matches">
	/// The predicate each remaining branch must satisfy.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when every remaining branch matches; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool AllRemainingMatch(OutcomeFacts[] facts, Func<OutcomeFacts, bool> matches)
	{
		return facts
			.Skip(1)
			.All(matches);
	}
}
