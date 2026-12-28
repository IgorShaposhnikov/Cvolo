using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;

namespace Cvolo.Analysis.Ownership.Liveness;

/// <summary>
/// Identifies one abstract retention participant: an evaluated value, local
/// declaration, storage origin, borrow operation, closure context, parameter,
/// receiver or explicit static origin.
/// </summary>
internal enum RetentionNodeKind
{
	/// <summary>
	/// The node identifies an evaluated MIR value.
	/// </summary>
	Value,

	/// <summary>
	/// The node identifies a local declaration.
	/// </summary>
	Local,

	/// <summary>
	/// The node identifies a storage origin.
	/// </summary>
	Storage,

	/// <summary>
	/// The node identifies a borrow operation.
	/// </summary>
	Borrow,

	/// <summary>
	/// The node identifies a closure environment context.
	/// </summary>
	Context,

	/// <summary>
	/// The node identifies a parameter-derived origin.
	/// </summary>
	Parameter,

	/// <summary>
	/// The node identifies a receiver borrow origin.
	/// </summary>
	Receiver,

	/// <summary>
	/// The node identifies an external backing origin.
	/// </summary>
	Backing,

	/// <summary>
	/// The node identifies an explicit static origin.
	/// </summary>
	Static
}

/// <summary>
/// Stable abstract identity inside a retention graph. A node names an origin or
/// value family; it is never a runtime address.
/// </summary>
internal readonly record struct RetentionNode(RetentionNodeKind Kind, int Ordinal, StorageId? Storage = null)
{
	/// <summary>
	/// Creates an evaluated value node for a MIR value ordinal.
	/// </summary>
	internal static RetentionNode Value(int ordinal)
	{
		return new RetentionNode(RetentionNodeKind.Value, ordinal);
	}

	/// <summary>
	/// Creates a local declaration node from canonical HIR identity.
	/// </summary>
	internal static RetentionNode Local(HirLocalId local)
	{
		return new RetentionNode(RetentionNodeKind.Local, local.Ordinal);
	}

	/// <summary>
	/// Creates a storage-origin node from canonical storage identity.
	/// </summary>
	internal static RetentionNode ForStorage(StorageId storage)
	{
		return new RetentionNode(RetentionNodeKind.Storage, 0, storage);
	}

	/// <summary>
	/// Creates a borrow operation node keyed by its logical site ordinal.
	/// </summary>
	internal static RetentionNode Borrow(int ordinal)
	{
		return new RetentionNode(RetentionNodeKind.Borrow, ordinal);
	}

	/// <summary>
	/// Creates a closure environment context node.
	/// </summary>
	internal static RetentionNode Context(int ordinal)
	{
		return new RetentionNode(RetentionNodeKind.Context, ordinal);
	}

	/// <summary>
	/// Creates a parameter-derived origin node.
	/// </summary>
	internal static RetentionNode Parameter(int ordinal)
	{
		return new RetentionNode(RetentionNodeKind.Parameter, ordinal);
	}

	/// <summary>
	/// Creates a receiver borrow origin node.
	/// </summary>
	internal static RetentionNode Receiver(int ordinal)
	{
		return new RetentionNode(RetentionNodeKind.Receiver, ordinal);
	}

	/// <summary>
	/// Creates an external backing origin node.
	/// </summary>
	internal static RetentionNode Backing(int ordinal)
	{
		return new RetentionNode(RetentionNodeKind.Backing, ordinal);
	}

	/// <summary>
	/// Creates a static, context-free origin node.
	/// </summary>
	internal static RetentionNode Static(int ordinal = 0)
	{
		return new RetentionNode(RetentionNodeKind.Static, ordinal);
	}
}

/// <summary>
/// Edge kinds retained by the directed graph. Use/retention/capability edges
/// carry value dependencies; validity edges independently prove a root.
/// </summary>
internal enum RetentionEdgeKind
{
	/// <summary>
	/// The edge records a direct use dependency.
	/// </summary>
	Use,

	/// <summary>
	/// The edge records a retained lifetime dependency.
	/// </summary>
	Retention,

	/// <summary>
	/// The edge records a capability dependency.
	/// </summary>
	Capability,

	/// <summary>
	/// The edge proves storage validity through a root.
	/// </summary>
	StorageValidity,

	/// <summary>
	/// The edge records a parameter-derived origin dependency.
	/// </summary>
	ParameterDerived
}

