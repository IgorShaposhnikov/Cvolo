using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Orchestration facade for strict HIR-to-MIR lowering. Graph construction
/// and fragment ownership live in the Lowering partial files.
/// </summary>
internal static class MirLowerer
{
	internal static MirLoweringResult Lower(HirBodyResult input, MirCallEffects? effects = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null,
		Func<HirBody, MirLoweringResult>? lowerGenerated = null,
		IMirOwnershipEffectFactsSupplier? effectFactsSupplier = null, bool allowPrivateRelease = false)
	{
		return BodyLowerer.Lower(input, effects, backingDispositions, lowerGenerated, effectFactsSupplier, allowPrivateRelease);
	}

	internal static (HirBody Source, MirBody Graph)? InferVerifiedBackingTransfers(HirBody source,
		MirCallEffects? effects = null)
	{
		return BodyLowerer.InferVerifiedBackingTransfers(source, out _, effects);
	}

	internal static (HirBody Source, MirBody Graph)? InferVerifiedBackingTransfers(HirBody source,
		out string? failure, MirCallEffects? effects = null)
	{
		return BodyLowerer.InferVerifiedBackingTransfers(source, out failure, effects);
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
