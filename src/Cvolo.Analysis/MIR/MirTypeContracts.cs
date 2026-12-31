using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// The current normalized value subset uses finite logical storage.
/// All aggregate facts are
/// taken from the frozen HIR storage contracts.
/// </summary>
internal static class MirTypeContracts
{
	/// <summary>
	/// Admits finite logical value storage, without assigning physical layout
	/// or treating a resource-bearing aggregate as a copyable scalar.
	/// </summary>
	internal static bool SupportsValue(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();

		return Visit(type);

		// <summary>
		// Validates one delegate signature value, using scalar checks for
		// native-ABI delegates and recursive finite-storage checks otherwise.
		// </summary>
		bool DelegateValue(TypeIdentity value, HirDelegateShape callable)
		{
			if (callable.NativeAbi is not null)
			{
				return ScalarPrimitiveFacts.IsScalar(value);
			}

			if (!HirCopyableCallValue.Supports(value, shapes))
			{
				return false;
			}

			return Visit(value);
		}

		// <summary>
		// Recursively validates finite logical storage for one candidate type
		// while breaking self-referential raw pointer cycles through active.
		// </summary>
		bool Visit(TypeIdentity candidate)
		{
			if (candidate.IsDependent)
			{
				return false;
			}

			if (ScalarPrimitiveFacts.IsScalar(candidate))
			{
				return true;
			}

			if (candidate.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			if (verified.Contains(candidate))
			{
				return true;
			}

			if (shapes.GetValueOrDefault(candidate) is HirRawPointerShape)
			{
				if (active.Contains(candidate))
				{
					return true;
				}
			}

			var addedCandidate = active.Add(candidate);
			if (!addedCandidate)
			{
				return false;
			}

			if (!shapes.TryGetValue(candidate, out var shape))
			{
				return false;
			}

			if (!shape.Type.Equals(candidate))
			{
				return false;
			}

			var nominal = candidate.IsNominalDeclaration || candidate.ConstructedArity > 0;
			var valid = IsValidStorageShape(candidate, shape, nominal);

			active.Remove(candidate);

			if (valid)
			{
				verified.Add(candidate);
			}

			return valid;
		}

		// <summary>
		// Validates one known storage shape with ordered guards that preserve
		// the original short-circuit checks for each shape category.
		// </summary>
		bool IsValidStorageShape(TypeIdentity candidate, HirStorageShape shape, bool nominal)
		{
			switch (shape)
			{
				case HirFormatterShape _:
					return candidate.IsNominalDeclaration;

				case HirDelegateShape callable:
					if (!nominal)
					{
						return false;
					}

					if (callable.Parameters.IsDefault)
					{
						return false;
					}

					if (!callable.ReturnType.Equals(TypeSymbol.Void.Identity))
					{
						if (!DelegateValue(callable.ReturnType, callable))
						{
							return false;
						}
					}

					if (!callable.Parameters.All(parameter => DelegateValue(parameter, callable)))
					{
						return false;
					}

					if (callable.NativeAbi is not null)
					{
						return callable.NativeAbi.MatchesNativeSourceSignature(callable.ReturnType, callable.Parameters);
					}

					return true;

				case HirEnumShape enumeration:
					if (!candidate.IsNominalDeclaration)
					{
						return false;
					}

					return HirVerifier.IsValidEnumStorage(enumeration);

				case HirStructShape structure:
					if (!nominal)
					{
						return false;
					}

					if (structure.Fields.IsDefault)
					{
						return false;
					}

					var distinctStructFieldNames = structure.Fields
						.Select(field => field.Name)
						.Distinct(StringComparer.Ordinal)
						.Count();
					if (distinctStructFieldNames != structure.Fields.Length)
					{
						return false;
					}

					if (structure.Destructor is not null)
					{
						if (structure.Destructor.IsDependent)
						{
							return false;
						}

						if (!ReferenceEquals(structure.Destructor.Universe, candidate.Universe))
						{
							return false;
						}
					}

					return structure.Fields.All(field => Visit(field.Type));

				case HirArrayShape array:
					if (array.Extent <= 0)
					{
						return false;
					}

					if (!candidate.MatchesArray(array.Element, array.Extent))
					{
						return false;
					}

					if (shapes.GetValueOrDefault(array.Element) is HirReferenceShape)
					{
						return false;
					}

					return Visit(array.Element);

				case HirRawPointerShape pointer:
					if (!candidate.MatchesRawPointer(pointer.Element))
					{
						return false;
					}

					if (pointer.Element.Equals(TypeSymbol.Void.Identity))
					{
						return true;
					}

					if (ScalarPrimitiveFacts.IsScalar(pointer.Element))
					{
						return true;
					}

					if (shapes.GetValueOrDefault(pointer.Element) is not (HirArrayShape or HirStructShape))
					{
						return false;
					}

					if (active.Contains(pointer.Element))
					{
						return true;
					}

					return Visit(pointer.Element);

				case HirRawUnionShape rawUnion:
					if (!candidate.IsNominalDeclaration)
					{
						return false;
					}

					if (rawUnion.Fields.IsDefaultOrEmpty)
					{
						return false;
					}

					var distinctRawUnionFieldNames = rawUnion.Fields
						.Select(field => field.Name)
						.Distinct(StringComparer.Ordinal)
						.Count();
					if (distinctRawUnionFieldNames != rawUnion.Fields.Length)
					{
						return false;
					}

					return rawUnion.Fields.All(field => IsValidRawUnionField(field.Type));

				case HirSliceShape slice:
					if (!candidate.MatchesSlice(slice.Element))
					{
						return false;
					}

					if (ScalarPrimitiveFacts.IsScalar(slice.Element))
					{
						return true;
					}

					if (slice.Element.Equals(TypeSymbol.String.Identity))
					{
						return true;
					}

					if (shapes.GetValueOrDefault(slice.Element) is not (HirEnumShape or HirOptionShape))
					{
						return false;
					}

					return Visit(slice.Element);

				case HirReferenceShape reference:
					if (!candidate.MatchesReference(reference.Referent, reference.IsMutable))
					{
						return false;
					}

					if (shapes.GetValueOrDefault(reference.Referent) is HirReferenceShape)
					{
						return false;
					}

					if (ScalarPrimitiveFacts.IsScalar(reference.Referent))
					{
						return true;
					}

					if (reference.Referent.Equals(TypeSymbol.String.Identity))
					{
						return true;
					}

					return shapes.ContainsKey(reference.Referent);

				case HirOptionShape option:
					if (!candidate.MatchesSingleTypeArgument(option.Payload))
					{
						return false;
					}

					if (option.SomeOrdinal is not (0 or 1))
					{
						return false;
					}

					if (option.NoneOrdinal != 1 - option.SomeOrdinal)
					{
						return false;
					}

					if (option.IsNpo != (shapes.GetValueOrDefault(option.Payload) is HirReferenceShape))
					{
						return false;
					}

					return Visit(option.Payload);

				case HirResultShape result:
					if (!nominal)
					{
						return false;
					}

					if (result.Ok.Ordinal is not (0 or 1))
					{
						return false;
					}

					if (result.Err.Ordinal != 1 - result.Ok.Ordinal)
					{
						return false;
					}

					if (shapes.GetValueOrDefault(result.Ok.Payload) is HirReferenceShape)
					{
						return false;
					}

					if (shapes.GetValueOrDefault(result.Err.Payload) is HirReferenceShape)
					{
						return false;
					}

					if (!result.Ok.Payload.Equals(TypeSymbol.Void.Identity))
					{
						if (!Visit(result.Ok.Payload))
						{
							return false;
						}
					}

					return Visit(result.Err.Payload);

				case HirUnionShape union:
					if (!nominal)
					{
						return false;
					}

					if (union.Variants.IsDefaultOrEmpty)
					{
						return false;
					}

					var distinctVariantNames = union.Variants
						.Select(field => field.Name)
						.Distinct(StringComparer.Ordinal)
						.Count();
					if (distinctVariantNames != union.Variants.Length)
					{
						return false;
					}

					return union.Variants.All(field => IsValidUnionVariant(field.Type));

				default:
					return false;
			}
		}

		// <summary>
		// Checks that one raw-union field has finite storage and admitted
		// native object layout.
		// </summary>
		bool IsValidRawUnionField(TypeIdentity fieldType)
		{
			if (!Visit(fieldType))
			{
				return false;
			}

			return IsNativeObject(fieldType, shapes);
		}

		// <summary>
		// Checks that one union variant is either void or finite non-reference
		// storage admitted by Visit.
		// </summary>
		bool IsValidUnionVariant(TypeIdentity variantType)
		{
			if (variantType.Equals(TypeSymbol.Void.Identity))
			{
				return true;
			}

			if (shapes.GetValueOrDefault(variantType) is HirReferenceShape)
			{
				return false;
			}

			return Visit(variantType);
		}
	}

	/// <summary>
	/// Logical ownership for already admitted finite storage. This does
	/// not imply that any particular instance or projection is live.
	/// </summary>
	internal static bool IsOwned(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (type.Equals(TypeSymbol.String.Identity))
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirStructShape structure => structure.Destructor is not null || structure.Fields.Any(field => IsOwned(field.Type, shapes)),
			HirArrayShape array => IsOwned(array.Element, shapes),
			HirOptionShape option => !option.IsNpo && IsOwned(option.Payload, shapes),
			HirResultShape result => IsOwned(result.Ok.Payload, shapes) || IsOwned(result.Err.Payload, shapes),
			HirUnionShape union => union.Variants.Any(field => IsOwned(field.Type, shapes)),
			_ => false
		};
	}

