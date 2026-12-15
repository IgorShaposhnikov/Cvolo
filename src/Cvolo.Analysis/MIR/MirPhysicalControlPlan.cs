using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Physical discriminator representation for one verified switch. Enum
/// aliases use ordered comparisons rather than duplicate LLVM switch cases.
/// A borrowed subject observes the original storage exactly once.
/// </summary>
internal enum MirPhysicalDiscriminatorKind
{
	Enum,
	Tagged,
	NullableReference
}

/// <summary>
/// Retain the original edge object, including arguments and cleanup.
/// Constant bits belong to the already selected logical variant ordinal.
/// </summary>
internal sealed record MirPhysicalSwitchArm(MirSwitchCase Case, ulong Bits);

internal sealed class MirPhysicalSwitch
{
	private MirPhysicalSwitch(MirSwitch source, MirPhysicalDiscriminatorKind kind, bool borrowed,
		ImmutableArray<MirPhysicalSwitchArm> arms)
	{
		Source = source;
		Kind = kind;
		Borrowed = borrowed;
		Arms = arms;
		RequiresOrderedComparison = kind == MirPhysicalDiscriminatorKind.Enum
			&& arms.Select(arm => arm.Bits).Distinct().Count() != arms.Length;
	}

	internal MirSwitch Source { get; }
	internal MirPhysicalDiscriminatorKind Kind { get; }
	internal bool Borrowed { get; }
	internal ImmutableArray<MirPhysicalSwitchArm> Arms { get; }

	/// <summary>
	/// Every logical edge is retained even when its case is shadowed by
	/// an earlier alias. LLVM's optimizer may remove the unreachable arm.
	/// </summary>
	internal bool RequiresOrderedComparison { get; }

	/// <summary>
	/// Select only physical representations implemented by the consumer.
	/// Structural verification remains responsible for the selected subject,
	/// scope, payload promotion, exhaustiveness and cleanup proof.
	/// </summary>
	internal static bool TryCapture(MirBody graph, MirSwitch source, out MirPhysicalSwitch result)
	{
		result = null!;
		if (source.Subject.Block.Ordinal < 0 || source.Subject.Block.Ordinal >= graph.Blocks.Length
			|| source.Subject.Ordinal < 0 || source.Subject.Ordinal >= graph.Blocks[source.Subject.Block.Ordinal].Instructions.Length
			|| graph.Blocks[source.Subject.Block.Ordinal].Instructions[source.Subject.Ordinal] is not MirValueInstruction subject
			|| !Equals(MirTypeContracts.PatternOwner(subject.Type, graph.StorageShapes), source.Owner)
			|| source.Cases.IsDefault
			|| source.Cases.Select(arm => arm.VariantOrdinal).Distinct().Count() != source.Cases.Length
			|| source.Cases.Select(arm => arm.Edge.Target).Append(source.Otherwise.Target).Distinct().Count() != source.Cases.Length + 1)
			return false;

		var shape = graph.StorageShapes.GetValueOrDefault(source.Owner);
		var kind = shape switch
		{
			HirEnumShape => MirPhysicalDiscriminatorKind.Enum,
			HirOptionShape { IsNpo: true } => MirPhysicalDiscriminatorKind.NullableReference,
			HirOptionShape or HirResultShape or HirUnionShape => MirPhysicalDiscriminatorKind.Tagged,
			_ => (MirPhysicalDiscriminatorKind?)null
		};
		if (kind is null)
			return false;

		var arms = ImmutableArray.CreateBuilder<MirPhysicalSwitchArm>(source.Cases.Length);
		foreach (var arm in source.Cases)
		{
			ulong bits;
			if (shape is HirEnumShape enumeration)
			{
				if (arm.VariantOrdinal < 0 || arm.VariantOrdinal >= enumeration.Values.Length)
					return false;

				bits = unchecked((ulong)enumeration.Values[arm.VariantOrdinal]);
			}
			else
			{
				if (arm.VariantOrdinal is < 0 or > byte.MaxValue
					|| MirTypeContracts.VariantPayload(source.Owner, arm.VariantOrdinal, graph.StorageShapes) is null)
					return false;

				bits = (ulong)arm.VariantOrdinal;
			}

			arms.Add(new MirPhysicalSwitchArm(arm, bits));
		}

		result = new MirPhysicalSwitch(source, kind.Value, !subject.Type.Equals(source.Owner), arms.ToImmutable());
		return true;
	}
}

