using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Source authorization category for a declaration-bound global initializer.
/// </summary>
internal enum HirGlobalInitializerKind
{
	/// <summary>
	/// The declaration relies on implicit zeroed storage without an explicit initializer.
	/// </summary>
	ImplicitStorage,

	/// <summary>
	/// The declaration explicitly requests the semantic default value.
	/// </summary>
	ExplicitDefault,

	/// <summary>
	/// The declaration supplies a concrete explicit initializer value.
	/// </summary>
	ExplicitValue
}

/// <summary>
/// Declaration-bound global storage formation has no executable function
/// frame. The immutable <see cref="StaticInitializerPlan"/> is the sole typed
/// formation authority for scalar leaves, aggregates, arrays, tagged options
/// and function relocations; <see cref="ConstantResult"/> remains the scalar
/// evaluation result. The HIR entry adds declaration identity, origin, the
/// implicit-storage/explicit-default/explicit-value distinction and selected
/// callable identity. A zero recipe is storage authorization, never proof of
/// semantic defaultability or an invalid-member recovery value.
/// </summary>
internal sealed record HirGlobalInitializer(HirGlobalStorage Storage, HirOrigin Origin,
	HirGlobalInitializerKind Kind, StaticInitializerPlan Plan, TypeIdentity? Callable)
{
	/// <summary>
	/// The selected context-free forwarding implementation, when the
	/// current typed producer supports it. A relocation alone is not
	/// evidence that its generated executable body exists.
	/// </summary>
	internal HirBody? ForwardingBody { get; init; }

	/// <summary>
	/// Checks representation compatibility against the registered semantic
	/// storage shape at publication. No source lookup or constant evaluation
	/// is performed. Zero storage was authorized by the formation producer.
	/// </summary>
	internal bool MatchesStorage(TypeSymbol type, int nativeBits)
	{
		if (Storage.IsForeign)
		{
			return false;
		}

		if (Storage.Identity.IsDependent)
		{
			return false;
		}

		if (!Storage.Type.Equals(type.Identity))
		{
			return false;
		}

		if (Origin is not HirGeneratedOrigin
			{
				Purpose: HirGeneratedPurpose.GlobalInitializer,
				Role: HirGeneratedRole.StaticInitializer
			})
		{
			return false;
		}

		if (Origin.DefaultParameter is not null)
		{
			return false;
		}

		if (string.IsNullOrEmpty(Origin.FilePath))
		{
			return false;
		}

		if (nativeBits is not (32 or 64))
		{
			return false;
		}

		if (Kind is not (HirGlobalInitializerKind.ImplicitStorage
			or HirGlobalInitializerKind.ExplicitDefault
			or HirGlobalInitializerKind.ExplicitValue))
		{
			return false;
		}

		if (Plan is StaticFunctionInitializer relocation)
		{
			return MatchesFunctionRelocation(type, relocation, nativeBits);
		}

		return Callable is null && ForwardingBody is null && MatchesPlan(type, Plan, nativeBits);
	}

	/// <summary>
	/// Validates a function relocation against the declared delegate type,
	/// selected callable, optional forwarding body, and native integer width.
	/// </summary>
	private bool MatchesFunctionRelocation(TypeSymbol type, StaticFunctionInitializer relocation, int nativeBits)
	{
		if (Kind != HirGlobalInitializerKind.ExplicitValue)
		{
			return false;
		}

		if (Callable is not { } callable)
		{
			return false;
		}

		if (callable.IsDependent)
		{
			return false;
		}

		if (type is not DelegateTypeSymbol { IsNative: false })
		{
			return false;
		}

		if (!relocation.DelegateType.Equals(type.Identity))
		{
			return false;
		}

		if (ForwardingBody is null)
		{
			return true;
		}

		if (ForwardingBody.ForwardingThunk is not { } thunk)
		{
			return false;
		}

		if (thunk.ContextReceiver is not null)
		{
			return false;
		}

		if (!thunk.DelegateType.Equals(type.Identity))
		{
			return false;
		}

		if (!thunk.Target.Callable.Equals(callable))
		{
			return false;
		}

		if (ForwardingBody.NativeIntegerBits != nativeBits)
		{
			return false;
		}

		return HirVerifier.IsValid(ForwardingBody);
	}

	/// <summary>
	/// Checks that a non-relocation formation plan matches the declared type
	/// and native integer width.
	/// </summary>
	private static bool MatchesPlan(TypeSymbol type, StaticInitializerPlan plan, int nativeBits)
	{
		switch (plan)
		{
			case StaticZeroInitializer:
				return CanUseZeroStorage(type, nativeBits);

			case StaticIntegerInitializer integer:
				var width = ResolveIntegerWidth(type, nativeBits);
				if (width <= 0)
				{
					return false;
				}

				if (width == 64)
				{
					return true;
				}

				return integer.Bits < (1UL << width);

			case StaticFloatingInitializer floating:
				return floating.IsSingle
					? type.Equals(TypeSymbol.Float) && floating.Bits <= uint.MaxValue
					: type.Equals(TypeSymbol.Double);

			case StaticAggregateInitializer aggregate:
				return MatchesAggregate(type, aggregate, nativeBits);

			case StaticArrayInitializer array:
				if (type is not ArrayTypeSymbol fixedArray)
				{
					return false;
				}

				return array.Type.Equals(type.Identity)
					&& MatchesPlan(fixedArray.ElementType, array.Element, nativeBits);

			case StaticTaggedInitializer tagged:
				return MatchesTaggedOption(type, tagged);

			default:
				return false;
		}
	}

	/// <summary>
	/// Resolves the selected integer storage width for a bool, enum, or scalar integer type.
	/// </summary>
	private static int ResolveIntegerWidth(TypeSymbol type, int nativeBits)
	{
		if (type.Equals(TypeSymbol.Bool))
		{
			return 1;
		}

		if (type is EnumTypeSymbol enumeration)
		{
			return ScalarPrimitiveFacts.IntegerWidth(enumeration.StorageType.Identity, nativeBits);
		}

		return ScalarPrimitiveFacts.IntegerWidth(type.Identity, nativeBits);
	}

	/// <summary>
	/// Checks that an aggregate formation plan covers every storage field with
	/// a recursively matching field plan.
	/// </summary>
	private static bool MatchesAggregate(TypeSymbol type, StaticAggregateInitializer aggregate, int nativeBits)
	{
		if (type is not StructTypeSymbol structure)
		{
			return false;
		}

		if (!aggregate.Type.Equals(type.Identity))
		{
			return false;
		}

		if (aggregate.Fields.Count != structure.StorageFields.Count())
		{
			return false;
		}

		return structure.StorageFields.All(field => MatchesAggregateField(field, aggregate, nativeBits));
	}

	/// <summary>
	/// Checks one storage field against the matching selected field plan.
	/// </summary>
	private static bool MatchesAggregateField(StructFieldSymbol field, StaticAggregateInitializer aggregate, int nativeBits)
	{
		if (!aggregate.Fields.TryGetValue(field.Name, out var selected))
		{
			return false;
		}

		return MatchesPlan(field.Type, selected, nativeBits);
	}

	/// <summary>
	/// Checks that a tagged initializer selects the canonical Option None variant.
	/// </summary>
	private static bool MatchesTaggedOption(TypeSymbol type, StaticTaggedInitializer tagged)
	{
		if (type is not UnionTypeSymbol
			{
				IsCanonicalOption: true,
				IsNpoEligible: false,
				NoneVariant: { } none
			})
		{
			return false;
		}

		if (!tagged.Type.Equals(type.Identity))
		{
			return false;
		}

		return tagged.Variant == none.Name;
	}

	/// <summary>
	/// Zero storage cannot stand in for a semantic default of a safe delegate
	/// or a storage shape that contains one.
	/// </summary>
	private static bool CanUseZeroStorage(TypeSymbol type, int nativeBits)
	{
		if (type.Equals(TypeSymbol.Void))
		{
			return false;
		}

		if (type is DelegateTypeSymbol { IsNative: false })
		{
			return false;
		}

		if (type is UnionTypeSymbol { IsCanonicalOption: true })
		{
			return false;
		}

		if (type is ArrayTypeSymbol array)
		{
			return CanUseZeroStorage(array.ElementType, nativeBits);
		}

		if (type is StructTypeSymbol structure)
		{
			return structure.StorageFields.All(field => CanUseZeroStorage(field.Type, nativeBits));
		}

		if (type is EnumTypeSymbol enumeration)
		{
			return ScalarPrimitiveFacts.IntegerWidth(enumeration.StorageType.Identity, nativeBits) > 0;
		}

		return !type.Identity.IsDependent;
	}
}
