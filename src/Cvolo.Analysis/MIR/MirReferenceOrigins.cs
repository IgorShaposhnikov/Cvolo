using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Known possible local dependencies survive a join with an opaque origin.
/// Completeness is required for narrowing an effect; expiration is a
/// separate may fact and cannot be erased by a new storage activation.
/// </summary>
internal sealed record MirOriginFact(ImmutableHashSet<HirLocalId> Roots, bool IsComplete = true, bool MayBeExpired = false)
{
	internal static MirOriginFact Unknown => new(ImmutableHashSet<HirLocalId>.Empty, false);

	internal MirOriginFact Join(MirOriginFact other)
	{
		return new MirOriginFact(Roots.Union(other.Roots), IsComplete && other.IsComplete, MayBeExpired || other.MayBeExpired);
	}

	internal MirOriginFact EndStorage(ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded)
	{
		if (!Roots.Overlaps(ended))
			return this;

		// Heap ownership escape still lacks a verified transfer contract.
		// Ending its lexical slot loses precision, not proof of release.
		return new MirOriginFact(Roots.Except(ended), false, MayBeExpired || Roots.Overlaps(stackEnded));
	}

	internal bool Equivalent(MirOriginFact other)
	{
		return IsComplete == other.IsComplete && MayBeExpired == other.MayBeExpired && Roots.SetEquals(other.Roots);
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
	internal static MirReferenceOrigins Empty => new(
		ImmutableDictionary<HirLocalId, MirOriginFact>.Empty,
		ImmutableDictionary<MirValueId, MirOriginFact>.Empty,
		ImmutableDictionary<MirBlockId, MirOriginFact>.Empty);

	internal MirReferenceOrigins Join(MirReferenceOrigins other)
	{
		return new MirReferenceOrigins(JoinFacts(Locals, other.Locals), JoinFacts(Values, other.Values),
			JoinFacts(Suspended, other.Suspended));
	}

	internal bool Equivalent(MirReferenceOrigins other)
	{
		return SameFacts(Locals, other.Locals) && SameFacts(Values, other.Values) && SameFacts(Suspended, other.Suspended);
	}

	/// <summary>
	/// Ends the current storage generation. A reference to an ended
	/// stack instance remains expired even when the same lexical root
	/// is activated on a later iteration.
	/// </summary>
	internal MirReferenceOrigins EndStorage(ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded)
	{
		return new MirReferenceOrigins(EndFacts(Locals.RemoveRange(ended), ended, stackEnded),
			EndFacts(Values, ended, stackEnded), EndFacts(Suspended, ended, stackEnded));
	}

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

		return (this with { Values = values }).EndStorage(ended, stackEnded);
	}

	internal MirReferenceOrigins Apply(MirBody body, MirBlock block, int ordinal)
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

			case MirInitialize initialize when body.StorageShapes.GetValueOrDefault(body.Locals[initialize.Local.Ordinal].Type) is HirReferenceShape:
				return this with { Locals = Set(Locals, initialize.Local, Get(Values, initialize.Value)) };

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
					MirBorrow borrow => Origin(body, borrow.Place),
					MirSliceView view => Origin(body, view.Array),
					MirQualifyReference qualify => Get(Values, qualify.Operand),
					MirRead read when Instruction(body, read.Place) is MirLocalAddress local => Get(Locals, local.Local),
					_ => MirOriginFact.Unknown
				};

				return this with { Values = Set(Values, id, fact) };
			}

			case MirValueInstruction:
				return this with { Values = Values.Remove(id) };

			default:
				return this;
		}
	}

	/// <summary>
	/// Resolves an exhaustive, unexpired set for targeted effect invalidation.
	/// A partial set may prove an invalid dependency but cannot narrow effects.
	/// </summary>
	internal ImmutableHashSet<HirLocalId>? Resolve(MirBody body, MirPlaceId place)
	{
		var fact = Origin(body, place);
		return fact.IsComplete && !fact.MayBeExpired ? fact.Roots : null;
	}

	private MirOriginFact Origin(MirBody body, MirPlaceId place)
	{
		while (true)
		{
			switch (Instruction(body, place))
			{
				case MirLocalAddress local:
					return new MirOriginFact(ImmutableHashSet.Create(local.Local));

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
	/// exiting stack storage. Reference parameters read from their slots
	/// remain unknown caller origins; by-value parameter storage is local.
	/// This rejects known contradictions, not unproved external lifetimes.
	/// </summary>
	internal bool CanReturn(MirValueId value, ImmutableHashSet<HirLocalId> exitingStack)
	{
		var fact = Get(Values, value);
		return !fact.MayBeExpired && !fact.Roots.Overlaps(exitingStack);
	}

	internal bool HasExpiredUse(IEnumerable<MirValueId> values)
	{
		return values.Any(value => Get(Values, value).MayBeExpired);
	}

	private static bool CarriesOrigin(MirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirReferenceShape or HirSliceShape;
	}

	private static MirInstruction Instruction(MirBody body, MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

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

	private static ImmutableDictionary<TKey, MirOriginFact> EndFacts<TKey>(
		ImmutableDictionary<TKey, MirOriginFact> facts, ImmutableHashSet<HirLocalId> ended, ImmutableHashSet<HirLocalId> stackEnded) where TKey : notnull
	{
		if (ended.IsEmpty)
			return facts;

		var result = facts;
		foreach (var (key, fact) in facts)
		{
			if (fact.Roots.Overlaps(ended))
				result = Set(result, key, fact.EndStorage(ended, stackEnded));
		}

		return result;
	}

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

	private static bool SameFacts<TKey>(ImmutableDictionary<TKey, MirOriginFact> first, ImmutableDictionary<TKey, MirOriginFact> second) where TKey : notnull
	{
		return first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var fact) && pair.Value.Equivalent(fact));
	}
}
