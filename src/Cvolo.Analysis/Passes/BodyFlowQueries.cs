using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Immutable call-argument effects consumed by definite assignment. The plan
/// does not claim that a mutable reference initializes its referent, and it
/// does not retain callable symbols or expression nodes.
/// </summary>
internal sealed class CallFlowPlan : IEquatable<CallFlowPlan>
{
	private readonly IReadOnlyList<bool> _mutableReferences;

	internal CallFlowPlan(IReadOnlyList<bool> mutableReferences)
	{
		_mutableReferences = Array.AsReadOnly(mutableReferences.ToArray());
	}

	internal bool IsMutableReference(int index)
	{
		return index >= 0 && index < _mutableReferences.Count && _mutableReferences[index];
	}

	public bool Equals(CallFlowPlan? other)
	{
		return other is not null && _mutableReferences.SequenceEqual(other._mutableReferences);
	}

	public override bool Equals(object? obj)
	{
		return obj is CallFlowPlan other && Equals(other);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		foreach (var reference in _mutableReferences)
			hash.Add(reference);

		return hash.ToHashCode();
	}
}

/// <summary>
/// Projects the currently bound call surface of a body into immutable flow
/// inputs. The local solver still owns control-flow joins and storage paths.
/// Plans are reusable when the complete relevant effect evidence agrees;
/// association with call syntax is recreated in the consumer's universe.
/// </summary>
internal static class BodyFlowQueries
{
	private static readonly QueryDefinition<CallKey, CallFlowPlan> CallEffects = new("body.flow.call-effects", EvaluateCall, revisionIndependent: true);
	private static readonly QueryDefinition<BodyKey, IReadOnlyList<CallFlowPlan>> BodyEffects = new("body.flow.call-plans", EvaluateBody, revisionIndependent: true);

	/// <summary>
	/// Capture after validation, when parameter types and materialized defaults
	/// have reached their current binding-stage values. Traverse in syntax order.
	/// Shared syntax nodes appear once; references are kept only in the adapter.
	/// </summary>
	internal static IReadOnlyDictionary<CallExpressionSyntax, CallFlowPlan> Prepare(BindingContext context, SyntaxNode body)
	{
		var calls = new List<CallExpressionSyntax>();
		var visited = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<SyntaxNode>();
		pending.Push(body);
		while (pending.TryPop(out var node))
		{
			// Recovery syntax may expose a missing child. It has no binding.
			if (node is null || !visited.Add(node))
				continue;

			if (context.GetExecutableCatchStatements(node) is { } operations)
			{
				foreach (var operation in operations.Reverse())
					pending.Push(operation);

				continue;
			}

			if (node is TryStatementSyntax attempt && context.GetExecutableTry(attempt) is { } lowered)
			{
				pending.Push(lowered);
				continue;
			}

			if (node is CallExpressionSyntax call)
				calls.Add(call);

			foreach (var child in node.GetChildren().Reverse())
				pending.Push(child);
		}

		var key = new BodyKey(calls.Select(call => Capture(context, call)));
		var plans = context.SemanticQueries.Get(BodyEffects, key);
		var current = new Dictionary<CallExpressionSyntax, CallFlowPlan>(ReferenceEqualityComparer.Instance);
		for (var index = 0; index < calls.Count; index++)
			current.Add(calls[index], plans[index]);

		return current;
	}

	internal static CallFlowPlan GetCallPlan(BindingContext context, CallExpressionSyntax call)
	{
		return context.SemanticQueries.Get(CallEffects, Capture(context, call));
	}

