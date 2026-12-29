using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns ordinary moved-value state transitions, by-value ownership transfer, and large-copy
/// diagnostics for one safety traversal. Safe-delegate capture and escape policy are owned by
/// <see cref="SafeDelegateAnalyzer"/>.
/// </summary>
internal sealed class MoveAnalyzer(
	BindingContext context,
	BorrowTracker borrows,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> resolveExpressionType)
{
	private readonly Func<ExpressionSyntax, SymbolTable, TypeSymbol?> _resolveExpressionType = resolveExpressionType;
	private readonly Dictionary<VariableSymbol, bool> _declarationMoved = new(ReferenceEqualityComparer.Instance);
	private IMirOwnershipFlowFacts? _graphFacts;

	private ClassificationAnalyzer Classification
	{
		get => context.Classification;
	}

	/// <summary>
	/// Binds the verified ownership-flow facts for the function currently
	/// being checked and clears declaration provenance from the prior body.
	/// </summary>
	internal void SetGraphFacts(IMirOwnershipFlowFacts? graphFacts)
	{
		_graphFacts = graphFacts;
		_declarationMoved.Clear();
	}

	/// <summary>
	/// Records whether the verified graph observes a move of the storage
	/// declared by one local so later moved-state reads consult graph facts.
	/// </summary>
	internal void TrackDeclaration(VariableDeclarationSyntax declaration, VariableSymbol symbol)
	{
		_declarationMoved[symbol] = _graphFacts is not null && _graphFacts.IsMovedAt(declaration.Span);
	}

	/// <summary>
	/// Reports a read of a local or global value that has already been moved.
	/// </summary>
	public void VerifyReadable(IdentifierExpressionSyntax identifier, SymbolTable scope)
	{
		var symbol = scope.Lookup(identifier.Name) as VariableSymbol ?? context.ResolveGlobalReference(identifier.Name, out _);
		if (symbol is { IsMoved: true })
		{
			var moved = true;

			if (_graphFacts is not null)
			{
				if (_declarationMoved.TryGetValue(symbol, out var graphMoved))
				{
					moved = graphMoved;
				}
			}

			if (!moved)
				return;

			context.Diagnostics.Report(
				context.CurrentUnit!.Context,
				identifier.Span,
				$"Use of moved variable '{identifier.Name}'",
				DiagnosticIds.UseOfMovedVariable);

			// Diagnostic precedence (§22.1): when the same read is primarily a use-after-move
			// failure, the definite-assignment 'possibly uninitialized' diagnostic for that exact
			// read is suppressed so ownership is reported as the single cause.
			context.Diagnostics.Suppress(
				DiagnosticIds.UseOfPossiblyUninitializedVariable,
				identifier.Span);
		}
	}

	/// <summary>
	/// Returns whether the type uses move-only resource semantics.
	/// </summary>
	public bool IsMoveOnly(TypeSymbol type)
	{
		return Classification.IsResourceMove(type);
	}

	/// <summary>
	/// Marks a value as moved without adding any additional policy checks.
	/// </summary>
	public void MarkMoved(VariableSymbol symbol)
	{
		symbol.IsMoved = true;
	}

	/// <summary>
	/// Marks a value initialized again after direct assignment.
	/// </summary>
	public void ResetMoved(VariableSymbol symbol)
	{
		symbol.IsMoved = false;
	}

	/// <summary>
	/// Applies by-value argument transfer semantics. Move-only aggregates and slices consume an
	/// identifier argument after verifying that no field borrow keeps the source locked; large
	/// copyable aggregates keep their value and receive the existing performance warning.
	/// </summary>
	public void HandleByValueArgument(ExpressionSyntax argument, SymbolTable scope)
	{
		if (argument is StructInitializationExpressionSyntax or BorrowExpressionSyntax)
			return;

		var type = _resolveExpressionType(argument, scope);
		if (type is StructTypeSymbol or UnionTypeSymbol)
		{
			var kind = Classification.Classify(type, out var size);

			switch (kind)
			{
				case CopyKind.ResourceMove:
					MoveIdentifierArgument(argument, scope);

					break;

				case CopyKind.LargeCopy:
					ReportLargeCopyWarning(argument.Span, type.Name, size);

					break;
			}
		}
		else if (type is SliceTypeSymbol)
		{
			MoveIdentifierArgument(argument, scope);
		}
	}

	/// <summary>
	/// Transfers ownership of an identifier argument after verifying that no active field
	/// borrow locks the source variable.
	/// </summary>
	private void MoveIdentifierArgument(ExpressionSyntax argument, SymbolTable scope)
	{
		if (argument is not IdentifierExpressionSyntax identifier)
			return;

		if (scope.Lookup(identifier.Name) is not VariableSymbol variable)
			return;

		borrows.VerifyUnlocked(argument, "move");
		variable.IsMoved = true;
	}

	/// <summary>
	/// Reports the shared large-copy warning for a value name and its byte size.
	/// </summary>
	private void ReportLargeCopyWarning(TextSpan span, string valueName, long? size)
	{
		var message = $"'{valueName}' is {size} bytes. Copying by value duplicates the payload. Consider passing by 'ref'.";
		context.Diagnostics.ReportWarning(
			context.CurrentUnit!.Context,
			span,
			message,
			DiagnosticIds.LargeCopyWarning);
	}

	/// <summary>
	/// Emits the existing large-copy warning for a struct initializer source while preserving the
	/// special case that constructing a fresh struct literal is not treated as a duplicated value.
	/// </summary>
	public void EmitLargeCopyWarningIfNeeded(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is StructInitializationExpressionSyntax)
			return;

		var type = _resolveExpressionType(expression, scope);
		if (type is StructTypeSymbol structType)
		{
			var kind = Classification.Classify(structType, out var size);
			if (kind == CopyKind.LargeCopy)
			{
				ReportLargeCopyWarning(expression.Span, structType.Name, size);
			}
		}
	}

	/// <summary>
	/// Emits the existing large-copy warning for an identifier used on the right of assignment.
	/// </summary>
	public void HandleCopyAssignment(ExpressionSyntax rightExpression, SymbolTable scope)
	{
		if (rightExpression is not IdentifierExpressionSyntax identifier)
			return;

		if (scope.Lookup(identifier.Name) is not VariableSymbol { Type: StructTypeSymbol rightStruct })
			return;

		var kind = Classification.Classify(rightStruct, out var size);
		if (kind == CopyKind.LargeCopy)
		{
			ReportLargeCopyWarning(identifier.Span, identifier.Name, size);
		}
	}
}
