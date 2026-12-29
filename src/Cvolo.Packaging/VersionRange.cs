namespace Cvolo.Packaging;

/// <summary>
/// Represents a parsed package version constraint, including wildcard, caret, tilde,
/// and exact version forms.
/// </summary>
public sealed class VersionRange
{
	/// <summary>
	/// Stores the original trimmed range text used for diagnostics and formatting.
	/// </summary>
	private readonly string _text;

	/// <summary>
	/// Stores the inclusive lower bound for ranged constraints, or <see langword="null"/> for wildcards.
	/// </summary>
	private readonly SemanticVersion? _lower;

	/// <summary>
	/// Stores the exclusive upper bound for ranged constraints, or <see langword="null"/> when unbounded.
	/// </summary>
	private readonly SemanticVersion? _upper;

	/// <summary>
	/// Indicates that the range matches by wildcard components rather than explicit bounds.
	/// </summary>
	private readonly bool _floating;

	/// <summary>
	/// Stores the pinned major version for floating constraints, or <see langword="null"/> when unpinned.
	/// </summary>
	private readonly int? _major;

	/// <summary>
	/// Stores the pinned minor version for floating constraints, or <see langword="null"/> when unpinned.
	/// </summary>
	private readonly int? _minor;

	/// <summary>
	/// Initializes a parsed range with its normalized text, bounds, and optional floating components.
	/// </summary>
	/// <param name="text">
	/// The original trimmed range text preserved for <see cref="ToString"/>.
	/// </param>
	/// <param name="lower">
	/// The inclusive lower bound, or <see langword="null"/> when the range has no lower bound.
	/// </param>
	/// <param name="upper">
	/// The exclusive upper bound, or <see langword="null"/> when the range is unbounded above.
	/// </param>
	/// <param name="floating">
	/// Whether the range matches wildcard floating components instead of explicit bounds.
	/// </param>
	/// <param name="major">
	/// The required major version for a floating range, or <see langword="null"/> when unconstrained.
	/// </param>
	/// <param name="minor">
	/// The required minor version for a floating range, or <see langword="null"/> when unconstrained.
	/// </param>
	private VersionRange(string text, SemanticVersion? lower, SemanticVersion? upper, bool floating = false, int? major = null, int? minor = null)
	{
		_text = text;
		_lower = lower;
		_upper = upper;
		_floating = floating;
		_major = major;
		_minor = minor;
	}

	/// <summary>
	/// Parses a package version range expression, treating null or whitespace as the
	/// unconstrained wildcard range.
	/// </summary>
	/// <param name="text">
	/// The range text to parse, or <see langword="null"/> for the wildcard range.
	/// </param>
	/// <returns>
	/// The parsed version range represented by <paramref name="text"/>.
	/// </returns>
	/// <exception cref="PackageException">
	/// Thrown when a wildcard range contains an invalid version component.
	/// </exception>
	public static VersionRange Parse(string? text)
	{
		var range = string.IsNullOrWhiteSpace(text) ? "*" : text.Trim();
		if (range == "*")
			return new VersionRange(range, null, null, floating: true);

		if (range.EndsWith(".*", StringComparison.Ordinal))
		{
			var parts = range[..^2].Split('.');
			if (parts.Length is < 1 or > 2)
			{
				var invalidRangeMessage = $"Invalid version range '{range}'.";

				throw new PackageException(PackageDiagnosticIds.InvalidSemVer, invalidRangeMessage);
			}

			if (!int.TryParse(parts[0], out var major))
			{
				var invalidRangeMessage = $"Invalid version range '{range}'.";

				throw new PackageException(PackageDiagnosticIds.InvalidSemVer, invalidRangeMessage);
			}

			int? minor = null;

			if (parts.Length == 2)
			{
				if (!int.TryParse(parts[1], out var parsedMinor))
				{
					var invalidRangeMessage = $"Invalid version range '{range}'.";

					throw new PackageException(PackageDiagnosticIds.InvalidSemVer, invalidRangeMessage);
				}

				minor = parsedMinor;
			}

			return new VersionRange(range, null, null, floating: true, major: major, minor: minor);
		}

		if (range[0] == '^')
		{
			var lower = SemanticVersion.Parse(range[1..]);

			return new VersionRange(range, lower, new SemanticVersion(lower.Major + 1, 0, 0));
		}

		if (range[0] == '~')
		{
			var lower = SemanticVersion.Parse(range[1..]);

			return new VersionRange(range, lower, new SemanticVersion(lower.Major, lower.Minor + 1, 0));
		}

		var exact = SemanticVersion.Parse(range);

		return new VersionRange(range, exact, exact);
	}

	/// <summary>
	/// Checks whether a concrete semantic version satisfies this range constraint.
	/// </summary>
	/// <param name="version">
	/// The concrete version to test against the parsed bounds or floating components.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the version satisfies the range; otherwise <see langword="false"/>.
	/// </returns>
	public bool Allows(SemanticVersion version)
	{
		if (_floating)
		{
			if (_major.HasValue && version.Major != _major.Value)
				return false;

			if (_minor.HasValue && version.Minor != _minor.Value)
				return false;

			return true;
		}

		if (_lower is null)
			return true;

		if (_upper is not null && _lower.Equals(_upper))
			return version.Equals(_lower);

		if (version.CompareTo(_lower) < 0)
		{
			return false;
		}

		if (_upper is null)
		{
			return true;
		}

		return version.CompareTo(_upper) < 0;
	}

	/// <summary>
	/// Returns the original range text preserved during parsing.
	/// </summary>
	/// <returns>
	/// The trimmed range text supplied when the range was created.
	/// </returns>
	public override string ToString()
	{
		return _text;
	}
}
