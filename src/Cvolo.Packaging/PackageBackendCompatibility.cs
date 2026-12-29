using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Enforces the package producer/consumer backend contract at every archive boundary.
/// Archives compiled for a different LLVM backend are rejected before their API metadata,
/// layouts or implementation slices can affect semantic analysis or code generation.
/// </summary>
internal static class PackageBackendCompatibility
{
	/// <summary>
	/// LLVM backend version expected by this compiler.
	/// </summary>
	internal const ushort RequiredLlvmBackendVersion = 210;

	/// <summary>
	/// Guidance appended to backend-version diagnostics when the caller does not supply one.
	/// </summary>
	private const string DefaultRebuildGuidance = "Rebuild the package with the current compiler.";

	/// <summary>
	/// Rejects archives whose recorded backend version differs from the consumer's.
	/// </summary>
	/// <param name="archive">
	/// Archive whose backend version is validated.
	/// </param>
	/// <param name="packageId">
	/// Package identifier reported in diagnostics.
	/// </param>
	/// <param name="version">
	/// Package version reported in diagnostics.
	/// </param>
	/// <param name="rebuildGuidance">
	/// Optional rebuild guidance overriding the default diagnostic suffix.
	/// </param>
	internal static void Validate(CvlArchive archive, string packageId, string version, string? rebuildGuidance = null)
	{
		var actual = archive.Header.IntendedLlvmBackendVersion;
		if (actual == RequiredLlvmBackendVersion)
			return;

		var message = $"Package '{packageId}@{version}' was compiled for LLVM backend version {actual}, but this compiler requires {RequiredLlvmBackendVersion}. {rebuildGuidance ?? DefaultRebuildGuidance}";

		throw new PackageException(PackageDiagnosticIds.IncompatibleBackendVersion, message);
	}

	/// <summary>
	/// Validates the backend version, manifest identity, and explicit
	/// publication metadata boundary before a loader extracts implementation
	/// bytes or trusts producer-authored API/layout facts.
	/// </summary>
	/// <param name="archive">
	/// Archive whose backend version and metadata are validated.
	/// </param>
	/// <param name="packageId">
	/// Expected package identifier.
	/// </param>
	/// <param name="version">
	/// Expected package version.
	/// </param>
	/// <param name="rebuildGuidance">
	/// Optional rebuild guidance forwarded to backend-version validation.
	/// </param>
	/// <param name="api">
	/// Receives the API metadata read from the archive.
	/// </param>
	/// <returns>
	/// The validated metadata record read from the archive.
	/// </returns>
	internal static PackageMetadata ValidateDependencyMetadata(
		CvlArchive archive,
		string packageId,
		string version,
		string? rebuildGuidance,
		out PackageApiMetadata api)
	{
		Validate(archive, packageId, version, rebuildGuidance);
		var metadata = PackageMetadata.Read(archive);
		if (!string.Equals(metadata.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
			throw CreateIdentityMismatchException();

		if (!string.Equals(metadata.Version, version, StringComparison.Ordinal))
			throw CreateIdentityMismatchException();

		api = PackageApiMetadata.Read(archive);

		return metadata;

		// <summary>
		// Creates the diagnostic raised when the archive identity disagrees with the selected package.
		// </summary>
		PackageException CreateIdentityMismatchException()
		{
			var message = $"Package archive identity '{metadata.PackageId}@{metadata.Version}' does not match selected '{packageId}@{version}'.";

			return new PackageException(PackageDiagnosticIds.PackageIdMismatch, message);
		}
	}
}
