using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Identifies the selected builtin scalar unary operation.
/// </summary>
internal enum ScalarUnaryKind
{
	/// <summary>
	/// Unary plus, which preserves the numeric operand value.
	/// </summary>
	Plus,

	/// <summary>
	/// Arithmetic negation of a numeric operand.
	/// </summary>
	Negate,

	/// <summary>
	/// Bitwise complement of an integer operand.
	/// </summary>
	BitwiseNot,

	/// <summary>
	/// Logical negation of a boolean operand.
	/// </summary>
	LogicalNot,

	/// <summary>
	/// Convert between integer primitive types.
	/// </summary>
	IntegerCast,

	/// <summary>
	/// Increment a value and yield the updated result.
	/// </summary>
	PrefixIncrement,

	/// <summary>
	/// Decrement a value and yield the updated result.
	/// </summary>
	PrefixDecrement,

	/// <summary>
	/// Increment a value and yield the previous result.
	/// </summary>
	PostfixIncrement,

	/// <summary>
	/// Decrement a value and yield the previous result.
	/// </summary>
	PostfixDecrement,

	/// <summary>
	/// Convert between integer and floating-point primitive types.
	/// </summary>
	NumericCast
}

/// <summary>
/// Selected builtin scalar unary semantics. This finite descriptor is
/// independent of syntax, lexical names and backend representation.
/// </summary>
internal sealed record ResolvedScalarUnary(ScalarUnaryKind Kind, TypeIdentity OperandType, TypeIdentity ResultType)
{
	/// <summary>
	/// True when the operation mutates its operand through increment or decrement.
	/// </summary>
	internal bool IsMutation => Kind is ScalarUnaryKind.PrefixIncrement or ScalarUnaryKind.PrefixDecrement
		or ScalarUnaryKind.PostfixIncrement or ScalarUnaryKind.PostfixDecrement;

	/// <summary>
	/// Checks that the selected operation is valid for the operand and result types.
	/// </summary>
	internal bool IsValid()
	{
		var integer = ScalarPrimitiveFacts.IsNumericInteger(OperandType);
		var numeric = integer || ScalarPrimitiveFacts.IsFloating(OperandType);
		var sameType = OperandType.Equals(ResultType);

		switch (Kind)
		{
			case ScalarUnaryKind.LogicalNot:
				return sameType && OperandType.Equals(TypeSymbol.Bool.Identity);

			case ScalarUnaryKind.IntegerCast:
				return ScalarPrimitiveFacts.IsInteger(OperandType) && ScalarPrimitiveFacts.IsInteger(ResultType);

			case ScalarUnaryKind.NumericCast:
				return IsValidNumericCast();

			case ScalarUnaryKind.Plus:
			case ScalarUnaryKind.Negate:
				return numeric && sameType;

			case ScalarUnaryKind.BitwiseNot:
			case ScalarUnaryKind.PrefixIncrement:
			case ScalarUnaryKind.PrefixDecrement:
			case ScalarUnaryKind.PostfixIncrement:
			case ScalarUnaryKind.PostfixDecrement:
				return integer && sameType;

			default:
				return false;
		}
	}

	/// <summary>
	/// Validates a numeric cast by requiring numeric operands on both sides and a floating-point side.
	/// </summary>
	private bool IsValidNumericCast()
	{
		if (!IsIntegerOrFloating(OperandType))
		{
			return false;
		}

		if (!IsIntegerOrFloating(ResultType))
		{
			return false;
		}

		return ScalarPrimitiveFacts.IsFloating(OperandType) || ScalarPrimitiveFacts.IsFloating(ResultType);
	}

	/// <summary>
	/// Checks whether the type is an integer or floating-point primitive.
	/// </summary>
	private static bool IsIntegerOrFloating(TypeIdentity type)
	{
		return ScalarPrimitiveFacts.IsInteger(type) || ScalarPrimitiveFacts.IsFloating(type);
	}
}

/// <summary>
/// Enum conversion and complement modes retain nominal identity and the
/// existing distinction between checked and unchecked integer conversion.
/// </summary>
internal enum EnumUnaryKind
{
	/// <summary>
	/// Bitwise complement of a flags enum value.
	/// </summary>
	FlagsComplement,

	/// <summary>
	/// Convert an enum value to its underlying integer type.
	/// </summary>
	EnumToInteger,

	/// <summary>
	/// Convert between two enum types.
	/// </summary>
	EnumToEnum,

	/// <summary>
	/// Convert an integer to an enum with overflow checking.
	/// </summary>
	CheckedIntegerToEnum,

	/// <summary>
	/// Convert an integer to an enum without overflow checking.
	/// </summary>
	UncheckedIntegerToEnum
}
