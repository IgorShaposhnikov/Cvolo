using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Tracks definite availability facts for direct whole owners, fixed arrays
/// and finite struct trees in the cleanup activation traversal. A transfer preserves holes;
/// joins retain only common facts. Unknown facts are not liveness proofs.
/// This is not the final effect, borrow or runtime state analysis.
/// </summary>
internal sealed class MirArrayStateFlow(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes, bool elaborated = false, MirCallEffects? effects = null,
	ImmutableHashSet<MirValueId>? confinedCallLoans = null)
{
	/// <summary>
	/// Declares the finite product domain used by cleanup activation.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"mir.array-state-flow",
		"MirArrayStateFlow.Snapshot",
		"Must slot and active-variant facts ordered by information with Unknown as top",
		"Empty snapshot",
		"Unknown local and value facts",
		"Snapshot.Join with weak indexed updates",
		"Instruction, edge, and cleanup transfer with conservative invalidation",
		"Unknown masks and forget-slots on unknown effects",
		"MirCleanupActivationVerifier",
		"mir.array-state-flow.v1");

	private readonly ImmutableDictionary<TypeIdentity, ImmutableArray<MirDropStep>> _recipes =
		elaborated ? body.DropRecipes : MirDropRecipes.Create(body, effects);
	private readonly Dictionary<TypeIdentity, ImmutableArray<OwnershipStructStatePlan.FieldSlot>> _fieldPlans = body.StorageShapes
		.Where(pair => pair.Value is HirStructShape)
		.ToDictionary(
			pair => pair.Key,
			pair => OwnershipStructStatePlan.Create(pair.Key, body.StorageShapes));

	private readonly ILookup<HirRegionId, HirLocalId> _declaredStorage = body.Blocks
		.SelectMany(block => block.Instructions
			.OfType<MirStorageBegin>()
			.Select(begin => (block.Scope, begin.Local)))
		.ToLookup(item => item.Scope, item => item.Local);

	/// <summary>
	/// Describes whether a logical storage slot is known to hold a live value.
	/// </summary>
	internal enum Availability
	{
		/// <summary>
		/// No definite live or unavailable fact is known for the slot.
		/// </summary>
		Unknown,

		/// <summary>
		/// The slot is known to hold a live value.
		/// </summary>
		Live,

		/// <summary>
		/// The slot is known to have been moved or released.
		/// </summary>
		Unavailable
	}

	/// <summary>
	/// Sparse logical slot facts, independent of payload layout and extent.
	/// A transferred root is different from a root with no live slots.
	/// </summary>
	internal sealed record Mask(bool RootMoved, Availability Default, ImmutableDictionary<int, Availability> Slots)
	{
		/// <summary>
		/// Mask for a root whose slots and payload state are unknown.
		/// </summary>
		internal static Mask Unknown
		{
			get => new(false, Availability.Unknown, ImmutableDictionary<int, Availability>.Empty);
		}

		/// <summary>
		/// Mask whose unmentioned slots default to live.
		/// </summary>
		internal static Mask Live
		{
			get => Unknown with { Default = Availability.Live };
		}

		/// <summary>
		/// Mask whose slots and active payload are known to be unavailable.
		/// </summary>
		internal static Mask Unavailable
		{
			get => Unknown with { Default = Availability.Unavailable, ActivePayload = Availability.Unavailable };
		}

		/// <summary>
		/// Mask for a root that has been moved out of its storage.
		/// </summary>
		internal static Mask Moved
		{
			get => Unavailable with { RootMoved = true };
		}

		/// <summary>
		/// Root ownership is separate from element availability. After a
		/// join, a moved root cannot be treated as an empty owning array.
		/// </summary>
		internal bool RootConditionallyMoved { get; init; }

		/// <summary>
		/// Checks whether any path moved the root or may have moved it.
		/// </summary>
		internal bool RootMayBeMoved => RootMoved || RootConditionallyMoved;

		/// <summary>
		/// For whole tagged owners, tracks the presence of an owned active
		/// payload independently of initialization of the tag storage.
		/// Unknown is not evidence that the payload is absent.
		/// </summary>
		internal Availability ActivePayload { get; init; } = Availability.Unknown;

		/// <summary>
		/// Reads the explicit slot fact or the mask's default availability.
		/// </summary>
		internal Availability At(int slot)
		{
			return Slots.GetValueOrDefault(slot, Default);
		}

		/// <summary>
		/// Updates one logical slot and removes explicit entries equal to the default.
		/// </summary>
		internal Mask Set(int slot, Availability availability)
		{
			return this with { Slots = availability == Default ? Slots.Remove(slot) : Slots.SetItem(slot, availability) };
		}

		/// <summary>
		/// One unknown evaluated index may select any logical slot. Join
		/// its old and new availability without treating every slot as
		/// definitely written. Unaffected uniform facts can survive.
		/// </summary>
		internal Mask WeakSet(Availability availability)
		{
			var baseline = Default == availability ? Default : Availability.Unknown;
			var result = ImmutableDictionary.CreateBuilder<int, Availability>();

			foreach (var (slot, previous) in Slots)
			{
				var common = previous == availability ? previous : Availability.Unknown;
				if (common != baseline)
				{
					result.Add(slot, common);
				}
			}

			return this with { Default = baseline, Slots = result.ToImmutable() };
		}

		/// <summary>
		/// Drops all explicit slot availability while retaining root movement facts.
		/// </summary>
		internal Mask ForgetSlots()
		{
			return Unknown with { RootMoved = RootMoved, RootConditionallyMoved = RootConditionallyMoved };
		}

		/// <summary>
		/// Joins two masks by retaining only slot availability common to both paths.
		/// </summary>
		internal Mask Join(Mask other)
		{
			var baseline = Default == other.Default ? Default : Availability.Unknown;
			var result = ImmutableDictionary.CreateBuilder<int, Availability>();

			foreach (var slot in Slots.Keys.Union(other.Slots.Keys))
			{
				var first = At(slot);
				var second = other.At(slot);
				var common = first == second ? first : Availability.Unknown;
				if (common != baseline)
				{
					result.Add(slot, common);
				}
			}

			var bothMoved = RootMoved && other.RootMoved;
			var rootConditionallyMoved = !bothMoved && (RootMayBeMoved || other.RootMayBeMoved);
			var activePayload = ActivePayload == other.ActivePayload ? ActivePayload : Availability.Unknown;

			return new Mask(bothMoved, baseline, result.ToImmutable())
			{
				RootConditionallyMoved = rootConditionallyMoved,
				ActivePayload = activePayload
			};
		}

		/// <summary>
		/// Checks whether two masks encode identical root, payload, and slot facts.
		/// </summary>
		internal bool Equivalent(Mask other)
		{
			if (RootMoved != other.RootMoved || RootConditionallyMoved != other.RootConditionallyMoved)
			{
				return false;
			}

			if (Default != other.Default || ActivePayload != other.ActivePayload)
			{
				return false;
			}

			if (Slots.Count != other.Slots.Count)
			{
				return false;
			}

			return Slots.All(pair => other.Slots.TryGetValue(pair.Key, out var state) && state == pair.Value);
		}
	}

	/// <summary>
	/// Staged values carry their own state until consumed by installation,
	/// a block parameter or a cleanup continuation.
	/// </summary>
	internal sealed record Snapshot(ImmutableDictionary<HirLocalId, Mask> Locals, ImmutableDictionary<MirValueId, Mask> Values)
	{
		/// <summary>
		/// Facts common to all possibly pending payloads of each owning
		/// capture site. The runtime stack retains each individual mask.
		/// Absence means no known registration on that path, not an
		/// all-live payload.
		/// </summary>
		internal ImmutableDictionary<HirLocalId, Mask> PendingCaptures { get; init; } = ImmutableDictionary<HirLocalId, Mask>.Empty;

		/// <summary>
		/// Storage with potentially reachable mutable aliases. This may-set
		/// deliberately retains exposure until the storage instance ends.
		/// Private staged values and pending captures are not aliased slots.
		/// </summary>
		internal ImmutableHashSet<HirLocalId> Exposed { get; init; } = ImmutableHashSet<HirLocalId>.Empty;

		/// <summary>
		/// Staged results suspended in a specific cleanup invocation. These
		/// masks are not ordinary SSA values and cannot be consumed by the
		/// action's own instructions or passed as its ordinary arguments.
		/// </summary>
		internal ImmutableDictionary<MirBlockId, Mask> Suspended { get; init; } = ImmutableDictionary<MirBlockId, Mask>.Empty;

		/// <summary>
		/// Origin facts share the same reachable program points and joins
		/// as the ownership domain, not a second source traversal.
		/// </summary>
		internal MirReferenceOrigins Origins { get; init; } = MirReferenceOrigins.Empty;

		/// <summary>
		/// Empty snapshot with no local or value facts.
		/// </summary>
		internal static Snapshot Empty
		{
			get => new(ImmutableDictionary<HirLocalId, Mask>.Empty, ImmutableDictionary<MirValueId, Mask>.Empty);
		}

		/// <summary>
		/// Joins two snapshots, retaining only facts common to both alternatives.
		/// </summary>
		internal Snapshot Join(Snapshot other)
		{
			var pending = PendingCaptures;

			foreach (var (key, mask) in other.PendingCaptures)
			{
				pending = pending.SetItem(key, pending.TryGetValue(key, out var previous) ? previous.Join(mask) : mask);
			}

			return new Snapshot(JoinFacts(Locals, other.Locals, includeMissing: true), JoinFacts(Values, other.Values))
			{
				PendingCaptures = pending,
				Exposed = Exposed.Union(other.Exposed),
				Suspended = JoinFacts(Suspended, other.Suspended, retainUnknown: true),
				Origins = Origins.Join(other.Origins)
			};
		}

		/// <summary>
		/// Checks structural equivalence of all snapshot facts and origins.
		/// </summary>
		internal bool Equivalent(Snapshot other)
		{
			if (!SameLocalFacts(Locals, other.Locals) || !SameFacts(Values, other.Values))
			{
				return false;
			}

			if (!SameFacts(PendingCaptures, other.PendingCaptures) || !Exposed.SetEquals(other.Exposed))
			{
				return false;
			}

			if (!SameFacts(Suspended, other.Suspended))
			{
				return false;
			}

			return Origins.Equivalent(other.Origins);
		}

		/// <summary>
		/// Joins two fact tables over common keys or, for local slots, over the union.
		/// </summary>
		private static ImmutableDictionary<TKey, Mask> JoinFacts<TKey>(ImmutableDictionary<TKey, Mask> left, ImmutableDictionary<TKey, Mask> right,
			bool retainUnknown = false, bool includeMissing = false) where TKey : notnull
		{
			var result = ImmutableDictionary.CreateBuilder<TKey, Mask>();
			var keys = includeMissing ? left.Keys.Union(right.Keys) : left.Keys.Intersect(right.Keys);

			foreach (var key in keys)
			{
				// A missing local slot mask is unknown, not evidence that
				// a previously moved root has reacquired ownership.
				var common = left.GetValueOrDefault(key, Mask.Unknown).Join(right.GetValueOrDefault(key, Mask.Unknown));
				if (retainUnknown || !common.Equivalent(Mask.Unknown))
				{
					result.Add(key, common);
				}
			}

			return result.ToImmutable();
		}

		/// <summary>
		/// Absent local facts denote Unknown, just like an explicit
		/// invalidated mask. Pending captures and suspended values retain
		/// their distinct presence semantics in the other comparisons.
		/// </summary>
		private static bool SameLocalFacts(ImmutableDictionary<HirLocalId, Mask> left, ImmutableDictionary<HirLocalId, Mask> right)
		{
			return left.Keys
				.Union(right.Keys)
				.All(key =>
					left.GetValueOrDefault(key, Mask.Unknown).Equivalent(right.GetValueOrDefault(key, Mask.Unknown)));
		}

		/// <summary>
		/// Checks whether two fact tables contain equivalent masks for the same keys.
		/// </summary>
		private static bool SameFacts<TKey>(ImmutableDictionary<TKey, Mask> left, ImmutableDictionary<TKey, Mask> right) where TKey : notnull
		{
			return left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && pair.Value.Equivalent(value));
		}
	}

	/// <summary>
	/// Whole-value parameters without a partial-state ABI start live.
	/// Direct array parameters retain their incoming unknown slot mask.
	/// </summary>
	internal Snapshot Entry()
	{
		var locals = ImmutableDictionary.CreateBuilder<HirLocalId, Mask>();

		foreach (var local in body.Locals)
		{
			if (!local.IsParameter)
			{
				continue;
			}

			if (IsArray(local.Type))
			{
				locals.Add(local.Id, Mask.Unknown);
			}
			else if (IsWholeOwner(local.Type) || HasFieldState(local.Type))
			{
				locals.Add(local.Id, Mask.Live);
			}
		}

		// Incoming immutable reference slots predate local acquisitions.
		// Ordinary effect invalidation applies to these facts as well.
		var referenceLocals = body.Locals
			.Where(local => local is { IsParameter: true, IsMutable: false, IsHeapAllocated: false }
				&& MirReferenceOrigins.CarriesOrigin(body, local.Type))
			.ToImmutableDictionary(local => local.Id, _ => MirOriginFact.External);
		var origins = MirReferenceOrigins.Empty with { Locals = referenceLocals };

		return Snapshot.Empty with { Locals = locals.ToImmutable(), Origins = origins };
	}

	/// <summary>
	/// Moves the staged mask out of the ordinary value domain when the
	/// corresponding ownership token is consumed by MirEnterCleanup.
	/// </summary>
	internal Snapshot Suspend(MirBlockId invocation, MirValueId value, Snapshot state)
	{
		state = state with { Origins = state.Origins.Suspend(invocation, value) };

		if (Instruction(value) is not MirValueInstruction instruction)
		{
			return state;
		}

		if (!TracksState(instruction.Type))
		{
			return state;
		}

		var mask = state.Values.GetValueOrDefault(value, Mask.Unknown);

		return state with { Values = state.Values.Remove(value), Suspended = state.Suspended.SetItem(invocation, mask) };
	}

	/// <summary>
	/// Applies transfer effects without reading payload. Validation occurs
	/// after the worklist reaches its fixed point.
	/// </summary>
	internal bool Apply(MirBlock block, int ordinal, IReadOnlyList<MirValueId> consumed, ref Snapshot state, bool validate)
	{
		var locals = state.Locals;
		var values = state.Values;
		var pending = state.PendingCaptures;
		var exposed = state.Exposed;
		var suspended = state.Suspended;
		var origins = state.Origins;
		var id = new MirValueId(block.Id, ordinal);
		var instruction = block.Instructions[ordinal];
		var confinedOrigin = instruction is (MirBorrow or MirInvoke) && confinedCallLoans?.Contains(id) == true;

		// The existing callable and whole-element/tagged transport does
		// not carry independent struct field masks. Do not silently promote
		// a partially available struct at any of these boundaries.
		if (validate)
		{
			if (!VerifyWholePayloadBoundary(instruction, consumed, values))
			{
				return false;
			}

			if (!VerifyCompleteArrayFieldAccess(instruction, locals))
			{
				return false;
			}
		}

		switch (instruction)
		{
			// Only the release-only query supplies independently checked
			// SSA loan sites. Preserve the ordinary origin value and apply
			// all subsequent argument-relative effects as usual.
			case MirBorrow when confinedOrigin:
				break;

			case MirStorageBegin begin when TracksState(body.Locals[begin.Local.Ordinal].Type):
				locals = locals.SetItem(begin.Local, Mask.Unavailable);
				exposed = exposed.Remove(begin.Local);

				break;

			case MirHeapPublish publish when Instruction(publish.Allocation) is MirHeapReserve reservation
				&& IsWholeOwner(reservation.Type):
				// The allocation alone is not a live destructible value.
				// Publication follows all checked scalar field stores.
				locals = locals.SetItem(reservation.Local, Mask.Live);

				break;

			case MirFormDefault formation when TracksState(formation.Type):
				if (!HirDefaultRecipe.FormsWithoutActiveResources(formation.Type, body.StorageShapes))
				{
					return false;
				}

				values = values.SetItem(id, IsWholeOwner(formation.Type)
					? Mask.Live with { ActivePayload = Availability.Unavailable } : Mask.Live);

				break;

			case MirArrayValue array when IsArray(array.Type):
				values = values.SetItem(id, Mask.Live);

				break;

			case MirInvoke invoke when IsArray(invoke.Type):
				// The selected internal ABI returns an actual owner mask.
				// Its individual bits are not known from the result type.
				values = values.SetItem(id, Mask.Unknown);

				break;

			case MirStructValue structure when HasFieldState(structure.Type):
				values = values.SetItem(id, FormStructMask(structure, values));

				break;

			case MirTypeDescriptor descriptor when HasFieldState(descriptor.Type):
				// Type descriptors form every owned field from static
				// storage, so the complete field mask starts live.
				values = values.SetItem(id, Mask.Live);

				break;

			case MirTaggedValue tagged when IsWholeOwner(tagged.Type):
				values = values.SetItem(id, Mask.Live with { ActivePayload = PayloadState(tagged.Payload) });

				break;

			case MirResultValue result when IsWholeOwner(result.Type):
				values = values.SetItem(id, Mask.Live with { ActivePayload = PayloadState(result.Payload) });

				break;

			case MirStageMove move when DirectStruct(move.Source) is { } field:
				{
					var mask = locals.GetValueOrDefault(field.Local, Mask.Unknown);

					if (validate)
					{
						if (mask.RootMayBeMoved)
						{
							return false;
						}

						if (field.Slot >= 0 && IsUnavailable(mask, field))
						{
							return false;
						}
					}

					if (field.Slot < 0)
					{
						values = values.SetItem(id, mask with { RootMoved = false, RootConditionallyMoved = false });
						locals = locals.SetItem(field.Local, Mask.Moved);

						break;
					}

					if (IsArray(move.Type))
					{
						// A nested array field carries a whole-field obligation.
						// No partial slot transfer is inferred from that bit.
						if (validate && mask.At(field.Slot) != Availability.Live)
						{
							return false;
						}

						values = values.SetItem(id, Mask.Live);
					}
					else if (HasFieldState(move.Type))
					{
						var staged = Mask.Unknown;

						for (var index = field.Slot + 1; index < field.End; index++)
						{
							staged = staged.Set(index - field.Slot - 1, mask.At(index));
						}

						values = values.SetItem(id, staged);
					}
					else if (IsWholeOwner(move.Type))
					{
						values = values.SetItem(id, Mask.Live);
					}

					for (var index = field.Slot; index < field.End; index++)
					{
						mask = mask.Set(index, Availability.Unavailable);
					}

					locals = locals.SetItem(field.Local, mask);

					break;
				}

			case MirStageMove move when Instruction(move.Source) is MirLocalAddress root && IsWholeOwner(root.Type):
				{
					var mask = locals.GetValueOrDefault(root.Local, Mask.Unknown);

					if (validate)
					{
						if (mask.RootMayBeMoved)
						{
							return false;
						}

						if (mask.At(0) == Availability.Unavailable)
						{
							return false;
						}

						if (body.StorageShapes.GetValueOrDefault(root.Type) is HirStructShape { Destructor: not null })
						{
							if (mask.At(0) != Availability.Live)
							{
								return false;
							}
						}
					}

					locals = locals.SetItem(root.Local, Mask.Moved);
					values = values.SetItem(id, Mask.Live with { ActivePayload = mask.ActivePayload });

					break;
				}

			case MirStageMove move when Instruction(move.Source) is MirLocalAddress root && HasFieldState(root.Type):
				{
					var mask = locals.GetValueOrDefault(root.Local, Mask.Unknown);

					if (validate)
					{
						if (mask.RootMayBeMoved)
						{
							return false;
						}

						if (!Enumerable.Range(0, _fieldPlans[root.Type].Length).All(slot => mask.At(slot) == Availability.Live))
						{
							return false;
						}
					}

					locals = locals.SetItem(root.Local, Mask.Moved);
					values = values.SetItem(id, Mask.Live);

					break;
				}

			case MirStageMove move:
				{
					if (DirectArray(move.Source) is not { } source)
					{
						break;
					}

					var mask = locals.GetValueOrDefault(source.Local, Mask.Unknown);

					if (source.Whole)
					{
						if (validate && mask.RootMayBeMoved)
						{
							return false;
						}

						values = values.SetItem(id, mask with { RootMoved = false, RootConditionallyMoved = false });
						locals = locals.SetItem(source.Local, Mask.Moved);
					}
					else
					{
						if (validate)
						{
							if (mask.RootMayBeMoved)
							{
								return false;
							}

							if (!move.RuntimeSelected && source.Index is { } fixedSlot)
							{
								if (mask.At(fixedSlot) == Availability.Unavailable)
								{
									return false;
								}

								if (HasFieldState(move.Type) || IsArray(move.Type))
								{
									if (mask.At(fixedSlot) != Availability.Live)
									{
										return false;
									}
								}
							}
						}

						var updated = source.Index is { } slot ? mask.Set(slot, Availability.Unavailable) : mask.WeakSet(Availability.Unavailable);
						locals = locals.SetItem(source.Local, updated);

						// Every stored element entered through a complete-value
						// boundary. A successful extraction recovers full child state.
						if (TracksState(move.Type))
						{
							values = values.SetItem(id, Mask.Live);
						}
					}

					break;
				}

			case MirDeferRegister registration:
				foreach (var capture in registration.Snapshots)
				{
					if (!capture.Destination.HasValue || !TracksState(body.Locals[capture.Local.Ordinal].Type))
					{
						continue;
					}

					var mask = values.GetValueOrDefault(capture.Value, Mask.Unknown);
					pending = pending.SetItem(capture.Local, pending.TryGetValue(capture.Local, out var previous) ? previous.Join(mask) : mask);
				}

				break;

			case MirTakeDeferOwner take when TracksState(take.Type):
				values = values.SetItem(id, pending.GetValueOrDefault(take.Source, Mask.Unknown));

				break;

			case MirInitialize initialize when IsWholeOwner(body.Locals[initialize.Local.Ordinal].Type):
				{
					var previous = locals.GetValueOrDefault(initialize.Local, Mask.Unknown);
					if (validate && previous.At(0) == Availability.Live)
					{
						return false;
					}

					locals = locals.SetItem(initialize.Local, Mask.Live with { ActivePayload = values.GetValueOrDefault(initialize.Value, Mask.Unknown).ActivePayload });

					break;
				}

			case MirInitialize initialize when TracksState(body.Locals[initialize.Local.Ordinal].Type):
				locals = locals.SetItem(initialize.Local, values.GetValueOrDefault(initialize.Value, Mask.Unknown));

				break;

			case MirInstallReplacement install when Instruction(install.Destination) is MirLocalAddress root && IsWholeOwner(root.Type):
				locals = locals.SetItem(root.Local, Mask.Live with { ActivePayload = values.GetValueOrDefault(install.Staged, Mask.Unknown).ActivePayload });

				break;

			case MirConstructInto construct when Instruction(construct.Destination) is MirLocalAddress root && IsWholeOwner(root.Type):
				locals = locals.SetItem(root.Local, Mask.Live);

				break;

			case MirBeginReplacement begin when Instruction(begin.Destination) is MirDereferenceAddress:
				if (validate)
				{
					if (ExactBorrowedOwner(begin.Destination, origins) is not { } beginTarget)
					{
						return false;
					}

					if (!IsLiveBorrowedOwner(beginTarget, locals))
					{
						return false;
					}

					if (begin.PreviousState != DestinationOwnershipState.WholeLive)
					{
						return false;
					}

					if (begin.Cleanup != DestinationCleanupPlan.WholeLive)
					{
						return false;
					}
				}

				break;

			case MirBeginConstructorReplacement begin when Instruction(begin.Destination) is MirDereferenceAddress:
				if (validate)
				{
					if (ExactBorrowedOwner(begin.Destination, origins) is not { } constructorTarget)
					{
						return false;
					}

					if (!IsLiveBorrowedOwner(constructorTarget, locals))
					{
						return false;
					}

					if (begin.PreviousState != DestinationOwnershipState.WholeLive)
					{
						return false;
					}

					if (begin.Cleanup != DestinationCleanupPlan.WholeLive)
					{
						return false;
					}
				}

				break;

			case MirInstallReplacement install when Instruction(install.Destination) is MirDereferenceAddress:
				{
					var target = ExactBorrowedOwner(install.Destination, origins);
					if (target is null)
					{
						if (validate)
						{
							return false;
						}

						break;
					}

					var previous = locals.GetValueOrDefault(target.Local, Mask.Unknown);
					if (validate && previous.RootMayBeMoved)
					{
						return false;
					}

					var updated = StructPath(target) is { } field
						? InstallFieldState(previous, field, Mask.Live)
						: Mask.Live;
					locals = locals.SetItem(target.Local, updated);

					break;
				}

			// The constructor remains an opaque effect barrier. Only the
			// normally completed transaction republishes its exact leaf;
			// unrelated exposed owner facts must not be restored.
			case MirPublishReplacement publish when IsPublishedReplacement(block, ordinal, publish):
				{
					var target = ExactBorrowedOwner(publish.Destination, origins);
					if (target is null)
					{
						if (validate)
						{
							return false;
						}

						break;
					}

					var previous = locals.GetValueOrDefault(target.Local, Mask.Unknown);
					if (validate && previous.RootMayBeMoved)
					{
						return false;
					}

					locals = locals.SetItem(target.Local, StructPath(target) is { } field
						? InstallFieldState(previous, field, Mask.Live) : Mask.Live);

					break;
				}

			case MirBeginReplacement begin when Instruction(begin.Destination) is MirLocalAddress root
				&& body.StorageShapes.GetValueOrDefault(root.Type) is HirStructShape { Destructor: not null }:
				if (validate && begin.Cleanup == DestinationCleanupPlan.None)
				{
					if (locals.GetValueOrDefault(root.Local, Mask.Unknown).At(0) != Availability.Unavailable)
					{
						return false;
					}
				}

				break;

			case MirBeginConstructorReplacement begin when Instruction(begin.Destination) is MirLocalAddress root
				&& body.StorageShapes.GetValueOrDefault(root.Type) is HirStructShape { Destructor: not null }:
				if (validate && begin.Cleanup == DestinationCleanupPlan.None)
				{
					if (locals.GetValueOrDefault(root.Local, Mask.Unknown).At(0) != Availability.Unavailable)
					{
						return false;
					}
				}

				break;

			case MirBeginReplacement begin when Instruction(begin.Destination) is MirLocalAddress root && IsWholeOwner(root.Type):
				if (validate && begin.Cleanup == DestinationCleanupPlan.None)
				{
					if (locals.GetValueOrDefault(root.Local, Mask.Unknown).ActivePayload == Availability.Live)
					{
						return false;
					}
				}

				break;

			case MirBeginReplacement begin when DirectArray(begin.Destination) is { } destination:
				if (validate && begin.Cleanup == DestinationCleanupPlan.None)
				{
					if (HasKnownLiveArraySlot(begin.Destination, destination, locals))
					{
						return false;
					}
				}

				break;

			case MirBeginConstructorReplacement begin when DirectArray(begin.Destination) is { } destination:
				if (validate && begin.Cleanup == DestinationCleanupPlan.None)
				{
					if (HasKnownLiveArraySlot(begin.Destination, destination, locals))
					{
						return false;
					}
				}

				break;

			case MirBeginReplacement begin when DirectStruct(begin.Destination) is { } field:
				{
					var previous = locals.GetValueOrDefault(field.Local, Mask.Unknown);

					if (validate && begin.Cleanup == DestinationCleanupPlan.None)
					{
						if (MayHaveLiveField(previous, field))
						{
							return false;
						}
					}

					break;
				}

			case MirBeginConstructorReplacement begin when DirectStruct(begin.Destination) is { } field:
				{
					var previous = locals.GetValueOrDefault(field.Local, Mask.Unknown);

					if (validate && begin.Cleanup == DestinationCleanupPlan.None)
					{
						if (MayHaveLiveField(previous, field))
						{
							return false;
						}
					}

					break;
				}

			case MirInstallReplacement install when DirectStruct(install.Destination) is { } field:
				{
					var previous = locals.GetValueOrDefault(field.Local, Mask.Unknown);
					if (validate && field.Slot >= 0 && previous.RootMayBeMoved)
					{
						return false;
					}

					var staged = values.GetValueOrDefault(install.Staged, Mask.Unknown);
					locals = locals.SetItem(field.Local, InstallFieldState(previous, field, staged));

					break;
				}

			case MirConstructInto construct when DirectStruct(construct.Destination) is { } field:
				{
					var previous = locals.GetValueOrDefault(field.Local, Mask.Unknown);
					if (validate && field.Slot >= 0 && previous.RootMayBeMoved)
					{
						return false;
					}

					locals = locals.SetItem(field.Local, InstallFieldState(previous, field, Mask.Unknown));

					break;
				}

			case MirConstructInto construct when DirectArray(construct.Destination) is { Whole: false } destination:
				{
					var mask = locals.GetValueOrDefault(destination.Local, Mask.Unknown);
					if (validate && mask.RootMayBeMoved)
					{
						return false;
					}

					locals = locals.SetItem(destination.Local, destination.Index is { } slot
						? mask.Set(slot, Availability.Live) : mask.WeakSet(Availability.Live));

					break;
				}

			case MirInstallReplacement install when DirectArray(install.Destination) is { } destination:
				{
					if (destination.Whole)
					{
						locals = locals.SetItem(destination.Local, values.GetValueOrDefault(install.Staged, Mask.Unknown) with { RootMoved = false, RootConditionallyMoved = false });

						break;
					}

					var mask = locals.GetValueOrDefault(destination.Local, Mask.Unknown);
					if (validate && mask.RootMayBeMoved)
					{
						return false;
					}

					var updated = destination.Index is { } slot ? mask.Set(slot, Availability.Live) : mask.WeakSet(Availability.Live);
					locals = locals.SetItem(destination.Local, updated);

					break;
				}

			case MirBorrow { IsMutable: true } borrow when Instruction(borrow.Place) is MirLocalAddress root && IsWholeOwner(root.Type):
				Expose(root.Local, forget: false);

				break;

			case MirBorrow { IsMutable: true } borrow when DirectStruct(borrow.Place) is { } field:
				Expose(field.Local, forget: false);

				break;

			case MirRawAddress address when DirectStruct(address.Place) is { } field:
				Expose(field.Local);

				break;

			case MirBorrow { IsMutable: true } borrow when DirectArray(borrow.Place) is { } borrowed:
				Expose(borrowed.Local, forget: false);

				break;

			case MirRawAddress address when DirectArray(address.Place) is { } raw:
				Expose(raw.Local);

				break;

			case MirSliceView view when DirectArray(view.Array) is { } slice:
				Expose(slice.Local);

				break;

			case MirBorrow { IsMutable: true } borrow when IsIndirect(borrow.Place):
				if (origins.ExactPlace(body, borrow.Place) is { } borrowTarget && TracksState(borrowTarget.RootType))
				{
					Expose(borrowTarget.Local, forget: false);
				}
				else
				{
					ExposeOrigins(borrow.Place);
				}

				break;

			case MirRawAddress address when IsIndirect(address.Place):
				ExposeOrigins(address.Place);

				break;

			case MirCleanupValue resumed when TracksState(resumed.Type):
				{
					if (!suspended.TryGetValue(resumed.Invocation, out var mask))
					{
						if (validate)
						{
							return false;
						}

						mask = Mask.Unknown;
					}

					values = values.SetItem(id, mask);
					suspended = suspended.Remove(resumed.Invocation);

					break;
				}

			case MirBlockParameter:
				break;

			case MirValueInstruction value when IsWholeOwner(value.Type):
				values = values.SetItem(id, Mask.Live);

				break;

			case MirValueInstruction value when IsCompleteTransportValue(value):
				// These boundaries carry only a complete struct value, not a
				// field mask. Their producer must satisfy the same contract.
				values = values.SetItem(id, Mask.Live);

				break;

			case MirValueInstruction value when TracksState(value.Type):
				values = values.Remove(id);

				break;
		}

		var returnedOrigin = instruction is MirInvoke returningCall ? effects?.ReturnOrigin(body, returningCall, origins) : null;
		if (returnedOrigin is not null && !confinedOrigin)
		{
			// A selected receiver may become reachable through the
			// returned handle without an explicit caller borrow. Formation
			// exposes storage but does not itself change owner availability.
			foreach (var root in returnedOrigin.Roots)
			{
				if (TracksState(body.Locals[root.Ordinal].Type))
				{
					Expose(root, forget: false);
				}
			}
		}

		var writes = instruction is MirInvoke selectedCall ? effects?.WrittenParameters(body, selectedCall) : null;
		// An opaque mutable receiver may retain its address. A verified
		// closed call instead invalidates only its summarized targets.
		if (writes is null && MutableReceiver(instruction) is { } receiver)
		{
			ExposeOrigins(receiver);
			origins = origins.Expose(body, receiver);
		}

		if (MayInvokeEffect(block, ordinal, origins))
		{
			if (instruction is MirInvoke invocation && writes is not null)
			{
				var targets = CallTargets(invocation, writes, origins, exposed);
				locals = InvalidateExposed(locals, targets);

				if (effects?.ResultWrites(body, invocation) is { } outcomes)
				{
					// A possible old dependency survives if either
					// ordinary outcome preserves it. The joined result
					// must not erase that may fact before discrimination.
					var ok = CallTargets(invocation, outcomes.Ok, origins, exposed);
					var err = CallTargets(invocation, outcomes.Err, origins, exposed);
					var other = targets.Except(ok.Union(err));
					origins = origins.InvalidateStorage(other);
					origins = origins.InvalidateStorage(ok).Join(origins.InvalidateStorage(err));
				}
				else
				{
					origins = origins.InvalidateStorage(targets);
				}
			}
			else
			{
				var targets = instruction switch
				{
					MirStore store => state.Origins.PossibleTargets(body, store.Place, exposed),
					MirOwnedExternalStore externalStore => state.Origins.PossibleTargets(body, externalStore.Place, exposed),
					MirInstallReplacement install => state.Origins.PossibleTargets(body, install.Destination, exposed),
					_ => exposed
				};
				locals = InvalidateExposed(locals, targets);

				if (instruction is not (MirStore or MirOwnedExternalStore or MirInstallReplacement))
				{
					origins = origins.InvalidateExposedStorage();
				}
			}
		}

		foreach (var operand in consumed)
		{
			values = values.Remove(operand);
		}

		state = new Snapshot(locals, values)
		{
			PendingCaptures = pending,
			Exposed = exposed,
			Suspended = suspended,
			Origins = origins.Apply(body, block, ordinal, exposeBorrow: !confinedOrigin, returnedOrigin: returnedOrigin)
		};

		return true;

		// <summary>
		// Checks whether a publish instruction immediately follows its construct into the same destination.
		// </summary>
		bool IsPublishedReplacement(MirBlock currentBlock, int currentOrdinal, MirPublishReplacement publish)
		{
			if (Instruction(publish.Destination) is not MirDereferenceAddress)
			{
				return false;
			}

			if (currentOrdinal <= 0)
			{
				return false;
			}

			if (currentBlock.Instructions[currentOrdinal - 1] is not MirConstructInto construct)
			{
				return false;
			}

			return construct.Destination == publish.Destination;
		}

		// <summary>
		// Checks whether a value is a complete aggregate producer whose result carries no partial field mask.
		// </summary>
		bool IsCompleteTransportValue(MirValueInstruction value)
		{
			if (!HasFieldState(value.Type) && !IsArray(value.Type))
			{
				return false;
			}

			return value is MirInvoke or MirOptionalInvoke or MirConstruct or MirOptionPayload or MirResultPayload;
		}

		// <summary>
		// Resolves whether a tagged payload value carries a live owned payload.
		// </summary>
		Availability PayloadState(MirValueId? payload)
		{
			if (payload is not { } operand)
			{
				return Availability.Unavailable;
			}

			if (Instruction(operand) is not MirValueInstruction value)
			{
				return Availability.Unavailable;
			}

			if (!MirTypeContracts.IsOwned(value.Type, body.StorageShapes))
			{
				return Availability.Unavailable;
			}

			return Availability.Live;
		}

		// <summary>
		// Exposes every possible tracked storage root that an evaluated place can reference.
		// </summary>
		void ExposeOrigins(MirPlaceId place)
		{
			var roots = origins.PossibleTargets(body, place, exposed);

			foreach (var root in roots)
			{
				var type = body.Locals[root.Ordinal].Type;
				if (IsArray(type) || HasFieldState(type))
				{
					Expose(root);
				}
			}
		}

		// <summary>
		// Records an exposed local and optionally forgets its explicit slot facts. Forming a
		// verified safe loan exposes an address but does not itself write or
		// transfer an owner. Raw/opaque exposure keeps the conservative barrier;
		// subsequent effects still invalidate.
		// </summary>
		void Expose(HirLocalId local, bool forget = true)
		{
			exposed = exposed.Add(local);

			if (forget)
			{
				locals = locals.SetItem(local, locals.GetValueOrDefault(local, Mask.Unknown).ForgetSlots());
			}
		}
	}

	/// <summary>
	/// A direct constant-index liveness query refines its selected slot.
	/// A false result for an invalid index establishes no vacant slot.
	/// </summary>
	internal Snapshot Refine(MirTerminator terminator, MirEdge edge, Snapshot state, Snapshot? beforeLast = null)
	{
		if (beforeLast is not null)
		{
			if (RefineResultBranch(terminator, edge, state, beforeLast) is { } refined)
			{
				return refined;
			}
		}

		return RefineLivenessBranch(terminator, edge, state) ?? state;
	}

	/// <summary>
	/// Refines the selected branch of an immediately discriminated Result call.
	/// </summary>
	private Snapshot? RefineResultBranch(MirTerminator terminator, MirEdge edge, Snapshot state, Snapshot beforeLast)
	{
		// An immediate discriminator has no intervening operation that
		// could invalidate the pre-call facts. Never use an older
		// invocation, transported tag or modified descriptor to restore
		// facts after additional operations.
		if (terminator is not MirResultBranch result)
		{
			return null;
		}

		if (body.Blocks[result.Result.Block.Ordinal] is not { } block)
		{
			return null;
		}

		if (!ReferenceEquals(block.Terminator, terminator))
		{
			return null;
		}

		if (result.Result.Ordinal != block.Instructions.Length - 1)
		{
			return null;
		}

		if (Instruction(result.Result) is not MirInvoke call)
		{
			return null;
		}

		if (effects?.ResultWrites(body, call) is not { } outcomes || !outcomes.Type.Equals(call.Type))
		{
			return null;
		}

		if (result.Ok.Target == result.Err.Target)
		{
			return null;
		}

		if (edge != result.Ok && edge != result.Err)
		{
			return null;
		}

		var writes = edge == result.Ok ? outcomes.Ok : outcomes.Err;
		var targets = CallTargets(call, writes, beforeLast.Origins, beforeLast.Exposed);
		var allWrites = effects.WrittenParameters(body, call);
		if (allWrites is not null)
		{
			var all = CallTargets(call, allWrites, beforeLast.Origins, beforeLast.Exposed);
			var represented = CallTargets(call, outcomes.Ok.Union(outcomes.Err), beforeLast.Origins, beforeLast.Exposed);
			targets = targets.Union(all.Except(represented));
		}

		return state with
		{
			Locals = InvalidateExposed(beforeLast.Locals, targets),
			Origins = state.Origins with { Locals = beforeLast.Origins.InvalidateStorage(targets).Locals }
		};
	}

	/// <summary>
	/// Refines the selected slot of a constant-index liveness branch.
	/// </summary>
	private Snapshot? RefineLivenessBranch(MirTerminator terminator, MirEdge edge, Snapshot state)
	{
		if (terminator is not MirBranch branch)
		{
			return null;
		}

		if (Instruction(branch.Condition) is not MirIsLive query)
		{
			return null;
		}

		if (Instruction(query.Index) is not MirIntegerConstant index)
		{
			return null;
		}

		if (index.Value >= (ulong)query.Extent)
		{
			return null;
		}

		if (Instruction(query.Array) is not MirLocalAddress array)
		{
			return null;
		}

		if (branch.WhenTrue.Target == branch.WhenFalse.Target)
		{
			return null;
		}

		var mask = state.Locals.GetValueOrDefault(array.Local, Mask.Unknown);
		if (mask.RootMayBeMoved)
		{
			return null;
		}

		var availability = edge == branch.WhenTrue ? Availability.Live : Availability.Unavailable;

		return state with { Locals = state.Locals.SetItem(array.Local, mask.Set((int)index.Value, availability)) };
	}

	/// <summary>
	/// Substitutes the same actual evaluated operands for joined and
	/// outcome-specific effects. Partial origins retain the conservative
	/// set of exposed alternatives.
	/// </summary>
	private ImmutableHashSet<HirLocalId> CallTargets(MirInvoke call, ImmutableHashSet<int> writes,
		MirReferenceOrigins origins, ImmutableHashSet<HirLocalId> exposed)
	{
		var possible = exposed.Union(origins.ExposedStorage);
		var targets = ImmutableHashSet<HirLocalId>.Empty;

		foreach (var parameter in writes)
		{
			var receiverCount = call.Selection.ReceiverParameterCount;
			ImmutableHashSet<HirLocalId> roots;

			if (parameter < receiverCount && call.Receiver is { } receiver)
			{
				roots = origins.PossibleTargets(body, receiver, possible);
			}
			else
			{
				roots = origins.PossibleValueTargets(call.Arguments[parameter - receiverCount], possible);
			}

			targets = targets.Union(roots);
		}

		return targets;
	}

	/// <summary>
	/// Scope exit removes local state, whereas block arguments transfer
	/// their actual staged state into the destination parameter identity.
	/// </summary>
	internal Snapshot Follow(MirEdge edge, Snapshot state, ImmutableArray<MirLocalCleanup> obligations)
	{
		var locals = state.Locals;
		var exposed = state.Exposed;
		// Cleanup runs after edge arguments have been evaluated and before
		// the successor observes any surviving local facts.
		var hasEffect = elaborated
			? HasCleanupEffect(edge.CleanupOperations)
			: obligations.Any(obligation => obligation.ReleasesBacking || MayDestroy(body.Locals[obligation.Local.Ordinal].Type));
		if (hasEffect)
		{
			locals = InvalidateExposed(locals, exposed);
		}

		foreach (var scope in edge.ExitedScopes)
		{
			locals = locals.RemoveRange(scopes[scope].OwnedCleanup);
			exposed = exposed.Except(scopes[scope].OwnedCleanup);
		}

		var values = state.Values.RemoveRange(edge.Arguments);

		for (var index = 0; index < edge.Arguments.Length; index++)
		{
			var parameter = new MirValueId(edge.Target, index);
			if (Instruction(parameter) is MirBlockParameter value && TracksState(value.Type))
			{
				values = values.SetItem(parameter, state.Values.GetValueOrDefault(edge.Arguments[index], Mask.Unknown));
			}
		}

		var ended = edge.ExitedScopes
			.SelectMany(scope => _declaredStorage[scope])
			.ToImmutableHashSet();
		var released = obligations
			.Where(obligation => obligation.ReleasesBacking)
			.Select(obligation => obligation.Local);
		var expired = ended
			.Where(local => !body.Locals[local.Ordinal].IsHeapAllocated)
			.Concat(released)
			.ToImmutableHashSet();

		return new Snapshot(locals, values)
		{
			PendingCaptures = state.PendingCaptures,
			Exposed = exposed,
			Suspended = state.Suspended,
			Origins = (hasEffect ? state.Origins.InvalidateExposedStorage() : state.Origins)
				.Follow(edge, ended, expired)
		};
	}

	/// <summary>
	/// An empty dispatch discharges all registrations of that owner.
	/// A single pop cannot erase may-pending facts for repeated sites.
	/// </summary>
	internal Snapshot ClearDispatchedCaptures(MirDeferDispatch dispatch, Snapshot state)
	{
		var actions = dispatch.Arms
			.Select(arm => arm.Action)
			.ToHashSet();

		return ClearPendingCaptures(actions, state);
	}

	/// <summary>
	/// The empty edge of a counted action or stacked dispatcher proves
	/// that none of the selected registrations remains pending.
	/// </summary>
	internal Snapshot ClearPendingCaptures(IEnumerable<HirRegionId> actions, Snapshot state)
	{
		var selected = actions.ToImmutableHashSet();
		var captures = body.Blocks
			.SelectMany(block => block.Instructions.OfType<MirDeferRegister>())
			.Where(register => selected.Contains(register.Action))
			.SelectMany(register => register.Snapshots)
			.Select(snapshot => snapshot.Local);

		return state with { PendingCaptures = state.PendingCaptures.RemoveRange(captures), Origins = state.Origins.ClearCaptures(selected) };
	}

	/// <summary>
	/// Applies conservative unknown-call effects to reachable mutable
	/// aliases only. Ownership of a transferred root is not restored by
	/// losing a slot fact; more precise call and loan summaries are handled separately.
	/// </summary>
	private static ImmutableDictionary<HirLocalId, Mask> InvalidateExposed(ImmutableDictionary<HirLocalId, Mask> locals,
		ImmutableHashSet<HirLocalId> exposed)
	{
		foreach (var local in exposed)
		{
			if (locals.TryGetValue(local, out var mask))
			{
				locals = locals.SetItem(local, mask.ForgetSlots());
			}
		}

		return locals;
	}

	/// <summary>
	/// Both symbolic obligations and elaborated operations participate in
	/// the same transfer. Final validation consumes the actual bound drop
	/// steps rather than relying on the pre-elaboration analysis result.
	/// </summary>
	private bool MayInvokeEffect(MirBlock block, int ordinal, MirReferenceOrigins origins)
	{
		return block.Instructions[ordinal] switch
		{
			MirDestroyOld destroy => NeedsDestroyOldEffect(block, ordinal, destroy),
			MirDiscardOwner discard => NeedsDiscardOwnerEffect(discard),
			// Only the closed, typed compiler intrinsic family has a
			// verified memory-independent contract. An ordinary callable
			// with the same spelling is still an opaque effect.
			MirIntrinsic intrinsic => intrinsic.Selection.Intrinsic is not { } selected || !selected.Matches(intrinsic.Selection),
			MirInvoke call => effects?.PreservesLocalFacts(body, call) != true,
			MirDelegateInvoke callback => effects?.PreservesLocalFacts(body, callback, origins) != true,
			MirNativeInvoke or MirOptionalInvoke or MirIteratorInvoke
				or MirConstruct or MirConstructInto or MirInlineAsm or MirFormatPart => true,
			MirStore store => IsIndirect(store.Place) && !IsExactScalarOwnerStore(store, origins),
			MirInstallReplacement install => IsIndirect(install.Destination) && ExactBorrowedOwner(install.Destination, origins) is null,
			_ => false
		};
	}

	/// <summary>
	/// Checks whether destroying the old destination can invoke cleanup effects.
	/// </summary>
	private bool NeedsDestroyOldEffect(MirBlock block, int ordinal, MirDestroyOld destroy)
	{
		if (elaborated)
		{
			return HasCleanupEffect(destroy.Operations);
		}

		if (!HasOldValueCleanup(block.Instructions[ordinal - 1]))
		{
			return false;
		}

		if (Instruction(destroy.Destination) is not MirPlaceInstruction place)
		{
			return false;
		}

		return MayDestroy(place.Type);
	}

	/// <summary>
	/// Checks whether discarding an owner can invoke cleanup effects.
	/// </summary>
	private bool NeedsDiscardOwnerEffect(MirDiscardOwner discard)
	{
		if (elaborated)
		{
			return HasCleanupEffect(discard.Operations);
		}

		return Instruction(discard.Value) is MirValueInstruction value && MayDestroy(value.Type);
	}

	/// <summary>
	/// A checked scalar store into an exact owning backing cannot change
	/// its owner obligations or those of a sibling. This is an identity
	/// transfer for availability, not proof that an unknown slot is live.
	/// Unknown addresses and ownership-changing stores keep their barriers.
	/// </summary>
	private bool IsExactScalarOwnerStore(MirStore store, MirReferenceOrigins origins)
	{
		if (Instruction(store.Place) is not MirPlaceInstruction { IsWritable: true } destination)
		{
			return false;
		}

		if (!ScalarPrimitiveFacts.IsScalar(destination.Type))
		{
			return false;
		}

		if (origins.ExactPlace(body, store.Place) is not { Projections.IsEmpty: false } target)
		{
			return false;
		}

		return TracksState(target.RootType);
	}

	/// <summary>
	/// Reads the selected receiver capability, not the source spelling
	/// or the writability of the place by itself. Constructor destinations
	/// are handled by their explicit installation transaction.
	/// </summary>
	private static MirPlaceId? MutableReceiver(MirInstruction instruction)
	{
		if (instruction is MirInvoke { Receiver: { } receiver, Selection.Receiver.PassingMode: HirPassingMode.MutableReference })
		{
			return receiver;
		}

		if (instruction is not MirIteratorInvoke iterator)
		{
			return null;
		}

		var signature = iterator.Phase switch
		{
			MirIteratorPhase.GetEnumerator => iterator.Selection.GetEnumerator,
			MirIteratorPhase.MoveNext => iterator.Selection.MoveNext,
			MirIteratorPhase.Current => iterator.Selection.Current,
			_ => null
		};
		if (signature is null || signature.Parameters.Length != 1)
		{
			return null;
		}

		if (signature.Parameters[0].PassingMode != HirPassingMode.MutableReference)
		{
			return null;
		}

		return iterator.Receiver;
	}

	/// <summary>
	/// A write through an indirect place can affect exposed local storage.
	/// </summary>
	private bool IsIndirect(MirPlaceId id)
	{
		return Instruction(id) switch
		{
			MirDereferenceAddress or MirRawDereference or MirRawIndex or MirSliceAddress => true,
			MirFieldAddress field => IsIndirect(field.Receiver),
			MirIndexAddress index => IsIndirect(index.Receiver),
			MirRawUnionAddress field => IsIndirect(field.Receiver),
			MirPayloadAddress payload => IsIndirect(payload.Receiver),
			_ => false
		};
	}

	/// <summary>
	/// Reads the selected replacement disposition; an empty transaction
	/// has no destructor invocation to invalidate facts.
	/// </summary>
	private static bool HasOldValueCleanup(MirInstruction instruction)
	{
		return instruction switch
		{
			MirBeginReplacement begin => begin.Cleanup != DestinationCleanupPlan.None,
			MirBeginConstructorReplacement begin => begin.Cleanup != DestinationCleanupPlan.None,
			_ => false
		};
	}

	/// <summary>
	/// Guards and projection steps alone do not invoke user code.
	/// </summary>
	private bool MayDestroy(TypeIdentity type)
	{
		return _recipes.TryGetValue(type, out var steps) && steps.Any(HasExternalCleanupEffect);
	}

	/// <summary>
	/// Reads actual elaborated call and backing-release operations.
	/// </summary>
	private bool HasCleanupEffect(ImmutableArray<MirBoundCleanupStep> operations)
	{
		return !operations.IsDefault && operations.Any(operation => operation?.Step is { } step && HasExternalCleanupEffect(step));
	}

	/// <summary>
	/// Backing release and unresolved child authority remain barriers.
	/// A proved receiver-local destructor changes no unrelated owner
	/// fact, but its enclosing guard, destruction and discharge still
	/// execute exactly as before.
	/// </summary>
	private bool HasExternalCleanupEffect(MirDropStep step)
	{
		return step.Kind switch
		{
			MirDropStepKind.ReleaseBacking or MirDropStepKind.RequiresChildAuthority or MirDropStepKind.ChildDischargedByDestructor => true,
			MirDropStepKind.InvokeDestructor => effects?.DestructorPreservesExternalFacts(body, step) != true,
			_ => false
		};
	}

	/// <summary>
	/// The two mask domains share the same transfer and join machinery.
	/// Struct slots are frozen declaration paths, not physical field offsets.
	/// </summary>
	private bool TracksState(TypeIdentity type)
	{
		return IsArray(type) || HasFieldState(type) || IsWholeOwner(type);
	}

	/// <summary>
	/// Tracks whole-value responsibilities whose approved transfer does
	/// not carry independent field or element state. No new partial
	/// aggregate or callable ABI is implied by this classification.
	/// </summary>
	private bool IsWholeOwner(TypeIdentity type)
	{
		var shape = body.StorageShapes.GetValueOrDefault(type);
		if (shape is not (HirStructShape { Destructor: not null } or HirOptionShape or HirResultShape or HirUnionShape))
		{
			return false;
		}

		return MirTypeContracts.IsOwned(type, body.StorageShapes);
	}

	/// <summary>
	/// Current by-value struct ABI and whole tagged/array payloads carry
	/// no independent field mask. Require every tracked slot to be live
	/// on all paths before erasing the mask at such a boundary.
	/// </summary>
	internal bool CanTransportWholeStruct(MirValueId value, IReadOnlyDictionary<MirValueId, Mask> values)
	{
		if (Instruction(value) is not MirValueInstruction instruction)
		{
			return false;
		}

		if (body.StorageShapes.GetValueOrDefault(instruction.Type) is not HirStructShape { Destructor: null })
		{
			return true;
		}

		if (!MirTypeContracts.IsOwned(instruction.Type, body.StorageShapes))
		{
			return true;
		}

		if (!HasFieldState(instruction.Type))
		{
			return false;
		}

		var mask = values.GetValueOrDefault(value, Mask.Unknown);
		if (mask.RootMayBeMoved)
		{
			return false;
		}

		return Enumerable.Range(0, _fieldPlans[instruction.Type].Length)
			.All(slot => mask.At(slot) == Availability.Live);
	}

	/// <summary>
	/// A boundary carrying only a complete payload must prove every
	/// independently transported child live. Direct array parameters
	/// and returns keep their own ABI mask and do not use this erasure.
	/// </summary>
	internal bool CanTransportCompletePayload(MirValueId value, IReadOnlyDictionary<MirValueId, Mask> values)
	{
		if (!CanTransportWholeStruct(value, values))
		{
			return false;
		}

		if (Instruction(value) is not MirValueInstruction instruction || !IsArray(instruction.Type))
		{
			return true;
		}

		var array = (HirArrayShape)body.StorageShapes[instruction.Type];
		var mask = values.GetValueOrDefault(value, Mask.Unknown);
		if (mask.RootMayBeMoved)
		{
			return false;
		}

		return IsFullyLive(mask, array.Extent);
	}

	/// <summary>
	/// Check the sparse mask without walking an arbitrarily large extent.
	/// Out-of-domain entries cannot stand in for an unrepresented slot.
	/// </summary>
	internal static bool IsFullyLive(Mask mask, int extent)
	{
		if (extent <= 0 || mask.RootMayBeMoved)
		{
			return false;
		}

		if (mask.Slots.Any(pair => pair.Key < 0 || pair.Key >= extent || pair.Value != Availability.Live))
		{
			return false;
		}

		return mask.Default == Availability.Live || mask.Slots.Count == extent;
	}

	/// <summary>
	/// Checks that operands crossing a whole-payload boundary carry complete state.
	/// </summary>
	private bool VerifyWholePayloadBoundary(MirInstruction instruction, IReadOnlyList<MirValueId> consumed,
		IReadOnlyDictionary<MirValueId, Mask> values)
	{
		// An opaque destructor, array element or tagged payload cannot
		// contain a hidden partial owner. The existing independent field
		// transport of a destructor-free struct remains separate.
		if (instruction is MirArrayValue or MirTaggedValue or MirResultValue)
		{
			return consumed.All(operand => CanTransportCompletePayload(operand, values));
		}

		if (instruction is MirStructValue structure)
		{
			if (body.StorageShapes.GetValueOrDefault(structure.Type) is HirStructShape { Destructor: not null })
			{
				return consumed.All(operand => CanTransportCompletePayload(operand, values));
			}
		}

		if (instruction is MirStructValue aggregate)
		{
			// Complete array fields are represented by a whole-field
			// bit in the abstract struct plan. Never hide a partial mask.
			return aggregate.Fields.All(field => CanTransportStructField(field, values));
		}

		if (instruction is MirBeginReplacement begin && IsPartialTransportDestination(begin.Destination))
		{
			return CanTransportCompletePayload(begin.Staged, values);
		}

		if (instruction is MirInstallReplacement install && IsPartialTransportDestination(install.Destination))
		{
			return CanTransportCompletePayload(install.Staged, values);
		}

		if (instruction is MirInvoke or MirOptionalInvoke or MirDelegateInvoke or MirNativeInvoke or MirConstruct or MirConstructInto)
		{
			return consumed.All(operand => CanTransportWholeStruct(operand, values));
		}

		return true;
	}

	/// <summary>
	/// Checks whether a struct field is a non-array value or a complete array payload.
	/// </summary>
	private bool CanTransportStructField(MirFieldValue field, IReadOnlyDictionary<MirValueId, Mask> values)
	{
		if (!IsArray(((MirValueInstruction)Instruction(field.Value)).Type))
		{
			return true;
		}

		return CanTransportCompletePayload(field.Value, values);
	}

	/// <summary>
	/// Checks whether a replacement destination is an array slot or array-valued struct field.
	/// </summary>
	private bool IsPartialTransportDestination(MirPlaceId destination)
	{
		if (DirectArray(destination) is { Whole: false })
		{
			return true;
		}

		if (DirectStruct(destination) is not { Slot: >= 0 })
		{
			return false;
		}

		return Instruction(destination) is MirPlaceInstruction target && IsArray(target.Type);
	}

	/// <summary>
	/// A whole owning array field has no independent element-access
	/// authority. Any actual access to its contents requires the field
	/// and every containing independent struct slot to be definitely live.
	/// Recheck at use as well as at index formation: a call between the
	/// two cannot leave a stale availability receipt.
	/// </summary>
	private bool VerifyCompleteArrayFieldAccess(MirInstruction instruction, IReadOnlyDictionary<HirLocalId, Mask> locals)
	{
		if (instruction is not (MirRead or MirStore or MirBorrow or MirRawAddress or MirSliceView
			or MirInvoke or MirIteratorInvoke or MirIndexAddress))
		{
			return true;
		}

		foreach (var place in MirOperandUses.Places(instruction))
		{
			var current = place;

			while (true)
			{
				var selected = (MirPlaceInstruction)Instruction(current);
				if (IsArray(selected.Type) && DirectStruct(current) is { Slot: >= 0 } field)
				{
					var mask = locals.GetValueOrDefault(field.Local, Mask.Unknown);
					if (mask.RootMayBeMoved)
					{
						return false;
					}

					for (var slot = field.Slot; slot >= 0; slot = field.Plan[slot].Parent)
					{
						if (mask.At(slot) != Availability.Live)
						{
							return false;
						}
					}
				}

				if (selected is MirIndexAddress index)
				{
					current = index.Receiver;
				}
				else if (selected is MirFieldAddress member)
				{
					current = member.Receiver;
				}
				else
				{
					break;
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Checks whether the type has a nonempty tracked struct field plan.
	/// </summary>
	private bool HasFieldState(TypeIdentity type)
	{
		return _fieldPlans.TryGetValue(type, out var plan) && !plan.IsEmpty;
	}

	/// <summary>
	/// Identifies one local field preorder interval for a tracked struct place.
	/// </summary>
	private readonly record struct StructPlace(HirLocalId Local, ImmutableArray<OwnershipStructStatePlan.FieldSlot> Plan, int Slot, int End);

	/// <summary>
	/// Resolves a direct local and its owned field path to the contiguous
	/// preorder interval of its subtree. Different field ordinals never
	/// become equal merely because their types or physical layouts match.
	/// </summary>
	private StructPlace? DirectStruct(MirPlaceId place)
	{
		return MirDirectPlace.Resolve(body, place) is { } direct ? StructPath(direct) : null;
	}

	/// <summary>
	/// Resolves a direct local field path into its tracked preorder struct slot interval.
	/// </summary>
	private StructPlace? StructPath(MirDirectPlace resolved)
	{
		var key = resolved.Key;

		if (!HasFieldState(resolved.RootType))
		{
			return null;
		}

		if (key.Projections.Any(projection => projection.Kind != PlaceProjectionKind.Field))
		{
			return null;
		}

		var plan = _fieldPlans[resolved.RootType];
		var slot = -1;

		foreach (var projection in key.Projections)
		{
			var child = -1;

			for (var candidate = slot + 1; candidate < plan.Length; candidate++)
			{
				if (plan[candidate].Parent == slot && plan[candidate].FieldOrdinal == projection.Ordinal)
				{
					child = candidate;

					break;
				}
			}

			if (child < 0)
			{
				return null;
			}

			slot = child;
		}

		return new StructPlace(resolved.Local, plan, slot, slot < 0 ? plan.Length : SubtreeEnd(plan, slot));
	}

	/// <summary>
	/// The borrowed replacement subset has one exact local stack owner
	/// or a tracked destructor leaf of a finite resource struct tree.
	/// A singleton root without its evaluated path is insufficient.
	/// </summary>
	private MirDirectPlace? ExactBorrowedOwner(MirPlaceId place, MirReferenceOrigins origins)
	{
		if (Instruction(place) is not MirDereferenceAddress { IsWritable: true } dereference)
		{
			return null;
		}

		if (body.StorageShapes.GetValueOrDefault(dereference.Type) is not HirStructShape { Destructor: not null } leaf)
		{
			return null;
		}

		if (!leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
		{
			return null;
		}

		if (origins.ExactPlace(body, place) is not { HasDynamicIndex: false } target)
		{
			return null;
		}

		if (body.Locals[target.Local.Ordinal] is not { IsParameter: false, IsHeapAllocated: false, IsMutable: true })
		{
			return null;
		}

		if (target.Projections.IsEmpty)
		{
			return target.RootType.Equals(dereference.Type) ? target : null;
		}

		if (StructPath(target) is not { Slot: >= 0 } field)
		{
			return null;
		}

		if (!field.Plan[field.Slot].Type.Equals(dereference.Type))
		{
			return null;
		}

		return field.End == field.Slot + 1 ? target : null;
	}

	/// <summary>
	/// A whole-live disposition must hold on every incoming alternative.
	/// An unavailable or unknown ancestor cannot authorize a destructor.
	/// </summary>
	private bool IsLiveBorrowedOwner(MirDirectPlace target, ImmutableDictionary<HirLocalId, Mask> locals)
	{
		var mask = locals.GetValueOrDefault(target.Local, Mask.Unknown);
		if (mask.RootMayBeMoved)
			return false;

		if (target.Projections.IsEmpty)
			return mask.At(0) == Availability.Live;

		if (StructPath(target) is not { } field)
			return false;

		for (var slot = field.Slot; slot >= 0; slot = field.Plan[slot].Parent)
		{
			if (mask.At(slot) != Availability.Live)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Returns the exclusive end of a preorder subtree.
	/// </summary>
	private static int SubtreeEnd(ImmutableArray<OwnershipStructStatePlan.FieldSlot> plan, int slot)
	{
		var end = slot + 1;

		while (end < plan.Length && plan[end].Parent >= slot)
		{
			end++;
		}

		return end;
	}

	/// <summary>
	/// A moved ancestor makes its entire projected subtree unavailable.
	/// </summary>
	private static bool IsUnavailable(Mask mask, StructPlace field)
	{
		for (var slot = field.Slot; slot >= 0; slot = field.Plan[slot].Parent)
		{
			if (mask.At(slot) == Availability.Unavailable)
				return true;
		}

		return false;
	}

	/// <summary>
	/// A transaction without old-owner cleanup requires proof of
	/// absence on every alternative. A conditional initialization may
	/// leave a live child even when no slot is definitely live.
	/// </summary>
	private static bool MayHaveLiveField(Mask mask, StructPlace field)
	{
		if (mask.RootMoved || IsUnavailable(mask, field))
			return false;

		for (var slot = Math.Max(0, field.Slot); slot < field.End; slot++)
		{
			if (mask.At(slot) != Availability.Unavailable)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Aggregate formation preserves the actual state of each staged child;
	/// a partially transferred child is not promoted to a fully live tree.
	/// </summary>
	private Mask FormStructMask(MirStructValue structure, ImmutableDictionary<MirValueId, Mask> values)
	{
		var plan = _fieldPlans[structure.Type];
		var result = Mask.Live;

		for (var slot = 0; slot < plan.Length;)
		{
			var end = SubtreeEnd(plan, slot);
			var operand = structure.Fields.Single(field => field.FieldOrdinal == plan[slot].FieldOrdinal).Value;
			var mask = values.GetValueOrDefault(operand, Mask.Unknown);

			for (var child = slot + 1; child < end; child++)
			{
				result = result.Set(child, mask.At(child - slot - 1));
			}

			slot = end;
		}

		return result;
	}

	/// <summary>
	/// Installs a staged root or subtree and only updates the corresponding
	/// logical slots. Ancestors become available for projection cleanup.
	/// </summary>
	private static Mask InstallFieldState(Mask previous, StructPlace field, Mask staged)
	{
		if (field.Slot < 0)
			return staged with { RootMoved = false, RootConditionallyMoved = false };

		for (var slot = field.Slot; slot >= 0; slot = field.Plan[slot].Parent)
		{
			previous = previous.Set(slot, Availability.Live);
		}

		for (var slot = field.Slot + 1; slot < field.End; slot++)
		{
			previous = previous.Set(slot, staged.At(slot - field.Slot - 1));
		}

		return previous;
	}

	/// <summary>
	/// Rejects a missing old-owner cleanup when the selected destination
	/// certainly contains an obligation. A dynamic index requires all
	/// possible slots to be live for this definite contradiction.
	/// Sparse masks avoid enumerating the array extent.
	/// </summary>
	private bool HasKnownLiveArraySlot(MirPlaceId place, (HirLocalId Local, bool Whole, int? Index) destination,
		ImmutableDictionary<HirLocalId, Mask> locals)
	{
		var mask = locals.GetValueOrDefault(destination.Local, Mask.Unknown);
		if (mask.RootMoved)
			return false;

		if (destination.Index is { } index)
			return mask.At(index) == Availability.Live;

		var extent = Instruction(place) is MirIndexAddress projection ? projection.Extent
			: ((HirArrayShape)body.StorageShapes[body.Locals[destination.Local.Ordinal].Type]).Extent;
		var liveSlots = mask.Slots.Count(pair => pair.Value == Availability.Live);

		if (mask.Default == Availability.Live)
		{
			liveSlots += extent - mask.Slots.Count;
		}

		return destination.Whole ? liveSlots > 0 : liveSlots == extent;
	}

	/// <summary>
	/// Checks whether the type is an owned direct fixed-array storage shape.
	/// </summary>
	private bool IsArray(TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirArrayShape && MirTypeContracts.IsOwned(type, body.StorageShapes);
	}

	/// <summary>
	/// Only direct array storage and its immediate logical slots belong to
	/// this finite proof. Indirect aliases require the later effect analysis.
	/// The canonical place key supplies slot identity, while a runtime-selected
	/// index remains explicit uncertainty rather than a fixed ordinal.
	/// </summary>
	private (HirLocalId Local, bool Whole, int? Index)? DirectArray(MirPlaceId place)
	{
		if (DirectArrayPlace(place) is not { } key || !key.TryGetLocalId(out var local))
			return null;

		if (key.Projections.IsEmpty)
			return (local, true, null);

		if (key.Projections.Length != 1)
			return null;

		var projection = key.Projections[0];

		return projection.Kind switch
		{
			PlaceProjectionKind.FixedIndex => (local, false, projection.FixedIndexValue),
			PlaceProjectionKind.DynamicIndex => (local, false, null),
			_ => null
		};
	}

	/// <summary>
	/// Resolves an inline local array root or one direct element projection.
	/// </summary>
	private PlaceKey? DirectArrayPlace(MirPlaceId place)
	{
		if (MirDirectPlace.ResolvePlace(body, place) is not { } key)
		{
			return null;
		}

		if (!key.StorageId.IsInlineLocal || !IsArray(key.Root.Type))
		{
			return null;
		}

		if (key.Projections.IsEmpty)
		{
			return key;
		}

		if (key.Projections.Length != 1)
		{
			return null;
		}

		return key.Projections[0].Kind is PlaceProjectionKind.FixedIndex or PlaceProjectionKind.DynamicIndex
			? key : null;
	}

	/// <summary>
	/// Reads the place-producing instruction at the selected place identity.
	/// </summary>
	private MirInstruction Instruction(MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

	/// <summary>
	/// Reads the value-producing instruction at the selected value identity.
	/// </summary>
	private MirInstruction Instruction(MirValueId value)
	{
		return body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal];
	}
}
