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
	Legal,
	SelfOrIdentical,
	AncestorDescendantOverlap,
	UnknownAliasOverlap,
	DestructorAncestorPartial,
	DestinationUnstable,
	OwnerNotLive
}

/// <summary>
/// Canonical move/replacement legality predicates shared by ownership
/// analysis and cleanup planning.
/// </summary>
internal static class OwnershipMoveRules
{
	internal static OwnershipMoveLegality ClassifyMove(OwnershipDomainState domain, PlaceKey source,
		PlaceKey? destination = null, bool sourceAncestorHasUserDestructor = false,
		bool destinationStable = true, PlaceOverlapContext? context = null)
	{
		if (!destinationStable)
		{
			return OwnershipMoveLegality.DestinationUnstable;
		}

		if (sourceAncestorHasUserDestructor)
		{
			return OwnershipMoveLegality.DestructorAncestorPartial;
		}

		if (destination is not null)
		{
			var relation = OverlapAnalysis.Relate(destination, source, context);
			if (relation.SameLogicalPlace || relation.MustAlias)
			{
				return OwnershipMoveLegality.SelfOrIdentical;
			}

			if (relation.ContainsLogicalPlace)
			{
				return OwnershipMoveLegality.AncestorDescendantOverlap;
			}

			if (context is { UnknownAlias: true } || relation.IsUnknown
				|| relation.Confidence == PlaceOverlapConfidence.Unknown)
			{
				return OwnershipMoveLegality.UnknownAliasOverlap;
			}
		}

		if (domain.IsUnknown || domain.Worlds.IsEmpty)
		{
			return OwnershipMoveLegality.OwnerNotLive;
		}

		return domain.MayBeLive(source) ? OwnershipMoveLegality.Legal : OwnershipMoveLegality.OwnerNotLive;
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

	internal static bool CanUseWholeValue(PartialAggregateState state, bool approvedPartialOwnerTransfer = false)
	{
		return !PartialStateAnalysis.RequiresWholeValueCompleteness(state, approvedPartialOwnerTransfer);
	}
}

/// <summary>
/// Outcome of evaluating one ownership read in the canonical domain.
/// </summary>
internal enum OwnershipReadVerdict
{
	ProvenLive,
	ProvenUnavailable,
	RequiresRuntimeCheck,
	MovedPrimary,
	Uninitialized,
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
	internal bool HasPrimary => Primary != OwnershipDiagnosticPriority.None;
}

/// <summary>
/// Ordered diagnostic priorities. A move or ownership failure outranks an
/// independent initialization failure, which outranks variant refinement.
/// </summary>
internal enum OwnershipDiagnosticPriority
{
	None,
	InactiveVariant,
	Uninitialized,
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
	internal bool IsLive => Availability.IsLive && Owner.IsHeld;

	internal bool IsUnavailable => !Availability.RequiresCleanup && !IsLive;

	internal bool RequiresCleanup => Availability.RequiresCleanup;

	internal OwnershipCell WithAvailability(Availability value, int? transaction = null)
	{
		return this with { Availability = Availability with { Value = value, Transaction = transaction } };
	}

	internal OwnershipCell WithOwner(OwnerState owner)
	{
		return this with { Owner = owner };
	}

	internal OwnershipCell WithStorage(StorageState storage)
	{
		return this with { Storage = storage };
	}

	internal OwnershipCell WithVariant(VariantId? variant)
	{
		return this with { ActiveVariant = variant };
	}

	internal OwnershipCell WithComplete(bool complete)
	{
		return this with { Complete = complete };
	}

	internal static OwnershipCell Initial(PlaceKey place, StorageState? storage = null)
	{
		return new OwnershipCell(
			new AvailabilityFact(global::Cvolo.Analysis.Ownership.Availability.Uninitialized, place.OwnerId, place.ResourceId),
			new OwnerState(place.OwnerId, OwnerDisposition.Absent, place, place.ResourceId),
			storage ?? StorageState.NotBegun(place.StorageId));
	}

