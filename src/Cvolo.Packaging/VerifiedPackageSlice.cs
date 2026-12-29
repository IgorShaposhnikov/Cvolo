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
	/// <param name="archive">
	/// The verified archive containing the selected slice.
	/// </param>
	/// <param name="sectorIndex">
	/// The sector holding the slice bytes.
	/// </param>
	/// <param name="range">
	/// The slice range within the sector.
	/// </param>
	/// <param name="outputPath">
	/// The destination path for the extracted artifact.
	/// </param>
	/// <param name="packageId">
	/// The package identifier used in diagnostics.
	/// </param>
	/// <param name="version">
	/// The package version used in diagnostics.
	/// </param>
	/// <param name="artifactName">
	/// The artifact name used in diagnostics.
	/// </param>
	/// <returns>
	/// The lowercase SHA-256 fingerprint of the verified artifact bytes.
	/// </returns>
	internal static string Extract(
		CvlArchive archive,
		int sectorIndex,
		CvlSectorRange range,
		string outputPath,
		string packageId,
		string version,
		string artifactName)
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
			var rangeMessage = $"{artifactName} for '{packageId}@{version}' has an unsupported range.";

			throw new PackageException(PackageDiagnosticIds.ArtifactRangeTooLarge, rangeMessage, ex.Message);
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
				{
					File.Delete(temporaryPath);
				}
			}
		}

		Validate(outputPath, fingerprint, packageId, version, artifactName);

		return fingerprint;
	}

	/// <summary>
	/// Compares the current file with its archive-derived receipt.
	/// Missing or unreadable files cannot authorize an implementation.
	/// </summary>
	/// <param name="path">
	/// The extracted artifact path to validate.
	/// </param>
	/// <param name="fingerprint">
	/// The expected lowercase SHA-256 fingerprint from the archive.
	/// </param>
	/// <param name="packageId">
	/// The package identifier used in diagnostics.
	/// </param>
	/// <param name="version">
	/// The package version used in diagnostics.
	/// </param>
	/// <param name="artifactName">
	/// The artifact name used in diagnostics.
	/// </param>
	internal static void Validate(string path, string? fingerprint, string packageId, string version, string artifactName)
	{
		if (string.IsNullOrEmpty(fingerprint))
			throw CreateMismatchException("The selected archive supplied no implementation receipt.");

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
			throw CreateMismatchException(ex.Message);
		}

		if (!string.Equals(fingerprint, actual, StringComparison.Ordinal))
		{
			var mismatchMessage = $"Expected SHA-256 {fingerprint}; found {actual}.";

			throw CreateMismatchException(mismatchMessage);
		}

		// <summary>
		// Creates the package diagnostic for an extracted artifact that does not match its verified archive receipt.
		// </summary>
		PackageException CreateMismatchException(string detail)
		{
			var message = $"{artifactName} for '{packageId}@{version}' does not match the verified archive. Clear the extracted build artifacts and rebuild.";
			var detailMessage = $"{path}: {detail}";

			return new PackageException(
				PackageDiagnosticIds.ExtractedArtifactMismatch,
				message,
				detailMessage);
		}
	}
}
