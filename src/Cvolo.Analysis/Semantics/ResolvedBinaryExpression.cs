using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Final semantic state of one binary-expression binding in a <see cref="BindingContext"/>.
/// </summary>
public enum BinaryBindingState
{
	/// <summary>
	/// Binding completed and selected a valid semantic operation.
	/// </summary>
	Success,

	/// <summary>
	/// Binding failed and recorded an error reason.
	/// </summary>
	Error
}

/// <summary>
/// Compiler-owned builtin operation selected for a binary expression.
/// User-defined operators use <see cref="ResolvedBinaryExpression.OperatorOverload"/> instead.
/// </summary>
public enum BuiltinBinaryOperatorKind
{
	/// <summary>
	/// No builtin operation was selected.
	/// </summary>
	None,

	/// <summary>
	/// Plain assignment of the right operand to the left target.
	/// </summary>
	Assignment,

	/// <summary>
	/// Concatenation of compile-time constant string operands.
	/// </summary>
	ConstantStringConcatenation,

	/// <summary>
	/// Concatenation of two string values.
	/// </summary>
	StringConcatenation,

	/// <summary>
	/// Equality or inequality comparison of string values.
	/// </summary>
	StringComparison,

	/// <summary>
	/// Equality or inequality comparison involving native delegates.
	/// </summary>
	NativeDelegateEquality,

	/// <summary>
	/// Arithmetic operation on numeric integer operands.
	/// </summary>
	IntegerArithmetic,

	/// <summary>
	/// Arithmetic operation on floating-point operands.
	/// </summary>
	FloatingArithmetic,

	/// <summary>
	/// Ordering or equality comparison of numeric integer operands.
	/// </summary>
	IntegerComparison,

	/// <summary>
	/// Ordering or equality comparison of floating-point operands.
	/// </summary>
	FloatingComparison,

	/// <summary>
	/// Equality or inequality comparison of boolean operands.
	/// </summary>
	BooleanComparison,

	/// <summary>
	/// Logical conjunction of boolean operands.
	/// </summary>
	BooleanLogicalAnd,

	/// <summary>
	/// Logical disjunction of boolean operands.
	/// </summary>
	BooleanLogicalOr,

	/// <summary>
	/// Bitwise operation on integer operands.
	/// </summary>
	IntegerBitwise,

	/// <summary>
	/// Bitwise combination of flags enum values.
	/// </summary>
	FlagsBitwise,

	/// <summary>
	/// Left shift of an integer operand.
	/// </summary>
	ShiftLeft,

	/// <summary>
	/// Arithmetic right shift of a signed integer operand.
	/// </summary>
	ShiftRightArithmetic,

	/// <summary>
	/// Logical right shift of an integer operand.
	/// </summary>
	ShiftRightLogical,

	/// <summary>
	/// Adds an integer offset to a raw pointer on the left.
	/// </summary>
	RawPointerAdd,

	/// <summary>
	/// Adds an integer offset on the left to a raw pointer on the right.
	/// </summary>
	RawPointerAddReversed,

	/// <summary>
	/// Subtracts an integer offset from a raw pointer on the left.
	/// </summary>
	RawPointerSubtract,

	/// <summary>
	/// Equality or ordering comparison of raw pointers.
	/// </summary>
	RawPointerComparison,

	/// <summary>
	/// Equality or ordering comparison of enum values.
	/// </summary>
	EnumComparison
}

/// <summary>
/// Numeric conversion, if any, performed after an optional reference dereference.
/// </summary>
public enum BinaryNumericConversionKind
{
	/// <summary>
	/// No numeric conversion is applied.
	/// </summary>
	None,

	/// <summary>
	/// Converts between integer types of different widths.
	/// </summary>
	IntegerWidth,

	/// <summary>
	/// Converts an integer value to a floating-point type.
	/// </summary>
	IntegerToFloating,

	/// <summary>
	/// Widens a single-precision float to double precision.
	/// </summary>
	FloatToDouble
}

/// <summary>
/// Complete conversion selected for one operand of a binary expression. A safe reference may first
/// be dereferenced and then receive one numeric conversion; code generation consumes this descriptor
/// rather than independently inferring a promotion.
/// </summary>
public sealed record BinaryOperandConversion(
	TypeSymbol SourceType,
	TypeSymbol ValueType,
	TypeSymbol TargetType,
	bool Dereference,
	BinaryNumericConversionKind NumericKind)
{
	/// <summary>
	/// True when no dereference or numeric conversion applies and the source type matches the target.
	/// </summary>
	public bool IsIdentity
	{
		get
		{
			if (Dereference)
			{
				return false;
			}

			if (NumericKind != BinaryNumericConversionKind.None)
			{
				return false;
			}

			return SourceType.Equals(TargetType);
		}
	}
}

