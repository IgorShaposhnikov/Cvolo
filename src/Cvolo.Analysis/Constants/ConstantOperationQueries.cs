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
	internal static ConstantResult EvaluateUnary(
		BoundConstantUnaryOperation operation,
		ConstantResult operand,
		BindingContext? context,
		CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		if (context is null)
			return ConstantOperationEvaluator.EvaluateUnary(operation, operand, null);

		var key = new UnaryKey(operation, ScalarOperand.From(operand), context.Target);

		return context.SemanticQueries.Get(_unary, key, cancellation);
	}

	/// <summary>
	/// Final binary descriptors may be retained in their owning snapshot.
	/// A provisional descriptor has not completed ordinary binding, so it
	/// is executed directly instead of retaining a speculative syntax node.
	/// </summary>
	internal static ConstantResult EvaluateBinary(
		ResolvedBinaryExpression operation,
		ConstantResult left,
		ConstantResult right,
		BindingContext? context,
		CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();

		if (context is null)
			return ConstantOperationEvaluator.EvaluateBinary(operation, left, right, null);

		if (!HasPublishedDescriptor(context, operation))
			return ConstantOperationEvaluator.EvaluateBinary(operation, left, right, context.Target);

		var key = new BinaryKey(operation, ScalarOperand.From(left), ScalarOperand.From(right), context.Target);

		return context.SemanticQueries.Get(_binary, key, cancellation);
	}

	/// <summary>
	/// Verifies that the descriptor is the one currently published by the
	/// binding context rather than an equal provisional copy.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the context retains the exact descriptor.
	/// </returns>
	private static bool HasPublishedDescriptor(BindingContext context, ResolvedBinaryExpression operation)
	{
		if (!context.Facts.BinaryExpressions.TryGetValue(operation.Syntax, out var published))
			return false;

		return ReferenceEquals(operation, published);
	}

	/// <summary>
	/// Snapshot-local keys never authorize ancestor reuse of a syntax-bound
	/// descriptor or a TypeSymbol from a previous binding context.
	/// </summary>
	private static readonly QueryDefinition<UnaryKey, ConstantResult> _unary = new("constant.operation.unary", EvaluateUnaryQuery);

	/// <summary>
	/// Snapshot-local binary keys match the descriptor payload and target
	/// without letting ancestor snapshots reuse provisional results.
	/// </summary>
	private static readonly QueryDefinition<BinaryKey, ConstantResult> _binary = new("constant.operation.binary", EvaluateBinaryQuery);

	/// <summary>
	/// Evaluates a cached unary operation from its structural key and records
	/// its semantic query status.
	/// </summary>
	private static ConstantResult EvaluateUnaryQuery(QueryContext query, UnaryKey key)
	{
		var result = ConstantOperationEvaluator.EvaluateUnary(key.Operation, key.Operand.ToResult(), key.Target);
		SetStatus(query, result);

		return result;
	}

	/// <summary>
	/// Evaluates a cached binary operation from its structural key and records
	/// its semantic query status.
	/// </summary>
	private static ConstantResult EvaluateBinaryQuery(QueryContext query, BinaryKey key)
	{
		var result = ConstantOperationEvaluator.EvaluateBinary(
			key.Operation,
			key.Left.ToResult(),
			key.Right.ToResult(),
			key.Target);

		SetStatus(query, result);

		return result;
	}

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
			_ => QueryResultStatus.Success,
		};

		query.SetStatus(status);
	}

	/// <summary>
	/// Identifies a snapshot-local unary operation request by descriptor,
	/// scalar operand and target.
	/// </summary>
	private sealed record UnaryKey(
		BoundConstantUnaryOperation Operation,
		ScalarOperand Operand,
		TargetContext Target);

	/// <summary>
	/// Identifies a snapshot-local binary operation request by descriptor,
	/// scalar operands and target.
	/// </summary>
	private sealed record BinaryKey(
		ResolvedBinaryExpression Operation,
		ScalarOperand Left,
		ScalarOperand Right,
		TargetContext Target);

	/// <summary>
	/// Structural scalar key uses the actual value structs, including floating
	/// bits and integer width; equality is independent of union boxing.
	/// </summary>
	private readonly record struct ScalarOperand(IntegerConstant? Integer, FloatingConstant? Floating, BooleanConstant? Boolean)
	{
		/// <summary>
		/// Captures a concrete scalar constant result as a structural query
		/// operand.
		/// </summary>
		internal static ScalarOperand From(ConstantResult result)
		{
			return result switch
			{
				IntegerConstant integer => new ScalarOperand(integer, null, null),
				FloatingConstant floating => new ScalarOperand(null, floating, null),
				BooleanConstant boolean => new ScalarOperand(null, null, boolean),
				_ => throw new InvalidOperationException("Expected a concrete scalar operation operand."),
			};
		}

		/// <summary>
		/// Reconstructs the concrete scalar constant result stored by this
		/// operand.
		/// </summary>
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
