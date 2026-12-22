using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.HIR;

internal enum HirGlobalInitializerKind
{
	ImplicitStorage,
	ExplicitDefault,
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
		if (Storage.IsForeign || Storage.Identity.IsDependent || !Storage.Type.Equals(type.Identity)
			|| Origin is not HirGeneratedOrigin
			{
				Purpose: HirGeneratedPurpose.GlobalInitializer,
				Role: HirGeneratedRole.StaticInitializer
			}
			|| Origin.DefaultParameter is not null || string.IsNullOrEmpty(Origin.FilePath)
			|| nativeBits is not (32 or 64)
			|| Kind is not (HirGlobalInitializerKind.ImplicitStorage or HirGlobalInitializerKind.ExplicitDefault or HirGlobalInitializerKind.ExplicitValue))
			return false;

		if (Plan is StaticFunctionInitializer relocation)
		{
			return Kind == HirGlobalInitializerKind.ExplicitValue && Callable is { IsDependent: false }
				&& type is DelegateTypeSymbol { IsNative: false } && relocation.DelegateType.Equals(type.Identity)
				&& (ForwardingBody is null || ForwardingBody.ForwardingThunk is { ContextReceiver: null } thunk
					&& thunk.DelegateType.Equals(type.Identity) && thunk.Target.Callable.Equals(Callable)
					&& ForwardingBody.NativeIntegerBits == nativeBits && HirVerifier.IsValid(ForwardingBody));
		}

		return Callable is null && ForwardingBody is null && MatchesPlan(type, Plan, nativeBits);
	}

	private static bool MatchesPlan(TypeSymbol type, StaticInitializerPlan plan, int nativeBits)
	{
		switch (plan)
		{
			case StaticZeroInitializer:
				return CanUseZeroStorage(type, nativeBits);

			case StaticIntegerInitializer integer:
				var width = type.Equals(TypeSymbol.Bool) ? 1
					: type is EnumTypeSymbol enumeration ? ScalarPrimitiveFacts.IntegerWidth(enumeration.StorageType.Identity, nativeBits)
					: ScalarPrimitiveFacts.IntegerWidth(type.Identity, nativeBits);
				return width > 0 && (width == 64 || integer.Bits < (1UL << width));

			case StaticFloatingInitializer floating:
				return floating.IsSingle
					? type.Equals(TypeSymbol.Float) && floating.Bits <= uint.MaxValue
					: type.Equals(TypeSymbol.Double);

			case StaticAggregateInitializer aggregate:
				return type is StructTypeSymbol structure && aggregate.Type.Equals(type.Identity)
					&& aggregate.Fields.Count == structure.StorageFields.Count()
					&& structure.StorageFields.All(field => aggregate.Fields.TryGetValue(field.Name, out var selected)
						&& MatchesPlan(field.Type, selected, nativeBits));

			case StaticArrayInitializer array:
				return type is ArrayTypeSymbol fixedArray && array.Type.Equals(type.Identity)
					&& MatchesPlan(fixedArray.ElementType, array.Element, nativeBits);

			case StaticTaggedInitializer tagged:
				return type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: false, NoneVariant: { } none }
					&& tagged.Type.Equals(type.Identity) && tagged.Variant == none.Name;

			default:
				return false;
		}
	}

	/// <summary>
	/// Zero storage cannot stand in for a semantic default of a safe delegate
	/// or a storage shape that contains one.
	/// </summary>
	private static bool CanUseZeroStorage(TypeSymbol type, int nativeBits)
	{
		if (type.Equals(TypeSymbol.Void))
			return false;

		if (type is DelegateTypeSymbol { IsNative: false })
			return false;

		if (type is UnionTypeSymbol { IsCanonicalOption: true })
			return false;

		if (type is ArrayTypeSymbol array)
			return CanUseZeroStorage(array.ElementType, nativeBits);

		if (type is StructTypeSymbol structure)
			return structure.StorageFields.All(field => CanUseZeroStorage(field.Type, nativeBits));

		if (type is EnumTypeSymbol enumeration)
			return ScalarPrimitiveFacts.IntegerWidth(enumeration.StorageType.Identity, nativeBits) > 0;

		return !type.Identity.IsDependent;
	}
}
