using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Legality classification for moving or replacing through canonical places.
/// The table consumes normalized owner/resource identity evidence and never
/// derives permission from type compatibility or source spelling alone.
/// </summary>
internal enum OwnershipMoveLegality
{
	/// <summary>
	/// The move or replacement is legal.
	/// </summary>
	Legal,

	/// <summary>
	/// The source and destination denote the same logical place.
	/// </summary>
	SelfOrIdentical,

	/// <summary>
	/// The source and destination have an ancestor-descendant overlap.
	/// </summary>
	AncestorDescendantOverlap,

	/// <summary>
	/// The move overlaps through an unknown alias.
	/// </summary>
	UnknownAliasOverlap,

	/// <summary>
	/// A source ancestor has a user destructor and cannot be partially moved.
	/// </summary>
	DestructorAncestorPartial,

	/// <summary>
	/// The destination place is not stable for the move.
	/// </summary>
	DestinationUnstable,

	/// <summary>
	/// The source owner is not proven live in the domain.
	/// </summary>
	OwnerNotLive
}

/// <summary>
/// Canonical move/replacement legality predicates shared by ownership
/// analysis and cleanup planning.
/// </summary>
internal static class OwnershipMoveRules
{
	/// <summary>
	/// Classifies move or replacement legality from destination, source, and ownership facts.
	/// </summary>
	internal static OwnershipMoveLegality ClassifyMove(
		OwnershipDomainState domain,
		PlaceKey source,
		PlaceKey? destination = null,
		bool sourceAncestorHasUserDestructor = false,
		bool destinationStable = true,
		PlaceOverlapContext? context = null)
	{
		if (!destinationStable)
			return OwnershipMoveLegality.DestinationUnstable;

		if (sourceAncestorHasUserDestructor)
			return OwnershipMoveLegality.DestructorAncestorPartial;

		if (destination is not null)
		{
			var relation = OverlapAnalysis.Relate(destination, source, context);
			if (relation.SameLogicalPlace || relation.MustAlias)
				return OwnershipMoveLegality.SelfOrIdentical;

			if (relation.ContainsLogicalPlace)
				return OwnershipMoveLegality.AncestorDescendantOverlap;

			if (HasUnknownAliasOverlap(context, relation))
				return OwnershipMoveLegality.UnknownAliasOverlap;
		}

		if (domain.IsUnknown || domain.Worlds.IsEmpty)
			return OwnershipMoveLegality.OwnerNotLive;

		return domain.MayBeLive(source)
			? OwnershipMoveLegality.Legal
			: OwnershipMoveLegality.OwnerNotLive;
	}

	/// <summary>
	/// Replacement ordering: the right-hand value is staged before the old
	/// live obligation is destroyed and the new payload installed. A moving
	/// source may not be the destination old owner.
	/// </summary>
	internal static bool RightHandSideStagedBeforeDestruction(PlaceKey source, PlaceKey destination)
	{
		return !OverlapAnalysis.Relate(source, destination).SameLogicalPlace;
	}

	/// <summary>
	/// Checks whether a partial aggregate can be consumed as a whole value under the transfer policy.
	/// </summary>
	internal static bool CanUseWholeValue(PartialAggregateState state, bool approvedPartialOwnerTransfer = false)
	{
		return !PartialStateAnalysis.RequiresWholeValueCompleteness(state, approvedPartialOwnerTransfer);
	}

	/// <summary>
	/// Checks whether alias evidence or relation uncertainty forces conservative unknown-overlap handling.
	/// </summary>
	private static bool HasUnknownAliasOverlap(PlaceOverlapContext? context, PlaceRelation relation)
	{
		if (context is { UnknownAlias: true })
			return true;

		if (relation.IsUnknown)
			return true;

		return relation.Confidence == PlaceOverlapConfidence.Unknown;
	}
}

/// <summary>
/// Outcome of evaluating one ownership read in the canonical domain.
/// </summary>
internal enum OwnershipReadVerdict
{
	/// <summary>
	/// The value is statically proven live in every world.
	/// </summary>
	ProvenLive,

	/// <summary>
	/// The value is statically proven unavailable in every world.
	/// </summary>
	ProvenUnavailable,

	/// <summary>
	/// The read requires a runtime check because worlds disagree or are unknown.
	/// </summary>
	RequiresRuntimeCheck,

	/// <summary>
	/// A move failure is the primary verdict for the read.
	/// </summary>
	MovedPrimary,

	/// <summary>
	/// The value is uninitialized as the primary verdict.
	/// </summary>
	Uninitialized,

