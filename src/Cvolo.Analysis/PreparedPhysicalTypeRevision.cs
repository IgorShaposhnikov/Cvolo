using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Frozen logical facts for an exact selected type. Physical layout
/// and semantic meaning are independent: equal size and alignment do
/// not authorize a changed delegate, variant or ownership contract.
/// Symbol references are identity keys, not a source of new facts.
/// </summary>
internal sealed class PreparedPhysicalTypeRevision
{
	private readonly TypeSymbol _symbol;
	private readonly Visibility _visibility;
	private readonly bool _declaredError;
	private readonly StructPolicy? _structure;
	private readonly UnionPolicy? _union;
	private readonly EnumPolicy? _enumeration;
	private readonly DelegatePolicy? _delegate;
	private readonly TypeSymbol? _element;
	private readonly int _extent;
	private readonly bool _mutableReference;
	private readonly ImmutableArray<FieldRevision> _fields;

	/// <summary>
	/// Captures the immutable logical facts of the selected type before any
	/// later mutation of the live semantic symbols can change the contract.
	/// </summary>
	private PreparedPhysicalTypeRevision(TypeSymbol symbol)
	{
		_symbol = symbol;
		_visibility = symbol.Visibility;
		_declaredError = symbol.IsDeclaredError;
		_fields = CaptureFields(symbol);
		StructFields = symbol is StructTypeSymbol structure ? structure.StorageFields.ToImmutableArray() : [];
		_structure = symbol is StructTypeSymbol structSymbol ? StructPolicy.Capture(structSymbol) : null;
		_union = symbol is UnionTypeSymbol union ? UnionPolicy.Capture(union) : null;
		_enumeration = symbol is EnumTypeSymbol enumeration ? EnumPolicy.Capture(enumeration) : null;
		_delegate = symbol is DelegateTypeSymbol callable ? DelegatePolicy.Capture(callable) : null;
		_element = Element(symbol);
		_extent = symbol is ArrayTypeSymbol array ? array.Size : 0;
		_mutableReference = symbol is PointerTypeSymbol { IsMutable: true };
	}

	/// <summary>
	/// The compatibility field adapter retains immutable slot names
	/// and type references. Mutable field policy is captured separately.
	/// </summary>
	internal ImmutableArray<StructFieldSymbol> StructFields { get; }
	internal bool IsFormatter => _structure?.Formatter == true;
	internal bool IsNativeDelegate => _delegate?.Native == true;
	internal TypeIdentity? DelegateReturn
	{
		get => _delegate?.Return.Identity;
	}

	internal ImmutableArray<TypeIdentity> DelegateParameters
	{
		get => _delegate?.Parameters
			.Select(parameter => parameter.Type.Identity)
			.ToImmutableArray() ?? [];
	}

	/// <summary>
	/// Logical children may be referenced through opaque storage.
	/// Capturing them does not require a physical storage plan for them.
	/// </summary>
	internal IEnumerable<TypeSymbol> RelatedTypes
	{
		get
		{
			foreach (var slot in _fields)
			{
				yield return slot.Type;
			}

			if (_element is not null)
			{
				yield return _element;
			}

			if (_structure?.Embedded is { } embedded)
			{
				yield return embedded;
			}

			if (_enumeration is { } enumeration)
			{
				yield return enumeration.Storage;
			}

			if (_delegate is { } callable)
			{
				yield return callable.Return;

				foreach (var parameter in callable.Parameters)
				{
					yield return parameter.Type;
				}

				foreach (var argument in callable.GenericArguments)
				{
					yield return argument;
				}
			}
		}
	}

	/// <summary>
	/// Creates the frozen logical revision for the exact selected symbol.
	/// </summary>
	internal static PreparedPhysicalTypeRevision Capture(TypeSymbol symbol)
	{
		return new PreparedPhysicalTypeRevision(symbol);
	}