	/// <summary>
	/// A pattern observes either a detached copyable value or an existing
	/// reference. Owning values cannot be copied merely to inspect a tag.
	/// </summary>
	internal static TypeIdentity? PatternOwner(TypeIdentity subject, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (!SupportsValue(subject, shapes))
			return null;

		if (shapes.GetValueOrDefault(subject) is HirReferenceShape reference)
			return reference.Referent;

		return subject;
	}

	/// <summary>
	/// Resolves the payload type of one variant ordinal for the supported
	/// option, result and union storage shapes.
	/// </summary>
	internal static TypeIdentity? VariantPayload(TypeIdentity type, int variant, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return shapes.GetValueOrDefault(type) switch
		{
			HirOptionShape option when variant == option.SomeOrdinal => option.Payload,
			HirOptionShape option when variant == option.NoneOrdinal => TypeSymbol.Void.Identity,
			HirResultShape result when variant == result.Ok.Ordinal => result.Ok.Payload,
			HirResultShape result when variant == result.Err.Ordinal => result.Err.Payload,
			HirUnionShape union when variant >= 0 && variant < union.Variants.Length => union.Variants[variant].Type,
			_ => null
		};
	}

	/// <summary>
	/// Checks that a signature has finite return and parameter storage and
	/// passing modes consistent with the frozen storage shapes.
	/// </summary>
	internal static bool SupportsSignature(HirSignature signature, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (signature.Parameters.IsDefault)
		{
			return false;
		}

		if (!SupportsValue(signature.ReturnType, shapes))
		{
			if (!signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			{
				return false;
			}
		}

		if (!MatchesArrayState(signature.ReturnType, signature.ReturnArrayState, shapes))
		{
			return false;
		}

		return signature.Parameters.All(parameter => IsSupportedParameter(parameter, shapes));
	}

	/// <summary>
	/// Validates one signature parameter's finite storage, array state and
	/// passing mode against its reference or raw-pointer shape.
	/// </summary>
	private static bool IsSupportedParameter(HirParameter parameter, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (!SupportsValue(parameter.Type, shapes))
		{
			return false;
		}

		if (!MatchesArrayState(parameter.Type, parameter.ArrayState, shapes))
		{
			return false;
		}

		var storage = shapes.GetValueOrDefault(parameter.Type);
		if (storage is HirReferenceShape reference)
		{
			return IsSupportedReferenceParameter(parameter, reference);
		}

		if (storage is HirRawPointerShape)
		{
			if (parameter.Default is not null)
			{
				return false;
			}

			return parameter.PassingMode == HirPassingMode.RawPointer;
		}

		return parameter.PassingMode == HirPassingMode.Value;
	}

	/// <summary>
	/// Requires reference parameters to have no default and a passing mode
	/// matching the mutability of their referent.
	/// </summary>
	private static bool IsSupportedReferenceParameter(HirParameter parameter, HirReferenceShape reference)
	{
		if (parameter.Default is not null)
		{
			return false;
		}

		var expectedMode = reference.IsMutable
			? HirPassingMode.MutableReference
			: HirPassingMode.ReadOnlyReference;

		return parameter.PassingMode == expectedMode;
	}

	/// <summary>
	/// Checks the declared array ownership state for array types against
	/// the frozen storage shape and requires absence of state elsewhere.
	/// </summary>
	private static bool MatchesArrayState(TypeIdentity type, OwnershipArrayStatePlan? state, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (shapes.GetValueOrDefault(type) is not HirArrayShape array)
		{
			return state is null;
		}

		if (!IsOwned(type, shapes))
		{
			return state is null;
		}

		return OwnershipArrayStatePlan.Matches(state, array);
	}

	/// <summary>
	/// Admitted native object storage is distinct from managed value storage.
	/// In particular, an ordinary aggregate does not gain a C ABI by being finite.
	/// </summary>
	internal static bool IsNativeObject(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (ScalarPrimitiveFacts.IsScalar(type))
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirRawPointerShape or HirDelegateShape { NativeAbi: not null } or HirEnumShape { HasExplicitStorageType: true } => true,
			HirArrayShape array => IsNativeObject(array.Element, shapes),
			HirRawUnionShape union => union.Fields.All(field => IsNativeObject(field.Type, shapes)),
			HirStructShape { IsSequentialLayout: true, Destructor: null } structure => structure.Fields.All(field => IsNativeObject(field.Type, shapes)),
			_ => false
		};
	}

