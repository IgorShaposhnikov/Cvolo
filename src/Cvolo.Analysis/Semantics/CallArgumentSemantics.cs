using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Semantic adjustment of one selected source argument before ABI lowering.
/// Default materialization and target typing have no independent source
/// value type. Receiver and variadic ABI adjustments are separate contracts.
/// </summary>
public enum CallArgumentConversionKind
{
	Identity,
	ContextualNull,
	ReferenceQualification,
	ArrayToSlice,
	ReferenceArrayToSlice,
	Borrow,
	Dereference,
	IntegerWidth,
	IntegerToFloating,
	FloatToDouble,
	ArrayToString,
	SliceToString,
	TargetTypedCallable,
	DefaultMaterialization,
	Variadic
}

/// <summary>
/// Common applicability and rank contract. Selection and the bound argument
/// producer consume the same rules; neither chooses a different overload
/// based on the destination of an invocation.
/// </summary>
internal static class CallArgumentSemantics
{
	internal static (CallArgumentConversionKind Kind, int Rank)? Classify(TypeSymbol parameter, TypeSymbol argument,
		ExpressionSyntax? expression, BindingContext context, FunctionSymbol? target = null)
	{
		if (argument == OverloadResolver.UnresolvedArgument)
			return null;

		if (argument == OverloadResolver.DeferredCallableArgument)
			return parameter is DelegateTypeSymbol ? (CallArgumentConversionKind.TargetTypedCallable, 4) : null;

		if (parameter.Equals(argument))
			return (CallArgumentConversionKind.Identity, 4);

		if (argument.Equals(TypeSymbol.Null) && (parameter is RawPointerTypeSymbol
			|| parameter is UnionTypeSymbol { IsOption: true } || parameter is DelegateTypeSymbol { IsNative: true }))
			return (CallArgumentConversionKind.ContextualNull, 3);

		if (parameter is PointerTypeSymbol parameterPointer && argument is PointerTypeSymbol argumentPointer
			&& parameterPointer.ReferencedType is SliceTypeSymbol sliceType && argumentPointer.ReferencedType is ArrayTypeSymbol arrayType
			&& sliceType.ElementType.Equals(arrayType.ElementType))
		{
			if (parameterPointer.IsMutable && !argumentPointer.IsMutable)
				return null;

			return (CallArgumentConversionKind.ReferenceArrayToSlice, parameterPointer.IsMutable == argumentPointer.IsMutable ? 3 : 2);
		}

		if (expression is BorrowExpressionSyntax borrowExpression
			&& parameter is PointerTypeSymbol mutableBorrow && mutableBorrow.IsMutable
			&& argument is PointerTypeSymbol readonlyBorrow && !readonlyBorrow.IsMutable
			&& mutableBorrow.ReferencedType.Equals(readonlyBorrow.ReferencedType)
			&& (target?.IsContractDispatchSpecialization == true
				|| mutableBorrow.ReferencedType is InterfaceTypeSymbol or ProtocolTypeSymbol)
			&& context.BorrowedStorageMutability.TryGetValue(borrowExpression, out var borrowedStorageMutable)
			&& borrowedStorageMutable)
			return (CallArgumentConversionKind.Borrow, 2);

		if (parameter is PointerTypeSymbol pointerParameter && argument is PointerTypeSymbol pointerArgument
			&& pointerParameter.ReferencedType.Equals(pointerArgument.ReferencedType))
		{
			if (pointerParameter.IsMutable && !pointerArgument.IsMutable)
				return null;

			return (CallArgumentConversionKind.ReferenceQualification, pointerParameter.IsMutable == pointerArgument.IsMutable ? 3 : 2);
		}

		if (parameter is SliceTypeSymbol slice && argument is ArrayTypeSymbol array && slice.ElementType.Equals(array.ElementType))
			return (CallArgumentConversionKind.ArrayToSlice, 3);

		if (parameter is PointerTypeSymbol pointer && pointer.ReferencedType.Equals(argument))
			return (CallArgumentConversionKind.Borrow, 2);

		if (argument is PointerTypeSymbol dereferencedArgumentPointer && parameter.Equals(dereferencedArgumentPointer.ReferencedType))
			return (CallArgumentConversionKind.Dereference, 2);

		if (NumericConversionSemantics.IsImplicitConversionAllowed(parameter, argument, expression, context))
		{
			if (TypeSymbol.IsFloatingPointType(parameter))
				return (TypeSymbol.IsFloatingPointType(argument) ? CallArgumentConversionKind.FloatToDouble : CallArgumentConversionKind.IntegerToFloating, 1);

			return (CallArgumentConversionKind.IntegerWidth, 1);
		}

		if (TypeSymbol.IsNumericIntegerType(parameter) && TypeSymbol.IsNumericIntegerType(argument) && !parameter.Equals(argument))
			return (CallArgumentConversionKind.IntegerWidth, 1);

		if (parameter.Name == "string")
		{
			if (argument is ArrayTypeSymbol charArray && charArray.ElementType.Name == "char")
				return (CallArgumentConversionKind.ArrayToString, 1);

			if (argument is SliceTypeSymbol charSlice && charSlice.ElementType.Name == "char")
				return (CallArgumentConversionKind.SliceToString, 1);
		}

		return null;
	}
}
