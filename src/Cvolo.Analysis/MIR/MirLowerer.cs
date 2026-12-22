using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Orchestration facade for strict HIR-to-MIR lowering and provisional
/// backing inference. Graph construction and fragment ownership live in
/// the Lowering partial files.
/// </summary>
internal static class MirLowerer
{
	internal static MirLoweringResult Lower(HirBodyResult input, MirCallEffects? effects = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null,
		Func<HirBody, MirLoweringResult>? lowerGenerated = null)
	{
		return BodyLowerer.Lower(input, effects, backingDispositions, lowerGenerated);
	}

	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(HirBody source, MirCallEffects? effects = null)
	{
		return BodyLowerer.InferBackingTransfers(source, effects);
	}

	internal static (HirBody Source, MirBody Graph)? InferBackingTransfers(HirBody source, out string? failure, MirCallEffects? effects = null)
	{
		return BodyLowerer.InferBackingTransfers(source, out failure, effects);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(HirBody source, MirCallEffects? effects)
	{
		return BodyLowerer.InferPrivateBackingReleases(source, effects);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(HirBody source, MirCallEffects? effects, out string? failure)
	{
		return BodyLowerer.InferPrivateBackingReleases(source, effects, out failure);
	}

	internal static (MirBody Graph, ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> Releases)? InferPrivateBackingReleases(
		HirBody source, MirCallEffects? effects, out string? failure,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		return BodyLowerer.InferPrivateBackingReleases(source, effects, out failure, out dispositions);
	}
}
