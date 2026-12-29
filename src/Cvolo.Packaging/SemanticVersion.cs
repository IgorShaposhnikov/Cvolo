using System.Text;

namespace Cvolo.Packaging;

/// <summary>
/// A strict Semantic Version 2.0.0 value (MAJOR.MINOR.PATCH with optional
/// prerelease and build metadata). Parsing is validated against the formal
/// grammar; an invalid value raises <see cref="PackageException"/> CVLP3002.
/// </summary>
public sealed class SemanticVersion : IComparable<SemanticVersion>
{
	/// <summary>
	/// Gets the major version component.
	/// </summary>
	public int Major { get; }

	/// <summary>
	/// Gets the minor version component.
	/// </summary>
	public int Minor { get; }

	/// <summary>
	/// Gets the patch version component.
	/// </summary>
	public int Patch { get; }

	/// <summary>
	/// Gets the prerelease identifier text, or an empty string when absent.
	/// </summary>
	public string Prerelease { get; }

	/// <summary>
	/// Gets the build metadata text, or an empty string when absent.
	/// </summary>
	public string BuildMetadata { get; }

	/// <summary>
	/// Creates a semantic version from already validated components.
	/// </summary>
	internal SemanticVersion(int major, int minor, int patch, string prerelease = "", string buildMetadata = "")
	{
		Major = major;
		Minor = minor;
		Patch = patch;
		Prerelease = prerelease;
		BuildMetadata = buildMetadata;
	}

	/// <summary>
	/// Parses a SemVer 2.0 string, throwing CVLP3002 when it is not valid.
	/// </summary>
	/// <returns>
	/// The parsed semantic version.
	/// </returns>
	public static SemanticVersion Parse(string value)
	{
		if (!TryParse(value, out var version))
			throw new PackageException(PackageDiagnosticIds.InvalidSemVer, $"{value} is not valid SemVer 2.0.", value);

		return version!;
	}

	/// <summary>
	/// Tries to parse a SemVer 2.0 string against the formal grammar.
	/// </summary>
	/// <param name="value">
	/// The version text to parse; null or whitespace is rejected.
	/// </param>
	/// <param name="version">
	/// The parsed version when parsing succeeds; otherwise null.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="value"/> is valid SemVer 2.0; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryParse(string? value, out SemanticVersion? version)
	{
		version = null;

		if (string.IsNullOrWhiteSpace(value))
			return false;

		var core = value;
		var buildMetadata = string.Empty;
		var prerelease = string.Empty;
		var hasBuild = false;
		var hasPrerelease = false;

		var buildIndex = core.IndexOf('+');
		if (buildIndex >= 0)
		{
			hasBuild = true;
			buildMetadata = core[(buildIndex + 1)..];
			core = core[..buildIndex];
		}

		// An identifier after '+' must not be empty; absence of '+' is always fine.
		if (hasBuild)
		{
			if (buildMetadata.Length == 0)
				return false;

			if (!IsValidIdentifiers(buildMetadata, allowLeadingZeros: true))
				return false;
		}

		var prereleaseIndex = core.IndexOf('-');
		if (prereleaseIndex >= 0)
		{
			hasPrerelease = true;
			prerelease = core[(prereleaseIndex + 1)..];
			core = core[..prereleaseIndex];
		}

		// An identifier after '-' must not be empty; absence of '-' is always fine.
		if (hasPrerelease)
		{
			if (prerelease.Length == 0)
				return false;

			if (!IsValidIdentifiers(prerelease, allowLeadingZeros: false))
				return false;
		}

		var parts = core.Split('.');
		if (parts.Length != 3)
			return false;

		if (!int.TryParse(parts[0], out var major) || major < 0)
			return false;

		if (!int.TryParse(parts[1], out var minor) || minor < 0)
			return false;

		if (!int.TryParse(parts[2], out var patch) || patch < 0)
			return false;

		if (parts[0].Length > 1 && parts[0][0] == '0')
			return false;

		if (parts[1].Length > 1 && parts[1][0] == '0')
			return false;

		if (parts[2].Length > 1 && parts[2][0] == '0')
			return false;

		version = new SemanticVersion(major, minor, patch, prerelease, buildMetadata);

		return true;
	}

