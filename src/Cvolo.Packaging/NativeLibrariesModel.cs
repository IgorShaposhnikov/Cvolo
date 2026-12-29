using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Cvolo.Packaging;

/// <summary>
/// The compilation target OS a &lt;NativeLibraries&gt; group applies to.
/// Parse-time canonical values: windows, linux, macos.
/// </summary>
public enum NativeLibraryTarget
{
	/// <summary>
	/// The Windows target OS.
	/// </summary>
	Windows,

	/// <summary>
	/// The Linux target OS.
	/// </summary>
	Linux,

	/// <summary>
	/// The macOS target OS.
	/// </summary>
	MacOS
}

/// <summary>
/// One &lt;NativeLibraries&gt; block: a target-specific group of explicit native-library mappings
/// declared by the final application's .cvlproj.
/// </summary>
/// <param name="Target">
/// The target OS the group applies to (required).
/// </param>
/// <param name="Arch">
/// Optional requested-target architecture: "x64", "arm64", or "x86". Null matches any.
/// </param>
/// <param name="Configuration">
/// Optional requested-target configuration: "Debug" or "Release". Null matches any.
/// </param>
/// <param name="Libraries">
/// The &lt;NativeLibrary&gt; mappings inside the block.
/// </param>
public sealed record NativeLibrariesGroup(
	NativeLibraryTarget Target,
	string? Arch,
	string? Configuration,
	IReadOnlyList<NativeLibraryDeclaration> Libraries);

/// <summary>
/// One &lt;NativeLibrary&gt; element inside a &lt;NativeLibraries&gt; block.
/// </summary>
/// <param name="For">
/// The opaque logical library id (compared ordinal, case-sensitive, complete string).
/// </param>
/// <param name="Path">
/// The link-time input, resolved relative to the application .cvlproj directory.
/// </param>
/// <param name="RuntimeFiles">
/// Explicit runtime artifacts copied next to the output after a successful link.
/// </param>
public sealed record NativeLibraryDeclaration(
	string For,
	string Path,
	IReadOnlyList<string> RuntimeFiles);

/// <summary>
/// How native-library resolution ended for one logical library.
/// </summary>
public enum NativeLibraryMatchKind
{
	/// <summary>
	/// No group matched the requested target/arch/configuration.
	/// </summary>
	NotFound,

	/// <summary>
	/// A unique most-specific group was selected.
	/// </summary>
	Selected,

	/// <summary>
	/// Two matching groups are incomparable; neither dominates the other.
	/// </summary>
	Ambiguous
}

/// <summary>
/// The outcome of selecting a &lt;NativeLibraries&gt; mapping for a logical library on one request.
/// </summary>
/// <param name="Kind">
/// The outcome.
/// </param>
/// <param name="Group">
/// The selected group when <see cref="Kind"/> is <see cref="NativeLibraryMatchKind.Selected"/>.
/// </param>
/// <param name="Declaration">
/// The selected declaration when <see cref="Kind"/> is <see cref="NativeLibraryMatchKind.Selected"/>.
/// </param>
/// <param name="Conflict">
/// One of the conflicting groups when <see cref="Kind"/> is <see cref="NativeLibraryMatchKind.Ambiguous"/>.
/// </param>
public sealed record NativeLibrarySelection(
	NativeLibraryMatchKind Kind,
	NativeLibrariesGroup? Group = null,
	NativeLibraryDeclaration? Declaration = null,
	NativeLibrariesGroup? Conflict = null);

/// <summary>
/// Parses and validates the .cvlproj &lt;NativeLibraries&gt; model (Application-Native-Library-Resolution INC).
/// Validation is strict at project load: unknown targets/architectures/configurations, unexpected
/// attributes or elements, blank values, unsupported path expressions, duplicate selectors, and
/// ambiguous matching candidates are all hard errors. No Condition/MSBuild-expression language exists.
/// </summary>
public static partial class NativeLibrariesParser
{
	/// <summary>
	/// Recognizes unsupported path-expression syntax in native library entries.
	/// </summary>
	private static readonly Regex _environmentExpression = EnvironmentExpressionRegex();

