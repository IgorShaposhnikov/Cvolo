using System.Collections.Immutable;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Binding-time evidence of a direct indexed loan. Conflicts identify
/// previous borrow occurrences, not re-evaluable index expressions or
/// physical addresses. Each prior occurrence must dominate the new loan.
/// </summary>
public sealed record CapturedIndexLoan(IndexExpressionSyntax Place, ImmutableArray<BorrowExpressionSyntax> Conflicts);
