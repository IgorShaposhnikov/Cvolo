using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<TryStatementSyntax, HirTryPlan> _boundTryPlans = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Publishes only the completed semantic plan of this source occurrence.
	/// No result plan survives a failed validation of the same occurrence.
	/// </summary>
	internal void PublishTryPlan(TryStatementSyntax statement, HirTryPlan? plan)
	{
		if (plan is null)
		{
			_boundTryPlans.Remove(statement);
		}
		else
		{
			_boundTryPlans[statement] = plan;
		}
	}

	internal HirTryPlan? GetTryPlan(TryStatementSyntax statement)
	{
		return _boundTryPlans.GetValueOrDefault(statement);
	}
}
