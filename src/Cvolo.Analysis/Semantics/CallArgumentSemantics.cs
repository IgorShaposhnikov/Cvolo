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
	/// <summary>
	/// The argument already matches the parameter type without adjustment.
	/// </summary>
	Identity,

	/// <summary>
	/// A null literal is adapted to a nullable pointer, Option, or native delegate parameter.
	/// </summary>
	ContextualNull,

	/// <summary>
	/// Pointer mutability or qualification is adjusted for the parameter.
	/// </summary>
	ReferenceQualification,

	/// <summary>
	/// An array argument is converted to a slice of the same element type.
	/// </summary>
	ArrayToSlice,

	/// <summary>
	/// A reference pointer to an array is converted to a reference pointer to a slice.
	/// </summary>
	ReferenceArrayToSlice,

	/// <summary>
	/// A value or pointer is borrowed to match the parameter.
	/// </summary>
	Borrow,

	/// <summary>
	/// A pointer argument is dereferenced to match the parameter.
	/// </summary>
	Dereference,

	/// <summary>
	/// An integer argument is widened or narrowed to the parameter width.
	/// </summary>
	IntegerWidth,

	/// <summary>
	/// An integer argument is converted to a floating-point parameter.
	/// </summary>
	IntegerToFloating,

	/// <summary>
	/// A float argument is widened to a double parameter.
	/// </summary>
	FloatToDouble,

	/// <summary>
	/// A character array argument is converted to a string parameter.
	/// </summary>
	ArrayToString,

	/// <summary>
	/// A character slice argument is converted to a string parameter.
	/// </summary>
	SliceToString,

	/// <summary>
	/// A deferred callable argument is converted to a target delegate type.
	/// </summary>
	TargetTypedCallable,

	/// <summary>
	/// An omitted argument is materialized from the parameter default.
	/// </summary>
	DefaultMaterialization,

	/// <summary>
	/// A variadic argument is adjusted for variadic ABI passing.
	/// </summary>
	Variadic
}

/// <summary>
/// Common applicability and rank contract. Selection and the bound argument
/// producer consume the same rules; neither chooses a different overload
/// based on the destination of an invocation.
/// </summary>
internal static class CallArgumentSemantics
{
	/// <summary>
	/// Classifies the conversion and rank for one source argument against a parameter type.
	/// </summary>
	internal static (CallArgumentConversionKind Kind, int Rank)? Classify(
		TypeSymbol parameter,
		TypeSymbol argument,
		ExpressionSyntax? expression,
		BindingContext context,
		FunctionSymbol? target = null)
	{
		if (argument == OverloadResolver.UnresolvedArgument)
		{
			return null;
		}

		if (argument == OverloadResolver.DeferredCallableArgument)
		{
			if (parameter is DelegateTypeSymbol)
			{
				return (CallArgumentConversionKind.TargetTypedCallable, 4);
			}

			return null;
		}

		if (parameter.Equals(argument))
		{
			return (CallArgumentConversionKind.Identity, 4);
		}

		if (argument.Equals(TypeSymbol.Null) && IsContextualNullParameter(parameter))
		{
			return (CallArgumentConversionKind.ContextualNull, 3);
		}

		if (TryClassifyReferenceArrayToSlice(parameter, argument, out var referenceArrayToSlice))
		{
			return referenceArrayToSlice;
		}

		if (IsMutableBorrowConversion(parameter, argument, expression, context, target))
		{
			return (CallArgumentConversionKind.Borrow, 2);
		}

		if (TryClassifyPointerQualification(parameter, argument, out var pointerQualification))
		{
			return pointerQualification;
		}

		if (parameter is SliceTypeSymbol slice && argument is ArrayTypeSymbol array && slice.ElementType.Equals(array.ElementType))
		{
			return (CallArgumentConversionKind.ArrayToSlice, 3);
		}

		if (parameter is PointerTypeSymbol pointer && pointer.ReferencedType.Equals(argument))
		{
			return (CallArgumentConversionKind.Borrow, 2);
		}

		if (argument is PointerTypeSymbol dereferencedArgumentPointer && parameter.Equals(dereferencedArgumentPointer.ReferencedType))
		{
			return (CallArgumentConversionKind.Dereference, 2);
		}

		if (NumericConversionSemantics.IsImplicitConversionAllowed(parameter, argument, expression, context))
		{
			if (TypeSymbol.IsFloatingPointType(parameter))
			{
				var conversionKind = TypeSymbol.IsFloatingPointType(argument)
					? CallArgumentConversionKind.FloatToDouble
					: CallArgumentConversionKind.IntegerToFloating;

				return (conversionKind, 1);
			}

			return (CallArgumentConversionKind.IntegerWidth, 1);
		}

		if (TypeSymbol.IsNumericIntegerType(parameter) && TypeSymbol.IsNumericIntegerType(argument) && !parameter.Equals(argument))
		{
			return (CallArgumentConversionKind.IntegerWidth, 1);
		}

		if (parameter.Name == "string")
		{
			if (argument is ArrayTypeSymbol charArray && charArray.ElementType.Name == "char")
			{
				return (CallArgumentConversionKind.ArrayToString, 1);
			}

			if (argument is SliceTypeSymbol charSlice && charSlice.ElementType.Name == "char")
			{
				return (CallArgumentConversionKind.SliceToString, 1);
			}
		}

		return null;
	}

