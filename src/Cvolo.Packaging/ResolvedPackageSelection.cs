namespace Cvolo.Packaging;

/// <summary>
/// Selects one verified artifact for each resolved package ID. Package names are case-insensitive;
/// the selected version and verified archive fingerprint are independent of extraction paths.
/// </summary>
public static class ResolvedPackageSelection
{
	/// <summary>
	/// Selects one consistent artifact for each resolved package identifier.
	/// </summary>
	/// <param name="artifacts">
	/// The resolved package artifacts to deduplicate and validate.
	/// </param>
	/// <returns>
	/// The selected artifacts in first-seen package order.
	/// </returns>
	public static List<ResolvedPackageArtifacts> Select(IEnumerable<ResolvedPackageArtifacts> artifacts)
	{
		var selected = new Dictionary<string, ResolvedPackageArtifacts>(StringComparer.OrdinalIgnoreCase);

		foreach (var artifact in artifacts)
		{
			if (!selected.TryGetValue(artifact.PackageId, out var existing))
			{
				selected.Add(artifact.PackageId, artifact);

				continue;
			}

			if (!string.Equals(existing.Version, artifact.Version, StringComparison.Ordinal))
			{
				var conflictingVersionsMessage = $"Resolved package '{artifact.PackageId}' has conflicting versions '{existing.Version}' and '{artifact.Version}'.";

				throw new InvalidOperationException(conflictingVersionsMessage);
			}

			if (HasFingerprintConflict(existing, artifact))
			{
				var conflictingContentsMessage = $"Resolved package '{artifact.PackageId}@{artifact.Version}' has conflicting artifact contents. Rebuild or reinstall the selected package.";

				throw new InvalidOperationException(conflictingContentsMessage);
			}

			if (HasImplementationConflict(existing, artifact))
			{
				var conflictingSlicesMessage = $"Resolved package '{artifact.PackageId}@{artifact.Version}' has conflicting implementation slices.";

				throw new InvalidOperationException(conflictingSlicesMessage);
			}
		}

		return selected.Values.ToList();

		// <summary>
		// Reports whether the existing selection lacks a usable artifact fingerprint or disagrees with the new artifact.
		// </summary>
		static bool HasFingerprintConflict(ResolvedPackageArtifacts existing, ResolvedPackageArtifacts artifact)
		{
			if (string.IsNullOrEmpty(existing.ArtifactFingerprint))
				return true;

			return !string.Equals(existing.ArtifactFingerprint, artifact.ArtifactFingerprint, StringComparison.OrdinalIgnoreCase);
		}

		// <summary>
		// Reports whether two selections disagree on fallback mode, implementation slice presence, or slice fingerprints.
		// </summary>
		static bool HasImplementationConflict(ResolvedPackageArtifacts existing, ResolvedPackageArtifacts artifact)
		{
			if (existing.UsesSourceFallback != artifact.UsesSourceFallback)
				return true;

			if ((existing.BitcodePath is null) != (artifact.BitcodePath is null))
				return true;

			if (!string.Equals(existing.BitcodeFingerprint, artifact.BitcodeFingerprint, StringComparison.OrdinalIgnoreCase))
				return true;

			if ((existing.NativeObjectPath is null) != (artifact.NativeObjectPath is null))
				return true;

			return !string.Equals(existing.NativeObjectFingerprint, artifact.NativeObjectFingerprint, StringComparison.OrdinalIgnoreCase);
		}
	}
}