	internal static CallKey Capture(BindingContext context, CallExpressionSyntax call)
	{
		// Flow consumes written argument positions, not the ABI receiver slot.
		// Delegate invocations have their own resolved signature and never
		// include a synthetic thunk-context parameter in the source arguments.
		if (context.GetCallSelection(call) is { } selected)
		{
			var effects = selected.Signature.Parameters.Select(parameter => new ParameterEffect(
				parameter.PassingMode == HirPassingMode.MutableReference, parameter.Default));
			return new CallKey(selected.Signature.DisplayName, selected.WrittenArgumentCount, selected.Arguments.Length, effects, selected.IsDelegate);
		}

		if (context.ResolvedCalls.TryGetValue(call, out var callable))
		{
			var parameters = callable.IsAssociated ? callable.Parameters : callable.DeclaredParameters;
			return CreateCallKey(context, callable.Name, call, parameters, isDelegate: false);
		}

		if (context.ResolvedDelegateCalls.TryGetValue(call, out var delegateType))
			return CreateCallKey(context, delegateType.Name, call, delegateType.Parameters, isDelegate: true);

		return CreateCallKey(context, null, call, [], isDelegate: false);
	}

	private static CallKey CreateCallKey(BindingContext context, string? target, CallExpressionSyntax call, IReadOnlyList<ParameterSymbol> parameters, bool isDelegate)
	{
		var effects = parameters.Select(parameter => new ParameterEffect(
			parameter.Type is PointerTypeSymbol { IsMutable: true }, parameter.DefaultArgument));
		return new CallKey(target, call.WrittenArgumentCount, context.GetEffectiveCallArguments(call).Count, effects, isDelegate);
	}

	private static CallFlowPlan EvaluateCall(QueryContext query, CallKey key)
	{
		var effects = new bool[key.ArgumentCount];
		for (var index = 0; index < effects.Length && index < key.Parameters.Count; index++)
		{
			query.CheckCancellation();
			effects[index] = key.Parameters[index].MutableReference;
		}

		return new CallFlowPlan(effects);
	}

	/// <summary>
	/// Supplies the same body-wide effects to a closed flow query as to the
	/// ordinary binder-local adapter, with actual graph dependencies.
	/// </summary>
	internal static IReadOnlyList<CallFlowPlan> RequirePlans(QueryContext query, BodyKey key)
	{
		return query.Require(BodyEffects, key);
	}

	private static IReadOnlyList<CallFlowPlan> EvaluateBody(QueryContext query, BodyKey key)
	{
		var plans = new List<CallFlowPlan>();
		foreach (var call in key.Calls)
			plans.Add(query.Require(CallEffects, call));

		return plans.AsReadOnly();
	}

	internal sealed record ParameterEffect(bool MutableReference, BoundDefaultArgument? Default);

	internal sealed class CallKey(string? target, int written, int argumentCount, IEnumerable<ParameterEffect> parameters, bool isDelegate = false) : IEquatable<CallKey>
	{
		private string? Target { get; } = target;
		private int Written { get; } = written;
		private bool IsDelegate { get; } = isDelegate;
		public int ArgumentCount { get; } = argumentCount;
		public IReadOnlyList<ParameterEffect> Parameters { get; } = Array.AsReadOnly(parameters.ToArray());

		public bool Equals(CallKey? other)
		{
			return other is not null && Target == other.Target && Written == other.Written && IsDelegate == other.IsDelegate
				&& ArgumentCount == other.ArgumentCount && Parameters.SequenceEqual(other.Parameters);
		}

		public override bool Equals(object? obj)
		{
			return obj is CallKey other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(Target, StringComparer.Ordinal);
			hash.Add(Written);
			hash.Add(IsDelegate);
			hash.Add(ArgumentCount);
			foreach (var parameter in Parameters)
				hash.Add(parameter);

			return hash.ToHashCode();
		}
	}

	internal sealed class BodyKey(IEnumerable<CallKey> calls) : IEquatable<BodyKey>
	{
		public IReadOnlyList<CallKey> Calls { get; } = Array.AsReadOnly(calls.ToArray());

		public bool Equals(BodyKey? other)
		{
			return other is not null && Calls.SequenceEqual(other.Calls);
		}

		public override bool Equals(object? obj)
		{
			return obj is BodyKey other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var call in Calls)
				hash.Add(call);

			return hash.ToHashCode();
		}
	}
}
