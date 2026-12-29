using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A single operand of an inline assembly expression with its constraint and value expression.
/// </summary>
public sealed class AsmOperandSyntax(TextSpan span, string? name, string constraint, ExpressionSyntax expression) : SyntaxNode(span)
{
	/// <summary>
	/// The optional operand name.
	/// </summary>
	public string? Name { get; } = name;

	/// <summary>
	/// The constraint string controlling register or memory placement.
	/// </summary>
	public string Constraint { get; } = constraint;

	/// <summary>
	/// The expression supplying or receiving the operand value.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// True when the constraint marks the operand as an output.
	/// </summary>
	public bool IsOutput
	{
		get => Constraint.StartsWith('=');
	}

	/// <summary>
	/// The syntax kind of an inline assembly operand.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.AsmOperand;

	/// <summary>
	/// Returns the operand value expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Expression;
	}
}
