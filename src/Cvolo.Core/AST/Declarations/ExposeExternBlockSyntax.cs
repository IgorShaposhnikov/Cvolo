using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A native binary export block: expose extern "C" { ... }.
/// Groups functions under a shared binary calling convention; each function is a normal
/// Cvolo function that additionally receives a synthesized exported symbol alias.
/// </summary>
public sealed class ExposeExternBlockSyntax(
	TextSpan span,
	IReadOnlyList<AttributeSyntax> attributes,
	string? callingConvention,
	IReadOnlyList<FunctionDeclarationSyntax> functions,
	Visibility? visibility = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an expose extern block.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ExposeExternBlock;

	/// <summary>
	/// Attributes applied to the export block.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes;

	/// <summary>
	/// The binary calling convention shared by the exported functions.
	/// </summary>
	public string? CallingConvention { get; } = callingConvention;

	/// <summary>
	/// The exported function declarations in source order.
	/// </summary>
	public IReadOnlyList<FunctionDeclarationSyntax> Functions { get; } = functions;

	/// <summary>
	/// The effective visibility inherited by the exported functions.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Returns the exported functions and attributes as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Functions
			.Cast<SyntaxNode>()
			.Concat(Attributes.Cast<SyntaxNode>());
	}
}
