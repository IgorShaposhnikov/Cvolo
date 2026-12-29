using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Tests.MIR;

public sealed class FlowWorklistTests
{
	/// <summary>
	/// A loop must revisit its header after a new incoming alternative.
	/// Missing positions remain unreachable rather than contributing an
	/// artificial reachable empty fact.
	/// </summary>
	[Fact]
	public void PropagationConvergesAcrossBackedge()
	{
		var worklist = new FlowWorklist<int, ImmutableHashSet<int>>((previous, incoming) =>
		{
			var joined = previous.Union(incoming);
			return previous.SetEquals(joined) ? previous : joined;
		});
		Assert.True(worklist.TryPropagate(0, ImmutableHashSet.Create(0)));
		var visits = new List<int>();
		while (worklist.TryDequeue(out var point))
		{
			visits.Add(point);
			var state = worklist.States[point];
			switch (point)
			{
				case 0:
					Assert.True(worklist.TryPropagate(1, state));
					break;

				case 1:
					Assert.True(worklist.TryPropagate(2, state));
					Assert.True(worklist.TryPropagate(3, state));
					break;

				case 2:
					Assert.True(worklist.TryPropagate(1, state.Add(2)));
					break;
			}
		}

		Assert.Equal(new[] { 0, 1, 2, 3, 1, 2, 3 }, visits);
		Assert.True(worklist.States[1].SetEquals(new[] { 0, 2 }));
		Assert.True(worklist.States[3].SetEquals(new[] { 0, 2 }));
		Assert.False(worklist.States.ContainsKey(4));
	}

	/// <summary>
	/// Joins are supplied by the actual domain. Conflicting ownership
	/// invariants cannot publish a silently merged state.
	/// </summary>
	[Fact]
	public void RejectedJoinAndCoalescedSchedulingAreExplicit()
	{
		var worklist = new FlowWorklist<int, ImmutableHashSet<int>>((previous, incoming) =>
			previous.SetEquals(incoming) ? previous : null);
		Assert.True(worklist.TryPropagate(0, ImmutableHashSet.Create(1)));
		Assert.True(worklist.TryPropagate(0, ImmutableHashSet.Create(1)));
		Assert.False(worklist.TryPropagate(0, ImmutableHashSet.Create(2)));
		Assert.True(worklist.TryDequeue(out var point));
		Assert.Equal(0, point);
		Assert.True(worklist.States[point].SetEquals(new[] { 1 }));
		Assert.False(worklist.TryDequeue(out _));
	}
}
