using System.Runtime.CompilerServices;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Supplies the verified ownership-flow facts for one exact published body.
/// An absent publication or unavailable graph produces no fact view rather
/// than a source-reconstructed substitute.
/// </summary>
internal interface IMirOwnershipFlowFactsSource
{
	/// <summary>
	/// Resolves facts captured from the verified graph for the exact current
	/// publication of <paramref name="function"/>.
	/// </summary>
	IMirOwnershipFlowFacts? Resolve(FunctionDeclarationSyntax function);
}

/// <summary>
/// Resolves verified ownership-flow facts from the binding context's exact
/// HIR publication. Lowering outcomes and verified fact views are cached by
/// immutable HIR body identity, never by source syntax or declaration name.
/// </summary>
internal sealed class BindingOwnershipFlowFactsSource(BindingContext context) : IMirOwnershipFlowFactsSource
{
	private readonly ConditionalWeakTable<HirBody, FactsHolder> _facts = new();

	/// <summary>
	/// Resolves the verified graph facts for the current publication of the
	/// supplied function without reconstructing a source-only fallback.
	/// Executable bodies fail closed when their verified graph facts cannot be
	/// produced; only non-executable recovery, dependent template, and tooling
	/// snapshots may resolve to no fact view.
	/// </summary>
	public IMirOwnershipFlowFacts? Resolve(FunctionDeclarationSyntax function)
	{
		ArgumentNullException.ThrowIfNull(function);
		var requiresFacts = RequiresVerifiedFacts(context, function);

		if (context.GetHirBody(function) is not { } body)
		{
			if (!requiresFacts)
				return null;

			var missingPublicationMessage = $"Verified ownership-flow facts are unavailable for executable function '{function.Name}' because no concrete HIR body was published.";

			throw new InvalidOperationException(missingPublicationMessage);
		}

		var holder = _facts.GetValue(body, ResolveCore);
		if (holder.Facts is null && requiresFacts)
		{
			var failureMessage = $"Verified ownership-flow facts are unavailable for executable function '{function.Name}': {holder.FailureReason}";

			throw new InvalidOperationException(failureMessage);
		}

		return holder.Facts;
	}

	/// <summary>
	/// Captures facts from the independent verified lowering of one exact
	/// HIR body and rejects any mismatch against the resulting graph revision.
	/// </summary>
	private FactsHolder ResolveCore(HirBody body)
	{
		if (context.EffectCandidateLowering.Lower(body) is not MirLoweredBody lowered)
			return new FactsHolder(null, "the verified lowering did not produce a MIR graph");

		var facts = MirOwnershipFlowFacts.Capture(lowered.Body);
		if (facts is null || !facts.Matches(lowered.Body, MirOwnershipFlowFacts.SemanticPolicyRevision))
			return new FactsHolder(null, "the MIR graph did not produce matching verified ownership-flow facts");

		return new FactsHolder(facts, null);
	}

	/// <summary>
	/// Returns whether the function is an executable concrete body whose
	/// consumers must fail closed when verified graph facts are unavailable.
	/// </summary>
	internal static bool RequiresVerifiedFacts(BindingContext context, FunctionDeclarationSyntax function)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(function);

		if (!function.HasBody)
			return false;

		// Concrete HIR publications that have a verified MIR lowering are
		// executable bodies whose graph facts are mandatory. Recovery,
		// dependent-template, rejected, and unsupported-lowering bodies are
		// non-executable snapshots that keep the isolated recovery/tooling path.
		if (context.GetHirBodyResult(function) is not HirConcreteBody concrete)
			return false;

