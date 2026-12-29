using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// An extern block: [LibraryImport("lib")] extern "C" { ... }
/// Groups multiple extern function declarations under a shared library and calling convention.
/// </summary>
public sealed class ExternBlockSyntax(
	TextSpan span,
	IReadOnlyList<AttributeSyntax> attributes,
	string? callingConvention,
	IReadOnlyList<ExternBlockFunctionSyntax> functions,
	Visibility? visibility = null,
	IReadOnlyList<GlobalVariableDeclarationSyntax>? globals = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an extern block declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ExternBlock;

	/// <summary>
	/// Attributes applied to the extern block.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes;

	/// <summary>
	/// The native calling convention shared by the extern functions.
	/// </summary>
	public string? CallingConvention { get; } = callingConvention;

	/// <summary>
	/// The extern function declarations contained in this block.
	/// </summary>
	public IReadOnlyList<ExternBlockFunctionSyntax> Functions { get; } = functions;

	/// <summary>
	/// Imported foreign globals declared inside the block ('global var T N;' / 'global T N;').
	/// They reference external mutable data and are read-only at the source level.
	/// </summary>
	public IReadOnlyList<GlobalVariableDeclarationSyntax> Globals { get; } = globals ?? [];

	/// <summary>
	/// The effective visibility inherited by the extern members.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Returns the extern functions, foreign globals, and attributes as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Functions
			.Cast<SyntaxNode>()
			.Concat(Globals.Cast<SyntaxNode>())
			.Concat(Attributes.Cast<SyntaxNode>());
	}
}
