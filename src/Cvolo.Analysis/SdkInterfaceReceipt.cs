using System.Globalization;
using System.Text;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Versioned compatibility requirement for an SDK definition provided
/// by the final application. It contains no effect or retention proof.
/// Detached scalar and recursively copyable struct transports are admitted.
/// Aggregate compatibility includes every embedded physical layout.
/// </summary>
internal sealed record SdkInterfaceReceipt(string Key, string Contract)
{
	internal static bool TryCaptureCallable(PreparedExecutableCompilation compilation, PreparedFunctionSignature signature,
		AbiSignaturePlan abi, bool deferred, out SdkInterfaceReceipt receipt)
	{
		receipt = null!;
		if (signature.IsExternalDeclaration != deferred || !signature.ForceExternalDefinition
			|| signature.Declaration is not FunctionDeclarationSyntax { HasBody: true, Visibility: Visibility.Public } declaration
			|| declaration.IsAssociated || declaration.GenericParameters.Count != 0
			|| signature.CallableIdentity is null || signature.ExportAlias is not null
			|| !compilation.TryGetSdkOrigin(signature.Unit, deferred, out var origin)
			|| !ReferenceEquals(abi.Target, compilation.Target) || abi.Kind != AbiSignatureKind.Internal
			|| abi.IsVariadic || abi.HasHiddenContext || abi.HasSRet
			|| !abi.TryGetExternalContract(out var contract))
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
			contract = WithAggregateContract("sdk-call-aggregate-v1:", contract, shapes.ToString());

		receipt = new SdkInterfaceReceipt(KeyFor(origin, "call", signature.EmissionName), contract);
		return true;

		bool CaptureValue(AbiValuePlan value, bool allowVoid)
		{
			if (value.OwnershipState is not null || value.PassingMode != AbiPassingMode.Direct
				|| !TryCaptureDetachedType(compilation, value.SemanticType, allowVoid, out var shape))
				return false;

			aggregate |= value.SemanticType is StructTypeSymbol;
			AppendPart(shapes, shape);
			return true;
		}
	}

	internal static bool TryCaptureStorage(PreparedExecutableCompilation compilation, PreparedGlobalStorage global,
		bool deferred, out SdkInterfaceReceipt receipt)
	{
		receipt = null!;
		if (global.DefinesStorage == deferred || global.IsForeign || !global.ExternalLinkage || !global.IsPublic
			|| global.Storage.IsForeign || !global.Storage.Type.Equals(global.Type.Identity)
			|| global.IsConstant == global.Storage.IsMutable
			|| !compilation.TryGetSdkOrigin(global.EmissionUnit, deferred, out var origin)
			|| !TryCaptureDetachedType(compilation, global.Type, false, out var shape)
			|| !global.Type.Identity.TryGetExternalKey(out var typeKey)
			|| !compilation.PhysicalContracts.TryGetStorage(global.Type.Identity, out var physical)
			|| !ReferenceEquals(physical.Symbol, global.Type) || physical.Layout is not { } layout)
			return false;

		var contract = FormattableString.Invariant($"sdk-storage-v1:{typeKey.Length}:{typeKey}:{layout.Size}:{layout.Alignment}:{(global.Storage.IsMutable ? 1 : 0)}");
		if (global.Type is StructTypeSymbol)
			contract = WithAggregateContract("sdk-storage-aggregate-v1:", contract, shape);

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

		bool Visit(TypeSymbol current, bool permitsVoid)
		{
			if (current.Identity.IsDependent || !current.Identity.TryGetExternalKey(out var key))
				return false;

			AppendPart(builder, key);
			if (ScalarPrimitiveFacts.IsScalar(current.Identity) || permitsVoid && current.Identity.Equals(TypeSymbol.Void.Identity))
				return true;

			if (current is not StructTypeSymbol { IsLayoutComplete: true, HasDestructor: false, IsCanonicalFormatter: false } structure
				|| !active.Add(current.Identity)
				|| !compilation.PhysicalContracts.TryGetStorage(current.Identity, out var physical)
				|| !ReferenceEquals(physical.Symbol, current) || physical.Layout is not { } layout
				|| physical.Structure is not { } plan || plan.Size != layout.Size || plan.Alignment != layout.Alignment
				|| plan.Fields.Count != structure.StorageFields.Count)
				return false;

			AppendPart(builder, plan.Fingerprint);
			for (var index = 0; index < structure.StorageFields.Count; index++)
			{
				if (!Visit(structure.StorageFields[index].Type, false))
					return false;
			}

			active.Remove(current.Identity);
			return true;
		}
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

	private static void AppendPart(StringBuilder builder, string value)
	{
		builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
	}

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

		foreach (var origin in new[] { SourceOrigin.BaseSdk, SourceOrigin.SystemSdk })
		{
			var call = KeyFor(origin, "call", "");
			var storage = KeyFor(origin, "storage", "");
			if (key.StartsWith(call, StringComparison.Ordinal) && key.Length > call.Length)
				return contract.StartsWith(FormattableString.Invariant($"abi-signature:{AbiSignaturePlan.ContractRevision}:"), StringComparison.Ordinal)
					|| contract.StartsWith("sdk-call-aggregate-v1:", StringComparison.Ordinal);

			if (key.StartsWith(storage, StringComparison.Ordinal) && key.Length > storage.Length)
				return contract.StartsWith("sdk-storage-v1:", StringComparison.Ordinal)
					|| contract.StartsWith("sdk-storage-aggregate-v1:", StringComparison.Ordinal);
		}

		return false;
	}
}
