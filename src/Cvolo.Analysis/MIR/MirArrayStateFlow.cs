using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Tracks definite availability facts for direct fixed-array owners within
/// the existing cleanup activation traversal. A transfer preserves holes;
/// joins retain only common facts. Unknown facts are not liveness proofs.
/// This is not the final effect, borrow or runtime state analysis.
/// </summary>
internal sealed class MirArrayStateFlow(MirBody body, IReadOnlyDictionary<HirRegionId, MirScope> scopes)
{
	internal enum Availability
	{
		Unknown,
		Live,
		Unavailable
	}

	/// <summary>
	/// Sparse logical slot facts, independent of payload layout and extent.
	/// A transferred root is different from a root with no live slots.
	/// </summary>
	internal sealed record Mask(bool RootMoved, Availability Default, ImmutableDictionary<int, Availability> Slots)
	{
		internal static Mask Unknown => new(false, Availability.Unknown, ImmutableDictionary<int, Availability>.Empty);
		internal static Mask Live => Unknown with { Default = Availability.Live };
		internal static Mask Unavailable => Unknown with { Default = Availability.Unavailable };
		internal static Mask Moved => Unavailable with { RootMoved = true };

		internal Availability At(int slot)
		{
			return Slots.GetValueOrDefault(slot, Default);
		}

		internal Mask Set(int slot, Availability availability)
		{
			return this with { Slots = availability == Default ? Slots.Remove(slot) : Slots.SetItem(slot, availability) };
		}

		internal Mask ForgetSlots()
		{
			return Unknown with { RootMoved = RootMoved };
		}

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
					result.Add(slot, common);
			}