	/// <summary>
	/// Checks that a delegate shape matches the return type, value passing
	/// modes and parameter types of a call signature.
	/// </summary>
	internal static bool MatchesDelegateSignature(HirDelegateShape shape, HirSignature signature)
	{
		if (!shape.ReturnType.Equals(signature.ReturnType))
		{
			return false;
		}

		if (signature.Parameters.IsDefault)
		{
			return false;
		}

		if (!signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value))
		{
			return false;
		}

		return shape.Parameters.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type));
	}

	/// <summary>
	/// Checks that a call selection is a free delegate invocation admitted
	/// by the closed MIR call schema and delegate storage rules.
	/// </summary>
	internal static bool SupportsDelegateCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (selection.Arguments.IsDefault)
		{
			return false;
		}

		if (!selection.IsValid())
		{
			return false;
		}

		if (!selection.IsDelegate)
		{
			return false;
		}

		if (selection.IsVariadic)
		{
			return false;
		}

		if (selection.Kind != CallableKind.Free)
		{
			return false;
		}

		if (selection.Receiver is not null)
		{
			return false;
		}

		if (selection.Intrinsic is not null)
		{
			return false;
		}

		if (selection.WrittenArgumentCount != selection.Arguments.Length)
		{
			return false;
		}

		if (shapes.GetValueOrDefault(selection.Signature.Callable) is not HirDelegateShape shape)
		{
			return false;
		}

		if (!SupportsValue(shape.Type, shapes))
		{
			return false;
		}

		if ((shape.NativeAbi is not null) != selection.IsNative)
		{
			return false;
		}

		return MatchesDelegateSignature(shape, selection.Signature);
	}

	/// <summary>
	/// Checks that a call selection is a free or associated native call
	/// whose return and parameter types use admitted native object storage.
	/// </summary>
	internal static bool SupportsNativeCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (selection.Arguments.IsDefault)
		{
			return false;
		}

		if (!SupportsSignature(selection.Signature, shapes))
		{
			return false;
		}

		if (!selection.IsValid())
		{
			return false;
		}

		if (!selection.IsNative)
		{
			return false;
		}

		if (selection.IsDelegate)
		{
			return false;
		}

		if (selection.Receiver is not null)
		{
			return false;
		}

		if (selection.Intrinsic is not null)
		{
			return false;
		}

		if (selection.Kind is not (CallableKind.Free or CallableKind.Associated))
		{
			return false;
		}

		if (!selection.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
		{
			if (!IsNativeObject(selection.Signature.ReturnType, shapes))
			{
				return false;
			}
		}

		return selection.Signature.Parameters.All(parameter => IsNativeCallParameter(parameter, shapes));
	}

	/// <summary>
	/// Checks that a call selection is a free, associated or extension call
	/// with a receiver passing mode compatible with its receiver source kind.
	/// </summary>
	internal static bool SupportsCall(HirCallSelection selection, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (selection.Arguments.IsDefault)
		{
			return false;
		}

		if (!SupportsSignature(selection.Signature, shapes))
		{
			return false;
		}

		if (!selection.IsValid())
		{
			return false;
		}

		if (selection.IsDelegate)
		{
			return false;
		}

		if (selection.IsNative)
		{
			return false;
		}

		if (selection.IsVariadic)
		{
			return false;
		}

		if (selection.Intrinsic is not null)
		{
			return false;
		}

		if (selection.Receiver is not { } receiver)
		{
			return selection.Kind is CallableKind.Free or CallableKind.Associated;
		}

		return IsSupportedReceiver(selection, receiver);
	}

	/// <summary>
	/// Validates a receiver passing mode and source kind for ordinary,
	/// constructor and extension call selections.
	/// </summary>
	private static bool IsSupportedReceiver(HirCallSelection selection, HirReceiver receiver)
	{
		if (receiver.PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference))
		{
			return false;
		}

		if (receiver.Source.Kind is HirReceiverKind.ConstructorDestination or HirReceiverKind.DelegatingDestination)
		{
			if (selection.Kind != CallableKind.Free)
			{
				return false;
			}

			return receiver.PassingMode == HirPassingMode.MutableReference;
		}

		if (selection.Kind != CallableKind.InstanceExtension)
		{
			return false;
		}

		return receiver.Source.Kind is HirReceiverKind.ExplicitValue or HirReceiverKind.ImplicitThis;
	}

	/// <summary>
	/// Checks that one native call parameter accepts either a string or an
	/// admitted native object storage type.
	/// </summary>
	private static bool IsNativeCallParameter(HirParameter parameter, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (parameter.Type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return IsNativeObject(parameter.Type, shapes);
	}
}
