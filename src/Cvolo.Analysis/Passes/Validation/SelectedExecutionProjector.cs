using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Rewriters;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Materializes the compatibility syntax consumed by the existing source
/// emitter and control-flow adapters from the selected try and catch plans.
/// </summary>
/// <remarks>
/// Selection and validation happen in the ordinary binder. This projector
/// never inspects declaration indexes, predicts Result shapes from names, or
/// chooses an overload; it only lowers the already selected plan and validates
/// the generated nodes through the shared statement validator.
/// </remarks>
internal sealed class SelectedExecutionProjector(
	BindingContext context,
	ValidationContext validation,
	Action<VariableDeclarationSyntax, SymbolTable, FunctionDeclarationSyntax> checkVariableDeclaration,
	Action<SyntaxNode, SymbolTable, FunctionDeclarationSyntax> checkStatement,
	Action<BlockStatementSyntax, SymbolTable, FunctionDeclarationSyntax> checkBlock,
	Action<TextSpan, string, string> reportDiagnostics)
{
	/// <summary>
	/// Projects a validated catch expression seam from its bound Result plan.
	/// The original operand is bound once by the statement validator; this
	/// method only materializes and validates the compatibility dispatch.
	/// </summary>
	internal void BindCatchExpression(SyntaxNode statement, CatchExpressionSyntax catcher, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		context.PublishCatchExpression(statement, catcher, null, null);
		var file = context.FileContexts[context.CurrentUnit!];
		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		var execution = new TryCatchRewriter(context.Diagnostics, file).LowerSelectedCatch(statement, catcher);
		checkVariableDeclaration(execution.Temporary, scope, function);

		if (context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore)
			return;

		var temporary = context.VariableSymbols.GetValueOrDefault(execution.Temporary);
		var shape = temporary?.Type is UnionTypeSymbol result ? HirResultShape.Capture(result) : null;
		var selection = catcher.Operand is CallExpressionSyntax call ? context.GetCallSelection(call) : null;
		if (IsInvalidCatchShape(shape, catcher, selection))
		{
			reportDiagnostics(catcher.Span, "The `catch` operator requires a valid left-hand expression yielding a Result shape.", DiagnosticIds.CatchRequiresResult);
			return;
		}

		execution = ApplySelectedCatchOwnership(statement, catcher, scope, execution, temporary, shape!);
		foreach (var operation in execution.Statements.Skip(1))
		{
			checkStatement(operation, scope, function);
		}

		if (context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore)
			return;

		var seam = statement switch
		{
			VariableDeclarationSyntax => HirCatchSeam.Declaration,
			ReturnStatementSyntax => HirCatchSeam.Return,
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax { Name: not "_" } } } => HirCatchSeam.Assignment,
			_ => HirCatchSeam.Discard
		};
		var plan = new HirCatchExpressionPlan(context.WrittenOrigin(file.FilePath, catcher.Span), shape, selection, seam, catcher.Lambda is not null);
		context.PublishCatchExpression(statement, catcher, plan, execution);
	}

	private static bool IsInvalidCatchShape(HirResultShape? shape, CatchExpressionSyntax catcher, HirCallSelection? selection)
	{
		if (shape is null)
			return true;

		if (catcher.Operand is not CallExpressionSyntax)
			return false;

		return selection is null || !selection.Signature.ReturnType.Equals(shape.Type);
	}

	private SelectedCatchExecution ApplySelectedCatchOwnership(SyntaxNode statement, CatchExpressionSyntax catcher, SymbolTable scope, SelectedCatchExecution execution, VariableSymbol? temporary, HirResultShape shape)
	{
		if (catcher.Lambda is not null && temporary?.Type is UnionTypeSymbol errorResult
			&& errorResult.FindField("Err") is { } error && OwnershipTypeFacts.NeedsDestruction(error.Type, context)
			&& ResultTryBinder.IsWholeErrorPayload(error.Type, context))
		{
			execution = TryCatchRewriter.BindSelectedCatchOwner(execution);
		}

		if (statement is ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax target } }
			&& target.Name != "_" && scope.Lookup(target.Name) is VariableSymbol destination)
		{
			if (catcher.Lambda is not null)
			{
				execution = TryCatchRewriter.StageSelectedCatchHandlerTail(execution, destination.Type.Name);
			}

			if (!destination.IsGlobal && destination.IsMutable && temporary?.Type is UnionTypeSymbol ownerResult
				&& ownerResult.FindField("Ok") is { Type: StructTypeSymbol success }
				&& destination.Type.Identity.Equals(success.Identity)
				&& OwnershipTypeFacts.HasUserDestructor(success, context)
				&& ResultTryBinder.IsWholeErrorPayload(success, context))
			{
				execution = TryCatchRewriter.StageSelectedCatchAssignment(execution, success.Name, target.Name);
			}
		}

		return execution;
	}

	/// <summary>
	/// Projects a checked try execution from the Result plan selected by
	/// <see cref="ResultTryBinder"/> and validates only the generated nodes.
	/// </summary>
	internal void BindTryExecution(TryStatementSyntax statement, SelectedTryLowering selected, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		var file = context.FileContexts[context.CurrentUnit!];
		var lowered = new TryCatchRewriter(context.Diagnostics, file).LowerSelectedTry(statement, selected);
		var oldStatements = validation.ReusedTryStatements;
		var oldCalls = validation.ReusedTryCalls;

		validation.ReusedTryStatements = new HashSet<SyntaxNode>(statement.Body.Statements.Concat(
			statement.CatchClauses.SelectMany(clause => clause.Body.Statements)).Concat(
			statement.FinallyBody?.Statements ?? []), ReferenceEqualityComparer.Instance);

		var reusedCalls = new HashSet<CallExpressionSyntax>(ReferenceEqualityComparer.Instance);

		var pending = new Stack<SyntaxNode>();
		pending.Push(statement);

		while (pending.TryPop(out var node))
		{
			if (node is CallExpressionSyntax call)
			{
				reusedCalls.Add(call);
			}

			foreach (var child in node.GetChildren())
			{
				pending.Push(child);
			}
		}

		validation.ReusedTryCalls = reusedCalls;
		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		try
		{
			checkBlock(lowered.Body, new SymbolTable(scope), function);
		}
		finally
		{
			validation.ReusedTryStatements = oldStatements;
			validation.ReusedTryCalls = oldCalls;
		}

		if (context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) == errorsBefore)
		{
			context.PublishExecutableTry(statement, lowered);
		}
		else
		{
			context.PublishTryPlan(statement, null);
		}
	}
}
