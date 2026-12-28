using System.Collections.Immutable;

namespace Cvolo.Analysis.Dataflow;

/// <summary>
/// Identifies one node, edge, or program point in a dataflow result.
/// </summary>
internal readonly record struct FlowEdgeKey<TNode>(
	TNode Source,
	TNode Target,
	int Ordinal)
	where TNode : notnull;

/// <summary>
/// Identifies a point inside a node, such as an instruction ordinal.
/// </summary>
internal readonly record struct FlowProgramPoint<TNode>(
	TNode Node,
	int? Ordinal,
	FlowEdgeKey<TNode>? Edge = null)
	where TNode : notnull;

/// <summary>
/// Stable diagnostic produced only after a converged solve.
/// </summary>
internal sealed record FlowDiagnostic(
	string Code,
	string Message,
	object? Position = null);

/// <summary>
/// Immutable facts published for one exact graph, body instance, and policy
/// revision. Failed, partial, cancelled, or stale computations never produce
/// an instance of this type.
/// </summary>
internal sealed class AnalysisResult<TPoint, TState>
	where TPoint : notnull
	where TState : class
{
	/// <summary>
	/// Creates an immutable result from already materialized fact tables.
	/// </summary>
	private AnalysisResult(
		object graphRevision,
		object? bodyInstance,
		string policyRevision,
		ImmutableHashSet<TPoint> reachability,
		ImmutableDictionary<TPoint, TState> inStates,
		ImmutableDictionary<TPoint, TState> outStates,
		ImmutableDictionary<FlowEdgeKey<TPoint>, TState> edgeStates,
		ImmutableDictionary<FlowProgramPoint<TPoint>, TState> programPointFacts,
		ImmutableArray<FlowDiagnostic> diagnostics,
		ImmutableDictionary<string, string> dependencyVersions,
		FlowSolveStatus completionStatus)
	{
		GraphRevision = graphRevision;
		BodyInstance = bodyInstance;
		PolicyRevision = policyRevision;
		Reachability = reachability;
		InStates = inStates;
		OutStates = outStates;
		EdgeStates = edgeStates;
		ProgramPointFacts = programPointFacts;
		Diagnostics = diagnostics;
		DependencyVersions = dependencyVersions;
		CompletionStatus = completionStatus;
	}

	/// <summary>
	/// Exact immutable graph revision that produced these facts.
	/// </summary>
	internal object GraphRevision { get; }

	/// <summary>
	/// Exact body instance that produced these facts.
	/// </summary>
	internal object? BodyInstance { get; }

	/// <summary>
	/// Policy or semantic contract revision used to interpret the facts.
	/// </summary>
	internal string PolicyRevision { get; }

	/// <summary>
	/// Positions proven reachable in the sealed graph. Missing positions are
	/// unreachable rather than carrying empty facts.
	/// </summary>
	internal ImmutableHashSet<TPoint> Reachability { get; }

	/// <summary>
	/// State entering each reachable position in the solver direction.
	/// </summary>
	internal ImmutableDictionary<TPoint, TState> InStates { get; }

	/// <summary>
	/// State leaving each reachable position after transfer.
	/// </summary>
	internal ImmutableDictionary<TPoint, TState> OutStates { get; }

	/// <summary>
	/// Refined state carried by each traversed edge.
	/// </summary>
	internal ImmutableDictionary<FlowEdgeKey<TPoint>, TState> EdgeStates { get; }

	/// <summary>
	/// Optional facts keyed by an intra-node program point.
	/// </summary>
	internal ImmutableDictionary<FlowProgramPoint<TPoint>, TState> ProgramPointFacts { get; }

	/// <summary>
	/// Diagnostics derived after the fixed point converged.
	/// </summary>
	internal ImmutableArray<FlowDiagnostic> Diagnostics { get; }

	/// <summary>
	/// Exact external dependency revisions consumed by the computation.
	/// </summary>
	internal ImmutableDictionary<string, string> DependencyVersions { get; }

	/// <summary>
	/// Completion status; published results are always converged.
	/// </summary>
	internal FlowSolveStatus CompletionStatus { get; }

	/// <summary>
	/// Returns whether these facts were published for the exact supplied
	/// graph, body instance, and policy revision.
	/// </summary>
	internal bool Matches(object graphRevision, object? bodyInstance, string policyRevision)
	{
		if (!ReferenceEquals(GraphRevision, graphRevision))
			return false;

		if (!Equals(BodyInstance, bodyInstance))
			return false;

		if (!string.Equals(PolicyRevision, policyRevision, StringComparison.Ordinal))
			return false;

		return CompletionStatus == FlowSolveStatus.Converged;
	}

	/// <summary>
	/// Returns whether the facts are usable for a consumer holding an exact
	/// revision, body, policy, and dependency graph.
	/// </summary>
	internal bool Matches(object graphRevision, object? bodyInstance, string policyRevision, DependencyGraph dependencies)
	{
		if (!Matches(graphRevision, bodyInstance, policyRevision))
			return false;

		if (DependencyVersions.Count != dependencies.Versions.Count)
			return false;

		foreach (var pair in dependencies.Versions)
		{
			if (!DependencyVersions.TryGetValue(pair.Key, out var dependencyVersion))
				return false;

			if (!string.Equals(dependencyVersion, pair.Value, StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Publishes a converged immutable result. Any non-converged status is a
	/// contract violation and cannot create a result.
	/// </summary>
	internal static AnalysisResult<TPoint, TState> Publish(
		object graphRevision,
		object? bodyInstance,
		string policyRevision,
		ImmutableHashSet<TPoint> reachability,
		ImmutableDictionary<TPoint, TState> inStates,
		ImmutableDictionary<TPoint, TState> outStates,
		ImmutableDictionary<FlowEdgeKey<TPoint>, TState> edgeStates,
		ImmutableDictionary<FlowProgramPoint<TPoint>, TState> programPointFacts,
		ImmutableArray<FlowDiagnostic> diagnostics,
		ImmutableDictionary<string, string> dependencyVersions,
		FlowSolveStatus completionStatus = FlowSolveStatus.Converged)
	{
		ArgumentNullException.ThrowIfNull(graphRevision);
		ArgumentException.ThrowIfNullOrWhiteSpace(policyRevision);

		if (completionStatus != FlowSolveStatus.Converged)
			throw new InvalidOperationException("Only a converged analysis may publish facts.");

		var areFactTablesMaterialized = AreFactTablesMaterialized(
			reachability,
			inStates,
			outStates,
			edgeStates,
			programPointFacts,
			diagnostics,
			dependencyVersions);
		if (!areFactTablesMaterialized)
			throw new InvalidOperationException("Published analysis facts must be fully materialized.");

		if (!inStates.Keys.All(reachability.Contains) || !outStates.Keys.All(reachability.Contains))
			throw new InvalidOperationException("Published states may only exist at reachable positions.");

		return new AnalysisResult<TPoint, TState>(
			graphRevision,
			bodyInstance,
			policyRevision,
			reachability,
			inStates,
			outStates,
			edgeStates,
			programPointFacts,
			diagnostics,
			dependencyVersions,
			completionStatus);
	}

	/// <summary>
	/// Checks whether every immutable fact table is materialized before the
	/// published result is constructed.
	/// </summary>
	private static bool AreFactTablesMaterialized(
		ImmutableHashSet<TPoint>? reachability,
		ImmutableDictionary<TPoint, TState>? inStates,
		ImmutableDictionary<TPoint, TState>? outStates,
		ImmutableDictionary<FlowEdgeKey<TPoint>, TState>? edgeStates,
		ImmutableDictionary<FlowProgramPoint<TPoint>, TState>? programPointFacts,
		ImmutableArray<FlowDiagnostic> diagnostics,
		ImmutableDictionary<string, string>? dependencyVersions)
	{
		if (reachability is null)
			return false;

		if (inStates is null)
			return false;

		if (outStates is null)
			return false;

		if (edgeStates is null)
			return false;

		if (programPointFacts is null)
			return false;

		if (diagnostics.IsDefault)
			return false;

		return dependencyVersions is not null;
	}
}

/// <summary>
/// Thrown when a caller requires a fixed point but the solver failed through
/// cancellation, budget exhaustion, or a rejected join.
/// </summary>
internal sealed class FlowAnalysisFailedException : Exception
{
	/// <summary>
	/// Creates an exception carrying the explicit solver failure.
	/// </summary>
	internal FlowAnalysisFailedException(FlowSolveFailure failure) : base(failure.Message)
	{
		Failure = failure;
	}

	/// <summary>
	/// Explicit failure status and message.
	/// </summary>
	internal FlowSolveFailure Failure { get; }
}
