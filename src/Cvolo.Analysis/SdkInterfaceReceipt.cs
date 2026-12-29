using System.Globalization;
using System.Text;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Versioned compatibility requirement for an SDK definition provided
/// by the final application. It contains no effect or retention proof.
/// Detached scalar, enum, fixed-array and recursively copyable struct transports are admitted.
/// Aggregate compatibility includes every embedded physical layout.
/// </summary>
internal sealed record SdkInterfaceReceipt(string Key, string Contract)
{
	/// <summary>
	/// Captures a callable interface receipt when the signature is a supported
	/// external SDK declaration with a detached, non-private contract.
	/// </summary>
	internal static bool TryCaptureCallable(PreparedExecutableCompilation compilation, PreparedFunctionSignature signature,
		AbiSignaturePlan abi, bool deferred, out SdkInterfaceReceipt receipt)
	{
		receipt = null!;

		if (signature.IsExternalDeclaration != deferred)
			return false;

		if (!signature.ForceExternalDefinition)
			return false;

		if (signature.Declaration is not FunctionDeclarationSyntax { HasBody: true, Visibility: not Visibility.Private } declaration)
		{
			return false;
		}

		if (declaration.IsAssociated)
			return false;

		if (declaration.GenericParameters.Count != 0)
			return false;

		if (signature.CallableIdentity is null)
			return false;

		if (signature.ExportAlias is not null)
			return false;

		if (!compilation.TryGetSdkOrigin(signature.Unit, deferred, out var origin))
			return false;

		if (!ReferenceEquals(abi.Target, compilation.Target))
			return false;

		if (abi.Kind != AbiSignatureKind.Internal)
			return false;

		if (abi.IsVariadic)
			return false;

		if (abi.HasHiddenContext)
			return false;

		if (abi.HasSRet)
			return false;

		if (!abi.TryGetExternalContract(out var contract))
			return false;

		var shapes = new StringBuilder();
		var aggregate = false;

		if (!CaptureValue(abi.Return, true))
			return false;

		foreach (var parameter in abi.Parameters)
		{
			if (!CaptureValue(parameter, false))
				return false;
		}

		if (aggregate)
		{
			contract = WithAggregateContract("sdk-call-aggregate-v1:", contract, shapes.ToString());
		}

		receipt = new SdkInterfaceReceipt(KeyFor(origin, "call", signature.EmissionName), contract);

		return true;

		// <summary>
		// Captures a value plan's detached shape while tracking whether any
		// non-void, non-scalar aggregate participates in the call contract.
		// </summary>
		bool CaptureValue(AbiValuePlan value, bool allowVoid)
		{
			if (value.OwnershipState is not null)
				return false;

			if (value.PassingMode != AbiPassingMode.Direct)
				return false;

			if (!TryCaptureDetachedType(compilation, value.SemanticType, allowVoid, out var shape))
				return false;

			aggregate |= !IsDetachedScalar(value.SemanticType) && !value.SemanticType.Identity.Equals(TypeSymbol.Void.Identity);
			AppendPart(shapes, shape);

			return true;
		}
	}

	/// <summary>
	/// Captures a storage interface receipt for a public external definition or
	/// imported package global with exact physical layout facts.
	/// </summary>
	internal static bool TryCaptureStorage(PreparedExecutableCompilation compilation, PreparedGlobalStorage global,
		bool deferred, out SdkInterfaceReceipt receipt)
	{
		receipt = null!;

		if (global.DefinesStorage == deferred)
			return false;

		if (global.IsForeign)
			return false;

		if (!global.ExternalLinkage)
			return false;

		if (!global.IsPublic)
			return false;

		if (global.Storage.IsForeign)
			return false;

		if (!global.Storage.Type.Equals(global.Type.Identity))
			return false;

		if (global.IsConstant == global.Storage.IsMutable)
			return false;

		if (!compilation.TryGetSdkOrigin(global.EmissionUnit, deferred, out var origin))
			return false;

		if (!TryCaptureDetachedType(compilation, global.Type, false, out var shape))
			return false;

		if (!global.Type.Identity.TryGetExternalKey(out var typeKey))
			return false;

		if (!compilation.PhysicalContracts.TryGetStorage(global.Type.Identity, out var physical))
			return false;

		if (!ReferenceEquals(physical.Symbol, global.Type))
			return false;

		if (physical.Layout is not { } layout)
			return false;

		var contract = FormattableString.Invariant($"sdk-storage-v1:{typeKey.Length}:{typeKey}:{layout.Size}:{layout.Alignment}:{(global.Storage.IsMutable ? 1 : 0)}");

		if (!IsDetachedScalar(global.Type))
		{
			contract = WithAggregateContract("sdk-storage-aggregate-v1:", contract, shape);
		}

		receipt = new SdkInterfaceReceipt(KeyFor(origin, "storage", global.NativeName), contract);

		return true;
	}

