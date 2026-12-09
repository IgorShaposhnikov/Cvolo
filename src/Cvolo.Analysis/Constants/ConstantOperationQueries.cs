using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Publishes pure selected-operation results in the current semantic snapshot.
/// Only scalar payloads, target facts and the selected operation enter a request;
/// lexical lookup and consumer-specific admissibility remain outside it.
/// </summary>
internal static class ConstantOperationQueries
{
	/// <summary>
	/// Unary descriptors are value keys. A change in the selected cast type,
	/// operand bits or target cannot reuse the previous operation result.
	/// </summary>
	internal static ConstantResult EvaluateUnary(BoundConstantUnaryOperation operation, ConstantResult operand, BindingContext? context, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		if (context is null)
			return ConstantOperationEvaluator.EvaluateUnary(operation, operand, null);

		return context.SemanticQueries.Get(Unary, new UnaryKey(operation, ScalarOperand.From(operand), context.Target), cancellation);
	}

	/// <summary>
	/// Final binary descriptors may be retained in their owning snapshot.
	/// A provisional descriptor has not completed ordinary binding, so it
	/// is executed directly instead of retaining a speculative syntax node.
	/// </summary>
	internal static ConstantResult EvaluateBinary(ResolvedBinaryExpression operation, ConstantResult left, ConstantResult right, BindingContext? context, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		if (context is null)
			return ConstantOperationEvaluator.EvaluateBinary(operation, left, right, null);

		if (!context.ResolvedBinaryExpressions.TryGetValue(operation.Syntax, out var published) || !ReferenceEquals(operation, published))
			return ConstantOperationEvaluator.EvaluateBinary(operation, left, right, context.Target);

		return context.SemanticQueries.Get(Binary, new BinaryKey(operation, ScalarOperand.From(left), ScalarOperand.From(right), context.Target), cancellation);
	}

	/// <summary>
	/// Snapshot-local keys never authorize ancestor reuse of a syntax-bound
	/// descriptor or a TypeSymbol from a previous binding context.
	/// </summary>
	private static readonly QueryDefinition<UnaryKey, ConstantResult> Unary = new("constant.operation.unary", (query, key) =>
	{
		var result = ConstantOperationEvaluator.EvaluateUnary(key.Operation, key.Operand.ToResult(), key.Target);
		SetStatus(query, result);
		return result;
	});

	private static readonly QueryDefinition<BinaryKey, ConstantResult> Binary = new("constant.operation.binary", (query, key) =>
	{
		var result = ConstantOperationEvaluator.EvaluateBinary(key.Operation, key.Left.ToResult(), key.Right.ToResult(), key.Target);
		SetStatus(query, result);
		return result;
	});

	/// <summary>
	/// Semantic failures are retained as explicit results, not successful
	/// zero values. Cancellation and query exhaustion remain external.
	/// </summary>
	private static void SetStatus(QueryContext query, ConstantResult result)
	{
		var status = result switch
		{
			ConstantDependent => QueryResultStatus.Dependent,
			ConstantInvalid => QueryResultStatus.SemanticError,
			ConstantUnsupported or ConstantNotConstant or ConstantResourceLimit => QueryResultStatus.Unsupported,
			_ => QueryResultStatus.Success
		};

		query.SetStatus(status);
	}

	private sealed record UnaryKey(BoundConstantUnaryOperation Operation, ScalarOperand Operand, TargetContext Target);
	private sealed record BinaryKey(ResolvedBinaryExpression Operation, ScalarOperand Left, ScalarOperand Right, TargetContext Target);

	/// <summary>
	/// Structural scalar key uses the actual value structs, including floating
	/// bits and integer width; equality is independent of union boxing.
	/// </summary>
	private readonly record struct ScalarOperand(IntegerConstant? Integer, FloatingConstant? Floating, BooleanConstant? Boolean)
	{
		internal static ScalarOperand From(ConstantResult result)
		{
			return result switch
			{
				IntegerConstant integer => new ScalarOperand(integer, null, null),
				FloatingConstant floating => new ScalarOperand(null, floating, null),
				BooleanConstant boolean => new ScalarOperand(null, null, boolean),
				_ => throw new InvalidOperationException("Expected a concrete scalar operation operand.")
			};
		}

		internal ConstantResult ToResult()
		{
			if (Integer is { } integer)
				return integer;

			if (Floating is { } floating)
				return floating;

			if (Boolean is { } boolean)
				return boolean;

			throw new InvalidOperationException("Missing scalar operation operand.");
		}
	}
}
