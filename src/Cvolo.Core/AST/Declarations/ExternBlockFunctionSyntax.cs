using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A single function declaration inside an extern block.
/// Carries its own attribute list (e.g. [ImportName("nativeName")]).
/// </summary>
public sealed class ExternBlockFunctionSyntax(
	TextSpan span,
	string returnType,
	string name,
	IReadOnlyList<ParameterSyntax> parameters,
	bool isVariadic,
	IReadOnlyList<AttributeSyntax> attributes,
	Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an extern block function declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ExternBlockFunction;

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
	/// Attributes applied to the extern function declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes;

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// The visibility explicitly written in source, or null when implied.
	/// </summary>
	public Visibility? SyntacticVisibility { get; } = visibility;

	/// <summary>
	/// Returns the parameters and attributes as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Parameters
			.Cast<SyntaxNode>()
			.Concat(Attributes);
	}
}
