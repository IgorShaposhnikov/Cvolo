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

		return new EffectTrustClosureValidation(errors.Count == 0, errors.ToImmutableArray());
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