	/// <summary>
	/// Capture only finite detached storage with exact prepared physical facts.
	/// The nominal type key and total size alone do not distinguish reordered
	/// or changed nested fields. No resource or loan contract is inferred.
	/// </summary>
	private static bool TryCaptureDetachedType(PreparedExecutableCompilation compilation, TypeSymbol type, bool allowVoid, out string contract)
	{
		var builder = new StringBuilder();
		var active = new HashSet<TypeIdentity>();
		contract = string.Empty;

		if (!Visit(type, allowVoid))
			return false;

		contract = builder.ToString();

		return true;

		// <summary>
		// Walks a detached type graph, appending its contract parts while rejecting
		// dependent, cyclic, or physically mismatched layouts.
		// </summary>
		bool Visit(TypeSymbol current, bool permitsVoid)
		{
			if (current.Identity.IsDependent)
				return false;

			if (!current.Identity.TryGetExternalKey(out var key))
				return false;

			AppendPart(builder, key);

			if (IsDetachedScalar(current))
				return true;

			if (permitsVoid && current.Identity.Equals(TypeSymbol.Void.Identity))
				return true;

			if (!active.Add(current.Identity))
				return false;

			if (!compilation.PhysicalContracts.TryGetStorage(current.Identity, out var physical))
				return false;

			if (!ReferenceEquals(physical.Symbol, current))
				return false;

			if (physical.Layout is not { } layout)
				return false;

			switch (current)
			{
				case StructTypeSymbol { IsLayoutComplete: true, HasDestructor: false, IsCanonicalFormatter: false } structure:
					if (physical.Structure is not { } plan)
						return false;

					if (plan.Size != layout.Size || plan.Alignment != layout.Alignment)
						return false;

					if (plan.Fields.Count != structure.StorageFields.Count)
						return false;

					AppendPart(builder, plan.Fingerprint);

					foreach (var field in structure.StorageFields)
					{
						if (!Visit(field.Type, false))
							return false;
					}

					break;

				case ArrayTypeSymbol { Size: > 0 } array:
					var arrayDescriptor = FormattableString.Invariant($"array-v1:{array.Size}:{layout.Size}:{layout.Alignment}");
					AppendPart(builder, arrayDescriptor);

					if (!Visit(array.ElementType, false))
						return false;

					break;

				case EnumTypeSymbol enumeration when ScalarPrimitiveFacts.IsScalar(enumeration.StorageType.Identity):
					var enumDescriptor = FormattableString.Invariant($"enum-v1:{layout.Size}:{layout.Alignment}:{enumeration.IsFlags}:{enumeration.IsNonExhaustive}:{enumeration.HasExplicitStorageType}:{enumeration.Variants.Count}");
					AppendPart(builder, enumDescriptor);

					if (!Visit(enumeration.StorageType, false))
						return false;

					foreach (var variant in enumeration.Variants)
					{
						AppendPart(builder, variant.Name);
						AppendPart(builder, variant.Value.ToString(CultureInfo.InvariantCulture));
					}

					break;

				default:
					return false;
			}

			active.Remove(current.Identity);

			return true;
		}
	}

	/// <summary>
	/// Primitives with detached transport include strings, whose primitive
	/// identity is the only reference-like scalar consumed by the SDK seam.
	/// </summary>
	private static bool IsDetachedScalar(TypeSymbol type)
	{
		if (ScalarPrimitiveFacts.IsScalar(type.Identity))
			return true;

		return type.Identity.Equals(TypeSymbol.String.Identity);
	}

	/// <summary>
	/// Retain the existing scalar descriptor as a length-delimited part
	/// of an aggregate contract, followed by its exact storage closure.
	/// </summary>
	private static string WithAggregateContract(string prefix, string transport, string shape)
	{
		var builder = new StringBuilder(prefix);
		AppendPart(builder, transport);
		AppendPart(builder, shape);

		return builder.ToString();
	}

	/// <summary>
	/// Appends a length-delimited contract part to the aggregate contract builder.
	/// </summary>
	private static void AppendPart(StringBuilder builder, string value)
	{
		builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
	}

