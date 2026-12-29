using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A foreach iteration statement with its binding kind, collection, and loop body.
/// </summary>
public sealed class ForEachStatementSyntax(
	TextSpan span,
	ForEachVariableKind bindingKind,
	string? explicitItemType,
	string itemName,
	ExpressionSyntax collection,
	BlockStatementSyntax body,
	string? label = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a foreach statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ForEachStatement;

	/// <summary>
	/// The binding kind of the iteration variable.
	/// </summary>
	public ForEachVariableKind BindingKind { get; } = bindingKind;

	/// <summary>
	/// The explicit item type written in source, or null when inferred.
	/// </summary>
	public string? ExplicitItemType { get; } = explicitItemType;

	/// <summary>
	/// The declared iteration variable name.
	/// </summary>
	public string ItemName { get; } = itemName;

	/// <summary>
	/// The collection expression being enumerated.
	/// </summary>
	public ExpressionSyntax Collection { get; } = collection;

	/// <summary>
	/// The executable loop body.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// The optional loop label.
	/// </summary>
	public string? Label { get; } = label;

	/// <summary>
	/// The value-level item type (the element type for arrays/slices; the
	/// unwrapped <c>T</c> of <c>Current</c> for enumerators).
	/// </summary>
	public string? ItemTypeName { get; set; }

	/// <summary>
	/// For static arrays: the compile-time element count (constant of the array
	/// type). <c>null</c> for slices/heap arrays (length read via <c>collection.Length</c>)
	/// and enumerator-based loops.
	/// </summary>
	public int? ArraySize { get; set; }

	/// <summary>
	/// The declared item binding type as a string. For reference bindings this is
	/// <c>refvar T</c>/<c>ref T</c>; for value bindings it equals <see cref="ItemTypeName"/>.
	/// </summary>
	public string? ItemBindingTypeName { get; set; }

	/// <summary>
	/// True when the loop variable is a reference binding (pointer slot) rather
	/// than a detached value copy.
	/// </summary>
	public bool IsReferenceBinding { get; set; }

	/// <summary>
	/// True when 'Current' returns a reference (<c>ref T</c> or <c>refvar T</c>)
	/// rather than a value; false for arrays/slices and by-value enumerators.
	/// </summary>
	public bool CurrentReturnsReference { get; set; }

	/// <summary>
	/// The resolved enumerator acquisition function name.
	/// </summary>
	public string? GetEnumeratorFunctionName { get; set; }

	/// <summary>
	/// The resolved enumerator advance function name.
	/// </summary>
	public string? MoveNextFunctionName { get; set; }

	/// <summary>
	/// The resolved current-element accessor function name.
	/// </summary>
	public string? CurrentFunctionName { get; set; }

	/// <summary>
	/// The resolved enumerator type name.
	/// </summary>
	public string? EnumeratorTypeName { get; set; }

	/// <summary>
	/// Exact bound occurrence retained when post-binding lowering
	/// rebuilds a structural iteration container.
	/// </summary>
	public ForEachStatementSyntax? ExecutionOrigin { get; init; }

	/// <summary>
	/// Returns the collection and loop body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Collection;
		yield return Body;
	}
}
