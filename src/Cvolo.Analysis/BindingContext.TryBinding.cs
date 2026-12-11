using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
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
	private readonly Dictionary<MemberAccessExpressionSyntax, string> _consumedResultPayloads = new(ReferenceEqualityComparer.Instance);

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
				RemoveExecutableTryFacts(previous);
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
		if (_executableTries.TryGetValue(statement, out var previous))
			RemoveExecutableTryFacts(previous);

		_executableTries[statement] = lowered;
		_executableResultGuards.UnionWith(lowered.ResultGuards.Keys);
		foreach (var (payload, owner) in lowered.ConsumedPayloads)
		{
			_consumedResultPayloads.Add(payload, owner);
		}
	}

	/// <summary>
	/// A replaced execution view cannot retain authority over generated
	/// guards or consuming reads from its previous binding.
	/// </summary>
	private void RemoveExecutableTryFacts(SelectedTryExecution previous)
	{
		_executableResultGuards.ExceptWith(previous.ResultGuards.Keys);
		foreach (var payload in previous.ConsumedPayloads.Keys)
		{
			_consumedResultPayloads.Remove(payload);
		}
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
		{
			_executableResultGuards.Remove(previous.Guard);
			if (previous.SuccessPayload is { } payload)
				_consumedResultPayloads.Remove(payload);

			if (previous.OwnedErrorBinding?.Initializer is MemberAccessExpressionSyntax previousErrorPayload)
				_consumedResultPayloads.Remove(previousErrorPayload);
		}

		if (plan is null || execution is null)
			return;

		_boundCatchExpressions.Add(catcher, plan);
		_executableCatchSeams.Add(statement, execution);
		_executableResultGuards.Add(execution.Guard);
		if (execution.SuccessPayload is { } success
			&& VariableSymbols.GetValueOrDefault(execution.Temporary)?.Type is UnionTypeSymbol result
			&& result.FindField("Ok") is { } ok && OwnershipTypeFacts.NeedsDestruction(ok.Type, this))
			_consumedResultPayloads.Add(success, execution.Temporary.Name);

		if (execution.OwnedErrorBinding?.Initializer is MemberAccessExpressionSyntax errorPayload)
			_consumedResultPayloads.Add(errorPayload, execution.Temporary.Name);
	}

	/// <summary>
	/// Returns the temporary whose active payload is transferred by this
	/// exact selected checked or catch read. Ordinary union member access is excluded.
	/// </summary>
	public string? GetConsumedResultPayloadOwner(MemberAccessExpressionSyntax expression)
	{
		return _consumedResultPayloads.GetValueOrDefault(expression);
	}

	/// <summary>
	/// Identifies only the generated Err exits of bound try regions.
	/// Compatibility emission must finish their lexical cleanup before
	/// entering catch dispatch.
	/// </summary>
	public bool IsSelectedResultErrorExit(BreakStatementSyntax statement)
	{
		return _executableTries.Values.Any(execution => execution.ErrorExits.Any(exit => ReferenceEquals(exit, statement)));
	}

	/// <summary>
	/// Identifies the exact selected Err guard whose unbound resource
	/// must be discharged before the fallback runs. Bound handlers retain
	/// their error value and ordinary pattern tests do not consume it.
	/// </summary>
	public string? GetUnboundCatchErrorOwner(IsPatternExpressionSyntax guard)
	{
		if (guard.BoundName is not null)
			return null;

		foreach (var execution in _executableCatchSeams.Values)
		{
			if (!ReferenceEquals(execution.Guard, guard))
				continue;

			if (execution.OwnedErrorBinding is null
				&& VariableSymbols.GetValueOrDefault(execution.Temporary)?.Type is UnionTypeSymbol result
				&& result.FindField("Err") is { } error && OwnershipTypeFacts.NeedsDestruction(error.Type, this))
				return execution.Temporary.Name;

			break;
		}

		return null;
	}

	/// <summary>
	/// Identifies the selected discard's unused success owner. A value
	/// destination consumes its payload instead, so must not be destroyed here.
	/// </summary>
	public string? GetDiscardedCatchSuccessOwner(IsPatternExpressionSyntax guard)
	{
		foreach (var execution in _executableCatchSeams.Values)
		{
			if (!ReferenceEquals(execution.Guard, guard) || execution.SuccessPayload is not null)
				continue;

			if (VariableSymbols.GetValueOrDefault(execution.Temporary)?.Type is UnionTypeSymbol result
				&& result.FindField("Ok") is { } success && OwnershipTypeFacts.NeedsDestruction(success.Type, this))
				return execution.Temporary.Name;

			break;
		}

		return null;
	}

	/// <summary>
	/// A selected catch destination or staging slot is storage only until
	/// one actual branch initializes it. It must not acquire an implicit
	/// live owner from the legacy bare-declaration convention.
	/// </summary>
	public bool IsSelectedCatchUninitializedSlot(VariableDeclarationSyntax declaration)
	{
		return declaration.Initializer is null && _executableCatchSeams.Values.Any(execution =>
			execution.Statements.Any(statement => ReferenceEquals(statement, declaration)));
	}

	/// <summary>
	/// Returns the exact validated dispatch for a written catch occurrence.
	/// The selected guard carries the error binding, and its body retains
	/// the already checked handler statements and boundary conversion.
	/// </summary>
	internal IfStatementSyntax? GetExecutableCatchDispatch(CatchExpressionSyntax catcher)
	{
		foreach (var (statement, execution) in _executableCatchSeams)
		{
			if (ReferenceEquals(TryCatchRewriter.GetCatchSeam(statement), catcher))
				return execution.Statements.OfType<IfStatementSyntax>().Single();
		}

		return null;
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
