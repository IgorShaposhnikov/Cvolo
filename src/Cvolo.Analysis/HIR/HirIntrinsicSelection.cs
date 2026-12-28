using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Selected compiler operation and declaration capability. Only the current
/// safe scalar math family is admitted to executable body HIR. Backend
/// expansion of hidden flags, classification masks and rotate operands is
/// not part of the source argument vector.
/// </summary>
internal sealed record HirIntrinsicSelection(TypeIdentity Callable, string Operation, SafetyTier Safety)
{
	/// <summary>
	/// Checks whether the selection calls this intrinsic with the exact safe
	/// argument shape and result type required by the selected operation.
	/// </summary>
	internal bool Matches(HirCallSelection selection)
	{
		var signature = selection.Signature;
		if (!Callable.Equals(signature.Callable))
		{
			return false;
		}

		if (Safety != SafetyTier.Safe)
		{
			return false;
		}

		if (selection.IsNative)
		{
			return false;
		}

		if (selection.IsDelegate)
		{
			return false;
		}

		if (selection.IsVariadic)
		{
			return false;
		}

		if (selection.ReceiverParameterCount != 0)
		{
			return false;
		}

		if (signature.Parameters.IsEmpty)
		{
			return false;
		}

		if (signature.Parameters.Length != selection.WrittenArgumentCount)
		{
			return false;
		}

		if (signature.Parameters.Any(IsInvalidIntrinsicParameter))
		{
			return false;
		}

		var input = signature.Parameters[0].Type;
		var signed = ScalarPrimitiveFacts.IsSignedInteger(input);
		var integer = ScalarPrimitiveFacts.IsNumericInteger(input);
		var floating = ScalarPrimitiveFacts.IsFloating(input);
		var sameInputs = signature.Parameters.All(parameter => parameter.Type.Equals(input));
		var sameResult = signature.ReturnType.Equals(input);
		var count = signature.Parameters.Length;

		return Operation switch
		{
			"abs" => signed && count == 1 && sameResult,
			"smin" or "smax" => signed && count == 2 && sameInputs && sameResult,
			"umin" or "umax" => integer && !signed && count == 2 && sameInputs && sameResult,
			"ctlz" or "cttz" or "ctpop" => integer && count == 1 && sameResult,
			"bswap" => integer
				&& input.Primitive is not (PrimitiveKind.Byte or PrimitiveKind.SByte)
				&& count == 1
				&& sameResult,
			"rotl" or "rotr" => integer
				&& count == 2
				&& signature.Parameters[1].Type.Equals(TypeSymbol.UInt.Identity)
				&& sameResult,
			"sqrt" or "sin" or "cos" or "exp" or "exp2" or "log" or "log2" or "log10"
				or "fabs" or "floor" or "ceil" or "trunc" or "round" => floating && count == 1 && sameResult,
			"pow" or "minnum" or "maxnum" or "copysign" => floating && count == 2 && sameInputs && sameResult,
			"fma" => floating && count == 3 && sameInputs && sameResult,
			"fpc.nan" or "fpc.inf" or "fpc.finite" or "fpc.normal" or "fpc.subnormal"
				or "fpc.zero" or "fpc.negzero" or "fpc.neg" => floating
					&& count == 1
					&& signature.ReturnType.Equals(TypeSymbol.Bool.Identity),
			_ => false
		};
	}

	/// <summary>
	/// Rejects intrinsic parameters that are not plain value parameters without
	/// defaults, matching the backend expansion contract.
	/// </summary>
	private static bool IsInvalidIntrinsicParameter(HirParameter parameter)
	{
		if (parameter.PassingMode != HirPassingMode.Value)
		{
			return true;
		}

		return parameter.Default is not null;
	}
}
