using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Selects the single semantic operation represented by a binary-expression syntax node.
/// It is intentionally side-effect free: the validation layer decides when the declaration universe
/// is stable, stores the returned descriptor in <see cref="BindingContext.Facts.BinaryExpressions"/>,
/// and reports any diagnostic exactly once.
/// </summary>
internal static class BinaryExpressionBinder
{
	/// <summary>
	/// Selects the semantic binary operation for the expression from the resolved operand types.
	/// </summary>
	internal static ResolvedBinaryExpression Bind(
		BindingContext context,
		BinaryExpressionSyntax binary,
		TypeSymbol? leftType,
		TypeSymbol? rightType)
	{
		if (binary.Operator == "=")
		{
			return BindAssignment(binary, leftType, rightType);
		}

		if (leftType is null || rightType is null)
		{
			return Error(binary, leftType, rightType, BinaryBindingErrorKind.UnresolvedOperand);
		}

		// User-defined operators retain precedence over builtin meanings, matching the existing
		// validation/emitter order. The selected function and the conversions to its parameters are
		// captured now so later phases do not repeat overload lookup or conversion inference.
		if (context.FindOperatorOverload(binary.Operator, leftType, rightType) is { } overload)
		{
			var leftConversion = ClassifyOperatorArgumentConversion(leftType, overload.Parameters[0].Type);
			var rightConversion = ClassifyOperatorArgumentConversion(rightType, overload.Parameters[1].Type);
			if (leftConversion is null || rightConversion is null)
			{
				return Error(binary, leftType, rightType, BinaryBindingErrorKind.InvalidOperator);
			}

			return Success(
				binary,
				leftType,
				rightType,
				leftConversion,
				rightConversion,
				null,
				overload.ReturnType,
				BuiltinBinaryOperatorKind.None,
				overload);
		}

		var left = ValueOperand(leftType);
		var right = ValueOperand(rightType);

		// Constant string concatenation is the only builtin string binary operation currently
		// supported. Dynamic concatenation retains its dedicated validation diagnostic.
		if (binary.Operator == "+" && IsConstantStringExpression(binary.Left) && IsConstantStringExpression(binary.Right))
		{
			return Success(
				binary,
				leftType,
				rightType,
				Conversion(leftType, left, TypeSymbol.String),
				Conversion(rightType, right, TypeSymbol.String),
				TypeSymbol.String,
				TypeSymbol.String,
				BuiltinBinaryOperatorKind.ConstantStringConcatenation);
		}

		if (binary.Operator == "+" && left.Equals(TypeSymbol.String) && right.Equals(TypeSymbol.String))
		{
			return Success(
				binary,
				leftType,
				rightType,
				Conversion(leftType, left, TypeSymbol.String),
				Conversion(rightType, right, TypeSymbol.String),
				TypeSymbol.String,
				TypeSymbol.String,
				BuiltinBinaryOperatorKind.StringConcatenation);
		}

		if (binary.Operator == "+")
		{
			if (left.Equals(TypeSymbol.String) || right.Equals(TypeSymbol.String))
			{
				return Error(binary, leftType, rightType, BinaryBindingErrorKind.DynamicStringConcatenation);
			}
		}

		// Existing string equality compares the lowered string pointers. Keep that operation explicit
		// in the semantic descriptor instead of letting codegen infer it from LLVM pointer values.
		if (left.Equals(TypeSymbol.String) && right.Equals(TypeSymbol.String) && binary.Operator is "==" or "!=")
		{
			return Success(
				binary,
				leftType,
				rightType,
				Conversion(leftType, left, TypeSymbol.String),
				Conversion(rightType, right, TypeSymbol.String),
				TypeSymbol.String,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.StringComparison);
		}

		if (TryBindNullEquality(binary, leftType, rightType, left, right) is { } nullEquality)
		{
			return nullEquality;
		}

		// Preserve the existing explicit prohibition on implicit enum/integer mixing before any
		// primitive integer rule is considered.
		if (IsEnumIntegerMix(left, right))
		{
			return Error(binary, leftType, rightType, BinaryBindingErrorKind.EnumIntegerMix);
		}

		if (TryBindRawPointer(binary, leftType, rightType, left, right) is { } pointer)
		{
			return pointer;
		}

		if (TryBindEnum(binary, leftType, rightType, left, right) is { } enumBinding)
		{
			return enumBinding;
		}

		if (TryBindBoolean(binary, leftType, rightType, left, right) is { } boolean)
		{
			return boolean;
		}

		if (TryBindNumeric(binary, leftType, rightType, left, right, context.Target) is { } numeric)
		{
			return numeric;
		}

		var errorOwner = context.DeclaresOperatorOverload(binary.Operator, leftType, unary: false)
			? leftType
			: context.DeclaresOperatorOverload(binary.Operator, rightType, unary: false)
				? rightType
				: null;

		return Error(
			binary,
			leftType,
			rightType,
			errorOwner is null ? BinaryBindingErrorKind.InvalidOperator : BinaryBindingErrorKind.OperatorOverloadNoMatch,
			errorOwner);
	}