	/// <summary>
	/// Match the independently published HIR storage contract against
	/// frozen logical facts. Recursive transport and physical layout
	/// are checked by admission, not inferred from this equality.
	/// </summary>
	internal bool MatchesShape(HirStorageShape? shape)
	{
		if (shape is null || !_symbol.Identity.Equals(shape.Type))
			return false;

		return shape switch
		{
			HirFormatterShape => IsFormatter,
			HirDelegateShape callable => MatchesDelegateShape(callable),
			HirRawPointerShape raw => _symbol is RawPointerTypeSymbol && Equals(_element?.Identity, raw.Element),
			HirReferenceShape reference => MatchesReferenceShape(reference),
			HirSliceShape slice => _symbol is SliceTypeSymbol && Equals(_element?.Identity, slice.Element),
			HirArrayShape array => _symbol is ArrayTypeSymbol && _extent == array.Extent && Equals(_element?.Identity, array.Element),
			HirRawUnionShape raw => _union is { Unsafe: true } && MatchesFields(raw.Fields),
			HirOptionShape option => MatchesOption(option),
			HirResultShape result => _union?.Result == result,
			HirUnionShape union => _union is not null && MatchesFields(union.Variants),
			HirEnumShape enumeration => MatchesEnumShape(enumeration),
			HirStructShape structure => MatchesStructShape(structure),
			_ => false
		};
	}

	/// <summary>
	/// Matches the captured delegate contract against its published storage shape.
	/// </summary>
	private bool MatchesDelegateShape(HirDelegateShape callable)
	{
		if (_delegate is null)
			return false;

		if (IsNativeDelegate != (callable.NativeAbi is not null))
			return false;

		if (!Equals(DelegateReturn, callable.ReturnType))
			return false;

		return Enumerable.SequenceEqual(DelegateParameters, callable.Parameters);
	}

	/// <summary>
	/// Matches the captured reference mutability and referent identity.
	/// </summary>
	private bool MatchesReferenceShape(HirReferenceShape reference)
	{
		if (_symbol is not PointerTypeSymbol)
			return false;

		if (_mutableReference != reference.IsMutable)
			return false;

		return Equals(_element?.Identity, reference.Referent);
	}

	/// <summary>
	/// Matches the captured enum storage, flags policy and variant values.
	/// </summary>
	private bool MatchesEnumShape(HirEnumShape enumeration)
	{
		if (_enumeration is not { } selected)
			return false;

		if (!selected.Storage.Identity.Equals(enumeration.Storage))
			return false;

		if (selected.Flags != enumeration.IsFlags)
			return false;

		if (selected.ExplicitStorage != enumeration.HasExplicitStorageType)
			return false;

		return Enumerable.SequenceEqual(selected.Variants.Select(variant => variant.Value), enumeration.Values);
	}

	/// <summary>
	/// Matches the captured struct layout policy and logical field order.
	/// </summary>
	private bool MatchesStructShape(HirStructShape structure)
	{
		if (_structure is not { } selected)
			return false;

		if (selected.Sequential != structure.IsSequentialLayout)
			return false;

		return MatchesFields(structure.Fields);
	}

	/// <summary>
	/// Matches an optional union shape against its canonical option encoding.
	/// </summary>
	private bool MatchesOption(HirOptionShape option)
	{
		if (_union is not { CanonicalOption: true, Unsafe: false } union)
			return false;

		if (union.Npo != option.IsNpo)
			return false;

		if (_fields.Length != 2)
			return false;

		if (option.SomeOrdinal < 0 || option.SomeOrdinal >= _fields.Length)
			return false;

		if (option.NoneOrdinal < 0 || option.NoneOrdinal >= _fields.Length)
			return false;

		if (option.SomeOrdinal == option.NoneOrdinal)
			return false;

		if (!_fields[option.SomeOrdinal].Type.Identity.Equals(option.Payload))
			return false;

		if (_fields[option.SomeOrdinal].Special)
			return false;

		return _fields[option.NoneOrdinal].Special;
	}

