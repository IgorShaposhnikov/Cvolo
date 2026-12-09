using System.Numerics;
using Cvolo.Analysis.Constants;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Classification of a statically known integer-edge failure for a bound builtin integer operation.
/// The shared frontend service behind compile-time rejection (§13 of the integer-edge INC).
/// </summary>
public enum IntegerEdgeConstantFailure
{
	None,
	DivisionByZero,
	SignedMinDivMinusOne,
	InvalidShiftCount,
}

/// <summary>
/// Shared constant-edge classification for the defined integer edge semantics INC. Consumes the
/// canonical <see cref="ResolvedBinaryExpression"/> — never a second binder, promotion resolver, or
/// operand-conversion cache — and evaluates the statically known operands with the same rules the
/// runtime guards use, so constant folding and runtime lowering cannot diverge.
/// </summary>
public static class IntegerEdgeSemantics
{
	/// <summary>
	/// Classifies a statically known invalid integer edge. Returns <see cref="IntegerEdgeConstantFailure.None"/>
	/// when no guard applies or the invalid input is not statically provable.
	/// </summary>
	public static IntegerEdgeConstantFailure ClassifyConstantEdge(ResolvedBinaryExpression resolved, BindingContext? context = null)
	{
		if (!resolved.IsSuccess || resolved.IsUserDefined || !resolved.HasIntegerEdgeGuards)
			return IntegerEdgeConstantFailure.None;

		if (!ConstantExpressionEvaluator.TryEvaluateTypedInteger(resolved.Syntax.Right, context, out var right, out _, IntegerConstantPolicy.EdgeOperand))
			return IntegerEdgeConstantFailure.None;

		BigInteger? left = null;
		if (resolved.IntegerEdgeCheckSignedMinMinusOne
			&& ConstantExpressionEvaluator.TryEvaluateTypedInteger(resolved.Syntax.Left, context, out var dividend, out _, IntegerConstantPolicy.EdgeOperand))
		{
			left = dividend;
		}

		return IntegerConstantOperations.ClassifyEdge(resolved, left, right, context?.Target);
	}

	/// <summary>
	/// Compatibility projection for fixed-width constant operands. The shared
	/// evaluator determines the value before its bits are projected to long.
	/// Native values require a binding context and cannot use this projection.
	/// </summary>
	public static bool TryEvaluateIntegerConstant(ExpressionSyntax expression, out long value)
	{
		if (ConstantExpressionEvaluator.TryEvaluateTypedInteger(expression, null, out var integer, out _, IntegerConstantPolicy.EdgeOperand))
		{
			value = (long)IntegerConstantOperations.Normalize(integer, 64, true);
			return true;
		}

		value = 0;
		return false;
	}
}