	/// <summary>
	/// The active variant does not match the requested variant.
	/// </summary>
	InactiveVariant
}

/// <summary>
/// Diagnostic precedence chosen for a read. Ownership or move failure is
/// primary, suppressing only the duplicate use-of-moved diagnostic at the
/// originating read while retaining independent initialization and active
/// variant failures.
/// </summary>
internal readonly record struct OwnershipDiagnosticSelection(
	OwnershipDiagnosticPriority Primary,
	bool SuppressDuplicateUseOfMoved,
	bool PreserveUninitialized,
	bool PreserveInactiveVariant)
{
	/// <summary>
	/// Indicates whether a primary diagnostic priority was selected.
	/// </summary>
	internal bool HasPrimary => Primary != OwnershipDiagnosticPriority.None;
}

/// <summary>
/// Ordered diagnostic priorities. A move or ownership failure outranks an
/// independent initialization failure, which outranks variant refinement.
/// </summary>
internal enum OwnershipDiagnosticPriority
{
	/// <summary>
	/// No primary diagnostic is selected.
	/// </summary>
	None,

	/// <summary>
	/// The inactive-variant diagnostic has the lowest nonzero priority.
	/// </summary>
	InactiveVariant,

	/// <summary>
	/// The uninitialized-value diagnostic outranks variant refinement.
	/// </summary>
	Uninitialized,

	/// <summary>
	/// The ownership or move diagnostic has the highest priority.
	/// </summary>
	OwnershipMove
}

/// <summary>
/// One correlated ownership cell: availability, owner responsibility,
/// storage validity/generation, and active variant always travel together.
/// </summary>
internal sealed record OwnershipCell(
	AvailabilityFact Availability,
	OwnerState Owner,
	StorageState Storage,
	VariantId? ActiveVariant = null,
	bool Complete = false)
{
	/// <summary>
	/// Indicates whether the cell is both available and held by an owner.
	/// </summary>
	internal bool IsLive => Availability.IsLive && Owner.IsHeld;

	/// <summary>
	/// Indicates whether the cell is unavailable and does not require cleanup.
	/// </summary>
	internal bool IsUnavailable => !Availability.RequiresCleanup && !IsLive;

	/// <summary>
	/// Indicates whether the availability fact requires cleanup.
	/// </summary>
	internal bool RequiresCleanup
	{
		get => Availability.RequiresCleanup;
	}

	/// <summary>
	/// Creates the same cell with updated availability and optional transaction identity.
	/// </summary>
	internal OwnershipCell WithAvailability(Availability value, int? transaction = null)
	{
		return this with { Availability = Availability with { Value = value, Transaction = transaction } };
	}

	/// <summary>
	/// Creates the same cell with updated owner responsibility state.
	/// </summary>
	internal OwnershipCell WithOwner(OwnerState owner)
	{
		return this with { Owner = owner };
	}

	/// <summary>
	/// Creates the same cell with updated storage state.
	/// </summary>
	internal OwnershipCell WithStorage(StorageState storage)
	{
		return this with { Storage = storage };
	}

	/// <summary>
	/// Creates the same cell with updated active variant identity.
	/// </summary>
	internal OwnershipCell WithVariant(VariantId? variant)
	{
		return this with { ActiveVariant = variant };
	}

	/// <summary>
	/// Creates the same cell with an updated completeness marker.
	/// </summary>
	internal OwnershipCell WithComplete(bool complete)
	{
		return this with { Complete = complete };
	}

	/// <summary>
	/// Creates the initial uninitialized cell for a place with optional storage state.
	/// </summary>
	internal static OwnershipCell Initial(PlaceKey place, StorageState? storage = null)
	{
		return new OwnershipCell(
			new AvailabilityFact(
				global::Cvolo.Analysis.Ownership.Availability.Uninitialized,
				place.OwnerId,
				place.ResourceId),
			new OwnerState(
				place.OwnerId,
				OwnerDisposition.Absent,
				place,
				place.ResourceId),
			storage ?? StorageState.NotBegun(place.StorageId));
	}

	/// <summary>
	/// Creates a live correlated cell with owned resource, storage, and optional variant state.
	/// </summary>
	internal static OwnershipCell Live(
		PlaceKey place,
		ResourceId resource,
		int generation = 0,
		VariantId? variant = null)
	{
		return new OwnershipCell(
			new AvailabilityFact(
				global::Cvolo.Analysis.Ownership.Availability.Live,
				place.OwnerId,
				resource),
			OwnerState.Held(place.OwnerId, place, resource),
			StorageState.Valid(place.StorageId, generation),
			variant);
	}
}