	/// <summary>
	/// Checks that every dot-separated identifier is non-empty and uses valid SemVer characters.
	/// </summary>
	/// <param name="text">
	/// The identifier sequence to validate.
	/// </param>
	/// <param name="allowLeadingZeros">
	/// Whether numeric identifiers may carry leading zeros, which build metadata permits but prerelease does not.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when all identifiers are valid; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsValidIdentifiers(string text, bool allowLeadingZeros)
	{
		var identifiers = text.Split('.');

		foreach (var identifier in identifiers)
		{
			if (identifier.Length == 0)
				return false;

			foreach (var c in identifier)
			{
				var isAlphanumeric = c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z';

				if (!isAlphanumeric && c != '-')
					return false;
			}

			var isNumeric = identifier.All(static c => c is >= '0' and <= '9');
			if (!isNumeric || allowLeadingZeros)
				continue;

			if (identifier.Length > 1 && identifier[0] == '0')
				return false;
		}

		return true;
	}

	/// <summary>
	/// Formats the version back into SemVer 2.0 text, omitting absent prerelease and build metadata.
	/// </summary>
	/// <returns>
	/// The canonical version text.
	/// </returns>
	public override string ToString()
	{
		var sb = new StringBuilder();
		sb.Append(Major).Append('.').Append(Minor).Append('.').Append(Patch);

		if (Prerelease.Length > 0)
		{
			sb.Append('-').Append(Prerelease);
		}

		if (BuildMetadata.Length > 0)
		{
			sb.Append('+').Append(BuildMetadata);
		}

		return sb.ToString();
	}

	/// <summary>
	/// Compares this version with another object by precedence core and prerelease text.
	/// </summary>
	/// <param name="obj">
	/// The object to compare with this version.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal semantic version; otherwise <see langword="false"/>.
	/// </returns>
	public override bool Equals(object? obj)
	{
		if (obj is not SemanticVersion other)
		{
			return false;
		}

		if (CompareCore(other) != 0)
		{
			return false;
		}

		return string.Equals(Prerelease, other.Prerelease, StringComparison.Ordinal);
	}

	/// <summary>
	/// Computes a hash from the precedence core and prerelease text, excluding build metadata.
	/// </summary>
	/// <returns>
	/// The version hash code.
	/// </returns>
	public override int GetHashCode()
	{
		return HashCode.Combine(Major, Minor, Patch, Prerelease);
	}

	/// <summary>
	/// SemVer precedence: build metadata is ignored for ordering; prerelease is lower than release.
	/// </summary>
	/// <param name="other">
	/// The semantic version to compare with this version; must not be null.
	/// </param>
	/// <returns>
	/// A negative value when this version has lower precedence, zero when equal, or a positive value when higher.
	/// </returns>
	public int CompareTo(SemanticVersion? other)
	{
		ArgumentNullException.ThrowIfNull(other);

		return CompareCore(other);
	}

	/// <summary>
	/// Compares the precedence core and prerelease identifiers of two semantic versions.
	/// </summary>
	/// <param name="other">
	/// The non-null semantic version to compare with this version.
	/// </param>
	/// <returns>
	/// A negative value when this version has lower precedence, zero when equal, or a positive value when higher.
	/// </returns>
	private int CompareCore(SemanticVersion other)
	{
		if (Major != other.Major)
			return Major.CompareTo(other.Major);

		if (Minor != other.Minor)
			return Minor.CompareTo(other.Minor);

		if (Patch != other.Patch)
			return Patch.CompareTo(other.Patch);

		if (Prerelease.Length == 0 && other.Prerelease.Length == 0)
			return 0;

		// A release has higher precedence than a prerelease.
		if (Prerelease.Length == 0)
			return 1;

		if (other.Prerelease.Length == 0)
			return -1;

		var a = Prerelease.Split('.');
		var b = other.Prerelease.Split('.');

		for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
		{
			if (i >= a.Length)
				return -1;

			if (i >= b.Length)
				return 1;

			var isNumA = long.TryParse(a[i], out var numA);
			var isNumB = long.TryParse(b[i], out var numB);

			if (isNumA && isNumB)
			{
				if (numA != numB)
					return numA.CompareTo(numB);
			}
			else if (isNumA)
			{
				// Numeric identifiers have lower precedence than non-numeric ones.
				return -1;
			}
			else if (isNumB)
			{
				return 1;
			}
			else
			{
				var cmp = string.CompareOrdinal(a[i], b[i]);
				if (cmp != 0)
					return cmp;
			}
		}

		return 0;
	}
}
