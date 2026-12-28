using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Physical discriminator representation for one verified switch. Enum
/// aliases use ordered comparisons rather than duplicate LLVM switch cases.
/// A borrowed subject observes the original storage exactly once.
/// </summary>
internal enum MirPhysicalDiscriminatorKind
{
	/// <summary>
	/// Discriminates an enum value by its underlying integral bits.
	/// </summary>
	Enum,

	/// <summary>
	/// Discriminates a tagged value by its variant ordinal.
	/// </summary>
	Tagged,

	/// <summary>
	/// Discriminates a nullable reference option by its payload presence.
	/// </summary>
	NullableReference
}

/// <summary>
/// Retains the original edge object, including arguments and cleanup.
/// Constant bits belong to the already selected logical variant ordinal.
/// </summary>
internal sealed record MirPhysicalSwitchArm(MirSwitchCase Case, ulong Bits);

/// <summary>
/// Physical discriminator capture for one verified MIR switch and its
/// resolved arms.
/// </summary>
internal sealed class MirPhysicalSwitch
{
	/// <summary>
	/// Stores the captured switch representation and decides whether duplicate
	/// enum bits require ordered comparisons.
	/// </summary>
	private MirPhysicalSwitch(MirSwitch source, MirPhysicalDiscriminatorKind kind, bool borrowed,
		ImmutableArray<MirPhysicalSwitchArm> arms)
	{
		Source = source;
		Kind = kind;
		Borrowed = borrowed;
		Arms = arms;
		RequiresOrderedComparison = NeedsOrderedComparison(kind, arms);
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
	/// Selects only physical representations implemented by the consumer.
	/// Structural verification remains responsible for the selected subject,
	/// scope, payload promotion, exhaustiveness and cleanup proof.
	/// </summary>
	internal static bool TryCapture(MirBody graph, MirSwitch source, out MirPhysicalSwitch result)
	{
		result = null!;

		if (source.Subject.Block.Ordinal < 0 || source.Subject.Block.Ordinal >= graph.Blocks.Length)
			return false;

		if (source.Subject.Ordinal < 0)
			return false;

		var subjectBlock = graph.Blocks[source.Subject.Block.Ordinal];
		if (source.Subject.Ordinal >= subjectBlock.Instructions.Length)
			return false;

		if (subjectBlock.Instructions[source.Subject.Ordinal] is not MirValueInstruction subject)
			return false;

		if (!Equals(MirTypeContracts.PatternOwner(subject.Type, graph.StorageShapes), source.Owner))
			return false;

		if (source.Cases.IsDefault)
			return false;

		var variantOrdinalCount = source.Cases
			.Select(arm => arm.VariantOrdinal)
			.Distinct()
			.Count();
		if (variantOrdinalCount != source.Cases.Length)
			return false;

		var targetCount = source.Cases
			.Select(arm => arm.Edge.Target)
			.Append(source.Otherwise.Target)
			.Distinct()
			.Count();
		if (targetCount != source.Cases.Length + 1)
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

		var armsBuilder = ImmutableArray.CreateBuilder<MirPhysicalSwitchArm>(source.Cases.Length);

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
				if (arm.VariantOrdinal is < 0 or > byte.MaxValue)
					return false;

				if (MirTypeContracts.VariantPayload(source.Owner, arm.VariantOrdinal, graph.StorageShapes) is null)
					return false;

				bits = (ulong)arm.VariantOrdinal;
			}

			armsBuilder.Add(new MirPhysicalSwitchArm(arm, bits));
		}

		result = new MirPhysicalSwitch(
			source,
			kind.Value,
			!subject.Type.Equals(source.Owner),
			armsBuilder.ToImmutable());

		return true;
	}

	/// <summary>
	/// Chooses whether duplicate enum bit values require ordered comparisons
	/// instead of a physical switch table.
	/// </summary>
	private static bool NeedsOrderedComparison(MirPhysicalDiscriminatorKind kind,
		ImmutableArray<MirPhysicalSwitchArm> arms)
	{
		if (kind != MirPhysicalDiscriminatorKind.Enum)
			return false;

		var distinctBitCount = arms
			.Select(arm => arm.Bits)
			.Distinct()
			.Count();

		return distinctBitCount != arms.Length;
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
	/// <summary>
	/// Stores the admitted graph, its captured switches, and its physical edge
	/// inventory.
	/// </summary>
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

	/// <summary>
	/// Captures the physical switch discriminators and edge placements for one
	/// admitted graph, rejecting incomplete switch or edge contracts.
	/// </summary>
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
				var isUniqueTarget = targets.Add(edge.Target);
				if (!isUniqueTarget)
					throw new InvalidOperationException("Physical edge identity requires a unique target within each source block.");

				edges.Add(new MirPhysicalEdge(block.Id, edge, ordered || !edge.CleanupOperations.IsEmpty));
			}
		}

		return new MirPhysicalControlPlan(graph, switches.ToImmutable(), edges.ToImmutable());
	}

	/// <summary>
	/// Validates exact graph, switch and edge identities without creating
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
				if (actual.Source != block.Id)
					return false;

				if (!ReferenceEquals(actual.Edge, edge))
					return false;

				if (actual.RequiresBlock != (ordered || !edge.CleanupOperations.IsEmpty))
					return false;
			}
		}

		return edgeIndex == Edges.Length && switchCount == Switches.Count;
	}
}
