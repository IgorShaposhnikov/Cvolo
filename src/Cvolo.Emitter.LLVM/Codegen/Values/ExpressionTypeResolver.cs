using Cvolo.Analysis;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Emitter.LLVM.Codegen.Values;

/// <summary>
/// Resolves the semantic type produced by already-bound Cvolo expressions during LLVM emission.
/// </summary>
/// <remarks>
/// Semantic validation, overload resolution and type selection happen before code generation.
/// This resolver consumes canonical HIR selections and binder-owned operation facts; it never
/// re-selects callables, re-derives operator meanings from syntax or fabricates fallback types.
/// </remarks>
/// <remarks>
/// Creates an expression-type resolver over the module-level semantic state and the function
/// frame active at the point where a query is made.
/// </remarks>
/// <param name="codegen">Shared module and binding state for the current code-generation run.</param>
/// <param name="getFunction">Returns the function-local state active for the current query.</param>
internal sealed class ExpressionTypeResolver(CodegenContext codegen, Func<FunctionCodegenContext> getFunction)
{
	private BindingContext BindingContext => codegen.BindingContext ?? throw new InvalidOperationException("Expression type resolution requires an active binding context.");

	private FunctionCodegenContext Function => getFunction();

	/// <summary>
	/// Returns the semantic type produced by an expression using the same rules that were previously
	/// embedded in <c>CodeGenerator.GetExprType</c>.
	/// </summary>
	/// <param name="expression">Bound expression whose result type is required by an emitter.</param>
	/// <returns>The semantic result type used by LLVM emission.</returns>
	public TypeSymbol Resolve(ExpressionSyntax expression)
	{
		if (expression is BorrowExpressionSyntax borrow)
			return new PointerTypeSymbol(Resolve(borrow.Expression), borrow.IsMutable);

		if (expression is LambdaExpressionSyntax lambda
			&& BindingContext.ResolvedLambdas.TryGetValue(lambda, out var lambdaInfo))
		{
			return lambdaInfo.Delegate;
		}

		if (expression is UnaryExpressionSyntax nativeAddress
			&& BindingContext.ResolvedNativeFunctionAddresses.TryGetValue(nativeAddress, out var addressBinding))
		{
			return addressBinding.Delegate;
		}

		if (BindingContext.ResolvedFunctionConversions.TryGetValue(expression, out var convertedFunction))
		{
			return BuildGroupDelegateType(convertedFunction, expression is MemberAccessExpressionSyntax);
		}

		return expression switch
		{
			IntegerLiteralExpressionSyntax intLit => TypeSymbol.IntegerLiteralType(intLit.Value, intLit.LiteralType),
			DoubleLiteralExpressionSyntax dblLit => dblLit.IsFloat ? TypeSymbol.Float : TypeSymbol.Double,
			BooleanLiteralExpressionSyntax => TypeSymbol.Bool,
			NullLiteralExpressionSyntax => TypeSymbol.Null,
			StringLiteralExpressionSyntax => TypeSymbol.String,
			CharacterLiteralExpressionSyntax => TypeSymbol.Char,
			IdentifierExpressionSyntax id => ResolveIdentifier(id),
			MemberAccessExpressionSyntax member => ResolveMemberAccess(member),
			IndexExpressionSyntax index => ResolveIndex(index),
			StructInitializationExpressionSyntax init => BindingContext.ResolveType(init.StructTypeName)
				?? throw Unresolved(init.Span, $"struct initialization '{init.StructTypeName}'"),
			ParenthesizedStructInitializerExpressionSyntax parenthesized => parenthesized.ResolvedStructTypeName is not null
				? BindingContext.ResolveType(parenthesized.ResolvedStructTypeName)
					?? throw Unresolved(parenthesized.Span, $"parenthesized initializer '{parenthesized.ResolvedStructTypeName}'")
				: throw Unresolved(parenthesized.Span, "unresolved parenthesized initializer"),
			UnaryExpressionSyntax unary => ResolveUnary(unary),
			AsmExpressionSyntax asm => ResolveAsm(asm),
			NameofExpressionSyntax => TypeSymbol.String,
			TypeofExpressionSyntax => BindingContext.ResolveType("Type")
				?? throw new InvalidOperationException("Cannot resolve the canonical System.Type descriptor type."),
			SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax => TypeSymbol.NUInt,
			TernaryExpressionSyntax ternary => Resolve(ternary.ThenExpression),
			IsPatternExpressionSyntax => TypeSymbol.Bool,
			CoalesceExpressionSyntax coalesce => ResolveCoalesce(coalesce),
			OptionalChainExpressionSyntax optionalChain => ResolveOptionalChain(optionalChain),
			CallExpressionSyntax call => ResolveCallReturn(call),
			BinaryExpressionSyntax binary => ResolveBinary(binary),
			HeapAllocationExpressionSyntax heap => Resolve(heap.Expression),
			HeapArrayAllocationExpressionSyntax heapArray =>
				new SliceTypeSymbol(BindingContext.ResolveType(heapArray.ElementTypeName)
					?? throw Unresolved(heapArray.Span, $"heap array element '{heapArray.ElementTypeName}'")),
			ArrayInitializationExpressionSyntax array => ResolveArrayInitialization(array),
			ArrayReplicationExpressionSyntax replication => ResolveArrayReplication(replication),
			DefaultExpressionSyntax defaultExpr => defaultExpr.TypeName is null
				? throw Unresolved(defaultExpr.Span, "untyped default expression")
				: BindingContext.ResolveType(defaultExpr.TypeName)
					?? throw Unresolved(defaultExpr.Span, $"default type '{defaultExpr.TypeName}'"),
			_ => throw Unresolved(expression.Span, expression.GetType().Name),
		};
	}

