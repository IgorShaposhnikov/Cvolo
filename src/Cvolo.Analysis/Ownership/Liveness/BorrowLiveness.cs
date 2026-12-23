using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Analysis.Ownership.Liveness;

/// <summary>
/// One canonical borrow-liveness operation. Uses are required handles before
/// the operation; a definite kill ends only the exact overwritten handle and a
/// weak kill conservatively retains possible aliases.
/// </summary>
internal sealed record BorrowLivenessOperation(
	ImmutableArray<RetentionNode> Uses,
	RetentionNode? DefiniteKill = null,
	RetentionNode? WeakKill = null,
	ImmutableArray<RetentionNode> Dependencies = default)
{
	/// <summary>Creates an operation requiring one borrow handle.</summary>
	internal static BorrowLivenessOperation Use(RetentionNode handle, bool receiver = false, bool capture = false, bool cleanup = false)
	{
		return new BorrowLivenessOperation([handle]);
	}

	/// <summary>Creates a definite overwrite that kills only one handle version.</summary>
	internal static BorrowLivenessOperation Kill(RetentionNode handle)
	{
		return new BorrowLivenessOperation([], DefiniteKill: handle);
	}

	/// <summary>Creates a weak overwrite preserving possible aliases of the handle.</summary>
	internal static BorrowLivenessOperation WeakKillHandle(RetentionNode handle)
	{
		return new BorrowLivenessOperation([], WeakKill: handle);
	}

	/// <summary>
	/// Conservative unknown-call effect: every feasible handle may be used and
	/// no borrow may be released from absence of a visible use.
	/// </summary>
	internal static BorrowLivenessOperation UnknownEffect(IEnumerable<RetentionNode> possibleHandles)
	{
		return new BorrowLivenessOperation(possibleHandles.ToImmutableArray());
	}
}

/// <summary>
/// Canonical CFG block with forward-ordered operations and backward boundary
/// needs (return, capture, escape, cleanup, defer and destructor uses).
/// </summary>
internal sealed record BorrowLivenessBlock(
	int Id,
	ImmutableArray<BorrowLivenessOperation> Operations,
	ImmutableArray<RetentionNode> BoundaryNeeds)
{
	/// <summary>Appends one operation to this block.</summary>
	internal BorrowLivenessBlock WithOperation(BorrowLivenessOperation operation)
	{
		return this with { Operations = Operations.Add(operation) };
	}

	/// <summary>Adds one boundary demand to this block.</summary>
	internal BorrowLivenessBlock WithBoundaryNeed(RetentionNode handle)
	{
		return this with { BoundaryNeeds = BoundaryNeeds.Add(handle) };
	}
}

/// <summary>
/// Finite CFG carrier for backward borrow liveness. Nodes are integer block
/// identifiers; edges are directed forward control edges including backedges.
/// </summary>
internal sealed record BorrowLivenessProgram(
	ImmutableArray<BorrowLivenessBlock> Blocks,
	ImmutableArray<(int Source, int Target)> Edges,
	int Entry);

/// <summary>
/// Immutable converged borrow-liveness result. Reachability is independent of
/// liveness: unreachable blocks are absent rather than implicitly dead.
/// </summary>
internal sealed class BorrowLivenessResult
{
	private readonly ImmutableDictionary<int, ImmutableHashSet<RetentionNode>> _liveAfter;
	private readonly ImmutableDictionary<int, ImmutableHashSet<RetentionNode>> _liveBefore;
	private readonly ImmutableDictionary<int, ImmutableHashSet<RetentionNode>> _requiredAtBlock;

	internal BorrowLivenessResult(
		AnalysisResult<int, ImmutableHashSet<RetentionNode>> result,
		BorrowLivenessProgram program,
		RetentionGraph retention)
	{
		Reachability = result.Reachability;
		GraphRevision = result.GraphRevision;
		PolicyRevision = result.PolicyRevision;
		_liveAfter = result.InStates;
		_liveBefore = result.OutStates;
		var required = ImmutableDictionary.CreateBuilder<int, ImmutableHashSet<RetentionNode>>();
		foreach (var pair in _liveBefore)
			required[pair.Key] = CloseDependencies(retention, pair.Value);
		_requiredAtBlock = required.ToImmutable();
		Program = program;
		Result = result;
	}

	/// <summary>Sealed graph revision bound to these facts.</summary>
	internal object GraphRevision { get; }

