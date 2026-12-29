using System.Text.Json;
using Blake3;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Result of installing a package into the local cache.
/// </summary>
/// <param name="PackageId">
/// Canonical package identifier.
/// </param>
/// <param name="Version">
/// Installed package version.
/// </param>
/// <param name="OutputPath">
/// Path of the cached package archive.
/// </param>
/// <param name="Source">
/// Source archive path the package was installed from.
/// </param>
/// <param name="ContentHash">
/// Content hash of the installed package archive.
/// </param>
/// <param name="AlreadyInstalled">
/// <see langword="true"/> when the package was already present in the cache.
/// </param>
/// <param name="WasUnsigned">
/// <see langword="true"/> when the installed source archive was unsigned.
/// </param>
public sealed record InstallResult(
	string PackageId,
	string Version,
	string OutputPath,
	string Source,
	string ContentHash,
	bool AlreadyInstalled,
	bool WasUnsigned);

/// <summary>
/// Metadata persisted alongside a cached package archive.
/// </summary>
/// <param name="PackageId">
/// Canonical package identifier.
/// </param>
/// <param name="Version">
/// Cached package version.
/// </param>
/// <param name="Source">
/// Source archive path the package was installed from.
/// </param>
/// <param name="ContentHash">
/// Content hash of the cached package archive.
/// </param>
/// <param name="InstalledAt">
/// UTC timestamp when the package entered the cache.
/// </param>
public sealed record InstalledPackageMetadata(
	string PackageId,
	string Version,
	string Source,
	string ContentHash,
	DateTimeOffset InstalledAt);

/// <summary>
/// Owns a cache entry whose .cvlib has passed structural and Merkle verification and,
/// when signed, Ed25519 verification. The archive remains mapped until disposal so callers
/// can consume the already-verified host slice without reopening or reverifying the package.
/// </summary>
/// <param name="result">
/// Installation result describing the verified cached package.
/// </param>
/// <param name="archive">
/// Verified archive kept mapped until this owner is disposed.
/// </param>
public sealed class VerifiedCachedPackage(InstallResult result, CvlArchive archive) : IDisposable
{
	/// <summary>
	/// Installation result describing the verified cached package.
	/// </summary>
	public InstallResult Result { get; } = result;

	/// <summary>
	/// Verified archive kept mapped for the lifetime of this owner.
	/// </summary>
	public CvlArchive Archive { get; } = archive;

	/// <summary>
	/// Releases the mapped archive after the verified host slice has been consumed.
	/// </summary>
	public void Dispose()
	{
		Archive.Dispose();
	}
}

