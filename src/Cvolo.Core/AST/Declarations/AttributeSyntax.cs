using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// An attribute application attached to a declaration.
/// </summary>
public sealed class AttributeSyntax(TextSpan span, string name, IReadOnlyList<ExpressionSyntax> arguments, IReadOnlyList<string?>? argumentNames = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an attribute application.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.Attribute;

	/// <summary>
	/// The attribute name as written in source.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The attribute arguments in source order.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax> Arguments { get; } = arguments;

	/// <summary>
	/// Parallel to <see cref="Arguments"/>; null for positional args, the identifier for named args (e.g. `win:` in [LibraryImport]).
	/// </summary>
	public IReadOnlyList<string?> ArgumentNames { get; } = argumentNames ?? new string?[arguments.Count];

	/// <summary>
	/// Returns the attribute arguments as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Arguments;
	}
}
