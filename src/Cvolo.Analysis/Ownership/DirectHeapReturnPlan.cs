using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// A bounded compatibility proof for direct unbound heap returns before
/// escaping backing is represented by HIR/MIR. Only fresh root-scope
/// objects initialized with scalar literals, immutable readonly aliases,
/// scalar condition parameters and direct return edges are admitted.
/// Calls, mutation, nested allocation and captures remain opaque.
/// The selected declaration is the owner, not the reference result type.
/// </summary>
internal static class DirectHeapReturnPlan
{
	internal static IReadOnlyDictionary<ReturnStatementSyntax, VariableDeclarationSyntax>? TryBind(BindingContext context, FunctionDeclarationSyntax function)
	{
		if (context.Diagnostics.HasErrors
			|| !context.DeclaredFunctionSymbols.TryGetValue(function, out var callable)
			|| callable.SafetyTier != SafetyTier.Unbound || callable.CallableKind != CallableKind.Free
			|| callable.ReturnType is not PointerTypeSymbol reference
			|| callable.Parameters.Any(parameter => !parameter.Type.Equals(TypeSymbol.Bool)))
			return null;

		var parameters = callable.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
		var owners = new Dictionary<string, VariableDeclarationSyntax>(StringComparer.Ordinal);
		var aliases = new Dictionary<string, VariableDeclarationSyntax>(StringComparer.Ordinal);
		var returns = new Dictionary<ReturnStatementSyntax, VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
		var statements = function.Body.Statements;
		var index = 0;
		for (; index < statements.Count && statements[index] is VariableDeclarationSyntax declaration; index++)
		{
			if (parameters.Contains(declaration.Name) || owners.ContainsKey(declaration.Name) || aliases.ContainsKey(declaration.Name)
				|| !context.VariableSymbols.TryGetValue(declaration, out var local))
				return null;

			if (local.Type is PointerTypeSymbol { IsMutable: false } aliasType && !local.IsMutable && !local.IsHeapAllocated)
			{
				var origin = declaration.Initializer switch
				{
					BorrowExpressionSyntax { IsMutable: false, Expression: IdentifierExpressionSyntax borrowed } => owners.GetValueOrDefault(borrowed.Name),
					IdentifierExpressionSyntax copied => aliases.GetValueOrDefault(copied.Name),
					_ => null
				};
				if (origin is null || !context.VariableSymbols[origin].Type.Equals(aliasType.ReferencedType))
					return null;

				aliases.Add(declaration.Name, origin);
				continue;
			}

			if (declaration.Initializer is not HeapAllocationExpressionSyntax { Expression: StructInitializationExpressionSyntax initializer }
				|| !local.IsHeapAllocated || local.Type is not StructTypeSymbol structure
				|| structure.Fields.Any(field => field.IsCycleCut || !field.Type.Equals(TypeSymbol.Int))
				|| initializer.Initializers.Count != structure.Fields.Count
				|| !initializer.Initializers.Select(field => field.MemberName).ToHashSet(StringComparer.Ordinal)
					.SetEquals(structure.Fields.Select(field => field.Name))
				|| initializer.Initializers.Any(field => field.Expression is not IntegerLiteralExpressionSyntax))
				return null;

			owners.Add(declaration.Name, declaration);
		}

		if (owners.Count == 0 || index == statements.Count)
			return null;

		for (; index < statements.Count; index++)
		{
			if (!BindExit(statements[index]))
				return null;
		}

		return returns.Count > 0 ? new System.Collections.ObjectModel.ReadOnlyDictionary<ReturnStatementSyntax, VariableDeclarationSyntax>(returns) : null;

		bool BindExit(SyntaxNode node)
		{
			switch (node)
			{
				case ReturnStatementSyntax { Expression: BorrowExpressionSyntax { Expression: IdentifierExpressionSyntax identifier } borrow } returned:
					if (borrow.IsMutable != reference.IsMutable || !owners.TryGetValue(identifier.Name, out var owner)
						|| !context.VariableSymbols[owner].Type.Equals(reference.ReferencedType))
						return false;

					return returns.TryAdd(returned, owner);

				case ReturnStatementSyntax { Expression: IdentifierExpressionSyntax alias } aliasReturn:
					return !reference.IsMutable && aliases.TryGetValue(alias.Name, out var selectedOwner)
						&& context.VariableSymbols[selectedOwner].Type.Equals(reference.ReferencedType)
						&& returns.TryAdd(aliasReturn, selectedOwner);

				case IfStatementSyntax { Condition: IdentifierExpressionSyntax condition } branch:
					return parameters.Contains(condition.Name) && BindExit(branch.ThenStatement)
						&& (branch.ElseClause is null || BindExit(branch.ElseClause.Body));

				case BlockStatementSyntax { DeferredAction: null, IsFinallyExitCopy: false } block:
					return block.Statements.All(BindExit);

				default:
					return false;
			}
		}
	}
}
