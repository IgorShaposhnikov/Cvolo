using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Provides the small set of read-only expression facts shared by safety analyzers without
/// introducing an additional syntax traversal or broadening their individual responsibilities.
/// </summary>
internal sealed class SafetyExpressionFacts(BindingContext context)
{
	/// <summary>
	/// Resolves the expression forms recognized by safety analysis while preserving the pass's
	/// intentionally partial type-resolution behavior.
	/// </summary>
	public TypeSymbol? ResolveExpressionType(ExpressionSyntax expression, SymbolTable scope)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier =>
				scope.Lookup(identifier.Name) is VariableSymbol variable ? variable.Type : null,
			CallExpressionSyntax callExpression =>
				context.Facts.Calls.TryGetValue(callExpression, out var callee) ? callee.ReturnType : null,
			StructInitializationExpressionSyntax structInitialization => context.ResolveType(structInitialization.StructTypeName),
			BorrowExpressionSyntax borrowExpression => new PointerTypeSymbol(
				ResolveExpressionType(borrowExpression.Expression, scope) ?? TypeSymbol.Int,
				borrowExpression.IsMutable),
			_ => null
		};
	}

	/// <summary>
	/// Peels supported projections and borrows to recover the root identifier used by safety-state tracking.
	/// </summary>
	public string? GetBaseIdentifierName(ExpressionSyntax expression)
	{
		if (expression is IdentifierExpressionSyntax identifier)
			return identifier.Name;

		if (expression is MemberAccessExpressionSyntax memberAccess)
			return GetBaseIdentifierName(memberAccess.Expression);

		if (expression is IndexExpressionSyntax indexExpression)
			return GetBaseIdentifierName(indexExpression.Left);

		if (expression is BorrowExpressionSyntax borrowExpression)
			return GetBaseIdentifierName(borrowExpression.Expression);

		return null;
	}
}
