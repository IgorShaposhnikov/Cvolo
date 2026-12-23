using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Sequential composition and branch joins over effect summaries. Composition
/// preserves source order, never applies a later operation after a nonreturning
/// path, unions may effects and keeps only guarantees proven on every join path.
/// </summary>
internal static class EffectComposition
{
	internal static EffectSet SequenceEffects(EffectSet first, EffectSet second)
	{
		ArgumentNullException.ThrowIfNull(first);
		ArgumentNullException.ThrowIfNull(second);
		return first.Union(second);
	}

	internal static EffectSummary Sequence(EffectSummary first, EffectSummary second)
	{
		ArgumentNullException.ThrowIfNull(first);
		ArgumentNullException.ThrowIfNull(second);
		var outcomes = ImmutableDictionary.CreateBuilder<OutcomeKey, OutcomeFacts>();
		var secondOrdinary = second.Outcomes.Where(pair => pair.Key.IsOrdinaryReturn).ToArray();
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
				var combinedKey = next.Key.Kind == EffectOutcomeKind.NormalReturn && key.Kind == EffectOutcomeKind.NormalReturn
					? OutcomeKey.NormalReturn : next.Key;
				var combined = facts with
				{
					AdditionalMayEffects = facts.AdditionalMayEffects.Union(next.Value.AdditionalMayEffects),
					GuaranteedPostconditions = facts.GuaranteedPostconditions.Concat(next.Value.GuaranteedPostconditions).Distinct().ToImmutableArray(),
					OwnerTransfers = OwnerTransferSet.From(facts.OwnerTransfers.Transfers.Concat(next.Value.OwnerTransfers.Transfers)
						.GroupBy(transfer => transfer.Transfer.Key, StringComparer.Ordinal).Select(group => group.First())),
					RetentionDependencies = RetentionDependencySet.From(facts.RetentionDependencies.Dependencies
						.Concat(next.Value.RetentionDependencies.Dependencies)
						.GroupBy(dependency => dependency.Id.Key, StringComparer.Ordinal).Select(group => group.First())),
					DispositionFacts = facts.DispositionFacts.Concat(next.Value.DispositionFacts).Distinct().ToImmutableArray(),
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
			CallbackEffects = first.CallbackEffects.Concat(second.CallbackEffects).ToImmutableArray(),
			CallbackClosureComplete = first.CallbackClosureComplete && second.CallbackClosureComplete,
			RetentionDependencies = RetentionDependencySet.From(first.RetentionDependencies.Dependencies
				.Concat(second.RetentionDependencies.Dependencies)
				.GroupBy(dependency => dependency.Id.Key, StringComparer.Ordinal).Select(group => group.First())),
			Termination = second.Termination
		};
	}

	internal static EffectSummary Join(IReadOnlyList<EffectSummary> inputs)
	{
		ArgumentNullException.ThrowIfNull(inputs);
		if (inputs.Count == 0)
			throw new ArgumentException("At least one effect summary is required for a join.", nameof(inputs));

		var first = inputs[0];
		var commonKeys = inputs.Skip(1)
			.Aggregate(first.Outcomes.Keys.ToImmutableHashSet(), (current, next) => current.Intersect(next.Outcomes.Keys))
			.OrderBy(key => key.ToString(), StringComparer.Ordinal)
			.ToArray();
		var outcomes = ImmutableDictionary.CreateBuilder<OutcomeKey, OutcomeFacts>();
		foreach (var key in commonKeys)
		{
			var facts = inputs.Select(summary => summary.Outcomes[key]).ToArray();
			outcomes[key] = new OutcomeFacts(
				EffectSet.From(facts.SelectMany(fact => fact.AdditionalMayEffects.Effects)),
				facts[0].GuaranteedPostconditions.Where(postcondition => facts.Skip(1).All(fact => fact.GuaranteedPostconditions.Contains(postcondition))).ToImmutableArray(),
				facts.All(fact => fact.ReturnValueFacts.Equals(facts[0].ReturnValueFacts)) ? facts[0].ReturnValueFacts : NoValue.Instance,
				OwnerTransferSet.From(facts[0].OwnerTransfers.Transfers.Where(transfer => facts.Skip(1).All(fact => fact.OwnerTransfers.ContainsTransfer(transfer.Transfer)))),
				RetentionDependencySet.From(facts[0].RetentionDependencies.Dependencies.Where(dependency => facts.Skip(1).All(fact => fact.RetentionDependencies.Find(dependency.Id) is not null))),
				facts[0].DispositionFacts.Where(disposition => facts.Skip(1).All(fact => fact.DispositionFacts.Contains(disposition))).ToImmutableArray(),
				facts.All(fact => fact.ApprovedFailureEdge == facts[0].ApprovedFailureEdge) ? facts[0].ApprovedFailureEdge : null,
				facts.All(fact => fact.RestoresEntryTransfer));
		}

		var mayEffects = EffectSet.From(inputs.SelectMany(summary => summary.MayEffects.Effects));
		var entry = EffectSet.From(inputs.SelectMany(summary => summary.EntryTransfers.Effects));
		var callbacks = inputs.SelectMany(summary => summary.CallbackEffects)
			.GroupBy(callback => callback.ToString(), StringComparer.Ordinal).Select(group => group.First()).ToImmutableArray();
		var retention = RetentionDependencySet.From(inputs.SelectMany(summary => summary.RetentionDependencies.Dependencies)
			.GroupBy(dependency => dependency.Id.Key, StringComparer.Ordinal).Select(group => group.First()));
		var coverage = inputs.All(summary => summary.OutcomeCoverage.IsExhaustive)
			? EffectOutcomeCoverage.Complete
			: EffectOutcomeCoverage.Partial(commonKeys.Where(key => !first.Outcomes.ContainsKey(key)).ToArray());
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
}