	/// <summary>
	/// Checks whether the parameter accepts a null literal as a contextual value.
	/// </summary>
	private static bool IsContextualNullParameter(TypeSymbol parameter)
	{
		return parameter is RawPointerTypeSymbol
			or UnionTypeSymbol { IsOption: true }
			or DelegateTypeSymbol { IsNative: true };
	}

	/// <summary>
	/// Classifies a reference-pointer conversion from an array to a slice when both reference layers match.
	/// </summary>
	private static bool TryClassifyReferenceArrayToSlice(
		TypeSymbol parameter,
		TypeSymbol argument,
		out (CallArgumentConversionKind Kind, int Rank)? conversion)
	{
		conversion = null;

		if (parameter is not PointerTypeSymbol parameterPointer)
		{
			return false;
		}

		if (argument is not PointerTypeSymbol argumentPointer)
		{
			return false;
		}

		if (parameterPointer.ReferencedType is not SliceTypeSymbol sliceType)
		{
			return false;
		}

		if (argumentPointer.ReferencedType is not ArrayTypeSymbol arrayType)
		{
			return false;
		}

		if (!sliceType.ElementType.Equals(arrayType.ElementType))
		{
			return false;
		}

		if (parameterPointer.IsMutable && !argumentPointer.IsMutable)
		{
			return true;
		}

		conversion = (
			CallArgumentConversionKind.ReferenceArrayToSlice,
			parameterPointer.IsMutable == argumentPointer.IsMutable ? 3 : 2);

		return true;
	}

	/// <summary>
	/// Checks whether the argument is a mutable borrow accepted by the mutable pointer parameter.
	/// </summary>
	private static bool IsMutableBorrowConversion(
		TypeSymbol parameter,
		TypeSymbol argument,
		ExpressionSyntax? expression,
		BindingContext context,
		FunctionSymbol? target)
	{
		if (expression is not BorrowExpressionSyntax borrowExpression)
		{
			return false;
		}

		if (parameter is not PointerTypeSymbol mutableBorrow)
		{
			return false;
		}

		if (!mutableBorrow.IsMutable)
		{
			return false;
		}

		if (argument is not PointerTypeSymbol readonlyBorrow)
		{
			return false;
		}

		if (readonlyBorrow.IsMutable)
		{
			return false;
		}

		if (!mutableBorrow.ReferencedType.Equals(readonlyBorrow.ReferencedType))
		{
			return false;
		}

		if (!IsMutableBorrowTarget(mutableBorrow.ReferencedType, target))
		{
			return false;
		}

		if (!context.BorrowedStorageMutability.TryGetValue(borrowExpression, out var borrowedStorageMutable))
		{
			return false;
		}

		return borrowedStorageMutable;
	}

	/// <summary>
	/// Checks whether the referenced type accepts a mutable borrow for a specialization or dispatch target.
	/// </summary>
	private static bool IsMutableBorrowTarget(TypeSymbol referencedType, FunctionSymbol? target)
	{
		if (target?.IsContractDispatchSpecialization == true)
		{
			return true;
		}

		return referencedType is InterfaceTypeSymbol or ProtocolTypeSymbol;
	}

	/// <summary>
	/// Classifies a pointer qualification conversion when the referenced types match.
	/// </summary>
	private static bool TryClassifyPointerQualification(
		TypeSymbol parameter,
		TypeSymbol argument,
		out (CallArgumentConversionKind Kind, int Rank)? conversion)
	{
		conversion = null;

		if (parameter is not PointerTypeSymbol pointerParameter)
		{
			return false;
		}

		if (argument is not PointerTypeSymbol pointerArgument)
		{
			return false;
		}

		if (!pointerParameter.ReferencedType.Equals(pointerArgument.ReferencedType))
		{
			return false;
		}

		if (pointerParameter.IsMutable && !pointerArgument.IsMutable)
		{
			return true;
		}

		conversion = (
			CallArgumentConversionKind.ReferenceQualification,
			pointerParameter.IsMutable == pointerArgument.IsMutable ? 3 : 2);

		return true;
	}
}
