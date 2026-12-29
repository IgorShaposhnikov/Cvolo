using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// An extension block that declares methods, constructors, destructors, and operators for a type.
/// </summary>
public sealed class ExtensionDeclarationSyntax(
	TextSpan span,
	string extendedTypeName,
	IReadOnlyList<FunctionDeclarationSyntax> methods,
	IReadOnlyList<DestructorDeclarationSyntax>? destructors = null,
	IReadOnlyList<ConstructorDeclarationSyntax>? constructors = null,
	IReadOnlyList<string>? genericParameters = null,
	string? conformsTo = null,
	Visibility? visibility = null,
	IReadOnlyDictionary<string, string>? genericParameterDefaults = null,
	TextSpan? nameSpan = null,
	TextSpan? conformsToSpan = null,
	IReadOnlyList<OperatorDeclarationSyntax>? operators = null,
	IReadOnlyDictionary<string, List<string>>? genericParameterConstraints = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an extension declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ExtensionDeclaration;

	/// <summary>
	/// The name of the extended type as written in source.
	/// </summary>
	public string ExtendedTypeName { get; } = extendedTypeName;

	/// <summary>
	/// Span of just the extended type-name token, for diagnostics that should highlight the name
	/// rather than the whole extension block (falls back to <see cref="SyntaxNode.Span"/>).
	/// </summary>
	public TextSpan NameSpan { get; } = nameSpan ?? span;

	/// <summary>
	/// The extension methods declared in this block.
	/// </summary>
	public IReadOnlyList<FunctionDeclarationSyntax> Methods { get; } = methods;

	/// <summary>
	/// The destructor declarations contained in this block.
	/// </summary>
	public IReadOnlyList<DestructorDeclarationSyntax> Destructors { get; } = destructors ?? [];

	/// <summary>
	/// The constructor declarations contained in this block.
	/// </summary>
	public IReadOnlyList<ConstructorDeclarationSyntax> Constructors { get; } = constructors ?? [];

	/// <summary>
	/// Operator overloads declared in this block. They are receiverless associated callables that
	/// register through the same path as a leading-dot function.
	/// </summary>
	public IReadOnlyList<OperatorDeclarationSyntax> Operators { get; } = operators ?? [];

	/// <summary>
	/// The generic parameter names declared by this extension block.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters ?? [];

	/// <summary>
	/// The nominal interface this extension makes its type conform to, if any.
	/// </summary>
	public string? ConformsTo { get; } = conformsTo;

	/// <summary>
	/// Span of just the conformance interface-name token, for diagnostics and navigation that
	/// target the name rather than the whole extension block (falls back to <see cref="SyntaxNode.Span"/>).
	/// </summary>
	public TextSpan ConformsToSpan { get; } = conformsToSpan ?? span;

	/// <summary>
	/// Baseline visibility inherited by all members of this block; null means unspecified (defaults to internal).
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Per-parameter default type arguments declared by this extension.
	/// </summary>
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; } = genericParameterDefaults ?? new Dictionary<string, string>();

	/// <summary>
	/// Per-parameter constraint bounds retained from owner <c>where</c> clauses, used to filter extension applicability.
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; } = genericParameterConstraints ?? new Dictionary<string, List<string>>();

	/// <summary>
	/// Returns the declared methods, destructors, constructors, and operators as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [.. Methods, .. Destructors, .. Constructors, .. Operators];
	}
}
