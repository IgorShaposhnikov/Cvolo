using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis;

/// <summary>
/// Captures the binding-selected environment in lexical capture order,
/// independent of the LLVM local table at a particular insertion point.
/// </summary>
public sealed class PreparedLambda
{
	private readonly LambdaBindingInfo _binding;
	private readonly ImmutableArray<LambdaCaptureSource> _sources;

	/// <summary>
	/// Captures the bound closure shape, capture sources, and parameter names
	/// used to materialize one lambda expression.
	/// </summary>
	internal PreparedLambda(LambdaExpressionSyntax syntax, LambdaBindingInfo binding)
	{
		_binding = binding;
		_sources = binding.CaptureSources.ToImmutableArray();
		Delegate = binding.Delegate;
		CaptureMode = binding.CaptureMode;
		BodyIsValueExpression = binding.BodyIsValueExpression;
		ReturnType = binding.ReturnType;
		Captures = _sources
			.Select(source => (source.Origin.Name, source.Type))
			.ToImmutableArray();
		Parameters = syntax.Parameters
			.Select((parameter, index) => (parameter.Name, binding.ParameterTypes[index]))
			.ToImmutableArray();
	}

	/// <summary>
	/// Bound delegate type of the lambda closure.
	/// </summary>
	public DelegateTypeSymbol Delegate { get; }

	/// <summary>
	/// Capture storage mode selected by binding.
	/// </summary>
	public LambdaCaptureMode CaptureMode { get; }

	/// <summary>
	/// Whether the lambda body produces a value expression.
	/// </summary>
	public bool BodyIsValueExpression { get; }

	/// <summary>
	/// Bound return type of the lambda.
	/// </summary>
	public TypeSymbol ReturnType { get; }

	/// <summary>
	/// Captured variables in lexical capture order.
	/// </summary>
	public ImmutableArray<(string Name, TypeSymbol Type)> Captures { get; }

	/// <summary>
	/// Lambda parameter names paired with their bound parameter types.
	/// </summary>
	public ImmutableArray<(string Name, TypeSymbol Type)> Parameters { get; }

	/// <summary>
	/// Rebinding a capture or signature invalidates the prepared closure.
	/// The captured syntax identities remain distinct from their names.
	/// </summary>
	internal bool Matches(LambdaBindingInfo binding)
	{
		if (!ReferenceEquals(_binding, binding))
			return false;

		if (!Enumerable.SequenceEqual<LambdaCaptureSource>(_sources, binding.CaptureSources, ReferenceEqualityComparer.Instance))
		{
			return false;
		}

		if (!ReferenceEquals(ReturnType, binding.Delegate.ReturnType))
			return false;

		if (!Parameters
			.Select(parameter => parameter.Type)
			.SequenceEqual(binding.ParameterTypes, ReferenceEqualityComparer.Instance))
		{
			return false;
		}

		return Parameters
			.Select(parameter => parameter.Type)
			.SequenceEqual(
				binding.Delegate.Parameters.Select(parameter => parameter.Type),
				ReferenceEqualityComparer.Instance);
	}
}

/// <summary>
/// Bound function-group forwarding contract. Receiver storage realization
/// remains in the physical emitter; overload selection is not repeated.
/// </summary>
public sealed class PreparedFunctionGroup
{
	/// <summary>
	/// Captures the bound function-group target and its exposed parameter shape.
	/// </summary>
	internal PreparedFunctionGroup(ExpressionSyntax expression, FunctionSymbol target)
	{
		Target = target;
		IsBound = expression is MemberAccessExpressionSyntax || target.DeclaredParameterStart != 0;
		var parameterStart = IsBound ? 1 : 0;
		Parameters = target.Parameters
			.Skip(parameterStart)
			.Select(parameter => (parameter.Name, parameter.Type))
			.ToImmutableArray();
	}

	/// <summary>
	/// Bound function symbol that receives the forwarded call.
	/// </summary>
	public FunctionSymbol Target { get; }

	/// <summary>
	/// Whether the function group already binds its receiver argument.
	/// </summary>
	public bool IsBound { get; }

	/// <summary>
	/// Exposed parameter names and types after skipping a bound receiver.
	/// </summary>
	public ImmutableArray<(string Name, TypeSymbol Type)> Parameters { get; }

	/// <summary>
	/// Checks whether the target symbol and exposed parameter shape still match.
	/// </summary>
	internal bool Matches(FunctionSymbol target)
	{
		if (!ReferenceEquals(Target, target))
			return false;

		return Parameters.SequenceEqual(
			target.Parameters
				.Skip(IsBound ? 1 : 0)
				.Select(parameter => (parameter.Name, parameter.Type)));
	}
}