	private TypeSymbol ResolveArrayReplication(ArrayReplicationExpressionSyntax replication)
	{
		if (replication.Count is not IntegerLiteralExpressionSyntax countLiteral)
		{
			throw Unresolved(replication.Span, "array replication count");
		}

		var elementType = Resolve(replication.Value);
		return new ArrayTypeSymbol(elementType, checked((int)countLiteral.Value));
	}

	private static InvalidOperationException Unresolved(TextSpan span, string construct)
	{
		return new InvalidOperationException(
			$"Expression '{construct}' at offset {span.Start} reached LLVM emission without a canonical bound type.");
	}

	private TypeSymbol ResolveCoalesce(CoalesceExpressionSyntax coalesce)
	{
		if (BindingContext.ResolvedCoalesceExpressions.TryGetValue(coalesce, out var resolved)
			&& resolved.ResultType is { } resultType)
		{
			return resultType;
		}

		throw Unresolved(coalesce.Span, "coalesce");
	}

	private TypeSymbol ResolveOptionalChain(OptionalChainExpressionSyntax optionalChain)
	{
		if (BindingContext.ResolvedOptionalChains.TryGetValue(optionalChain, out var resolved)
			&& resolved.ResultType is { } resultType)
		{
			return resultType;
		}

		throw Unresolved(optionalChain.Span, "optional chain");
	}

	private TypeSymbol ResolveArrayInitialization(ArrayInitializationExpressionSyntax array)
	{
		if (BindingContext.BoundArrayInitializerTypes.TryGetValue(array, out var contextualType))
		{
			return contextualType;
		}

		if (array.Elements.Count == 0)
		{
			throw Unresolved(array.Span, "empty array initializer");
		}

		return new ArrayTypeSymbol(Resolve(array.Elements[0]), array.Elements.Count);
	}

	/// <summary>
	/// Returns the canonical result type of an inline-assembly expression.
	/// </summary>
	public TypeSymbol ResolveAsm(AsmExpressionSyntax asm)
	{
		if (BindingContext.ResolvedInlineAsm.TryGetValue(asm, out var inlineAsm))
		{
			return inlineAsm.Result;
		}

		throw Unresolved(asm.Span, "inline assembly");
	}

