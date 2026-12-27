using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Completion;

/// <summary>
/// Resolves expression types for completion from compiler-owned semantic state. Call selections
/// come from published HIR, and operations without a canonical binding return no type instead of
/// fabricating an executable candidate for recovery.
/// </summary>
internal static class ExpressionTypeResolver
{
	/// <summary>Resolves the type of an expression using the completion-visible symbol map.</summary>
	internal static TypeSymbol? Resolve(BindingContext context, Dictionary<string, ScopedVariable> visible, ExpressionSyntax? expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier =>
				(visible.TryGetValue(identifier.Name, out var local) ? local.Type : null)
				?? context.ResolveGlobalReference(identifier.Name, out _)?.Type,
			IntegerLiteralExpressionSyntax integer => TypeSymbol.IntegerLiteralType(integer.Value, integer.LiteralType),
			DoubleLiteralExpressionSyntax doubleLiteral => doubleLiteral.IsFloat ? TypeSymbol.Float : TypeSymbol.Double,
			BooleanLiteralExpressionSyntax => TypeSymbol.Bool,
			NullLiteralExpressionSyntax => TypeSymbol.Null,
			StringLiteralExpressionSyntax => TypeSymbol.String,
			InterpolatedStringExpressionSyntax => TypeSymbol.String,
			CharacterLiteralExpressionSyntax => TypeSymbol.Char,
			CallExpressionSyntax call => ResolveCall(context, call),
			MemberAccessExpressionSyntax memberAccess => ResolveMember(context, visible, memberAccess),
			BorrowExpressionSyntax borrow => Resolve(context, visible, borrow.Expression) is { } borrowed
				? new PointerTypeSymbol(borrowed, borrow.IsMutable)
				: null,
			StructInitializationExpressionSyntax structInit => ResolveTypeOrNull(context, structInit.StructTypeName),
			HeapAllocationExpressionSyntax heapAllocation => Resolve(context, visible, heapAllocation.Expression),
			HeapArrayAllocationExpressionSyntax arrayAllocation => ResolveTypeOrNull(context, arrayAllocation.ElementTypeName) is { } element
				? new SliceTypeSymbol(element)
				: null,
			IndexExpressionSyntax index => ResolveIndex(context, visible, index),
			ArrayInitializationExpressionSyntax arrayInit => arrayInit.Elements.Count == 0
				? null
				: Resolve(context, visible, arrayInit.Elements[0]) is { } elementType
					? new ArrayTypeSymbol(elementType, arrayInit.Elements.Count)
					: null,
			ArrayReplicationExpressionSyntax arrayReplication => ResolveArrayReplication(context, visible, arrayReplication),
			ParenthesizedStructInitializerExpressionSyntax parenthesized => parenthesized.ResolvedStructTypeName is not null
				? ResolveTypeOrNull(context, parenthesized.ResolvedStructTypeName)
				: null,
			TernaryExpressionSyntax ternary => Resolve(context, visible, ternary.ThenExpression),
			CoalesceExpressionSyntax coalesce => context.Facts.CoalesceExpressions.TryGetValue(coalesce, out var resolved)
				? resolved.ResultType
				: null,
			OptionalChainExpressionSyntax optionalChain => context.Facts.OptionalChains.TryGetValue(optionalChain, out var resolvedChain)
				? resolvedChain.ResultType
				: null,
			VoidLiteralExpressionSyntax => TypeSymbol.Void,
			DefaultExpressionSyntax defaultExpression => defaultExpression.TypeName is not null ? ResolveTypeOrNull(context, defaultExpression.TypeName) : null,
			UnaryExpressionSyntax unary => ResolveUnary(context, unary),
			AsmExpressionSyntax asm => context.Facts.InlineAsm.TryGetValue(asm, out var inlineAsm) ? inlineAsm.Result : null,
			NameofExpressionSyntax => TypeSymbol.String,
			TypeofExpressionSyntax => ResolveTypeOrNull(context, "Type"),
			SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax => TypeSymbol.NUInt,
			IsPatternExpressionSyntax => TypeSymbol.Bool,
			BinaryExpressionSyntax binary => ResolveBinary(context, binary),
			_ => null,
		};
	}

	private static TypeSymbol? ResolveCall(BindingContext context, CallExpressionSyntax call)
	{
		if (context.Facts.StringCalls.TryGetValue(call, out var stringCall))
		{
			return stringCall.ResultType;
		}

		if (context.GetHirCall(call)?.Selection is not { } selection || !selection.IsValid())
		{
			return null;
		}

		return context.ResolveTypeIdentity(selection.Signature.ReturnType);
	}

	private static TypeSymbol? ResolveIndex(BindingContext context, Dictionary<string, ScopedVariable> visible, IndexExpressionSyntax index)
	{
		if (context.Facts.ArrayPlaces.TryGetValue(index, out var arrayPlace))
		{
			return context.ResolveTypeIdentity(arrayPlace.Element);
		}

		if (context.Facts.SlicePlaces.TryGetValue(index, out var slicePlace))
		{
			return context.ResolveTypeIdentity(slicePlace.Element);
		}

		if (context.Facts.RawPointerPlaces.TryGetValue(index, out var pointerPlace))
		{
			return context.ResolveTypeIdentity(pointerPlace.Element);
		}

		return Resolve(context, visible, index.Left) switch
		{
			ArrayTypeSymbol array => array.ElementType,
			SliceTypeSymbol slice => slice.ElementType,
			PointerTypeSymbol pointer => pointer.ReferencedType,
			RawPointerTypeSymbol rawPointer => rawPointer.ElementType,
			_ => null,
		};
	}

	/// <summary>
	/// Returns the dotted identifier text of an expression, or null when it is not a (qualified) name.
	/// </summary>
	internal static string? GetDottedName(ExpressionSyntax? expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => identifier.Name,
			MemberAccessExpressionSyntax memberAccess => GetDottedName(memberAccess.Expression) is { } receiver ? receiver + "." + memberAccess.MemberName : null,
			_ => null,
		};
	}

	private static TypeSymbol? ResolveUnary(BindingContext context, UnaryExpressionSyntax unary)
	{
		if (context.Facts.UserUnaryExpressions.TryGetValue(unary, out var user))
		{
			return user.Target.ReturnType;
		}

		if (context.Facts.EnumUnaryExpressions.TryGetValue(unary, out var enumeration))
		{
			return enumeration.Result;
		}

		if (context.Facts.RawUnaryExpressions.TryGetValue(unary, out var raw))
		{
			return raw.Result;
		}

		if (context.Facts.ScalarUnaryExpressions.TryGetValue(unary, out var selected))
		{
			return context.ResolveTypeIdentity(selected.ResultType);
		}

		return null;
	}

	private static TypeSymbol? ResolveArrayReplication(BindingContext context, Dictionary<string, ScopedVariable> visible, ArrayReplicationExpressionSyntax arrayReplication)
	{
		if (arrayReplication.Count is not IntegerLiteralExpressionSyntax countLiteral)
		{
			return null;
		}

		if (Resolve(context, visible, arrayReplication.Value) is not { } valueType)
		{
			return null;
		}

		return new ArrayTypeSymbol(valueType, unchecked((int)countLiteral.Value));
	}

	private static TypeSymbol? ResolveBinary(BindingContext context, BinaryExpressionSyntax binary)
	{
		// Tooling is a consumer of the compiler-owned semantic operation. Never recreate
		// arithmetic/flags/promotion rules here: an absent binding is genuinely unknown.
		return context.Facts.BinaryExpressions.TryGetValue(binary, out var resolved)
			? resolved.ResultType
			: null;
	}


	private static TypeSymbol? ResolveMember(BindingContext context, Dictionary<string, ScopedVariable> visible, MemberAccessExpressionSyntax memberAccess)
	{
		if (TryResolveNamespaceGlobal(context, memberAccess, out var nsGlobal) && nsGlobal is not null)
			return nsGlobal;

		if (context.Facts.SliceLengths.TryGetValue(memberAccess, out var sliceLength))
			return sliceLength.Equals(TypeSymbol.String.Identity) ? TypeSymbol.Int : context.ResolveTypeIdentity(sliceLength);

		if (context.Facts.StringViews.TryGetValue(memberAccess, out var stringView))
			return stringView.ViewType;

		if (TryResolvePlace(context, memberAccess, out var placeType))
			return placeType;

		if (context.Facts.EnumVariants.TryGetValue(memberAccess, out var variant))
			return context.ResolveTypeIdentity(variant.Type.Identity);

		var memberName = memberAccess.MemberName;
		if (GetDottedName(memberAccess.Expression) is { } dotted && context.ResolveType(dotted) is EnumTypeSymbol enumType)
		{
			if (enumType.FindVariant(memberName) is not null)
				return enumType;
			return memberName switch
			{
				"Min" or "Max" or "Count" => TypeSymbol.Int,
				"Values" => new SliceTypeSymbol(enumType),
				_ => null,
			};
		}

		var leftType = Resolve(context, visible, memberAccess.Expression);
		if (leftType is PointerTypeSymbol pointer)
			leftType = pointer.ReferencedType;
		if (leftType is SliceTypeSymbol && memberName == "Length")
			return TypeSymbol.Int;
		return leftType switch
		{
			UnionTypeSymbol union => union.FindField(memberName)?.Type,
			StructTypeSymbol structType => structType.FindField(memberName)?.Type,
			_ => null,
		};
	}

	private static bool TryResolvePlace(BindingContext context, MemberAccessExpressionSyntax memberAccess, out TypeSymbol? type)
	{
		if (context.Facts.FieldPlaces.TryGetValue(memberAccess, out var field))
		{
			type = context.ResolveTypeIdentity(field.Type);
			return type is not null;
		}

		if (context.Facts.UnionPlaces.TryGetValue(memberAccess, out var union))
		{
			type = context.ResolveTypeIdentity(union.Type);
			return type is not null;
		}

		if (context.Facts.RawUnionPlaces.TryGetValue(memberAccess, out var rawUnion))
		{
			type = context.ResolveTypeIdentity(rawUnion.Type);
			return type is not null;
		}

		type = null;
		return false;
	}

	private static bool TryResolveNamespaceGlobal(BindingContext context, MemberAccessExpressionSyntax memberAccess, out TypeSymbol? type)
	{
		type = null;
		var dotted = GetDottedName(memberAccess.Expression);
		if (dotted is null || dotted.IndexOf('.') < 0)
			return false;

		var separator = dotted.LastIndexOf('.');
		var namespacePath = dotted[..separator];
		var leaf = dotted[(separator + 1)..];
		type = context.ResolveQualifiedGlobal(namespacePath, leaf)?.Type;
		return true;
	}

	private static TypeSymbol? ResolveTypeOrNull(BindingContext context, string? typeName)
	{
		if (string.IsNullOrWhiteSpace(typeName))
			return null;
		return context.ResolveType(context.NormalizeGenericName(typeName));
	}
}

/// <summary>
/// A completion-scoped local or parameter binding: name, origin, and resolved type.
/// </summary>
internal readonly record struct ScopedVariable(string Name, OriginKind Origin, TypeSymbol? Type, SyntaxNode? Declaration = null);