/// <summary>
/// Frozen binding selections for safe delegate formation. Registry
/// membership is intentionally broader than executable demand (for
/// example, default arguments may be emitted from bound expressions).
/// Represented forwarding bodies have separate strict MIR outcomes.
/// </summary>
public sealed class PreparedDelegateDemand
{
	/// <summary>
	/// Captures frozen lambda, function-group, delegate-call, and forwarding
	/// demand from the binding context.
	/// </summary>
	internal PreparedDelegateDemand(BindingContext context, ImmutableArray<PreparedForwardingBody> forwardingBodies)
	{
		Lambdas = context.Facts.Lambdas.ToImmutableDictionary(
			pair => pair.Key,
			pair => new PreparedLambda(pair.Key, pair.Value),
			(IEqualityComparer<LambdaExpressionSyntax>)ReferenceEqualityComparer.Instance);
		Groups = context.Facts.FunctionConversions.ToImmutableDictionary(
			pair => pair.Key,
			pair => new PreparedFunctionGroup(pair.Key, pair.Value),
			(IEqualityComparer<ExpressionSyntax>)ReferenceEqualityComparer.Instance);
		ForwardingBodies = forwardingBodies;
		Calls = context.Facts.DelegateCalls.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
		Targets = context.Facts.DelegateTargets.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// Delegate call expression types selected during binding.
	/// </summary>
	internal ImmutableDictionary<CallExpressionSyntax, DelegateTypeSymbol> Calls { get; }

	/// <summary>
	/// Selected delegate target names keyed by call expression.
	/// </summary>
	internal ImmutableDictionary<CallExpressionSyntax, string> Targets { get; }

	/// <summary>
	/// Prepared lambda closures keyed by lambda expression syntax.
	/// </summary>
	public ImmutableDictionary<LambdaExpressionSyntax, PreparedLambda> Lambdas { get; }

	/// <summary>
	/// Prepared bound function-group contracts keyed by expression syntax.
	/// </summary>
	public ImmutableDictionary<ExpressionSyntax, PreparedFunctionGroup> Groups { get; }

	/// <summary>
	/// Forwarding thunks represented by frozen HIR, not synthetic LLVM
	/// names or an assertion that all registered conversions have MIR.
	/// </summary>
	internal ImmutableArray<PreparedForwardingBody> ForwardingBodies { get; }

	/// <summary>
	/// Checks whether the binding still exposes the same lambda, group, call,
	/// and target selections as this frozen delegate demand.
	/// </summary>
	internal bool MatchesCurrent(BindingContext context)
	{
		if (Lambdas.Count != context.Facts.Lambdas.Count)
			return false;

		if (Groups.Count != context.Facts.FunctionConversions.Count)
			return false;

		if (Calls.Count != context.Facts.DelegateCalls.Count)
			return false;

		if (Targets.Count != context.Facts.DelegateTargets.Count)
			return false;

		if (!Calls.All(pair => ReferenceEquals(pair.Value, context.Facts.DelegateCalls.GetValueOrDefault(pair.Key))))
		{
			return false;
		}

		if (!Targets.All(pair => context.Facts.DelegateTargets.TryGetValue(pair.Key, out var target) && pair.Value == target))
		{
			return false;
		}

		if (!Lambdas.All(pair => context.Facts.Lambdas.TryGetValue(pair.Key, out var binding) && pair.Value.Matches(binding)))
		{
			return false;
		}

		return Groups.All(pair => context.Facts.FunctionConversions.TryGetValue(pair.Key, out var target) && pair.Value.Matches(target));
	}
}

/// <summary>
/// One represented forwarding thunk and its lowering result for a selected
/// delegate formation operation.
/// </summary>
internal sealed record PreparedForwardingBody(
	HirBody Owner,
	HirOperationId Formation,
	HirBody Body,
	MirLoweringResult Result);

public sealed partial class BindingContext
{
	/// <summary>
	/// Uses the same capture and target selection for isolated emitter
	/// clients. Only managed executable preparation inspects MIR bodies.
	/// </summary>
	public PreparedDelegateDemand PrepareDelegateDemand()
	{
		return new PreparedDelegateDemand(this, []);
	}

	/// <summary>
	/// Inspects every represented forwarding body from selected publications
	/// once, using its exact owner operation and independent revision.
	/// Nested lambda implementations participate in the same traversal.
	/// </summary>
	internal PreparedDelegateDemand PrepareDelegateDemand(ImmutableArray<PreparedBodyEntry> entries, PreparedMirInspection inspection)
	{
		var seen = new HashSet<HirBody>(ReferenceEqualityComparer.Instance);
		var result = ImmutableArray.CreateBuilder<PreparedForwardingBody>();

		foreach (var entry in entries)
		{
			if (entry.Selected && entry.Hir is HirConcreteBody concrete)
			{
				Visit(concrete.Body);
			}
		}

		return new PreparedDelegateDemand(this, result.ToImmutable());

		// <summary>
		// Traverses selected concrete bodies, lambda implementations, and each
		// forwarding thunk once to capture lowered forwarding demand.
		// </summary>
		void Visit(HirBody body)
		{
			if (!seen.Add(body))
				return;

			foreach (var operation in body.Operations)
			{
				if (operation is HirLambda lambda)
				{
					Visit(lambda.Implementation);

					continue;
				}

				var thunk = operation switch
				{
					HirFunctionDelegate function => function.Thunk,
					HirBoundMethodDelegate method => method.Thunk,
					_ => null
				};
				if (thunk is null)
					continue;

				result.Add(new PreparedForwardingBody(body, operation.Id, thunk, inspection.Lower(thunk).Result));
				Visit(thunk);
			}
		}
	}
}
