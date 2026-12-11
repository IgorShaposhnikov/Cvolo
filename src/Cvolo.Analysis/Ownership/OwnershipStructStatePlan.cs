using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Selects the logical field-state domain of a finite resource struct tree.
/// Declaration order and parent identity are independent of physical layout.
/// A custom destructor remains an opaque whole-resource leaf.
/// </summary>
public static class OwnershipStructStatePlan
{
	internal readonly record struct FieldSlot(int Parent, int FieldOrdinal, TypeIdentity Type);

	/// <summary>
	/// Returns the mask extent admitted by binding and the legacy LLVM adapter.
	/// Zero means no supported independent field-state transport.
	/// </summary>
	public static int GetFieldStateCount(TypeSymbol type, BindingContext context)
	{
		return Create(type, candidate => candidate.Identity, candidate =>
			candidate is StructTypeSymbol structure
				? (context.Destructors.ContainsKey(structure.Identity), structure.Fields.Select(field => field.Type).ToArray())
				: null).Length;
	}

	/// <summary>
	/// Reconstructs the same logical slots from frozen HIR shape contracts.
	/// No mutable symbol lookup is needed after binding.
	/// </summary>
	internal static ImmutableArray<FieldSlot> Create(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return Create(type, candidate => candidate, candidate =>
			shapes.GetValueOrDefault(candidate) is HirStructShape structure
				? (structure.Destructor is not null, structure.Fields.Select(field => field.Type).ToArray())
				: null);
	}

	/// <summary>
	/// Visits each owning field in declaration preorder. Unsupported leaves
	/// and recursive value shapes reject the entire plan, not a subset of it.
	/// </summary>
	private static ImmutableArray<FieldSlot> Create<T>(T root, Func<T, TypeIdentity> identity,
		Func<T, (bool HasDestructor, T[] Fields)?> describe)
	{
		var slots = ImmutableArray.CreateBuilder<FieldSlot>();
		var active = new HashSet<TypeIdentity>();
		return Visit(root, -1, -1) == true ? slots.ToImmutable() : [];

		bool? Visit(T candidate, int parent, int fieldOrdinal)
		{
			var type = identity(candidate);
			if (ScalarPrimitiveFacts.IsScalar(type))
				return false;

			if (describe(candidate) is not { } shape || !active.Add(type))
				return null;

			try
			{
				if (shape.HasDestructor)
				{
					if (!shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(identity(field))))
						return null;

					if (fieldOrdinal >= 0)
						slots.Add(new FieldSlot(parent, fieldOrdinal, type));

					return true;
				}

				var offset = slots.Count;
				if (fieldOrdinal >= 0)
					slots.Add(new FieldSlot(parent, fieldOrdinal, type));

				var childParent = fieldOrdinal < 0 ? -1 : offset;
				var owned = false;
				for (var index = 0; index < shape.Fields.Length; index++)
				{
					var child = Visit(shape.Fields[index], childParent, index);
					if (child is null)
						return null;

					owned |= child.Value;
				}

				if (!owned && fieldOrdinal >= 0)
					slots.RemoveAt(offset);

				return owned;
			}
			finally
			{
				active.Remove(type);
			}
		}
	}
}
