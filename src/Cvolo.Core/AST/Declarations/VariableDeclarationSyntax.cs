using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A local or loop variable declaration with its mutability, type, and optional initializer.
/// </summary>
public sealed class VariableDeclarationSyntax(
	TextSpan span,
	bool isMutable,
	string? type,
	string name,
	ExpressionSyntax? initializer,
	bool isExplicitVal = false) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a variable declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.VariableDeclaration;

	/// <summary>
	/// True when the declaration binds a mutable variable.
	/// </summary>
	public bool IsMutable { get; } = isMutable;

	/// <summary>
	/// True for an explicit `val` qualifier; bare typed declarations retain legacy member-write behavior.
	/// </summary>
	public bool IsExplicitVal { get; } = isExplicitVal;

	/// <summary>
	/// True when the declaration used neither `var` nor `val`, so source presentation
	/// keeps the bare binding's original `val` spelling while the binding still carries
	/// the legacy writable-slot semantics.
	/// </summary>
	public bool IsBareTyped { get; init; }

	/// <summary>
	/// The explicit declared type, or null when the type is inferred.
	/// </summary>
	public string? Type { get; } = type;

	/// <summary>
	/// The declared variable name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The optional initializer expression.
	/// </summary>
	public ExpressionSyntax? Initializer { get; } = initializer;

	/// <summary>
	/// Exact declaration identity shared by generated cleanup copies.
	/// This is source provenance, not a binding or ownership proof.
	/// </summary>
	public VariableDeclarationSyntax? CleanupOrigin { get; init; }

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
