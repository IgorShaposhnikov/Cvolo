using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Explicit opt-in required for the bounded legacy provisional backing
/// inference compatibility path. A default-constructed token is not
/// authorized and cannot become an alternate semantic authority.
/// </summary>
internal readonly struct MirLegacyInferenceOptIn
{
	private readonly bool _explicit;

	private MirLegacyInferenceOptIn(bool @explicit)
	{
		_explicit = @explicit;
	}

	internal static MirLegacyInferenceOptIn Explicit => new(true);

	internal bool IsExplicit => _explicit;
}

/// <summary>
/// Orchestration facade for strict HIR-to-MIR lowering and bounded legacy
/// backing inference. Graph construction and fragment ownership live in
/// the Lowering partial files.
/// </summary>
internal static class MirLowerer
{
	internal static MirLoweringResult Lower(HirBodyResult input, MirCallEffects? effects = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null,
		Func<HirBody, MirLoweringResult>? lowerGenerated = null,
		IMirOwnershipEffectFactsSupplier? effectFactsSupplier = null)
	{
		return BodyLowerer.Lower(input, effects, backingDispositions, lowerGenerated, effectFactsSupplier);
	}

	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(MirLegacyInferenceOptIn optIn,
		HirBody source, MirCallEffects? effects = null)
	{
		return BodyLowerer.InferBackingTransfers(optIn, source, effects);
	}

	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(MirLegacyInferenceOptIn optIn,
		HirBody source, out string? failure, MirCallEffects? effects = null)
	{
		return BodyLowerer.InferBackingTransfers(optIn, source, out failure, effects);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(
		MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects)
	{
		return BodyLowerer.InferPrivateBackingReleases(optIn, source, effects);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(
		MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects, out string? failure)
	{
		return BodyLowerer.InferPrivateBackingReleases(optIn, source, effects, out failure);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(
		MirLegacyInferenceOptIn optIn, HirBody source, MirCallEffects? effects, out string? failure,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		return BodyLowerer.InferPrivateBackingReleases(optIn, source, effects, out failure, out dispositions);
	}

	internal static (HirBody Source, MirBody Graph)? InferVerifiedBackingTransfers(HirBody source,
		MirCallEffects? effects = null)
	{
		return BodyLowerer.InferVerifiedBackingTransfers(source, out _, effects);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferVerifiedPrivateBackingReleases(
		HirBody source, MirCallEffects? effects)
	{
		return BodyLowerer.InferVerifiedPrivateBackingReleases(source, effects, out _, out _);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferVerifiedPrivateBackingReleases(
		HirBody source, MirCallEffects? effects, out string? failure,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		return BodyLowerer.InferVerifiedPrivateBackingReleases(source, effects, out failure, out dispositions);
	}
}
