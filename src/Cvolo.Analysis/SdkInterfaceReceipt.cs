using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Versioned compatibility requirement for an SDK definition provided
/// by the final application. It contains no effect or retention proof.
/// Only detached scalar callable and storage transports are admitted.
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
			|| !SupportsValue(abi.Return, true) || abi.Parameters.Any(parameter => !SupportsValue(parameter, false))
			|| !abi.TryGetExternalContract(out var contract))
			return false;

		receipt = new SdkInterfaceReceipt(KeyFor(origin, "call", signature.EmissionName), contract);
		return true;
	}

	internal static bool TryCaptureStorage(PreparedExecutableCompilation compilation, PreparedGlobalStorage global,
		bool deferred, out SdkInterfaceReceipt receipt)
	{
		receipt = null!;
		if (global.DefinesStorage == deferred || global.IsForeign || !global.ExternalLinkage || !global.IsPublic
			|| global.Storage.IsForeign || !global.Storage.Type.Equals(global.Type.Identity)
			|| global.IsConstant == global.Storage.IsMutable
			|| !compilation.TryGetSdkOrigin(global.EmissionUnit, deferred, out var origin)
			|| !ScalarPrimitiveFacts.IsScalar(global.Type.Identity)
			|| !global.Type.Identity.TryGetExternalKey(out var typeKey)
			|| !compilation.PhysicalContracts.TryGetStorage(global.Type.Identity, out var physical)
			|| !ReferenceEquals(physical.Symbol, global.Type) || physical.Layout is not { } layout)
			return false;

		var contract = FormattableString.Invariant($"sdk-storage-v1:{typeKey.Length}:{typeKey}:{layout.Size}:{layout.Alignment}:{(global.Storage.IsMutable ? 1 : 0)}");
		receipt = new SdkInterfaceReceipt(KeyFor(origin, "storage", global.NativeName), contract);
		return true;
	}

	private static bool SupportsValue(AbiValuePlan value, bool allowVoid)
	{
		return value.OwnershipState is null && value.PassingMode == AbiPassingMode.Direct
			&& (ScalarPrimitiveFacts.IsScalar(value.SemanticType.Identity) || allowVoid && value.SemanticType.Identity.Equals(TypeSymbol.Void.Identity));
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
				return contract.StartsWith("abi-signature:", StringComparison.Ordinal);

			if (key.StartsWith(storage, StringComparison.Ordinal) && key.Length > storage.Length)
				return contract.StartsWith("sdk-storage-v1:", StringComparison.Ordinal);
		}

		return false;
	}
}
