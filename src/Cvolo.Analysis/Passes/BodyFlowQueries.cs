using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Immutable call-argument effects consumed by definite assignment. The plan
/// does not claim that a mutable reference initializes its referent, and it
/// does not retain callable symbols or expression nodes.
/// </summary>
internal sealed class CallFlowPlan : IEquatable<CallFlowPlan>
{
	private readonly IReadOnlyList<bool> _mutableReferences;

	/// <summary>
	/// Captures the immutable per-argument mutable-reference flags for one call
	/// surface.
	/// </summary>
	internal CallFlowPlan(IReadOnlyList<bool> mutableReferences)
	{
		_mutableReferences = Array.AsReadOnly(mutableReferences.ToArray());
	}

	/// <summary>
	/// Reports whether the call argument at the given position is passed by a
	/// mutable reference. Negative and out-of-range positions are non-mutable.
	/// </summary>
	internal bool IsMutableReference(int index)
	{
		if (index < 0)
			return false;

		if (index >= _mutableReferences.Count)
			return false;

		return _mutableReferences[index];
	}

	/// <summary>
	/// Compares the captured mutable-reference flags position by position.
	/// </summary>
	public bool Equals(CallFlowPlan? other)
	{
		if (other is null)
			return false;

		return _mutableReferences.SequenceEqual(other._mutableReferences);
	}

	/// <summary>
	/// Compares this flow plan with another object when it is also a call flow
	/// plan.
	/// </summary>
	public override bool Equals(object? obj)
	{
		if (obj is not CallFlowPlan other)
			return false;

		return Equals(other);
	}

	/// <summary>
	/// Combines the mutable-reference flags into a hash code consistent with
	/// plan equality.
	/// </summary>
	public override int GetHashCode()
	{
		var hash = new HashCode();

		foreach (var reference in _mutableReferences)
		{
			hash.Add(reference);
		}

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
	private static readonly QueryDefinition<CallKey, CallFlowPlan> _callEffects =
		new("body.flow.call-effects", EvaluateCall, revisionIndependent: true);

	private static readonly QueryDefinition<BodyKey, IReadOnlyList<CallFlowPlan>> _bodyEffects =
		new("body.flow.call-plans", EvaluateBody, revisionIndependent: true);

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
			if (node is null)
				continue;

			var isNewNode = visited.Add(node);
			if (!isNewNode)
				continue;

			if (node is CallExpressionSyntax call)
			{
				calls.Add(call);
			}

			foreach (var child in node.GetChildren().Reverse())
			{
				pending.Push(child);
			}
		}

		var key = new BodyKey(calls.Select(captureCall => Capture(context, captureCall)));
		var plans = context.SemanticQueries.Get(_bodyEffects, key);
		var current = new Dictionary<CallExpressionSyntax, CallFlowPlan>(ReferenceEqualityComparer.Instance);

		for (var index = 0; index < calls.Count; index++)
		{
			current.Add(calls[index], plans[index]);
		}

