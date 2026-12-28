using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Operation kinds recorded in one logical destruction recipe.
/// </summary>
internal enum MirDropStepKind
{
	/// <summary>
	/// Guards that the storage is available before accessing payload data.
	/// </summary>
	GuardAvailable,

	/// <summary>
	/// Guards that the whole aggregate is live before invoking its destructor.
	/// </summary>
	GuardWholeLive,

	/// <summary>
	/// Projects one struct field that must be dropped.
	/// </summary>
	SelectField,

	/// <summary>
	/// Iterates array slots in reverse order for destruction.
	/// </summary>
	ReverseArraySlots,

	/// <summary>
	/// Selects the active tagged variant that must be dropped.
	/// </summary>
	SelectActiveVariant,

	/// <summary>
	/// Marks the start of destroying the current value.
	/// </summary>
	BeginDestroy,

	/// <summary>
	/// Invokes the selected custom destructor for a struct value.
	/// </summary>
	InvokeDestructor,

	/// <summary>
	/// Requires child authority to be discharged by the surrounding drop.
	/// </summary>
	RequiresChildAuthority,

	/// <summary>
	/// Records that the destructor already discharged child authority.
	/// </summary>
	ChildDischargedByDestructor,

	/// <summary>
	/// Selects one child whose disposal the destructor left outstanding.
	/// </summary>
	SelectDestructorChild,

	/// <summary>
	/// Discharges the destruction obligation for the current value.
	/// </summary>
	Discharge,

	/// <summary>
	/// Guards that backing storage is available before release.
	/// </summary>
	GuardBacking,

	/// <summary>
	/// Releases the backing allocation of the current value.
	/// </summary>
	ReleaseBacking,

	/// <summary>
	/// Discharges the destruction obligation for released backing storage.
	/// </summary>
	DischargeBacking,

	/// <summary>
	/// Releases the owned payload allocation of a string value.
	/// </summary>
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
	/// <summary>
	/// Builds the logical destruction recipe for every owned storage type in
	/// the body, including the built-in string payload type.
	/// </summary>
	internal static ImmutableDictionary<TypeIdentity, ImmutableArray<MirDropStep>> Create(MirBody body,
		MirCallEffects? effects = null)
	{
		var recipes = ImmutableDictionary.CreateBuilder<TypeIdentity, ImmutableArray<MirDropStep>>();
		var candidateTypes = body.StorageShapes.Keys
			.Append(TypeSymbol.String.Identity)
			.Distinct();

		foreach (var type in candidateTypes)
		{
			if (!MirTypeContracts.IsOwned(type, body.StorageShapes))
				continue;

			var steps = ImmutableArray.CreateBuilder<MirDropStep>();
			Build(type, -1, steps);
			recipes.Add(type, steps.ToImmutable());
		}

		return recipes.ToImmutable();

		// <summary>
		// Appends one complete guarded destruction recipe for a type under
		// the supplied parent guarded operation.
		// </summary>
		void Build(TypeIdentity type, int parent, ImmutableArray<MirDropStep>.Builder steps)
		{
			var shape = body.StorageShapes.GetValueOrDefault(type);
			var guardKind = shape is HirStructShape { Destructor: not null }
				? MirDropStepKind.GuardWholeLive
				: MirDropStepKind.GuardAvailable;
			var guard = Add(guardKind, type, parent, steps);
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
							? MirDropStepKind.ChildDischargedByDestructor
							: MirDropStepKind.RequiresChildAuthority;

						for (var index = 0; index < structure.Fields.Length; index++)
						{
							var field = structure.Fields[index];
							if (Owned(field.Type))
							{
								Add(childAuthority, field.Type, invocation, steps, slot: index, callable: destructor);
							}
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

		// <summary>
		// Projects one owned child type at the supplied slot and appends its
		// nested destruction recipe under the projection step.
		// </summary>
		void AddChild(MirDropStepKind kind, TypeIdentity type, int slot, int parent, ImmutableArray<MirDropStep>.Builder steps)
		{
			if (!Owned(type))
				return;

			var projection = Add(kind, type, parent, steps, slot);
			Build(type, projection, steps);
		}

		// <summary>
		// Reports whether the supplied type owns resources that need dropping.
		// </summary>
		bool Owned(TypeIdentity type)
		{
			return MirTypeContracts.IsOwned(type, body.StorageShapes);
		}
	}

	/// <summary>
	/// Appends one recipe step and returns its ordinal within the recipe.
	/// </summary>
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
		var actualRecipes = body.DropRecipes;
		if (actualRecipes is null)
			return false;

		if (expected.Count != actualRecipes.Count)
			return false;

		return expected.All(expectedRecipe => IsMatchingRecipe(expectedRecipe, actualRecipes));
	}

	/// <summary>
	/// Confirms that the recorded recipe for one type is present and equals
	/// the reconstructed recipe step by step.
	/// </summary>
	private static bool IsMatchingRecipe(KeyValuePair<TypeIdentity, ImmutableArray<MirDropStep>> expected,
		ImmutableDictionary<TypeIdentity, ImmutableArray<MirDropStep>> actualRecipes)
	{
		if (!actualRecipes.TryGetValue(expected.Key, out var actual))
			return false;

		if (actual.IsDefault)
			return false;

		return expected.Value.SequenceEqual(actual);
	}
}
