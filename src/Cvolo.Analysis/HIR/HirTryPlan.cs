using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// A logical variant identity is its owning Result identity and declaration
/// ordinal, independent of tag encoding, physical layout and display spelling.
/// </summary>
internal sealed record HirResultVariant(int Ordinal, TypeIdentity Payload);

internal sealed record HirResultShape(TypeIdentity Type, HirResultVariant Ok, HirResultVariant Err);

internal enum HirResultDisposition
{
	Raw,
	CheckedValue,
	CheckedDiscard
}

/// <summary>
/// A selected Result occurrence at a supported direct-call statement seam.
/// The original call keeps its full return type even when the consumer
/// receives the Ok payload. Ownership and lowering remain separate obligations.
/// </summary>
internal sealed record HirResultStep(int StatementOrdinal, HirOrigin Origin, HirCallSelection Selection, HirResultShape Shape,
	HirResultDisposition Disposition, TypeIdentity? Destination)
{
	internal HirSignature Signature => Selection.Signature;
	internal bool IsDelegate => Selection.IsDelegate;
	internal int WrittenArgumentCount => Selection.WrittenArgumentCount;
	internal ImmutableArray<BoundDefaultArgument> Defaults => [.. Selection.Arguments.Where(argument => argument.Default is not null).Select(argument => argument.Default!)];
}

/// <summary>
/// A catch pattern uses nominal error identity and logical enum variant
/// ordinal; a null error identity denotes a bare catch.
/// </summary>
internal sealed record HirCatchPattern(HirOrigin Origin, TypeIdentity? Error, int? VariantOrdinal, string? Binding);

/// <summary>
/// Immutable source-order semantic plan for a validated try statement. It
/// retains only actual selected checked error alternatives. The unmatched
/// value continuation exits the try rather than propagating an exception.
/// This plan is not yet an executable or complete body HIR.
/// </summary>
internal sealed record HirTryPlan(HirOrigin Origin, ImmutableArray<HirResultStep> Steps, ImmutableArray<HirCatchPattern> Catches,
	ImmutableArray<TypeIdentity> ErrorAlternatives, bool HasFinally);