	/// <summary>
	/// Binds an already proven builtin scalar operation without accessing a
	/// declaration universe. The caller must establish absence of overloads.
	/// The primitive rules are shared with ordinary binary binding.
	/// </summary>
	internal static ResolvedBinaryExpression? BindScalarBuiltin(BinaryExpressionSyntax binary, TypeSymbol type)
	{
		if (binary.Operator == "=")
		{
			return BindAssignment(binary, type, type);
		}

		return TryBindBoolean(binary, type, type, type, type)
			?? TryBindNumeric(binary, type, type, type, type);
	}

	/// <summary>
	/// Selects a fixed primitive operation for a context-free constant probe.
	/// No declaration lookup or target-dependent value is invented.
	/// </summary>
	internal static ResolvedBinaryExpression? BindNumericBuiltin(
		BinaryExpressionSyntax binary,
		TypeSymbol left,
		TypeSymbol right)
	{
		return TryBindNumeric(binary, left, right, left, right);
	}

	/// <summary>
	/// Binds an assignment, allowing a discard target to have no resolved left type.
	/// </summary>
	private static ResolvedBinaryExpression BindAssignment(BinaryExpressionSyntax binary, TypeSymbol? leftType, TypeSymbol? rightType)
	{
		// Discard assignment intentionally has no semantic left type. Every other assignment
		// whose operand typing is incomplete is an error-bound operation rather than a
		// fabricated successful primitive assignment.
		var isDiscard = binary.Left is IdentifierExpressionSyntax { Name: "_" };
		if (HasUnresolvedAssignmentOperand(isDiscard, leftType, rightType))
		{
			return Error(binary, leftType, rightType, BinaryBindingErrorKind.UnresolvedOperand);
		}

		return Success(
			binary,
			leftType,
			rightType,
			IdentityOrNull(leftType),
			IdentityOrNull(rightType),
			leftType ?? rightType,
			leftType ?? rightType,
			BuiltinBinaryOperatorKind.Assignment);
	}

	/// <summary>
	/// Checks whether an assignment operand is missing, treating a discard target as intentionally untyped.
	/// </summary>
	private static bool HasUnresolvedAssignmentOperand(bool isDiscard, TypeSymbol? leftType, TypeSymbol? rightType)
	{
		if (!isDiscard && leftType is null)
		{
			return true;
		}

		return rightType is null;
	}