/// <summary>
/// Installs, verifies, and opens package archives in the local package cache.
/// </summary>
/// <param name="cache">
/// Local package cache that owns installed entries and signing keys.
/// </param>
public sealed class PackageInstaller(PackageCache cache)
{
	/// <summary>
	/// Verifies a package archive and installs it into the local cache.
	/// </summary>
	/// <param name="cvlibPath">
	/// Path of the source package archive to install.
	/// </param>
	/// <returns>
	/// The installation result describing the cached package.
	/// </returns>
	public InstallResult InstallFromFile(string cvlibPath)
	{
		var source = Path.GetFullPath(cvlibPath);
		// Hash first, then close the source stream before the archive reader maps it.
		string hash;
		using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
		using (var hasher = Hasher.New())
		{
			var buffer = new byte[81920];

			while (true)
			{
				var count = input.Read(buffer);
				if (count == 0)
					break;

				hasher.Update(buffer.AsSpan(0, count));
			}

			hash = "blake3:" + Convert.ToHexStringLower(hasher.Finalize().AsSpan());
		}

		// The local package-manager increment permits unsigned local packages when no
		// trusted-key policy is configured. Structural/Merkle verification still runs.
		using var archive = CvlArchiveReader.Read(source, allowUnsigned: true);
		var unsigned = archive.IsUnsigned;
		TrustedKeyPolicy.Load(cache).Validate(archive, source);
		var metadata = PackageMetadata.Read(archive);
		PackageBackendCompatibility.Validate(archive, metadata.PackageId, metadata.Version);
		var triple = TargetTriple.HostTriple();
		var hostSlice = archive.Manifest.Slices
			.SingleOrDefault(slice => string.Equals(slice.Triple, triple, StringComparison.Ordinal));
		if (hostSlice is null)
			throw CreateMissingHostSliceException();

		if (hostSlice.Sector2.Length == 0 && hostSlice.Sector3.Length == 0)
			throw CreateMissingHostSliceException();

		var destination = cache.GetPackageDirectory(metadata.PackageId, metadata.Version);
		var parent = Path.GetDirectoryName(destination)!;
		Directory.CreateDirectory(parent);
		// Serialize installations and index updates for this package across processes.
		using var installLock = new FileStream(Path.Combine(parent, ".install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

		if (Directory.Exists(destination))
		{
			var existing = InstallFromCache(metadata.PackageId, metadata.Version);
			if (!string.Equals(existing.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
			{
				var message = $"Package '{metadata.PackageId}@{metadata.Version}' already cached with different content hash.";

				throw new PackageException(PackageDiagnosticIds.CachedContentMismatch, message);
			}

			return existing with { Source = source, WasUnsigned = unsigned };
		}

		var temporary = destination + ".tmp_" + Guid.NewGuid().ToString("N");
		Directory.CreateDirectory(temporary);
		var name = metadata.PackageId + ".cvlib";

		try
		{
			var output = Path.Combine(temporary, name);

			if (archive.Manifest.Slices.Count == 1 && hostSlice is not null)
			{
				// The source archive has already been verified once above. Do not verify the
				// identical copied bytes a second time; validate the cache shape on that mapping.
				ValidateCacheSliceInvariant(archive, metadata.PackageId, metadata.Version);
				File.Copy(source, output);
			}
			else
			{
				// Install-time thinning is mandatory for fat archives. The rewritten cache
				// archive is signed with the local machine key because thinning changes the root.
				using var key = cache.LoadSigningKey();
				ThinPipeline.Write(archive, triple, output, key);

				// This is newly-generated content, so verify it once before publishing it.
				using var installedArchive = CvlArchiveReader.Read(output);
				ValidateCacheSliceInvariant(installedArchive, metadata.PackageId, metadata.Version);
			}

			File.WriteAllText(
				Path.Combine(temporary, ".metadata.json"),
				JsonSerializer.Serialize(new InstalledPackageMetadata(
					metadata.PackageId,
					metadata.Version,
					source,
					hash,
					DateTimeOffset.UtcNow)));
			Directory.Move(temporary, destination);
			var versions = Directory.GetDirectories(parent)
				.Where(directory => File.Exists(Path.Combine(directory, ".metadata.json")))
				.Select(Path.GetFileName)
				.Order(StringComparer.Ordinal)
				.ToArray();
			var index = Path.Combine(parent, "index.json");
			File.WriteAllText(index + ".tmp", JsonSerializer.Serialize(versions));
			File.Move(index + ".tmp", index, true);
		}
		finally
		{
			if (Directory.Exists(temporary))
			{
				Directory.Delete(temporary, true);
			}
		}

		return new(
			metadata.PackageId,
			metadata.Version,
			Path.Combine(destination, name),
			source,
			hash,
			false,
			unsigned);

		// <summary>
		// Creates the diagnostic raised when the archive has no usable compiled artifacts for the host triple.
		// </summary>
		PackageException CreateMissingHostSliceException()
		{
			var message = $"No usable compiled slice for host triple '{triple}' in '{source}'. Rebuild the package with the current compiler.";
			var detail = "Legacy Sector 5 source fallback is retired; the package must contain compiled host artifacts.";

			return new PackageException(PackageDiagnosticIds.MissingHostSlice, message, detail);
		}
	}

	/// <summary>
	/// Opens a cached package exactly once, verifies its signature/Merkle tree, validates cache
	/// metadata and identity, and leaves the verified archive open for the caller to consume.
	/// </summary>
	/// <param name="packageId">
	/// Package identifier requested from the cache.
	/// </param>
	/// <param name="version">
	/// Package version requested from the cache.
	/// </param>
	/// <returns>
	/// A verified cached package that owns the mapped archive until disposal.
	/// </returns>
	public VerifiedCachedPackage OpenFromCache(string packageId, string version)
	{
		var directory = cache.GetPackageDirectory(packageId, version);
		var metadataPath = Path.Combine(directory, ".metadata.json");
		InstalledPackageMetadata metadata;

		try
		{
			metadata = JsonSerializer.Deserialize<InstalledPackageMetadata>(File.ReadAllText(metadataPath))
				?? throw new InvalidDataException("Cache metadata deserialized to null.");
		}
		catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
		{
			var message = $"Cached package metadata '{metadataPath}' is invalid; run 'cvolo pkg install'.";

			throw new PackageException(PackageDiagnosticIds.LockOutOfSync, message, ex.Message);
		}

		PackageMetadata.ValidateIdentity(metadata.PackageId, metadata.Version);

		if (!string.Equals(packageId, metadata.PackageId, StringComparison.OrdinalIgnoreCase) || version != metadata.Version)
		{
			var message = "Cached package identity does not match its directory.";

			throw new PackageException(PackageDiagnosticIds.PackageIdMismatch, message);
		}

		var path = Path.Combine(directory, metadata.PackageId + ".cvlib");
		var archive = CvlArchiveReader.Read(path, allowUnsigned: true);

		try
		{
			TrustedKeyPolicy.Load(cache).Validate(archive, $"{packageId}@{version}");

			var identity = PackageMetadata.Read(archive);
			PackageBackendCompatibility.Validate(archive, identity.PackageId, version);

			if (!string.Equals(identity.PackageId, metadata.PackageId, StringComparison.OrdinalIgnoreCase))
				throw CreateArchiveIdentityMismatchException();

			if (!string.Equals(identity.Version, version, StringComparison.Ordinal))
				throw CreateArchiveIdentityMismatchException();

			ValidateCacheSliceInvariant(archive, identity.PackageId, version);
			var result = new InstallResult(
				identity.PackageId,
				version,
				path,
				metadata.Source,
				metadata.ContentHash,
				true,
				archive.IsUnsigned);

			return new VerifiedCachedPackage(result, archive);
		}
		catch
		{
			archive.Dispose();

			throw;
		}
	}

	/// <summary>
	/// Opens a cached package and returns only its installation result.
	/// </summary>
	/// <param name="packageId">
	/// Package identifier requested from the cache.
	/// </param>
	/// <param name="version">
	/// Package version requested from the cache.
	/// </param>
	/// <returns>
	/// The installation result describing the cached package.
	/// </returns>
	public InstallResult InstallFromCache(string packageId, string version)
	{
		using var verified = OpenFromCache(packageId, version);

		return verified.Result;
	}

	/// <summary>
	/// Checks whether a package cache entry exists for the requested identity.
	/// </summary>
	/// <param name="packageId">
	/// Package identifier to look up in the cache.
	/// </param>
	/// <param name="version">
	/// Package version to look up in the cache.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both cache metadata and archive files exist; otherwise <see langword="false"/>.
	/// </returns>
	public bool IsInstalled(string packageId, string version)
	{
		var directory = cache.GetPackageDirectory(packageId, version);
		var metadataPath = Path.Combine(directory, ".metadata.json");
		if (!File.Exists(metadataPath))
			return false;

		var archivePath = Path.Combine(directory, packageId + ".cvlib");

		return File.Exists(archivePath);
	}

	/// <summary>
	/// Validates that a cached archive contains exactly one compiled slice for the host triple.
	/// </summary>
	/// <param name="archive">
	/// Cached archive whose slice manifest is validated.
	/// </param>
	/// <param name="packageId">
	/// Package identifier reported in diagnostics.
	/// </param>
	/// <param name="version">
	/// Package version reported in diagnostics.
	/// </param>
	private static void ValidateCacheSliceInvariant(CvlArchive archive, string packageId, string version)
	{
		var triple = TargetTriple.HostTriple();
		var slices = archive.Manifest.Slices;
		if (slices.Count != 1)
			throw CreateCacheNotThinnedException(packageId, version, triple);

		if (!string.Equals(slices[0].Triple, triple, StringComparison.Ordinal))
			throw CreateCacheNotThinnedException(packageId, version, triple);

		var slice = archive.Manifest.Slices[0];
		if (slice.Sector2.Length == 0 && slice.Sector3.Length == 0)
		{
			var message = $"Cached package '{packageId}@{version}' has no compiled host artifacts. Rebuild the package.";

			throw new PackageException(CvlFormatDiagnosticIds.MissingTargetSlice, message);
		}
	}

	/// <summary>
	/// Creates the diagnostic raised when archive identity does not match the cache metadata.
	/// </summary>
	/// <returns>
	/// A package exception carrying the package identity mismatch diagnostic.
	/// </returns>
	private static PackageException CreateArchiveIdentityMismatchException()
	{
		var message = "Archive identity does not match cache metadata.";

		return new PackageException(PackageDiagnosticIds.PackageIdMismatch, message);
	}

	/// <summary>
	/// Creates the diagnostic raised when a cached archive is not thinned to the host triple.
	/// </summary>
	/// <param name="packageId">
	/// Package identifier reported in the diagnostic.
	/// </param>
	/// <param name="version">
	/// Package version reported in the diagnostic.
	/// </param>
	/// <param name="triple">
	/// Host triple expected in the cached archive.
	/// </param>
	/// <returns>
	/// A package exception carrying the cache-not-thinned diagnostic.
	/// </returns>
	private static PackageException CreateCacheNotThinnedException(string packageId, string version, string triple)
	{
		var message = $"Cached package '{packageId}@{version}' is not thinned to the host triple '{triple}'; reinstall the package.";

		return new PackageException(PackageDiagnosticIds.CacheNotThinned, message);
	}
}
