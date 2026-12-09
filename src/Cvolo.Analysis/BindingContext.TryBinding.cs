using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Syntax.Rewriters;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<TryStatementSyntax, HirTryPlan> _boundTryPlans = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<TryStatementSyntax, SelectedTryExecution> _executableTries = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<IsPatternExpressionSyntax> _executableResultGuards = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Enables the private execution projection for source try statements left
	/// by the prebinding rewriter. Tooling retains the original source view.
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
			if (_executableTries.Remove(statement, out var previous))
				_executableResultGuards.ExceptWith(previous.ResultGuards.Keys);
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

	internal void PublishExecutableTry(TryStatementSyntax statement, SelectedTryExecution lowered)
	{
		_executableTries[statement] = lowered;
		_executableResultGuards.UnionWith(lowered.ResultGuards.Keys);
	}

	internal SelectedTryExecution? GetExecutableTryPlan(TryStatementSyntax statement)
	{
		return _executableTries.GetValueOrDefault(statement);
	}

	internal bool IsExecutableResultGuard(IsPatternExpressionSyntax guard)
	{
		return _executableResultGuards.Contains(guard);
	}

	/// <summary>
	/// Supplies a bound execution replacement to the postbinding rewriter.
	/// A missing projection is never a reason to run an overload predictor.
	/// </summary>
	public BlockStatementSyntax? GetExecutableTry(TryStatementSyntax statement)
	{
		return _executableTries.GetValueOrDefault(statement)?.Body;
	}

	/// <summary>
	/// Projects the admitted direct try statements without rebuilding any
	/// expression or declaration. Flow, safety and ownership inspect exactly
	/// the same bound nodes as executable emission.
	/// </summary>
	internal BlockStatementSyntax GetExecutableBody(BlockStatementSyntax body)
	{
		if (!body.Statements.OfType<TryStatementSyntax>().Any(statement => _executableTries.ContainsKey(statement)))
			return body;

		return new BlockStatementSyntax(body.Span, body.Statements.Select(statement =>
			statement is TryStatementSyntax attempt && GetExecutableTry(attempt) is { } lowered ? lowered : statement).ToArray());
	}

}
