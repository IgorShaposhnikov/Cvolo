using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// A logical variant identity is its owning Result identity and declaration
/// ordinal, independent of tag encoding, physical layout and display spelling.
/// </summary>
internal sealed record HirResultVariant(int Ordinal, TypeIdentity Payload);

internal sealed record HirResultShape(TypeIdentity Type, HirResultVariant Ok, HirResultVariant Err) : HirStorageShape(Type)
{
	/// <summary>
	/// Recognizes the actual attributed, tagged, binary Result shape, not
	/// a spelling or an arbitrary union with similarly named alternatives.
	/// </summary>
	internal static HirResultShape? Capture(UnionTypeSymbol result)
	{
		if (!result.IsDeclaredResult || result.IsUnsafe || result.Fields.Count != 2)
			return null;

		var ok = result.Fields.FirstOrDefault(field => field.Name == "Ok");
		var err = result.Fields.FirstOrDefault(field => field.Name == "Err");
		if (ok is null || err is null || err.IsVoidVariant)
			return null;

		return new HirResultShape(result.Identity,
			new HirResultVariant(Array.IndexOf(result.Fields.ToArray(), ok), ok.Type.Identity),
			new HirResultVariant(Array.IndexOf(result.Fields.ToArray(), err), err.Type.Identity));
	}
}

internal enum HirCatchSeam
{
	Declaration,
	Assignment,
	Discard,
	Return
}

/// <summary>
/// Immutable selection and payload identities of one catch expression.
/// The operand may be a stored Result rather than a call. Its handler
/// runs only on Err; no second invocation is selected for the fallback.
/// </summary>
internal sealed record HirCatchExpressionPlan(HirOrigin Origin, HirResultShape Shape, HirCallSelection? Selection,
	HirCatchSeam Seam, bool HasHandlerBinding);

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
	HirResultDisposition Disposition, TypeIdentity? Destination, ImmutableArray<HirOrigin> ErrorCleanup)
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
/// The bound body consumes this plan as immutable HirTry/HirTryStep operations.
/// </summary>
internal sealed record HirTryPlan(HirOrigin Origin, ImmutableArray<HirResultStep> Steps, ImmutableArray<HirCatchPattern> Catches,
	ImmutableArray<TypeIdentity> ErrorAlternatives, bool HasFinally);
