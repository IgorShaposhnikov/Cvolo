using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A single parameter declared on a lambda expression.
/// </summary>
public sealed class LambdaParameterSyntax(TextSpan span, string name, string? explicitType = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a lambda parameter.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.LambdaParameter;

	/// <summary>
	/// The declared parameter name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The optional explicit parameter type, or null when inferred.
	/// </summary>
	public string? ExplicitType { get; } = explicitType;

	/// <summary>
	/// Lambda parameters have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