	/// <summary>
	/// Compares native library selectors by target, architecture, and configuration.
	/// </summary>
	private static readonly IEqualityComparer<(string, NativeLibraryTarget, string?, string?)> _duplicateSelectorComparer =
		new ValueTupleComparer();

	/// <summary>
	/// Parses all &lt;NativeLibraries&gt; direct children of the project root.
	/// </summary>
	/// <param name="projectRoot">
	/// The &lt;Project&gt; root element of the .cvlproj.
	/// </param>
	/// <param name="warnings">
	/// Collects non-fatal advisories (e.g. absolute-path portability).
	/// </param>
	/// <returns>
	/// The parsed native-library groups in document order.
	/// </returns>
	public static IReadOnlyList<NativeLibrariesGroup> Parse(XElement projectRoot, List<(string Code, string Message)> warnings)
	{
		var groups = new List<NativeLibrariesGroup>();

		foreach (var block in projectRoot.Elements("NativeLibraries"))
		{
			var target = ParseTarget(block);
			var arch = ParseArchitecture(block);
			var configuration = ParseConfiguration(block);

			foreach (var attribute in block.Attributes())
			{
				if (attribute.Name.LocalName is not ("Target" or "Arch" or "Configuration"))
					throw StructureError(block, $"Unexpected attribute '{attribute.Name.LocalName}' on <NativeLibraries>.");
			}

			var libraries = new List<NativeLibraryDeclaration>();

			foreach (var element in block.Elements())
			{
				if (element.Name.LocalName != "NativeLibrary")
					throw StructureError(block, $"Unexpected element <{element.Name.LocalName}> inside <NativeLibraries>.");

				libraries.Add(ParseLibrary(element, warnings));
			}

			groups.Add(new NativeLibrariesGroup(target, arch, configuration, libraries));
		}

		ValidateNoDuplicates(groups);
		ValidateNoAmbiguity(groups);

		return groups;
	}

	/// <summary>
	/// Parses and validates the required Target attribute of one native-library group.
	/// </summary>
	/// <param name="block">
	/// The &lt;NativeLibraries&gt; element being parsed.
	/// </param>
	/// <returns>
	/// The canonical target OS.
	/// </returns>
	private static NativeLibraryTarget ParseTarget(XElement block)
	{
		var target = (string?)block.Attribute("Target");
		if (string.IsNullOrWhiteSpace(target))
			throw StructureError(block, "<NativeLibraries> requires a <Target> attribute (windows, linux, or macos).");

		var canonical = target.Trim().ToLowerInvariant();

		switch (canonical)
		{
			case "windows":
				return NativeLibraryTarget.Windows;
			case "linux":
				return NativeLibraryTarget.Linux;
			case "macos":
				return NativeLibraryTarget.MacOS;
			default:
				var message = $"<NativeLibraries Target=\"{target.Trim()}\"> is not a supported target. Expected 'windows', 'linux', or 'macos'.";

				throw new PackageException(PackageDiagnosticIds.NativeLibrariesUnknownTarget, message);
		}
	}

	/// <summary>
	/// Parses and validates the optional Arch attribute of one native-library group.
	/// </summary>
	/// <param name="block">
	/// The &lt;NativeLibraries&gt; element being parsed.
	/// </param>
	/// <returns>
	/// The canonical architecture value, or <see langword="null"/> when the attribute is absent or blank.
	/// </returns>
	private static string? ParseArchitecture(XElement block)
	{
		var arch = (string?)block.Attribute("Arch");
		if (string.IsNullOrWhiteSpace(arch))
			return null;

		var canonical = arch.Trim().ToLowerInvariant();

		switch (canonical)
		{
			case "x64" or "arm64" or "x86":
				return canonical;
			default:
				var message = $"<NativeLibraries Arch=\"{arch.Trim()}\"> is not a supported architecture. Expected 'x64', 'arm64', or 'x86'.";

				throw new PackageException(PackageDiagnosticIds.NativeLibrariesUnknownArchitecture, message);
		}
	}