	/// <summary>
	/// Matches the captured logical field sequence against the published fields.
	/// </summary>
	private bool MatchesFields(ImmutableArray<HirStorageField> fields)
	{
		if (fields.IsDefault || fields.Length != _fields.Length)
			return false;

		for (var index = 0; index < fields.Length; index++)
		{
			if (_fields[index].Name != fields[index].Name || !_fields[index].Type.Identity.Equals(fields[index].Type))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Resolves a union discriminator from the captured logical order.
	/// The active variant is independent of its physical encoding.
	/// </summary>
	internal bool TryGetUnionVariantOrdinal(string name, out int ordinal)
	{
		ordinal = -1;

		if (_union is null)
			return false;

		for (var index = 0; index < _fields.Length; index++)
		{
			if (_fields[index].Name == name)
			{
				ordinal = index;

				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Validate the transitional symbol input without deriving a new
	/// transport. All referenced type identities must still be exact.
	/// </summary>
	internal bool Matches(TypeSymbol symbol)
	{
		if (!ReferenceEquals(_symbol, symbol))
			return false;

		if (_visibility != symbol.Visibility)
			return false;

		if (_declaredError != symbol.IsDeclaredError)
			return false;

		if (!ReferenceEquals(_element, Element(symbol)))
			return false;

		var fields = CaptureFields(symbol);
		if (fields.Length != _fields.Length)
			return false;

		for (var index = 0; index < fields.Length; index++)
		{
			if (!_fields[index].Matches(fields[index]))
				return false;
		}

		return symbol switch
		{
			StructTypeSymbol structure => _structure is not null && _structure.Matches(structure),
			UnionTypeSymbol union => _union == UnionPolicy.Capture(union),
			EnumTypeSymbol enumeration => _enumeration is not null && _enumeration.Matches(enumeration),
			DelegateTypeSymbol callable => _delegate is not null && _delegate.Matches(callable),
			ArrayTypeSymbol array => _extent == array.Size,
			PointerTypeSymbol pointer => _mutableReference == pointer.IsMutable,
			_ => true
		};
	}

	/// <summary>
	/// Selects the logical element or referent type carried by compound descriptors.
	/// </summary>
	private static TypeSymbol? Element(TypeSymbol symbol)
	{
		return symbol switch
		{
			ArrayTypeSymbol array => array.ElementType,
			SliceTypeSymbol slice => slice.ElementType,
			PointerTypeSymbol pointer => pointer.ReferencedType,
			RawPointerTypeSymbol pointer => pointer.ElementType,
			_ => null
		};
	}

	/// <summary>
	/// Captures the immutable logical field slots in declaration order.
	/// </summary>
	private static ImmutableArray<FieldRevision> CaptureFields(TypeSymbol symbol)
	{
		return symbol switch
		{
			StructTypeSymbol structure => structure.StorageFields
				.Select(field => new FieldRevision(field.Name, field.Type, field.Visibility, field.IsCycleCut, field.Origin))
				.ToImmutableArray(),
			UnionTypeSymbol union => union.Fields
				.Select(field => new FieldRevision(field.Name, field.Type, field.Visibility, field.IsVoidVariant, null))
				.ToImmutableArray(),
			_ => []
		};
	}

	/// <summary>
	/// Frozen logical field slot metadata for recursive type revision checks.
	/// </summary>
	private sealed record FieldRevision(string Name, TypeSymbol Type, Visibility Visibility, bool Special, OriginKind? Origin)
	{
		/// <summary>
		/// Matches the field metadata while requiring the exact selected symbol instance.
		/// </summary>
		internal bool Matches(FieldRevision other)
		{
			return this == other && ReferenceEquals(Type, other.Type);
		}
	}

	/// <summary>
	/// Frozen struct policy inputs used to detect later semantic mutation.
	/// </summary>
	private sealed record StructPolicy(bool HasDestructor, bool Sequential, bool Complete, bool Formatter, bool StrictMutability,
		bool MustUse, string? MustUseMessage, bool ProducerLayout, StructTypeSymbol? Embedded, int LayoutGeneration)
	{
		/// <summary>
		/// Captures the current struct policy from the live semantic symbol.
		/// </summary>
		internal static StructPolicy Capture(StructTypeSymbol structure)
		{
			return new StructPolicy(
				structure.HasDestructor,
				structure.IsSequentialLayout,
				structure.IsLayoutComplete,
				structure.IsCanonicalFormatter,
				structure.IsStrictMutability,
				structure.IsMustUse,
				structure.MustUseMessage,
				structure.RequiresProducerLayout,
				structure.EmbeddedType,
				structure.LayoutGeneration);
		}

		/// <summary>
		/// Compares policy values and requires the exact embedded type instance.
		/// </summary>
		internal bool Matches(StructTypeSymbol structure)
		{
			return this == Capture(structure) && ReferenceEquals(Embedded, structure.EmbeddedType);
		}
	}

	/// <summary>
	/// Frozen union policy inputs used to detect later semantic mutation.
	/// </summary>
	private sealed record UnionPolicy(bool Unsafe, bool CanonicalOption, bool Complete, bool Npo, bool MustUse, string? MustUseMessage,
		bool DeclaredResult, HirResultShape? Result)
	{
		/// <summary>
		/// Captures the current union policy from the live semantic symbol.
		/// </summary>
		internal static UnionPolicy Capture(UnionTypeSymbol union)
		{
			return new UnionPolicy(
				union.IsUnsafe,
				union.IsCanonicalOption,
				union.IsLayoutComplete,
				union.IsNpoEligible,
				union.IsMustUse,
				union.MustUseMessage,
				union.IsDeclaredResult,
				HirResultShape.Capture(union));
		}
	}

	/// <summary>
	/// Frozen enum policy inputs used to detect later semantic mutation.
	/// </summary>
	private sealed record EnumPolicy(TypeSymbol Storage, bool Flags, bool NonExhaustive, bool ExplicitStorage, bool MustUse,
		string? MustUseMessage, ImmutableArray<EnumVariantSymbol> Variants)
	{
		/// <summary>
		/// Captures the current enum policy from the live semantic symbol.
		/// </summary>
		internal static EnumPolicy Capture(EnumTypeSymbol enumeration)
		{
			return new EnumPolicy(
				enumeration.StorageType,
				enumeration.IsFlags,
				enumeration.IsNonExhaustive,
				enumeration.HasExplicitStorageType,
				enumeration.IsMustUse,
				enumeration.MustUseMessage,
				enumeration.Variants.ToImmutableArray());
		}

		/// <summary>
		/// Compares the captured enum policy with the live semantic symbol.
		/// </summary>
		internal bool Matches(EnumTypeSymbol enumeration)
		{
			if (!ReferenceEquals(Storage, enumeration.StorageType))
				return false;

			if (Flags != enumeration.IsFlags)
				return false;

			if (NonExhaustive != enumeration.IsNonExhaustive)
				return false;

			if (ExplicitStorage != enumeration.HasExplicitStorageType)
				return false;

			if (MustUse != enumeration.IsMustUse)
				return false;

			if (MustUseMessage != enumeration.MustUseMessage)
				return false;

			return Enumerable.SequenceEqual(Variants, enumeration.Variants);
		}
	}

	/// <summary>
	/// Frozen delegate parameter metadata for revision checks.
	/// </summary>
	private sealed record DelegateParameter(string Name, TypeSymbol Type, bool NoAlias, bool ProvenNoAlias, BoundDefaultArgument? DefaultArgument)
	{
		/// <summary>
		/// Captures one delegate parameter from the live semantic symbol.
		/// </summary>
		internal static DelegateParameter Capture(ParameterSymbol parameter)
		{
			return new DelegateParameter(parameter.Name, parameter.Type, parameter.IsNoAlias, parameter.HasProvenNoAlias, parameter.DefaultArgument);
		}

		/// <summary>
		/// Compares the captured parameter metadata with the live parameter.
		/// </summary>
		internal bool Matches(ParameterSymbol parameter)
		{
			if (Name != parameter.Name)
				return false;

			if (!ReferenceEquals(Type, parameter.Type))
				return false;

			if (NoAlias != parameter.IsNoAlias)
				return false;

			if (ProvenNoAlias != parameter.HasProvenNoAlias)
				return false;

			return ReferenceEquals(DefaultArgument, parameter.DefaultArgument);
		}
	}

	/// <summary>
	/// Frozen delegate policy inputs used to detect later semantic mutation.
	/// </summary>
	private sealed record DelegatePolicy(TypeSymbol Return, bool Native, string? Convention, ImmutableArray<DelegateParameter> Parameters,
		ImmutableArray<string> GenericParameters, ImmutableArray<TypeSymbol> GenericArguments)
	{
		/// <summary>
		/// Captures the current delegate policy from the live semantic symbol.
		/// </summary>
		internal static DelegatePolicy Capture(DelegateTypeSymbol callable)
		{
			return new DelegatePolicy(
				callable.ReturnType,
				callable.IsNative,
				callable.CallingConvention,
				callable.Parameters
					.Select(DelegateParameter.Capture)
					.ToImmutableArray(),
				callable.GenericParameters.ToImmutableArray(),
				callable.GenericTypeArguments.ToImmutableArray());
		}

		/// <summary>
		/// Compares the captured delegate policy with the live semantic symbol.
		/// </summary>
		internal bool Matches(DelegateTypeSymbol callable)
		{
			if (!ReferenceEquals(Return, callable.ReturnType))
				return false;

			if (Native != callable.IsNative)
				return false;

			if (Convention != callable.CallingConvention)
				return false;

			if (!Enumerable.SequenceEqual(GenericParameters, callable.GenericParameters))
				return false;

			if (!Enumerable.SequenceEqual<TypeSymbol>(GenericArguments, callable.GenericTypeArguments, ReferenceEqualityComparer.Instance))
				return false;

			if (Parameters.Length != callable.Parameters.Count)
				return false;

			for (var index = 0; index < Parameters.Length; index++)
			{
				if (!Parameters[index].Matches(callable.Parameters[index]))
					return false;
			}

			return true;
		}
	}
}
