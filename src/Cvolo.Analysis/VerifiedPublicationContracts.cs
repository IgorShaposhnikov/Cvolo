using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Versioned external publication boundary persisted in package metadata.
/// These revisions and digests identify the metadata contract and its
/// compiled dependency closure; they never serialize or authorize local MIR
/// proofs and consumers must still verify their own compilation.
/// </summary>
internal static class VerifiedPublicationBoundary
{
	/// <summary>
	/// Revision of the verified external contract metadata schema.
	/// </summary>
	internal const int ContractRevision = 1;

	/// <summary>
	/// Revision of the external effect-closure metadata schema.
	/// </summary>
	internal const int EffectRevision = 1;

	/// <summary>
	/// Marker written by producers whose publication facts come from admitted MIR contracts.
	/// </summary>
	internal const string VerifiedMode = "verified-mir-contract-v1";

	/// <summary>
	/// Marker written by the explicitly gated source compilation compatibility route.
	/// </summary>
	internal const string LegacyMode = "legacy-source-contract-v1";

	/// <summary>
	/// Computes a deterministic digest for the serialized callable ABI surface.
	/// Reader and producer derive it from the exact same persisted contract keys.
	/// </summary>
	internal static string ComputeAbiContractDigest(int abiRevision, IEnumerable<KeyValuePair<string, string>> contracts)
	{
		var builder = new StringBuilder();
		AppendField(builder, "contract-revision", ContractRevision.ToString(CultureInfo.InvariantCulture));
		AppendField(builder, "abi-revision", abiRevision.ToString(CultureInfo.InvariantCulture));

		foreach (var pair in contracts.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		{
			AppendField(builder, "key", pair.Key);
			AppendField(builder, "value", pair.Value);
		}

		return Hash(builder.ToString());
	}

	/// <summary>
	/// Computes a deterministic digest for the exact external effect and
	/// dependency closure recorded by verified package metadata.
	/// </summary>
	internal static string ComputeEffectContractDigest(int closureRevision, int contractRevision, int effectRevision,
		bool? requiresHostedRuntime, IReadOnlyList<PackageImplementationInput>? dependencies,
		IReadOnlyDictionary<string, string>? deferredSdkContracts, IReadOnlyList<string>? effectRecords = null)
	{
		var builder = new StringBuilder();
		AppendField(builder, "closure-revision", closureRevision.ToString(CultureInfo.InvariantCulture));
		AppendField(builder, "contract-revision", contractRevision.ToString(CultureInfo.InvariantCulture));
		AppendField(builder, "effect-revision", effectRevision.ToString(CultureInfo.InvariantCulture));
		AppendField(builder, "requires-hosted-runtime", requiresHostedRuntime?.ToString() ?? "<null>");

		if (dependencies is null)
		{
			AppendField(builder, "dependencies", "<null>");
		}
		else
		{
			AppendField(builder, "dependencies", dependencies.Count.ToString(CultureInfo.InvariantCulture));

			foreach (var dependency in dependencies.OrderBy(entry => entry.PackageId, StringComparer.Ordinal))
			{
				AppendField(builder, "dependency-package", dependency.PackageId);
				AppendField(builder, "dependency-version", dependency.Version);
				AppendField(builder, "dependency-archive", dependency.ArchiveFingerprint);
				AppendField(builder, "dependency-bitcode", dependency.BitcodeFingerprint);
				AppendField(builder, "dependency-target", dependency.TargetTriple);
				AppendField(builder, "dependency-pointer-bytes", dependency.PointerBytes.ToString(CultureInfo.InvariantCulture));
			}
		}

		if (deferredSdkContracts is null)
		{
			AppendField(builder, "deferred-sdk-contracts", "<null>");
		}
		else
		{
			AppendField(builder, "deferred-sdk-contracts", deferredSdkContracts.Count.ToString(CultureInfo.InvariantCulture));

			foreach (var pair in deferredSdkContracts.OrderBy(entry => entry.Key, StringComparer.Ordinal))
			{
				AppendField(builder, "sdk-key", pair.Key);
				AppendField(builder, "sdk-value", pair.Value);
			}
		}

		if (effectRecords is null)
		{
			AppendField(builder, "effect-summary-records", "<null>");
		}
		else
		{
			AppendField(builder, "effect-summary-records", effectRecords.Count.ToString(CultureInfo.InvariantCulture));

			foreach (var record in effectRecords)
			{
				AppendField(builder, "effect-summary-record", record);
			}
		}

		return Hash(builder.ToString());
	}

	/// <summary>
	/// Computes the lowercase hexadecimal SHA-256 digest for a canonical
	/// boundary encoding and returns it as 64 hex digits.
	/// </summary>
	internal static string Hash(string canonicalContent)
	{
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalContent));

		return Convert.ToHexStringLower(bytes);
	}

	/// <summary>
	/// Tests whether a digest field carries exactly one lowercase SHA-256
	/// hexadecimal value.
	/// </summary>
	internal static bool IsDigest(string? value)
	{
		if (value is not { Length: 64 })
			return false;

		return value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
	}

	/// <summary>
	/// Appends a length-prefixed field so delimiters inside contract text
	/// cannot make two different closures produce the same canonical input.
	/// </summary>
	internal static void AppendField(StringBuilder builder, string name, string value)
	{
		builder
			.Append(name.Length)
			.Append(':')
			.Append(name)
			.Append('=')
			.Append(value.Length.ToString(CultureInfo.InvariantCulture))
			.Append(':')
			.Append(value)
			.Append('\n');
	}
}

/// <summary>
/// Declaration-bound publication facts from final executable admission.
/// Symbol references are exact lookup keys; the answers are the captured
/// plans and values, not a later read of mutable semantic declarations.
/// </summary>
internal sealed class VerifiedPublicationContracts(
	ImmutableDictionary<FunctionSymbol, AbiSignaturePlan> abis,
	ImmutableDictionary<FunctionSymbol, ImmutableArray<BoundDefaultArgument?>> defaults,
	ImmutableDictionary<TypeSymbol, (DefaultabilityState State, string? Reason)> defaultability,
	ImmutableDictionary<FunctionSymbol, TypeIdentity> identities)
{
	/// <summary>
	/// Looks up the captured ABI signature plan for a declaration.
	/// </summary>
	internal bool TryGetAbi(FunctionSymbol declaration, out AbiSignaturePlan abi)
	{
		return abis.TryGetValue(declaration, out abi!);
	}

	/// <summary>
	/// Looks up the captured callable identity for a declaration.
	/// </summary>
	internal bool TryGetIdentity(FunctionSymbol declaration, out TypeIdentity identity)
	{
		return identities.TryGetValue(declaration, out identity!);
	}

	/// <summary>
	/// A known parameter with no default is different from an unknown
	/// declaration or a parameter outside its captured ordinary signature.
	/// </summary>
	internal bool TryGetDefaultArgument(FunctionSymbol declaration, int index, out BoundDefaultArgument? argument)
	{
		argument = null;
		var hasDefaults = defaults.TryGetValue(declaration, out var arguments);
		if (!hasDefaults)
			return false;

		if (index < 0 || index >= arguments.Length)
			return false;

		argument = arguments[index];

		return true;
	}

	/// <summary>
	/// Looks up the captured defaultability state and reason for a type.
	/// </summary>
	internal bool TryGetDefaultability(TypeSymbol type, out (DefaultabilityState State, string? Reason) fact)
	{
		return defaultability.TryGetValue(type, out fact);
	}
}
