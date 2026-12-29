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

	/// <summary>
	/// Creates a substitution map over validated unique root bindings.
	/// </summary>
	/// <param name="bindings">
	/// The immutable root-to-origin bindings.
	/// </param>
	private EffectSubstitutionMap(ImmutableDictionary<RelativeOrigin, OriginSet> bindings)
	{
		_bindings = bindings;
		AccessibleOrigins = OriginSet.From(
			bindings.Values.SelectMany(set => set.Paths),
			bindings.Values.Any(set => set.IsUnknown));
	}

	internal OriginSet AccessibleOrigins { get; }

	internal static EffectSubstitutionMap Empty { get; } = new(ImmutableDictionary<RelativeOrigin, OriginSet>.Empty);

	/// <summary>
	/// Creates a substitution map after rejecting invalid roots and duplicate keys.
	/// </summary>
	/// <param name="bindings">
	/// The root-to-origin bindings to validate and materialize.
	/// </param>
	/// <returns>
	/// An immutable substitution map with precomputed accessible origins.
	/// </returns>
	/// <exception cref="ArgumentException">
	/// A binding has an invalid root, a missing origin set, or a duplicate root.
	/// </exception>
	internal static EffectSubstitutionMap FromBindings(IEnumerable<KeyValuePair<RelativeOrigin, OriginSet>> bindings)
	{
		var builder = ImmutableDictionary.CreateBuilder<RelativeOrigin, OriginSet>();

		foreach (var pair in bindings)
		{
			if (!pair.Key.IsValid || pair.Value is null)
			{
				throw new ArgumentException("Substitution bindings require valid roots and origin sets.");
			}

			if (!builder.TryAdd(pair.Key, pair.Value))
			{
				throw new ArgumentException($"Duplicate substitution binding for '{pair.Key}'.");
			}
		}

		return new EffectSubstitutionMap(builder.ToImmutable());
	}

	/// <summary>
	/// Builds the call-site substitution map from a receiver and argument origin sets.
	/// </summary>
	/// <param name="receiver">
	/// The evaluated receiver origins; omitted when the receiver has no origins.
	/// </param>
	/// <param name="arguments">
	/// The evaluated argument origin sets in parameter order.
	/// </param>
	/// <returns>
	/// A substitution map binding the receiver and each parameter root.
	/// </returns>
	internal static EffectSubstitutionMap FromCall(OriginSet receiver, IReadOnlyList<OriginSet> arguments)
	{
		var bindings = new List<KeyValuePair<RelativeOrigin, OriginSet>>();

		if (!receiver.IsEmpty || receiver.IsUnknown)
		{
			bindings.Add(new(RelativeOrigin.ReceiverRoot(), receiver));
		}

		for (var index = 0; index < arguments.Count; index++)
		{
			bindings.Add(new(RelativeOrigin.ParameterRoot(index, "arg" + index), arguments[index]));
		}

		return FromBindings(bindings);
	}

	/// <summary>
	/// Resolves one relative root to its bound evaluated origins.
	/// </summary>
	/// <param name="root">
	/// The relative root to resolve.
	/// </param>
	/// <param name="origins">
	/// Receives the bound origins when the root exists; otherwise an empty set.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a binding exists for the root.
	/// </returns>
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

	/// <summary>
	/// Substitutes every relative path in an origin set with its evaluated origins.
	/// </summary>
	/// <param name="relative">
	/// The relative origin set to map; read but not mutated.
	/// </param>
	/// <returns>
	/// The evaluated origin set, widened to accessible origins for unknown inputs.
	/// </returns>
	internal OriginSet Map(OriginSet relative)
	{
		ArgumentNullException.ThrowIfNull(relative);

		if (relative.IsUnknown)
		{
			return OriginSet.From(AccessibleOrigins.Paths, true);
		}

		var result = OriginSet.From(AccessibleOrigins.Paths, AccessibleOrigins.IsUnknown);

		foreach (var path in relative.Paths)
		{
			var projected = Map(path);
			result = result.Union(projected);
		}

		return result;
	}

	/// <summary>
	/// Substitutes one relative path with its evaluated origin paths.
	/// </summary>
	/// <param name="relative">
	/// The relative path to map; read but not mutated.
	/// </param>
	/// <returns>
	/// The evaluated origin set, widened to accessible origins when unresolved.
	/// </returns>
	internal OriginSet Map(OriginPath relative)
	{
		if (!TryResolve(relative.Root, out var actual) || actual.IsUnknown)
		{
			return OriginSet.From(AccessibleOrigins.Paths, true);
		}

		if (actual.IsEmpty)
		{
			return OriginSet.Unknown;
		}

		var mapped = actual.Paths.Select(actualRoot => AppendProjections(actualRoot, relative));

		return OriginSet.From(mapped, actual.IsUnknown);
	}

	/// <summary>
	/// Checks whether two relative roots resolve to overlapping evaluated origins.
	/// </summary>
	/// <param name="left">
	/// The first relative root to compare.
	/// </param>
	/// <param name="right">
	/// The second relative root to compare.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both roots resolve and their origin sets overlap.
	/// </returns>
	internal bool Aliases(RelativeOrigin left, RelativeOrigin right)
	{
		if (!TryResolve(left, out var leftOrigins) || !TryResolve(right, out var rightOrigins))
		{
			return false;
		}

		return leftOrigins.Overlaps(rightOrigins);
	}

	/// <summary>
	/// Substitutes one effect through the call-site map.
	/// </summary>
	/// <param name="effect">
	/// The relative effect to substitute; read but not mutated.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The substituted effect, widened to unknown when a call target is unknown.
	/// </returns>
	/// <exception cref="ArgumentOutOfRangeException">
	/// <paramref name="effect"/> is not a recognized effect variant.
	/// </exception>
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

	/// <summary>
	/// Substitutes a call effect while preserving its contract and widening to
	/// unknown when the mapped target set is unknown.
	/// </summary>
	/// <param name="call">
	/// The call effect to substitute.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The substituted call or a conservative unknown effect.
	/// </returns>
	private static Effect MapCall(Call call, EffectSubstitutionMap map)
	{
		var mapped = map.Map(call.Target.Targets);
		if (mapped.IsUnknown)
		{
			return new Unknown(mapped);
		}

		return new Call(call.Target with { Targets = mapped }, call.Contract);
	}

	/// <summary>
	/// Substitutes every effect in an effect set through the call-site map.
	/// </summary>
	/// <param name="effects">
	/// The relative effect set to substitute.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The normalized substituted effect set.
	/// </returns>
	internal static EffectSet MapEffects(EffectSet effects, EffectSubstitutionMap map)
	{
		return EffectSet.From(effects.Effects.Select(effect => MapEffect(effect, map)));
	}

	/// <summary>
	/// Instantiates every relative effect and callback of a summary at one call site.
	/// </summary>
	/// <param name="summary">
	/// The callee summary to instantiate; read but not mutated.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// A summary with substituted effects, outcomes, callbacks and retention origins.
	/// </returns>
	internal static EffectSummary Instantiate(EffectSummary summary, EffectSubstitutionMap map)
	{
		ArgumentNullException.ThrowIfNull(summary);
		ArgumentNullException.ThrowIfNull(map);
		var outcomes = summary.Outcomes.ToImmutableDictionary(pair => pair.Key, pair => InstantiateFacts(pair.Value, map));
		var callbacks = summary.CallbackEffects
			.Select(callback => new CallbackEffectContract(
				callback.Target is null ? null : FirstOrOriginal(map.Map(callback.Target)),
				map.Map(callback.AccessibleOrigins),
				MapEffects(callback.Effects, map),
				callback.MayBeUnknown,
				callback.Retained,
				callback.InvokedSynchronously))
			.ToImmutableArray();
		var retention = RetentionDependencySet.From(
			summary.RetentionDependencies.Dependencies
				.Select(dependency => InstantiateRetention(dependency, map)));

		return summary with
		{
			EntryTransfers = MapEffects(summary.EntryTransfers, map),
			MayEffects = MapEffects(summary.MayEffects, map),
			Outcomes = outcomes,
			CallbackEffects = callbacks,
			RetentionDependencies = retention
		};
	}

	/// <summary>
	/// Substitutes the outcome-level effects and postcondition subjects of one outcome.
	/// </summary>
	/// <param name="facts">
	/// The outcome facts to instantiate.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The facts with substituted additional effects and postcondition subjects.
	/// </returns>
	private static OutcomeFacts InstantiateFacts(OutcomeFacts facts, EffectSubstitutionMap map)
	{
		var postconditions = facts.GuaranteedPostconditions
			.Select(postcondition => postcondition with { Subjects = map.Map(postcondition.Subjects) })
			.ToImmutableArray();

		return facts with
		{
			AdditionalMayEffects = MapEffects(facts.AdditionalMayEffects, map),
			GuaranteedPostconditions = postconditions
		};
	}

	/// <summary>
	/// Instantiates one retention dependency at the call site using its first
	/// mapped origin path while preserving the original boundary.
	/// </summary>
	/// <param name="dependency">
	/// The callee retention dependency to instantiate.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The instantiated retention dependency.
	/// </returns>
	private static RetentionDependency InstantiateRetention(RetentionDependency dependency, EffectSubstitutionMap map)
	{
		var mapped = map.Map(dependency.Origin);

		return new RetentionDependency(
			dependency.Id,
			mapped.Paths.FirstOrDefault() ?? dependency.Origin,
			dependency.AllowedBoundary);
	}

	/// <summary>
	/// Appends the relative path projections to one evaluated root path.
	/// </summary>
	/// <param name="actualRoot">
	/// The evaluated root path to extend.
	/// </param>
	/// <param name="relative">
	/// The relative path whose projections are appended.
	/// </param>
	/// <returns>
	/// The evaluated path with all relative projections appended.
	/// </returns>
	private static OriginPath AppendProjections(OriginPath actualRoot, OriginPath relative)
	{
		var path = actualRoot;

		foreach (var projection in relative.Projections)
		{
			path = path.Append(projection);
		}

		return path;
	}

	/// <summary>
	/// Returns the first path of a mapped origin set or no path when empty.
	/// </summary>
	/// <param name="mapped">
	/// The mapped origin set to inspect; read but not mutated.
	/// </param>
	/// <returns>
	/// The first mapped path, or <see langword="null"/> when none exists.
	/// </returns>
	private static OriginPath? FirstOrOriginal(OriginSet mapped)
	{
		return mapped.Paths.FirstOrDefault();
	}
}

