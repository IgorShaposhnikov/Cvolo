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

/// <summary>
/// Storage shape of the attributed binary Result with its Ok and Err variants.
/// </summary>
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

/// <summary>
/// Source statement seam that consumes the selected Result occurrence.
/// </summary>
internal enum HirCatchSeam
{
	/// <summary>
	/// The Result is consumed by a local declaration.
	/// </summary>
	Declaration,

	/// <summary>
	/// The Result is consumed by an assignment to an existing destination.
	/// </summary>
	Assignment,

	/// <summary>
	/// The Result is discarded without binding its success payload.
	/// </summary>
	Discard,

	/// <summary>
	/// The Result is returned from the enclosing callable.
	/// </summary>
	Return
}

/// <summary>
/// Immutable selection and payload identities of one catch expression.
/// The operand may be a stored Result rather than a call. Its handler
/// runs only on Err; no second invocation is selected for the fallback.
/// </summary>
internal sealed record HirCatchExpressionPlan(HirOrigin Origin, HirResultShape Shape, HirCallSelection? Selection,
	HirCatchSeam Seam, bool HasHandlerBinding);

/// <summary>
/// How the selected Result step consumes its invocation result.
/// </summary>
internal enum HirResultDisposition
{
	/// <summary>
	/// The complete Result value is stored or returned without checking it.
	/// </summary>
	Raw,

	/// <summary>
	/// The Ok payload is bound or stored while Err transfers control to catch dispatch.
	/// </summary>
	CheckedValue,

	/// <summary>
	/// The Ok payload is discarded while Err transfers control to catch dispatch.
	/// </summary>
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
	/// <summary>
	/// The signature of the selected direct call.
	/// </summary>
	internal HirSignature Signature
	{
		get => Selection.Signature;
	}

	/// <summary>
	/// Indicates that the selected call invokes a delegate value.
	/// </summary>
	internal bool IsDelegate
	{
		get => Selection.IsDelegate;
	}

	/// <summary>
	/// The number of arguments written at the call site before omitted defaults.
	/// </summary>
	internal int WrittenArgumentCount
	{
		get => Selection.WrittenArgumentCount;
	}

	/// <summary>
	/// Default arguments supplied for omitted trailing parameters in source order.
	/// </summary>
	internal ImmutableArray<BoundDefaultArgument> Defaults
	{
		get
		{
			var defaults = Selection.Arguments
				.Where(argument => argument.Default is not null)
				.Select(argument => argument.Default!);

			return [.. defaults];
		}
	}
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
