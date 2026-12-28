using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Known possible local dependencies survive a join with an opaque origin.
/// Completeness is required for narrowing an effect; expiration is a
/// separate may fact and cannot be erased by a new storage activation.
/// </summary>
internal sealed record MirOriginFact(ImmutableHashSet<HirLocalId> Roots, bool IsComplete = true, bool MayBeExpired = false)
{
	/// <summary>
	/// Declares the finite may-origin domain and its conservative top.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"mir.reference-origins",
		"MirOriginFact and MirReferenceOrigins snapshots",
		"May-origin sets with completeness, expiration, direct-loan and component proof ordered by information",
		"Empty complete independent origin",
		"Unknown incomplete origin",
		"Join of roots, required roots, completeness, expiration and loan alternatives",
		"Storage end, snapshot capture and place read/write transfer",
		"Invalidate completeness and direct-loan proof on opaque effects",
		"MirArrayStateFlow and MirOwnershipFlowFacts consumers",
		"mir.reference-origins.v1");

	/// <summary>
	/// Origin with no known roots and unknown completeness.
	/// </summary>
	internal static MirOriginFact Unknown
	{
		get => new(ImmutableHashSet<HirLocalId>.Empty, false);
	}

	/// <summary>
	/// Complete origin with no backing dependencies.
	/// </summary>
	internal static MirOriginFact Independent
	{
		get => new(ImmutableHashSet<HirLocalId>.Empty);
	}

	/// <summary>
	/// Unknown local provenance whose backing is proved external to the callable.
	/// </summary>
	internal static MirOriginFact External
	{
		get => Unknown with { HasCompleteBackingOrigins = true };
	}

	/// <summary>
	/// All callable-local backing dependencies are accounted for. An incoming
	/// reference or internal global borrow can supply this narrower proof
	/// without supplying an exhaustive alias target set.
	/// </summary>
	internal bool HasCompleteBackingOrigins { get; init; } = IsComplete;

	/// <summary>
	/// A reference can originate outside the callable without identifying
	/// its exact alias target. Unknown, expired and mixed local/external
	/// alternatives cannot establish the absence of local dependencies.
	/// </summary>
	internal bool IsExternalBacking
	{
		get
		{
			if (!HasCompleteBackingOrigins || IsComplete || MayBeExpired)
			{
				return false;
			}

			return Roots.IsEmpty && RequiredRoots.IsEmpty;
		}
	}

	/// <summary>
	/// Dependencies retained on every represented alternative, rather
	/// than the union of possible dependencies. Exact backing transfer
	/// requires both sets to agree with the selected allocation set.
	/// </summary>
	internal ImmutableHashSet<HirLocalId> RequiredRoots { get; init; } = IsComplete ? Roots : ImmutableHashSet<HirLocalId>.Empty;

	/// <summary>
	/// A single evaluated direct borrow site, retained only when all
	/// incoming facts agree. A possible origin is not a loan identity.
	/// Indirect projection and storage expiration invalidate this proof.
	/// </summary>
	internal MirValueId? DirectLoan { get; init; }

	/// <summary>
	/// Exhaustive alternative direct borrow sites for a leaf handle.
	/// These are candidate recipes, not a singleton evaluated loan.
	/// A missing or opaque alternative removes this path evidence.
	/// </summary>
	internal ImmutableHashSet<MirValueId> AlternativeLoans { get; init; } = ImmutableHashSet<MirValueId>.Empty;

	/// <summary>
	/// Evaluated direct loan sites represented by this origin fact.
	/// </summary>
	internal ImmutableHashSet<MirValueId> LoanSites
	{
		get => DirectLoan is { } direct ? ImmutableHashSet.Create(direct) : AlternativeLoans;
	}

	/// <summary>
	/// Removes both singleton and alternative direct loan evidence.
	/// </summary>
	internal MirOriginFact WithoutLoanSites()
	{
		return this with { DirectLoan = null, AlternativeLoans = ImmutableHashSet<MirValueId>.Empty };
	}

	/// <summary>
	/// A composite retains logical field, element or variant identities.
	/// Its summary is used only for whole-value retention, never as an
	/// exact referent of a particular selected component.
	/// </summary>
	internal ImmutableDictionary<int, MirOriginFact>? Components { get; init; }

	/// <summary>
	/// Possible dependencies that could not be attributed to a logical
	/// component. These may facts survive projection and partial writes,
	/// but never establish a complete target set or a direct loan.
	/// </summary>
	private MirOriginFact? Unprojected { get; init; }

	/// <summary>
	/// Forms a complete or partial composite origin from its logical components.
	/// </summary>
	internal static MirOriginFact Composite(ImmutableDictionary<int, MirOriginFact> components, bool complete = true)
	{
		return Composite(components, complete, null);
	}

	/// <summary>
	/// Combines component facts and optional unattributed dependencies while preserving completeness domains.
	/// </summary>
	private static MirOriginFact Composite(ImmutableDictionary<int, MirOriginFact> components, bool complete, MirOriginFact? unprojected,
		bool? backingComplete = null)
	{
		if (unprojected is { Roots.IsEmpty: true, MayBeExpired: false })
		{
			unprojected = null;
		}

		var roots = components.Values
			.SelectMany(fact => fact.Roots)
			.ToImmutableHashSet();
		if (unprojected is not null)
		{
			roots = roots.Union(unprojected.Roots);
		}

		var isComplete = complete && unprojected is null && components.Values.All(fact => fact.IsComplete);
		var mayBeExpired = components.Values.Any(fact => fact.MayBeExpired) || unprojected?.MayBeExpired == true;
		var hasCompleteBackingOrigins = (backingComplete ?? complete) && unprojected is null
			&& components.Values.All(fact => fact.HasCompleteBackingOrigins);
		var requiredRoots = components.Values
			.SelectMany(fact => fact.RequiredRoots)
			.ToImmutableHashSet();

		return new MirOriginFact(roots, isComplete, mayBeExpired)
		{
			Components = components,
			Unprojected = unprojected,
			HasCompleteBackingOrigins = hasCompleteBackingOrigins,
			RequiredRoots = requiredRoots
		};
	}

	/// <summary>
	/// A known inactive tagged variant has no retained value. Record its
	/// absence rather than confusing it with an unknown active payload.
	/// The discriminator and payload access still require MIR guards.
	/// </summary>
	internal static MirOriginFact Tagged(HirStorageShape? shape, int active, MirOriginFact payload)
	{
		IEnumerable<int> ordinals = shape switch
		{
			HirOptionShape option => [option.SomeOrdinal, option.NoneOrdinal],
			HirResultShape result => [result.Ok.Ordinal, result.Err.Ordinal],
			HirUnionShape union => Enumerable.Range(0, union.Variants.Length),
			_ => []
		};
		var components = ordinals.ToImmutableDictionary(ordinal => ordinal,
			ordinal => ordinal == active ? payload : Independent);
		if (!components.ContainsKey(active))
		{
			return Unknown;
		}

		return Composite(components);
	}

	/// <summary>
	/// Resolves one logical component, treating an absent component as unknown.
	/// </summary>
	private MirOriginFact Component(int ordinal)
	{
		return Components?.GetValueOrDefault(ordinal) ?? Unknown;
	}

	/// <summary>
	/// Selects one logical component and joins any unattributed dependencies.
	/// </summary>
	internal MirOriginFact Select(int ordinal)
	{
		if (IsExternalBacking && Components is null)
		{
			return External;
		}

		var component = Component(ordinal);
		var unprojected = Unattributed();
		if (unprojected is null)
		{
			return component;
		}

		return component.Join(unprojected);
	}

	/// <summary>
	/// Returns dependency facts that cannot be attributed to a specific component.
	/// </summary>
	private MirOriginFact? Unattributed()
	{
		if (Components is not null)
		{
			return Unprojected;
		}

		if (Roots.IsEmpty && !MayBeExpired)
		{
			return null;
		}

		return new MirOriginFact(Roots, false, MayBeExpired);
	}

	/// <summary>
	/// Joins two origins conservatively while retaining only common must facts.
	/// </summary>
	internal MirOriginFact Join(MirOriginFact other)
	{
		if (Components is not null || other.Components is not null)
		{
			var keys = (Components?.Keys ?? Enumerable.Empty<int>()).Union(other.Components?.Keys ?? Enumerable.Empty<int>());
			var components = keys.ToImmutableDictionary(key => key, key => Component(key).Join(other.Component(key)));
			var left = Unattributed();
			var right = other.Unattributed();
			var unprojected = left ?? right;

			if (left is not null && right is not null)
			{
				unprojected = left.Join(right);
			}

			return Composite(components, IsComplete && other.IsComplete, unprojected,
				HasCompleteBackingOrigins && other.HasCompleteBackingOrigins) with
			{
				RequiredRoots = RequiredRoots.Intersect(other.RequiredRoots)
			};
		}

		var complete = IsComplete && other.IsComplete;
		var expired = MayBeExpired || other.MayBeExpired;
		MirValueId? direct = null;

		if (complete && !expired && DirectLoan == other.DirectLoan)
		{
			direct = DirectLoan;
		}

		var alternatives = ImmutableHashSet<MirValueId>.Empty;

		if (direct is null && complete && !expired)
		{
			if (!LoanSites.IsEmpty && !other.LoanSites.IsEmpty)
			{
				alternatives = LoanSites.Union(other.LoanSites);
			}
		}

		return new MirOriginFact(Roots.Union(other.Roots), complete, expired)
		{
			DirectLoan = direct,
			AlternativeLoans = alternatives,
			HasCompleteBackingOrigins = HasCompleteBackingOrigins && other.HasCompleteBackingOrigins,
			RequiredRoots = RequiredRoots.Intersect(other.RequiredRoots)
		};
	}

	/// <summary>
	/// Select a typed path through a retained value. A dynamic index
	/// joins the selected suffix of each represented element, not the
	/// unrelated sibling fields of the enclosing aggregate.
	/// </summary>
	internal MirOriginFact SelectPath(ImmutableArray<MirLogicalProjection> path, int index = 0)
	{
		if (index == path.Length)
		{
			return this;
		}

		var projection = path[index];
		if (projection.Kind != MirProjectionKind.DynamicIndex)
		{
			return Select(projection.Ordinal).SelectPath(path, index + 1);
		}

		if (IsExternalBacking && Components is null)
		{
			return External;
		}

		if (projection.Extent is not > 0 || Components is null)
		{
			return new MirOriginFact(Roots, false, MayBeExpired);
		}

		MirOriginFact? result = null;

		foreach (var ordinal in Components.Keys)
		{
			if (ordinal < 0 || ordinal >= projection.Extent.Value)
			{
				continue;
			}

			var selected = Select(ordinal).SelectPath(path, index + 1);

			if (result is null)
			{
				result = selected;
			}
			else
			{
				result = result.Join(selected);
			}
		}

		if (HasCompleteElementDomain(projection))
		{
			return result ?? Unknown;
		}

		// Missing elements or unattributed dependencies cannot establish
		// complete selection. Preserve all possible roots of that region.
		var unknown = new MirOriginFact(Roots, false, MayBeExpired);

		if (result is null)
		{
			return unknown;
		}

		return result.Join(unknown);
	}

	/// <summary>
	/// A finite domain is complete only if every logical ordinal is
	/// represented and no unattributed facts remain. Check the existing
	/// keys rather than allocating a table proportional to array extent.
	/// </summary>
	private bool HasCompleteElementDomain(MirLogicalProjection projection)
	{
		if (projection.Extent is not > 0 || Components is not { } components)
		{
			return false;
		}

		if (components.Count != projection.Extent.Value || Unprojected is not null)
		{
			return false;
		}

		return components.Keys.All(ordinal => ordinal >= 0 && ordinal < projection.Extent.Value);
	}

	/// <summary>
	/// Updates only the selected direct logical component. An unknown
	/// enclosing value cannot establish completeness of its siblings.
	/// </summary>
	internal MirOriginFact Replace(ImmutableArray<MirLogicalProjection> path, int index, MirOriginFact value)
	{
		if (index == path.Length)
		{
			return value;
		}

		var ordinal = path[index].Ordinal;
		var components = Components ?? ImmutableDictionary<int, MirOriginFact>.Empty;

		return Composite(components.SetItem(ordinal, Component(ordinal).Replace(path, index + 1, value)), IsComplete, Unattributed(),
			HasCompleteBackingOrigins);
	}

	/// <summary>
	/// Retains possible old and new dependencies when a write may select
	/// this component. Unknown paths never establish a must dependency.
	/// </summary>
	internal MirOriginFact WeakReplace(ImmutableArray<MirLogicalProjection> path, int index, MirOriginFact value)
	{
		if (index == path.Length)
		{
			return Join(value);
		}

		if (path[index].Kind == MirProjectionKind.DynamicIndex)
		{
			var components = Components ?? ImmutableDictionary<int, MirOriginFact>.Empty;
			var updated = components.ToImmutableDictionary(pair => pair.Key,
				pair => pair.Value.WeakReplace(path, index + 1, value));

			if (HasCompleteElementDomain(path[index]))
			{
				return Composite(updated, IsComplete, null, HasCompleteBackingOrigins);
			}

			// Sparse or unknown elements may also be selected. Keep the
			// new dependency without inventing a particular element.
			var incoming = new MirOriginFact(value.Roots, false, value.MayBeExpired);
			var previous = Unattributed();

			return Composite(updated, false, previous is null ? incoming : previous.Join(incoming));
		}

		var ordinal = path[index].Ordinal;
		var fields = Components ?? ImmutableDictionary<int, MirOriginFact>.Empty;

		return Composite(fields.SetItem(ordinal, Component(ordinal).WeakReplace(path, index + 1, value)), IsComplete, Unattributed(),
			HasCompleteBackingOrigins);
	}

	/// <summary>
	/// A write with no exact logical path can affect any component.
	/// Preserve old may dependencies and the possible incoming value,
	/// but discard exact identity and must-retention evidence.
	/// </summary>
	internal MirOriginFact HavocWrite(MirOriginFact value)
	{
		return Join(new MirOriginFact(value.Roots, false, value.MayBeExpired));
	}

	/// <summary>
	/// A possible write invalidates the must and exact-path evidence,
	/// not the possibility that the old handle remains in storage.
	/// Preserve structured may dependencies and expiry across effects.
	/// </summary>
	internal MirOriginFact ForgetContents()
	{
		return Join(Unknown);
	}

	/// <summary>
	/// Ends storage roots and marks references to ended stack storage as expired.
	/// </summary>
	internal MirOriginFact EndStorage(ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded)
	{
		if (!Roots.Overlaps(ended))
		{
			return this;
		}

		if (Components is not null)
		{
			var components = Components.ToImmutableDictionary(
				pair => pair.Key,
				pair => pair.Value.EndStorage(ended, stackEnded));

			return Composite(components, IsComplete, Unprojected?.EndStorage(ended, stackEnded), HasCompleteBackingOrigins) with
			{
				RequiredRoots = RequiredRoots.Except(ended)
			};
		}

		// An actual backing release expires a reference just as ending
		// stack storage does. A lexical slot ending without a proved
		// release only removes the corresponding local identity.
		return new MirOriginFact(Roots.Except(ended), false, MayBeExpired || Roots.Overlaps(stackEnded))
		{
			RequiredRoots = RequiredRoots.Except(ended)
		};
	}

	/// <summary>
	/// Substitutes a checked return summary's formal reference roots
	/// with actual evaluated caller facts. A formal dependency is not
	/// a caller-local identity or an exact evaluated loan site. Preserve
	/// the separate may/must and backing-completeness domains and the
	/// selected result components without granting any new alias proof.
	/// </summary>
	internal MirOriginFact SubstituteParameters(Func<HirLocalId, MirOriginFact> actual)
	{
		var origins = Roots.ToDictionary(root => root, actual);
		var roots = origins.Values
			.SelectMany(fact => fact.Roots)
			.ToImmutableHashSet();
		var required = RequiredRoots
			.SelectMany(root => origins[root].RequiredRoots)
			.ToImmutableHashSet();
		var complete = IsComplete && origins.Values.All(fact => fact.IsComplete);
		var backingComplete = HasCompleteBackingOrigins && origins.Values.All(fact => fact.HasCompleteBackingOrigins);
		var expired = MayBeExpired || origins.Values.Any(fact => fact.MayBeExpired);

		if (Components is { } components)
		{
			var substituted = components.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.SubstituteParameters(actual));

			return Composite(substituted, complete, Unprojected?.SubstituteParameters(actual), backingComplete) with
			{
				Roots = roots,
				RequiredRoots = required,
				MayBeExpired = expired
			};
		}

		return new MirOriginFact(roots, complete, expired)
		{
			HasCompleteBackingOrigins = backingComplete,
			RequiredRoots = required
		};
	}

	/// <summary>
	/// Checks structural equivalence of every origin fact field and component.
	/// </summary>
	internal bool Equivalent(MirOriginFact other)
	{
		if (IsComplete != other.IsComplete || HasCompleteBackingOrigins != other.HasCompleteBackingOrigins)
		{
			return false;
		}

		if (MayBeExpired != other.MayBeExpired || DirectLoan != other.DirectLoan)
		{
			return false;
		}

		if (!AlternativeLoans.SetEquals(other.AlternativeLoans) || !Roots.SetEquals(other.Roots))
		{
			return false;
		}

		if (!RequiredRoots.SetEquals(other.RequiredRoots))
		{
			return false;
		}

		if (Unprojected is { } unprojected)
		{
			if (other.Unprojected is not { } otherUnprojected || !unprojected.Equivalent(otherUnprojected))
			{
				return false;
			}
		}
		else if (other.Unprojected is not null)
		{
			return false;
		}

		if (Components is null || other.Components is null)
		{
			return Components is null && other.Components is null;
		}

		if (Components.Count != other.Components.Count)
		{
			return false;
		}

		return Components.All(pair => other.Components.TryGetValue(pair.Key, out var fact) && pair.Value.Equivalent(fact));
	}
}

