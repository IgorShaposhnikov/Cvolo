using NSec.Cryptography;

namespace Cvolo.Packaging;

/// <summary>
/// Locates and stores extracted packages and the machine signing key under a single cache root.
/// </summary>
public sealed class PackageCache
{
	/// <summary>
	/// The absolute directory that contains the package and key subdirectories.
	/// </summary>
	public string RootPath { get; }

	/// <summary>
	/// Creates a cache rooted at the supplied path, or under the user's profile when no
	/// explicit root is provided.
	/// </summary>
	/// <param name="rootPath">
	/// The cache root directory, or <see langword="null"/> to use the default user profile root.
	/// </param>
	public PackageCache(string? rootPath = null)
	{
		RootPath = Path.GetFullPath(
			rootPath ?? Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				".cvolo"));
	}

	/// <summary>
	/// Resolves the extraction directory for a validated package identity.
	/// </summary>
	/// <param name="id">
	/// The package identifier, validated and normalized to lower case in the path.
	/// </param>
	/// <param name="version">
	/// The package version included verbatim in the resulting path.
	/// </param>
	/// <returns>
	/// The directory path where the specified package version is stored.
	/// </returns>
	public string GetPackageDirectory(string id, string version)
	{
		PackageMetadata.ValidateIdentity(id, version);

		return Path.Combine(RootPath, "pkg", id.ToLowerInvariant(), version);
	}

	/// <summary>
	/// Loads the machine signing key, creating and persisting a new key when none exists yet.
	/// </summary>
	/// <returns>
	/// The Ed25519 signing key imported from the machine key file.
	/// </returns>
	internal Key LoadSigningKey()
	{
		var directory = Path.Combine(RootPath, "keys");
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, "machine.key");
		if (!File.Exists(path))
		{
			using var key = Key.Create(
				SignatureAlgorithm.Ed25519,
				new KeyCreationParameters
				{
					ExportPolicy = KeyExportPolicies.AllowPlaintextExport
				});
			var temporary = path + "." + Guid.NewGuid().ToString("N");

			try
			{
				File.WriteAllBytes(temporary, key.Export(KeyBlobFormat.RawPrivateKey));

				if (!OperatingSystem.IsWindows())
				{
					File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
				}

				try
				{
					File.Move(temporary, path);
				}
				catch (IOException) when (File.Exists(path))
				{
				}
			}
			finally
			{
				if (File.Exists(temporary))
				{
					File.Delete(temporary);
				}
			}
		}

		return Key.Import(SignatureAlgorithm.Ed25519, File.ReadAllBytes(path), KeyBlobFormat.RawPrivateKey);
	}
}
