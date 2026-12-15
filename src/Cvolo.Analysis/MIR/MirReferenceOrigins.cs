using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Finite may-origin facts for evaluated reference and slice values.
/// Each known set contains all possible local storage roots, not proof
/// of a current storage generation, precise projection or singleton.
/// A missing fact is unknown, including external and opaque call results.
/// </summary>
internal sealed record MirReferenceOrigins(
	ImmutableDictionary<HirLocalId, ImmutableHashSet<HirLocalId>> Locals,
	ImmutableDictionary<MirValueId, ImmutableHashSet<HirLocalId>> Values,
	ImmutableDictionary<MirBlockId, ImmutableHashSet<HirLocalId>> Suspended)
{
	internal static MirReferenceOrigins Empty => new(
		ImmutableDictionary<HirLocalId, ImmutableHashSet<HirLocalId>>.Empty,
		ImmutableDictionary<MirValueId, ImmutableHashSet<HirLocalId>>.Empty,
		ImmutableDictionary<MirBlockId, ImmutableHashSet<HirLocalId>>.Empty);

	/// <summary>
	/// All reachable origins participate in a join. An unknown incoming
	/// value dominates known alternatives; no path is selected arbitrarily.
	/// </summary>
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
	/// Ends the storage instance and forgets every known set that depended
	/// on it. Reusing a lexical root in a loop cannot revive an old loan.
	/// Other alternatives are not retained as if they were exhaustive.
	/// </summary>
	internal MirReferenceOrigins EndStorage(ImmutableHashSet<HirLocalId> ended)
	{
		return new MirReferenceOrigins(Forget(Locals.RemoveRange(ended), ended), Forget(Values, ended), Forget(Suspended, ended));
	}

	internal MirReferenceOrigins Suspend(MirBlockId invocation, MirValueId value)
	{
		return this with { Suspended = Set(Suspended, invocation, Values.GetValueOrDefault(value)), Values = Values.Remove(value) };
	}

	/// <summary>
	/// Edge arguments are evaluated before scope exit. Transport the
	/// captured alternatives, then invalidate any ended origin in the
	/// resulting state, including newly installed block parameters.
	/// </summary>
	internal MirReferenceOrigins Follow(MirEdge edge, ImmutableHashSet<HirLocalId> ended)
	{
		var values = Values;
		for (var index = 0; index < edge.Arguments.Length; index++)
		{
			values = Set(values, new MirValueId(edge.Target, index), Values.GetValueOrDefault(edge.Arguments[index]));
		}

		return (this with { Values = values }).EndStorage(ended);
	}

	internal MirReferenceOrigins Apply(MirBody body, MirBlock block, int ordinal)
	{
		var instruction = block.Instructions[ordinal];
		var id = new MirValueId(block.Id, ordinal);
		var state = this;
		switch (instruction)
		{
			case MirStorageBegin begin:
				return EndStorage(ImmutableHashSet.Create(begin.Local));

			case MirInitialize initialize when body.StorageShapes.GetValueOrDefault(body.Locals[initialize.Local.Ordinal].Type) is HirReferenceShape:
				return this with { Locals = Set(Locals, initialize.Local, Values.GetValueOrDefault(initialize.Value)) };

			case MirRebindReference rebind when Instruction(body, rebind.Slot) is MirLocalAddress slot:
				return this with { Locals = Set(Locals, slot.Local, Values.GetValueOrDefault(rebind.Value)) };

			case MirCleanupValue resumed:
				state = this with { Values = Set(Values, id, Suspended.GetValueOrDefault(resumed.Invocation)),
					Suspended = Suspended.Remove(resumed.Invocation) };
				break;

			case MirBlockParameter:
				break;

			case MirValueInstruction value when CarriesOrigin(body, value.Type):
			{
				var roots = instruction switch
				{
					MirBorrow borrow => Resolve(body, borrow.Place),
					MirSliceView view => Resolve(body, view.Array),
					MirQualifyReference qualify => Values.GetValueOrDefault(qualify.Operand),
					MirRead read when Instruction(body, read.Place) is MirLocalAddress local => Locals.GetValueOrDefault(local.Local),
					_ => null
				};

				state = this with { Values = Set(Values, id, roots) };
				break;
			}

			case MirValueInstruction:
				state = this with { Values = Values.Remove(id) };
				break;
		}

		return state;
	}

	/// <summary>
	/// Resolves local-root alternatives through safe dereference and
	/// logical projections. Raw pointers, external roots and opaque
	/// handles do not establish an exhaustive safe target set.
	/// </summary>
	internal ImmutableHashSet<HirLocalId>? Resolve(MirBody body, MirPlaceId place)
	{
		while (true)
		{
			switch (Instruction(body, place))
			{
				case MirLocalAddress local:
					return ImmutableHashSet.Create(local.Local);

				case MirDereferenceAddress dereference:
					return Values.GetValueOrDefault(dereference.Reference);

				case MirSliceAddress slice:
					return Values.GetValueOrDefault(slice.Slice);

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
					return null;
			}
		}
	}

	private static bool CarriesOrigin(MirBody body, TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirReferenceShape or HirSliceShape;
	}

	private static MirInstruction Instruction(MirBody body, MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

	private static ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> Set<TKey>(
		ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> facts, TKey key, ImmutableHashSet<HirLocalId>? roots) where TKey : notnull
	{
		return roots is null ? facts.Remove(key) : facts.SetItem(key, roots);
	}

	private static ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> Forget<TKey>(
		ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> facts, ImmutableHashSet<HirLocalId> ended) where TKey : notnull
	{
		return ended.IsEmpty ? facts : facts.RemoveRange(facts.Where(pair => pair.Value.Overlaps(ended)).Select(pair => pair.Key));
	}

	private static ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> JoinFacts<TKey>(
		ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> first, ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> second) where TKey : notnull
	{
		var result = ImmutableDictionary.CreateBuilder<TKey, ImmutableHashSet<HirLocalId>>();
		foreach (var (key, roots) in first)
		{
			if (second.TryGetValue(key, out var alternatives))
				result.Add(key, roots.Union(alternatives));
		}

		return result.ToImmutable();
	}

	private static bool SameFacts<TKey>(ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> first,
		ImmutableDictionary<TKey, ImmutableHashSet<HirLocalId>> second) where TKey : notnull
	{
		return first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var roots) && pair.Value.SetEquals(roots));
	}
}
