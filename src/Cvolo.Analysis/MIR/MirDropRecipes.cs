using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

internal enum MirDropStepKind
{
	GuardAvailable,
	GuardWholeLive,
	SelectField,
	ReverseArraySlots,
	SelectActiveVariant,
	BeginDestroy,
	InvokeDestructor,
	RequiresChildAuthority,
	ChildDischargedByDestructor,
	SelectDestructorChild,
	Discharge,
	GuardBacking,
	ReleaseBacking,
	DischargeBacking,
	ReleaseStringPayload
}

/// <summary>
/// One operation of a logical destruction recipe. Parent identifies the
/// enclosing guarded operation in the same recipe. Array iteration uses
/// logical extent, and tagged selection uses declaration ordinal.
/// </summary>
internal sealed record MirDropStep(MirDropStepKind Kind, TypeIdentity Type, int Parent,
	int? Slot = null, TypeIdentity? Callable = null);

/// <summary>
/// Elaborates the frozen shape contracts without querying semantic symbols.
/// Availability guards precede projection/tag access, and pending destruction
/// brackets actual selected calls. A custom destructor with owned children
/// retains a D01a authority obligation for each owned direct child.
/// Exact definition evidence may resolve it on normal return, without
/// scheduling a second child destruction in the caller.
/// </summary>
internal static class MirDropRecipes
{
	internal static ImmutableDictionary<TypeIdentity, ImmutableArray<MirDropStep>> Create(MirBody body, MirCallEffects? effects = null)
	{
		var recipes = ImmutableDictionary.CreateBuilder<TypeIdentity, ImmutableArray<MirDropStep>>();
		foreach (var type in body.StorageShapes.Keys.Append(TypeSymbol.String.Identity).Distinct())
		{
			if (!MirTypeContracts.IsOwned(type, body.StorageShapes))
				continue;

			var steps = ImmutableArray.CreateBuilder<MirDropStep>();
			Build(type, -1, steps);
			recipes.Add(type, steps.ToImmutable());
		}

		return recipes.ToImmutable();

		void Build(TypeIdentity type, int parent, ImmutableArray<MirDropStep>.Builder steps)
		{
			var shape = body.StorageShapes.GetValueOrDefault(type);
			var guard = Add(shape is HirStructShape { Destructor: not null } ? MirDropStepKind.GuardWholeLive
				: MirDropStepKind.GuardAvailable, type, parent, steps);
			Add(MirDropStepKind.BeginDestroy, type, guard, steps);

			if (type.Equals(TypeSymbol.String.Identity))
			{
				Add(MirDropStepKind.ReleaseStringPayload, type, guard, steps);
				Add(MirDropStepKind.Discharge, type, guard, steps);
				return;
			}

			switch (shape)
			{
				case HirStructShape structure:
					if (structure.Destructor is { } destructor)
					{
						var invocation = Add(MirDropStepKind.InvokeDestructor, type, guard, steps, callable: destructor);
						var childAuthority = effects?.DestructorDischargesChildren(body, type, destructor) == true
							? MirDropStepKind.ChildDischargedByDestructor : MirDropStepKind.RequiresChildAuthority;
						for (var index = 0; index < structure.Fields.Length; index++)
						{
							var field = structure.Fields[index];
							if (Owned(field.Type))
								Add(childAuthority, field.Type, invocation, steps, slot: index, callable: destructor);
						}

						break;
					}

					for (var index = 0; index < structure.Fields.Length; index++)
					{
						AddChild(MirDropStepKind.SelectField, structure.Fields[index].Type, index, guard, steps);
					}

					break;

				case HirArrayShape array:
					AddChild(MirDropStepKind.ReverseArraySlots, array.Element, array.Extent, guard, steps);
					break;

				case HirOptionShape option:
					AddChild(MirDropStepKind.SelectActiveVariant, option.Payload, option.SomeOrdinal, guard, steps);
					break;

				case HirResultShape result:
					AddChild(MirDropStepKind.SelectActiveVariant, result.Ok.Payload, result.Ok.Ordinal, guard, steps);
					AddChild(MirDropStepKind.SelectActiveVariant, result.Err.Payload, result.Err.Ordinal, guard, steps);
					break;

				case HirUnionShape union:
					for (var index = 0; index < union.Variants.Length; index++)
					{
						AddChild(MirDropStepKind.SelectActiveVariant, union.Variants[index].Type, index, guard, steps);
					}

					break;
			}

			Add(MirDropStepKind.Discharge, type, guard, steps);
		}

		void AddChild(MirDropStepKind kind, TypeIdentity type, int slot, int parent, ImmutableArray<MirDropStep>.Builder steps)
		{
			if (!Owned(type))
				return;

			var projection = Add(kind, type, parent, steps, slot);
			Build(type, projection, steps);
		}

		bool Owned(TypeIdentity type)
		{
			return MirTypeContracts.IsOwned(type, body.StorageShapes);
		}
	}

	private static int Add(MirDropStepKind kind, TypeIdentity type, int parent, ImmutableArray<MirDropStep>.Builder steps,
		int? slot = null, TypeIdentity? callable = null)
	{
		var ordinal = steps.Count;
		steps.Add(new MirDropStep(kind, type, parent, slot, callable));
		return ordinal;
	}

	/// <summary>
	/// Reconstructs the canonical recipe to reject omitted guards, changed
	/// selected callables, wrong projection order or extra discharge.
	/// </summary>
	internal static bool Matches(MirBody body, MirCallEffects? effects = null)
	{
		var expected = Create(body, effects);
		return body.DropRecipes is not null && expected.Count == body.DropRecipes.Count
			&& expected.All(pair => body.DropRecipes.TryGetValue(pair.Key, out var actual)
				&& !actual.IsDefault && pair.Value.SequenceEqual(actual));
	}
}
