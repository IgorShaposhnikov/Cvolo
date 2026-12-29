using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A global variable declaration with its type, mutability, and optional initializer.
/// </summary>
public sealed class GlobalVariableDeclarationSyntax(
	TextSpan span,
	string type,
	string name,
	ExpressionSyntax? initializer,
	bool isMutable = false,
	Visibility? visibility = null,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	bool isForeign = false,
	string? callingConvention = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a global variable declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.GlobalVariableDeclaration;

	/// <summary>
	/// The declared variable type as written in source.
	/// </summary>
	public string Type { get; } = type;

	/// <summary>
	/// The declared global variable name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The optional initializer expression.
	/// </summary>
	public ExpressionSyntax? Initializer { get; } = initializer;

	/// <summary>
	/// True when the global is declared mutable.
	/// </summary>
	public bool IsMutable { get; } = isMutable;

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// Attributes applied to the global declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// True when this global references externally defined data (an imported foreign global),
	/// either from an extern block ('extern "C" { global var T N; }') or the standalone form
	/// ('extern "C" global var T N;'). Such globals are read-only at the source level but are
	/// NOT LLVM constants: they resolve to external mutable data symbols.
	/// </summary>
	public bool IsForeign { get; } = isForeign;

	/// <summary>
	/// The calling convention of the extern block or standalone declaration that owns a foreign
	/// global ("C" or "system"). Null for ordinary Cvolo globals.
	/// </summary>
	public string? CallingConvention { get; } = callingConvention;

	/// <summary>
	/// Returns the initializer expression when present.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		if (Initializer is not null)
		{
			yield return Initializer;
		}
	}
}
