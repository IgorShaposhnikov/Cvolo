using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Exact backing selections for one source return. A non-null alternative
/// denotes a top-level conditional return: Backings belongs to the true
/// arm, ElseBackings to the false arm. An empty arm transfers nothing.
/// </summary>
public sealed record HeapReturnSelection(IReadOnlyList<VariableDeclarationSyntax> Backings,
	IReadOnlyList<VariableDeclarationSyntax>? ElseBackings = null);

/// <summary>
/// A bounded compatibility proof for direct unbound heap returns before
/// escaping backing is represented by HIR/MIR. Fresh objects in lexical
/// blocks, scalar literal initialization, readonly aliases, scalar condition
/// parameters and immutable aggregate descriptors are admitted.
/// Direct field borrows retain the enclosing allocation, not a field-sized
/// allocation. Only active initializer fields contribute backing obligations.
/// Calls, mutation, repeated activation and captures remain opaque.
/// The selected declaration is the owner, not the reference result type.
/// </summary>
internal static class DirectHeapReturnPlan
{
	internal static IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? TryBind(BindingContext context, FunctionDeclarationSyntax function)
	{
		if (context.Diagnostics.HasErrors
			|| !context.DeclaredFunctionSymbols.TryGetValue(function, out var callable)
			|| callable.SafetyTier != SafetyTier.Unbound || callable.CallableKind != CallableKind.Free
			|| callable.ReturnType is not (PointerTypeSymbol or StructTypeSymbol or UnionTypeSymbol)
			|| callable.Parameters.Any(parameter => !parameter.Type.Equals(TypeSymbol.Bool)))
			return null;

		var parameters = callable.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
		var owners = new Dictionary<string, VariableDeclarationSyntax>(StringComparer.Ordinal);
		var aliases = new Dictionary<string, (VariableDeclarationSyntax Owner, TypeSymbol Referent)>(StringComparer.Ordinal);
		var descriptors = new Dictionary<string, (TypeSymbol Type, HashSet<VariableDeclarationSyntax> Backings)>(StringComparer.Ordinal);
		var returns = new Dictionary<ReturnStatementSyntax, HeapReturnSelection>(ReferenceEqualityComparer.Instance);
		// Legacy code generation still indexes local storage by name.
		// Reject reused names rather than conflate lexical owners.
		var names = new HashSet<string>(parameters, StringComparer.Ordinal);
		var hasAllocation = false;
		if (!BindBlock(function.Body) || !hasAllocation || returns.Count == 0)
			return null;

		// A completely independent result also has an exact empty transfer.
		// Blanket retention must not keep unrelated allocations alive.
		return new System.Collections.ObjectModel.ReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>(returns);

		bool BindDeclaration(VariableDeclarationSyntax declaration)
		{
			if (!names.Add(declaration.Name) || !context.VariableSymbols.TryGetValue(declaration, out var local))
				return false;

			if (local.Type is PointerTypeSymbol { IsMutable: false } aliasType && !local.IsMutable && !local.IsHeapAllocated)
			{
				if (declaration.Initializer is not { } operand
					|| ResolveReference(operand, aliasType) is not { } origin)
					return false;

				aliases.Add(declaration.Name, origin);
				return true;
			}

			if (!local.IsMutable && !local.IsHeapAllocated && local.Type is StructTypeSymbol or UnionTypeSymbol
				&& !OwnershipTypeFacts.NeedsDestruction(local.Type, context) && declaration.Initializer is { } descriptor)
			{
				var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				if (!Collect(descriptor, local.Type, selected))
					return false;

				descriptors.Add(declaration.Name, (local.Type, selected));
				return true;
			}

			if (declaration.Initializer is not HeapAllocationExpressionSyntax { Expression: StructInitializationExpressionSyntax initializer }
				|| !local.IsHeapAllocated || local.Type is not StructTypeSymbol structure
				|| structure.Fields.Any(field => field.IsCycleCut || !field.Type.Equals(TypeSymbol.Int))
				|| initializer.Initializers.Count != structure.Fields.Count
				|| !initializer.Initializers.Select(field => field.MemberName).ToHashSet(StringComparer.Ordinal)
					.SetEquals(structure.Fields.Select(field => field.Name))
				|| initializer.Initializers.Any(field => field.Expression is not IntegerLiteralExpressionSyntax))
				return false;

			owners.Add(declaration.Name, declaration);
			hasAllocation = true;
			return true;
		}

		// Declarations are visible only after formation and only within
		// their lexical scope. Selections retain the declaration identity
		// after the temporary lookup entries have been removed.
		bool BindBlock(BlockStatementSyntax block)
		{
			var introduced = new List<string>();
			try
			{
				foreach (var statement in block.Statements)
				{
					if (statement is VariableDeclarationSyntax declaration)
					{
						if (!BindDeclaration(declaration))
							return false;

						introduced.Add(declaration.Name);
					}
					else if (!BindExit(statement))
					{
						return false;
					}
				}

				return true;
			}
			finally
			{
				foreach (var name in introduced)
				{
					owners.Remove(name);
					aliases.Remove(name);
					descriptors.Remove(name);
				}
			}
		}

		bool BindExit(SyntaxNode node)
		{
			switch (node)
			{
				case ReturnStatementSyntax { Expression: { } expression } returned:
				{
					var selected = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
					if (expression is TernaryExpressionSyntax { Condition: IdentifierExpressionSyntax test } conditional
						&& callable.ReturnType is StructTypeSymbol or UnionTypeSymbol
						&& !OwnershipTypeFacts.NeedsDestruction(callable.ReturnType, context) && parameters.Contains(test.Name))
					{
						var otherwise = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
						if (!Collect(conditional.ThenExpression, callable.ReturnType, selected)
							|| !Collect(conditional.ElseExpression, callable.ReturnType, otherwise))
							return false;

						if (!selected.SetEquals(otherwise))
							return returns.TryAdd(returned, new HeapReturnSelection(Order(selected), Order(otherwise)));
					}
					else if (!Collect(expression, callable.ReturnType, selected))
					{
						return false;
					}

					return returns.TryAdd(returned, new HeapReturnSelection(Order(selected)));
				}

				case IfStatementSyntax { Condition: IdentifierExpressionSyntax condition } branch:
					return parameters.Contains(condition.Name) && BindExit(branch.ThenStatement)
						&& (branch.ElseClause is null || BindExit(branch.ElseClause.Body));

				case BlockStatementSyntax { DeferredAction: null, IsFinallyExitCopy: false } block:
					return BindBlock(block);

				default:
					return false;
			}
		}

		// Repeated references transfer an allocation once; declaration
		// order is independent of the order of fields in the descriptor.
		IReadOnlyList<VariableDeclarationSyntax> Order(HashSet<VariableDeclarationSyntax> selected)
		{
			return Array.AsReadOnly(owners.Values.Where(selected.Contains).ToArray());
		}

		// Keep the allocation identity separate from the type of the
		// selected referent. Indirect and reference-bearing projections
		// cannot establish direct heap storage.
		(VariableDeclarationSyntax Owner, TypeSymbol Referent)? ResolveReference(ExpressionSyntax expression, PointerTypeSymbol reference)
		{
			if (expression is IdentifierExpressionSyntax alias && !reference.IsMutable
				&& aliases.TryGetValue(alias.Name, out var retained) && retained.Referent.Equals(reference.ReferencedType))
				return retained;

			if (expression is not BorrowExpressionSyntax borrow || borrow.IsMutable != reference.IsMutable
				|| MovePathBuilder.TryBuild(borrow.Expression) is not { } path
				|| !owners.TryGetValue(path.Root, out var owner))
				return null;

			var referent = context.VariableSymbols[owner].Type;
			foreach (var projection in path.Steps)
			{
				if (projection.Kind != ProjectionStepKind.Field || referent is not StructTypeSymbol structure
					|| OwnershipTypeFacts.NeedsDestruction(structure, context)
					|| structure.FindField(projection.Name!) is not { IsCycleCut: false } field
					|| field.Type is PointerTypeSymbol)
					return null;

				referent = field.Type;
			}

			return referent.Equals(reference.ReferencedType) ? (owner, referent) : null;
		}

		bool Collect(ExpressionSyntax expression, TypeSymbol type, HashSet<VariableDeclarationSyntax> selected)
		{
			// The selected default recipe for canonical nullable references
			// forms None, not a live reference with an unknown origin.
			if (expression is DefaultExpressionSyntax formation
				&& type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: true })
				return context.ResolvedDefaultPlans.TryGetValue(formation, out var plan)
					&& plan.IsEligible && plan.Type.Equals(type);

			if (expression is TernaryExpressionSyntax { Condition: IdentifierExpressionSyntax condition } conditional
				&& type is StructTypeSymbol or UnionTypeSymbol && parameters.Contains(condition.Name))
			{
				var thenBackings = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				var elseBackings = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
				if (!Collect(conditional.ThenExpression, type, thenBackings) || !Collect(conditional.ElseExpression, type, elseBackings)
					|| !thenBackings.SetEquals(elseBackings))
					return false;

				selected.UnionWith(thenBackings);
				return true;
			}

			if (type is PointerTypeSymbol reference)
			{
				if (ResolveReference(expression, reference) is not { } origin)
					return false;

				selected.Add(origin.Owner);
				return true;
			}

			if (expression is IdentifierExpressionSyntax descriptor
				&& descriptors.TryGetValue(descriptor.Name, out var retained) && retained.Type.Equals(type))
			{
				selected.UnionWith(retained.Backings);
				return true;
			}

			if (expression is StructInitializationExpressionSyntax aggregate)
			{
				if (type is StructTypeSymbol structure && !structure.HasDestructor
					&& context.ResolvedStructInitializers.TryGetValue(aggregate, out var fields)
					&& fields.Type.Equals(structure) && fields.Ordinals.Length == aggregate.Initializers.Count
					&& fields.Ordinals.Length == structure.Fields.Count)
				{
					for (var index = 0; index < fields.Ordinals.Length; index++)
					{
						var field = structure.Fields[fields.Ordinals[index]];
						if (field.IsCycleCut || field.Type is PointerTypeSymbol { IsMutable: true }
							|| !Collect(aggregate.Initializers[index].Expression, field.Type, selected))
							return false;
					}

					return true;
				}

				if (type is UnionTypeSymbol { IsUnsafe: false } union
					&& (!union.IsNpoEligible || union.IsCanonicalOption)
					&& aggregate.Initializers.Count == 1
					&& context.ResolvedTaggedInitializers.TryGetValue(aggregate.Initializers[0], out var variant)
					&& variant.Type.Equals(union))
				{
					return Collect(aggregate.Initializers[0].Expression, union.Fields[variant.Ordinal].Type, selected);
				}

				return false;
			}

			return type.Equals(TypeSymbol.Int) && expression is IntegerLiteralExpressionSyntax
				|| type.Equals(TypeSymbol.Bool) && expression is BooleanLiteralExpressionSyntax
				|| type.Equals(TypeSymbol.Void) && expression is VoidLiteralExpressionSyntax;
		}
	}
}
