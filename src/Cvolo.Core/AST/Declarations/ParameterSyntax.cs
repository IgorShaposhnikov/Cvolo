using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

public sealed class ParameterSyntax(
	TextSpan span,
	string type,
	string name,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	ExpressionSyntax? defaultValue = null) : SyntaxNode(span)
{
	public override SyntaxKind Kind => SyntaxKind.Parameter;

	public string Type { get; } = type;
	public string Name { get; } = name;
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The declaration-default expression, when the source explicitly wrote one. It is bound in
	/// the declaration scope and never re-bound in a caller's scope.
	/// </summary>
	public ExpressionSyntax? DefaultValue { get; } = defaultValue;

	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var attribute in Attributes)
		{
			yield return attribute;
		}

		if (DefaultValue is not null)
		{
			yield return DefaultValue;
		}
	}
}