	internal static OwnershipCell Live(PlaceKey place, ResourceId resource, int generation = 0,
		VariantId? variant = null)
	{
		return new OwnershipCell(
			new AvailabilityFact(global::Cvolo.Analysis.Ownership.Availability.Live, place.OwnerId, resource),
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

	private OwnershipWorld(ImmutableDictionary<PlaceKey, OwnershipCell> cells)
	{
		_cells = cells;
	}

	internal static OwnershipWorld Empty { get; } = new(ImmutableDictionary<PlaceKey, OwnershipCell>.Empty);

	internal ImmutableDictionary<PlaceKey, OwnershipCell> Cells => _cells;

	internal int Count => _cells.Count;

	internal bool TryGetCell(PlaceKey place, out OwnershipCell cell)
	{
		return _cells.TryGetValue(place, out cell!);
	}

	internal OwnershipWorld Set(PlaceKey place, OwnershipCell cell)
	{
		return new OwnershipWorld(_cells.SetItem(place, cell));
	}

	internal OwnershipWorld Remove(PlaceKey place)
	{
		return new OwnershipWorld(_cells.Remove(place));
	}

	internal OwnershipWorld WithCells(ImmutableDictionary<PlaceKey, OwnershipCell> cells)
	{
		return new OwnershipWorld(cells);
	}

	public bool Equals(OwnershipWorld? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		if (_cells.Count != other._cells.Count)
		{
			return false;
		}

		foreach (var pair in _cells)
		{
			if (!other._cells.TryGetValue(pair.Key, out var value) || value != pair.Value)
			{
				return false;
			}
		}

		return true;
	}

	public override bool Equals(object? obj)
	{
		return obj is OwnershipWorld other && Equals(other);
	}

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

	internal bool IsBottom => !IsUnknown && Worlds.IsEmpty;

	internal int AlternativeCount => IsUnknown ? 0 : Worlds.Length;

	internal static OwnershipDomainState Of(OwnershipWorld world)
	{
		return new OwnershipDomainState([world], false);
	}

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

	internal OwnershipDomainState Join(OwnershipDomainState other)
	{
		if (IsUnknown || other.IsUnknown)
		{
			return Unknown;
		}

		if (IsBottom)
		{
			return other;
		}

		if (other.IsBottom)
		{
			return this;
		}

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
		{
			return other;
		}

		if (other.IsUnknown)
		{
			return this;
		}

		if (IsBottom || other.IsBottom)
		{
			return Bottom;
		}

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
		{
			return Empty;
		}

		return Of(OwnershipWorld.Empty.WithCells(common.ToImmutableDictionary()));
	}

	internal IReadOnlyDictionary<PlaceKey, OwnershipCell> CommonCells()
	{
		if (IsUnknown || Worlds.IsEmpty)
		{
			return ImmutableDictionary<PlaceKey, OwnershipCell>.Empty;
		}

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

	internal bool CanProveSingletonTarget(PlaceKey target)
	{
		if (IsUnknown || Worlds.Length != 1)
		{
			return false;
		}

		if (target.StorageId.IsInstanceFamily)
		{
			return false;
		}

		if (Worlds[0].TryGetCell(target, out var existing))
		{
			return existing.Storage.CanProveStrongUpdate
				|| existing.Storage.Validity == StorageValidity.NotBegun;
		}

		return true;
	}

	internal OwnershipDomainState StrongUpdate(PlaceKey target, Func<OwnershipCell?, OwnershipCell?> update)
	{
		if (IsUnknown)
		{
			return Unknown;
		}

		if (!CanProveSingletonTarget(target))
		{
			return WeakUpdate(target, update);
		}

		var world = Worlds[0];
		world.TryGetCell(target, out var existing);
		var updated = update(existing);
		if (updated is null)
		{
			return Of(world.Remove(target));
		}

		return Of(world.Set(target, updated));
	}

	internal OwnershipDomainState WeakUpdate(PlaceKey target, Func<OwnershipCell?, OwnershipCell?> update)
	{
		if (IsUnknown)
		{
			return Unknown;
		}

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

	internal OwnershipDomainState Initialize(PlaceKey place, int generation = 0, VariantId? variant = null)
	{
		return StrongUpdate(place, _ => OwnershipCell.Live(place, place.ResourceId, generation, variant));
	}

	internal OwnershipDomainState Reinitialize(PlaceKey place, int generation = 0, VariantId? variant = null)
	{
		return StrongUpdate(place, existing =>
		{
			var resource = existing?.Owner.Resource ?? place.ResourceId;
			return OwnershipCell.Live(place, resource.NextLineage(), generation, variant);
		});
	}

	internal OwnershipDomainState MarkMoved(PlaceKey place, PlaceKey? destination = null)
	{
		var source = StrongUpdate(place, existing =>
		{
			var current = existing ?? OwnershipCell.Initial(place);
			var owner = current.Owner;
			var resource = owner.Resource ?? place.ResourceId;
			return current
				.WithAvailability(Availability.Moved)
				.WithOwner(OwnerState.Transferred(owner.Owner, destination, resource));
		});

		if (destination is null)
		{
			return source;
		}

		return source.Initialize(destination);
	}

	internal OwnershipDomainState BeginReplacement(PlaceKey place)
	{
		return StrongUpdate(place, existing =>
		{
			var current = existing ?? OwnershipCell.Initial(place);
			var resource = current.Owner.Resource ?? place.ResourceId;
			return current
				.WithAvailability(Availability.Replacing, 0)
				.WithOwner(OwnerState.PendingCleanup(current.Owner.Owner, place, 0, resource));
		});
	}

	internal OwnershipDomainState CompleteReplacement(PlaceKey place, int generation = 0)
	{
		return StrongUpdate(place, existing =>
		{
			var old = existing ?? OwnershipCell.Initial(place);
			var resource = (old.Owner.Resource ?? place.ResourceId).NextLineage();
			return OwnershipCell.Live(place, resource, generation);
		});
	}

	internal OwnershipDomainState Destroy(PlaceKey place)
	{
		return StrongUpdate(place, existing =>
		{
			var current = existing ?? OwnershipCell.Initial(place);
			return current with
			{
				Availability = current.Availability with { Value = Availability.Destroyed },
				Owner = OwnerState.Discharged(current.Owner.Owner, place, current.Owner.Resource)
			};
		});
	}

	internal OwnershipDomainState BeginDestruction(PlaceKey place)
	{
		return StrongUpdate(place, existing =>
		{
			var current = existing ?? OwnershipCell.Initial(place);
			var resource = current.Owner.Resource ?? place.ResourceId;
			return current
				.WithAvailability(Availability.Destroying, 0)
				.WithOwner(OwnerState.PendingCleanup(current.Owner.Owner, place, 0, resource));
		});
	}

	internal OwnershipDomainState Discharge(PlaceKey place)
	{
		return StrongUpdate(place, existing =>
		{
			var current = existing ?? OwnershipCell.Initial(place);
			return current with
			{
				Availability = current.Availability with { Value = Availability.Destroyed },
				Owner = OwnerState.Discharged(current.Owner.Owner, place, current.Owner.Resource)
			};
		});
	}

	internal OwnershipDomainState SetActiveVariant(PlaceKey owner, VariantId variant)
	{
		if (IsUnknown)
		{
			return Unknown;
		}

		var worlds = new List<OwnershipWorld>();
		foreach (var world in Worlds)
		{
			world.TryGetCell(owner, out var existing);
			var cell = existing ?? OwnershipCell.Initial(owner);
			var next = world.Set(owner, cell.WithVariant(variant));
			var filtered = next.Cells
				.Where(pair => pair.Key.ProjectedVariant is null || pair.Key.ProjectedVariant == variant
					|| !OverlapAnalysis.Contains(owner, pair.Key))
				.ToImmutableDictionary();
			worlds.Add(next.WithCells(filtered));
		}

		return FromWorlds(worlds);
	}

	internal OwnershipDomainState InvalidateOverlapping(PlaceKey effect, PlaceOverlapContext? context = null)
	{
		if (IsUnknown)
		{
			return Unknown;
		}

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

	internal bool IsDefinitelyLive(PlaceKey place)
	{
		if (IsUnknown || Worlds.IsEmpty)
		{
			return false;
		}

		return Worlds.All(world => world.TryGetCell(place, out var cell) && cell.IsLive);
	}

	internal bool MayBeLive(PlaceKey place)
	{
		return !IsUnknown && Worlds.Any(world => world.TryGetCell(place, out var cell) && cell.IsLive);
	}

	internal bool IsDefinitelyUnavailable(PlaceKey place)
	{
		if (IsUnknown || Worlds.IsEmpty)
		{
			return false;
		}

		return Worlds.All(world => !world.TryGetCell(place, out var cell) || cell.IsUnavailable);
	}

	internal bool MayRequireCleanup(PlaceKey place)
	{
		return !IsUnknown && Worlds.Any(world => world.TryGetCell(place, out var cell) && cell.RequiresCleanup);
	}

	internal bool DefinitelyRequiresCleanup(PlaceKey place)
	{
		if (IsUnknown || Worlds.IsEmpty)
		{
			return false;
		}

		return Worlds.All(world => world.TryGetCell(place, out var cell) && cell.RequiresCleanup);
	}

	internal VariantId? KnownActiveVariant(PlaceKey owner)
	{
		if (!TryGetMustCell(owner, out var cell))
		{
			return null;
		}

		return cell.ActiveVariant;
	}

	internal bool AllowsVariant(PlaceKey payload, VariantId requested)
	{
		if (IsUnknown)
		{
			return false;
		}

		foreach (var world in Worlds)
		{
			if (world.TryGetCell(payload, out var cell) && cell.ActiveVariant is { } active && active != requested)
			{
				return false;
			}

			if (OverlapAnalysis.Contains(payload, payload) && payload.ProjectedVariant is { } projected
				&& projected != requested)
			{
				return false;
			}
		}

		return true;
	}

	internal OwnershipReadVerdict EvaluateRead(PlaceKey place, VariantId? requestedVariant = null, bool fromMove = false)
	{
		if (IsUnknown || Worlds.IsEmpty)
		{
			return OwnershipReadVerdict.RequiresRuntimeCheck;
		}

		var hasMoved = Worlds.Any(world => world.TryGetCell(place, out var cell)
			&& cell.Availability.Value is Availability.Moved or Availability.Destroying or Availability.Replacing);
		if (hasMoved)
		{
			var allMoved = Worlds.All(world => world.TryGetCell(place, out var cell)
				&& cell.Availability.Value is Availability.Moved or Availability.Destroying or Availability.Replacing);
			return allMoved ? OwnershipReadVerdict.MovedPrimary : OwnershipReadVerdict.RequiresRuntimeCheck;
		}

		if (requestedVariant is { } variant && Worlds.Any(world => world.TryGetCell(place, out var cell)
			&& cell.ActiveVariant is { } active && active != variant))
		{
			return OwnershipReadVerdict.InactiveVariant;
		}

		if (Worlds.Any(world => !world.TryGetCell(place, out var cell) || cell.Availability.Value == Availability.Uninitialized))
		{
			return Worlds.All(world => !world.TryGetCell(place, out var cell) || cell.Availability.Value == Availability.Uninitialized)
				? OwnershipReadVerdict.Uninitialized
				: OwnershipReadVerdict.RequiresRuntimeCheck;
		}

		if (Worlds.All(world => !world.TryGetCell(place, out var cell) || cell.IsUnavailable))
		{
			return OwnershipReadVerdict.ProvenUnavailable;
		}

		return IsDefinitelyLive(place) ? OwnershipReadVerdict.ProvenLive : OwnershipReadVerdict.RequiresRuntimeCheck;
	}

	internal OwnershipDiagnosticSelection SelectDiagnostic(PlaceKey place, VariantId? requestedVariant, bool moveOriginated)
	{
		var verdict = EvaluateRead(place, requestedVariant, moveOriginated);
		var hasMovedWorld = Worlds.Any(world => world.TryGetCell(place, out var cell)
			&& cell.Availability.Value is Availability.Moved or Availability.Destroying or Availability.Replacing);
		var hasIndependentUninitialized = verdict == OwnershipReadVerdict.Uninitialized
			|| Worlds.Any(world => world.TryGetCell(place, out var cell)
				&& cell.Availability.Value == Availability.Uninitialized);
		var hasIndependentVariant = verdict == OwnershipReadVerdict.InactiveVariant
			|| requestedVariant is { } variant && Worlds.Any(world => world.TryGetCell(place, out var cell)
				&& cell.ActiveVariant is { } active && active != variant);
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

	internal bool Equivalent(OwnershipDomainState other)
	{
		return Equals(other);
	}

	public bool Equals(OwnershipDomainState? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		if (IsUnknown != other.IsUnknown || Worlds.Length != other.Worlds.Length)
		{
			return false;
		}

		if (IsUnknown)
		{
			return true;
		}

		return Worlds.All(world => other.Worlds.Any(candidate => candidate.Equals(world)));
	}

	public override bool Equals(object? obj)
	{
		return obj is OwnershipDomainState other && Equals(other);
	}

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
}