	/// <summary>
	/// Binds equality and inequality comparisons involving null for raw pointers and native delegates.
	/// </summary>
	private static ResolvedBinaryExpression? TryBindNullEquality(
		BinaryExpressionSyntax binary,
		TypeSymbol leftSource,
		TypeSymbol rightSource,
		TypeSymbol left,
		TypeSymbol right)
	{
		if (binary.Operator is not ("==" or "!="))
		{
			return null;
		}

		if (left is RawPointerTypeSymbol leftPointer && right.Equals(TypeSymbol.Null))
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, leftPointer),
				Conversion(rightSource, right, leftPointer),
				leftPointer,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.RawPointerComparison);
		}

		if (right is RawPointerTypeSymbol rightPointer && left.Equals(TypeSymbol.Null))
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, rightPointer),
				Conversion(rightSource, right, rightPointer),
				rightPointer,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.RawPointerComparison);
		}

		if (left is DelegateTypeSymbol { IsNative: true } leftDelegate && right.Equals(TypeSymbol.Null))
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, leftDelegate),
				Conversion(rightSource, right, leftDelegate),
				leftDelegate,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.NativeDelegateEquality);
		}

		if (right is DelegateTypeSymbol { IsNative: true } rightDelegate && left.Equals(TypeSymbol.Null))
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, rightDelegate),
				Conversion(rightSource, right, rightDelegate),
				rightDelegate,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.NativeDelegateEquality);
		}

		if (FindMatchingNativeDelegate(left, right) is { } matchingDelegate)
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, matchingDelegate),
				Conversion(rightSource, right, matchingDelegate),
				matchingDelegate,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.NativeDelegateEquality);
		}

		return null;
	}

	/// <summary>
	/// Returns the shared native delegate type when both operands are native delegates of the same type.
	/// </summary>
	private static DelegateTypeSymbol? FindMatchingNativeDelegate(TypeSymbol left, TypeSymbol right)
	{
		if (left is not DelegateTypeSymbol { IsNative: true } leftNative)
		{
			return null;
		}

		if (right is not DelegateTypeSymbol { IsNative: true } rightNative)
		{
			return null;
		}

		return leftNative.Equals(rightNative) ? leftNative : null;
	}

	/// <summary>
	/// Binds raw-pointer arithmetic and comparison operators over integer and pointer operands.
	/// </summary>
	private static ResolvedBinaryExpression? TryBindRawPointer(
		BinaryExpressionSyntax binary,
		TypeSymbol leftSource,
		TypeSymbol rightSource,
		TypeSymbol left,
		TypeSymbol right)
	{
		if (left is RawPointerTypeSymbol leftPointer && TypeSymbol.IsIntegerType(right))
		{
			var kind = binary.Operator switch
			{
				"+" => BuiltinBinaryOperatorKind.RawPointerAdd,
				"-" => BuiltinBinaryOperatorKind.RawPointerSubtract,
				_ => BuiltinBinaryOperatorKind.None
			};
			if (kind != BuiltinBinaryOperatorKind.None)
			{
				return Success(
					binary,
					leftSource,
					rightSource,
					Conversion(leftSource, left, left),
					Conversion(rightSource, right, right),
					leftPointer,
					leftPointer,
					kind);
			}
		}

		if (right is RawPointerTypeSymbol rightPointer && TypeSymbol.IsIntegerType(left) && binary.Operator == "+")
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, left),
				Conversion(rightSource, right, right),
				rightPointer,
				rightPointer,
				BuiltinBinaryOperatorKind.RawPointerAddReversed);
		}

		// LLVM lowering has historically supported raw-pointer comparisons directly. Keep that
		// existing family canonical as well; no pointer-difference or other pointer arithmetic is
		// introduced here. Opaque LLVM pointers make the comparison representation independent of
		// the pointee type, exactly as the previous emitter path was.
		if (left is not RawPointerTypeSymbol leftRaw)
		{
			return null;
		}

		if (right is not RawPointerTypeSymbol)
		{
			return null;
		}

		if (binary.Operator is not ("==" or "!=" or "<" or "<=" or ">" or ">="))
		{
			return null;
		}

		return Success(
			binary,
			leftSource,
			rightSource,
			Conversion(leftSource, left, left),
			Conversion(rightSource, right, right),
			leftRaw,
			TypeSymbol.Bool,
			BuiltinBinaryOperatorKind.RawPointerComparison);
	}

	/// <summary>
	/// Binds flags bitwise operators and comparisons for two operands of the same enum type.
	/// </summary>
	private static ResolvedBinaryExpression? TryBindEnum(
		BinaryExpressionSyntax binary,
		TypeSymbol leftSource,
		TypeSymbol rightSource,
		TypeSymbol left,
		TypeSymbol right)
	{
		if (left is not EnumTypeSymbol leftEnum || right is not EnumTypeSymbol rightEnum || !leftEnum.Equals(rightEnum))
		{
			return null;
		}

		if ((binary.Operator is "|" or "&" or "^") && leftEnum.IsFlags)
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, leftEnum),
				Conversion(rightSource, right, rightEnum),
				leftEnum,
				leftEnum,
				BuiltinBinaryOperatorKind.FlagsBitwise);
		}

		if (binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
		{
			return Success(
				binary,
				leftSource,
				rightSource,
				Conversion(leftSource, left, leftEnum),
				Conversion(rightSource, right, rightEnum),
				leftEnum,
				TypeSymbol.Bool,
				BuiltinBinaryOperatorKind.EnumComparison);
		}

		return null;
	}

	/// <summary>
	/// Binds logical and comparison operators for two boolean operands.
	/// </summary>
	private static ResolvedBinaryExpression? TryBindBoolean(
		BinaryExpressionSyntax binary,
		TypeSymbol leftSource,
		TypeSymbol rightSource,
		TypeSymbol left,
		TypeSymbol right)
	{
		if (!left.Equals(TypeSymbol.Bool) || !right.Equals(TypeSymbol.Bool))
		{
			return null;
		}

		var kind = binary.Operator switch
		{
			"&&" => BuiltinBinaryOperatorKind.BooleanLogicalAnd,
			"||" => BuiltinBinaryOperatorKind.BooleanLogicalOr,
			"==" or "!=" => BuiltinBinaryOperatorKind.BooleanComparison,
			_ => BuiltinBinaryOperatorKind.None
		};
		if (kind == BuiltinBinaryOperatorKind.None)
		{
			return null;
		}

		return Success(
			binary,
			leftSource,
			rightSource,
			Conversion(leftSource, left, TypeSymbol.Bool),
			Conversion(rightSource, right, TypeSymbol.Bool),
			TypeSymbol.Bool,
			TypeSymbol.Bool,
			kind);
	}

	/// <summary>
	/// Binds arithmetic, comparison, bitwise, and shift operators for numeric scalar operands.
	/// </summary>
	private static ResolvedBinaryExpression? TryBindNumeric(
		BinaryExpressionSyntax binary,
		TypeSymbol leftSource,
		TypeSymbol rightSource,
		TypeSymbol left,
		TypeSymbol right,
		TargetContext? target = null)
	{
		var leftInteger = TypeSymbol.IsIntegerType(left);
		var rightInteger = TypeSymbol.IsIntegerType(right);
		var leftFloat = TypeSymbol.IsFloatingPointType(left);
		var rightFloat = TypeSymbol.IsFloatingPointType(right);

		if (!leftInteger && !leftFloat)
		{
			return null;
		}

		if (!rightInteger && !rightFloat)
		{
			return null;
		}

		var arithmetic = binary.Operator is "+" or "-" or "*" or "/" or "%";
		var comparison = binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=";
		var bitwise = binary.Operator is "&" or "|" or "^";
		var shift = binary.Operator is "<<" or ">>" or ">>>";

		if (leftFloat || rightFloat)
		{
			if (!arithmetic && !comparison)
			{
				return null;
			}
		}

		if (bitwise || shift)
		{
			if (!leftInteger || !rightInteger)
			{
				return null;
			}
		}

		if (!IsSupportedNumericOperator(arithmetic, comparison, bitwise, shift))
		{
			return null;
		}

		// A context-free probe has no target to resolve native integer widths, so it must not
		// fabricate a fixed-width descriptor or guess a host width.
		if (target is null)
		{
			if (IsNativeInteger(left) || IsNativeInteger(right))
			{
				return null;
			}
		}

		TypeSymbol operationType;

		if (leftFloat || rightFloat)
		{
			operationType = left.Equals(TypeSymbol.Double) || right.Equals(TypeSymbol.Double)
				? TypeSymbol.Double
				: TypeSymbol.Float;
		}
		else
		{
			// Concrete binding uses the actual target width. Context-free binding rejects native
			// operands above, so only fixed-width primitive widths remain here.
			// <summary>
			// Resolves the integer bit width for a primitive using the target when available.
			// </summary>
			int ResolveWidth(TypeSymbol type)
			{
				return target is not null ? target.GetIntegerBitWidth(type) : TypeSymbol.IntegerBitWidth(type);
			}

			var leftWidth = ResolveWidth(left);
			var rightWidth = ResolveWidth(right);
			operationType = rightWidth > leftWidth ? right : left;
		}

		var kind = SelectNumericOperatorKind(binary, left, leftFloat, rightFloat, comparison, bitwise, shift);
		var useUnsignedIntegerSemantics = UsesUnsignedIntegerSemantics(leftInteger, rightInteger, left, right);

		return Success(
			binary,
			leftSource,
			rightSource,
			Conversion(leftSource, left, operationType),
			Conversion(rightSource, right, operationType),
			operationType,
			comparison ? TypeSymbol.Bool : operationType,
			kind,
			useUnsignedIntegerSemantics: useUnsignedIntegerSemantics);
	}

	/// <summary>
	/// Checks whether the operator belongs to one of the supported numeric operator categories.
	/// </summary>
	private static bool IsSupportedNumericOperator(
		bool arithmetic,
		bool comparison,
		bool bitwise,
		bool shift)
	{
		if (arithmetic)
		{
			return true;
		}

		if (comparison)
		{
			return true;
		}

		if (bitwise)
		{
			return true;
		}

		return shift;
	}

	/// <summary>
	/// Selects the builtin operator kind for a numeric binary expression from its operator category.
	/// </summary>
	private static BuiltinBinaryOperatorKind SelectNumericOperatorKind(
		BinaryExpressionSyntax binary,
		TypeSymbol left,
		bool leftFloat,
		bool rightFloat,
		bool comparison,
		bool bitwise,
		bool shift)
	{
		if (comparison)
		{
			if (leftFloat || rightFloat)
			{
				return BuiltinBinaryOperatorKind.FloatingComparison;
			}

			return BuiltinBinaryOperatorKind.IntegerComparison;
		}

		if (bitwise)
		{
			return BuiltinBinaryOperatorKind.IntegerBitwise;
		}

		if (shift)
		{
			return binary.Operator switch
			{
				"<<" => BuiltinBinaryOperatorKind.ShiftLeft,
				">>" when TypeSymbol.IsSignedIntegerType(left) => BuiltinBinaryOperatorKind.ShiftRightArithmetic,
				_ => BuiltinBinaryOperatorKind.ShiftRightLogical
			};
		}

		if (leftFloat || rightFloat)
		{
			return BuiltinBinaryOperatorKind.FloatingArithmetic;
		}

		return BuiltinBinaryOperatorKind.IntegerArithmetic;
	}

	/// <summary>
	/// Determines whether integer arithmetic uses unsigned semantics when either integer operand is unsigned.
	/// </summary>
	private static bool UsesUnsignedIntegerSemantics(
		bool leftInteger,
		bool rightInteger,
		TypeSymbol left,
		TypeSymbol right)
	{
		if (!leftInteger)
		{
			return false;
		}

		if (!rightInteger)
		{
			return false;
		}

		if (!TypeSymbol.IsSignedIntegerType(left))
		{
			return true;
		}

		return !TypeSymbol.IsSignedIntegerType(right);
	}

	/// <summary>
	/// Classifies a user-defined operator argument conversion, including a preceding pointer dereference.
	/// </summary>
	internal static BinaryOperandConversion? ClassifyOperatorArgumentConversion(TypeSymbol source, TypeSymbol target)
	{
		var value = ValueOperand(source);

		if (target.Equals(source))
		{
			return new BinaryOperandConversion(
				source,
				value,
				target,
				Dereference: false,
				BinaryNumericConversionKind.None);
		}

		if (TypeSymbol.IsIntegerType(source) && TypeSymbol.IsIntegerType(target))
		{
			return new BinaryOperandConversion(
				source,
				source,
				target,
				Dereference: false,
				BinaryNumericConversionKind.IntegerWidth);
		}

		if (TypeSymbol.IsIntegerType(source) && TypeSymbol.IsFloatingPointType(target))
		{
			return new BinaryOperandConversion(
				source,
				source,
				target,
				Dereference: false,
				BinaryNumericConversionKind.IntegerToFloating);
		}

		return null;
	}

	/// <summary>
	/// Builds the operand conversion descriptor for a builtin operation from its source and target types.
	/// </summary>
	private static BinaryOperandConversion Conversion(TypeSymbol source, TypeSymbol value, TypeSymbol target)
	{
		var dereference = source is PointerTypeSymbol;
		var numeric = BinaryNumericConversionKind.None;

		if (!value.Equals(target))
		{
			if (TypeSymbol.IsIntegerType(value) && TypeSymbol.IsIntegerType(target))
			{
				numeric = BinaryNumericConversionKind.IntegerWidth;
			}
			else if (TypeSymbol.IsIntegerType(value) && TypeSymbol.IsFloatingPointType(target))
			{
				numeric = BinaryNumericConversionKind.IntegerToFloating;
			}
			else if (value.Equals(TypeSymbol.Float) && target.Equals(TypeSymbol.Double))
			{
				numeric = BinaryNumericConversionKind.FloatToDouble;
			}
		}

		return new BinaryOperandConversion(source, value, target, dereference, numeric);
	}

	/// <summary>
	/// Checks whether the type is one of the native-sized signed or unsigned integer types.
	/// </summary>
	private static bool IsNativeInteger(TypeSymbol type)
	{
		return type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt);
	}

	/// <summary>
	/// Creates an identity conversion descriptor, or returns null when the operand has no type.
	/// </summary>
	private static BinaryOperandConversion? IdentityOrNull(TypeSymbol? type)
	{
		if (type is null)
		{
			return null;
		}

		return new BinaryOperandConversion(
			type,
			ValueOperand(type),
			type,
			false,
			BinaryNumericConversionKind.None);
	}

	/// <summary>
	/// Returns the dereferenced value type for a pointer operand and the original type otherwise.
	/// </summary>
	private static TypeSymbol ValueOperand(TypeSymbol type)
	{
		if (type is PointerTypeSymbol pointer)
		{
			return pointer.ReferencedType;
		}

		return type;
	}

	/// <summary>
	/// Checks whether one operand is an enum and the other is an integer, which is rejected unless converted.
	/// </summary>
	private static bool IsEnumIntegerMix(TypeSymbol left, TypeSymbol right)
	{
		if (left is EnumTypeSymbol && TypeSymbol.IsIntegerType(right))
		{
			return true;
		}

		return right is EnumTypeSymbol && TypeSymbol.IsIntegerType(left);
	}

	/// <summary>
	/// Checks whether the expression is a string literal or a concatenation of constant strings.
	/// </summary>
	private static bool IsConstantStringExpression(ExpressionSyntax expression)
	{
		return expression switch
		{
			StringLiteralExpressionSyntax => true,
			BinaryExpressionSyntax binary when binary.Operator == "+" =>
				IsConstantStringExpression(binary.Left) && IsConstantStringExpression(binary.Right),
			_ => false
		};
	}

	/// <summary>
	/// Creates a successful binding descriptor from the selected builtin operation and conversions.
	/// </summary>
	private static ResolvedBinaryExpression Success(
		BinaryExpressionSyntax binary,
		TypeSymbol? leftType,
		TypeSymbol? rightType,
		BinaryOperandConversion? leftConversion,
		BinaryOperandConversion? rightConversion,
		TypeSymbol? operationType,
		TypeSymbol? resultType,
		BuiltinBinaryOperatorKind kind,
		FunctionSymbol? overload = null,
		bool useUnsignedIntegerSemantics = false)
	{
		return new ResolvedBinaryExpression(
			binary,
			BinaryBindingState.Success,
			leftType,
			rightType,
			leftConversion,
			rightConversion,
			operationType,
			resultType,
			kind,
			overload,
			useUnsignedIntegerSemantics);
	}

	/// <summary>
	/// Creates an error binding descriptor for the failed operation.
	/// </summary>
	private static ResolvedBinaryExpression Error(
		BinaryExpressionSyntax binary,
		TypeSymbol? leftType,
		TypeSymbol? rightType,
		BinaryBindingErrorKind errorKind,
		TypeSymbol? errorOwnerType = null)
	{
		return new ResolvedBinaryExpression(
			binary,
			BinaryBindingState.Error,
			leftType,
			rightType,
			null,
			null,
			null,
			null,
			BuiltinBinaryOperatorKind.None,
			errorKind: errorKind,
			errorOwnerType: errorOwnerType);
	}
}
