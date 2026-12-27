using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Selects the logical field-state domain of a finite resource struct tree.
/// Declaration order and parent identity are independent of physical layout.
/// Tagged values and custom destructors retain whole-value responsibility.
/// Complete owning array fields retain one abstract obligation; their
/// independent partial element access still requires a separate contract.
/// </summary>
public static class OwnershipStructStatePlan
{
	internal readonly record struct FieldSlot(int Parent, int FieldOrdinal, TypeIdentity Type)
	{
		/// <summary>
		/// Stable canonical field projection for this logical slot; member
		/// spelling and physical layout offset are not part of identity.
		/// </summary>
		internal PlaceProjection Projection(TypeIdentity declaringType)
		{
			return PlaceProjection.Field(new PlaceMemberId(declaringType, FieldOrdinal), Type);
		}
	}

	/// <summary>
	/// Projects a path of finite logical field slots from a canonical root.
	/// The chain is declaration order, independent of physical layout.
	/// </summary>
	internal static PlaceKey ProjectSlot(PlaceKey root, ImmutableArray<FieldSlot> plan, int slot)
	{
		if (slot < 0 || slot >= plan.Length)
		{
			return root;
		}

		var chain = new List<FieldSlot>();
		for (var current = slot; current >= 0; current = plan[current].Parent)
		{
			chain.Add(plan[current]);
		}

		chain.Reverse();
		var result = root;
		var declaringType = root.ResultType;
		foreach (var field in chain)
		{
			result = result.Append(field.Projection(declaringType));
			declaringType = field.Type;
		}

		return result;
	}

	private enum ShapeKind
	{
		Detached,
		OwnedLeaf,
		Structure,
		Destructor,
		Tagged,
		Array
	}

	private sealed record Shape<T>(ShapeKind Kind, T[] Children);

	/// <summary>
	/// Returns the mask extent admitted by binding and the legacy LLVM adapter.
	/// Zero means no supported independent field-state transport.
	/// </summary>
	public static int GetFieldStateCount(TypeSymbol type, BindingContext context)
	{
		return Create(type, context).Length;
	}

	/// <summary>
	/// Projects exactly the selected state slots onto the transitional
	/// emitter's local-name paths. The emitter must not invent a second
	/// field inventory for mixed structs and whole tagged children.
	/// </summary>
	public static ImmutableArray<string> GetFieldStatePaths(TypeSymbol type, BindingContext context, string root)
	{
		var plan = Create(type, context);
		var paths = ImmutableArray.CreateBuilder<string>(plan.Length);
		var types = new List<TypeSymbol>(plan.Length);
		foreach (var slot in plan)
		{
			var parent = slot.Parent < 0 ? type : types[slot.Parent];
			var field = ((StructTypeSymbol)parent).Fields[slot.FieldOrdinal];
			var prefix = slot.Parent < 0 ? root : paths[slot.Parent];
			paths.Add($"{prefix}.{field.Name}");
			types.Add(field.Type);
		}

		return paths.ToImmutable();
	}

	private static ImmutableArray<FieldSlot> Create(TypeSymbol type, BindingContext context)
	{
		return Create(type, candidate => candidate.Identity, candidate =>
		{
			if (ScalarPrimitiveFacts.IsScalar(candidate.Identity) || candidate.Equals(TypeSymbol.Void))
				return new Shape<TypeSymbol>(ShapeKind.Detached, []);
			if (candidate.Equals(TypeSymbol.String))
				return new Shape<TypeSymbol>(ShapeKind.OwnedLeaf, []);

			if (candidate.Identity.IsDependent || candidate.OpenApplication is not null)
				return null;

			return candidate switch
			{
				EnumTypeSymbol => new Shape<TypeSymbol>(ShapeKind.Detached, []),
				StructTypeSymbol structure when structure.IsLayoutComplete && structure.ProjectOpenFields is null
					&& structure.EmbeddedType is null && !structure.IsCanonicalFormatter && structure.Fields.All(field => !field.IsCycleCut)
					=> new Shape<TypeSymbol>(context.Destructors.ContainsKey(structure.Identity) ? ShapeKind.Destructor : ShapeKind.Structure,
						structure.Fields.Select(field => field.Type).ToArray()),
				UnionTypeSymbol { IsUnsafe: false, IsNpoEligible: false, IsLayoutComplete: true } union when union.ProjectOpenFields is null
					=> new Shape<TypeSymbol>(ShapeKind.Tagged, union.Fields.Select(field => field.Type).ToArray()),
				ArrayTypeSymbol { Size: > 0 } array => new Shape<TypeSymbol>(ShapeKind.Array, [array.ElementType]),
				_ => null
			};
		});
	}

