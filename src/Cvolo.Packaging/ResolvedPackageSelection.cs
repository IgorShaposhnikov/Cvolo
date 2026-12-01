namespace Cvolo.Packaging;

/// <summary>
/// Selects one verified artifact for each resolved package ID. Package names are case-insensitive;
/// the selected version and verified archive fingerprint are independent of extraction paths.
/// </summary>
public static class ResolvedPackageSelection
{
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
				throw new InvalidOperationException($"Resolved package '{artifact.PackageId}' has conflicting versions '{existing.Version}' and '{artifact.Version}'.");
			}

			if (string.IsNullOrEmpty(existing.ArtifactFingerprint)
				|| !string.Equals(existing.ArtifactFingerprint, artifact.ArtifactFingerprint, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException($"Resolved package '{artifact.PackageId}@{artifact.Version}' has conflicting artifact contents. Rebuild or reinstall the selected package.");
			}
		}

		return selected.Values.ToList();
	}
}