/// <summary>
/// One exact outgoing MIR edge and its physical placement contract.
/// A separate block is required for cleanup or for an ordered comparison
/// whose actual predecessor differs from the source MIR block.
/// </summary>
internal sealed record MirPhysicalEdge(MirBlockId Source, MirEdge Edge, bool RequiresBlock);

/// <summary>
/// Physical control-flow inventory for the exact admitted graph. Both
/// edge execution and phi construction consume this same inventory;
/// there is no independently selected native edge or cleanup route.
/// </summary>
internal sealed class MirPhysicalControlPlan
{
	private MirPhysicalControlPlan(MirBody graph, ImmutableDictionary<MirSwitch, MirPhysicalSwitch> switches,
		ImmutableArray<MirPhysicalEdge> edges)
	{
		Graph = graph;
		Switches = switches;
		Edges = edges;
	}

	internal MirBody Graph { get; }
	internal ImmutableDictionary<MirSwitch, MirPhysicalSwitch> Switches { get; }
	internal ImmutableArray<MirPhysicalEdge> Edges { get; }

	internal static MirPhysicalControlPlan Capture(MirBody graph)
	{
		var switches = ImmutableDictionary.CreateBuilder<MirSwitch, MirPhysicalSwitch>(ReferenceEqualityComparer.Instance);
		var edges = ImmutableArray.CreateBuilder<MirPhysicalEdge>();
		foreach (var block in graph.Blocks)
		{
			var ordered = false;
			if (block.Terminator is MirSwitch dispatch)
			{
				if (!MirPhysicalSwitch.TryCapture(graph, dispatch, out var selected))
					throw new InvalidOperationException("MIR switch has no exact physical discriminator contract.");

				switches.Add(dispatch, selected);
				ordered = selected.RequiresOrderedComparison;
			}

			var targets = new HashSet<MirBlockId>();
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!targets.Add(edge.Target))
					throw new InvalidOperationException("Physical edge identity requires a unique target within each source block.");

				edges.Add(new MirPhysicalEdge(block.Id, edge, ordered || !edge.CleanupOperations.IsEmpty));
			}
		}

		return new MirPhysicalControlPlan(graph, switches.ToImmutable(), edges.ToImmutable());
	}

	/// <summary>
	/// Validate exact graph, switch and edge identities without creating
	/// replacement control flow or recomputing semantic selection.
	/// </summary>
	internal bool MatchesGraph(MirBody graph)
	{
		if (!ReferenceEquals(Graph, graph))
			return false;

		var edgeIndex = 0;
		var switchCount = 0;
		foreach (var block in graph.Blocks)
		{
			var ordered = false;
			if (block.Terminator is MirSwitch dispatch)
			{
				if (!Switches.TryGetValue(dispatch, out var selected) || !ReferenceEquals(selected.Source, dispatch))
					return false;

				ordered = selected.RequiresOrderedComparison;
				switchCount++;
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (edgeIndex >= Edges.Length)
					return false;

				var actual = Edges[edgeIndex++];
				if (actual.Source != block.Id || !ReferenceEquals(actual.Edge, edge)
					|| actual.RequiresBlock != (ordered || !edge.CleanupOperations.IsEmpty))
					return false;
			}
		}

		return edgeIndex == Edges.Length && switchCount == Switches.Count;
	}
}