		return context.EffectCandidateLowering.Lower(concrete.Body) is MirLoweredBody;
	}

	/// <summary>
	/// Validates the supplied facts against the exact current HIR body and
	/// verified lowering. Executable bodies fail closed on missing, mismatched,
	/// or stale facts; non-executable snapshots may carry no fact view.
	/// </summary>
	internal static IMirOwnershipFlowFacts? RequireVerifiedFacts(
		BindingContext context,
		FunctionDeclarationSyntax function,
		string consumer,
		IMirOwnershipFlowFacts? facts)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(function);
		ArgumentNullException.ThrowIfNull(consumer);

		if (!RequiresVerifiedFacts(context, function))
		{
			return facts;
		}

		if (facts is null)
		{
			var missingFactsMessage = $"{consumer} requires verified ownership-flow facts for executable function '{function.Name}' but none were supplied.";

			throw new InvalidOperationException(missingFactsMessage);
		}

		if (!string.Equals(facts.PolicyRevision, MirOwnershipFlowFacts.SemanticPolicyRevision, StringComparison.Ordinal))
		{
			var policyRevisionMessage = $"{consumer} rejected ownership-flow facts for executable function '{function.Name}' because policy revision '{facts.PolicyRevision}' does not match '{MirOwnershipFlowFacts.SemanticPolicyRevision}'.";

			throw new InvalidOperationException(policyRevisionMessage);
		}

		if (!TryResolveCurrentPublication(context, function, out var body, out var currentInstance))
		{
			var missingPublicationMessage = $"{consumer} requires a concrete HIR body and instance for executable function '{function.Name}'.";

			throw new InvalidOperationException(missingPublicationMessage);
		}

		if (!facts.Instance.Source.Equals(currentInstance))
		{
			var bodyInstanceMessage = $"{consumer} rejected ownership-flow facts for executable function '{function.Name}' because the body instance does not match the current HIR publication.";

			throw new InvalidOperationException(bodyInstanceMessage);
		}

		if (!ReferenceEquals(facts.Revision, facts.Instance.Revision))
		{
			var factRevisionMessage = $"{consumer} rejected ownership-flow facts for executable function '{function.Name}' because the fact revision does not match the body instance revision.";

			throw new InvalidOperationException(factRevisionMessage);
		}

		if (context.EffectCandidateLowering.Lower(body) is not MirLoweredBody lowered)
		{
			var missingLoweringMessage = $"{consumer} requires a verified MIR lowering for executable function '{function.Name}'.";

			throw new InvalidOperationException(missingLoweringMessage);
		}

		if (!ReferenceEquals(lowered.Body.Revision, facts.Revision))
		{
			var graphRevisionMessage = $"{consumer} rejected ownership-flow facts for executable function '{function.Name}' because the graph revision does not match the verified MIR lowering.";

			throw new InvalidOperationException(graphRevisionMessage);
		}

		if (facts is not MirOwnershipFlowFacts concrete)
			return facts;

		if (!concrete.Matches(lowered.Body, MirOwnershipFlowFacts.SemanticPolicyRevision))
		{
			var graphDependencyMessage = $"{consumer} rejected ownership-flow facts for executable function '{function.Name}' because the verified graph dependencies do not match.";

			throw new InvalidOperationException(graphDependencyMessage);
		}

		return facts;
	}

	/// <summary>
	/// Resolves the current concrete HIR body and instance for one function
	/// while preserving the body-first lookup order.
	/// </summary>
	private static bool TryResolveCurrentPublication(BindingContext context, FunctionDeclarationSyntax function,
		out HirBody body, out HirBodyInstanceId currentInstance)
	{
		body = null!;
		currentInstance = null!;

		if (context.GetHirBody(function) is not { } resolvedBody)
			return false;

		if (context.GetCurrentHirBodyInstance(function) is not { } resolvedInstance)
			return false;

		body = resolvedBody;
		currentInstance = resolvedInstance;

		return true;
	}

	/// <summary>
	/// Immutable cache slot for one exact HIR body's verified fact view.
	/// </summary>
	private sealed class FactsHolder(IMirOwnershipFlowFacts? facts, string? failureReason)
	{
		internal IMirOwnershipFlowFacts? Facts { get; } = facts;

		internal string? FailureReason { get; } = failureReason;
	}
}
