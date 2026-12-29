using Cvolo.Packaging;

namespace Cvolo.Projects;

/// <summary>
/// Collects System SDK namespaces required by package implementation artifacts.
/// </summary>
/// <remarks>
/// Package bitcode intentionally omits SDK bodies. The executable consumer therefore has to select
/// every System SDK module referenced by that bitcode even when the executable's own sources never
/// import those modules. Sector 5 source metadata is the implementation-level dependency source;
/// API/template units are also consulted so source-fallback and source-backed generic paths behave
/// identically.
/// </remarks>
internal static class PackageSdkDependencyResolver
{
	/// <summary>
	/// Collects the sorted distinct System-rooted namespaces referenced by all implementation
	/// metadata and source fallbacks in the given package artifacts.
	/// </summary>
	public static IReadOnlyList<string> Collect(IEnumerable<ResolvedPackageArtifacts> artifacts)
	{
		var namespaces = new HashSet<string>(StringComparer.Ordinal);

		foreach (var artifact in artifacts)
		{
			foreach (var unit in artifact.ApiMetadata.Units)
			{
				AddSystemNamespaces(namespaces, unit.FileUsings);
				AddSystemNamespaces(namespaces, unit.NamespaceUsings);
			}

			foreach (var unit in artifact.TemplateUnits)
			{
				// Alias directives are deliberately included here. They do not import members into the
				// package scope, but an alias whose target is System.* still means the implementation
				// bitcode depends on that SDK namespace.
				var templateUsings = unit.Usings.Select(usingDirective => usingDirective.NamespaceName);
				AddSystemNamespaces(namespaces, templateUsings);

				if (unit.NamespaceDeclaration is not null)
				{
					var namespaceUsings = unit.NamespaceDeclaration.Usings
						.Select(usingDirective => usingDirective.NamespaceName);
					AddSystemNamespaces(namespaces, namespaceUsings);
				}
			}

			if (artifact.SourceFiles is null)
				continue;

			foreach (var sourceFile in artifact.SourceFiles)
			{
				AddSystemNamespaces(namespaces, ExtractSystemNamespaces(sourceFile.Source));
			}
		}

		var sortedNamespaces = namespaces.ToList();
		sortedNamespaces.Sort(StringComparer.Ordinal);

		return sortedNamespaces;
	}

	/// <summary>
	/// Extracts System-rooted dependencies from one source file. Both ordinary imports, namespace
	/// aliases and fully-qualified references are recognized. The resolver that consumes the result
	/// intersects these candidates with the real SDK namespace catalog, so emitting every dotted
	/// prefix is intentional: it finds the namespace boundary without reimplementing semantic lookup.
	/// </summary>
	internal static IReadOnlyList<string> ExtractSystemNamespaces(string source)
	{
		var namespaces = new HashSet<string>(StringComparer.Ordinal);
		var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
		var lines = source
			.Replace("\r\n", "\n", StringComparison.Ordinal)
			.Split('\n');

		// First collect every using target so alias-qualified references can be expanded even if the
		// implementation is scanned independently of semantic binding.
		foreach (var line in lines)
		{
			if (!TryGetUsingDirective(line.Trim(), out var aliasName, out var usingTarget))
				continue;

			AddSystemNamespace(namespaces, usingTarget);

			if (aliasName is not null && IsSystemRooted(usingTarget))
			{
				aliases[aliasName] = usingTarget;
			}
		}

		foreach (var line in lines)
		{
			foreach (var namespaceName in ExtractQualifiedSystemPrefixes(line))
			{
				AddSystemNamespace(namespaces, namespaceName);
			}

			foreach (var (aliasName, aliasTarget) in aliases)
			{
				foreach (var namespaceName in ExtractAliasQualifiedPrefixes(line, aliasName, aliasTarget))
				{
					AddSystemNamespace(namespaces, namespaceName);
				}
			}
		}

		var sortedNamespaces = namespaces.ToList();
		sortedNamespaces.Sort(StringComparer.Ordinal);

		return sortedNamespaces;
	}

