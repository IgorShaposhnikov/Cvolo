namespace Cvolo.Packaging;

/// <summary>
/// Validates the persisted lock file against the project manifest and package graph.
/// </summary>
public static class PackageLockValidator
{
	/// <summary>
	/// Validates lock file hashes, resolved versions, direct dependencies, and transitive dependencies.
	/// </summary>
	/// <param name="manifest">
	/// Project manifest whose direct dependencies must remain in sync with the lock file.
	/// </param>
	/// <param name="lockFile">
	/// Lock file to validate.
	/// </param>
	/// <param name="message">
	/// Receives the validation failure detail, or an empty string when validation succeeds.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the lock file is valid and in sync; otherwise <see langword="false"/>.
	/// </returns>
	public static bool Validate(ProjectManifest manifest, LockFile lockFile, out string message)
	{
		foreach (var package in lockFile.Packages)
		{
			if (!IsValidContentHash(package.Value.ContentHash))
			{
				message = $"cvolo.lock.json has an invalid content hash for package '{package.Key}'.";

				return false;
			}

			try
			{
				SemanticVersion.Parse(package.Value.Resolved);
			}
			catch (PackageException)
			{
				message = $"cvolo.lock.json has an invalid resolved version for package '{package.Key}'.";

				return false;
			}
		}

		foreach (var dependency in manifest.Dependencies)
		{
			if (!IsLockedVersionAllowed(lockFile, dependency.Id, dependency.Version))
			{
				message = $"cvolo.lock.json is out of sync for package '{dependency.Id}'; run 'cvolo pkg update'.";

				return false;
			}
		}

		foreach (var package in lockFile.Packages)
		{
			foreach (var dependency in package.Value.Dependencies)
			{
				if (!lockFile.Packages.ContainsKey(dependency.Key))
				{
					message = $"cvolo.lock.json is missing transitive package '{dependency.Key}' required by '{package.Key}'; run 'cvolo pkg update'.";

					return false;
				}

				if (!IsLockedVersionAllowed(lockFile, dependency.Key, dependency.Value))
				{
					message = $"cvolo.lock.json is out of sync for transitive package '{dependency.Key}' required by '{package.Key}'; run 'cvolo pkg update'.";

					return false;
				}
			}
		}

		message = string.Empty;

		return true;
	}

	/// <summary>
	/// Checks whether the locked version satisfies the requested version range.
	/// </summary>
	/// <param name="lockFile">
	/// Lock file containing the resolved package entries.
	/// </param>
	/// <param name="id">
	/// Package identifier to look up in the lock file.
	/// </param>
	/// <param name="range">
	/// Version range declared for the dependency.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the locked version satisfies the range; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsLockedVersionAllowed(LockFile lockFile, string id, string range)
	{
		if (!lockFile.Packages.TryGetValue(id, out var locked))
			return false;

		return VersionRange.Parse(range).Allows(SemanticVersion.Parse(locked.Resolved));
	}

	/// <summary>
	/// Checks whether a content hash uses the canonical blake3 prefix and hexadecimal digest shape.
	/// </summary>
	/// <param name="hash">
	/// Content hash string to validate.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the hash has the expected prefix and 64 hexadecimal digits; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsValidContentHash(string hash)
	{
		const string prefix = "blake3:";
		if (!hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			return false;

		if (hash.Length != prefix.Length + 64)
			return false;

		return hash[prefix.Length..].All(Uri.IsHexDigit);
	}
}
