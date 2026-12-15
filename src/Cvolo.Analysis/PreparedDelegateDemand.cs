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

	internal PreparedLambda(LambdaExpressionSyntax syntax, LambdaBindingInfo binding)
	{
		_binding = binding;
		_sources = binding.CaptureSources.ToImmutableArray();
		Delegate = binding.Delegate;
		CaptureMode = binding.CaptureMode;
		BodyIsValueExpression = binding.BodyIsValueExpression;
		ReturnType = binding.ReturnType;
		Captures = _sources.Select(source => (source.Origin.Name, source.Type)).ToImmutableArray();
		Parameters = syntax.Parameters.Select((parameter, index) => (parameter.Name, binding.ParameterTypes[index])).ToImmutableArray();
	}

	public DelegateTypeSymbol Delegate { get; }
	public LambdaCaptureMode CaptureMode { get; }
	public bool BodyIsValueExpression { get; }
	public TypeSymbol ReturnType { get; }
	public ImmutableArray<(string Name, TypeSymbol Type)> Captures { get; }
	public ImmutableArray<(string Name, TypeSymbol Type)> Parameters { get; }

	/// <summary>
	/// Rebinding a capture or signature invalidates the prepared closure.
	/// The captured syntax identities remain distinct from their names.
	/// </summary>
	internal bool Matches(LambdaBindingInfo binding)
	{
		return ReferenceEquals(_binding, binding)
			&& Enumerable.SequenceEqual<LambdaCaptureSource>(_sources, binding.CaptureSources, ReferenceEqualityComparer.Instance)
			&& ReferenceEquals(ReturnType, binding.Delegate.ReturnType)
			&& Parameters.Select(parameter => parameter.Type).SequenceEqual(binding.ParameterTypes, ReferenceEqualityComparer.Instance)
			&& Parameters.Select(parameter => parameter.Type).SequenceEqual(binding.Delegate.Parameters.Select(parameter => parameter.Type), ReferenceEqualityComparer.Instance);
	}
}

/// <summary>
/// Bound function-group forwarding contract. Receiver storage realization
/// remains in the physical emitter; overload selection is not repeated.
/// </summary>
public sealed class PreparedFunctionGroup
{
	internal PreparedFunctionGroup(ExpressionSyntax expression, FunctionSymbol target)
	{
		Target = target;
		IsBound = expression is MemberAccessExpressionSyntax || target.DeclaredParameterStart != 0;
		var start = IsBound ? 1 : 0;
		Parameters = target.Parameters.Skip(start).Select(parameter => (parameter.Name, parameter.Type)).ToImmutableArray();
	}

	public FunctionSymbol Target { get; }
	public bool IsBound { get; }
	public ImmutableArray<(string Name, TypeSymbol Type)> Parameters { get; }

	internal bool Matches(FunctionSymbol target)
	{
		return ReferenceEquals(Target, target)
			&& Parameters.SequenceEqual(target.Parameters.Skip(IsBound ? 1 : 0).Select(parameter => (parameter.Name, parameter.Type)));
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
	internal PreparedDelegateDemand(BindingContext context, ImmutableArray<PreparedForwardingBody> forwardingBodies)
	{
		Lambdas = context.ResolvedLambdas.ToImmutableDictionary(pair => pair.Key,
			pair => new PreparedLambda(pair.Key, pair.Value), (IEqualityComparer<LambdaExpressionSyntax>)ReferenceEqualityComparer.Instance);
		Groups = context.ResolvedFunctionConversions.ToImmutableDictionary(pair => pair.Key,
			pair => new PreparedFunctionGroup(pair.Key, pair.Value), (IEqualityComparer<ExpressionSyntax>)ReferenceEqualityComparer.Instance);
		ForwardingBodies = forwardingBodies;
		Calls = context.ResolvedDelegateCalls.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
		Targets = context.ResolvedDelegateTargets.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
	}

	internal ImmutableDictionary<CallExpressionSyntax, DelegateTypeSymbol> Calls { get; }
	internal ImmutableDictionary<CallExpressionSyntax, string> Targets { get; }

	public ImmutableDictionary<LambdaExpressionSyntax, PreparedLambda> Lambdas { get; }
	public ImmutableDictionary<ExpressionSyntax, PreparedFunctionGroup> Groups { get; }

	/// <summary>
	/// Forwarding thunks represented by frozen HIR, not synthetic LLVM
	/// names or an assertion that all registered conversions have MIR.
	/// </summary>
	internal ImmutableArray<PreparedForwardingBody> ForwardingBodies { get; }

	internal bool MatchesCurrent(BindingContext context)
	{
		return Lambdas.Count == context.ResolvedLambdas.Count && Groups.Count == context.ResolvedFunctionConversions.Count
			&& Calls.Count == context.ResolvedDelegateCalls.Count && Targets.Count == context.ResolvedDelegateTargets.Count
			&& Calls.All(pair => ReferenceEquals(pair.Value, context.ResolvedDelegateCalls.GetValueOrDefault(pair.Key)))
			&& Targets.All(pair => context.ResolvedDelegateTargets.TryGetValue(pair.Key, out var target) && pair.Value == target)
			&& Lambdas.All(pair => context.ResolvedLambdas.TryGetValue(pair.Key, out var binding) && pair.Value.Matches(binding))
			&& Groups.All(pair => context.ResolvedFunctionConversions.TryGetValue(pair.Key, out var target) && pair.Value.Matches(target));
	}
}

internal sealed record PreparedForwardingBody(HirBody Owner, HirOperationId Formation, HirBody Body, MirLoweringResult Result);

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
				Visit(concrete.Body);
		}

		return new PreparedDelegateDemand(this, result.ToImmutable());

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
