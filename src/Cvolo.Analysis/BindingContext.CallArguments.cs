using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	/// <summary>
	/// The declaration-bound omitted values and their compatibility expressions
	/// belong to this binding revision, never to the parser-published call.
	/// The latter are required only until the executable consumers use HIR.
	/// </summary>
	private sealed record EffectiveCallArguments(ImmutableArray<BoundDefaultArgument> Defaults, ImmutableArray<ExpressionSyntax> Arguments);

	private readonly Dictionary<CallExpressionSyntax, EffectiveCallArguments> _effectiveCallArguments = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Publishes the already selected callable together with exactly the defaults
	/// materialized by validation or by its checked query replay. Rebinding replaces
	/// the occurrence's plan instead of appending operands to source syntax.
	/// </summary>
	internal void PublishSelectedCall(CallExpressionSyntax call, FunctionSymbol target, IReadOnlyList<BoundDefaultArgument> defaults, IReadOnlyList<ExpressionSyntax> expressions)
	{
		if (defaults.Count != expressions.Count)
			throw new ArgumentException("Every omitted value must have a matching compatibility expression.", nameof(expressions));

		if (defaults.Count == 0)
		{
			_effectiveCallArguments.Remove(call);
		}
		else
		{
			_effectiveCallArguments[call] = new EffectiveCallArguments([.. defaults], [.. call.Arguments.Take(call.WrittenArgumentCount), .. expressions]);
		}

		ResolvedCalls[call] = target;
	}

	/// <summary>
	/// Returns the full ordered argument list selected during binding. Source
	/// arguments remain unchanged; delegate calls and legacy synthesized calls
	/// without omitted arguments already have their full operand list.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax> GetEffectiveCallArguments(CallExpressionSyntax call)
	{
		if (_effectiveCallArguments.TryGetValue(call, out var bound))
			return bound.Arguments;

		return call.Arguments;
	}

	internal IReadOnlyList<BoundDefaultArgument> GetSelectedCallDefaults(CallExpressionSyntax call)
	{
		if (_effectiveCallArguments.TryGetValue(call, out var bound))
			return bound.Defaults;

		return [];
	}
}
