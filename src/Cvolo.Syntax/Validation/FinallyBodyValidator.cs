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
	/// Reports control-flow leaks and nested defers in source order without
	/// changing syntax or selecting any callable.
	/// </summary>
	public static void Validate(SyntaxNode body, DiagnosticBag diagnostics, CompilationContext fileContext)
	{
		switch (body)
		{
			case ReturnStatementSyntax ret:
				diagnostics.Report(fileContext, ret.Span, "Control flow cannot leave a `finally` block.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case BreakStatementSyntax brk:
				diagnostics.Report(fileContext, brk.Span, "Control flow cannot leave a `finally` block.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case ContinueStatementSyntax cont:
				diagnostics.Report(fileContext, cont.Span, "Control flow cannot leave a `finally` block.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case DeferStatementSyntax nestedDefer:
				diagnostics.Report(fileContext, nestedDefer.Span, "`defer` cannot be nested inside a `finally` block.", DiagnosticIds.NestedDefer);
				Validate(nestedDefer.Body, diagnostics, fileContext);
				break;
			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
				{
					Validate(child, diagnostics, fileContext);
				}

				break;
			case IfStatementSyntax ifStmt:
				Validate(ifStmt.ThenStatement, diagnostics, fileContext);

				if (ifStmt.ElseClause is { } elseClause)
				{
					Validate(elseClause.Body, diagnostics, fileContext);
				}

				break;
			case WhileStatementSyntax whileStmt:
				Validate(whileStmt.Body, diagnostics, fileContext);
				break;
			case ForStatementSyntax forStmt:
				Validate(forStmt.Body, diagnostics, fileContext);
				break;
			case ForEachStatementSyntax forEach:
				Validate(forEach.Body, diagnostics, fileContext);
				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				Validate(unsafeBlock.Body, diagnostics, fileContext);
				break;
			case SwitchStatementSyntax sw:
				foreach (var c in sw.Cases)
				{
					foreach (var child in c.Body)
					{
						Validate(child, diagnostics, fileContext);
					}
				}

				break;
			case LabeledBlockStatementSyntax labeled:
				Validate(labeled.Body, diagnostics, fileContext);
				break;
		}
	}
}
