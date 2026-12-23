using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Call-site substitution from callable-relative roots to actual evaluated
/// origins. Unresolved roots widen to accessible origins and remain Unknown;
/// they are never dropped or treated as disjoint.
/// </summary>
internal sealed class EffectSubstitutionMap
{
	private readonly ImmutableDictionary<RelativeOrigin, OriginSet> _bindings;

	private EffectSubstitutionMap(ImmutableDictionary<RelativeOrigin, OriginSet> bindings)
	{
		_bindings = bindings;
		AccessibleOrigins = OriginSet.From(bindings.Values.SelectMany(set => set.Paths), bindings.Values.Any(set => set.IsUnknown));
	}

	internal OriginSet AccessibleOrigins { get; }

	internal static EffectSubstitutionMap Empty { get; } = new(ImmutableDictionary<RelativeOrigin, OriginSet>.Empty);

	internal static EffectSubstitutionMap FromBindings(IEnumerable<KeyValuePair<RelativeOrigin, OriginSet>> bindings)
	{
		var builder = ImmutableDictionary.CreateBuilder<RelativeOrigin, OriginSet>();
		foreach (var pair in bindings)
		{
			if (!pair.Key.IsValid || pair.Value is null)
				throw new ArgumentException("Substitution bindings require valid roots and origin sets.");
			if (!builder.TryAdd(pair.Key, pair.Value))
				throw new ArgumentException($"Duplicate substitution binding for '{pair.Key}'.");
		}

		return new EffectSubstitutionMap(builder.ToImmutable());
	}

	internal static EffectSubstitutionMap FromCall(OriginSet receiver, IReadOnlyList<OriginSet> arguments)
	{
		var bindings = new List<KeyValuePair<RelativeOrigin, OriginSet>>();
		if (!receiver.IsEmpty || receiver.IsUnknown)
			bindings.Add(new(RelativeOrigin.ReceiverRoot(), receiver));

		for (var index = 0; index < arguments.Count; index++)
		{
			bindings.Add(new(RelativeOrigin.ParameterRoot(index, "arg" + index), arguments[index]));
		}

		return FromBindings(bindings);
	}

	internal bool TryResolve(RelativeOrigin root, out OriginSet origins)
	{
		if (_bindings.TryGetValue(root, out var found))
		{
			origins = found;
			return true;
		}

		origins = OriginSet.Empty;
		return false;
	}

	internal OriginSet Map(OriginSet relative)
	{
		ArgumentNullException.ThrowIfNull(relative);
		if (relative.IsUnknown)
			return OriginSet.From(AccessibleOrigins.Paths, true);

		var result = OriginSet.From(AccessibleOrigins.Paths, AccessibleOrigins.IsUnknown);
		foreach (var path in relative.Paths)
		{
			var projected = Map(path);
			result = result.Union(projected);
		}

		return result;
	}

	internal OriginSet Map(OriginPath relative)
	{
		if (!TryResolve(relative.Root, out var actual) || actual.IsUnknown)
			return OriginSet.From(AccessibleOrigins.Paths, true);

		if (actual.IsEmpty)
			return OriginSet.Unknown;

		var mapped = actual.Paths.Select(actualRoot =>
		{
			var path = actualRoot;
			foreach (var projection in relative.Projections)
			{
				path = path.Append(projection);
			}

			return path;
		});

		return OriginSet.From(mapped, actual.IsUnknown);
	}

	internal bool Aliases(RelativeOrigin left, RelativeOrigin right)
	{
		if (!TryResolve(left, out var leftOrigins) || !TryResolve(right, out var rightOrigins))
			return false;
		return leftOrigins.Overlaps(rightOrigins);
	}

	internal static Effect MapEffect(Effect effect, EffectSubstitutionMap map)
	{
		ArgumentNullException.ThrowIfNull(effect);
		ArgumentNullException.ThrowIfNull(map);
		return effect switch
		{
			Read read => new Read(map.Map(read.Places)),
			Write write => new Write(map.Map(write.Places)),
			Initialize initialize => new Initialize(map.Map(initialize.Places), initialize.Owner),
			Move move => move,
			Replace replace => new Replace(map.Map(replace.Places), replace.OldObligation, replace.NewObligation),
			Destroy destroy => destroy,
			Borrow borrow => new Borrow(map.Map(borrow.Places), borrow.Capability, borrow.BorrowIdentity),
			UseBorrow use => use,
			RetainOrEscape retain => retain,
			Invalidate invalidate => invalidate,
			Call call => MapCall(call, map),
			Unknown unknown => new Unknown(map.Map(unknown.ConservativeAccessibleOrigins)),
			_ => throw new ArgumentOutOfRangeException(nameof(effect), effect.GetType().Name)
		};
	}

	private static Effect MapCall(Call call, EffectSubstitutionMap map)
	{
		var mapped = map.Map(call.Target.Targets);
		if (mapped.IsUnknown)
			return new Unknown(mapped);
		return new Call(call.Target with { Targets = mapped }, call.Contract);
	}

	internal static EffectSet MapEffects(EffectSet effects, EffectSubstitutionMap map)
	{
		return EffectSet.From(effects.Effects.Select(effect => MapEffect(effect, map)));
	}

	internal static EffectSummary Instantiate(EffectSummary summary, EffectSubstitutionMap map)
	{
		ArgumentNullException.ThrowIfNull(summary);
		ArgumentNullException.ThrowIfNull(map);
		var outcomes = summary.Outcomes.ToImmutableDictionary(pair => pair.Key, pair => InstantiateFacts(pair.Value, map));
		var callbacks = summary.CallbackEffects.Select(callback => new CallbackEffectContract(
			callback.Target is null ? null : FirstOrOriginal(map.Map(callback.Target)),
			map.Map(callback.AccessibleOrigins),
			MapEffects(callback.Effects, map),
			callback.MayBeUnknown,
			callback.Retained,
			callback.InvokedSynchronously)).ToImmutableArray();
		var retention = RetentionDependencySet.From(summary.RetentionDependencies.Dependencies.Select(dependency =>
		{
			var mapped = map.Map(dependency.Origin);
			return new RetentionDependency(dependency.Id,
				mapped.Paths.FirstOrDefault() ?? dependency.Origin, dependency.AllowedBoundary);
		}));
		return summary with
		{
			EntryTransfers = MapEffects(summary.EntryTransfers, map),
			MayEffects = MapEffects(summary.MayEffects, map),
			Outcomes = outcomes,
			CallbackEffects = callbacks,
			RetentionDependencies = retention
		};
	}

	private static OutcomeFacts InstantiateFacts(OutcomeFacts facts, EffectSubstitutionMap map)
	{
		return facts with
		{
			AdditionalMayEffects = MapEffects(facts.AdditionalMayEffects, map),
			GuaranteedPostconditions = facts.GuaranteedPostconditions
				.Select(postcondition => postcondition with { Subjects = map.Map(postcondition.Subjects) }).ToImmutableArray()
		};
	}

	private static OriginPath? FirstOrOriginal(OriginSet mapped)
	{
		return mapped.Paths.FirstOrDefault();
	}
}

internal static class EffectSubstitution
{
	internal static EffectSummary Instantiate(EffectSummary summary, EffectSubstitutionMap map)
	{
		return EffectSubstitutionMap.Instantiate(summary, map);
	}

	internal static Effect Instantiate(Effect effect, EffectSubstitutionMap map)
	{
		return EffectSubstitutionMap.MapEffect(effect, map);
	}

	internal static EffectSet Instantiate(EffectSet effects, EffectSubstitutionMap map)
	{
		return EffectSubstitutionMap.MapEffects(effects, map);
	}
}
