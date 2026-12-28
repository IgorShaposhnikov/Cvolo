using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Identifies the kind of unresolved or mismatched obligation discovered while
/// inspecting a represented module closure.
/// </summary>
internal enum PreparedModuleGapKind
{
	/// <summary>
	/// A root definition has no resolved callable identity.
	/// </summary>
	MissingCallableIdentity,

	/// <summary>
	/// A root callable identity is absent from the prepared signature schedule.
	/// </summary>
	MissingSignature,

	/// <summary>
	/// A root definition produced no issued MIR graph.
	/// </summary>
	MissingBody,

	/// <summary>
	/// A prepared body callable does not match the requested root callable.
	/// </summary>
	CallableMismatch,

	/// <summary>
	/// A graph is not the strictly issued graph with its matching source receipt.
	/// </summary>
	UnissuedGraph,

	/// <summary>
	/// The preparation or graph targets a different or unsupported layout.
	/// </summary>
	WrongTarget,

	/// <summary>
	/// Two nodes claim the same callable identity with different graphs.
	/// </summary>
	ConflictingGraph,

	/// <summary>
	/// A dependency has no recognized resolution in the inspected closure.
	/// </summary>
	UnresolvedDependency,

	/// <summary>
	/// A local dependency names a missing or mismatched MIR graph.
	/// </summary>
	MissingDependencyGraph,

	/// <summary>
	/// An external declaration boundary still needs interface authorization.
	/// </summary>
	ExternalBoundary,

	/// <summary>
	/// An indirect invocation boundary still needs a nominal dispatch contract.
	/// </summary>
	IndirectBoundary,

	/// <summary>
	/// External global storage still needs a verified declaration receipt.
	/// </summary>
	ExternalStorage,

	/// <summary>
	/// Recorded dependency edges differ from the graph's captured requests.
	/// </summary>
	DependencyInventoryMismatch,

	/// <summary>
	/// Reconstructed roots differ from the closure's retained root inventory.
	/// </summary>
	RootInventoryMismatch,

	/// <summary>
	/// A retained root publishes a different HIR or MIR object than expected.
	/// </summary>
	RootPublicationMismatch,

	/// <summary>
	/// Recorded static relocation edges differ from captured static requests.
	/// </summary>
	StaticInventoryMismatch,

	/// <summary>
	/// An edge's resolution differs from the resolver's outcome for its request.
	/// </summary>
	DependencyResolutionMismatch,

	/// <summary>
	/// A closure node is not reachable from the roots or static requests.
	/// </summary>
	UnreachableGraph,

	/// <summary>
	/// An inspected proof receipt does not match its issued graph.
	/// </summary>
	BackingReceiptMismatch
}

/// <summary>
/// A remaining obligation of the represented closure. External and
/// indirect boundaries are not source errors: they need their own
/// interface, artifact or dispatch verification before final admission.
/// </summary>
internal sealed record PreparedModuleGap(PreparedModuleGapKind Kind, TypeIdentity? Target,
	MirBody? Owner = null, PreparedDependency? Dependency = null, PreparedFunctionBody? Definition = null);

/// <summary>
/// Inspects represented demand against the exact preparation's strict
/// MIR producer. This is not VerifiedModule: unrepresented backend
/// helpers, complete policy/layout proofs and external contracts still
/// need coverage even when the represented local graph has no gaps.
/// </summary>
internal sealed class PreparedModuleCoverage
{
	/// <summary>
	/// Stores the successful graph proofs and the remaining module obligations,
	/// keeping the checked graph list in the same order as the proofs.
	/// </summary>
	private PreparedModuleCoverage(ImmutableArray<PreparedMirProof> proofs, ImmutableArray<PreparedModuleGap> gaps)
	{
		Proofs = proofs;
		CheckedGraphs = proofs
			.Select(proof => proof.Graph)
			.ToImmutableArray();
		Gaps = gaps;
	}

	/// <summary>
	/// Proof receipts accepted for reachable and correctly issued graphs.
	/// </summary>
	internal ImmutableArray<PreparedMirProof> Proofs { get; }

	/// <summary>
	/// Graphs in the same order as the accepted proof receipts.
	/// </summary>
	internal ImmutableArray<MirBody> CheckedGraphs { get; }

	/// <summary>
	/// Unresolved, mismatched, or unauthorized obligations found during inspection.
	/// </summary>
	internal ImmutableArray<PreparedModuleGap> Gaps { get; }