			return new Mask(RootMoved && other.RootMoved, baseline, result.ToImmutable());
		}

		internal bool Equivalent(Mask other)
		{
			return RootMoved == other.RootMoved && Default == other.Default && Slots.Count == other.Slots.Count
				&& Slots.All(pair => other.Slots.TryGetValue(pair.Key, out var state) && state == pair.Value);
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

		internal static Snapshot Empty => new(ImmutableDictionary<HirLocalId, Mask>.Empty, ImmutableDictionary<MirValueId, Mask>.Empty);

		internal Snapshot Join(Snapshot other)
		{
			var pending = PendingCaptures;
			foreach (var (key, mask) in other.PendingCaptures)
			{
				pending = pending.SetItem(key, pending.TryGetValue(key, out var previous) ? previous.Join(mask) : mask);
			}

			return new Snapshot(JoinFacts(Locals, other.Locals), JoinFacts(Values, other.Values)) { PendingCaptures = pending };
		}

		internal bool Equivalent(Snapshot other)
		{
			return SameFacts(Locals, other.Locals) && SameFacts(Values, other.Values)
				&& SameFacts(PendingCaptures, other.PendingCaptures);
		}

		private static ImmutableDictionary<TKey, Mask> JoinFacts<TKey>(ImmutableDictionary<TKey, Mask> left, ImmutableDictionary<TKey, Mask> right) where TKey : notnull
		{
			var result = ImmutableDictionary.CreateBuilder<TKey, Mask>();
			foreach (var (key, first) in left)
			{
				if (!right.TryGetValue(key, out var second))
					continue;

				var common = first.Join(second);
				if (!common.Equivalent(Mask.Unknown))
					result.Add(key, common);
			}

			return result.ToImmutable();
		}

		private static bool SameFacts<TKey>(ImmutableDictionary<TKey, Mask> left, ImmutableDictionary<TKey, Mask> right) where TKey : notnull
		{
			return left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && pair.Value.Equivalent(value));
		}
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
		var id = new MirValueId(block.Id, ordinal);
		var instruction = block.Instructions[ordinal];
		switch (instruction)
		{
			case MirStorageBegin begin when IsArray(body.Locals[begin.Local.Ordinal].Type):
				locals = locals.SetItem(begin.Local, Mask.Unavailable);
				break;

			case MirArrayValue array when IsArray(array.Type):
				values = values.SetItem(id, Mask.Live);
				break;

			case MirStageMove move:
			{
				if (DirectArray(move.Source) is not { } source)
					break;

				var mask = locals.GetValueOrDefault(source.Local, Mask.Unknown);
				if (source.Whole)
				{
					if (validate && mask.RootMoved)
						return false;

					values = values.SetItem(id, mask with { RootMoved = false });
					locals = locals.SetItem(source.Local, Mask.Moved);
				}
				else
				{
					if (validate && !move.RuntimeSelected && (mask.RootMoved
						|| source.Index is { } fixedSlot && mask.At(fixedSlot) == Availability.Unavailable))
						return false;

					var updated = source.Index is { } slot ? mask.Set(slot, Availability.Unavailable) : mask.ForgetSlots();
					locals = locals.SetItem(source.Local, updated);
				}

				break;
			}

			case MirDeferRegister registration:
				foreach (var capture in registration.Snapshots)
				{
					if (!capture.Destination.HasValue || !IsArray(body.Locals[capture.Local.Ordinal].Type))
						continue;

					var mask = values.GetValueOrDefault(capture.Value, Mask.Unknown);
					pending = pending.SetItem(capture.Local, pending.TryGetValue(capture.Local, out var previous) ? previous.Join(mask) : mask);
				}
				break;

			case MirTakeDeferOwner take when IsArray(take.Type):
				values = values.SetItem(id, pending.GetValueOrDefault(take.Source, Mask.Unknown));
				break;

			case MirInitialize initialize when IsArray(body.Locals[initialize.Local.Ordinal].Type):
				locals = locals.SetItem(initialize.Local, values.GetValueOrDefault(initialize.Value, Mask.Unknown));
				break;

			case MirInstallReplacement install when DirectArray(install.Destination) is { } destination:
			{
				if (destination.Whole)
				{
					locals = locals.SetItem(destination.Local, values.GetValueOrDefault(install.Staged, Mask.Unknown));
					break;
				}

				var mask = locals.GetValueOrDefault(destination.Local, Mask.Unknown);
				if (validate && mask.RootMoved)
					return false;

				var updated = destination.Index is { } slot ? mask.Set(slot, Availability.Live) : mask.ForgetSlots();
				locals = locals.SetItem(destination.Local, updated);
				break;
			}

			case MirBorrow { IsMutable: true } borrow when DirectArray(borrow.Place) is { } borrowed:
				locals = locals.SetItem(borrowed.Local, locals.GetValueOrDefault(borrowed.Local, Mask.Unknown).ForgetSlots());
				break;

			case MirCleanupValue resumed when IsArray(resumed.Type):
			{
				var enter = (MirEnterCleanup)body.Blocks[resumed.Invocation.Ordinal].Terminator;
				if (enter.Staged is { } staged)
				{
					values = values.SetItem(id, values.GetValueOrDefault(staged, Mask.Unknown)).Remove(staged);
				}

				break;
			}

			case MirBlockParameter:
				break;

			case MirValueInstruction value when IsArray(value.Type):
				values = values.Remove(id);
				break;
		}

		foreach (var operand in consumed)
		{
			values = values.Remove(operand);
		}

		state = new Snapshot(locals, values) { PendingCaptures = pending };
		return true;
	}

	/// <summary>
	/// A direct constant-index liveness query refines its selected slot.
	/// A false result for an invalid index establishes no vacant slot.
	/// </summary>
	internal Snapshot Refine(MirTerminator terminator, MirEdge edge, Snapshot state)
	{
		if (terminator is not MirBranch branch || Instruction(branch.Condition) is not MirIsLive query
			|| Instruction(query.Index) is not MirIntegerConstant index || index.Value >= (ulong)query.Extent
			|| Instruction(query.Array) is not MirLocalAddress array || branch.WhenTrue.Target == branch.WhenFalse.Target)
			return state;

		var mask = state.Locals.GetValueOrDefault(array.Local, Mask.Unknown);
		var availability = edge == branch.WhenTrue ? Availability.Live : Availability.Unavailable;
		return state with { Locals = state.Locals.SetItem(array.Local, mask.Set((int)index.Value, availability)) };
	}

	/// <summary>
	/// Scope exit removes local state, whereas block arguments transfer
	/// their actual staged state into the destination parameter identity.
	/// </summary>
	internal Snapshot Follow(MirEdge edge, Snapshot state)
	{
		var locals = state.Locals;
		foreach (var scope in edge.ExitedScopes)
		{
			locals = locals.RemoveRange(scopes[scope].OwnedCleanup);
		}

		var values = state.Values.RemoveRange(edge.Arguments);
		for (var index = 0; index < edge.Arguments.Length; index++)
		{
			var parameter = new MirValueId(edge.Target, index);
			if (Instruction(parameter) is MirBlockParameter value && IsArray(value.Type))
				values = values.SetItem(parameter, state.Values.GetValueOrDefault(edge.Arguments[index], Mask.Unknown));
		}

		return new Snapshot(locals, values) { PendingCaptures = state.PendingCaptures };
	}

	/// <summary>
	/// An empty dispatch discharges all registrations of that owner.
	/// A single pop cannot erase may-pending facts for repeated sites.
	/// </summary>
	internal Snapshot ClearDispatchedCaptures(MirDeferDispatch dispatch, Snapshot state)
	{
		var actions = dispatch.Arms.Select(arm => arm.Action).ToHashSet();
		var captures = body.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>())
			.Where(register => actions.Contains(register.Action)).SelectMany(register => register.Snapshots)
			.Select(snapshot => snapshot.Local);

		return state with { PendingCaptures = state.PendingCaptures.RemoveRange(captures) };
	}

	private bool IsArray(TypeIdentity type)
	{
		return body.StorageShapes.GetValueOrDefault(type) is HirArrayShape && MirTypeContracts.IsOwned(type, body.StorageShapes);
	}

	/// <summary>
	/// Only direct array storage and its immediate logical slots belong to
	/// this finite proof. Indirect aliases require the later effect analysis.
	/// </summary>
	private (HirLocalId Local, bool Whole, int? Index)? DirectArray(MirPlaceId place)
	{
		if (Instruction(place) is MirLocalAddress local && IsArray(local.Type))
			return (local.Local, true, null);

		if (Instruction(place) is MirIndexAddress projection
			&& Instruction(projection.Receiver) is MirLocalAddress root && IsArray(root.Type))
		{
			int? index = Instruction(projection.Index) is MirIntegerConstant literal && literal.Value < (ulong)projection.Extent
				? (int)literal.Value : null;
			return (root.Local, false, index);
		}

		return null;
	}

	private MirInstruction Instruction(MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

	private MirInstruction Instruction(MirValueId value)
	{
		return body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal];
	}
}
