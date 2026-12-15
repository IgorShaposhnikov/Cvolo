using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis;

internal enum PreparedModuleGapKind
{
	MissingCallableIdentity,
	MissingSignature,
	MissingBody,
	CallableMismatch,
	UnissuedGraph,
	WrongTarget,
	ConflictingGraph,
	UnresolvedDependency,
	MissingDependencyGraph,
	ExternalBoundary,
	IndirectBoundary,
	ExternalStorage,
	DependencyInventoryMismatch,
	RootInventoryMismatch,
	RootPublicationMismatch,
	StaticInventoryMismatch,
	DependencyResolutionMismatch,
	UnreachableGraph,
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
	private PreparedModuleCoverage(ImmutableArray<PreparedMirProof> proofs, ImmutableArray<PreparedModuleGap> gaps)
	{
		Proofs = proofs;
		CheckedGraphs = proofs.Select(proof => proof.Graph).ToImmutableArray();
		Gaps = gaps;
	}

	internal ImmutableArray<PreparedMirProof> Proofs { get; }
	internal ImmutableArray<MirBody> CheckedGraphs { get; }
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
		var nodes = dependencies.Nodes.Select(node => node.Graph).ToHashSet<MirBody>(ReferenceEqualityComparer.Instance);
		var byCallable = new Dictionary<TypeIdentity, MirBody>();
		var signatureIdentities = signatures.Where(signature => !signature.IsExternalDeclaration && signature.CallableIdentity is not null)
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
				Enqueue(graph);
		}

		foreach (var request in staticRequests)
		{
			if (resolver.Resolve(request).Body is { } graph)
				Enqueue(graph);
		}

		// Compute demand from the actual issued graph operands, not from
		// the supplied resolution list. An extra issued graph is not a
		// module member merely because its own body verifies.
		while (pending.TryDequeue(out var graph))
		{
			if (inspection.FindCheckedSource(graph) is null)
				continue;

			foreach (var request in PreparedDependencyGraph.CaptureRequests(graph))
			{
				if (resolver.Resolve(request).Body is { } body)
					Enqueue(body);
			}
		}

		var matchesTarget = ReferenceEquals(inspection.Target, target) && target.IsLayoutSupported;
		if (!matchesTarget)
			gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.WrongTarget, null));

		if (expectedRoots.Length != dependencies.Roots.Length
			|| expectedRoots.Where((root, index) => !ReferenceEquals(root.Definition, dependencies.Roots[index].Definition)).Any())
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
					gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.RootPublicationMismatch, expected.Definition.CallableIdentity,
						actual.Graph, Definition: expected.Definition));
			}
		}

		foreach (var root in expectedRoots)
		{
			var identity = root.Definition.CallableIdentity;
			if (identity is null)
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.MissingCallableIdentity, null, Definition: root.Definition));
			else if (!signatureIdentities[root.Definition.EmissionName].Contains(identity))
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.MissingSignature, identity, Definition: root.Definition));

			if (root.HasCallableMismatch)
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.CallableMismatch, identity, Definition: root.Definition));
			else if (root.Graph is not { } graph)
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.MissingBody, identity, Definition: root.Definition));
			else if (!nodes.Contains(graph) || !ReferenceEquals(root.Hir, inspection.FindCheckedSource(graph)))
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnissuedGraph, identity, graph, Definition: root.Definition));
		}

		foreach (var node in dependencies.Nodes)
		{
			var graph = node.Graph;
			var identity = graph.Signature.Callable;
			var proof = inspection.FindCheckedProof(graph);
			var source = proof?.Source;
			if (!reachable.Contains(graph))
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnreachableGraph, identity, graph));

			if (source is null || !ReferenceEquals(source.Revision, graph.SourceRevision)
				|| !ReferenceEquals(source.Signature, graph.Signature))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnissuedGraph, identity, graph));
			}
			else if (!matchesTarget || !ReferenceEquals(proof!.Target, target) || graph.NativeIntegerBits != target.PointerBytes * 8)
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

			if (!byCallable.TryAdd(identity, graph))
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.ConflictingGraph, identity, graph));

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

		void Enqueue(MirBody graph)
		{
			if (reachable.Add(graph))
				pending.Enqueue(graph);
		}

		void InspectRequests(ImmutableArray<PreparedDependency> requests, ImmutableArray<PreparedDependency> edges, PreparedModuleGapKind mismatch, MirBody? owner)
		{
			if (requests.Length != edges.Length || requests.Where((request, index) => !edges[index].MatchesRequest(request)).Any())
			{
				gaps.Add(new PreparedModuleGap(mismatch, owner?.Signature.Callable, owner));
				return;
			}

			for (var index = 0; index < requests.Length; index++)
			{
				var expected = resolver.Resolve(requests[index]);
				var actual = edges[index];
				if (actual.Resolution != expected.Resolution || !ReferenceEquals(actual.Body, expected.Body))
					gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.DependencyResolutionMismatch, actual.Target, owner, actual));
			}
		}

		void InspectEdge(PreparedDependency edge, MirBody? owner)
		{
			PreparedModuleGapKind? gap = edge.Resolution switch
			{
				PreparedDependencyResolution.LocalMir when edge.Body is not { } body || !nodes.Contains(body)
					|| !body.Signature.Callable.Equals(edge.Target) || inspection.FindCheckedSource(body) is null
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
				gaps.Add(new PreparedModuleGap(kind, edge.Target, owner, edge));
		}
	}
}
