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
	StaticInventoryMismatch,
	DependencyResolutionMismatch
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
	private PreparedModuleCoverage(ImmutableArray<MirBody> checkedGraphs, ImmutableArray<PreparedModuleGap> gaps)
	{
		CheckedGraphs = checkedGraphs;
		Gaps = gaps;
	}

	internal ImmutableArray<MirBody> CheckedGraphs { get; }
	internal ImmutableArray<PreparedModuleGap> Gaps { get; }

	/// <summary>
	/// Preserves absent roots and boundary obligations rather than
	/// manufacturing a successful graph. A receipt belongs to the exact
	/// immutable graph returned after cleanup elaboration and rechecking.
	/// </summary>
	internal static PreparedModuleCoverage Inspect(PreparedDependencyGraph dependencies,
		ImmutableArray<PreparedFunctionBody> definitions, ImmutableArray<PreparedFunctionSignature> signatures,
		ImmutableArray<PreparedGlobalStorage> globals, PreparedMirInspection inspection, TargetContext target)
	{
		var checkedGraphs = ImmutableArray.CreateBuilder<MirBody>();
		var gaps = ImmutableArray.CreateBuilder<PreparedModuleGap>();
		var nodes = dependencies.Nodes.Select(node => node.Graph).ToHashSet<MirBody>(ReferenceEqualityComparer.Instance);
		var byCallable = new Dictionary<TypeIdentity, MirBody>();
		var signatureIdentities = signatures.Where(signature => !signature.IsExternalDeclaration && signature.CallableIdentity is not null)
			.ToLookup(signature => signature.EmissionName, signature => signature.CallableIdentity, StringComparer.Ordinal);

		var resolver = new PreparedDependencyResolver(dependencies.Roots, signatures, globals);
		if (definitions.Length != dependencies.Roots.Length
			|| definitions.Where((definition, index) => !ReferenceEquals(definition, dependencies.Roots[index].Definition)).Any())
			gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.RootInventoryMismatch, null));

		foreach (var root in dependencies.Roots)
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
			var source = inspection.FindCheckedSource(graph);
			if (source is null || !ReferenceEquals(source.Revision, graph.SourceRevision)
				|| !ReferenceEquals(source.Signature, graph.Signature))
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.UnissuedGraph, identity, graph));
			}
			else if (graph.NativeIntegerBits != target.PointerBytes * 8)
			{
				gaps.Add(new PreparedModuleGap(PreparedModuleGapKind.WrongTarget, identity, graph));
			}
			else
			{
				checkedGraphs.Add(graph);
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

		InspectRequests(PreparedDependencyGraph.CaptureStaticRequests(globals, inspection), dependencies.StaticRelocations, PreparedModuleGapKind.StaticInventoryMismatch, null);
		foreach (var edge in dependencies.StaticRelocations)
		{
			InspectEdge(edge, null);
		}

		return new PreparedModuleCoverage(checkedGraphs.ToImmutable(), gaps.ToImmutable());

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