	/// <summary>
	/// Determines whether a bound call resolves to a constructor for the requested semantic target
	/// type while preserving the existing namespace- and generic-name matching behavior.
	/// </summary>
	public bool IsConstructorCall(CallExpressionSyntax call, TypeSymbol targetType)
	{
		var targetTypeName = targetType.Name;
		if (targetTypeName.Contains('<'))
			targetTypeName = targetTypeName.Substring(0, targetTypeName.IndexOf('<'));

		var shortTargetTypeName = targetTypeName.Contains('.')
			? targetTypeName[(targetTypeName.LastIndexOf('.') + 1)..]
			: targetTypeName;

		var shortCallName = call.FunctionName.Contains('.')
			? call.FunctionName[(call.FunctionName.LastIndexOf('.') + 1)..]
			: call.FunctionName;

		if (!string.Equals(shortCallName, shortTargetTypeName, StringComparison.Ordinal))
			return false;

		var constructors = BindingContext.Constructors;
		if (!constructors.TryGetValue(targetType.Name, out var constructorList)
			&& !constructors.TryGetValue(targetTypeName, out constructorList)
			&& !constructors.TryGetValue(shortTargetTypeName, out constructorList))
		{
			return false;
		}

		return codegen.TryGetCallTarget(call, out var resolved)
			&& resolved.Parameters.Count > 0
			&& resolved.Parameters[0].Name == "this";
	}

	/// <summary>
	/// Builds the synthetic semantic delegate signature used for a free-function or bound-method
	/// method-group conversion.
	/// </summary>
	/// <param name="function">Resolved function represented by the method group.</param>
	/// <param name="isBound">Whether the first receiver parameter is captured in the delegate context.</param>
	public DelegateTypeSymbol BuildGroupDelegateType(FunctionSymbol function, bool isBound)
	{
		var start = isBound && function.Parameters.Count > 0 ? 1 : 0;
		var parameters = new List<ParameterSymbol>();
		for (var i = start; i < function.Parameters.Count; i++)
			parameters.Add(function.Parameters[i]);

		return new DelegateTypeSymbol(
			"$group." + function.Name,
			function.ReturnType,
			parameters,
			[], [], false, null);
	}

	/// <summary>
	/// Resolves an identifier from function-local type state, including implicit enum variants and
	/// implicit receiver-field access used inside extension bodies.
	/// </summary>
	private TypeSymbol ResolveIdentifier(IdentifierExpressionSyntax identifier)
	{
		if (Function.VariableTypes.TryGetValue(identifier.Name, out var type))
		{
			if (type is PointerTypeSymbol pointer && pointer.ReferencedType is EnumTypeSymbol enumType)
				return enumType;
			return type;
		}

		if (Function.VariableTypes.TryGetValue("this", out var thisType)
			&& thisType is PointerTypeSymbol thisPointer
			&& thisPointer.ReferencedType is EnumTypeSymbol enumSelf
			&& enumSelf.FindVariant(identifier.Name) is not null)
		{
			return enumSelf;
		}

		if (Function.VariableTypes.TryGetValue("this", out var receiverType)
			&& receiverType is PointerTypeSymbol receiverPointer
			&& receiverPointer.ReferencedType is StructTypeSymbol receiverStruct
			&& receiverStruct.FindField(identifier.Name) is { } field)
		{
			return field.Type;
		}

		if (BindingContext.ResolvedReceiverFields.TryGetValue(identifier, out var receiverField)
			&& BindingContext.ResolveTypeIdentity(receiverField.Type) is { } receiverFieldType)
		{
			return receiverFieldType;
		}

		throw Unresolved(identifier.Span, $"identifier '{identifier.Name}'");
	}

