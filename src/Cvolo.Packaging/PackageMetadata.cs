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
		var missingSchema = metadata.MetadataSchemaVersion is null;
		var incompatibleSchema = metadata.MetadataSchemaVersion is not null && metadata.MetadataSchemaVersion != CurrentSchemaVersion;
		if (incompatibleSchema || (missingSchema && HasVerifiedPublicationMetadata(archive)))
		{
			throw new PackageException(
				PackageDiagnosticIds.MetadataRevisionMismatch,
				"Package metadata schema revision is missing or incompatible.",
				$"Archive manifest records schema revision {metadata.MetadataSchemaVersion?.ToString() ?? "missing"}; this compiler requires {CurrentSchemaVersion}. Rebuild the package.");
		}

		return metadata;
	}

	/// <summary>
	/// Checks whether the API layout envelope claims verified publication
	/// metadata, which requires an explicit manifest schema revision.
	/// </summary>
	private static bool HasVerifiedPublicationMetadata(CvlArchive archive)
	{
		var metadata = archive.Manifest.LayoutMetadata;
		if (metadata.IsEmpty)
		{
			return false;
		}

		try
		{
			using var document = JsonDocument.Parse(metadata);
			if (document.RootElement.ValueKind != JsonValueKind.Object
				|| !document.RootElement.TryGetProperty("TargetLayouts", out var layouts)
				|| layouts.ValueKind != JsonValueKind.Array)
			{
				return false;
			}

			foreach (var layout in layouts.EnumerateArray())
			{
				if (layout.ValueKind != JsonValueKind.Object)
				{
					continue;
				}

				if (layout.TryGetProperty("PublicationMode", out var mode) && mode.ValueKind != JsonValueKind.Null)
				{
					return true;
				}

				foreach (var property in layout.EnumerateObject())
				{
					if (IsVerifiedPublicationField(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
					{
						return true;
					}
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
