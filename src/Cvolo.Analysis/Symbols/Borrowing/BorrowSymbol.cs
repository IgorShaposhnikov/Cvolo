using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Symbols.Borrowing;

/// <summary>
/// Records a borrow relationship between a borrower and a borrowed storage location.
/// </summary>
public sealed class BorrowSymbol(string borrowerName, string borrowedName, bool isMutable, TextSpan span)
{
	/// <summary>
	/// Name of the binding that holds the borrow.
	/// </summary>
	public string BorrowerName { get; } = borrowerName;

	/// <summary>
	/// Name of the borrowed storage binding.
	/// </summary>
	public string BorrowedName { get; } = borrowedName;

	/// <summary>
	/// True when the borrow grants mutable access.
	/// </summary>
	public bool IsMutable { get; } = isMutable;

	/// <summary>
	/// Source span of the borrow declaration.
	/// </summary>
	public TextSpan Span { get; } = span;
}
