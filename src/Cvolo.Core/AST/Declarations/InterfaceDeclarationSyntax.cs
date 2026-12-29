using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A nominal interface contract: a name plus a set of required method
/// signatures. In the static-only model an interface carries no value
/// representation; a value/ref parameter typed as an interface is lowered to
/// a generic template and monomorphized at each concrete conforming call site.
/// </summary>
public sealed class InterfaceDeclarationSyntax(
	TextSpan span,
	string name,
	IReadOnlyList<string> genericParameters,
	IReadOnlyList<InterfaceMethodDeclarationSyntax> members,
	IReadOnlyList<string>? bases = null,
	string? constraint = null,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an interface declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.InterfaceDeclaration;

	/// <summary>
	/// The declared interface name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The generic parameter names declared by the interface.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// The required method signatures declared by the interface.
	/// </summary>
	public IReadOnlyList<InterfaceMethodDeclarationSyntax> Members { get; } = members;

	/// <summary>
	/// Optional `: Parent, Other` base clauses naming other contracts this interface
	/// aggregates (interfaces and/or protocols). A conforming type must provide
	/// every member of the transitive closure.
	/// </summary>
	public IReadOnlyList<string> Bases { get; } = bases ?? [];

	/// <summary>
	/// Optional `for ...` requires-clause naming the contract a conforming type
	/// must itself satisfy (e.g. `interface IButton for IWidget&lt;Self&gt;`).
	/// Null when the clause is absent.
	/// </summary>
	public string? Constraint { get; } = constraint;

	/// <summary>
	/// Attributes applied to the interface declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Returns the interface members as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Members;
	}
}

/// <summary>
/// A required method signature within an interface. It carries no body; a
/// conforming extension must provide a matching implementation.
/// </summary>
public sealed class InterfaceMethodDeclarationSyntax(
	TextSpan span,
	string returnType,
	string name,
	IReadOnlyList<ParameterSyntax> parameters) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an interface method signature.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.InterfaceMember;

	/// <summary>
	/// The declared return type as written in source.
	/// </summary>
	public string ReturnType { get; } = returnType;

	/// <summary>
	/// The declared method name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The method parameters in declaration order.
	/// </summary>
	public IReadOnlyList<ParameterSyntax> Parameters { get; } = parameters;

	/// <summary>
	/// Returns the interface method parameters as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Parameters;
	}
}