	/// <summary>
	/// Resolves unary-expression result types from the canonical operation selected during validation.
	/// </summary>
	private TypeSymbol ResolveUnary(UnaryExpressionSyntax unary)
	{
		if (BindingContext.BoundExplicitCastTypes.TryGetValue(unary, out var castResult))
		{
			return castResult;
		}

		if (BindingContext.ResolvedUserUnaryExpressions.TryGetValue(unary, out var user))
		{
			return user.Target.ReturnType;
		}

		if (BindingContext.ResolvedEnumUnaryExpressions.TryGetValue(unary, out var enumeration))
		{
			return enumeration.Result;
		}

		if (BindingContext.ResolvedRawUnaryExpressions.TryGetValue(unary, out var raw))
		{
			return raw.Result;
		}

		if (BindingContext.ResolvedScalarUnaryExpressions.TryGetValue(unary, out var selected)
			&& BindingContext.ResolveTypeIdentity(selected.ResultType) is { } scalarResult)
		{
			return scalarResult;
		}

		throw Unresolved(unary.Span, $"unary '{unary.Operator}'");
	}

	/// <summary>
	/// Resolves a call result from the published HIR selection or emitter-local synthesized target.
	/// </summary>
	private TypeSymbol ResolveCallReturn(CallExpressionSyntax call)
	{
		if (BindingContext.GetHirCall(call)?.Selection is { } selection
			&& selection.IsValid()
			&& BindingContext.ResolveTypeIdentity(selection.Signature.ReturnType) is { } hirResult)
		{
			return hirResult;
		}

		if (codegen.TryGetDelegateCallTarget(call, out var delegateCallType))
		{
			return delegateCallType.ReturnType;
		}

		if (codegen.TryGetCallTarget(call, out var resolvedFunction))
		{
			return resolvedFunction.ReturnType;
		}

		throw Unresolved(call.Span, $"call '{call.FunctionName}'");
	}

	/// <summary>Returns the result type owned by the canonical binary-expression binding.</summary>
	private TypeSymbol ResolveBinary(BinaryExpressionSyntax binary)
	{
		if (BindingContext.TryGetEmitterBinaryExpression(binary, out var resolved)
			&& resolved?.ResultType is { } resultType)
		{
			return resultType;
		}

		throw Unresolved(binary.Span, $"binary '{binary.Operator}'");
	}

	/// <summary>
	/// Resolves member-access result types from binder-owned field, slice and enum facts.
	/// </summary>
	private TypeSymbol ResolveMemberAccess(MemberAccessExpressionSyntax member)
	{
		if (BindingContext.ResolvedTargetTypedOptionNone.TryGetValue(member, out var optionNoneType)
			&& optionNoneType is not null)
		{
			return optionNoneType;
		}

		if (BindingContext.ResolvedSliceLengths.TryGetValue(member, out var sliceLength)
			&& BindingContext.ResolveTypeIdentity(sliceLength) is { } lengthType)
		{
			return lengthType;
		}

		if (BindingContext.ResolvedGlobalPlaces.TryGetValue(member, out var qualifiedGlobal)
			&& BindingContext.ResolveTypeIdentity(qualifiedGlobal.Type.Identity) is { } qualifiedGlobalType)
		{
			return qualifiedGlobalType;
		}

		if (TryGetMemberPlaceType(member, out var placeType))
		{
			return placeType;
		}

		if (TryResolveEnumTypeReceiver(member) is { } enumType)
		{
			if (enumType.FindVariant(member.MemberName) is not null)
			{
				return enumType;
			}

			if (member.MemberName == "Values")
			{
				return new SliceTypeSymbol(enumType);
			}

			if (member.MemberName is "Min" or "Max" or "Count")
			{
				return TypeSymbol.Int;
			}

			throw Unresolved(member.Span, $"enum member '{enumType.Name}.{member.MemberName}'");
		}

		var parentType = Resolve(member.Expression);
		if (parentType is PointerTypeSymbol pointer)
		{
			parentType = pointer.ReferencedType;
		}

		if (parentType is SliceTypeSymbol && member.MemberName == "Length")
		{
			return TypeSymbol.Int;
		}

		if (parentType is StructTypeSymbol structType && structType.FindField(member.MemberName) is { } structField)
		{
			return structField.Type;
		}

		if (parentType is UnionTypeSymbol unionType && unionType.FindField(member.MemberName) is { } unionField)
		{
			return unionField.Type;
		}

		throw Unresolved(member.Span, $"member '{member.MemberName}'");
	}