	/// <summary>
	/// Forms the canonical SDK interface key for one origin, kind, and symbol name.
	/// </summary>
	private static string KeyFor(SourceOrigin origin, string kind, string name)
	{
		return $"sdk-interface-v1:{origin}:{kind}:{name}";
	}

	/// <summary>
	/// Wire envelope check; complete ABI/storage equality is required
	/// against a provider, not inferred from the descriptor prefix.
	/// </summary>
	internal static bool IsDescriptor(string key, string contract)
	{
		if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(contract))
			return false;

		var origins = new[] { SourceOrigin.BaseSdk, SourceOrigin.SystemSdk };

		foreach (var origin in origins)
		{
			var call = KeyFor(origin, "call", "");
			var storage = KeyFor(origin, "storage", "");

			if (key.StartsWith(call, StringComparison.Ordinal) && key.Length > call.Length)
			{
				if (IsCallableDescriptor(contract.AsSpan()))
					return true;

				return IsAggregateDescriptor(contract, "sdk-call-aggregate-v1:", true);
			}

			if (key.StartsWith(storage, StringComparison.Ordinal) && key.Length > storage.Length)
			{
				if (IsStorageDescriptor(contract.AsSpan()))
					return true;

				return IsAggregateDescriptor(contract, "sdk-storage-aggregate-v1:", false);
			}
		}

		return false;
	}

	/// <summary>
	/// The envelope must contain the complete two length-delimited parts,
	/// including a supported transport revision. Full compatibility remains
	/// an exact comparison with the independently captured final provider.
	/// </summary>
	private static bool IsAggregateDescriptor(string contract, string prefix, bool callable)
	{
		if (!contract.StartsWith(prefix, StringComparison.Ordinal))
			return false;

		var remaining = contract.AsSpan(prefix.Length);
		if (!TryReadPart(ref remaining, out var transport))
			return false;

		if (!TryReadPart(ref remaining, out var shape))
			return false;

		if (shape.IsEmpty)
			return false;

		if (!remaining.IsEmpty)
			return false;

		if (callable)
			return IsCallableDescriptor(transport);

		return IsStorageDescriptor(transport);
	}

	/// <summary>
	/// Checks whether a contract carries the exact current callable ABI signature prefix.
	/// </summary>
	private static bool IsCallableDescriptor(ReadOnlySpan<char> contract)
	{
		var prefix = FormattableString.Invariant($"abi-signature:{AbiSignaturePlan.ContractRevision}:");
		if (contract.Length <= prefix.Length)
			return false;

		return contract.StartsWith(prefix, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a contract carries the exact storage envelope grammar for
	/// a nominal type key, size, alignment, and mutability flag.
	/// </summary>
	private static bool IsStorageDescriptor(ReadOnlySpan<char> contract)
	{
		const string Prefix = "sdk-storage-v1:";
		if (!contract.StartsWith(Prefix, StringComparison.Ordinal))
			return false;

		var remaining = contract[Prefix.Length..];
		if (!TryReadPart(ref remaining, out var key))
			return false;

		if (!key.StartsWith("type-key-v1:", StringComparison.Ordinal))
			return false;

		if (remaining.IsEmpty)
			return false;

		if (remaining[0] != ':')
			return false;

		remaining = remaining[1..];

		if (!TryReadNumber(ref remaining, out var size))
			return false;

		if (size < 0)
			return false;

		if (!TryReadNumber(ref remaining, out var alignment))
			return false;

		if (alignment <= 0)
			return false;

		if (remaining.SequenceEqual("0"))
			return true;

		return remaining.SequenceEqual("1");
	}

	/// <summary>
	/// Reads one length-delimited part from the remaining contract span and advances it.
	/// </summary>
	private static bool TryReadPart(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> value)
	{
		value = default;

		if (!TryReadNumber(ref remaining, out var length))
			return false;

		if (length < 0)
			return false;

		if (length > remaining.Length)
			return false;

		value = remaining[..(int)length];
		remaining = remaining[(int)length..];

		return true;
	}

	/// <summary>
	/// Reads a decimal number followed by a colon from the remaining contract span.
	/// </summary>
	private static bool TryReadNumber(ref ReadOnlySpan<char> remaining, out long value)
	{
		value = 0;
		var separator = remaining.IndexOf(':');
		if (separator <= 0)
			return false;

		if (!long.TryParse(remaining[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out value))
		{
			return false;
		}

		remaining = remaining[(separator + 1)..];

		return true;
	}
}
