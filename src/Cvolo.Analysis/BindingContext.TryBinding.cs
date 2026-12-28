using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<TryStatementSyntax, HirTryPlan> _boundTryPlans = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<CatchExpressionSyntax, HirCatchExpressionPlan> _boundCatchExpressions = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Retains the executable-preparation marker used by binding tests.
	/// Bound typed plans remain the only semantic authority.
	/// </summary>
	public bool EnableBoundTryExecution { get; set; }

	/// <summary>
	/// Publishes only the completed semantic plan of this source occurrence.
	/// No result plan survives a failed validation of the same occurrence.
	/// </summary>
	internal void PublishTryPlan(TryStatementSyntax statement, HirTryPlan? plan)
	{
		if (plan is null)
		{
			_boundTryPlans.Remove(statement);

			return;
		}

		_boundTryPlans[statement] = plan;
	}

	/// <summary>
	/// Returns the bound try plan for the exact statement occurrence, when
	/// publication succeeded.
	/// </summary>
	internal HirTryPlan? GetTryPlan(TryStatementSyntax statement)
	{
		return _boundTryPlans.GetValueOrDefault(statement);
	}

	/// <summary>
	/// Returns the already bound try plans in source order for presentation
	/// diagnostics and lowered inspection.
	/// </summary>
	internal IReadOnlyList<KeyValuePair<TryStatementSyntax, HirTryPlan>> GetBoundTryPlans()
	{
		return _boundTryPlans
			.OrderBy(pair => pair.Key.Span.Start)
			.ToArray();
	}

	/// <summary>
	/// Publishes the completed typed plan of one catch expression. No
	/// transient syntax projection or executable copy is retained.
	/// </summary>
	internal void PublishCatchExpression(SyntaxNode statement, CatchExpressionSyntax catcher, HirCatchExpressionPlan? plan)
	{
		_boundCatchExpressions.Remove(catcher);

		if (plan is not null)
		{
			_boundCatchExpressions.Add(catcher, plan);
		}
	}

	/// <summary>
	/// Returns the completed catch plan for the exact catcher occurrence, when
	/// publication succeeded.
	/// </summary>
	internal HirCatchExpressionPlan? GetCatchExpressionPlan(CatchExpressionSyntax catcher)
	{
		return _boundCatchExpressions.GetValueOrDefault(catcher);
	}

	/// <summary>
	/// Compatibility hook retained for source-analysis adapters. The
	/// production executable path consumes typed HIR directly, so no
	/// synthetic try block exists to return.
	/// </summary>
	public BlockStatementSyntax? GetExecutableTry(TryStatementSyntax statement)
	{
		return PresentTry(statement);
	}

	/// <summary>
	/// Compatibility hook retained for source-analysis adapters. Catch
	/// seams are bound directly and never synthesize replacement statements.
	/// </summary>
	public IReadOnlyList<SyntaxNode>? GetExecutableCatchStatements(SyntaxNode? statement)
	{
		return null;
	}

	/// <summary>
	/// Compatibility hook retained for source-analysis adapters. Typed MIR
	/// checked-error exits are not represented by synthetic break statements.
	/// </summary>
	public bool IsSelectedResultErrorExit(BreakStatementSyntax statement)
	{
		return _selectedResultErrorExits.Contains(statement);
	}
}
