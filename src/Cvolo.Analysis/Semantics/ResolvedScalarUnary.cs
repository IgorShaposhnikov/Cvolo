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
	PostfixDecrement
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
		var integer = OperandType.Equals(TypeSymbol.Int.Identity) || OperandType.Equals(TypeSymbol.Long.Identity);
		var sameType = OperandType.Equals(ResultType);
		return Kind switch
		{
			ScalarUnaryKind.LogicalNot => sameType && OperandType.Equals(TypeSymbol.Bool.Identity),
			ScalarUnaryKind.IntegerCast => integer && (ResultType.Equals(TypeSymbol.Int.Identity) || ResultType.Equals(TypeSymbol.Long.Identity)),
			ScalarUnaryKind.Plus or ScalarUnaryKind.Negate or ScalarUnaryKind.BitwiseNot
				or ScalarUnaryKind.PrefixIncrement or ScalarUnaryKind.PrefixDecrement
				or ScalarUnaryKind.PostfixIncrement or ScalarUnaryKind.PostfixDecrement => integer && sameType,
			_ => false
		};
	}
}