		return current;
	}

	/// <summary>
	/// Returns the captured call-argument effects for one call node, reusing
	/// the cached query result when the written call surface agrees.
	/// </summary>
	internal static CallFlowPlan GetCallPlan(BindingContext context, CallExpressionSyntax call)
	{
		return context.SemanticQueries.Get(_callEffects, Capture(context, call));
	}

	/// <summary>
	/// Captures the written argument positions, parameter mutability, and
	/// materialized defaults that determine the call's flow effect.
	/// </summary>
	internal static CallKey Capture(BindingContext context, CallExpressionSyntax call)
	{
		// Flow consumes written argument positions, not the ABI receiver slot.
		// Delegate invocations have their own resolved signature and never
		// include a synthetic thunk-context parameter in the source arguments.
		if (context.GetCallSelection(call) is { } selected)
		{
			var effects = selected.Signature.Parameters.Select(
				parameter => new ParameterEffect(
					parameter.PassingMode == HirPassingMode.MutableReference,
					parameter.Default));

			return new CallKey(
				selected.Signature.DisplayName,
				selected.WrittenArgumentCount,
				selected.Arguments.Length,
				effects,
				selected.IsDelegate);
		}

		if (context.Facts.Calls.TryGetValue(call, out var callable))
		{
			var parameters = callable.IsAssociated ? callable.Parameters : callable.DeclaredParameters;

			return CreateCallKey(context, callable.Name, call, parameters, isDelegate: false);
		}

		if (context.Facts.DelegateCalls.TryGetValue(call, out var delegateType))
			return CreateCallKey(context, delegateType.Name, call, delegateType.Parameters, isDelegate: true);

		return CreateCallKey(context, null, call, [], isDelegate: false);
	}

	/// <summary>
	/// Builds a call key from a declared callable or delegate signature when no
	/// selected call surface is available.
	/// </summary>
	private static CallKey CreateCallKey(
		BindingContext context,
		string? target,
		CallExpressionSyntax call,
		IReadOnlyList<ParameterSymbol> parameters,
		bool isDelegate)
	{
		var effects = parameters.Select(
			parameter => new ParameterEffect(
				parameter.Type is PointerTypeSymbol { IsMutable: true },
				parameter.DefaultArgument));

		return new CallKey(
			target,
			call.WrittenArgumentCount,
			context.GetEffectiveCallArguments(call).Count,
			effects,
			isDelegate);
	}

	/// <summary>
	/// Evaluates the argument mutability vector from the captured call key in
	/// written argument order, stopping at the shorter of arguments and parameters.
	/// </summary>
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
		return query.Require(_bodyEffects, key);
	}

	/// <summary>
	/// Evaluates all call plans of a body in captured call order so the body
	/// query records each call query as a dependency.
	/// </summary>
	private static IReadOnlyList<CallFlowPlan> EvaluateBody(QueryContext query, BodyKey key)
	{
		var plans = new List<CallFlowPlan>();

		foreach (var call in key.Calls)
		{
			plans.Add(query.Require(_callEffects, call));
		}

		return plans.AsReadOnly();
	}

	/// <summary>
	/// Captures the mutability and materialized default facts of one callable
	/// parameter used in the reusable call-effect key.
	/// </summary>
	internal sealed record ParameterEffect(bool MutableReference, BoundDefaultArgument? Default);

	/// <summary>
	/// Captures the immutable call surface that determines one call's flow effects
	/// without retaining syntax nodes or callable symbols.
	/// </summary>
	internal sealed class CallKey(string? target, int written, int argumentCount, IEnumerable<ParameterEffect> parameters, bool isDelegate = false) : IEquatable<CallKey>
	{
		private string? Target { get; } = target;

		private int Written { get; } = written;

		private bool IsDelegate { get; } = isDelegate;

		public int ArgumentCount { get; } = argumentCount;

		public IReadOnlyList<ParameterEffect> Parameters { get; } = Array.AsReadOnly(parameters.ToArray());

		/// <summary>
		/// Compares the target, written argument count, delegate flag, effective
		/// argument count, and parameter effects for exact equality.
		/// </summary>
		public bool Equals(CallKey? other)
		{
			if (other is null)
				return false;

			if (Target != other.Target)
				return false;

			if (Written != other.Written)
				return false;

			if (IsDelegate != other.IsDelegate)
				return false;

			if (ArgumentCount != other.ArgumentCount)
				return false;

			return Parameters.SequenceEqual(other.Parameters);
		}

		/// <summary>
		/// Compares this call key with another object when it is also a call key.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not CallKey other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Combines all call-key fields into a hash code consistent with equality.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(Target, StringComparer.Ordinal);
			hash.Add(Written);
			hash.Add(IsDelegate);
			hash.Add(ArgumentCount);

			foreach (var parameter in Parameters)
			{
				hash.Add(parameter);
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Captures the ordered call keys of one body so its call plans can be reused
	/// whenever the complete call surface agrees.
	/// </summary>
	internal sealed class BodyKey(IEnumerable<CallKey> calls) : IEquatable<BodyKey>
	{
		public IReadOnlyList<CallKey> Calls { get; } = Array.AsReadOnly(calls.ToArray());

		/// <summary>
		/// Compares the captured call sequences position by position.
		/// </summary>
		public bool Equals(BodyKey? other)
		{
			if (other is null)
				return false;

			return Calls.SequenceEqual(other.Calls);
		}

		/// <summary>
		/// Compares this body key with another object when it is also a body key.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not BodyKey other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Combines all captured call keys into a hash code consistent with
		/// sequence equality.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();

			foreach (var call in Calls)
			{
				hash.Add(call);
			}

			return hash.ToHashCode();
		}
	}
}