/// <summary>
/// Reason retained by an error-bound binary expression for one-shot diagnostics.
/// </summary>
public enum BinaryBindingErrorKind
{
	/// <summary>
	/// No binding error was recorded.
	/// </summary>
	None,

	/// <summary>
	/// One or both operand types could not be resolved yet.
	/// </summary>
	UnresolvedOperand,

	/// <summary>
	/// An enum operand was mixed with an integer operand without an explicit conversion.
	/// </summary>
	EnumIntegerMix,

	/// <summary>
	/// String concatenation involves operands that are not both constant strings.
	/// </summary>
	DynamicStringConcatenation,

	/// <summary>
	/// Operator overloads exist for the operator but none matches the operand types.
	/// </summary>
	OperatorOverloadNoMatch,

	/// <summary>
	/// The operator is not valid for the operand types.
	/// </summary>
	InvalidOperator
}

/// <summary>
/// Canonical semantic operation for one <see cref="BinaryExpressionSyntax"/>. The descriptor owns
/// operand types, conversions, selected builtin/user-defined operation, and final result type.
/// </summary>
public sealed class ResolvedBinaryExpression
{
	/// <summary>
	/// Creates a descriptor from the resolved operand, conversion, and operation facts.
	/// </summary>
	public ResolvedBinaryExpression(
		BinaryExpressionSyntax syntax,
		BinaryBindingState state,
		TypeSymbol? leftType,
		TypeSymbol? rightType,
		BinaryOperandConversion? leftConversion,
		BinaryOperandConversion? rightConversion,
		TypeSymbol? operationType,
		TypeSymbol? resultType,
		BuiltinBinaryOperatorKind builtinOperatorKind,
		FunctionSymbol? operatorOverload = null,
		bool useUnsignedIntegerSemantics = false,
		BinaryBindingErrorKind errorKind = BinaryBindingErrorKind.None,
		TypeSymbol? errorOwnerType = null)
	{
		Syntax = syntax;
		State = state;
		LeftType = leftType;
		RightType = rightType;
		LeftConversion = leftConversion;
		RightConversion = rightConversion;
		OperationType = operationType;
		ResultType = resultType;
		BuiltinOperatorKind = builtinOperatorKind;
		OperatorOverload = operatorOverload;
		UseUnsignedIntegerSemantics = useUnsignedIntegerSemantics;
		ErrorKind = errorKind;
		ErrorOwnerType = errorOwnerType;
	}

	/// <summary>
	/// The binary-expression syntax this descriptor was resolved from.
	/// </summary>
	public BinaryExpressionSyntax Syntax { get; }

	/// <summary>
	/// The operator text written in the source expression.
	/// </summary>
	public string Operator
	{
		get => Syntax.Operator;
	}

	/// <summary>
	/// Whether binding succeeded or recorded an error.
	/// </summary>
	public BinaryBindingState State { get; }

	/// <summary>
	/// The resolved left operand type, or <see langword="null"/> when unknown.
	/// </summary>
	public TypeSymbol? LeftType { get; }

	/// <summary>
	/// The resolved right operand type, or <see langword="null"/> when unknown.
	/// </summary>
	public TypeSymbol? RightType { get; }

	/// <summary>
	/// The conversion selected for the left operand, when one is needed.
	/// </summary>
	public BinaryOperandConversion? LeftConversion { get; }

	/// <summary>
	/// The conversion selected for the right operand, when one is needed.
	/// </summary>
	public BinaryOperandConversion? RightConversion { get; }

	/// <summary>
	/// The common operation type used by the selected operator.
	/// </summary>
	public TypeSymbol? OperationType { get; }

	/// <summary>
	/// The final result type of the expression.
	/// </summary>
	public TypeSymbol? ResultType { get; }

	/// <summary>
	/// The selected builtin operator kind, or none for user-defined or failed operations.
	/// </summary>
	public BuiltinBinaryOperatorKind BuiltinOperatorKind { get; }

	/// <summary>
	/// The selected user-defined operator function, when one was chosen.
	/// </summary>
	public FunctionSymbol? OperatorOverload { get; }

	/// <summary>
	/// True when the integer operation uses unsigned semantics.
	/// </summary>
	public bool UseUnsignedIntegerSemantics { get; }

	/// <summary>
	/// The binding error classification, or none when binding succeeded.
	/// </summary>
	public BinaryBindingErrorKind ErrorKind { get; }

	/// <summary>
	/// The operand type that declares a matching operator overload when no overload matched.
	/// </summary>
	public TypeSymbol? ErrorOwnerType { get; }

