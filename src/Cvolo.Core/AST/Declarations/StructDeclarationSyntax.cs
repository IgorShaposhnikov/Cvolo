using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A struct type declaration with its fields, optional embedded type, and generic bounds.
/// </summary>
public sealed class StructDeclarationSyntax(
	TextSpan span,
	string name,
	IReadOnlyList<string> genericParameters,
	IReadOnlyList<StructFieldSyntax> fields,
	string? embeddedType = null,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	Visibility? visibility = null,
	IReadOnlyDictionary<string, string>? genericParameterDefaults = null,
	IReadOnlyDictionary<string, List<string>>? genericParameterConstraints = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a struct declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.StructDeclaration;

	/// <summary>
	/// The declared struct name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The generic parameter names declared by the struct.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// The struct fields in declaration order.
	/// </summary>
	public IReadOnlyList<StructFieldSyntax> Fields { get; } = fields;

	/// <summary>
	/// The struct embedded via the `embed Base` header clause, if any.
	/// Embedded fields flatten at the beginning of this struct's layout and the
	/// embedded type's extension methods are promoted onto this struct.
	/// </summary>
	public string? EmbeddedType { get; } = embeddedType;

	/// <summary>
	/// Attributes applied to the struct declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Per-parameter constraint bounds for interface and protocol generic requirements.
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; } = genericParameterConstraints ?? new Dictionary<string, List<string>>();

	/// <summary>
	/// Per-parameter default type arguments declared by the struct.
	/// </summary>
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; } = genericParameterDefaults ?? new Dictionary<string, string>();

	/// <summary>
	/// True when the struct was generated as a builtin declaration.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// The source span of the builtin declaration when this node is synthetic.
	/// </summary>
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>
	/// Returns the struct fields as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Fields;
	}
}

/// <summary>
/// A single field declared inside a struct with its type and visibility.
/// </summary>
public sealed class StructFieldSyntax(TextSpan span, string type, string name, Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind used for struct field declarations.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.Parameter;

	/// <summary>
	/// The declared field type as written in source.
	/// </summary>
	public string Type { get; } = type;

	/// <summary>
	/// The declared field name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The effective visibility of the field.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Private;

	/// <summary>
	/// Struct fields have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
