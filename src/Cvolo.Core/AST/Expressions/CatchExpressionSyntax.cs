using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// The arrow-lambda handler form of a catch expression.
/// </summary>
public sealed class CatchLambdaExpressionSyntax(TextSpan span, string errorName, BlockStatementSyntax body) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a catch lambda expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.CatchLambdaExpression;

	/// <summary>
	/// The name bound to the caught error value inside the arrow body, e.g. `(fileErr)`.
	/// </summary>
	public string ErrorName { get; } = errorName;

	/// <summary>
	/// The handler body block.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// Returns the handler body as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [Body];
	}
}

/// <summary>
/// A catch expression with either a literal fallback or an arrow-lambda handler.
/// </summary>
public sealed class CatchExpressionSyntax(TextSpan span, ExpressionSyntax operand, ExpressionSyntax? fallback, CatchLambdaExpressionSyntax? lambda = null) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a catch expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.CatchExpression;

	/// <summary>
	/// The expression whose failure is handled.
	/// </summary>
	public ExpressionSyntax Operand { get; } = operand;

	/// <summary>
	/// The fallback expression for the literal form (`X catch F`); null when a lambda is used.
	/// </summary>
	public ExpressionSyntax? Fallback { get; } = fallback;

	/// <summary>
	/// The arrow-lambda form (`X catch (e) => { ... }`); null when a literal fallback is used.
	/// </summary>
	public CatchLambdaExpressionSyntax? Lambda { get; } = lambda;

	/// <summary>
	/// Returns the operand, fallback, and lambda handler as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Operand;

		if (Fallback is not null)
		{
			yield return Fallback;
		}

		if (Lambda is not null)
		{
			yield return Lambda;
		}
	}
}
