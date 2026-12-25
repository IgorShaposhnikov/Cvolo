using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Validation result of a transitive implementation dependency closure.
/// </summary>
internal sealed record EffectTrustClosureValidation(bool IsValid, ImmutableArray<string> Errors)
{
	/// <summary>
	/// Throws when the closure has unresolved or mismatched bindings.
	/// </summary>
	internal void RequireValid()
	{
		if (!IsValid)
			throw new InvalidOperationException(string.Join(Environment.NewLine, Errors));
	}
}

/// <summary>
/// Validates that every stronger-than-baseline guarantee edge resolves to an
/// exact dependency binding and that recursively referenced dependencies have
/// closed, consistent proofs. Repeated nodes are traversed once; cycles are
/// accepted only when every edge and node binding in the cycle is closed.
/// </summary>
internal static class EffectTrustClosure
{
	internal static EffectTrustClosureValidation Validate(EffectSubject root,
		IEnumerable<EffectDependencyRecord> dependencies, IEnumerable<EffectDependencyEdge>? rootEdges = null)
	{
		var errors = new List<string>();
		if (root is not { IsClosed: true })
			errors.Add("Effect root subject is not closed.");

		var records = dependencies?.ToArray() ?? [];
		var byPackage = new Dictionary<string, EffectDependencyRecord>(StringComparer.OrdinalIgnoreCase);
		var byKey = new Dictionary<string, EffectDependencyRecord>(StringComparer.Ordinal);
		var bySubject = new Dictionary<string, EffectDependencyRecord>(StringComparer.OrdinalIgnoreCase);
		foreach (var dependency in records)
		{
			if (dependency is not { IsClosed: true })
			{
				errors.Add("Effect dependency record is not closed or has invalid edges.");
				continue;
			}

			if (!byPackage.TryAdd(dependency.PackageId, dependency))
				errors.Add($"Duplicate effect dependency package '{dependency.PackageId}'.");
			if (!byKey.TryAdd(dependency.ClosureKey, dependency))
				errors.Add($"Duplicate effect dependency binding '{dependency.ClosureKey}'.");
			bySubject[dependency.SubjectKey] = dependency;
		}

		var rootEdgeList = rootEdges?.ToArray() ?? [];
		ValidateEdges(root.ImplementationId, rootEdgeList, byPackage, byKey, bySubject, errors);
		foreach (var dependency in records)
		{
			if (dependency is not null && !dependency.DependencyEdges.IsDefault)
				ValidateEdges(dependency.SubjectKey, dependency.DependencyEdges, byPackage, byKey, bySubject, errors);
		}

		if (rootEdgeList.Length > 0)
			ValidateReachability(rootEdgeList, byPackage, byKey, bySubject, errors);

		ValidateStronglyConnectedComponents(records, rootEdgeList, byPackage, byKey, bySubject, errors);

		return new EffectTrustClosureValidation(errors.Count == 0, errors.ToImmutableArray());
	}

