using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Validation;

/// <summary>
/// Validates the source rules a <c>finally</c> block must satisfy before the
/// lexical defer normalization runs. Control flow may not leave it and
/// <c>defer</c> cannot be nested inside it.
/// </summary>
public static class FinallyBodyValidator
{
	/// <summary>
	/// Diagnostic message reported when control flow leaves a <c>finally</c> block.
	/// </summary>
	private const string ControlFlowLeakMessage = "Control flow cannot leave a `finally` block.";

	/// <summary>
	/// Diagnostic message reported when a <c>defer</c> appears inside a <c>finally</c> block.
	/// </summary>
	private const string NestedDeferMessage = "`defer` cannot be nested inside a `finally` block.";

	/// <summary>
	/// Reports control-flow leaks and nested defers in source order without
	/// changing syntax or selecting any callable.
	/// </summary>
	public static void Validate(SyntaxNode body, DiagnosticBag diagnostics, CompilationContext fileContext)
	{
		switch (body)
		{
			case ReturnStatementSyntax returnStatement:
				diagnostics.Report(fileContext, returnStatement.Span, ControlFlowLeakMessage, DiagnosticIds.DeferControlFlowLeak);

				break;
			case BreakStatementSyntax breakStatement:
				diagnostics.Report(fileContext, breakStatement.Span, ControlFlowLeakMessage, DiagnosticIds.DeferControlFlowLeak);

				break;
			case ContinueStatementSyntax continueStatement:
				diagnostics.Report(fileContext, continueStatement.Span, ControlFlowLeakMessage, DiagnosticIds.DeferControlFlowLeak);

				break;
			case DeferStatementSyntax nestedDefer:
				diagnostics.Report(fileContext, nestedDefer.Span, NestedDeferMessage, DiagnosticIds.NestedDefer);
				Validate(nestedDefer.Body, diagnostics, fileContext);

				break;
			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
				{
					Validate(child, diagnostics, fileContext);
				}

				break;
			case IfStatementSyntax ifStatement:
				Validate(ifStatement.ThenStatement, diagnostics, fileContext);

				if (ifStatement.ElseClause is { } elseClause)
				{
					Validate(elseClause.Body, diagnostics, fileContext);
				}

				break;
			case WhileStatementSyntax whileStatement:
				Validate(whileStatement.Body, diagnostics, fileContext);

				break;
			case ForStatementSyntax forStatement:
				Validate(forStatement.Body, diagnostics, fileContext);

				break;
			case ForEachStatementSyntax forEachStatement:
				Validate(forEachStatement.Body, diagnostics, fileContext);

				break;
			case UnsafeBlockStatementSyntax unsafeBlockStatement:
				Validate(unsafeBlockStatement.Body, diagnostics, fileContext);

				break;
			case SwitchStatementSyntax switchStatement:
				foreach (var switchCase in switchStatement.Cases)
				{
					foreach (var child in switchCase.Body)
					{
						Validate(child, diagnostics, fileContext);
					}
				}

				break;
			case LabeledBlockStatementSyntax labeledBlock:
				Validate(labeledBlock.Body, diagnostics, fileContext);

				break;
		}
	}
}