	/// <summary>Policy revision bound to these facts.</summary>
	internal string PolicyRevision { get; }

	/// <summary>Exact reachable blocks.</summary>
	internal ImmutableHashSet<int> Reachability { get; }

	/// <summary>Original converged analysis result.</summary>
	internal AnalysisResult<int, ImmutableHashSet<RetentionNode>> Result { get; }

	/// <summary>Solved program.</summary>
	internal BorrowLivenessProgram Program { get; }

	/// <summary>Handles live after entering a reachable block.</summary>
	internal ImmutableHashSet<RetentionNode> LiveAfter(int block)
	{
		return _liveAfter.GetValueOrDefault(block, ImmutableHashSet<RetentionNode>.Empty);
	}

	/// <summary>Handles live before leaving a reachable block.</summary>
	internal ImmutableHashSet<RetentionNode> LiveBefore(int block)
	{
		return _liveBefore.GetValueOrDefault(block, ImmutableHashSet<RetentionNode>.Empty);
	}

	/// <summary>Dependency closure required by live handles at block exit.</summary>
	internal ImmutableHashSet<RetentionNode> RequiredAtBlockExit(int block)
	{
		return _requiredAtBlock.GetValueOrDefault(block, ImmutableHashSet<RetentionNode>.Empty);
	}

	/// <summary>Returns whether a handle is live on any continuation from a block.</summary>
	internal bool IsLiveAfter(int block, RetentionNode handle)
	{
		return _liveAfter.TryGetValue(block, out var live) && live.Contains(handle);
	}

	/// <summary>Returns whether a handle is live before a block executes.</summary>
	internal bool IsLiveBefore(int block, RetentionNode handle)
	{
		return _liveBefore.TryGetValue(block, out var live) && live.Contains(handle);
	}

	/// <summary>
	/// Replays operations backward from block exit and returns all handle and
	/// dependency origins required at the requested operation point.
	/// </summary>
	internal ImmutableHashSet<RetentionNode> RequiredAt(int blockId, int operationOrdinal, RetentionGraph retention)
	{
		if (!_liveAfter.TryGetValue(blockId, out var live))
			return ImmutableHashSet<RetentionNode>.Empty;

		var block = Program.Blocks.Single(candidate => candidate.Id == blockId);
		if (operationOrdinal < 0)
			operationOrdinal = 0;
		for (var index = block.Operations.Length - 1; index >= operationOrdinal; index--)
		{
			var operation = block.Operations[index];
			if (operation.DefiniteKill is { } killed)
				live = live.Remove(killed);
			if (operation.Uses.IsDefaultOrEmpty)
				continue;
			live = live.Union(operation.Uses);
		}

		return CloseDependencies(retention, live);
	}

	/// <summary>
	/// A borrow may expire only when no reachable future handle use remains and
	/// no protected alias is still demanded.
	/// </summary>
	internal bool CanExpire(RetentionNode handle, int block, IEnumerable<RetentionNode>? protectedHandles = null)
	{
		if (!Reachability.Contains(block))
			return false;
		if (LiveAfter(block).Contains(handle))
			return false;
		return protectedHandles is null || !protectedHandles.Contains(handle);
	}

	private static ImmutableHashSet<RetentionNode> CloseDependencies(RetentionGraph retention, ImmutableHashSet<RetentionNode> live)
	{
		var closure = retention.RequiredClosure(live);
		return live.Union(closure);
	}
}

/// <summary>
/// Backward canonical borrow liveness over a finite sealed CFG. All forward-
/// reachable blocks and SCCs are seeded and solved; cycles never manufacture
/// absence of use and unknown effects retain possible handles.
/// </summary>
internal static class BorrowLiveness
{
	/// <summary>Finite domain declaration for canonical borrow liveness.</summary>
	internal static readonly FlowDomainContract Contract = new(
		"borrow.liveness",
		"Finite set of RetentionNode handles per CFG block",
		"May-use inclusion with empty bottom and all-handles top",
		"No possible future handle use",
		"Every reachable handle may be used",
		"Union over feasible successors and boundary needs",
		"Definite overwrite kills one handle; weak overwrite retains aliases",
		"Expired or unknown effects retain possible dependencies",
		"Safe borrow release and protected outer-reference checks",
		"borrow.liveness.v1");

