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
	private readonly Dictionary<SyntaxNode, SelectedCatchExecution> _executableCatchSeams = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<CatchExpressionSyntax, HirCatchExpressionPlan> _boundCatchExpressions = new(ReferenceEqualityComparer.Instance);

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
	/// Publishes a validated source catch and its exact execution operations
	/// together. The immutable fact does not retain the mutable syntax tree.
	/// </summary>
	internal void PublishCatchExpression(SyntaxNode statement, CatchExpressionSyntax catcher, HirCatchExpressionPlan? plan, SelectedCatchExecution? execution)
	{
		_boundCatchExpressions.Remove(catcher);
		if (_executableCatchSeams.Remove(statement, out var previous))
			_executableResultGuards.Remove(previous.Guard);

		if (plan is null || execution is null)
			return;

		_boundCatchExpressions.Add(catcher, plan);
		_executableCatchSeams.Add(statement, execution);
		_executableResultGuards.Add(execution.Guard);
	}

	internal HirCatchExpressionPlan? GetCatchExpressionPlan(CatchExpressionSyntax catcher)
	{
		return _boundCatchExpressions.GetValueOrDefault(catcher);
	}

	/// <summary>
	/// Supplies the selected operations in the original statement's scope.
	/// Declarations are spliced, not nested into a new lexical block.
	/// </summary>
	public IReadOnlyList<SyntaxNode>? GetExecutableCatchStatements(SyntaxNode? statement)
	{
		return statement is null ? null : _executableCatchSeams.GetValueOrDefault(statement)?.Statements;
	}

	/// <summary>
	/// Projects admitted try statements and catch seams without rebuilding any
	/// expression or declaration. Flow, safety and ownership inspect exactly
	/// the same bound nodes as executable emission.
	/// </summary>
	internal BlockStatementSyntax GetExecutableBody(BlockStatementSyntax body)
	{
		if (!body.Statements.Any(statement => GetExecutableCatchStatements(statement) is not null
			|| statement is TryStatementSyntax attempt && _executableTries.ContainsKey(attempt)))
			return body;

		return new BlockStatementSyntax(body.Span, body.Statements.SelectMany(statement => GetExecutableCatchStatements(statement)
			?? (statement is TryStatementSyntax attempt && GetExecutableTry(attempt) is { } lowered ? [lowered] : new[] { statement })).ToArray());
	}

}
