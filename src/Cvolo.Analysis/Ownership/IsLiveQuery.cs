using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// A compiler-owned query of the runtime liveness bit for one element of a local fixed array.
/// The query is bound during validation and consumed by both the ownership analyzer (for
/// compile-time proof) and the emitter (for the runtime flag load).
/// </summary>
public sealed record IsLiveQuery(string ArrayName, ExpressionSyntax Index, TextSpan Span)
{
	internal string IntrinsicIdentity { get; init; } = IsLiveIntrinsicContract.Identity;

	internal string IndexKey { get; init; } = string.Empty;

	internal int DependencyVersion { get; init; }

	internal PlaceKey ReceiverPlace { get; init; } = PlaceKey.LegacyCompatibility(string.Empty, TypeSymbol.Int.Identity);

	internal IndexedSlotIdentity SlotIdentity { get; init; } = new(
		PlaceKey.LegacyCompatibility(string.Empty, TypeSymbol.Int.Identity),
		PlaceKey.LegacyCompatibility(string.Empty, TypeSymbol.Int.Identity),
		string.Empty);
}