/// <summary>
/// Entry facade for call-site effect substitution through a substitution map.
/// </summary>
internal static class EffectSubstitution
{
	/// <summary>
	/// Instantiates a callee summary at a call site.
	/// </summary>
	/// <param name="summary">
	/// The callee summary to instantiate.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The instantiated summary.
	/// </returns>
	internal static EffectSummary Instantiate(EffectSummary summary, EffectSubstitutionMap map)
	{
		return EffectSubstitutionMap.Instantiate(summary, map);
	}

	/// <summary>
	/// Substitutes one effect at a call site.
	/// </summary>
	/// <param name="effect">
	/// The relative effect to substitute.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The substituted effect.
	/// </returns>
	internal static Effect Instantiate(Effect effect, EffectSubstitutionMap map)
	{
		return EffectSubstitutionMap.MapEffect(effect, map);
	}

	/// <summary>
	/// Substitutes an effect set at a call site.
	/// </summary>
	/// <param name="effects">
	/// The relative effect set to substitute.
	/// </param>
	/// <param name="map">
	/// The call-site substitution map.
	/// </param>
	/// <returns>
	/// The substituted effect set.
	/// </returns>
	internal static EffectSet Instantiate(EffectSet effects, EffectSubstitutionMap map)
	{
		return EffectSubstitutionMap.MapEffects(effects, map);
	}
}