	/// <summary>
	/// Computes strongly connected components over reachable dependency edges.
	/// Cycles are traversed once as a group and never accepted as proof unless
	/// every node and edge in the component has a closed binding.
	/// </summary>
	internal static ImmutableArray<ImmutableArray<string>> ComputeStronglyConnectedComponents(
		EffectSubject root, IEnumerable<EffectDependencyRecord> dependencies, IEnumerable<EffectDependencyEdge>? rootEdges = null)
	{
		var records = dependencies?.Where(dependency => dependency is { IsClosed: true }).ToArray() ?? [];
		var byPackage = records.GroupBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
		var byKey = records.ToDictionary(dependency => dependency.ClosureKey, StringComparer.Ordinal);
		var bySubject = records.GroupBy(dependency => dependency.SubjectKey, StringComparer.OrdinalIgnoreCase)
			.Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
		var graph = new Dictionary<string, EffectDependencyRecord>(StringComparer.Ordinal);
		var pending = new Queue<EffectDependencyEdge>(rootEdges ?? []);
		while (pending.TryDequeue(out var edge))
		{
			var target = Resolve(edge.DependencySubject, byPackage, byKey, bySubject);
			if (target is null || !graph.TryAdd(target.ClosureKey, target))
				continue;
			foreach (var nested in target.DependencyEdges)
				pending.Enqueue(nested);
		}

		if (graph.Count == 0 && root is { IsClosed: true } && records.Length == 0)
			return [];

		var index = 0;
		var indices = new Dictionary<string, int>(StringComparer.Ordinal);
		var lowLinks = new Dictionary<string, int>(StringComparer.Ordinal);
		var stack = new Stack<string>();
		var onStack = new HashSet<string>(StringComparer.Ordinal);
		var components = ImmutableArray.CreateBuilder<ImmutableArray<string>>();

		void Visit(string key)
		{
			indices[key] = index;
			lowLinks[key] = index;
			index++;
			stack.Push(key);
			onStack.Add(key);
			var node = graph[key];
			foreach (var edge in node.DependencyEdges)
			{
				var next = Resolve(edge.DependencySubject, byPackage, byKey, bySubject);
				if (next is null || !graph.ContainsKey(next.ClosureKey))
					continue;
				if (!indices.ContainsKey(next.ClosureKey))
				{
					Visit(next.ClosureKey);
					lowLinks[key] = Math.Min(lowLinks[key], lowLinks[next.ClosureKey]);
				}
				else if (onStack.Contains(next.ClosureKey))
				{
					lowLinks[key] = Math.Min(lowLinks[key], indices[next.ClosureKey]);
				}
			}

			if (lowLinks[key] != indices[key])
				return;

			var component = ImmutableArray.CreateBuilder<string>();
			while (stack.TryPop(out var member))
			{
				onStack.Remove(member);
				component.Add(graph[member].SubjectKey);
				if (member == key)
					break;
			}

			components.Add(component.OrderBy(name => name, StringComparer.Ordinal).ToImmutableArray());
		}

		foreach (var key in graph.Keys.OrderBy(name => name, StringComparer.Ordinal))
		{
			if (!indices.ContainsKey(key))
				Visit(key);
		}

		return components.ToImmutable();
	}

	/// <summary>
	/// Validates that every nontrivial SCC has only closed bindings and that a
	/// cycle never produces a proof edge that resolves outside the component.
	/// </summary>
	private static void ValidateStronglyConnectedComponents(EffectDependencyRecord[] records,
		EffectDependencyEdge[] rootEdges,
		Dictionary<string, EffectDependencyRecord> byPackage,
		Dictionary<string, EffectDependencyRecord> byKey,
		Dictionary<string, EffectDependencyRecord> bySubject,
		List<string> errors)
	{
		var rootSubject = new EffectSubject("closure-root", "closure-root", "closure-root");
		var components = ComputeStronglyConnectedComponents(rootSubject, records, rootEdges);
		foreach (var component in components)
		{
			var selfRecursive = component.Length == 1 && records.Any(record =>
				string.Equals(record.SubjectKey, component[0], StringComparison.OrdinalIgnoreCase)
				&& record.DependencyEdges.Any(edge => string.Equals(edge.DependencySubject, component[0], StringComparison.OrdinalIgnoreCase)));
			if (component.Length <= 1 && !selfRecursive)
				continue;

			foreach (var subject in component)
			{
				var record = Resolve(subject, byPackage, byKey, bySubject);
				var closed = record is { IsClosed: true } && record.DependencyEdges.Length > 0
					&& record.DependencyEdges.All(edge => Resolve(edge.DependencySubject, byPackage, byKey, bySubject) is { } target
						&& BindingMatches(edge.ExpectedBinding, target));
				if (!closed)
					errors.Add($"Recursive dependency component containing '{subject}' is not closed.");
			}
		}
	}

