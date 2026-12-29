using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Package identity and dependency declarations read from Sector 1 manifest metadata.
/// </summary>
/// <param name="PackageId">
/// Canonical package identifier.
/// </param>
/// <param name="Version">
/// Declared semantic version of the package.
/// </param>
/// <param name="Dependencies">
/// Direct package dependencies declared by the manifest.
/// </param>
public sealed record PackageMetadata(string PackageId, string Version, IReadOnlyList<PackageReference> Dependencies)
{
	/// <summary>
	/// Current schema revision of the Sector 1 slice manifest metadata envelope.
	/// </summary>
	public const int CurrentSchemaVersion = 1;

	/// <summary>
	/// Optional manifest schema revision. Archives produced before the explicit
	/// verified publication boundary omit it; verified package metadata requires it.
	/// </summary>
	public int? MetadataSchemaVersion { get; init; }

	/// <summary>
	/// Reads and validates package metadata from the Sector 1 slice payload.
	/// </summary>
	/// <param name="archive">
	/// Archive whose Sector 1 metadata envelope is read.
	/// </param>
	/// <returns>
	/// The validated metadata record stored in the archive.
	/// </returns>
	public static PackageMetadata Read(CvlArchive archive)
	{
		var payload = archive.GetSectorPayload(1);
		var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(payload));
		var metadata = JsonSerializer.Deserialize<PackageMetadata>(payload.Slice(4, length))
			?? throw new InvalidDataException("Package metadata is missing. Repack the project.");
		ValidateIdentity(metadata.PackageId, metadata.Version);

		if (IsMetadataSchemaMismatch(metadata, archive))
		{
			var message = "Package metadata schema revision is missing or incompatible.";
			var detail = $"Archive manifest records schema revision {metadata.MetadataSchemaVersion?.ToString() ?? "missing"}; this compiler requires {CurrentSchemaVersion}. Rebuild the package.";

			throw new PackageException(
				PackageDiagnosticIds.MetadataRevisionMismatch,
				message,
				detail);
		}

		return metadata;
	}

	/// <summary>
	/// Checks whether metadata has an incompatible schema revision or omits the revision for verified publication metadata.
	/// </summary>
	/// <param name="metadata">
	/// Metadata whose schema revision is inspected.
	/// </param>
	/// <param name="archive">
	/// Archive inspected for verified publication metadata when the revision is absent.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the schema revision violates the envelope contract; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsMetadataSchemaMismatch(PackageMetadata metadata, CvlArchive archive)
	{
		var schemaVersion = metadata.MetadataSchemaVersion;
		if (schemaVersion is not null)
			return schemaVersion != CurrentSchemaVersion;

		return HasVerifiedPublicationMetadata(archive);
	}

	/// <summary>
	/// Checks whether the API layout envelope claims verified publication
	/// metadata, which requires an explicit manifest schema revision.
	/// </summary>
	/// <param name="archive">
	/// Archive whose API layout metadata envelope is inspected.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when verified publication fields are present; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasVerifiedPublicationMetadata(CvlArchive archive)
	{
		var metadata = archive.Manifest.LayoutMetadata;
		if (metadata.IsEmpty)
			return false;

		try
		{
			using var document = JsonDocument.Parse(metadata);
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
				return false;

			if (!root.TryGetProperty("TargetLayouts", out var layouts))
				return false;

			if (layouts.ValueKind != JsonValueKind.Array)
				return false;

			foreach (var layout in layouts.EnumerateArray())
			{
				if (layout.ValueKind != JsonValueKind.Object)
					continue;

				if (layout.TryGetProperty("PublicationMode", out var mode) && mode.ValueKind != JsonValueKind.Null)
					return true;

				foreach (var property in layout.EnumerateObject())
				{
					if (IsVerifiedPublicationField(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
						return true;
				}
			}

			return false;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	/// <summary>
	/// Identifies API layout fields that belong to the verified publication
	/// contract rather than transitional manifest metadata.
	/// </summary>
	/// <param name="name">
	/// JSON property name from an API target layout object.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the field belongs to the verified publication contract; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsVerifiedPublicationField(string name)
	{
		return name is nameof(PackageApiTargetLayout.VerifiedClosureRevision)
			or nameof(PackageApiTargetLayout.VerifiedDependencies)
			or nameof(PackageApiTargetLayout.RequiresHostedRuntime)
			or nameof(PackageApiTargetLayout.RuntimeRequirements)
			or nameof(PackageApiTargetLayout.VerifiedContractRevision)
			or nameof(PackageApiTargetLayout.VerifiedEffectRevision)
			or nameof(PackageApiTargetLayout.VerifiedTargetDigest)
			or nameof(PackageApiTargetLayout.VerifiedAbiDigest)
			or nameof(PackageApiTargetLayout.VerifiedEffectDigest)
			or nameof(PackageApiTargetLayout.VerifiedEffectSummaries);
	}

	/// <summary>
	/// Validates identity values before they enter cache directories or
	/// archive comparisons.
	/// </summary>
	/// <param name="id">
	/// Package identifier to validate as a portable filename.
	/// </param>
	/// <param name="version">
	/// Package version to validate as SemVer 2.0 with portable characters.
	/// </param>
	public static void ValidateIdentity(string id, string version)
	{
		if (string.IsNullOrEmpty(id))
			throw CreateInvalidPackageIdException();

		if (!char.IsAsciiLetterOrDigit(id[0]))
			throw CreateInvalidPackageIdException();

		if (id.Any(IsInvalidPackageIdCharacter))
			throw CreateInvalidPackageIdException();

		if (id.EndsWith('.'))
			throw CreateInvalidPackageIdException();

		SemanticVersion.Parse(version);

		if (version.Any(IsInvalidPackageVersionCharacter))
			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, "Invalid package version.");
	}

	/// <summary>
	/// Creates the diagnostic raised when a package identifier violates the portable filename contract.
	/// </summary>
	/// <returns>
	/// A package exception carrying the package identifier mismatch diagnostic.
	/// </returns>
	private static PackageException CreateInvalidPackageIdException()
	{
		var message = "Package ID must be a portable filename starting with a letter or digit.";

		return new PackageException(PackageDiagnosticIds.PackageIdMismatch, message);
	}

	/// <summary>
	/// Checks whether a character is outside the portable package identifier alphabet.
	/// </summary>
	/// <param name="character">
	/// Character from a package identifier to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is not alphanumeric or one of the allowed separators; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInvalidPackageIdCharacter(char character)
	{
		if (char.IsAsciiLetterOrDigit(character))
			return false;

		return character is not '.' and not '-' and not '_';
	}

	/// <summary>
	/// Checks whether a character is outside the portable package version alphabet.
	/// </summary>
	/// <param name="character">
	/// Character from a package version to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is not alphanumeric or one of the allowed separators; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInvalidPackageVersionCharacter(char character)
	{
		if (char.IsAsciiLetterOrDigit(character))
			return false;

		return character is not '.' and not '-' and not '+';
	}
}
