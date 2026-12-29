using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A union type declaration with its fields and optional raw unsafe storage form.
/// </summary>
public sealed class UnionDeclarationSyntax(
	TextSpan span,
	string name,
	IReadOnlyList<string> genericParameters,
	IReadOnlyList<UnionFieldSyntax> fields,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	Visibility? visibility = null,
	IReadOnlyDictionary<string, string>? genericParameterDefaults = null,
	bool isUnsafe = false,
	IReadOnlyDictionary<string, List<string>>? genericParameterConstraints = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a union declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.UnionDeclaration;

	/// <summary>
	/// The declared union name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The generic parameter names declared by the union.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// The union fields in declaration order.
	/// </summary>
	public IReadOnlyList<UnionFieldSyntax> Fields { get; } = fields;

	/// <summary>
	/// Attributes applied to the union declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// True when the union is declared with the 'unsafe' modifier: a raw C-compatible union with
	/// overlapping storage and no tag, as opposed to the default tagged union.
	/// </summary>
	public bool IsUnsafe { get; } = isUnsafe;

	/// <summary>
	/// Per-parameter default type arguments declared by the union.
	/// </summary>
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; } = genericParameterDefaults ?? new Dictionary<string, string>();

	/// <summary>
	/// Per-parameter constraint bounds retained from <c>where</c> clauses (ordinary constraints are enforced, not discarded).
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; } = genericParameterConstraints ?? new Dictionary<string, List<string>>();

	/// <summary>
	/// True when the union was generated as a builtin declaration.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// The source span of the builtin declaration when this node is synthetic.
	/// </summary>
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>
	/// Returns the union fields as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Fields;
	}
}

/// <summary>
/// A single field declared inside a union with its type and optional visibility.
/// </summary>
public sealed class UnionFieldSyntax(TextSpan span, string type, string name, Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a union field declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.UnionField;

	/// <summary>
	/// The declared field type as written in source.
	/// </summary>
	public string Type { get; } = type;

	/// <summary>
	/// The declared field name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// True when the field represents the empty variant of the union.
	/// </summary>
	public bool IsVoidVariant => Type == "void";

	/// <summary>
	/// Visibility explicitly written on the field, or null when it inherits the union visibility.
	/// </summary>
	public Visibility? SyntacticVisibility { get; } = visibility;

	/// <summary>
	/// Standalone fallback used before the enclosing union applies inherited visibility.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Union fields have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
