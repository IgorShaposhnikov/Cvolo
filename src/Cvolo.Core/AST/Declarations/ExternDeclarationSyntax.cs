using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A standalone extern function declaration without an enclosing extern block.
/// </summary>
public sealed class ExternDeclarationSyntax(
	TextSpan span,
	string returnType,
	string name,
	IReadOnlyList<ParameterSyntax> parameters,
	bool isVariadic,
	Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a standalone extern declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ExternDeclaration;

	/// <summary>
	/// The declared return type as written in source.
	/// </summary>
	public string ReturnType { get; } = returnType;

	/// <summary>
	/// The declared native function name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The function parameters in declaration order.
	/// </summary>
	public IReadOnlyList<ParameterSyntax> Parameters { get; } = parameters;

	/// <summary>
	/// True when the declaration accepts trailing variadic arguments.
	/// </summary>
	public bool IsVariadic { get; } = isVariadic;

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Returns the extern parameters as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Parameters;
	}
}
