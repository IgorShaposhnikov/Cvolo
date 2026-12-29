using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Base;

/// <summary>
/// The root syntax node for one parsed source file.
/// </summary>
public sealed class CompilationUnitSyntax(
	TextSpan span,
	CompilationContext context,
	IReadOnlyList<UsingDirectiveSyntax> usings,
	NamespaceDeclarationSyntax? namespaceDeclaration,
	IReadOnlyList<SyntaxNode> members) : SyntaxNode(span)
{
	public override SyntaxKind Kind => SyntaxKind.CompilationUnit;

	/// <summary>
	/// The compilation context that owns source text and diagnostics for this unit.
	/// </summary>
	public CompilationContext Context { get; } = context;

	/// <summary>
	/// The file-level using directives in source order.
	/// </summary>
	public IReadOnlyList<UsingDirectiveSyntax> Usings { get; } = usings;

	/// <summary>
	/// The file-scoped namespace declaration wrapping the members, when present.
	/// </summary>
	public NamespaceDeclarationSyntax? NamespaceDeclaration { get; } = namespaceDeclaration;

	/// <summary>
	/// The top-level declarations contained by the file.
	/// </summary>
	public IReadOnlyList<SyntaxNode> Members { get; } = members;

	/// <summary>
	/// Returns the using directives and namespace declaration or top-level members.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [.. Usings, .. (NamespaceDeclaration != null ? [NamespaceDeclaration] : Members)];
	}
}