/// <summary>
/// One correlated world assignment from canonical logical places to ownership
/// cells. Equality is structural over place identity and cell predicates.
/// </summary>
internal sealed class OwnershipWorld : IEquatable<OwnershipWorld>
{
	private readonly ImmutableDictionary<PlaceKey, OwnershipCell> _cells;

	/// <summary>
	/// Creates an immutable world snapshot over normalized place cells.
	/// </summary>
	private OwnershipWorld(ImmutableDictionary<PlaceKey, OwnershipCell> cells)
	{
		_cells = cells;
	}

	/// <summary>
	/// Provides the empty world with no places.
	/// </summary>
	internal static OwnershipWorld Empty { get; } = new(ImmutableDictionary<PlaceKey, OwnershipCell>.Empty);

	/// <summary>
	/// Gets the immutable place-to-cell map of the world.
	/// </summary>
	internal ImmutableDictionary<PlaceKey, OwnershipCell> Cells
	{
		get => _cells;
	}

	/// <summary>
	/// Gets the number of places assigned in the world.
	/// </summary>
	internal int Count
	{
		get => _cells.Count;
	}

	/// <summary>
	/// Tries to get the cell assigned to a place in the world.
	/// </summary>
	internal bool TryGetCell(PlaceKey place, out OwnershipCell cell)
	{
		return _cells.TryGetValue(place, out cell!);
	}

	/// <summary>
	/// Creates a world with the place assigned to the supplied cell.
	/// </summary>
	internal OwnershipWorld Set(PlaceKey place, OwnershipCell cell)
	{
		return new OwnershipWorld(_cells.SetItem(place, cell));
	}

	/// <summary>
	/// Creates a world without the supplied place assignment.
	/// </summary>
	internal OwnershipWorld Remove(PlaceKey place)
	{
		return new OwnershipWorld(_cells.Remove(place));
	}

	/// <summary>
	/// Creates a world snapshot over a replacement cell map.
	/// </summary>
	internal OwnershipWorld WithCells(ImmutableDictionary<PlaceKey, OwnershipCell> cells)
	{
		return new OwnershipWorld(cells);
	}

