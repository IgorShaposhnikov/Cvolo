using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// An inline assembly expression with its template, operands, clobbers, and options.
/// </summary>
public sealed class AsmExpressionSyntax(
	TextSpan span,
	string template,
	List<AsmOperandSyntax> operands,
	List<string> clobbers,
	AsmOptions options,
	string? resultType) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an inline assembly expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.AsmExpression;

	/// <summary>
	/// The assembly template text.
	/// </summary>
	public string Template { get; } = template;

	/// <summary>
	/// The assembly operands in declaration order.
	/// </summary>
	public List<AsmOperandSyntax> Operands { get; } = operands;

	/// <summary>
	/// The clobber names declared on the assembly expression.
	/// </summary>
	public List<string> Clobbers { get; } = clobbers;

	/// <summary>
	/// The assembly option flags written on the expression.
	/// </summary>
	public AsmOptions Options { get; } = options;

	/// <summary>
	/// The result type name, or null when the assembly expression produces no result.
	/// </summary>
	public string? ResultType { get; } = resultType;

	/// <summary>
	/// Returns the assembly operands as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var operand in Operands)
		{
			yield return operand;
		}
	}
}