	/// <summary>
	/// Reconstructs the same logical slots from frozen HIR shape contracts.
	/// No mutable symbol lookup is needed after binding.
	/// </summary>
	internal static ImmutableArray<FieldSlot> Create(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return Create(type, candidate => candidate, candidate =>
		{
			if (ScalarPrimitiveFacts.IsScalar(candidate) || candidate.Equals(TypeSymbol.Void.Identity))
				return new Shape<TypeIdentity>(ShapeKind.Detached, []);
			if (candidate.Equals(TypeSymbol.String.Identity))
				return new Shape<TypeIdentity>(ShapeKind.OwnedLeaf, []);

			if (candidate.IsDependent)
				return null;

			return shapes.GetValueOrDefault(candidate) switch
			{
				HirEnumShape => new Shape<TypeIdentity>(ShapeKind.Detached, []),
				HirStructShape structure when !structure.Fields.IsDefault
					=> new Shape<TypeIdentity>(structure.Destructor is null ? ShapeKind.Structure : ShapeKind.Destructor,
						structure.Fields.Select(field => field.Type).ToArray()),
				HirOptionShape { IsNpo: false } option => new Shape<TypeIdentity>(ShapeKind.Tagged, [option.Payload]),
				HirResultShape result => new Shape<TypeIdentity>(ShapeKind.Tagged, [result.Ok.Payload, result.Err.Payload]),
				HirUnionShape union when !union.Variants.IsDefaultOrEmpty
					=> new Shape<TypeIdentity>(ShapeKind.Tagged, union.Variants.Select(field => field.Type).ToArray()),
				HirArrayShape { Extent: > 0 } array => new Shape<TypeIdentity>(ShapeKind.Array, [array.Element]),
				_ => null
			};
		});
	}

	/// <summary>
	/// First classify complete payload shapes, then expand only independent
	/// struct fields. A whole tagged or destructor child contributes one
	/// slot, regardless of its internal active variant or child recipe.
	/// Neither a recursive shape nor an unknown leaf can authorize a plan.
	/// </summary>
	private static ImmutableArray<FieldSlot> Create<T>(T root, Func<T, TypeIdentity> identity, Func<T, Shape<T>?> describe)
	{
		var facts = new Dictionary<TypeIdentity, (Shape<T> Shape, bool Owned)>();
		var active = new HashSet<TypeIdentity>();
		if (Classify(root) != true || facts[identity(root)].Shape.Kind != ShapeKind.Structure)
			return [];

		var slots = ImmutableArray.CreateBuilder<FieldSlot>();
		return Append(root, -1, -1) ? slots.ToImmutable() : [];

		bool? Classify(T candidate)
		{
			var type = identity(candidate);
			if (facts.TryGetValue(type, out var existing))
				return existing.Owned;

			if (describe(candidate) is not { } shape || !active.Add(type))
				return null;

			try
			{
				var owned = shape.Kind is ShapeKind.Destructor or ShapeKind.OwnedLeaf;
				foreach (var child in shape.Children)
				{
					if (Classify(child) is not { } childOwned)
						return null;

					owned |= childOwned;
				}

				facts.Add(type, (shape, owned));
				return owned;
			}
			finally
			{
				active.Remove(type);
			}
		}

		bool Append(T candidate, int parent, int fieldOrdinal)
		{
			var type = identity(candidate);
			var (shape, owned) = facts[type];
			if (!owned)
				return true;

			// An array field is a complete payload in this domain. Its
			// independent mask is checked at the formation boundary.
			var slot = parent;
			if (fieldOrdinal >= 0)
			{
				slot = slots.Count;
				slots.Add(new FieldSlot(parent, fieldOrdinal, type));
			}

			if (shape.Kind != ShapeKind.Structure)
				return true;

			for (var ordinal = 0; ordinal < shape.Children.Length; ordinal++)
			{
				if (!Append(shape.Children[ordinal], slot, ordinal))
					return false;
			}

			return true;
		}
	}
}
