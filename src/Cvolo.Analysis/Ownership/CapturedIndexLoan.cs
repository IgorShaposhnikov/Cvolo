using System.Collections.Immutable;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Binding-time evidence of a direct indexed loan. Conflicts identify
/// previous borrow occurrences, not re-evaluable index expressions or
/// physical addresses. Each prior occurrence must dominate the new loan.
/// </summary>
public sealed record CapturedIndexLoan(IndexExpressionSyntax Place, ExpressionSyntax Projection, ImmutableArray<BorrowExpressionSyntax> Conflicts)
{
	/// <summary>
	/// Distinct selected struct fields are disjoint even when the array
	/// indices are unknown. Equal prefixes may overlap, including the
	/// empty suffix representing the entire element.
	/// </summary>
	internal static bool AreFieldsDisjoint(ImmutableArray<int> left, ImmutableArray<int> right)
	{
		for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
		{
			if (left[index] != right[index])
				return true;
		}

		return false;
	}
}
