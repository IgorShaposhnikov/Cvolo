using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// An enum type declaration with its underlying storage type and variants.
/// </summary>
public sealed class EnumDeclarationSyntax(
	TextSpan span,
	string name,
	string? storageType,
	IReadOnlyList<EnumVariantDeclarationSyntax> variants,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an enum declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.EnumDeclaration;

	/// <summary>
	/// The declared enum name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The explicit storage type, or null when the default enum storage applies.
	/// </summary>
	public string? StorageType { get; } = storageType;

	/// <summary>
	/// The enum variants in declaration order.
	/// </summary>
	public IReadOnlyList<EnumVariantDeclarationSyntax> Variants { get; } = variants;

	/// <summary>
	/// Attributes applied to the enum declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// True when the enum was generated as a builtin declaration.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// The source span of the builtin declaration when this node is synthetic.
	/// </summary>
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>
	/// Returns the enum variants as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Variants;
	}
}

/// <summary>
/// A single variant declared inside an enum with an optional value expression.
/// </summary>
public sealed class EnumVariantDeclarationSyntax(TextSpan span, string name, ExpressionSyntax? value = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an enum variant declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.EnumVariant;

	/// <summary>
	/// The declared variant name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The explicit variant value expression, when written.
	/// </summary>
	public ExpressionSyntax? Value { get; } = value;

	/// <summary>
	/// Returns the value expression when present.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Value is not null ? [Value] : [];
	}
}