/// <summary>
/// Classification of a provenance fact. Unknown and invalid facts never prove
/// escape, aliasing or lifetime safety.
/// </summary>
internal enum ProvenanceClassification
{
	/// <summary>
	/// Provenance is known to be static and dependency free.
	/// </summary>
	KnownStatic,

	/// <summary>
	/// Provenance is known through a complete dependency set.
	/// </summary>
	KnownDependencies,

	/// <summary>
	/// Provenance is unknown and cannot prove safety.
	/// </summary>
	Unknown,

	/// <summary>
	/// Provenance is explicitly invalid.
	/// </summary>
	Invalid
}

/// <summary>
/// Immutable provenance fact for a value or storage node. Dependencies are may
/// dependencies of a complete fact; completeness is required for narrowing.
/// </summary>
internal sealed record ProvenanceFact(
	ProvenanceClassification Classification,
	ImmutableHashSet<RetentionNode> Dependencies,
	bool IsComplete = true,
	bool MayBeExpired = false,
	bool ParameterDerived = false,
	ImmutableDictionary<int, ProvenanceFact>? Components = null)
{
	/// <summary>
	/// Provides a complete fact with no dependencies.
	/// </summary>
	internal static ProvenanceFact Static { get; } = new(
		ProvenanceClassification.KnownStatic,
		ImmutableHashSet<RetentionNode>.Empty);

	/// <summary>
	/// Provides an incomplete unknown fact that cannot prove validity.
	/// </summary>
	internal static ProvenanceFact Unknown { get; } = new(
		ProvenanceClassification.Unknown,
		ImmutableHashSet<RetentionNode>.Empty,
		false);

	/// <summary>
	/// Provides an explicitly invalid fact.
	/// </summary>
	internal static ProvenanceFact Invalid { get; } = new(
		ProvenanceClassification.Invalid,
		ImmutableHashSet<RetentionNode>.Empty,
		false,
		true);

	/// <summary>
	/// Builds a complete dependency fact, collapsing an empty dependency set to <see cref="Static"/>.
	/// </summary>
	internal static ProvenanceFact FromDependencies(
		IEnumerable<RetentionNode> dependencies,
		bool parameterDerived = false)
	{
		var selected = dependencies.ToImmutableHashSet();
		if (selected.IsEmpty)
			return Static;

		return new ProvenanceFact(
			ProvenanceClassification.KnownDependencies,
			selected,
			true,
			false,
			parameterDerived);
	}

	/// <summary>
	/// Builds a variant-aware composite fact from logical ordinals.
	/// </summary>
	internal static ProvenanceFact Composite(
		ImmutableDictionary<int, ProvenanceFact> components,
		bool complete = true)
	{
		var dependencies = components.Values
			.SelectMany(fact => fact.Dependencies)
			.ToImmutableHashSet();
		var allComplete = complete && components.Values.All(IsCompleteKnownFact);
		var expired = components.Values.Any(fact => fact.MayBeExpired);
		var parameterDerived = components.Values.Any(fact => fact.ParameterDerived);
		ProvenanceClassification classification;

		if (!allComplete)
		{
			classification = ProvenanceClassification.Unknown;
		}
		else if (dependencies.IsEmpty && !parameterDerived)
		{
			classification = ProvenanceClassification.KnownStatic;
		}
		else
		{
			classification = ProvenanceClassification.KnownDependencies;
		}

		return new ProvenanceFact(
			classification,
			dependencies,
			allComplete,
			expired,
			parameterDerived,
			components);
	}

	/// <summary>
	/// Returns a conservative join: dependencies union, completeness intersects.
	/// </summary>
	internal ProvenanceFact Join(ProvenanceFact other)
	{
		if (Classification == ProvenanceClassification.Invalid || other.Classification == ProvenanceClassification.Invalid)
		{
			return Invalid;
		}

		var dependencies = Dependencies.Union(other.Dependencies);
		var complete = IsComplete && other.IsComplete;
		var expired = MayBeExpired || other.MayBeExpired;
		var parameterDerived = ParameterDerived || other.ParameterDerived;
		ImmutableDictionary<int, ProvenanceFact>? components = null;

		if (Components is not null || other.Components is not null)
		{
			var keys = (Components?.Keys ?? Enumerable.Empty<int>())
				.Union(other.Components?.Keys ?? Enumerable.Empty<int>());
			components = keys.ToImmutableDictionary(
				key => key,
				key => (Components?.GetValueOrDefault(key) ?? Unknown).Join(
					other.Components?.GetValueOrDefault(key) ?? Unknown));
		}

		if (HasUnknownJoin(this, other, complete))
		{
			return new ProvenanceFact(
				ProvenanceClassification.Unknown,
				dependencies,
				false,
				expired,
				parameterDerived,
				components);
		}

		if (dependencies.IsEmpty && !parameterDerived && components is null)
		{
			return new ProvenanceFact(
				ProvenanceClassification.KnownStatic,
				dependencies,
				true,
				expired,
				false,
				components);
		}

		return new ProvenanceFact(
			ProvenanceClassification.KnownDependencies,
			dependencies,
			complete,
			expired,
			parameterDerived,
			components);
	}

	/// <summary>
	/// Marks the fact expired while preserving known may dependencies.
	/// </summary>
	internal ProvenanceFact WithExpired()
	{
		return this with { MayBeExpired = true };
	}

	/// <summary>
	/// Marks the fact parameter-derived without erasing its origin set.
	/// </summary>
	internal ProvenanceFact AsParameterDerived()
	{
		return this with { ParameterDerived = true };
	}

	/// <summary>
	/// Selects one logical aggregate or variant component.
	/// </summary>
	internal ProvenanceFact Select(int ordinal)
	{
		if (Components is null)
		{
			return ParameterDerived
				? new ProvenanceFact(
					ProvenanceClassification.KnownDependencies,
					Dependencies,
					IsComplete,
					MayBeExpired,
					true)
				: Unknown;
		}

		if (!Components.TryGetValue(ordinal, out var selected))
			return Unknown;

		return selected with
		{
			ParameterDerived = selected.ParameterDerived || ParameterDerived,
			MayBeExpired = selected.MayBeExpired || MayBeExpired,
			IsComplete = selected.IsComplete && IsComplete
		};
	}

	/// <summary>
	/// Indicates whether the fact proves a static, dependency-free origin.
	/// </summary>
	internal bool IsStaticProvenance
	{
		get
		{
			if (Classification != ProvenanceClassification.KnownStatic)
				return false;

			if (!Dependencies.IsEmpty)
				return false;

			if (!IsComplete)
				return false;

			if (MayBeExpired)
				return false;

			return !ParameterDerived;
		}
	}

	/// <summary>
	/// Checks whether one component fact is complete and known.
	/// </summary>
	private static bool IsCompleteKnownFact(ProvenanceFact fact)
	{
		if (!fact.IsComplete)
			return false;

		if (fact.Classification is ProvenanceClassification.Unknown or ProvenanceClassification.Invalid)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Checks whether joined purity is unknown because either side is unknown or the union is incomplete.
	/// </summary>
	private static bool HasUnknownJoin(ProvenanceFact left, ProvenanceFact right, bool complete)
	{
		if (left.Classification == ProvenanceClassification.Unknown)
			return true;

		if (right.Classification == ProvenanceClassification.Unknown)
			return true;

		return !complete;
	}
}

/// <summary>
/// Immutable directed retention graph with dependency closures, cycle-safe
/// validity checks, invalidation and independent root requirements.
/// </summary>
internal sealed class RetentionGraph
{
	private readonly ImmutableDictionary<RetentionNode, ProvenanceFact> _facts;
	private readonly ImmutableDictionary<RetentionNode, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>> _edges;
	private readonly ImmutableHashSet<RetentionNode> _validRoots;

	/// <summary>
	/// Provides the finite domain contract for retention facts and graph traversal.
	/// </summary>
	internal static readonly Cvolo.Analysis.Dataflow.FlowDomainContract Contract = new(
		"retention.graph",
		"RetentionNode facts and directed dependency edges",
		"Dependency-set inclusion with incomplete/expired top",
		"No retained dependencies",
		"Unknown or expired provenance",
		"Union of may-dependencies and intersect completeness",
		"Bind, join, invalidate and storage end",
		"Expired or unknown origins invalidate dependent facts",
		"Borrow liveness, delegate closure and escape consumers",
		"retention.graph.v1");

	/// <summary>
	/// Provides the finite domain contract alias used by checklist evidence.
	/// </summary>
	internal static readonly Cvolo.Analysis.Dataflow.FlowDomainContract FlowContract = Contract;

	/// <summary>
	/// Provides an alias for callers that use the domain naming convention.
	/// </summary>
	internal static readonly Cvolo.Analysis.Dataflow.FlowDomainContract DomainContract = Contract;

	/// <summary>
	/// Creates an immutable graph from already normalized facts, edges, and valid roots.
	/// </summary>
	private RetentionGraph(
		ImmutableDictionary<RetentionNode, ProvenanceFact> facts,
		ImmutableDictionary<RetentionNode, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>> edges,
		ImmutableHashSet<RetentionNode> validRoots)
	{
		_facts = facts;
		_edges = edges;
		_validRoots = validRoots;
	}

	/// <summary>
	/// Provides an empty graph with no nodes or edges.
	/// </summary>
	internal static RetentionGraph Empty { get; } = new(
		ImmutableDictionary<RetentionNode, ProvenanceFact>.Empty,
		ImmutableDictionary<RetentionNode, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>>.Empty,
		ImmutableHashSet<RetentionNode>.Empty);

	/// <summary>
	/// Collects all nodes represented by a fact or edge endpoint.
	/// </summary>
	internal ImmutableHashSet<RetentionNode> Nodes
	{
		get
		{
			var builder = ImmutableHashSet.CreateBuilder<RetentionNode>();

			foreach (var node in _facts.Keys)
			{
				builder.Add(node);
			}

			foreach (var node in _edges.Keys)
			{
				builder.Add(node);
			}

			foreach (var edges in _edges.Values)
			{
				foreach (var edge in edges)
				{
					builder.Add(edge.Target);
				}
			}

			return builder.ToImmutable();
		}
	}

	/// <summary>
	/// Returns the stored fact or explicit unknown for a missing node.
	/// </summary>
	internal ProvenanceFact FactOf(RetentionNode node)
	{
		return _facts.GetValueOrDefault(node, ProvenanceFact.Unknown);
	}

	/// <summary>
	/// Returns the directed edges leaving a node.
	/// </summary>
	internal ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)> EdgesOf(RetentionNode node)
	{
		return _edges.GetValueOrDefault(node, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>.Empty);
	}

	/// <summary>
	/// Binds a fact to a node and records dependency edges. Storage validity can
	/// be marked independently by <see cref="MarkValidRoot"/>.
	/// </summary>
	internal RetentionGraph Bind(
		RetentionNode node,
		ProvenanceFact fact,
		RetentionEdgeKind dependencyKind = RetentionEdgeKind.Retention)
	{
		var edges = _edges;
		var existing = edges.GetValueOrDefault(node, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>.Empty);
		var builder = existing.ToBuilder();

		foreach (var dependency in fact.Dependencies)
		{
			if (!builder.Contains((dependency, dependencyKind)))
			{
				builder.Add((dependency, fact.ParameterDerived ? RetentionEdgeKind.ParameterDerived : dependencyKind));
			}
		}

		edges = edges.SetItem(node, builder.ToImmutable());

		return new RetentionGraph(_facts.SetItem(node, fact), edges, _validRoots);
	}

	/// <summary>
	/// Adds one directed dependency edge without changing facts.
	/// </summary>
	internal RetentionGraph AddEdge(RetentionNode source, RetentionNode target, RetentionEdgeKind kind)
	{
		var existing = _edges.GetValueOrDefault(source, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>.Empty);
		if (existing.Contains((target, kind)))
			return this;

		return new RetentionGraph(_facts, _edges.SetItem(source, existing.Add((target, kind))), _validRoots);
	}

	/// <summary>
	/// Marks a root as independently valid for storage and parameter lifetime checks.
	/// </summary>
	internal RetentionGraph MarkValidRoot(RetentionNode root)
	{
		return new RetentionGraph(_facts, _edges, _validRoots.Add(root));
	}

	/// <summary>
	/// Computes the finite dependency closure of roots. Cycles terminate through
	/// the visited set and still contribute every reachable node.
	/// </summary>
	internal ImmutableHashSet<RetentionNode> RequiredClosure(IEnumerable<RetentionNode> roots)
	{
		return RequiredClosure(roots, out _);
	}

	/// <summary>
	/// Computes the dependency closure together with the edge kinds traversed.
	/// </summary>
	private ImmutableHashSet<RetentionNode> RequiredClosure(
		IEnumerable<RetentionNode> roots,
		out ImmutableHashSet<RetentionEdgeKind> kinds)
	{
		var reached = ImmutableHashSet.CreateBuilder<RetentionNode>();
		var usedKinds = ImmutableHashSet.CreateBuilder<RetentionEdgeKind>();
		var pending = new Queue<RetentionNode>();

		foreach (var root in roots)
		{
			pending.Enqueue(root);
		}

		while (pending.Count > 0)
		{
			var current = pending.Dequeue();
			if (!reached.Add(current))
				continue;

			var fact = FactOf(current);

			foreach (var dependency in fact.Dependencies)
			{
				pending.Enqueue(dependency);
			}

			foreach (var edge in EdgesOf(current))
			{
				usedKinds.Add(edge.Kind);
				pending.Enqueue(edge.Target);
			}
		}

		kinds = usedKinds.ToImmutable();

		return reached.ToImmutable();
	}

	/// <summary>
	/// Validates a root through a cycle-safe dependency traversal. A cycle alone
	/// never proves validity; every dependency must independently validate, be
	/// unexpired and complete, and parameter-derived facts must retain a parameter
	/// origin. Missing or unknown roots fail.
	/// </summary>
	internal bool Validate(RetentionNode root)
	{
		var visiting = new HashSet<RetentionNode>();
		var validated = new HashSet<RetentionNode>();

		return ValidateNode(root);

		// <summary>
		// Validates one dependency node memoizing successful results and rejecting cycles.
		// </summary>
		bool ValidateNode(RetentionNode node)
		{
			if (validated.Contains(node))
				return true;

			if (!visiting.Add(node))
				return false;

			var fact = FactOf(node);
			var valid = ValidateFact(node, fact);
			visiting.Remove(node);

			if (valid)
			{
				validated.Add(node);
			}

			return valid;
		}

		// <summary>
		// Validates one provenance fact and recursively checks its dependency roots.
		// </summary>
		bool ValidateFact(RetentionNode node, ProvenanceFact fact)
		{
			if (!fact.IsComplete || fact.MayBeExpired)
				return false;

			if (fact.Classification == ProvenanceClassification.Invalid)
				return false;

			if (fact.Classification == ProvenanceClassification.Unknown)
				return false;

			if (fact.ParameterDerived)
			{
				if (!fact.Dependencies.Any(dependency => dependency.Kind == RetentionNodeKind.Parameter))
				{
					return false;
				}
			}

			if (fact.Classification == ProvenanceClassification.KnownStatic)
				return _validRoots.Contains(node) || fact.Dependencies.IsEmpty;

			if (fact.Dependencies.IsEmpty)
				return _validRoots.Contains(node);

			foreach (var dependency in fact.Dependencies)
			{
				if (!ValidateNode(dependency))
					return false;
			}

			return true;
		}
	}

	/// <summary>
	/// Validates a node against an explicit valid-root set without mutating the graph.
	/// </summary>
	internal bool Validate(RetentionNode root, IEnumerable<RetentionNode> validRoots)
	{
		var roots = validRoots.ToImmutableHashSet();
		var graph = roots.Aggregate(this, (current, root) => current.MarkValidRoot(root));

		return graph.Validate(root);
	}

	/// <summary>
	/// Invalidates every fact whose dependency closure reaches one of the affected
	/// origins. The fact retains its may dependencies but can no longer prove a
	/// valid future use.
	/// </summary>
	internal RetentionGraph Invalidate(IEnumerable<RetentionNode> affectedOrigins)
	{
		var affected = affectedOrigins.ToImmutableHashSet();
		if (affected.IsEmpty)
			return this;

		var facts = _facts;

		foreach (var pair in _facts)
		{
			if (affected.Contains(pair.Key) || RequiredClosure([pair.Key]).Overlaps(affected))
			{
				if (pair.Value.MayBeExpired)
					continue;

				facts = facts.SetItem(pair.Key, pair.Value.WithExpired());
			}
		}

		return new RetentionGraph(facts, _edges, _validRoots);
	}

	/// <summary>
	/// Invalidates facts depending on storage that has ended.
	/// </summary>
	internal RetentionGraph EndStorage(StorageId storage)
	{
		return Invalidate([RetentionNode.ForStorage(storage)]);
	}

	/// <summary>
	/// Joins two graphs conservatively: facts join, edges and independent valid
	/// roots are unioned.
	/// </summary>
	internal RetentionGraph Join(RetentionGraph other)
	{
		var facts = _facts;

		foreach (var pair in other._facts)
		{
			var joined = facts.TryGetValue(pair.Key, out var prior)
				? prior.Join(pair.Value)
				: pair.Value;
			facts = facts.SetItem(pair.Key, joined);
		}

		var edges = _edges;

		foreach (var pair in other._edges)
		{
			var existing = edges.GetValueOrDefault(pair.Key, ImmutableArray<(RetentionNode Target, RetentionEdgeKind Kind)>.Empty);
			var builder = existing.ToBuilder();

			foreach (var edge in pair.Value)
			{
				if (!builder.Contains(edge))
				{
					builder.Add(edge);
				}
			}

			edges = edges.SetItem(pair.Key, builder.ToImmutable());
		}

		return new RetentionGraph(facts, edges, _validRoots.Union(other._validRoots));
	}

	/// <summary>
	/// Returns whether a value has only static, dependency-free provenance.
	/// </summary>
	internal bool IsProvenanceFree(RetentionNode node)
	{
		return FactOf(node).IsStaticProvenance;
	}

	/// <summary>
	/// Returns whether the fact based at a node retains a parameter origin.
	/// </summary>
	internal bool RetainsParameterOrigin(RetentionNode node)
	{
		return RequiredClosure([node])
			.Any(candidate => candidate.Kind == RetentionNodeKind.Parameter);
	}

	/// <summary>
	/// Returns whether a node has expired or depends on an expired origin.
	/// </summary>
	internal bool IsExpired(RetentionNode node)
	{
		var closure = RequiredClosure([node]);
		if (closure.Any(candidate => FactOf(candidate).MayBeExpired))
			return true;

		return FactOf(node).MayBeExpired;
	}
}

