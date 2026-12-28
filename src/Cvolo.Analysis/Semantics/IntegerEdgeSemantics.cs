using System.Numerics;
using Cvolo.Analysis.Constants;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Classification of a statically known integer-edge failure for a bound builtin integer operation.
/// The shared frontend service behind compile-time rejection.
/// </summary>
public enum IntegerEdgeConstantFailure
{
	/// <summary>
	/// No integer-edge failure is statically proven.
	/// </summary>
	None,

	/// <summary>
	/// The operation divides or takes remainder by a statically known zero.
	/// </summary>
	DivisionByZero,

	/// <summary>
	/// Signed minimum value is divided by minus one.
	/// </summary>
	SignedMinDivMinusOne,

	/// <summary>
	/// The shift count falls outside the valid bit-width domain.
	/// </summary>
	InvalidShiftCount
}

/// <summary>
/// Shared constant-edge classification for the defined integer edge semantics. Consumes the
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
		{
			return IntegerEdgeConstantFailure.None;
		}

		if (ConstantExpressionEvaluator.Evaluate(resolved.Syntax.Right, context, IntegerConstantPolicy.EdgeOperand) is not IntegerConstant right)
		{
			return IntegerEdgeConstantFailure.None;
		}

		BigInteger? left = null;

		if (resolved.IntegerEdgeCheckSignedMinMinusOne)
		{
			if (ConstantExpressionEvaluator.Evaluate(resolved.Syntax.Left, context, IntegerConstantPolicy.EdgeOperand) is IntegerConstant dividend)
			{
				left = dividend.Value;
			}
		}

		return IntegerConstantOperations.ClassifyEdge(resolved, left, right.Value, context?.Target);
	}
}