	/// <summary>
	/// Compares worlds by place count and structural cell equality.
	/// </summary>
	public bool Equals(OwnershipWorld? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (_cells.Count != other._cells.Count)
			return false;

		foreach (var pair in _cells)
		{
			if (!other._cells.TryGetValue(pair.Key, out var cell) || cell != pair.Value)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Compares this world with another object by structural world equality.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return obj is OwnershipWorld other && Equals(other);
	}

	/// <summary>
	/// Computes a hash code from place keys and their correlated cells.
	/// </summary>
	public override int GetHashCode()
	{
		var hash = new HashCode();

		foreach (var pair in _cells)
		{
			hash.Add(pair.Key);
			hash.Add(pair.Value);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// Finite may-alternative ownership domain over correlated worlds. Joining
/// retains every reachable alternative; strong transfer is permitted only for
/// a proven singleton place whose storage is not an allocation family.
/// </summary>
internal sealed class OwnershipDomainState : IEquatable<OwnershipDomainState>
{
	/// <summary>
	/// Creates a domain state from normalized alternative worlds and its unknown flag.
	/// </summary>
	private OwnershipDomainState(ImmutableArray<OwnershipWorld> worlds, bool isUnknown)
	{
		Worlds = worlds;
		IsUnknown = isUnknown;
	}

	internal static readonly FlowDomainContract Contract = new(
		"ownership.domain.v2",
		"finite correlated worlds over PlaceKey -> availability/owner/resource/storage/variant",
		"may union of complete alternatives; must predicates intersect only equal facts",
		"empty disjunction",
		"unknown alternatives",
		"union of alternative worlds with structural deduplication",
		"initialize, move, replace, destroy, discharge, and active-variant refinement",
		"invalidate overlapping storage predicates and non-equivalent dependencies",
		"OwnershipPass, DefiniteAssignmentAnalyzer, MirArrayStateFlow and cleanup planning",
		"ownership.domain.v2");

	internal static OwnershipDomainState Bottom { get; } = new([], false);

	internal static OwnershipDomainState Unknown { get; } = new([], true);

	internal static OwnershipDomainState Empty { get; } = new([OwnershipWorld.Empty], false);

	internal static FlowDomain<OwnershipDomainState> Domain { get; } = new(
		Contract.Name,
		FlowDirection.Forward,
		FlowLatticeKind.May,
		Bottom,
		Unknown,
		Empty,
		(left, right) => left.Join(right),
		(left, right) => left.Equivalent(right),
		(operation, state) => state,
		(_, state) => state,
		_ => Unknown,
		[],
		FlowTerminationPolicy.Finite,
		Contract.ProofConsumer);

	internal ImmutableArray<OwnershipWorld> Worlds { get; }

	internal bool IsUnknown { get; }

	/// <summary>
	/// Indicates whether the domain is known and contains no alternative worlds.
	/// </summary>
	internal bool IsBottom => !IsUnknown && Worlds.IsEmpty;

	/// <summary>
	/// Gets the number of alternative worlds, or zero for unknown domains.
	/// </summary>
	internal int AlternativeCount => IsUnknown ? 0 : Worlds.Length;

	/// <summary>
	/// Creates a known domain state with one alternative world.
	/// </summary>
	internal static OwnershipDomainState Of(OwnershipWorld world)
	{
		return new OwnershipDomainState([world], false);
	}

	/// <summary>
	/// Creates a known domain state with structural deduplication of alternative worlds.
	/// </summary>
	internal static OwnershipDomainState FromWorlds(IEnumerable<OwnershipWorld> worlds)
	{
		var unique = ImmutableArray.CreateBuilder<OwnershipWorld>();

		foreach (var world in worlds)
		{
			if (!unique.Any(existing => existing.Equals(world)))
			{
				unique.Add(world);
			}
		}

		return new OwnershipDomainState(unique.ToImmutable(), false);
	}

	/// <summary>
	/// Joins two domain states by unioning alternative worlds, with unknown as top.
	/// </summary>
	internal OwnershipDomainState Join(OwnershipDomainState other)
	{
		if (IsUnknown || other.IsUnknown)
			return Unknown;

		if (IsBottom)
			return other;

		if (other.IsBottom)
			return this;

		return FromWorlds(Worlds.Concat(other.Worlds));
	}

	/// <summary>
	/// Must-intersection retains only cells whose complete predicate is
	/// identical on every world of both states. Non-equivalent predicates are
	/// never intersected into a stronger claim.
	/// </summary>
	internal OwnershipDomainState IntersectMust(OwnershipDomainState other)
	{
		if (IsUnknown)
			return other;

		if (other.IsUnknown)
			return this;

		if (IsBottom || other.IsBottom)
			return Bottom;

		var common = new Dictionary<PlaceKey, OwnershipCell>();
		var leftCommon = CommonCells();
		var rightCommon = other.CommonCells();

		foreach (var pair in leftCommon)
		{
			if (rightCommon.TryGetValue(pair.Key, out var cell) && cell == pair.Value)
			{
				common[pair.Key] = cell;
			}
		}

		if (common.Count == 0)
			return Empty;

		return Of(OwnershipWorld.Empty.WithCells(common.ToImmutableDictionary()));
	}

	/// <summary>
	/// Computes the cells present with identical predicates in every alternative world.
	/// </summary>
	internal IReadOnlyDictionary<PlaceKey, OwnershipCell> CommonCells()
	{
		if (IsUnknown || Worlds.IsEmpty)
			return ImmutableDictionary<PlaceKey, OwnershipCell>.Empty;

		var first = Worlds[0];
		var result = new Dictionary<PlaceKey, OwnershipCell>();

		foreach (var pair in first.Cells)
		{
			if (Worlds.All(world => world.TryGetCell(pair.Key, out var cell) && cell == pair.Value))
			{
				result[pair.Key] = pair.Value;
			}
		}

		return result;
	}

	/// <summary>
	/// Tries to get a cell whose predicate is identical in every alternative world.
	/// </summary>
	internal bool TryGetMustCell(PlaceKey place, out OwnershipCell cell)
	{
		if (IsUnknown || Worlds.IsEmpty)
		{
			cell = null!;

			return false;
		}

		if (!Worlds[0].TryGetCell(place, out var candidate))
		{
			cell = null!;

			return false;
		}

		foreach (var world in Worlds)
		{
			if (!world.TryGetCell(place, out var current) || current != candidate)
			{
				cell = null!;

				return false;
			}
		}

		cell = candidate;

		return true;
	}

	/// <summary>
	/// Checks whether a singleton target can receive a strong update in this domain.
	/// </summary>
	internal bool CanProveSingletonTarget(PlaceKey target)
	{
		if (IsUnknown || Worlds.Length != 1)
			return false;

		if (target.StorageId.IsInstanceFamily)
			return false;

		if (Worlds[0].TryGetCell(target, out var existing))
		{
			if (existing.Storage.CanProveStrongUpdate)
				return true;

			return existing.Storage.Validity == StorageValidity.NotBegun;
		}

		return true;
	}

	/// <summary>
	/// Applies an update strongly when the target is provably a singleton and falls back to weak update otherwise.
	/// </summary>
	internal OwnershipDomainState StrongUpdate(
		PlaceKey target,
		Func<OwnershipCell?, OwnershipCell?> update)
	{
		if (IsUnknown)
			return Unknown;

		if (!CanProveSingletonTarget(target))
			return WeakUpdate(target, update);

		var world = Worlds[0];
		world.TryGetCell(target, out var existing);
		var updated = update(existing);
		if (updated is null)
			return Of(world.Remove(target));

		return Of(world.Set(target, updated));
	}

	/// <summary>
	/// Applies an update to every alternative world while preserving may alternatives.
	/// </summary>
	internal OwnershipDomainState WeakUpdate(PlaceKey target, Func<OwnershipCell?, OwnershipCell?> update)
	{
		if (IsUnknown)
			return Unknown;

		var possibilities = new List<OwnershipWorld>();

		if (IsBottom)
		{
			possibilities.Add(OwnershipWorld.Empty);
		}
		else
		{
			possibilities.AddRange(Worlds);
		}

		foreach (var world in possibilities.ToArray())
		{
			world.TryGetCell(target, out var existing);
			var updated = update(existing);
			var next = updated is null ? world.Remove(target) : world.Set(target, updated);
			possibilities.Add(next);
		}

		return FromWorlds(possibilities);
	}

	/// <summary>
	/// Initializes a place to a live cell with the requested generation and variant.
	/// </summary>
	internal OwnershipDomainState Initialize(PlaceKey place, int generation = 0, VariantId? variant = null)
	{
		return StrongUpdate(
			place,
			existing => OwnershipCell.Live(place, place.ResourceId, generation, variant));
	}

	/// <summary>
	/// Reinitializes a place as live with the next resource lineage.
	/// </summary>
	internal OwnershipDomainState Reinitialize(PlaceKey place, int generation = 0, VariantId? variant = null)
	{
		return StrongUpdate(place, BuildReinitializedCell);

		// <summary>
		// Builds the replacement live cell with the next resource lineage for this place.
		// </summary>
		OwnershipCell BuildReinitializedCell(OwnershipCell? existing)
		{
			var resource = existing?.Owner.Resource ?? place.ResourceId;

			return OwnershipCell.Live(place, resource.NextLineage(), generation, variant);
		}
	}

	/// <summary>
	/// Marks a place moved, transfers its owner responsibility, and initializes an optional destination.
	/// </summary>
	internal OwnershipDomainState MarkMoved(PlaceKey place, PlaceKey? destination = null)
	{
		var source = StrongUpdate(place, BuildMovedCell);

		if (destination is null)
			return source;

		return source.Initialize(destination);

		// <summary>
		// Builds the moved cell while transferring its owner responsibility to the destination.
		// </summary>
		OwnershipCell BuildMovedCell(OwnershipCell? existing)
		{
			var current = existing ?? OwnershipCell.Initial(place);
			var owner = current.Owner;
			var resource = owner.Resource ?? place.ResourceId;

			return current
				.WithAvailability(Availability.Moved)
				.WithOwner(OwnerState.Transferred(owner.Owner, destination, resource));
		}
	}

	/// <summary>
	/// Begins a replacement transaction and records pending cleanup ownership for the place.
	/// </summary>
	internal OwnershipDomainState BeginReplacement(PlaceKey place)
	{
		return StrongUpdate(place, BuildReplacementCell);

		// <summary>
		// Builds the pending replacement cell with a transaction and cleanup owner.
		// </summary>
		OwnershipCell BuildReplacementCell(OwnershipCell? existing)
		{
			var current = existing ?? OwnershipCell.Initial(place);
			var resource = current.Owner.Resource ?? place.ResourceId;

			return current
				.WithAvailability(Availability.Replacing, 0)
				.WithOwner(OwnerState.PendingCleanup(current.Owner.Owner, place, 0, resource));
		}
	}

	/// <summary>
	/// Completes a replacement with a live cell using the next resource lineage.
	/// </summary>
	internal OwnershipDomainState CompleteReplacement(PlaceKey place, int generation = 0)
	{
		return StrongUpdate(place, BuildCompletedCell);

		// <summary>
		// Builds the live cell for the completed replacement with a new resource lineage.
		// </summary>
		OwnershipCell BuildCompletedCell(OwnershipCell? existing)
		{
			var old = existing ?? OwnershipCell.Initial(place);
			var resource = (old.Owner.Resource ?? place.ResourceId).NextLineage();

			return OwnershipCell.Live(place, resource, generation);
		}
	}

	/// <summary>
	/// Marks a place destroyed and discharges its owner responsibility.
	/// </summary>
	internal OwnershipDomainState Destroy(PlaceKey place)
	{
		return StrongUpdate(place, existing => BuildDischargedCell(existing, place));
	}

	/// <summary>
	/// Begins a destruction transaction and records pending cleanup ownership for the place.
	/// </summary>
	internal OwnershipDomainState BeginDestruction(PlaceKey place)
	{
		return StrongUpdate(place, BuildDestructionCell);

		// <summary>
		// Builds the pending destruction cell with a transaction and cleanup owner.
		// </summary>
		OwnershipCell BuildDestructionCell(OwnershipCell? existing)
		{
			var current = existing ?? OwnershipCell.Initial(place);
			var resource = current.Owner.Resource ?? place.ResourceId;

			return current
				.WithAvailability(Availability.Destroying, 0)
				.WithOwner(OwnerState.PendingCleanup(current.Owner.Owner, place, 0, resource));
		}
	}

	/// <summary>
	/// Discharges a place as destroyed without requiring the destruction transaction path.
	/// </summary>
	internal OwnershipDomainState Discharge(PlaceKey place)
	{
		return StrongUpdate(place, existing => BuildDischargedCell(existing, place));
	}

	/// <summary>
	/// Sets the active variant on the owner cell and filters out projections incompatible with it.
	/// </summary>
	internal OwnershipDomainState SetActiveVariant(PlaceKey owner, VariantId variant)
	{
		if (IsUnknown)
			return Unknown;

		var worlds = new List<OwnershipWorld>();

		foreach (var world in Worlds)
		{
			world.TryGetCell(owner, out var existing);
			var cell = existing ?? OwnershipCell.Initial(owner);
			var next = world.Set(owner, cell.WithVariant(variant));
			var filtered = next.Cells
				.Where(IsVisibleCell)
				.ToImmutableDictionary();
			worlds.Add(next.WithCells(filtered));
		}

		return FromWorlds(worlds);

		// <summary>
		// Keeps cells that remain visible under the requested active variant.
		// </summary>
		bool IsVisibleCell(KeyValuePair<PlaceKey, OwnershipCell> pair)
		{
			if (pair.Key.ProjectedVariant is null)
				return true;

			if (pair.Key.ProjectedVariant == variant)
				return true;

			return !OverlapAnalysis.Contains(owner, pair.Key);
		}
	}

	/// <summary>
	/// Removes cells invalidated by the given effect from every alternative world.
	/// </summary>
	internal OwnershipDomainState InvalidateOverlapping(PlaceKey effect, PlaceOverlapContext? context = null)
	{
		if (IsUnknown)
			return Unknown;

		var worlds = new List<OwnershipWorld>();

		foreach (var world in Worlds)
		{
			var kept = ImmutableDictionary.CreateBuilder<PlaceKey, OwnershipCell>();

			foreach (var pair in world.Cells)
			{
				if (!OverlapAnalysis.Invalidates(effect, pair.Key, context))
				{
					kept.Add(pair.Key, pair.Value);
				}
			}

			worlds.Add(world.WithCells(kept.ToImmutable()));
		}

		return FromWorlds(worlds);
	}

	/// <summary>
	/// Checks whether the place is live in every alternative world.
	/// </summary>
	internal bool IsDefinitelyLive(PlaceKey place)
	{
		if (IsUnknown || Worlds.IsEmpty)
			return false;

		return Worlds.All(world => world.TryGetCell(place, out var cell) && cell.IsLive);
	}

	/// <summary>
	/// Checks whether the place is live in at least one known alternative world.
	/// </summary>
	internal bool MayBeLive(PlaceKey place)
	{
		if (IsUnknown)
			return false;

		return Worlds.Any(world => world.TryGetCell(place, out var cell) && cell.IsLive);
	}

	/// <summary>
	/// Checks whether the place is unavailable or missing in every alternative world.
	/// </summary>
	internal bool IsDefinitelyUnavailable(PlaceKey place)
	{
		if (IsUnknown || Worlds.IsEmpty)
			return false;

		return Worlds.All(world => !world.TryGetCell(place, out var cell) || cell.IsUnavailable);
	}

	/// <summary>
	/// Checks whether the place may require cleanup in at least one known world.
	/// </summary>
	internal bool MayRequireCleanup(PlaceKey place)
	{
		if (IsUnknown)
			return false;

		return Worlds.Any(world => world.TryGetCell(place, out var cell) && cell.RequiresCleanup);
	}

	/// <summary>
	/// Checks whether the place requires cleanup in every alternative world.
	/// </summary>
	internal bool DefinitelyRequiresCleanup(PlaceKey place)
	{
		if (IsUnknown || Worlds.IsEmpty)
			return false;

		return Worlds.All(world => world.TryGetCell(place, out var cell) && cell.RequiresCleanup);
	}

	/// <summary>
	/// Gets the active variant when the owner has a must cell across all worlds.
	/// </summary>
	internal VariantId? KnownActiveVariant(PlaceKey owner)
	{
		if (!TryGetMustCell(owner, out var cell))
			return null;

		return cell.ActiveVariant;
	}

	/// <summary>
	/// Checks whether every world allows the requested variant for the payload place.
	/// </summary>
	internal bool AllowsVariant(PlaceKey payload, VariantId requested)
	{
		if (IsUnknown)
			return false;

		foreach (var world in Worlds)
		{
			if (world.TryGetCell(payload, out var cell))
			{
				if (cell.ActiveVariant is { } active && active != requested)
					return false;
			}

			if (OverlapAnalysis.Contains(payload, payload))
			{
				if (payload.ProjectedVariant is { } projected && projected != requested)
					return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Evaluates read availability across alternative worlds and returns the consolidated verdict.
	/// </summary>
	internal OwnershipReadVerdict EvaluateRead(
		PlaceKey place,
		VariantId? requestedVariant = null,
		bool fromMove = false)
	{
		if (IsUnknown || Worlds.IsEmpty)
			return OwnershipReadVerdict.RequiresRuntimeCheck;

		var hasMoved = Worlds.Any(world => HasMovedAvailability(world, place));
		if (hasMoved)
		{
			var allMoved = Worlds.All(world => HasMovedAvailability(world, place));

			return allMoved
				? OwnershipReadVerdict.MovedPrimary
				: OwnershipReadVerdict.RequiresRuntimeCheck;
		}

		if (requestedVariant is { } variant)
		{
			var hasConflictingVariant = Worlds.Any(
				world => HasConflictingActiveVariant(world, place, variant));
			if (hasConflictingVariant)
				return OwnershipReadVerdict.InactiveVariant;
		}

		var hasUninitialized = Worlds.Any(world => IsUninitializedOrMissing(world, place));
		if (hasUninitialized)
		{
			var allUninitialized = Worlds.All(world => IsUninitializedOrMissing(world, place));

			return allUninitialized
				? OwnershipReadVerdict.Uninitialized
				: OwnershipReadVerdict.RequiresRuntimeCheck;
		}

		if (Worlds.All(world => IsUnavailableOrMissing(world, place)))
			return OwnershipReadVerdict.ProvenUnavailable;

		return IsDefinitelyLive(place)
			? OwnershipReadVerdict.ProvenLive
			: OwnershipReadVerdict.RequiresRuntimeCheck;
	}

	/// <summary>
	/// Selects the primary diagnostic priority and preserves independent uninitialized or variant failures.
	/// </summary>
	internal OwnershipDiagnosticSelection SelectDiagnostic(
		PlaceKey place,
		VariantId? requestedVariant,
		bool moveOriginated)
	{
		var verdict = EvaluateRead(place, requestedVariant, moveOriginated);
		var hasMovedWorld = Worlds.Any(world => HasMovedAvailability(world, place));
		var hasIndependentUninitialized = HasIndependentUninitialized(verdict, place);
		var hasIndependentVariant = HasIndependentVariant(verdict, place, requestedVariant);
		var primary = hasMovedWorld
			? OwnershipDiagnosticPriority.OwnershipMove
			: verdict switch
			{
				OwnershipReadVerdict.MovedPrimary => OwnershipDiagnosticPriority.OwnershipMove,
				OwnershipReadVerdict.InactiveVariant => OwnershipDiagnosticPriority.InactiveVariant,
				OwnershipReadVerdict.Uninitialized => OwnershipDiagnosticPriority.Uninitialized,
				_ => OwnershipDiagnosticPriority.None
			};

		return new OwnershipDiagnosticSelection(
			primary,
			primary == OwnershipDiagnosticPriority.OwnershipMove && moveOriginated,
			hasIndependentUninitialized && primary != OwnershipDiagnosticPriority.Uninitialized,
			hasIndependentVariant && primary != OwnershipDiagnosticPriority.InactiveVariant);
	}

	/// <summary>
	/// Checks whether two ownership domains carry equivalent alternative worlds.
	/// </summary>
	internal bool Equivalent(OwnershipDomainState other)
	{
		return Equals(other);
	}

	/// <summary>
	/// Compares domain states by unknown flag, world count, and structural world membership.
	/// </summary>
	public bool Equals(OwnershipDomainState? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (IsUnknown != other.IsUnknown || Worlds.Length != other.Worlds.Length)
			return false;

		if (IsUnknown)
			return true;

		foreach (var world in Worlds)
		{
			if (!other.Worlds.Any(candidate => candidate.Equals(world)))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Compares this domain state with another object by value equality.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return obj is OwnershipDomainState other && Equals(other);
	}

	/// <summary>
	/// Computes a hash code consistent with ownership domain state equality.
	/// </summary>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(IsUnknown);

		foreach (var world in Worlds)
		{
			hash.Add(world);
		}

		return hash.ToHashCode();
	}

	/// <summary>
	/// Builds the cell for a destroyed or discharged place while preserving resource ownership history.
	/// </summary>
	private static OwnershipCell BuildDischargedCell(OwnershipCell? existing, PlaceKey place)
	{
		var current = existing ?? OwnershipCell.Initial(place);

		return current with
		{
			Availability = current.Availability with { Value = Availability.Destroyed },
			Owner = OwnerState.Discharged(current.Owner.Owner, place, current.Owner.Resource)
		};
	}

	/// <summary>
	/// Checks whether one world records moved or transitional availability for the place.
	/// </summary>
	private static bool HasMovedAvailability(OwnershipWorld world, PlaceKey place)
	{
		if (!world.TryGetCell(place, out var cell))
			return false;

		return cell.Availability.Value is Availability.Moved
			or Availability.Destroying
			or Availability.Replacing;
	}

	/// <summary>
	/// Checks whether one world records a conflicting active variant for the place.
	/// </summary>
	private static bool HasConflictingActiveVariant(OwnershipWorld world, PlaceKey place, VariantId requested)
	{
		if (!world.TryGetCell(place, out var cell))
			return false;

		if (cell.ActiveVariant is not { } active)
			return false;

		return active != requested;
	}

	/// <summary>
	/// Checks whether one world misses the place or records uninitialized availability.
	/// </summary>
	private static bool IsUninitializedOrMissing(OwnershipWorld world, PlaceKey place)
	{
		if (!world.TryGetCell(place, out var cell))
			return true;

		return cell.Availability.Value == Availability.Uninitialized;
	}

	/// <summary>
	/// Checks whether one world records an uninitialized availability for the place.
	/// </summary>
	private static bool HasRecordedUninitializedAvailability(OwnershipWorld world, PlaceKey place)
	{
		if (!world.TryGetCell(place, out var cell))
			return false;

		return cell.Availability.Value == Availability.Uninitialized;
	}

	/// <summary>
	/// Checks whether one world leaves the place unavailable or missing.
	/// </summary>
	private static bool IsUnavailableOrMissing(OwnershipWorld world, PlaceKey place)
	{
		if (!world.TryGetCell(place, out var cell))
			return true;

		return cell.IsUnavailable;
	}

	/// <summary>
	/// Checks whether an uninitialized read exists independently of the primary verdict.
	/// </summary>
	private bool HasIndependentUninitialized(OwnershipReadVerdict verdict, PlaceKey place)
	{
		if (verdict == OwnershipReadVerdict.Uninitialized)
			return true;

		return Worlds.Any(world => HasRecordedUninitializedAvailability(world, place));
	}

	/// <summary>
	/// Checks whether an inactive-variant read exists independently of the primary verdict.
	/// </summary>
	private bool HasIndependentVariant(
		OwnershipReadVerdict verdict,
		PlaceKey place,
		VariantId? requestedVariant)
	{
		if (verdict == OwnershipReadVerdict.InactiveVariant)
			return true;

		if (requestedVariant is not { } variant)
			return false;

		return Worlds.Any(world => HasConflictingActiveVariant(world, place, variant));
	}
}
