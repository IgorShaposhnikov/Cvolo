namespace Cvolo.Observability;

/// <summary>
/// One closed operation on a single clock domain: intervals from different
/// clock domains are never subtracted from each other.
/// </summary>
/// <param name="OperationId">
/// Unique identifier of the operation.
/// </param>
/// <param name="ParentOperationId">
/// Identifier of the enclosing operation, or null for a root span.
/// </param>
/// <param name="StartTicks">
/// Monotonic start timestamp in the operation's clock domain.
/// </param>
/// <param name="EndTicks">
/// Monotonic end timestamp in the operation's clock domain.
/// </param>
/// <param name="ClockId">
/// Clock domain identifier, when the operation's timing is attributable to one clock.
/// </param>
public readonly record struct OperationInterval(
	string OperationId,
	string? ParentOperationId,
	long StartTicks,
	long EndTicks,
	string? ClockId)
{
	/// <summary>
	/// Non-negative duration of the interval; inverted spans clamp to zero.
	/// </summary>
	public long DurationTicks
	{
		get => Math.Max(0, EndTicks - StartTicks);
	}
}

/// <summary>
/// Timeline math: exclusive time subtracts the *union* of direct
/// children intervals (overlapping siblings never double-count), unattributed time is
/// reported instead of silently assigned, and the critical path follows real parent/child
/// edges — not wall-clock ordering guesses.
/// </summary>
public static class TimelineAnalysis
{
	/// <summary>
	/// Exclusive ticks of <paramref name="span"/>: its duration minus the union of direct
	/// children on the same clock domain, clamped at 0. Children on other clocks or with
	/// invalid edges are ignored for subtraction and reported via <paramref name="ignoredChildren"/>.
	/// </summary>
	public static long ExclusiveTicks(in OperationInterval span, IReadOnlyList<OperationInterval> all, out int ignoredChildren)
	{
		ArgumentNullException.ThrowIfNull(all);
		ignoredChildren = 0;
		var children = new List<(long Start, long End)>();

		foreach (var candidate in all)
		{
			if (!string.Equals(candidate.ParentOperationId, span.OperationId, StringComparison.Ordinal))
				continue;

			if (IsForeignClockDomain(candidate, span))
			{
				// Never subtract across clock domains.
				ignoredChildren++;

				continue;
			}

			if (candidate.EndTicks <= span.StartTicks || candidate.StartTicks >= span.EndTicks)
				continue;

			children.Add((Math.Max(candidate.StartTicks, span.StartTicks), Math.Min(candidate.EndTicks, span.EndTicks)));
		}

		return Math.Max(0, span.DurationTicks - UnionLength(children));
	}

	/// <summary>
	/// Detects children whose non-null clock domain differs from the parent's; unknown
	/// clock ids remain comparable for cross-clock accounting.
	/// </summary>
	private static bool IsForeignClockDomain(in OperationInterval candidate, in OperationInterval span)
	{
		if (candidate.ClockId is null)
			return false;

		if (span.ClockId is null)
			return false;

		return !string.Equals(candidate.ClockId, span.ClockId, StringComparison.Ordinal);
	}

	/// <summary>
	/// Computes exclusive ticks of the span while discarding the ignored-child count.
	/// </summary>
	public static long ExclusiveTicks(in OperationInterval span, IReadOnlyList<OperationInterval> all)
	{
		return ExclusiveTicks(span, all, out _);
	}

	/// <summary>
	/// Counts intervals whose parent id does not exist in the set; they must stay flagged,
	/// never guessed as roots for accounting.
	/// </summary>
	public static int UnattributedCount(IReadOnlyList<OperationInterval> all)
	{
		ArgumentNullException.ThrowIfNull(all);
		var ids = new HashSet<string>(all.Select(interval => interval.OperationId), StringComparer.Ordinal);
		var count = 0;

		foreach (var interval in all)
		{
			if (interval.ParentOperationId is { } parent && !ids.Contains(parent))
			{
				count++;
			}
		}

		return count;
	}