	/// <summary>
	/// True when a user-defined operator overload was selected instead of a builtin operation.
	/// </summary>
	public bool IsUserDefined => OperatorOverload is not null;

	/// <summary>
	/// True when binding completed successfully.
	/// </summary>
	public bool IsSuccess => State == BinaryBindingState.Success;

	/// <summary>
	/// Whether this builtin integer comparison orders by unsigned semantics. Derived solely from the
	/// canonical common integer type recorded during binding: an unsigned common type inside the
	/// numeric-integer domain selects unsigned LLVM predicates. char and enum operands are not part
	/// of that domain (see <see cref="TypeSymbol.IsNumericIntegerType"/>) and keep existing lowering.
	/// </summary>
	public bool IsUnsignedIntegerComparison
	{
		get
		{
			if (BuiltinOperatorKind != BuiltinBinaryOperatorKind.IntegerComparison)
			{
				return false;
			}

			if (OperationType is not { } operationType)
			{
				return false;
			}

			if (!TypeSymbol.IsNumericIntegerType(operationType))
			{
				return false;
			}

			return !TypeSymbol.IsSignedIntegerType(operationType);
		}
	}

	/// <summary>
	/// Whether this builtin division/remainder must guard against a zero divisor at runtime.
	/// True only for the builtin numeric-integer domain (never user-defined operators, never
	/// floating-point, never char/enum/pointer operands).
	/// </summary>
	public bool IntegerEdgeCheckDivisorNonZero
	{
		get
		{
			if (BuiltinOperatorKind != BuiltinBinaryOperatorKind.IntegerArithmetic)
			{
				return false;
			}

			if (Operator is not ("/" or "%"))
			{
				return false;
			}

			if (OperationType is not { } arithmeticType)
			{
				return false;
			}

			if (!TypeSymbol.IsNumericIntegerType(arithmeticType))
			{
				return false;
			}

			return !IsUserDefined;
		}
	}

	/// <summary>
	/// Whether this signed division/remainder must also guard against the <c>MIN / -1</c> overflow
	/// pair. Composable with <see cref="IntegerEdgeCheckDivisorNonZero"/>: signed operations carry
	/// both guards on the one bound operation.
	/// </summary>
	public bool IntegerEdgeCheckSignedMinMinusOne
	{
		get
		{
			if (!IntegerEdgeCheckDivisorNonZero)
			{
				return false;
			}

			if (UseUnsignedIntegerSemantics)
			{
				return false;
			}

			if (OperationType is not { } signedArithmeticType)
			{
				return false;
			}

			return TypeSymbol.IsSignedIntegerType(signedArithmeticType);
		}
	}

	/// <summary>
	/// Whether this builtin shift must guard its count against the <c>[0, W)</c> domain. Applies to
	/// all three shift flavors over the builtin numeric-integer domain only.
	/// </summary>
	public bool IntegerEdgeCheckShiftCountDomain
	{
		get
		{
			if (BuiltinOperatorKind is not (
				BuiltinBinaryOperatorKind.ShiftLeft
				or BuiltinBinaryOperatorKind.ShiftRightArithmetic
				or BuiltinBinaryOperatorKind.ShiftRightLogical))
			{
				return false;
			}

			if (OperationType is not { } shiftType)
			{
				return false;
			}

			if (!TypeSymbol.IsNumericIntegerType(shiftType))
			{
				return false;
			}

			return !IsUserDefined;
		}
	}

	/// <summary>
	/// Returns the semantic bit width against which edge validity is measured on the actual target.
	/// For division/remainder this is the width of the canonical common integer type. For shifts it
	/// is the width of the bound left-value contract (a <c>byte</c> operand stays 8 bits wide even
	/// when a backend temporarily widens it). Returns 0 when no integer-edge guard applies.
	/// </summary>
	public int GetIntegerEdgeValueBitWidth(TargetContext target)
	{
		ArgumentNullException.ThrowIfNull(target);

		if (IntegerEdgeCheckShiftCountDomain && LeftConversion is { } shiftConversion)
		{
			return target.GetIntegerBitWidth(shiftConversion.ValueType);
		}

		if (IntegerEdgeCheckDivisorNonZero && OperationType is { } edgeType)
		{
			return target.GetIntegerBitWidth(edgeType);
		}

		return 0;
	}

	/// <summary>
	/// Whether any integer-edge runtime guard applies to this bound operation.
	/// </summary>
	public bool HasIntegerEdgeGuards
	{
		get
		{
			if (IntegerEdgeCheckDivisorNonZero)
			{
				return true;
			}

			return IntegerEdgeCheckShiftCountDomain;
		}
	}
}
