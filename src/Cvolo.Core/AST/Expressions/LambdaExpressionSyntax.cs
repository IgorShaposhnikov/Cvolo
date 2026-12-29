using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A lambda expression with its capture mode, parameters, and expression or block body.
/// </summary>
public sealed class LambdaExpressionSyntax(
	TextSpan span,
	LambdaCaptureMode captureMode,
	IReadOnlyList<LambdaParameterSyntax> parameters,
	LambdaBodyKind bodyKind,
	ExpressionSyntax? expressionBody,
	BlockStatementSyntax? blockBody) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a lambda expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.LambdaExpression;

	/// <summary>
	/// The declared capture mode of the lambda.
	/// </summary>
	public LambdaCaptureMode CaptureMode { get; } = captureMode;

	/// <summary>
	/// The lambda parameters in declaration order.
	/// </summary>
	public IReadOnlyList<LambdaParameterSyntax> Parameters { get; } = parameters;

	/// <summary>
	/// Whether the lambda body is an expression or a block.
	/// </summary>
	public LambdaBodyKind BodyKind { get; } = bodyKind;

	/// <summary>
	/// The expression body, when the lambda uses the expression form.
	/// </summary>
	public ExpressionSyntax? ExpressionBody { get; } = expressionBody;

	/// <summary>
	/// The block body, when the lambda uses the block form.
	/// </summary>
	public BlockStatementSyntax? BlockBody { get; } = blockBody;

	/// <summary>
	/// Returns the parameters and active body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var parameter in Parameters)
		{
			yield return parameter;
		}

		if (ExpressionBody is not null)
		{
			yield return ExpressionBody;
		}

		if (BlockBody is not null)
		{
			yield return BlockBody;
		}
	}
}