	/// <summary>
	/// Parses and validates the optional Configuration attribute of one native-library group.
	/// </summary>
	/// <param name="block">
	/// The &lt;NativeLibraries&gt; element being parsed.
	/// </param>
	/// <returns>
	/// The canonical configuration value, or <see langword="null"/> when the attribute is absent or blank.
	/// </returns>
	private static string? ParseConfiguration(XElement block)
	{
		var configuration = (string?)block.Attribute("Configuration");
		if (string.IsNullOrWhiteSpace(configuration))
			return null;

		var canonical = configuration.Trim().ToLowerInvariant();

		switch (canonical)
		{
			case "debug" or "release":
				return canonical == "debug" ? "Debug" : "Release";
			default:
				var message = $"<NativeLibraries Configuration=\"{configuration.Trim()}\"> is not a supported configuration. Expected 'Debug' or 'Release'.";

				throw new PackageException(PackageDiagnosticIds.NativeLibrariesUnknownConfiguration, message);
		}
	}

	/// <summary>
	/// Parses one &lt;NativeLibrary&gt; element and its nested runtime-file declarations.
	/// </summary>
	/// <param name="element">
	/// The &lt;NativeLibrary&gt; element to parse.
	/// </param>
	/// <param name="warnings">
	/// Collects non-fatal advisories discovered while parsing the element.
	/// </param>
	/// <returns>
	/// The parsed native-library declaration.
	/// </returns>
	private static NativeLibraryDeclaration ParseLibrary(XElement element, List<(string Code, string Message)> warnings)
	{
		foreach (var attribute in element.Attributes())
		{
			if (attribute.Name.LocalName is not ("For" or "Path"))
				throw StructureError(element, $"Unexpected attribute '{attribute.Name.LocalName}' on <NativeLibrary>.");
		}

		var forName = ((string?)element.Attribute("For"))?.Trim();
		if (string.IsNullOrEmpty(forName))
			throw StructureError(element, "<NativeLibrary> requires a non-empty 'For' attribute.");

		var path = ValidatePath((string?)element.Attribute("Path"), element, "Path");
		if (path is not null)
		{
			try
			{
				if (Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(path))
				{
					var message = $"<NativeLibrary For=\"{forName}\" Path=\"{path}\"> uses an absolute path; this is not portable across machines/projects. Prefer a path relative to the application .cvlproj.";
					warnings.Add((PackageDiagnosticIds.NativeLibrariesAbsolutePath, message));
				}
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
			{
				throw StructureError(element, $"Invalid path value: {path}");
			}
		}

		var runtimeFiles = new List<string>();

		foreach (var child in element.Elements())
		{
			if (child.Name.LocalName != "RuntimeFile")
				throw StructureError(element, $"Unexpected element <{child.Name.LocalName}> inside <NativeLibrary>.");

			foreach (var attribute in child.Attributes())
			{
				if (attribute.Name.LocalName != "Path")
					throw StructureError(child, $"Unexpected attribute '{attribute.Name.LocalName}' on <RuntimeFile>.");
			}

			if (child.Elements().Any())
				throw StructureError(child, "<RuntimeFile> must not contain nested elements.");

			if (ValidatePath((string?)child.Attribute("Path"), child, "Path") is { } runtimePath)
			{
				runtimeFiles.Add(runtimePath);
			}
		}

		return new NativeLibraryDeclaration(forName, path!, runtimeFiles);
	}

	/// <summary>
	/// Trims and validates a native-library path attribute, rejecting unsupported expressions.
	/// </summary>
	/// <param name="value">
	/// The raw attribute value to validate.
	/// </param>
	/// <param name="element">
	/// The element that owns the attribute, used for diagnostic context.
	/// </param>
	/// <param name="attributeName">
	/// The attribute name reported when the value is missing or blank.
	/// </param>
	/// <returns>
	/// The trimmed literal filesystem path.
	/// </returns>
	private static string? ValidatePath(string? value, XElement element, string attributeName)
	{
		var path = value?.Trim();
		if (string.IsNullOrEmpty(path))
			throw StructureError(element, $"<{element.Name.LocalName}> requires a non-empty '{attributeName}' attribute.");

		if (path.Contains('$') || _environmentExpression.IsMatch(path))
		{
			var message = $"Path '{path}' contains an unsupported environment/MSBuild expression ($(...), ${{...}}, %NAME%). Native library paths must be literal filesystem paths.";

			throw new PackageException(PackageDiagnosticIds.NativeLibrariesInvalidPath, message);
		}

		return path;
	}

	/// <summary>
	/// Rejects duplicate native-library selectors within the same target/architecture/configuration tuple.
	/// </summary>
	/// <param name="groups">
	/// The parsed native-library groups to validate.
	/// </param>
	private static void ValidateNoDuplicates(IReadOnlyList<NativeLibrariesGroup> groups)
	{
		var seen = new Dictionary<(string, NativeLibraryTarget, string?, string?), NativeLibraryDeclaration>(_duplicateSelectorComparer);

		foreach (var group in groups)
		{
			foreach (var declaration in group.Libraries)
			{
				var key = (declaration.For, group.Target, group.Arch, group.Configuration);
				if (seen.TryGetValue(key, out var previous))
				{
					var message = $"Duplicate native-library mapping for '{declaration.For}' on {group.Target}/{group.Arch ?? "*"}/{group.Configuration ?? "*"} " +
						$"declared more than once (first declared at '{previous.Path}', again at '{declaration.Path}').";

					throw new PackageException(PackageDiagnosticIds.NativeLibrariesDuplicateSelector, message);
				}

				seen.Add(key, declaration);
			}
		}
	}

	/// <summary>
	/// Rejects selector combinations where two native-library mappings are incomparable for one logical library.
	/// </summary>
	/// <param name="groups">
	/// The parsed native-library groups to validate.
	/// </param>
	private static void ValidateNoAmbiguity(IReadOnlyList<NativeLibrariesGroup> groups)
	{
		var libraryNames = groups
			.SelectMany(group => group.Libraries.Select(library => library.For))
			.Distinct(StringComparer.Ordinal);

		foreach (var forName in libraryNames)
		{
			var own = groups
				.Where(group => group.Libraries.Any(library => library.For == forName))
				.ToList();
			var targets = own
				.Select(group => group.Target)
				.Distinct()
				.ToList();
			var arches = own
				.Select(group => group.Arch)
				.Append(null)
				.Distinct()
				.ToList();
			var configurations = own
				.Select(group => group.Configuration)
				.Append(null)
				.Distinct()
				.ToList();

			foreach (var target in targets)
			{
				foreach (var arch in arches)
				{
					foreach (var configuration in configurations)
					{
						var selection = NativeLibrarySelector.Select(groups, forName, target, arch, configuration);
						if (selection.Kind != NativeLibraryMatchKind.Ambiguous)
							continue;

						if (selection.Group is not { } group || selection.Conflict is not { } conflict)
							continue;

						var message = $"Native-library mappings for '{forName}' are ambiguous for {target}/{arch ?? "*"}/{configuration ?? "*"}: " +
							$"'{group.Arch ?? "*"}/{group.Configuration ?? "*"}' and '{conflict.Arch ?? "*"}/{conflict.Configuration ?? "*"}' " +
							"both match and neither is more specific. Add an explicit mapping that dominates both.";

						throw new PackageException(PackageDiagnosticIds.NativeLibrariesAmbiguous, message);
					}
				}
			}
		}
	}

	/// <summary>
	/// Creates the structure diagnostic used for malformed native-library project elements.
	/// </summary>
	/// <param name="element">
	/// The element whose structure is invalid.
	/// </param>
	/// <param name="message">
	/// The specific structural error message.
	/// </param>
	/// <returns>
	/// A package exception describing the malformed structure.
	/// </returns>
	private static PackageException StructureError(XElement element, string message)
	{
		return new(PackageDiagnosticIds.NativeLibrariesInvalidStructure, message);
	}

	/// <summary>
	/// Compares native-library selector tuples by ordinal library id and exact selector values.
	/// </summary>
	private sealed class ValueTupleComparer : IEqualityComparer<(string, NativeLibraryTarget, string?, string?)>
	{
		/// <summary>
		/// Determines whether two selector tuples contain equal values.
		/// </summary>
		/// <param name="left">
		/// The first selector tuple.
		/// </param>
		/// <param name="right">
		/// The second selector tuple.
		/// </param>
		/// <returns>
		/// <see langword="true"/> when both tuples match; otherwise <see langword="false"/>.
		/// </returns>
		public bool Equals((string, NativeLibraryTarget, string?, string?) left, (string, NativeLibraryTarget, string?, string?) right)
		{
			if (left.Item1 != right.Item1)
				return false;

			if (left.Item2 != right.Item2)
				return false;

			if (left.Item3 != right.Item3)
				return false;

			return left.Item4 == right.Item4;
		}

		/// <summary>
		/// Computes an ordinal hash code for a selector tuple.
		/// </summary>
		/// <param name="value">
		/// The selector tuple to hash.
		/// </param>
		/// <returns>
		/// The combined hash code.
		/// </returns>
		public int GetHashCode((string, NativeLibraryTarget, string?, string?) value)
		{
			var hash = new HashCode();
			hash.Add(value.Item1, StringComparer.Ordinal);
			hash.Add(value.Item2);
			hash.Add(value.Item3);
			hash.Add(value.Item4);

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Matches unsupported environment or MSBuild-style variable expressions in path values.
	/// </summary>
	[GeneratedRegex("%\\w+%", RegexOptions.Compiled)]
	private static partial Regex EnvironmentExpressionRegex();
}

/// <summary>
/// Pure selection of the most-specific matching &lt;NativeLibraries&gt; mapping for one logical library.
/// A group without an optional selector matches any value of that dimension; among matched groups the
/// unique most-specific one (selector-set inclusion) wins.
/// </summary>
public static class NativeLibrarySelector
{
	/// <summary>
	/// Selects the native-library mapping for <paramref name="forName"/> on the requested target,
	/// architecture (canonical x64/arm64/x86 or null), and configuration (Debug/Release or null).
	/// </summary>
	/// <param name="groups">
	/// The declared native-library groups to search.
	/// </param>
	/// <param name="forName">
	/// The logical library id to resolve.
	/// </param>
	/// <param name="target">
	/// The requested target OS.
	/// </param>
	/// <param name="arch">
	/// The requested canonical architecture, or <see langword="null"/> when unspecified.
	/// </param>
	/// <param name="configuration">
	/// The requested configuration, or <see langword="null"/> when unspecified.
	/// </param>
	/// <returns>
	/// The selected, not-found, or ambiguous outcome for the requested library.
	/// </returns>
	public static NativeLibrarySelection Select(
		IReadOnlyList<NativeLibrariesGroup> groups,
		string forName,
		NativeLibraryTarget target,
		string? arch,
		string? configuration)
	{
		var matched = groups
			.Where(group => IsMatchingGroup(group, forName, target, arch, configuration))
			.ToList();

		var declaration = matched
			.SelectMany(group => SelectMatchingDeclarations(group, forName))
			.ToList();
		if (declaration.Count == 1)
		{
			var singleDeclaration = declaration[0];

			return new NativeLibrarySelection(NativeLibraryMatchKind.Selected, singleDeclaration.Group, singleDeclaration.Declaration);
		}

		if (declaration.Count == 0)
			return new NativeLibrarySelection(NativeLibraryMatchKind.NotFound);

		// Keep only maximal groups: no other matched group is strictly more specific.
		var maximal = declaration
			.Where(candidate => !declaration.Any(other => IsMoreSpecificOther(other, candidate)))
			.ToList();
		if (maximal.Count == 1)
		{
			var winner = maximal[0];

			return new NativeLibrarySelection(NativeLibraryMatchKind.Selected, winner.Group, winner.Declaration);
		}

		NativeLibrariesGroup? conflictGroup = maximal.Count > 1 ? maximal[1].Group : null;

		return new NativeLibrarySelection(NativeLibraryMatchKind.Ambiguous, maximal[0].Group, maximal[0].Declaration, conflictGroup);
	}

	/// <summary>
	/// Checks whether a group declares the requested library and matches the target, architecture, and configuration.
	/// </summary>
	/// <param name="group">
	/// The group to test.
	/// </param>
	/// <param name="forName">
	/// The logical library id to look for.
	/// </param>
	/// <param name="target">
	/// The requested target OS.
	/// </param>
	/// <param name="arch">
	/// The requested canonical architecture, or <see langword="null"/> when unspecified.
	/// </param>
	/// <param name="configuration">
	/// The requested configuration, or <see langword="null"/> when unspecified.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the group is a candidate match; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsMatchingGroup(
		NativeLibrariesGroup group,
		string forName,
		NativeLibraryTarget target,
		string? arch,
		string? configuration)
	{
		if (!group.Libraries.Any(library => library.For == forName))
			return false;

		if (group.Target != target)
			return false;

		if (group.Arch is not null && group.Arch != arch)
			return false;

		if (group.Configuration is null)
			return true;

		return group.Configuration == configuration;
	}

	/// <summary>
	/// Projects the matching library declarations of one group into group/declaration pairs.
	/// </summary>
	/// <param name="group">
	/// The matched group to inspect.
	/// </param>
	/// <param name="forName">
	/// The logical library id to select.
	/// </param>
	/// <returns>
	/// The matching declaration pairs from the group.
	/// </returns>
	private static IEnumerable<(NativeLibrariesGroup Group, NativeLibraryDeclaration Declaration)> SelectMatchingDeclarations(
		NativeLibrariesGroup group,
		string forName)
	{
		return group.Libraries
			.Where(library => library.For == forName)
			.Select(library => (Group: group, Declaration: library));
	}

	/// <summary>
	/// Checks whether another declaration belongs to a strictly more specific group than the candidate.
	/// </summary>
	/// <param name="other">
	/// The competing declaration to compare.
	/// </param>
	/// <param name="candidate">
	/// The candidate declaration being tested for maximality.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the other declaration dominates the candidate; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsMoreSpecificOther(
		(NativeLibrariesGroup Group, NativeLibraryDeclaration Declaration) other,
		(NativeLibrariesGroup Group, NativeLibraryDeclaration Declaration) candidate)
	{
		if (ReferenceEquals(other.Declaration, candidate.Declaration))
			return false;

		return StrictlyMoreSpecific(other.Group!, candidate.Group!);
	}

	/// <summary>
	/// True when <paramref name="candidate"/> is strictly more specific than <paramref name="referenceGroup"/>: it includes
	/// every selector <paramref name="referenceGroup"/> declares (on the matching target) and declares at least one
	/// extra selector. A group without an optional selector cannot dominate a group that sets it.
	/// </summary>
	/// <param name="candidate">
	/// The candidate group that may be more specific.
	/// </param>
	/// <param name="referenceGroup">
	/// The group being dominated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="candidate"/> strictly dominates <paramref name="referenceGroup"/>; otherwise <see langword="false"/>.
	/// </returns>
	private static bool StrictlyMoreSpecific(NativeLibrariesGroup candidate, NativeLibrariesGroup referenceGroup)
	{
		var coversArch = referenceGroup.Arch is null || candidate.Arch == referenceGroup.Arch;
		var coversConfiguration = referenceGroup.Configuration is null || candidate.Configuration == referenceGroup.Configuration;
		var strictlyNarrower = candidate.Arch != referenceGroup.Arch || candidate.Configuration != referenceGroup.Configuration;

		if (!coversArch)
			return false;

		if (!coversConfiguration)
			return false;

		return strictlyNarrower;
	}
}
