using System.Security.Cryptography;
using System.Text.Json;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Flat Ed25519 public-key allow-list stored in ~/.cvolo/keys/trusted.json.
/// The file contains an array of 64-character hexadecimal raw public keys.
/// An absent or empty list means no trusted-key policy is configured.
/// </summary>
public sealed class TrustedKeyPolicy
{
	/// <summary>
	/// Holds the deduplicated 32-byte Ed25519 public keys loaded from the policy file.
	/// </summary>
	private readonly byte[][] _trustedKeys;

	/// <summary>
	/// Creates a policy from the already validated trusted public keys.
	/// </summary>
	private TrustedKeyPolicy(byte[][] trustedKeys)
	{
		_trustedKeys = trustedKeys;
	}

	/// <summary>
	/// Gets a value indicating whether at least one trusted key is configured.
	/// </summary>
	public bool IsConfigured => _trustedKeys.Length != 0;

	/// <summary>
	/// Loads the trusted-key allow-list from the package cache.
	/// </summary>
	/// <param name="cache">
	/// The package cache whose root contains keys/trusted.json.
	/// </param>
	/// <returns>
	/// The loaded policy; an absent policy file yields an unconfigured policy.
	/// </returns>
	public static TrustedKeyPolicy Load(PackageCache cache)
	{
		ArgumentNullException.ThrowIfNull(cache);
		var path = Path.Combine(cache.RootPath, "keys", "trusted.json");
		if (!File.Exists(path))
			return new TrustedKeyPolicy([]);

		string[] entries;

		try
		{
			entries = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))
				?? throw new InvalidDataException("Trusted-key policy deserialized to null.");
		}
		catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
		{
			var invalidPolicyMessage = $"Trusted-key policy '{path}' is invalid.";

			throw new PackageException(PackageDiagnosticIds.InvalidTrustedKeysPolicy, invalidPolicyMessage, ex.Message);
		}

		var keys = new List<byte[]>();

		foreach (var entry in entries)
		{
			if (string.IsNullOrWhiteSpace(entry))
				continue;

			byte[] key;

			try
			{
				key = Convert.FromHexString(entry.Trim());
			}
			catch (FormatException ex)
			{
				var nonHexMessage = $"Trusted-key policy '{path}' contains a non-hexadecimal public key.";

				throw new PackageException(PackageDiagnosticIds.InvalidTrustedKeysPolicy, nonHexMessage, ex.Message);
			}

			if (key.Length != 32)
			{
				var invalidLengthMessage = $"Trusted-key policy '{path}' contains a {key.Length}-byte key; Ed25519 public keys must be 32 bytes.";

				throw new PackageException(PackageDiagnosticIds.InvalidTrustedKeysPolicy, invalidLengthMessage);
			}

			if (!keys.Any(existing => CryptographicOperations.FixedTimeEquals(existing, key)))
			{
				keys.Add(key);
			}
		}

		return new TrustedKeyPolicy(keys.ToArray());
	}

	/// <summary>
	/// Rejects an archive when trusted keys are configured and the archive is unsigned or signed by an untrusted key.
	/// </summary>
	/// <param name="archive">
	/// The archive to validate.
	/// </param>
	/// <param name="packageDisplayName">
	/// The package display name included in rejection messages.
	/// </param>
	public void Validate(CvlArchive archive, string packageDisplayName)
	{
		ArgumentNullException.ThrowIfNull(archive);

		if (!IsConfigured)
			return;

		if (archive.IsUnsigned)
		{
			var unsignedMessage = $"Package '{packageDisplayName}' is unsigned and trusted keys are configured.";

			throw new PackageException(PackageDiagnosticIds.UnsignedRejected, unsignedMessage);
		}

		var signer = archive.SigningPublicKey;

		foreach (var key in _trustedKeys)
		{
			if (CryptographicOperations.FixedTimeEquals(key, signer))
				return;
		}

		var untrustedMessage = $"Package '{packageDisplayName}' is signed by a key that is not listed in keys/trusted.json.";

		throw new PackageException(PackageDiagnosticIds.UntrustedSigner, untrustedMessage);
	}
}
