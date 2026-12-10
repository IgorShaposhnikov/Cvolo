using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

internal enum ScalarUnaryKind
{
	Plus,
	Negate,
	BitwiseNot,
	LogicalNot,
	IntegerCast,
	PrefixIncrement,
	PrefixDecrement,
	PostfixIncrement,
	PostfixDecrement,
	NumericCast
}

/// <summary>
/// Selected builtin scalar unary semantics. This finite descriptor is
/// independent of syntax, lexical names and backend representation.
/// </summary>
internal sealed record ResolvedScalarUnary(ScalarUnaryKind Kind, TypeIdentity OperandType, TypeIdentity ResultType)
{
	internal bool IsMutation => Kind is ScalarUnaryKind.PrefixIncrement or ScalarUnaryKind.PrefixDecrement
		or ScalarUnaryKind.PostfixIncrement or ScalarUnaryKind.PostfixDecrement;

	internal bool IsValid()
	{
		var integer = ScalarPrimitiveFacts.IsNumericInteger(OperandType);
		var numeric = integer || ScalarPrimitiveFacts.IsFloating(OperandType);
		var sameType = OperandType.Equals(ResultType);
		return Kind switch
		{
			ScalarUnaryKind.LogicalNot => sameType && OperandType.Equals(TypeSymbol.Bool.Identity),
			ScalarUnaryKind.IntegerCast => ScalarPrimitiveFacts.IsInteger(OperandType) && ScalarPrimitiveFacts.IsInteger(ResultType),
			ScalarUnaryKind.NumericCast => (ScalarPrimitiveFacts.IsInteger(OperandType) || ScalarPrimitiveFacts.IsFloating(OperandType))
				&& (ScalarPrimitiveFacts.IsInteger(ResultType) || ScalarPrimitiveFacts.IsFloating(ResultType))
				&& (ScalarPrimitiveFacts.IsFloating(OperandType) || ScalarPrimitiveFacts.IsFloating(ResultType)),
			ScalarUnaryKind.Plus or ScalarUnaryKind.Negate => numeric && sameType,
			ScalarUnaryKind.BitwiseNot
				or ScalarUnaryKind.PrefixIncrement or ScalarUnaryKind.PrefixDecrement
				or ScalarUnaryKind.PostfixIncrement or ScalarUnaryKind.PostfixDecrement => integer && sameType,
			_ => false
		};
	}
}

/// <summary>
/// Enum conversion and complement modes retain nominal identity and the
/// existing distinction between checked and unchecked integer conversion.
/// </summary>
internal enum EnumUnaryKind
{
	FlagsComplement,
	EnumToInteger,
	EnumToEnum,
	CheckedIntegerToEnum,
	UncheckedIntegerToEnum
}