/// <summary>
/// Finite origin facts for evaluated safe reference and slice values.
/// A missing fact is unknown, including external and opaque call results.
/// Known roots are logical storage dependencies, not precise projections.
/// </summary>
internal sealed record MirReferenceOrigins(
	ImmutableDictionary<HirLocalId, MirOriginFact> Locals,
	ImmutableDictionary<MirValueId, MirOriginFact> Values,
	ImmutableDictionary<MirBlockId, MirOriginFact> Suspended)
{
	/// <summary>
	/// Empty origin snapshot with no locals, values, or suspended facts.
	/// </summary>
	internal static MirReferenceOrigins Empty
	{
		get => new(
			ImmutableDictionary<HirLocalId, MirOriginFact>.Empty,
			ImmutableDictionary<MirValueId, MirOriginFact>.Empty,
			ImmutableDictionary<MirBlockId, MirOriginFact>.Empty);
	}

	/// <summary>
	/// Projects the evaluated MIR origin snapshot into the canonical retention
	/// graph while preserving values, locals, pending contexts and expiry.
	/// </summary>
	internal RetentionGraph ToRetentionGraph()
	{
		return RetentionGraphConversion.ToRetentionGraph(this);
	}

	/// <summary>
	/// Possible address exposure of local content, independent of whether
	/// that content carries an owning resource. Opaque effects cannot
	/// preserve a descriptor merely because it is non-owning.
	/// </summary>
	internal ImmutableHashSet<HirLocalId> ExposedStorage { get; init; } = ImmutableHashSet<HirLocalId>.Empty;

	/// <summary>
	/// Registration-time snapshots retain their own provenance, even
	/// after the original descriptor is rebound. Repeated registrations
	/// join possible payloads of the same action and capture site.
	/// </summary>
	internal ImmutableDictionary<(HirRegionId Action, HirLocalId Local), MirOriginFact> PendingCaptures { get; init; }
		= ImmutableDictionary<(HirRegionId Action, HirLocalId Local), MirOriginFact>.Empty;

	/// <summary>
	/// Joins two origin snapshots and conservatively combines pending captures.
	/// </summary>
	internal MirReferenceOrigins Join(MirReferenceOrigins other)
	{
		var captures = PendingCaptures;

		foreach (var (key, value) in other.PendingCaptures)
		{
			captures = captures.SetItem(key, captures.TryGetValue(key, out var previous) ? previous.Join(value) : value);
		}

		return new MirReferenceOrigins(JoinFacts(Locals, other.Locals), JoinFacts(Values, other.Values), JoinFacts(Suspended, other.Suspended))
		{
			ExposedStorage = ExposedStorage.Union(other.ExposedStorage),
			PendingCaptures = captures
		};
	}

	/// <summary>
	/// Checks structural equivalence of locals, values, suspended facts, exposure, and captures.
	/// </summary>
	internal bool Equivalent(MirReferenceOrigins other)
	{
		if (!SameFacts(Locals, other.Locals) || !SameFacts(Values, other.Values) || !SameFacts(Suspended, other.Suspended))
		{
			return false;
		}

		if (!ExposedStorage.SetEquals(other.ExposedStorage))
		{
			return false;
		}

		return SameFacts(PendingCaptures, other.PendingCaptures);
	}

	/// <summary>
	/// Ends the current storage generation. A reference to an ended
	/// stack instance remains expired even when the same lexical root
	/// is activated on a later iteration.
	/// </summary>
	internal MirReferenceOrigins EndStorage(ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded)
	{
		return new MirReferenceOrigins(EndFacts(Locals.RemoveRange(ended), ended, stackEnded),
			EndFacts(Values, ended, stackEnded), EndFacts(Suspended, ended, stackEnded))
		{
			ExposedStorage = ExposedStorage.Except(ended),
			PendingCaptures = PendingCaptures.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.EndStorage(ended, stackEnded))
		};
	}

	/// <summary>
	/// Only an empty dispatch proves all corresponding snapshot
	/// activations consumed. A single pop cannot remove may facts.
	/// </summary>
	internal MirReferenceOrigins ClearCaptures(IEnumerable<HirRegionId> actions)
	{
		var selected = actions.ToImmutableHashSet();

		return this with { PendingCaptures = PendingCaptures.RemoveRange(PendingCaptures.Keys.Where(key => selected.Contains(key.Action))) };
	}

	/// <summary>
	/// Moves an evaluated value origin into the suspended cleanup domain.
	/// </summary>
	internal MirReferenceOrigins Suspend(MirBlockId invocation, MirValueId value)
	{
		return this with { Suspended = Set(Suspended, invocation, Get(Values, value)), Values = Values.Remove(value) };
	}

	/// <summary>
	/// Edge arguments are evaluated before scope exit. Transport their
	/// captured alternatives, including expired facts, before ending
	/// any storage instances on the edge.
	/// </summary>
	internal MirReferenceOrigins Follow(MirEdge edge, ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded)
	{
		var values = Values;

		for (var index = 0; index < edge.Arguments.Length; index++)
		{
			values = Set(values, new MirValueId(edge.Target, index), Get(Values, edge.Arguments[index]));
		}

		var moved = this with { Values = values };

		return moved.EndStorage(ended, stackEnded);
	}

	/// <summary>
	/// Records evaluated origins. The release-only verifier may omit
	/// publication at a specific borrow whose entire use set is proved
	/// confined to non-retaining calls. Its value provenance is unchanged.
	/// </summary>
	internal MirReferenceOrigins Apply(MirBody body, MirBlock block, int ordinal, bool exposeBorrow = true, MirOriginFact? returnedOrigin = null)
	{
		var instruction = block.Instructions[ordinal];
		var id = new MirValueId(block.Id, ordinal);

		switch (instruction)
		{
			case MirStorageBegin begin:
				{
					var ended = ImmutableHashSet.Create(begin.Local);
					var stackEnded = body.Locals[begin.Local.Ordinal].IsHeapAllocated ? ImmutableHashSet<HirLocalId>.Empty : ended;

					return EndStorage(ended, stackEnded);
				}

			case MirHeapPublish publish when Instruction(body, publish.Allocation) is MirHeapReserve reservation:
				// The descriptor is formed only on publication. Its data
				// address depends on the current allocation activation.
				return this with { Locals = Set(Locals, reservation.Local, new MirOriginFact(ImmutableHashSet.Create(reservation.Local))) };

			case MirDeferRegister register:
				{
					var captures = PendingCaptures;

					foreach (var snapshot in register.Snapshots)
					{
						if (!CarriesOrigin(body, Value(body, snapshot.Value).Type))
							continue;

						var key = (register.Action, snapshot.Local);
						var fact = Get(Values, snapshot.Value);
						captures = captures.SetItem(key, captures.TryGetValue(key, out var previous) ? previous.Join(fact) : fact);
					}

					return this with { PendingCaptures = captures };
				}

			case MirTakeDeferOwner take when CarriesOrigin(body, take.Type):
				return this with { Values = Set(Values, id, Get(PendingCaptures, (take.Action, take.Source))) };

			case MirInitialize initialize when CarriesOrigin(body, body.Locals[initialize.Local.Ordinal].Type):
				return this with { Locals = Set(Locals, initialize.Local, Get(Values, initialize.Value)) };

			case MirStore store:
				return WritePlace(body, store.Place, Get(Values, store.Value));

			case MirInstallReplacement install:
				return WritePlace(body, install.Destination, Get(Values, install.Staged));

			case MirConstructInto construct:
				return WritePlace(body, construct.Destination, MirOriginFact.Unknown);

			case MirRawAddress address:
				var exposed = Expose(body, address.Place);

				return exposed with { Values = exposed.Values.Remove(id) };

			case MirStageMove move when CarriesOrigin(body, move.Type):
				{
					var fact = ReadPlace(body, move.Source);
					var moved = WritePlace(body, move.Source, MirOriginFact.Unknown);

					return moved with { Values = Set(moved.Values, id, fact) };
				}

			case MirRebindReference rebind when Instruction(body, rebind.Slot) is MirLocalAddress slot:
				return this with { Locals = Set(Locals, slot.Local, Get(Values, rebind.Value)) };

			case MirCleanupValue resumed:
				return this with
				{
					Values = Set(Values, id, Get(Suspended, resumed.Invocation)),
					Suspended = Suspended.Remove(resumed.Invocation)
				};

			case MirBlockParameter:
				return this;

			case MirValueInstruction value when CarriesOrigin(body, value.Type):
				{
					var fact = instruction switch
					{
						MirBorrow borrow => BorrowOrigin(borrow),
						MirSliceView view => Origin(body, view.Array),
						MirQualifyReference qualify => Get(Values, qualify.Operand),
						MirRead read => ReadPlace(body, read.Place),
						MirStructValue structure => Components(structure.Fields.Select(field => (field.FieldOrdinal, field.Value))),
						MirArrayValue array => Components(array.Elements.Select((element, index) => (index, element))),
						MirTaggedValue tagged when body.StorageShapes.GetValueOrDefault(tagged.Type) is HirOptionShape { IsNpo: true } option
							=> NullableOption(option, tagged.Payload),
						MirFormDefault formation when body.StorageShapes.GetValueOrDefault(formation.Type) is HirOptionShape { IsNpo: true } option
							=> NullableOption(option, null),
						MirTaggedValue tagged => Variant(tagged.Type, tagged.VariantOrdinal, tagged.Payload),
						MirResultValue result => Variant(result.Type, result.VariantOrdinal, result.Payload),
						MirFormDefault formation when body.StorageShapes.GetValueOrDefault(formation.Type) is HirOptionShape option
							=> Variant(formation.Type, option.NoneOrdinal, null),
						MirOptionPayload payload => Get(Values, payload.Option).Select(((HirOptionShape)body.StorageShapes[Value(body, payload.Option).Type]).SomeOrdinal),
						MirResultPayload payload => Get(Values, payload.Result).Select(payload.VariantOrdinal),
						MirPatternPayload payload => PatternOrigin(body, payload),
						MirValueField field => Get(Values, field.Receiver).Select(field.FieldOrdinal),
						MirBoundMethodDelegate method => Get(Values, method.Receiver),
						MirLambda lambda => Captures(lambda.Captures),
						MirFunctionDelegate => MirOriginFact.Independent,
						MirInvoke => returnedOrigin ?? MirOriginFact.Unknown,
						_ => MirOriginFact.Unknown
					};

					var state = this with { Values = Set(Values, id, fact) };

					return instruction switch
					{
						MirBorrow borrow when exposeBorrow => state.Expose(body, borrow.Place),
						MirSliceView view => state.Expose(body, view.Array),
						MirInvoke when returnedOrigin is not null && exposeBorrow => state with { ExposedStorage = state.ExposedStorage.Union(fact.Roots) },
						_ => state
					};
				}

			case MirValueInstruction:
				return this with { Values = Values.Remove(id) };

			default:
				return this;
		}

		// <summary>
		// Resolves the loan origin of a borrow. A reborrow of the exact existing
		// referent preserves the evaluated direct loan site. An additional
		// projection cannot reuse its path.
		// </summary>
		MirOriginFact BorrowOrigin(MirBorrow borrow)
		{
			if (Instruction(body, borrow.Place) is MirGlobalAddress global)
			{
				if (body.GlobalStorage.GetValueOrDefault(global.Global) is { IsForeign: false })
				{
					return MirOriginFact.External;
				}
			}

			var origin = Origin(body, borrow.Place);

			if (MirDirectPlace.Resolve(body, borrow.Place) is not null)
			{
				return origin with { DirectLoan = id };
			}

			return Instruction(body, borrow.Place) is MirDereferenceAddress
				? origin : origin.WithoutLoanSites();
		}

		// <summary>
		// Builds a composite origin from the supplied logical component operands.
		// </summary>
		MirOriginFact Components(IEnumerable<(int Ordinal, MirValueId Value)> operands)
		{
			var components = operands
				.Where(operand => CarriesOrigin(body, Value(body, operand.Value).Type))
				.ToImmutableDictionary(operand => operand.Ordinal, operand => Get(Values, operand.Value));

			return MirOriginFact.Composite(components);
		}

		// <summary>
		// Forms the origin of one tagged variant with its retained payload fact.
		// </summary>
		MirOriginFact Variant(TypeIdentity type, int ordinal, MirValueId? payload)
		{
			var shape = body.StorageShapes.GetValueOrDefault(type);

			if (payload is { } operand && CarriesOrigin(body, Value(body, operand).Type))
			{
				return MirOriginFact.Tagged(shape, ordinal, Get(Values, operand));
			}

			return MirOriginFact.Tagged(shape, ordinal, MirOriginFact.Independent);
		}

		// <summary>
		// Forms a nullable option origin. The absent NPO alternative is a
		// complete descriptor value with no retained dependency; keep the
		// logical Some component explicit so joining Some and None does not
		// introduce an unknown referent.
		// </summary>
		MirOriginFact NullableOption(HirOptionShape option, MirValueId? payload)
		{
			var fact = MirOriginFact.Independent;

			if (payload is { } operand)
			{
				fact = Get(Values, operand);
			}

			return MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(option.SomeOrdinal, fact));
		}

		// <summary>
		// Unions all retained capture dependencies into a single delegate origin.
		// </summary>
		MirOriginFact Captures(ImmutableArray<MirValueId> captures)
		{
			var fact = MirOriginFact.Independent;

			foreach (var capture in captures)
			{
				if (CarriesOrigin(body, Value(body, capture).Type))
				{
					var retained = Get(Values, capture);
					// A delegate retains the union of all captured dependencies,
					// not an aggregate with the captures' field identities.
					fact = new MirOriginFact(fact.Roots.Union(retained.Roots), fact.IsComplete && retained.IsComplete,
						fact.MayBeExpired || retained.MayBeExpired)
					{
						HasCompleteBackingOrigins = fact.HasCompleteBackingOrigins && retained.HasCompleteBackingOrigins,
						RequiredRoots = fact.RequiredRoots.Union(retained.RequiredRoots)
					};
				}
			}

			return fact;
		}
	}

	/// <summary>
	/// A pattern on a reference to ordinary tagged storage borrows the
	/// payload in that storage. NPO instead copies the stored inner loan.
	/// Read its current contents only through an exact live direct loan;
	/// a possible address root is not evidence of descriptor contents.
	/// </summary>
	private MirOriginFact PatternOrigin(MirBody body, MirPatternPayload payload)
	{
		var subject = Get(Values, payload.Subject);
		var subjectType = Value(body, payload.Subject).Type;
		if (subjectType.Equals(payload.Owner))
		{
			return subject.Select(payload.VariantOrdinal);
		}

		if (body.StorageShapes.GetValueOrDefault(payload.Owner) is not HirOptionShape { IsNpo: true })
		{
			return subject.WithoutLoanSites();
		}

		if (subject.MayBeExpired)
		{
			return MirOriginFact.Unknown with { MayBeExpired = true };
		}

		if (!subject.IsComplete || subject.DirectLoan is not { } loan)
		{
			return MirOriginFact.Unknown;
		}

		if (Value(body, loan) is not MirBorrow borrow)
		{
			return MirOriginFact.Unknown;
		}

		if (Instruction(body, borrow.Place) is not MirPlaceInstruction place || !place.Type.Equals(payload.Owner))
		{
			return MirOriginFact.Unknown;
		}

		return ReadPlace(body, borrow.Place).Select(payload.VariantOrdinal);
	}

	/// <summary>
	/// Unknown effects may change exposed descriptor storage, but not
	/// already evaluated reference, aggregate or delegate values.
	/// </summary>
	internal MirReferenceOrigins InvalidateExposedStorage()
	{
		return InvalidateStorage(ExposedStorage);
	}

	/// <summary>
	/// Forgets stored contents of each targeted local descriptor while preserving may dependencies.
	/// </summary>
	internal MirReferenceOrigins InvalidateStorage(IEnumerable<HirLocalId> targets)
	{
		var locals = Locals;

		foreach (var target in targets)
		{
			if (locals.TryGetValue(target, out var fact))
			{
				locals = Set(locals, target, fact.ForgetContents());
			}
		}

		return this with { Locals = locals };
	}

	/// <summary>
	/// Resolves the actual evaluated argument, retaining known roots
	/// even when an opaque alternative requires broader invalidation.
	/// </summary>
	internal ImmutableHashSet<HirLocalId> PossibleValueTargets(MirValueId value, ImmutableHashSet<HirLocalId> exposed)
	{
		var fact = Get(Values, value);
		if (!fact.IsComplete || fact.MayBeExpired)
		{
			return fact.Roots.Union(exposed);
		}

		return fact.Roots;
	}

	/// <summary>
	/// Records the evaluated storage roots of a place as exposed.
	/// </summary>
	internal MirReferenceOrigins Expose(MirBody body, MirPlaceId place)
	{
		return this with { ExposedStorage = ExposedStorage.Union(Origin(body, place).Roots) };
	}

	/// <summary>
	/// A complete, unexpired direct loan can resolve an indirect place
	/// to the actual captured logical path. Root identity alone is not
	/// evidence of a particular field or evaluated index.
	/// </summary>
	internal MirDirectPlace? ExactPlace(MirBody body, MirPlaceId place)
	{
		return MirDirectPlace.Resolve(body, place, dereference => ResolveExactDereference(body, dereference));
	}

	/// <summary>
	/// Resolves one dereference through an exact direct loan of the matching referent type.
	/// </summary>
	private MirDirectPlace? ResolveExactDereference(MirBody body, MirDereferenceAddress dereference)
	{
		var origin = Get(Values, dereference.Reference);
		if (origin is not { IsComplete: true, MayBeExpired: false, DirectLoan: { } site })
		{
			return null;
		}

		if (Value(body, site) is not MirBorrow borrow)
		{
			return null;
		}

		if (MirDirectPlace.Resolve(body, borrow.Place) is not { } direct)
		{
			return null;
		}

		if (!origin.Roots.SetEquals([direct.Local]))
		{
			return null;
		}

		if (!((MirPlaceInstruction)Instruction(body, borrow.Place)).Type.Equals(dereference.Type))
		{
			return null;
		}

		return direct;
	}

	/// <summary>
	/// Resolves one typed MIR place into the canonical place vocabulary.
	/// A direct local or global address retains its exact root and logical
	/// projections; a complete bounded reference selects the actual origin
	/// alternative. Unresolved indirect storage remains derived provenance
	/// rather than manufacturing a local root or a singleton target.
	/// </summary>
	internal PlaceKey? CanonicalPlace(MirBody body, MirPlaceId place)
	{
		return MirDirectPlace.ResolvePlace(body, place, dereference => ResolveCanonicalDereference(body, dereference));
	}

	/// <summary>
	/// Resolves one dereference through an exact direct loan of a named local.
	/// </summary>
	private PlaceKey? ResolveCanonicalDereference(MirBody body, MirDereferenceAddress dereference)
	{
		var origin = Get(Values, dereference.Reference);
		if (origin is not { IsComplete: true, MayBeExpired: false, DirectLoan: { } site })
		{
			return null;
		}

		if (Value(body, site) is not MirBorrow borrow)
		{
			return null;
		}

		if (MirDirectPlace.ResolvePlace(body, borrow.Place) is not { } direct)
		{
			return null;
		}

		if (!direct.TryGetLocalId(out var local))
		{
			return null;
		}

		if (!origin.Roots.SetEquals([local]))
		{
			return null;
		}

		if (!((MirPlaceInstruction)Instruction(body, borrow.Place)).Type.Equals(dereference.Type))
		{
			return null;
		}

		return direct;
	}

	/// <summary>
	/// Resolves the finite set of possible canonical places for an address.
	/// An incomplete or expired origin set is explicit unknown/top, never an
	/// empty proven set.
	/// </summary>
	internal PlaceSet ResolvePlaces(MirBody body, MirPlaceId place)
	{
		if (CanonicalPlace(body, place) is { } canonical)
		{
			return PlaceSet.Of(canonical);
		}

		var origin = Origin(body, place);
		if (!origin.IsComplete || origin.MayBeExpired)
		{
			return PlaceSet.Unknown;
		}

		var result = PlaceSet.Empty;

		foreach (var root in origin.Roots)
		{
			var local = body.Locals[root.Ordinal];
			var rootPlace = local.IsParameter
				? PlaceKey.Parameter(local.Id, local.Type)
				: PlaceKey.Local(local.Id, local.Type);
			result = result.Add(rootPlace);
		}

		return result;
	}

	/// <summary>
	/// Relates two MIR places through the canonical overlap service while
	/// preserving actual origin alternatives and dynamic index evidence.
	/// </summary>
	internal PlaceRelation RelatePlaces(MirBody body, MirPlaceId left, MirPlaceId right,
		PlaceOverlapContext? context = null)
	{
		return OverlapAnalysis.Relate(body, left, right, this, context);
	}

	/// <summary>
	/// Selects current contents rather than the address dependency.
	/// A dynamic selection retains possible dependencies without
	/// claiming that a specific element was selected.
	/// </summary>
	private MirOriginFact ReadPlace(MirBody body, MirPlaceId place)
	{
		if (ExactPlace(body, place) is { } direct)
		{
			return Get(Locals, direct.Local).SelectPath(direct.Projections);
		}

		if (ReadCapture(body, place) is { } captured)
		{
			return captured;
		}

		if (CandidateLoanPaths(body, place) is { } paths)
		{
			MirOriginFact? selected = null;

			foreach (var path in paths)
			{
				var fact = Get(Locals, path.Local).SelectPath(path.Projections);

				if (selected is null)
				{
					selected = fact;
				}
				else
				{
					selected = selected.Join(fact);
				}
			}

			return selected ?? MirOriginFact.Unknown;
		}

		var result = MirOriginFact.Unknown;
		var targets = Resolve(body, place);

		foreach (var target in targets ?? PossibleTargets(body, place, ExposedStorage))
		{
			var fact = Get(Locals, target);

			// A complete may set can select a matching logical suffix at
			// each candidate. It still cannot establish a singleton loan.
			if (targets is not null && CandidatePath(body, place, target) is { } path)
			{
				result = result.Join(fact.SelectPath(path.Projections));
			}
			else
			{
				result = result.Join(new MirOriginFact(fact.Roots, false, fact.MayBeExpired));
			}
		}

		return result;
	}

	/// <summary>
	/// Applies a write through the evaluated place while preserving may dependencies.
	/// </summary>
	private MirReferenceOrigins WritePlace(MirBody body, MirPlaceId place, MirOriginFact value)
	{
		if (!CarriesOrigin(body, ((MirPlaceInstruction)Instruction(body, place)).Type))
		{
			return this;
		}

		if (ExactPlace(body, place) is { } direct)
		{
			var previous = Get(Locals, direct.Local);
			var fact = direct.HasDynamicIndex ? previous.WeakReplace(direct.Projections, 0, value)
				: previous.Replace(direct.Projections, 0, value);

			return this with { Locals = Set(Locals, direct.Local, fact) };
		}

		if (CandidateLoanPaths(body, place) is { } paths)
		{
			var projected = Locals;

			foreach (var path in paths)
			{
				var previous = Get(projected, path.Local);
				projected = Set(projected, path.Local, previous.WeakReplace(path.Projections, 0, value));
			}

			return this with { Locals = projected };
		}

		// An exhaustive may-target set narrows affected roots, not their
		// projections without separate path evidence. Every possible target
		// retains both the old and incoming dependencies; unknown
		// alternatives include exposure.
		var locals = Locals;

		foreach (var target in PossibleTargets(body, place, ExposedStorage))
		{
			var root = body.Locals[target.Ordinal];
			if (!CarriesOrigin(body, root.Type))
			{
				continue;
			}

			var previous = Get(Locals, target);
			var path = CandidatePath(body, place, target);
			var fact = path is null ? previous.HavocWrite(value) : previous.WeakReplace(path.Projections, 0, value);
			locals = Set(locals, target, fact);
		}

		return this with { Locals = locals };
	}

	/// <summary>
	/// Recover every represented direct path of a merged reference.
	/// Require a complete root set and validate the actual borrow sites
	/// against this graph and the dereference type. Even equal candidate
	/// paths do not authorize a new singleton or captured-index proof.
	/// </summary>
	internal ImmutableArray<MirDirectPlace>? CandidateLoanPaths(MirBody body, MirPlaceId place)
	{
		var origin = Origin(body, place);
		if (!origin.IsComplete || origin.MayBeExpired || origin.LoanSites.IsEmpty)
		{
			return null;
		}

		var paths = ImmutableArray.CreateBuilder<MirDirectPlace>();

		foreach (var site in origin.LoanSites)
		{
			if (!ReferenceEquals(site.Block.Revision, body.Revision))
			{
				return null;
			}

			if (site.Block.Ordinal < 0 || site.Block.Ordinal >= body.Blocks.Length)
			{
				return null;
			}

			if (site.Ordinal < 0 || site.Ordinal >= body.Blocks[site.Block.Ordinal].Instructions.Length)
			{
				return null;
			}

			if (body.Blocks[site.Block.Ordinal].Instructions[site.Ordinal] is not MirBorrow borrow)
			{
				return null;
			}

			if (MirDirectPlace.Resolve(body, borrow.Place) is not { } direct || !origin.Roots.Contains(direct.Local))
			{
				return null;
			}

			var path = MirDirectPlace.Resolve(body, place, dereference =>
				((MirPlaceInstruction)Instruction(body, borrow.Place)).Type.Equals(dereference.Type) ? direct : null);
			if (path is null)
			{
				return null;
			}

			paths.Add(path);
		}

		if (!origin.Roots.SetEquals(paths.Select(path => path.Local)))
		{
			return null;
		}

		return paths.ToImmutable();
	}

	/// <summary>
	/// Snapshot addresses are distinct from ordinary local storage.
	/// Resolve only their typed field/index suffix for a content read,
	/// without publishing the original source local as the referent.
	/// </summary>
	private MirOriginFact? ReadCapture(MirBody body, MirPlaceId place)
	{
		var path = new List<MirLogicalProjection>();

		while (true)
		{
			switch (Instruction(body, place))
			{
				case MirDeferCaptureAddress capture:
					path.Reverse();

					return Get(PendingCaptures, (capture.Action, capture.Local)).SelectPath(path.ToImmutableArray());

				case MirFieldAddress field:
					path.Add(new MirLogicalProjection(MirProjectionKind.Field, field.FieldOrdinal, field.Type));
					place = field.Receiver;

					break;

				case MirIndexAddress index:
					path.Add(Value(body, index.Index) is MirIntegerConstant literal && literal.Value < (ulong)index.Extent
						? new MirLogicalProjection(MirProjectionKind.FixedIndex, (int)literal.Value, index.Type)
						: new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, index.Type, index.Index) { Extent = index.Extent });
					place = index.Receiver;

					break;

				default:
					return null;
			}
		}
	}

	/// <summary>
	/// A may target is a candidate, not an exact loan. Equal complete
	/// root and referent types identify the whole root within the finite
	/// by-value shape domain; otherwise preserve the broader origin set.
	/// </summary>
	private static MirDirectPlace? CandidatePath(MirBody body, MirPlaceId place, HirLocalId target)
	{
		var root = body.Locals[target.Ordinal];

		return MirDirectPlace.Resolve(body, place, dereference =>
			root.Type.Equals(dereference.Type) ? new MirDirectPlace(body.Revision, target, root.Type, []) : null);
	}

	/// <summary>
	/// Resolves an exhaustive, unexpired set for targeted effect invalidation.
	/// A partial set may prove an invalid dependency but cannot narrow effects.
	/// </summary>
	internal ImmutableHashSet<HirLocalId>? Resolve(MirBody body, MirPlaceId place)
	{
		var fact = Origin(body, place);
		if (!fact.IsComplete || fact.MayBeExpired)
		{
			return null;
		}

		return fact.Roots;
	}

	/// <summary>
	/// Checks only callable-local backing isolation, not alias completeness
	/// or the lifetime of the external storage.
	/// </summary>
	internal bool HasExternalBacking(MirBody body, MirPlaceId place)
	{
		return Origin(body, place).IsExternalBacking;
	}

	/// <summary>
	/// A partial origin still contributes its known possible roots.
	/// Opaque alternatives may reach previously exposed storage, but
	/// cannot justify discarding those known roots from the effect set.
	/// </summary>
	internal ImmutableHashSet<HirLocalId> PossibleTargets(MirBody body, MirPlaceId place, ImmutableHashSet<HirLocalId> exposed)
	{
		var fact = Origin(body, place);
		if (!fact.IsComplete || fact.MayBeExpired)
		{
			return fact.Roots.Union(exposed);
		}

		return fact.Roots;
	}

	/// <summary>
	/// Returns the evaluated address dependency for receiver substitution.
	/// This does not read the descriptor stored at that place.
	/// </summary>
	internal MirOriginFact AddressOrigin(MirBody body, MirPlaceId place)
	{
		return Origin(body, place);
	}

	/// <summary>
	/// Resolves the address provenance of a place without reading stored contents.
	/// </summary>
	private MirOriginFact Origin(MirBody body, MirPlaceId place)
	{
		while (true)
		{
			switch (Instruction(body, place))
			{
				case MirLocalAddress local:
					return new MirOriginFact(ImmutableHashSet.Create(local.Local));

				case MirGlobalAddress global when body.GlobalStorage.GetValueOrDefault(global.Global) is { IsForeign: false }:
					return MirOriginFact.External;

				case MirDereferenceAddress dereference:
					return Get(Values, dereference.Reference);

				case MirSliceAddress slice:
					return Get(Values, slice.Slice);

				case MirFieldAddress field:
					place = field.Receiver;

					break;

				case MirIndexAddress index:
					place = index.Receiver;

					break;

				case MirPayloadAddress payload:
					place = payload.Receiver;

					break;

				case MirRawUnionAddress field:
					place = field.Receiver;

					break;

				default:
					return MirOriginFact.Unknown;
			}
		}
	}

	/// <summary>
	/// A normal return must not carry a known dependency on ended or
	/// exiting local storage or backing without an explicit transfer.
	/// Reference parameters read from their slots remain unknown caller
	/// origins; by-value parameter storage is local.
	/// This rejects known contradictions, not unproved external lifetimes.
	/// </summary>
	internal bool CanReturn(MirValueId value, ImmutableHashSet<HirLocalId> exitingStorage)
	{
		var fact = Get(Values, value);

		return !fact.MayBeExpired && !fact.Roots.Overlaps(exitingStorage);
	}

	/// <summary>
	/// Checks whether any evaluated value has an expired origin alternative.
	/// </summary>
	internal bool HasExpiredUse(IEnumerable<MirValueId> values)
	{
		return values.Any(value => Get(Values, value).MayBeExpired);
	}

	/// <summary>
	/// Collects the backing roots of evaluated operands without requiring
	/// a matching reference type. Used when values leave a lexical scope.
	/// </summary>
	internal ImmutableHashSet<HirLocalId> ValueRoots(IEnumerable<MirValueId> values)
	{
		var roots = ImmutableHashSet<HirLocalId>.Empty;

		foreach (var value in values)
		{
			roots = roots.Union(Get(Values, value).Roots);
		}

		return roots;
	}

	/// <summary>
	/// Only evaluated leaf handles are directly used by this check.
	/// Aggregate selection, tag inspection and destruction need not use
	/// every contained reference; whole return retention is checked separately.
	/// </summary>
	internal bool HasExpiredUse(MirBody body, IEnumerable<MirValueId> values)
	{
		return HasExpiredUse(values.Where(value => body.StorageShapes.GetValueOrDefault(Value(body, value).Type)
			is HirReferenceShape or HirSliceShape or HirDelegateShape { NativeAbi: null }));
	}

	/// <summary>
	/// Checks whether a type directly or recursively carries a reference dependency.
	/// </summary>
	internal static bool CarriesOrigin(MirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) switch
		{
			HirReferenceShape or HirSliceShape or HirDelegateShape { NativeAbi: null } => true,
			HirStructShape structure => structure.Fields.Any(field => CarriesOrigin(body, field.Type)),
			HirArrayShape array => CarriesOrigin(body, array.Element),
			HirOptionShape option => CarriesOrigin(body, option.Payload),
			HirResultShape result => CarriesOrigin(body, result.Ok.Payload) || CarriesOrigin(body, result.Err.Payload),
			HirUnionShape union => union.Variants.Any(variant => CarriesOrigin(body, variant.Type)),
			_ => false
		};
	}

	/// <summary>
	/// Reads a value-producing instruction from its block and ordinal.
	/// </summary>
	private static MirValueInstruction Value(MirBody body, MirValueId id)
	{
		return (MirValueInstruction)body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}

	/// <summary>
	/// Reads a place-producing instruction from its block and ordinal.
	/// </summary>
	private static MirInstruction Instruction(MirBody body, MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

	/// <summary>
	/// Looks up a fact and returns the canonical unknown fact when absent.
	/// </summary>
	private static MirOriginFact Get<TKey>(ImmutableDictionary<TKey, MirOriginFact> facts, TKey key) where TKey : notnull
	{
		return facts.GetValueOrDefault(key, MirOriginFact.Unknown);
	}

	/// <summary>
	/// Canonical unknown facts need no dictionary entry. A partial fact
	/// with a known dependency or expiration must not be discarded.
	/// </summary>
	private static ImmutableDictionary<TKey, MirOriginFact> Set<TKey>(
		ImmutableDictionary<TKey, MirOriginFact> facts, TKey key, MirOriginFact fact) where TKey : notnull
	{
		return fact.Equivalent(MirOriginFact.Unknown) ? facts.Remove(key) : facts.SetItem(key, fact);
	}

	/// <summary>
	/// Applies storage-end expiry to each matching fact in a table.
	/// </summary>
	private static ImmutableDictionary<TKey, MirOriginFact> EndFacts<TKey>(
		ImmutableDictionary<TKey, MirOriginFact> facts, ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded) where TKey : notnull
	{
		if (ended.IsEmpty)
		{
			return facts;
		}

		var result = facts;

		foreach (var (key, fact) in facts)
		{
			if (fact.Roots.Overlaps(ended))
			{
				result = Set(result, key, fact.EndStorage(ended, stackEnded));
			}
		}

		return result;
	}

	/// <summary>
	/// Joins two fact tables over the union of their keys.
	/// </summary>
	private static ImmutableDictionary<TKey, MirOriginFact> JoinFacts<TKey>(
		ImmutableDictionary<TKey, MirOriginFact> first, ImmutableDictionary<TKey, MirOriginFact> second) where TKey : notnull
	{
		var result = ImmutableDictionary<TKey, MirOriginFact>.Empty;

		foreach (var key in first.Keys.Union(second.Keys))
		{
			result = Set(result, key, Get(first, key).Join(Get(second, key)));
		}

		return result;
	}

	/// <summary>
	/// Checks whether two fact tables contain equivalent facts for the same keys.
	/// </summary>
	private static bool SameFacts<TKey>(ImmutableDictionary<TKey, MirOriginFact> first, ImmutableDictionary<TKey, MirOriginFact> second) where TKey : notnull
	{
		return first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var fact) && pair.Value.Equivalent(fact));
	}
}
