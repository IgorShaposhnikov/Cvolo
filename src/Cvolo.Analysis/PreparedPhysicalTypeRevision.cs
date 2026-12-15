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
	internal TypeIdentity? DelegateReturn => _delegate?.Return.Identity;
	internal ImmutableArray<TypeIdentity> DelegateParameters => _delegate?.Parameters.Select(parameter => parameter.Type.Identity).ToImmutableArray() ?? [];

	/// <summary>
	/// Logical children may be referenced through opaque storage.
	/// Capturing them does not require a physical storage plan for them.
	/// </summary>
	internal IEnumerable<TypeSymbol> RelatedTypes
	{
		get
		{
			foreach (var field in _fields)
			{
				yield return field.Type;
			}

			if (_element is not null)
				yield return _element;

			if (_structure?.Embedded is { } embedded)
				yield return embedded;

			if (_enumeration is { } enumeration)
				yield return enumeration.Storage;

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
			HirDelegateShape callable => _delegate is not null
				&& IsNativeDelegate == (callable.NativeAbi is not null)
				&& Equals(DelegateReturn, callable.ReturnType)
				&& Enumerable.SequenceEqual(DelegateParameters, callable.Parameters),
			HirRawPointerShape raw => _symbol is RawPointerTypeSymbol && Equals(_element?.Identity, raw.Element),
			HirReferenceShape reference => _symbol is PointerTypeSymbol
				&& _mutableReference == reference.IsMutable && Equals(_element?.Identity, reference.Referent),
			HirSliceShape slice => _symbol is SliceTypeSymbol && Equals(_element?.Identity, slice.Element),
			HirArrayShape array => _symbol is ArrayTypeSymbol && _extent == array.Extent && Equals(_element?.Identity, array.Element),
			HirRawUnionShape raw => _union is { Unsafe: true } && MatchesFields(raw.Fields),
			HirOptionShape option => MatchesOption(option),
			HirResultShape result => _union?.Result == result,
			HirUnionShape union => _union is not null && MatchesFields(union.Variants),
			HirEnumShape enumeration => _enumeration is { } selected && selected.Storage.Identity.Equals(enumeration.Storage)
				&& selected.Flags == enumeration.IsFlags && selected.ExplicitStorage == enumeration.HasExplicitStorageType
				&& Enumerable.SequenceEqual(selected.Variants.Select(variant => variant.Value), enumeration.Values),
			HirStructShape structure => _structure is { } selected && selected.Sequential == structure.IsSequentialLayout
				&& MatchesFields(structure.Fields),
			_ => false
		};
	}

	private bool MatchesOption(HirOptionShape option)
	{
		return _union is { CanonicalOption: true, Unsafe: false } union && union.Npo == option.IsNpo
			&& _fields.Length == 2 && option.SomeOrdinal >= 0 && option.SomeOrdinal < _fields.Length
			&& option.NoneOrdinal >= 0 && option.NoneOrdinal < _fields.Length && option.SomeOrdinal != option.NoneOrdinal
			&& _fields[option.SomeOrdinal].Type.Identity.Equals(option.Payload) && !_fields[option.SomeOrdinal].Special
			&& _fields[option.NoneOrdinal].Special;
	}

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
		if (!ReferenceEquals(_symbol, symbol) || _visibility != symbol.Visibility || _declaredError != symbol.IsDeclaredError
			|| !ReferenceEquals(_element, Element(symbol)))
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

	private static ImmutableArray<FieldRevision> CaptureFields(TypeSymbol symbol)
	{
		return symbol switch
		{
			StructTypeSymbol structure => structure.StorageFields.Select(field => new FieldRevision(field.Name, field.Type, field.Visibility, field.IsCycleCut, field.Origin)).ToImmutableArray(),
			UnionTypeSymbol union => union.Fields.Select(field => new FieldRevision(field.Name, field.Type, field.Visibility, field.IsVoidVariant, null)).ToImmutableArray(),
			_ => []
		};
	}

	private sealed record FieldRevision(string Name, TypeSymbol Type, Visibility Visibility, bool Special, OriginKind? Origin)
	{
		internal bool Matches(FieldRevision other)
		{
			return this == other && ReferenceEquals(Type, other.Type);
		}
	}

	private sealed record StructPolicy(bool HasDestructor, bool Sequential, bool Complete, bool Formatter, bool StrictMutability,
		bool MustUse, string? MustUseMessage, bool ProducerLayout, StructTypeSymbol? Embedded, int LayoutGeneration)
	{
		internal static StructPolicy Capture(StructTypeSymbol structure)
		{
			return new StructPolicy(structure.HasDestructor, structure.IsSequentialLayout, structure.IsLayoutComplete, structure.IsCanonicalFormatter,
				structure.IsStrictMutability, structure.IsMustUse, structure.MustUseMessage, structure.RequiresProducerLayout, structure.EmbeddedType, structure.LayoutGeneration);
		}

		internal bool Matches(StructTypeSymbol structure)
		{
			return this == Capture(structure) && ReferenceEquals(Embedded, structure.EmbeddedType);
		}
	}

	private sealed record UnionPolicy(bool Unsafe, bool CanonicalOption, bool Complete, bool Npo, bool MustUse, string? MustUseMessage,
		bool DeclaredResult, HirResultShape? Result)
	{
		internal static UnionPolicy Capture(UnionTypeSymbol union)
		{
			return new UnionPolicy(union.IsUnsafe, union.IsCanonicalOption, union.IsLayoutComplete, union.IsNpoEligible,
				union.IsMustUse, union.MustUseMessage, union.IsDeclaredResult, HirResultShape.Capture(union));
		}
	}

	private sealed record EnumPolicy(TypeSymbol Storage, bool Flags, bool NonExhaustive, bool ExplicitStorage, bool MustUse,
		string? MustUseMessage, ImmutableArray<EnumVariantSymbol> Variants)
	{
		internal static EnumPolicy Capture(EnumTypeSymbol enumeration)
		{
			return new EnumPolicy(enumeration.StorageType, enumeration.IsFlags, enumeration.IsNonExhaustive, enumeration.HasExplicitStorageType,
				enumeration.IsMustUse, enumeration.MustUseMessage, enumeration.Variants.ToImmutableArray());
		}

		internal bool Matches(EnumTypeSymbol enumeration)
		{
			return ReferenceEquals(Storage, enumeration.StorageType) && Flags == enumeration.IsFlags
				&& NonExhaustive == enumeration.IsNonExhaustive && ExplicitStorage == enumeration.HasExplicitStorageType
				&& MustUse == enumeration.IsMustUse && MustUseMessage == enumeration.MustUseMessage
				&& Enumerable.SequenceEqual(Variants, enumeration.Variants);
		}
	}

	private sealed record DelegateParameter(string Name, TypeSymbol Type, bool NoAlias, bool ProvenNoAlias, BoundDefaultArgument? DefaultArgument)
	{
		internal static DelegateParameter Capture(ParameterSymbol parameter)
		{
			return new DelegateParameter(parameter.Name, parameter.Type, parameter.IsNoAlias, parameter.HasProvenNoAlias, parameter.DefaultArgument);
		}

		internal bool Matches(ParameterSymbol parameter)
		{
			return Name == parameter.Name && ReferenceEquals(Type, parameter.Type) && NoAlias == parameter.IsNoAlias
				&& ProvenNoAlias == parameter.HasProvenNoAlias && ReferenceEquals(DefaultArgument, parameter.DefaultArgument);
		}
	}

	private sealed record DelegatePolicy(TypeSymbol Return, bool Native, string? Convention, ImmutableArray<DelegateParameter> Parameters,
		ImmutableArray<string> GenericParameters, ImmutableArray<TypeSymbol> GenericArguments)
	{
		internal static DelegatePolicy Capture(DelegateTypeSymbol callable)
		{
			return new DelegatePolicy(callable.ReturnType, callable.IsNative, callable.CallingConvention,
				callable.Parameters.Select(DelegateParameter.Capture).ToImmutableArray(), callable.GenericParameters.ToImmutableArray(),
				callable.GenericTypeArguments.ToImmutableArray());
		}

		internal bool Matches(DelegateTypeSymbol callable)
		{
			if (!ReferenceEquals(Return, callable.ReturnType) || Native != callable.IsNative || Convention != callable.CallingConvention
				|| !Enumerable.SequenceEqual(GenericParameters, callable.GenericParameters)
				|| !Enumerable.SequenceEqual<TypeSymbol>(GenericArguments, callable.GenericTypeArguments, ReferenceEqualityComparer.Instance)
				|| Parameters.Length != callable.Parameters.Count)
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
