using System.Security.Cryptography;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Binds extracted implementation bytes to the already verified archive
/// range. An extraction path or archive fingerprint alone cannot prove
/// that an existing file still contains the selected implementation.
/// </summary>
internal static class VerifiedPackageSlice
{
	/// <summary>
	/// Publishes a missing slice atomically and verifies existing files,
	/// including a file published first by a concurrent compiler.
	/// A mismatch is never repaired by overwriting another build's input.
	/// </summary>
	internal static string Extract(CvlArchive archive, int sectorIndex, CvlSectorRange range, string outputPath,
		string packageId, string version, string artifactName)
	{
		int length;
		ulong absoluteOffset;
		try
		{
			length = checked((int)range.Length);
			absoluteOffset = checked(archive.Sectors[sectorIndex].Offset + range.Offset);
		}
		catch (OverflowException ex)
		{
			throw new PackageException(PackageDiagnosticIds.ArtifactRangeTooLarge,
				$"{artifactName} for '{packageId}@{version}' has an unsupported range.", ex.Message);
		}

		var bytes = archive.GetRawSlice(absoluteOffset, length);
		var fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes));
		if (!File.Exists(outputPath))
		{
			var temporaryPath = outputPath + ".tmp_" + Guid.NewGuid().ToString("N");
			try
			{
				File.WriteAllBytes(temporaryPath, bytes.ToArray());
				try
				{
					File.Move(temporaryPath, outputPath);
				}
				catch (IOException) when (File.Exists(outputPath))
				{
					// Verify the winning publication below, not its name.
				}
			}
			finally
			{
				if (File.Exists(temporaryPath))
					File.Delete(temporaryPath);
			}
		}

		Validate(outputPath, fingerprint, packageId, version, artifactName);
		return fingerprint;
	}

	/// <summary>
	/// Compares the current file with its archive-derived receipt.
	/// Missing or unreadable files cannot authorize an implementation.
	/// </summary>
	internal static void Validate(string path, string? fingerprint, string packageId, string version, string artifactName)
	{
		if (string.IsNullOrEmpty(fingerprint))
			throw Mismatch("The selected archive supplied no implementation receipt.");

		string actual;
		try
		{
			// An atomic rename on Windows can briefly retain a writer/delete
			// handle. Readers share those rights while hashing the actual
			// immutable publication; the fingerprint still rejects bad bytes.
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			actual = Convert.ToHexStringLower(SHA256.HashData(stream));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			throw Mismatch(ex.Message);
		}

		if (!string.Equals(fingerprint, actual, StringComparison.Ordinal))
			throw Mismatch($"Expected SHA-256 {fingerprint}; found {actual}.");

		PackageException Mismatch(string detail)
		{
			return new PackageException(PackageDiagnosticIds.ExtractedArtifactMismatch,
				$"{artifactName} for '{packageId}@{version}' does not match the verified archive. Clear the extracted build artifacts and rebuild.",
				$"{path}: {detail}");
		}
	}
}