/// <summary>
/// Converts existing MIR origin snapshots into canonical retention graph facts
/// without losing evaluated values, pending capture contexts or expiry.
/// </summary>
internal static class RetentionGraphConversion
{
	/// <summary>
	/// Converts one MIR origin fact to canonical provenance.
	/// </summary>
	internal static ProvenanceFact ToProvenanceFact(MirOriginFact fact)
	{
		if (fact.MayBeExpired)
		{
			var expiredDeps = fact.Roots
				.Select(RetentionNode.Local)
				.ToImmutableHashSet();
			var expired = expiredDeps.IsEmpty ? ProvenanceFact.Unknown : ProvenanceFact.FromDependencies(expiredDeps);

			return expired.WithExpired();
		}

		if (!fact.IsComplete || fact.IsExternalBacking)
			return ProvenanceFact.Unknown;

		if (fact.Components is { } components)
		{
			var converted = components.ToImmutableDictionary(
				pair => pair.Key,
				pair => ToProvenanceFact(pair.Value));
			var result = ProvenanceFact.Composite(converted, fact.IsComplete);

			if (fact.Roots.Any(root => fact.RequiredRoots.Contains(root)))
			{
				var parameterDerived = false;

				return result with { ParameterDerived = parameterDerived };
			}

			return result;
		}

		var dependencies = fact.Roots
			.Select(RetentionNode.Local)
			.ToImmutableHashSet();

		return dependencies.IsEmpty
			? ProvenanceFact.Static
			: ProvenanceFact.FromDependencies(dependencies);
	}

	/// <summary>
	/// Creates a graph snapshot holding converted locals, evaluated values and
	/// pending captures as disjoint node families.
	/// </summary>
	internal static RetentionGraph ToRetentionGraph(MirReferenceOrigins origins)
	{
		var graph = RetentionGraph.Empty;

		foreach (var pair in origins.Locals)
		{
			graph = graph.Bind(RetentionNode.Local(pair.Key), ToProvenanceFact(pair.Value));
		}

		foreach (var pair in origins.Values)
		{
			graph = graph.Bind(RetentionNode.Value(pair.Key.Ordinal), ToProvenanceFact(pair.Value));
		}

		var contextOrdinal = 0;

		foreach (var pair in origins.PendingCaptures)
		{
			graph = graph.Bind(RetentionNode.Context(contextOrdinal), ToProvenanceFact(pair.Value));
			contextOrdinal++;
		}

		return graph;
	}
}
