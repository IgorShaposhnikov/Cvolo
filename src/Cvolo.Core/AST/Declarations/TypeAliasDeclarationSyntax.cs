using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A top-level type alias declaration: <c>alias AliasName = ExistingType;</c>.
/// The alias is zero-cost — it is resolved to its underlying type during binding
/// and erased before code generation. Optional generic parameters enable
/// parameterized aliases (e.g. <c>alias NodeRef&lt;T&gt; = Mut&lt;LinkedListNode&lt;T&gt;&gt;?;</c>).
/// Attributes and visibility are reserved for a future module system.
/// </summary>
public sealed class TypeAliasDeclarationSyntax(
	TextSpan span,
	string name,
	string type,
	IReadOnlyList<string> genericParameters,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a type alias declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.TypeAliasDeclaration;

	/// <summary>
	/// The declared alias name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The underlying type the alias resolves to.
	/// </summary>
	public string Type { get; } = type;

	/// <summary>
	/// The generic parameter names declared by the alias.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// Attributes applied to the alias declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Type alias declarations have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
