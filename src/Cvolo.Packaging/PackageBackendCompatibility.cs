using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Enforces the package producer/consumer backend contract at every archive boundary.
/// Archives compiled for a different LLVM backend are rejected before their API metadata,
/// layouts or implementation slices can affect semantic analysis or code generation.
/// </summary>
internal static class PackageBackendCompatibility
{
	/// <summary>LLVM backend version expected by this compiler.</summary>
	internal const ushort RequiredLlvmBackendVersion = 210;

	private const string DefaultRebuildGuidance = "Rebuild the package with the current compiler.";

	/// <summary>
	/// Rejects archives whose recorded backend version differs from the consumer's.
	/// </summary>
	internal static void Validate(CvlArchive archive, string packageId, string version, string? rebuildGuidance = null)
	{
		var actual = archive.Header.IntendedLlvmBackendVersion;
		if (actual == RequiredLlvmBackendVersion)
		{
			return;
		}

		throw new PackageException(
			PackageDiagnosticIds.IncompatibleBackendVersion,
			$"Package '{packageId}@{version}' was compiled for LLVM backend version {actual}, but this compiler requires {RequiredLlvmBackendVersion}. {rebuildGuidance ?? DefaultRebuildGuidance}");
	}
}
