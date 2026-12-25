using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

public sealed class VariableDeclarationSyntax(
	TextSpan span,
	bool isMutable,
	string? type,
	string name,
	ExpressionSyntax? initializer,
	bool isExplicitVal = false) : SyntaxNode(span)
{
	public override SyntaxKind Kind => SyntaxKind.VariableDeclaration;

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

	public string? Type { get; } = type;
	public string Name { get; } = name;
	public ExpressionSyntax? Initializer { get; } = initializer;

	/// <summary>
	/// Exact declaration identity shared by generated cleanup copies.
	/// This is source provenance, not a binding or ownership proof.
	/// </summary>
	public VariableDeclarationSyntax? CleanupOrigin { get; init; }

	public override IEnumerable<SyntaxNode> GetChildren()
	{
		if (Initializer is not null) yield return Initializer;
	}
}
