using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A single case clause of a switch statement, optionally binding a variant payload.
/// </summary>
public sealed class SwitchCaseSyntax(TextSpan span, string variantName, string? variableName, bool isDefault, IReadOnlyList<SyntaxNode> body) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a switch case clause.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.SwitchCase;

	/// <summary>
	/// The matched union variant name.
	/// </summary>
	public string VariantName { get; } = variantName;

	/// <summary>
	/// The optional payload binding name for the case.
	/// </summary>
	public string? VariableName { get; } = variableName;

	/// <summary>
	/// True when this case is the default fallback clause.
	/// </summary>
	public bool IsDefault { get; } = isDefault;

	/// <summary>
	/// The statements executed by the case clause.
	/// </summary>
	public IReadOnlyList<SyntaxNode> Body { get; } = body;

	/// <summary>
	/// Returns the case body statements as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Body;
	}
}

/// <summary>
/// A switch statement that dispatches on a union or enum value.
/// </summary>
public sealed class SwitchStatementSyntax(TextSpan span, ExpressionSyntax expression, IReadOnlyList<SwitchCaseSyntax> cases) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a switch statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.SwitchStatement;

	/// <summary>
	/// The expression evaluated to choose a case.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// The switch cases in declaration order.
	/// </summary>
	public IReadOnlyList<SwitchCaseSyntax> Cases { get; } = cases;

	/// <summary>
	/// Returns the selector expression and all cases as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [Expression, .. Cases];
	}
}