	/// <summary>
	/// Critical path root→leaf: repeatedly follows the child with the latest reachable end
	/// within each parent (ties broken by longer duration, then id), per clock domain of the
	/// starting root. Returns operation ids in path order.
	/// </summary>
	public static IReadOnlyList<string> CriticalPath(IReadOnlyList<OperationInterval> all)
	{
		ArgumentNullException.ThrowIfNull(all);

		if (all.Count == 0)
			return [];

		var children = new Dictionary<string, List<OperationInterval>>(StringComparer.Ordinal);
		var byId = new Dictionary<string, OperationInterval>(StringComparer.Ordinal);

		foreach (var interval in all)
		{
			byId[interval.OperationId] = interval;

			if (interval.ParentOperationId is { } parent)
			{
				if (!children.TryGetValue(parent, out var list))
				{
					children[parent] = list = [];
				}

				list.Add(interval);
			}
		}

		// Roots = intervals without a resolvable parent inside the set.
		var roots = all
			.Where(interval => IsRoot(interval, byId))
			.OrderBy(interval => interval.StartTicks)
			.ToList();

		List<string>? best = null;
		var bestEnd = long.MinValue;

		foreach (var root in roots)
		{
			var chain = LongestChain(root, children);
			var end = byId[chain[^1]].EndTicks;

			if (IsBetterCandidate(best, chain, end, bestEnd))
			{
				best = chain;
				bestEnd = end;
			}
		}

		return best ?? [];
	}

	/// <summary>
	/// Identifies intervals without a resolvable parent in the current set, including
	/// orphaned children whose parent id is missing.
	/// </summary>
	private static bool IsRoot(
		in OperationInterval interval,
		Dictionary<string, OperationInterval> byId)
	{
		if (interval.ParentOperationId is null)
			return true;

		return !byId.ContainsKey(interval.ParentOperationId);
	}

	/// <summary>
	/// Applies the critical-path tie-break: latest end wins, then longer chain; equal
	/// candidates keep the earlier root in iteration order.
	/// </summary>
	private static bool IsBetterCandidate(
		List<string>? best,
		List<string> chain,
		long end,
		long bestEnd)
	{
		if (best is null)
			return true;

		if (end != bestEnd)
			return end > bestEnd;

		return chain.Count > best.Count;
	}

	/// <summary>
	/// Builds the deterministic root-to-leaf chain by repeatedly selecting the latest-ending
	/// child, breaking ties by duration and ordinal id.
	/// </summary>
	private static List<string> LongestChain(in OperationInterval root, Dictionary<string, List<OperationInterval>> children)
	{
		var chain = new List<string> { root.OperationId };
		var current = root;

		while (true)
		{
			if (!children.TryGetValue(current.OperationId, out var childIntervals) || childIntervals.Count == 0)
				break;

			var next = childIntervals
				.OrderByDescending(child => child.EndTicks)
				.ThenByDescending(child => child.DurationTicks)
				.ThenBy(child => child.OperationId, StringComparer.Ordinal)
				.First();
			chain.Add(next.OperationId);
			current = next;
		}

		return chain;
	}

	/// <summary>
	/// Computes the union length of clipped intervals after sorting by start, counting
	/// overlapping intervals once.
	/// </summary>
	private static long UnionLength(List<(long Start, long End)> spans)
	{
		if (spans.Count == 0)
			return 0;

		if (spans.Count == 1)
			return spans[0].End - spans[0].Start;

		spans.Sort((a, b) => a.Start.CompareTo(b.Start));
		long total = 0;
		var (curStart, curEnd) = spans[0];

		for (var i = 1; i < spans.Count; i++)
		{
			var (start, end) = spans[i];

			if (start > curEnd)
			{
				total += curEnd - curStart;
				curStart = start;
				curEnd = end;
			}
			else if (end > curEnd)
			{
				curEnd = end;
			}
		}

		total += curEnd - curStart;

		return total;
	}
}
