using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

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

	public static PackageMetadata Read(CvlArchive archive)
	{
		var payload = archive.GetSectorPayload(1);
		var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(payload));
		var metadata = JsonSerializer.Deserialize<PackageMetadata>(payload.Slice(4, length))
			?? throw new InvalidDataException("Package metadata is missing. Repack the project.");
		ValidateIdentity(metadata.PackageId, metadata.Version);
		if (metadata.MetadataSchemaVersion is not null && metadata.MetadataSchemaVersion != CurrentSchemaVersion)
		{
			throw new PackageException(
				PackageDiagnosticIds.MetadataRevisionMismatch,
				"Package metadata schema revision is missing or incompatible.",
				$"Archive manifest records schema revision {metadata.MetadataSchemaVersion?.ToString() ?? "missing"}; this compiler requires {CurrentSchemaVersion}. Rebuild the package.");
		}

		return metadata;
	}

	/// <summary>
	/// Validates identity values before they enter cache directories or
	/// archive comparisons.
	/// </summary>
	public static void ValidateIdentity(string id, string version)
	{
		if (string.IsNullOrEmpty(id) || !char.IsAsciiLetterOrDigit(id[0]) ||
			id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_') || id.EndsWith('.'))
			throw new PackageException(PackageDiagnosticIds.PackageIdMismatch, "Package ID must be a portable filename starting with a letter or digit.");
		SemanticVersion.Parse(version);
		if (version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '+'))
			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, "Invalid package version.");
	}
}