	/// <summary>
	/// Resolves one edge subject to its exact dependency record.
	/// </summary>
	private static void ValidateEdges(string owner,
		IReadOnlyList<EffectDependencyEdge> edges,
		Dictionary<string, EffectDependencyRecord> byPackage,
		Dictionary<string, EffectDependencyRecord> byKey,
		Dictionary<string, EffectDependencyRecord> bySubject,
		List<string> errors)
	{
		foreach (var edge in edges)
		{
			if (edge is not { IsClosed: true })
			{
				errors.Add($"Dependency edge on '{owner}' is not closed.");
				continue;
			}

			var target = Resolve(edge.DependencySubject, byPackage, byKey, bySubject);
			if (target is null)
			{
				errors.Add($"Dependency edge on '{owner}' references unresolved subject '{edge.DependencySubject}'.");
				continue;
			}

			if (!BindingMatches(edge.ExpectedBinding, target))
				errors.Add($"Dependency edge on '{owner}' expects binding '{edge.ExpectedBinding}' but resolved '{target.ClosureKey}'.");
		}
	}

	/// <summary>
	/// Traverses the closure from root edges, accepting closed cycles while
	/// rejecting orphan dependencies or cycles whose bindings are incomplete.
	/// </summary>
	private static void ValidateReachability(IReadOnlyList<EffectDependencyEdge> rootEdges,
		Dictionary<string, EffectDependencyRecord> byPackage,
		Dictionary<string, EffectDependencyRecord> byKey,
		Dictionary<string, EffectDependencyRecord> bySubject,
		List<string> errors)
	{
		var visited = new HashSet<string>(StringComparer.Ordinal);
		var active = new HashSet<string>(StringComparer.Ordinal);
		void Visit(EffectDependencyRecord dependency)
		{
			if (active.Contains(dependency.ClosureKey))
			{
				// A visited node in the active path is a cycle. Its closure is
				// already validated as closed and every edge was resolved above;
				// recursion never establishes an effect guarantee by itself.
				return;
			}

			if (!visited.Add(dependency.ClosureKey))
				return;

			active.Add(dependency.ClosureKey);
			foreach (var edge in dependency.DependencyEdges)
			{
				var next = Resolve(edge.DependencySubject, byPackage, byKey, bySubject);
				if (next is null)
				{
					errors.Add($"Recursive dependency '{dependency.SubjectKey}' references unresolved subject '{edge.DependencySubject}'.");
					continue;
				}

				if (!BindingMatches(edge.ExpectedBinding, next))
				{
					errors.Add($"Recursive dependency edge expects binding '{edge.ExpectedBinding}' but resolved '{next.ClosureKey}'.");
					continue;
				}

				Visit(next);
			}

			active.Remove(dependency.ClosureKey);
		}

		foreach (var edge in rootEdges)
		{
			var target = Resolve(edge.DependencySubject, byPackage, byKey, bySubject);
			if (target is not null)
				Visit(target);
		}

		foreach (var dependency in byKey.Values)
		{
			if (!visited.Contains(dependency.ClosureKey))
				errors.Add($"Dependency '{dependency.SubjectKey}' is not bound by the reachable closure.");
		}
	}

	private static EffectDependencyRecord? Resolve(string subject,
		Dictionary<string, EffectDependencyRecord> byPackage,
		Dictionary<string, EffectDependencyRecord> byKey,
		Dictionary<string, EffectDependencyRecord> bySubject)
	{
		if (byKey.TryGetValue(subject, out var exact))
			return exact;
		if (bySubject.TryGetValue(subject, out var byVersion))
			return byVersion;
		if (byPackage.TryGetValue(subject, out var package))
			return package;
		return null;
	}

	private static bool BindingMatches(string expected, EffectDependencyRecord target)
	{
		return string.Equals(expected, target.ClosureKey, StringComparison.Ordinal)
			|| string.Equals(expected, target.ImplementationRevision, StringComparison.Ordinal)
			|| string.Equals(expected, target.SubjectKey + ":" + target.ImplementationRevision, StringComparison.Ordinal);
	}
}