	/// <summary>
	/// Parses a single source line as an ordinary or <c>expose</c> using directive; returns
	/// <see langword="false"/> when the trimmed line is not a terminated using directive.
	/// </summary>
	private static bool TryGetUsingDirective(string trimmed, out string? aliasName, out string namespaceName)
	{
		const string usingPrefix = "using ";
		const string exposeUsingPrefix = "expose using ";

		string body;

		if (trimmed.StartsWith(exposeUsingPrefix, StringComparison.Ordinal))
		{
			body = trimmed[exposeUsingPrefix.Length..];
		}
		else if (trimmed.StartsWith(usingPrefix, StringComparison.Ordinal))
		{
			body = trimmed[usingPrefix.Length..];
		}
		else
		{
			aliasName = null;
			namespaceName = string.Empty;

			return false;
		}

		if (!body.EndsWith(';'))
		{
			aliasName = null;
			namespaceName = string.Empty;

			return false;
		}

		body = body[..^1].Trim();
		var equalsIndex = body.IndexOf('=');
		if (equalsIndex >= 0)
		{
			aliasName = body[..equalsIndex].Trim();
			namespaceName = body[(equalsIndex + 1)..].Trim();

			if (aliasName.Length == 0)
				return false;

			return namespaceName.Length > 0;
		}

		aliasName = null;
		namespaceName = body;

		return namespaceName.Length > 0;
	}

	/// <summary>
	/// Enumerates every dotted prefix of references written through the given alias so the caller can
	/// match them against SDK namespace names.
	/// </summary>
	private static IEnumerable<string> ExtractAliasQualifiedPrefixes(string line, string aliasName, string aliasTarget)
	{
		var needle = aliasName + ".";
		var searchIndex = line.IndexOf(needle, StringComparison.Ordinal);

		while (searchIndex >= 0)
		{
			if (searchIndex > 0)
			{
				var previous = line[searchIndex - 1];
				if (IsIdentifierCharacter(previous))
				{
					searchIndex = line.IndexOf(
						needle,
						searchIndex + needle.Length,
						StringComparison.Ordinal);

					continue;
				}
			}

			var end = searchIndex + aliasName.Length;

			while (end < line.Length && IsIdentifierCharacter(line[end]))
			{
				end++;
			}

			var suffix = line[(searchIndex + aliasName.Length)..end].TrimEnd('.');
			var expanded = aliasTarget + suffix;
			var parts = expanded.Split('.', StringSplitOptions.RemoveEmptyEntries);

			for (var length = 1; length <= parts.Length; length++)
			{
				yield return string.Join('.', parts.Take(length));
			}

			searchIndex = line.IndexOf(needle, end, StringComparison.Ordinal);
		}
	}

	/// <summary>
	/// Checks whether a namespace name is the System root itself or is rooted under it.
	/// </summary>
	private static bool IsSystemRooted(string namespaceName)
	{
		if (namespaceName == "System")
			return true;

		return namespaceName.StartsWith("System.", StringComparison.Ordinal);
	}

	/// <summary>
	/// Adds every System-rooted namespace from the given sequence to the target set.
	/// </summary>
	private static void AddSystemNamespaces(HashSet<string> target, IEnumerable<string> namespaces)
	{
		foreach (var namespaceName in namespaces)
		{
			AddSystemNamespace(target, namespaceName);
		}
	}

	/// <summary>
	/// Adds the namespace to the target set only when it is System-rooted, ignoring third-party
	/// namespaces that merely share a prefix.
	/// </summary>
	private static void AddSystemNamespace(HashSet<string> target, string namespaceName)
	{
		if (IsSystemRooted(namespaceName))
		{
			target.Add(namespaceName);
		}
	}

	/// <summary>
	/// Enumerates every dotted prefix of fully-qualified <c>System</c> references on one source line.
	/// </summary>
	private static IEnumerable<string> ExtractQualifiedSystemPrefixes(string line)
	{
		var searchIndex = line.IndexOf("System.", StringComparison.Ordinal);

		while (searchIndex >= 0)
		{
			// Do not treat the tail of an identifier such as MySystem.Math as a rooted System path.
			if (searchIndex > 0)
			{
				var previous = line[searchIndex - 1];
				if (IsIdentifierCharacter(previous))
				{
					searchIndex = line.IndexOf(
						"System.",
						searchIndex + "System.".Length,
						StringComparison.Ordinal);

					continue;
				}
			}

			var end = searchIndex + "System".Length;

			while (end < line.Length && IsIdentifierCharacter(line[end]))
			{
				end++;
			}

			var qualifiedName = line[searchIndex..end].TrimEnd('.');
			var parts = qualifiedName.Split('.', StringSplitOptions.RemoveEmptyEntries);

			for (var length = 1; length <= parts.Length; length++)
			{
				yield return string.Join('.', parts.Take(length));
			}

			searchIndex = line.IndexOf("System.", end, StringComparison.Ordinal);
		}
	}

	/// <summary>
	/// Checks whether a character can continue an identifier or dotted namespace path scanned by
	/// the source-level reference extractor.
	/// </summary>
	private static bool IsIdentifierCharacter(char character)
	{
		if (char.IsLetterOrDigit(character))
			return true;

		return character is '_' or '.';
	}
}
