using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A namespace declaration that groups using directives and member declarations.
/// </summary>
public sealed class NamespaceDeclarationSyntax(
	TextSpan span,
	string name,
	IReadOnlyList<UsingDirectiveSyntax> usings,
	IReadOnlyList<SyntaxNode> members) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a namespace declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.NamespaceDeclaration;

	/// <summary>
	/// The declared namespace name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The using directives declared inside the namespace.
	/// </summary>
	public IReadOnlyList<UsingDirectiveSyntax> Usings { get; } = usings;

	/// <summary>
	/// The member declarations contained by the namespace.
	/// </summary>
	public IReadOnlyList<SyntaxNode> Members { get; } = members;

	/// <summary>
	/// Returns the namespace usings and members as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [.. Usings, .. Members];
	}
}
