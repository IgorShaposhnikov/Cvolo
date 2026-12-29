using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A destructor declaration attached to a struct.
/// </summary>
public sealed class DestructorDeclarationSyntax(TextSpan span, string structName, BlockStatementSyntax body, IReadOnlyList<AttributeSyntax>? attributes = null, Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a destructor declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.DestructorDeclaration;

	/// <summary>
	/// The name of the struct whose destructor is declared.
	/// </summary>
	public string StructName { get; } = structName;

	/// <summary>
	/// The executable destructor body.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// Attributes applied to the destructor declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// The visibility explicitly written in source, or null when implied.
	/// </summary>
	public Visibility? SyntacticVisibility { get; } = visibility;

	/// <summary>
	/// True when the destructor was generated as a builtin declaration.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// True when the destructor is a declaration-only builtin without a source body.
	/// </summary>
	public bool IsDeclarationOnly { get; set; }

	/// <summary>
	/// The source span of the builtin declaration when this node is synthetic.
	/// </summary>
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>
	/// Returns the destructor body as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Body;
	}

	/// <summary>
	/// Destructors flow through binding, validation and emission as ordinary void
	/// extension methods named "~T", so all existing machinery applies unchanged.
	/// The body reference is shared, keeping diagnostics spans accurate.
	/// </summary>
	public FunctionDeclarationSyntax ToFunctionDeclaration()
	{
		return new FunctionDeclarationSyntax(Span, "void", $"~{StructName}", [], [], Body, Attributes, visibility: SyntacticVisibility);
	}
}
