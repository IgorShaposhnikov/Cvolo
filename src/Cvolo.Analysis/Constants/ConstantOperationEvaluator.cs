using System.Numerics;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Primitive unary operations admitted by the existing scalar policies.
/// Selection takes place before evaluation, including the cast destination.
/// </summary>
internal enum ConstantUnaryOperationKind
{
	/// <summary>
	/// Preserves the scalar value without changing its value.
	/// </summary>
	Identity,
	/// <summary>
	/// Negates a numeric operand in its selected result type.
	/// </summary>
	Negate,
	/// <summary>
	/// Applies bitwise complement to an integer operand.
	/// </summary>
	Complement,
	/// <summary>
	/// Converts a numeric operand to the selected integer result type.
	/// </summary>
	ConvertInteger,
	/// <summary>
	/// Converts a numeric operand to the selected floating result type.
	/// </summary>
	ConvertFloating,
}

/// <summary>
/// A selected scalar operation with source and result types. Checked extent
/// arithmetic retains its separate mathematical domain.
/// </summary>
internal readonly record struct BoundConstantUnaryOperation(
	ConstantUnaryOperationKind Kind,
	TypeSymbol OperandType,
	TypeSymbol ResultType,
	bool CheckedExtent = false);

/// <summary>
/// Executes selected primitive operations over typed values and target facts.
/// This boundary does not perform lexical resolution, overload selection,
/// syntax traversal or publication into a binding context.
/// </summary>
internal static class ConstantOperationEvaluator
{
	/// <summary>
	/// Applies a selected unary operation without resolving its cast spelling
	/// or consulting the declaration environment again.
	/// </summary>
	internal static ConstantResult EvaluateUnary(
		BoundConstantUnaryOperation operation,
		ConstantResult operand,
		TargetContext? target)
	{
		var sourceType = operand switch
		{
			IntegerConstant integer => integer.Type,
			FloatingConstant floating => floating.Type,
			_ => null,
		};

		if (sourceType is null || !sourceType.Equals(operation.OperandType))
			return new ConstantUnsupported("Unary operand does not match the selected operation.");

		if (operation.Kind == ConstantUnaryOperationKind.ConvertInteger)
		{
			if (operand is IntegerConstant integer)
				return FormInteger(integer.Value, operation.ResultType, target);

			if (operand is FloatingConstant floating)
				return ConvertFloatingToInteger(floating, operation.ResultType, target);
		}

		if (operation.Kind == ConstantUnaryOperationKind.ConvertFloating)
			return ConvertToFloating(operand, operation.ResultType);

		if (operand is FloatingConstant floatingOperand)
		{
			return operation.Kind switch
			{
				ConstantUnaryOperationKind.Identity => floatingOperand,
				ConstantUnaryOperationKind.Negate => FloatingConstant.FromDouble(
					-floatingOperand.Value,
					operation.ResultType),
				_ => new ConstantUnsupported("Selected unary operation does not consume floating operands."),
			};
		}

		if (operand is IntegerConstant integerOperand)
		{
			var result = operation.Kind switch
			{
				ConstantUnaryOperationKind.Identity => integerOperand.Value,
				ConstantUnaryOperationKind.Negate => -integerOperand.Value,
				ConstantUnaryOperationKind.Complement => ~integerOperand.Value,
				_ => throw new InvalidOperationException("Expected a selected integer unary operation."),
			};

			if (operation.CheckedExtent)
				return IntegerConstantOperations.FormExtent(result);

			return FormInteger(result, operation.ResultType, target);
		}

		return new ConstantUnsupported("Selected unary operation cannot consume this value.");
	}

	/// <summary>
	/// Executes the existing canonical binary descriptor over concrete values.
	/// The caller owns static admissibility and publication; arithmetic cannot
	/// re-enter the operator binder or resolve a source name.
	/// </summary>
	internal static ConstantResult EvaluateBinary(
		ResolvedBinaryExpression binding,
		ConstantResult left,
		ConstantResult right,
		TargetContext? target)
	{
		if (binding is not { IsSuccess: true, IsUserDefined: false, OperationType: { } type })
			return new ConstantUnsupported("No admitted builtin numeric operation was selected.");

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.BooleanComparison)
		{
			if (left is BooleanConstant leftBoolean && right is BooleanConstant rightBoolean)
			{
				var comparisonResult = binding.Operator == "=="
					? leftBoolean.Value == rightBoolean.Value
					: leftBoolean.Value != rightBoolean.Value;

				return new BooleanConstant(comparisonResult);
			}
		}