	private bool TryGetMemberPlaceType(MemberAccessExpressionSyntax member, out TypeSymbol type)
	{
		if (BindingContext.ResolvedFieldPlaces.TryGetValue(member, out var field)
			&& BindingContext.ResolveTypeIdentity(field.Type) is { } fieldType)
		{
			type = fieldType;
			return true;
		}

		if (BindingContext.ResolvedUnionPlaces.TryGetValue(member, out var union)
			&& BindingContext.ResolveTypeIdentity(union.Type) is { } unionType)
		{
			type = unionType;
			return true;
		}

		if (BindingContext.ResolvedRawUnionPlaces.TryGetValue(member, out var rawUnion)
			&& BindingContext.ResolveTypeIdentity(rawUnion.Type) is { } rawUnionType)
		{
			type = rawUnionType;
			return true;
		}

		if (BindingContext.ResolvedEnumVariants.TryGetValue(member, out var variant)
			&& BindingContext.ResolveTypeIdentity(variant.Type.Identity) is { } enumType)
		{
			type = enumType;
			return true;
		}

		type = null!;
		return false;
	}

	/// <summary>
	/// Resolves the element type produced by indexing an array, slice, or raw pointer.
	/// </summary>
	private TypeSymbol ResolveIndex(IndexExpressionSyntax index)
	{
		if (BindingContext.ResolvedArrayPlaces.TryGetValue(index, out var arrayPlace)
			&& BindingContext.ResolveTypeIdentity(arrayPlace.Element) is { } arrayElement)
		{
			return arrayElement;
		}

		if (BindingContext.ResolvedSlicePlaces.TryGetValue(index, out var slicePlace)
			&& BindingContext.ResolveTypeIdentity(slicePlace.Element) is { } sliceElement)
		{
			return sliceElement;
		}

		if (BindingContext.ResolvedRawPointerPlaces.TryGetValue(index, out var pointerPlace)
			&& BindingContext.ResolveTypeIdentity(pointerPlace.Element) is { } pointerElement)
		{
			return pointerElement;
		}

		var parentType = Resolve(index.Left);
		return parentType switch
		{
			ArrayTypeSymbol arrayType => arrayType.ElementType,
			SliceTypeSymbol sliceType => sliceType.ElementType,
			RawPointerTypeSymbol rawPointerType => rawPointerType.ElementType,
			_ => throw Unresolved(index.Span, "index"),
		};
	}

	/// <summary>
	/// Resolves an enum type used syntactically as the receiver of a scoped variant or enum
	/// metaprogramming member.
	/// </summary>
	private EnumTypeSymbol? TryResolveEnumTypeReceiver(MemberAccessExpressionSyntax member)
	{
		var dottedName = GetDottedName(member.Expression);
		return dottedName is null ? null : BindingContext.ResolveType(dottedName) as EnumTypeSymbol;
	}

	/// <summary>
	/// Reconstructs a dotted identifier/member-access chain when the expression is purely a name.
	/// </summary>
	private static string? GetDottedName(ExpressionSyntax expression)
	{
		if (expression is IdentifierExpressionSyntax identifier)
			return identifier.Name;

		if (expression is MemberAccessExpressionSyntax member && GetDottedName(member.Expression) is { } baseName)
		{
			return $"{baseName}.{member.MemberName}";
		}

		return null;
	}
}