	/// <summary>
	/// Preserves absent roots and boundary obligations rather than
	/// manufacturing a successful graph. A receipt belongs to the exact
	/// immutable graph returned after cleanup elaboration and rechecking.
	/// </summary>
	internal static PreparedModuleCoverage Inspect(PreparedDependencyGraph dependencies,
		ImmutableArray<PreparedFunctionBody> definitions, ImmutableArray<PreparedFunctionSignature> signatures,
		ImmutableArray<PreparedBodyEntry> inventory, ImmutableArray<PreparedGlobalStorage> globals, PreparedMirInspection inspection, TargetContext target)
	{
		var proofs = ImmutableArray.CreateBuilder<PreparedMirProof>();
		var gaps = ImmutableArray.CreateBuilder<PreparedModuleGap>();
		var nodes = dependencies.Nodes
			.Select(node => node.Graph)
			.ToHashSet<MirBody>(ReferenceEqualityComparer.Instance);
		var byCallable = new Dictionary<TypeIdentity, MirBody>();
		var signatureIdentities = signatures
			.Where(signature => !signature.IsExternalDeclaration && signature.CallableIdentity is not null)
			.ToLookup(signature => signature.EmissionName, signature => signature.CallableIdentity, StringComparer.Ordinal);

		// A closure is a consumer of the selected source publications,
		// not their authority. Independently reconstruct its root
		// requests before computing reachable graphs and resolutions.
		var expectedRoots = PreparedDependencyGraph.CaptureRoots(definitions, inventory);
		var resolver = new PreparedDependencyResolver(expectedRoots, signatures, globals);
		var staticRequests = PreparedDependencyGraph.CaptureStaticRequests(globals, inspection);
		var reachable = new HashSet<MirBody>(ReferenceEqualityComparer.Instance);
		var pending = new Queue<MirBody>();

		foreach (var root in expectedRoots)
		{
			if (root.Graph is { } graph)
			{
				Enqueue(graph);
			}
		}

		foreach (var request in staticRequests)
		{
			if (resolver.Resolve(request).Body is { } graph)
			{
				Enqueue(graph);
			}
		}

		// Compute demand from the actual issued graph operands, not from
		// the supplied resolution list. An extra issued graph is not a
		// module member merely because its own body verifies.
		while (pending.Count > 0)
		{
			var graph = pending.Dequeue();
			if (inspection.FindCheckedSource(graph) is null)
				continue;

			foreach (var request in PreparedDependencyGraph.CaptureRequests(graph))
			{
				if (resolver.Resolve(request).Body is { } body)
				{
					Enqueue(body);
				}
			}
		}

		var matchesTarget = ReferenceEquals(inspection.Target, target) && target.IsLayoutSupported;
		if (!matchesTarget)
		{
			gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.WrongTarget, null));
		}

		if (HasRootInventoryMismatch())
		{
			gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.RootInventoryMismatch, null));
		}
		else
		{
			for (var index = 0; index < expectedRoots.Length; index++)
			{
				var expected = expectedRoots[index];
				var actual = dependencies.Roots[index];
				if (!ReferenceEquals(expected.Hir, actual.Hir) || !ReferenceEquals(expected.Mir, actual.Mir))
				{
					gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.RootPublicationMismatch,
						expected.Definition.CallableIdentity, actual.Graph, Definition: expected.Definition));
				}
			}
		}

		foreach (var root in expectedRoots)
		{
			var identity = root.Definition.CallableIdentity;
			if (identity is null)
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.MissingCallableIdentity, null, Definition: root.Definition));
			}
			else if (!signatureIdentities[root.Definition.EmissionName].Contains(identity))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.MissingSignature, identity, Definition: root.Definition));
			}

			if (root.HasCallableMismatch)
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.CallableMismatch, identity, Definition: root.Definition));
			}
			else if (root.Graph is not { } graph)
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.MissingBody, identity, Definition: root.Definition));
			}
			else if (!nodes.Contains(graph) || !ReferenceEquals(root.Hir, inspection.FindCheckedSource(graph)))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnissuedGraph, identity, graph, Definition: root.Definition));
			}
		}

		foreach (var node in dependencies.Nodes)
		{
			var graph = node.Graph;
			var identity = graph.Signature.Callable;
			var proof = inspection.FindCheckedProof(graph);
			var source = proof?.Source;

			if (!reachable.Contains(graph))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnreachableGraph, identity, graph));
			}

			if (HasUnissuedSource(source, graph))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnissuedGraph, identity, graph));
			}
			else if (HasWrongTarget(proof!, graph))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.WrongTarget, identity, graph));
			}
			else if (!proof!.MatchesGraph())
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.BackingReceiptMismatch, identity, graph));
			}
			else if (reachable.Contains(graph))
			{
				proofs.Add(proof);
			}

			var wasAdded = byCallable.TryAdd(identity, graph);
			if (!wasAdded)
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.ConflictingGraph, identity, graph));
			}

			// Only inspect the request sequence for an issued graph. A
			// copied or malformed graph has no authority to enumerate
			// executable dependencies in the first place.
			if (source is not null)
			{
				var requests = PreparedDependencyGraph.CaptureRequests(graph);
				InspectRequests(requests, node.Dependencies, PreparedModuleGapKind.DependencyInventoryMismatch, graph);
			}

			foreach (var edge in node.Dependencies)
			{
				InspectEdge(edge, graph);
			}
		}

		InspectRequests(staticRequests, dependencies.StaticRelocations, PreparedModuleGapKind.StaticInventoryMismatch, null);

		foreach (var edge in dependencies.StaticRelocations)
		{
			InspectEdge(edge, null);
		}

		return new PreparedModuleCoverage(proofs.ToImmutable(), gaps.ToImmutable());

		// <summary>
		// Detects root inventory changes before publication comparison so the
		// index-by-index check never reads past either root sequence.
		// </summary>
		bool HasRootInventoryMismatch()
		{
			if (expectedRoots.Length != dependencies.Roots.Length)
				return true;

			for (var index = 0; index < expectedRoots.Length; index++)
			{
				if (!ReferenceEquals(expectedRoots[index].Definition, dependencies.Roots[index].Definition))
					return true;
			}

			return false;
		}

		// <summary>
		// Checks whether the recorded source receipt is absent or belongs to a
		// different revision or signature than the issued graph.
		// </summary>
		bool HasUnissuedSource(HirBody? source, MirBody graph)
		{
			if (source is null)
				return true;

			if (!ReferenceEquals(source.Revision, graph.SourceRevision))
				return true;

			return !ReferenceEquals(source.Signature, graph.Signature);
		}

		// <summary>
		// Checks whether the inspected proof was produced for another target
		// layout or a different native integer width than the requested target.
		// </summary>
		bool HasWrongTarget(PreparedMirProof proof, MirBody graph)
		{
			if (!matchesTarget)
				return true;

			if (!ReferenceEquals(proof.Target, target))
				return true;

			return graph.NativeIntegerBits != target.PointerBytes * 8;
		}

		// <summary>
		// Adds a graph to the reachable set once and queues it for request
		// traversal when it was newly discovered.
		// </summary>
		void Enqueue(MirBody graph)
		{
			var isNewGraph = reachable.Add(graph);
			if (isNewGraph)
			{
				pending.Enqueue(graph);
			}
		}

		// <summary>
		// Checks that the recorded dependency edges match the captured request
		// sequence one-for-one before either side is resolved.
		// </summary>
		bool HasRequestInventoryMismatch(ImmutableArray<PreparedDependency> requests, ImmutableArray<PreparedDependency> edges)
		{
			if (requests.Length != edges.Length)
				return true;

			for (var index = 0; index < requests.Length; index++)
			{
				if (!edges[index].MatchesRequest(requests[index]))
					return true;
			}

			return false;
		}

		// <summary>
		// Records a request inventory mismatch or compares each recorded edge
		// resolution against the resolver outcome for the corresponding request.
		// </summary>
		void InspectRequests(ImmutableArray<PreparedDependency> requests, ImmutableArray<PreparedDependency> edges, PreparedModuleGapKind mismatch, MirBody? owner)
		{
			if (HasRequestInventoryMismatch(requests, edges))
			{
				gaps.Add(new PreparedModuleGap(mismatch, owner?.Signature.Callable, owner));

				return;
			}

			for (var index = 0; index < requests.Length; index++)
			{
				var expected = resolver.Resolve(requests[index]);
				var actual = edges[index];
				if (actual.Resolution != expected.Resolution || !ReferenceEquals(actual.Body, expected.Body))
				{
					gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.DependencyResolutionMismatch, actual.Target, owner, actual));
				}
			}
		}

		// <summary>
		// Maps one recorded edge resolution to its remaining module obligation,
		// if any.
		// </summary>
		void InspectEdge(PreparedDependency edge, MirBody? owner)
		{
			PreparedModuleGapKind? gap = edge.Resolution switch
			{
				PreparedDependencyResolution.LocalMir when IsMissingLocalDependencyGraph(edge)
					=> PreparedModuleGapKind.MissingDependencyGraph,
				PreparedDependencyResolution.LocalMir when !edge.MatchesLocalSignature(edge.Body!.Signature, edge.Body.ConstructorOwner)
					=> PreparedModuleGapKind.CallableMismatch,
				PreparedDependencyResolution.CallableMismatch => PreparedModuleGapKind.CallableMismatch,
				PreparedDependencyResolution.LocalMir or PreparedDependencyResolution.GlobalDefinition => null,
				PreparedDependencyResolution.ExternalDeclaration => PreparedModuleGapKind.ExternalBoundary,
				PreparedDependencyResolution.Indirect => PreparedModuleGapKind.IndirectBoundary,
				PreparedDependencyResolution.GlobalDeclaration => PreparedModuleGapKind.ExternalStorage,
				_ => PreparedModuleGapKind.UnresolvedDependency
			};
			if (gap is { } kind)
			{
				gaps.Add(new PreparedModuleGap(kind, edge.Target, owner, edge));
			}
		}

		// <summary>
		// Checks whether a local dependency names a graph that is missing from
		// the inspected closure or no longer matches its recorded callable.
		// </summary>
		bool IsMissingLocalDependencyGraph(PreparedDependency edge)
		{
			if (edge.Body is not { } body)
				return true;

			if (!nodes.Contains(body))
				return true;

			if (!body.Signature.Callable.Equals(edge.Target))
				return true;

			return inspection.FindCheckedSource(body) is null;
		}
	}
}