	/// <summary>Solves backward liveness and returns immutable facts or explicit failure.</summary>
	internal static FlowSolveResult<int, ImmutableHashSet<RetentionNode>> TrySolve(
		BorrowLivenessProgram program,
		RetentionGraph retention,
		CancellationToken cancellationToken = default,
		FlowTerminationPolicy? limits = null)
	{
		var blocks = program.Blocks;
		if (blocks.IsDefaultOrEmpty || blocks.Select(block => block.Id).Distinct().Count() != blocks.Length)
			return FlowSolveResult<int, ImmutableHashSet<RetentionNode>>.Failed(
				new FlowSolveFailure(FlowSolveStatus.JoinRejected, "Borrow liveness requires unique block identities."));

		var ids = blocks.Select(block => block.Id).ToArray();
		if (!ids.Contains(program.Entry))
			return FlowSolveResult<int, ImmutableHashSet<RetentionNode>>.Failed(
				new FlowSolveFailure(FlowSolveStatus.JoinRejected, "Borrow liveness entry must name a declared block."));

		foreach (var edge in program.Edges)
		{
			if (!ids.Contains(edge.Source) || !ids.Contains(edge.Target))
				return FlowSolveResult<int, ImmutableHashSet<RetentionNode>>.Failed(
					new FlowSolveFailure(FlowSolveStatus.JoinRejected, "Borrow liveness edge references an undeclared block."));
		}

		var universe = blocks
			.SelectMany(block => UniverseNodes(block))
			.ToImmutableHashSet();
		var domain = FlowDomain<ImmutableHashSet<RetentionNode>>.MayUnion(
			Contract.Name,
			FlowDirection.Backward,
			ImmutableHashSet<RetentionNode>.Empty,
			universe,
			limits ?? FlowTerminationPolicy.Finite);
		var graph = FlowGraph<int>.Create(ids, program.Edges, program.Entry);
		var reachable = graph.Reachable();
		var blockMap = blocks.ToDictionary(block => block.Id);
		var seeds = reachable.ToDictionary(id => id, id => blockMap[id].BoundaryNeeds.ToImmutableHashSet());
		return FlowSolver.Solve(
			domain,
			graph,
			seeds,
			(id, state) => Transfer(blockMap[id], state),
			cancellationToken: cancellationToken,
			limits: limits);
	}

	/// <summary>Runs the canonical solver and throws on explicit non-convergence.</summary>
	internal static BorrowLivenessResult Analyze(
		BorrowLivenessProgram program,
		RetentionGraph retention,
		CancellationToken cancellationToken = default,
		FlowTerminationPolicy? limits = null)
	{
		var solved = TrySolve(program, retention, cancellationToken, limits);
		if (!solved.Success || solved.Result is null)
			throw new FlowAnalysisFailedException(solved.Failure ?? new FlowSolveFailure(FlowSolveStatus.JoinRejected, "Borrow liveness failed."));
		return new BorrowLivenessResult(solved.Result, program, retention);
	}

	private static IEnumerable<RetentionNode> UniverseNodes(BorrowLivenessBlock block)
	{
		foreach (var need in block.BoundaryNeeds.IsDefault ? [] : block.BoundaryNeeds)
			yield return need;
		foreach (var operation in block.Operations.IsDefault ? [] : block.Operations)
		{
			foreach (var use in operation.Uses.IsDefaultOrEmpty ? [] : operation.Uses)
				yield return use;
			foreach (var dependency in operation.Dependencies.IsDefaultOrEmpty ? [] : operation.Dependencies)
				yield return dependency;
			if (operation.DefiniteKill is { } kill)
				yield return kill;
			if (operation.WeakKill is { } weak)
				yield return weak;
		}
	}

	private static ImmutableHashSet<RetentionNode> Transfer(BorrowLivenessBlock block, ImmutableHashSet<RetentionNode> liveAfter)
	{
		var live = liveAfter;
		for (var index = block.Operations.Length - 1; index >= 0; index--)
		{
			var operation = block.Operations[index];
			if (operation.DefiniteKill is { } killed)
				live = live.Remove(killed);
			if (!operation.Uses.IsDefaultOrEmpty)
				live = live.Union(operation.Uses);
			if (!operation.Dependencies.IsDefaultOrEmpty)
				live = live.Union(operation.Dependencies);
		}

		return live;
	}
}