		if (left is BooleanConstant || right is BooleanConstant)
			return new ConstantUnsupported("Selected operation does not consume boolean operands.");

		if (!IsNumericConstant(left) || !IsNumericConstant(right))
			return new ConstantUnsupported("Selected operation cannot consume these scalar operands.");

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.FloatingComparison)
		{
			return FloatingConstant.EvaluateComparison(
				binding,
				ConvertToFloating(left, type),
				ConvertToFloating(right, type));
		}

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.IntegerComparison)
		{
			if (left is IntegerConstant comparisonLeft && right is IntegerConstant comparisonRight)
			{
				return IntegerConstantOperations.EvaluateComparison(
					binding,
					comparisonLeft.Value,
					comparisonRight.Value,
					target);
			}
		}

		if (binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.FloatingArithmetic)
		{
			return FloatingConstant.EvaluateArithmetic(
				binding,
				ConvertToFloating(left, type),
				ConvertToFloating(right, type));
		}

		if (left is IntegerConstant integerLeft && right is IntegerConstant integerRight)
		{
			return IntegerConstantOperations.EvaluateArithmetic(
				binding,
				integerLeft.Value,
				integerRight.Value,
				target);
		}

		return new ConstantUnsupported("Selected operation cannot consume these scalar operands.");
	}

	/// <summary>
	/// Forms a normalized integer at its selected width. A missing native
	/// target is dependent rather than a fabricated host-sized value.
	/// </summary>
	internal static ConstantResult FormInteger(
		BigInteger integerValue,
		TypeSymbol type,
		TargetContext? target)
	{
		var width = IntegerConstantOperations.GetWidth(type, target);
		if (width == 0)
			return new ConstantDependent("Integer constant requires the target width.", type.Identity);

		return new IntegerConstant(
			type,
			IntegerConstantOperations.Normalize(
				integerValue,
				width,
				TypeSymbol.IsSignedIntegerType(type)),
			width
		);
	}

	/// <summary>
	/// Reports whether a constant result carries an integer or floating scalar
	/// payload that can participate in numeric evaluation.
	/// </summary>
	private static bool IsNumericConstant(ConstantResult result)
	{
		return result is IntegerConstant or FloatingConstant;
	}

	/// <summary>
	/// Applies the selected floating conversion without intermediate rounding.
	/// </summary>
	private static FloatingConstant ConvertToFloating(ConstantResult operand, TypeSymbol target)
	{
		return operand switch
		{
			IntegerConstant integer => FloatingConstant.FromInteger(integer.Value, target),
			FloatingConstant floating => FloatingConstant.FromDouble(floating.Value, target),
			BooleanConstant or CharacterConstant or StringConstant or EnumConstant or ConstantDependent or ConstantNotConstant or ConstantInvalid or ConstantUnsupported or ConstantResourceLimit or null
				=> throw new InvalidOperationException("Expected a concrete numeric constant."),
		};
	}

	/// <summary>
	/// Truncates a finite floating value toward zero and checks the exact integer
	/// range, including the target width of native integers. No host saturation.
	/// </summary>
	private static ConstantResult ConvertFloatingToInteger(
		FloatingConstant floating,
		TypeSymbol target,
		TargetContext? targetContext)
	{
		var width = IntegerConstantOperations.GetWidth(target, targetContext);
		if (width == 0)
			return new ConstantDependent("Integer conversion requires the target width.", target.Identity);

		if (!double.IsFinite(floating.Value))
		{
			return new ConstantInvalid(
				"A non-finite floating value cannot convert to an integer.",
				DiagnosticIds.FloatingToIntegerConstantOutOfRange);
		}

		var integer = new BigInteger(floating.Value);
		var signed = TypeSymbol.IsSignedIntegerType(target);
		var magnitude = BigInteger.One << (signed ? width - 1 : width);
		var minimum = signed ? -magnitude : BigInteger.Zero;
		if (integer < minimum || integer >= magnitude)
		{
			return new ConstantInvalid(
				"Truncated floating value is outside the destination integer range.",
				DiagnosticIds.FloatingToIntegerConstantOutOfRange);
		}

		return new IntegerConstant(target, integer, width);
	}
}
