using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Analysis-side ownership type predicates. These mirror the emitter's destruction obligations
/// so that the semantic ownership decision is made once, during binding, and never rediscovered
/// during code generation.
/// </summary>
internal static class OwnershipTypeFacts
{
	/// <summary>True when <paramref name="type"/> carries a user-defined destructor.</summary>
	public static bool HasUserDestructor(TypeSymbol type, BindingContext context)
	{
		return type is StructTypeSymbol && context.Destructors.ContainsKey(type.Identity);
	}

	/// <summary>
	/// Identifies the two direct whole-resource sources of a conditional
	/// transfer. Projected, aliased and heap-backed owners require different
	/// state transport and cannot use this direct-local contract.
	/// </summary>
	internal static (VariableSymbol Then, VariableSymbol Else)? GetConditionalWholeOwners(
		TernaryExpressionSyntax expression, SymbolTable scope, BindingContext context)
	{
		if (expression.ThenExpression is not IdentifierExpressionSyntax thenId
			|| expression.ElseExpression is not IdentifierExpressionSyntax elseId
			|| scope.Lookup(thenId.Name) is not VariableSymbol { IsGlobal: false, IsHeapAllocated: false, Origin: OriginKind.Local } thenOwner
			|| scope.Lookup(elseId.Name) is not VariableSymbol { IsGlobal: false, IsHeapAllocated: false, Origin: OriginKind.Local } elseOwner
			|| !thenOwner.Type.Equals(elseOwner.Type))
			return null;

		if (!HasUserDestructor(thenOwner.Type, context)
			&& (thenOwner.Type is not ArrayTypeSymbol array || context.AbiPlans.GetOwnershipArrayState(array) is null))
			return null;

		return (thenOwner, elseOwner);
	}

	/// <summary>True when the union owns a resource in at least one non-void variant.</summary>
	public static bool IsResourceOwningUnion(UnionTypeSymbol unionType, BindingContext context)
		=> unionType.Fields.Any(field => !field.IsVoidVariant && NeedsDestruction(field.Type, context));

	/// <summary>
	/// True when a value of <paramref name="type"/> carries a recursive destruction obligation at
	/// scope exit or on replacement.
	/// </summary>
	public static bool NeedsDestruction(TypeSymbol type, BindingContext context)
		=> NeedsDestruction(type, context, []);

	private static bool NeedsDestruction(TypeSymbol type, BindingContext context, HashSet<TypeIdentity> active)
	{
		if (type.Equals(TypeSymbol.String))
			return true;

		switch (type)
		{
			case StructTypeSymbol structType:
				if (HasUserDestructor(structType, context))
					return true;
				if (!active.Add(structType.Identity))
					return false;
				var structOwned = structType.Fields.Any(field => NeedsDestruction(field.Type, context, active));
				active.Remove(structType.Identity);
				return structOwned;

			case UnionTypeSymbol unionType:
				if (!active.Add(unionType.Identity))
					return false;
				var unionOwned = unionType.Fields.Any(field => !field.IsVoidVariant && NeedsDestruction(field.Type, context, active));
				active.Remove(unionType.Identity);
				return unionOwned;

			case ArrayTypeSymbol arrayType:
				return NeedsDestruction(arrayType.ElementType, context, active);

			default:
				return false;
		}
	}
}
