using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Antlr;

/// <summary>
/// Selects the standard-library tier that owns an SDK source module.
/// </summary>
internal enum SdkTier
{
	/// <summary>
	/// Always-available base library modules with the global namespace.
	/// </summary>
	Base,

	/// <summary>
	/// System library modules selected only when referenced.
	/// </summary>
	System
}

/// <summary>
/// Captures a mismatch between an SDK file's directory namespace and its declaration.
/// </summary>
/// <param name="FilePath">Path of the offending SDK source file.</param>
/// <param name="ExpectedNamespace">Namespace implied by the module directory.</param>
/// <param name="ActualNamespace">Namespace declared by the source file.</param>
public sealed record SdkNamespaceMismatch(string FilePath, string ExpectedNamespace, string ActualNamespace);

/// <summary>
/// Result of resolving the SDK source closure for a project.
/// </summary>
/// <param name="Sources">All selected SDK source files in deterministic order.</param>
/// <param name="BaseSources">Selected base-tier source files.</param>
/// <param name="SystemSources">Selected system-tier source files.</param>
/// <param name="RequiredSystemNamespaces">System namespaces required by the project dependency closure.</param>
/// <param name="NamespaceMismatches">Namespace mismatches discovered while inspecting SDK files.</param>
internal sealed record SdkResolution(
	IReadOnlyList<string> Sources,
	IReadOnlyList<string> BaseSources,
	IReadOnlyList<string> SystemSources,
	IReadOnlyList<string> RequiredSystemNamespaces,
	IReadOnlyList<SdkNamespaceMismatch> NamespaceMismatches);

/// <summary>
/// Resolves the transitive SDK source closure from project sources and library roots.
/// </summary>
internal static class SdkLibraryResolver
{
	/// <summary>
	/// Mutable catalog entry describing one discovered SDK source file.
	/// </summary>
	private sealed class Entry
	{
		/// <summary>
		/// Full path of the source file.
		/// </summary>
		public string FilePath = "";

		/// <summary>
		/// Library-relative path normalized with forward slashes.
		/// </summary>
		public string RelativePath = "";

		/// <summary>
		/// Tier classified from the module directory.
		/// </summary>
		public SdkTier Tier;

		/// <summary>
		/// Namespace declared by the parsed compilation unit.
		/// </summary>
		public string NamespaceName = "";

		/// <summary>
		/// Parsed unit when parsing succeeds.
		/// </summary>
		public CompilationUnitSyntax? Unit;

		/// <summary>
		/// Ordinary imported namespaces declared by the unit.
		/// </summary>
		public List<string> Usings = [];

		/// <summary>
		/// Namespaces re-exported by the unit.
		/// </summary>
		public List<string> ReExports = [];

		/// <summary>
		/// Alias mappings declared by the unit.
		/// </summary>
		public Dictionary<string, string> Aliases = new(StringComparer.Ordinal);
	}

	/// <summary>
	/// Resolves base modules plus the reachable system-module dependency closure.
	/// </summary>
	/// <param name="libraryRoot">Root directory containing SDK modules.</param>
	/// <param name="projectSources">Project source paths that may reference SDK namespaces.</param>
	/// <param name="includeSystem">Whether reachable system modules should be included.</param>
	/// <param name="sourceOverrides">Optional in-memory source overrides keyed by path.</param>
	/// <param name="extraSystemNamespaces">Additional system namespaces required by the caller.</param>
	/// <returns>
	/// The resolved SDK source set and namespace validation data.
	/// </returns>
	public static SdkResolution Resolve(
		string libraryRoot,
		IReadOnlyList<string> projectSources,
		bool includeSystem,
		IReadOnlyDictionary<string, string>? sourceOverrides = null,
		IReadOnlyList<string>? extraSystemNamespaces = null)
	{
		var files = Directory.GetFiles(libraryRoot, "*.cvl", SearchOption.AllDirectories)
			.Concat(Directory.GetFiles(libraryRoot, "*.cv", SearchOption.AllDirectories))
			.ToList();

		var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		var entries = new List<Entry>(files.Count);
		var byPath = new Dictionary<string, Entry>(pathComparer);
		var mismatches = new List<SdkNamespaceMismatch>();

		foreach (var path in files)
		{
			if (!TryClassifyTier(libraryRoot, path, out var tier, out var expectedNamespace))
			{
				continue;
			}

			var entry = new Entry
			{
				FilePath = path,
				RelativePath = NormalizeRelative(libraryRoot, path),
				Tier = tier,
				Unit = ParseUnit(path, sourceOverrides)
			};

			if (entry.Unit is not null)
			{
				entry.NamespaceName = entry.Unit.NamespaceDeclaration?.Name ?? "";

				if (!string.Equals(entry.NamespaceName, expectedNamespace, StringComparison.Ordinal))
				{
					mismatches.Add(new SdkNamespaceMismatch(path, expectedNamespace, entry.NamespaceName));
				}

				CollectUsings(entry);
			}

			entries.Add(entry);
			byPath[path] = entry;
		}

		var catalog = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);

		foreach (var entry in entries)
		{
			if (entry.Tier != SdkTier.System || entry.NamespaceName.Length == 0)
			{
				continue;
			}

			if (!catalog.TryGetValue(entry.NamespaceName, out var list))
			{
				list = [];
				catalog[entry.NamespaceName] = list;
			}

			list.Add(entry);
		}

		var catalogNamespaces = new HashSet<string>(catalog.Keys, StringComparer.Ordinal);
		var required = new HashSet<string>(StringComparer.Ordinal);

		// <summary>
		// Records a namespace as required when it belongs to the system tier.
		// </summary>
		void Require(string namespaceName)
		{
			if (IsSystemRooted(namespaceName))
			{
				required.Add(namespaceName);
			}
		}

		var selected = new List<Entry>();
		var selectedPaths = new HashSet<string>(pathComparer);
		var processed = new HashSet<string>(StringComparer.Ordinal);
		var pending = new Queue<string>();

		// <summary>
		// Enqueues an unprocessed namespace for later catalog expansion.
		// </summary>
		void Enqueue(string namespaceName)
		{
			if (namespaceName.Length > 0 && processed.Add(namespaceName))
			{
				pending.Enqueue(namespaceName);
			}
		}

		// <summary>
		// Adds one selected module and enqueues the namespaces it references.
		// </summary>
		void Select(Entry entry)
		{
			if (!selectedPaths.Add(entry.FilePath))
			{
				return;
			}

			selected.Add(entry);

			foreach (var usingName in entry.Usings)
			{
				Require(usingName);
				Enqueue(usingName);
			}

			foreach (var reExport in entry.ReExports)
			{
				Require(reExport);
				Enqueue(reExport);
			}

			foreach (var aliasTarget in entry.Aliases.Values)
			{
				Require(aliasTarget);
				Enqueue(aliasTarget);
			}

			// Only selected modules contribute references to the transitive
			// closure. Namespace discovery and mismatch diagnostics still
			// inspect every SDK file before selection.
			if (entry.Unit is not null)
			{
				foreach (var referenced in ReferencedCandidates(entry.Unit, entry.Usings, entry.Aliases, catalogNamespaces))
				{
					Require(referenced);
					Enqueue(referenced);
				}
			}
		}

		foreach (var entry in entries)
		{
			if (entry.Tier == SdkTier.Base)
			{
				Select(entry);
			}
		}

		foreach (var source in projectSources)
		{
			var fullPath = Path.GetFullPath(source);
			if (byPath.ContainsKey(fullPath))
			{
				continue;
			}

			var unit = ParseUnit(fullPath, sourceOverrides);
			if (unit is null)
			{
				continue;
			}

			var active = ActiveUsings(unit);
			var aliases = ActiveAliases(unit);

			foreach (var usingName in active)
			{
				Require(usingName);
				Enqueue(usingName);
			}

			foreach (var aliasTarget in aliases.Values)
			{
				Require(aliasTarget);
				Enqueue(aliasTarget);
			}

			foreach (var referenced in ReferencedCandidates(unit, active, aliases, catalogNamespaces))
			{
				Require(referenced);
				Enqueue(referenced);
			}
		}

		if (extraSystemNamespaces is not null)
		{
			foreach (var namespaceName in extraSystemNamespaces)
			{
				Require(namespaceName);
				Enqueue(namespaceName);
			}
		}

		if (includeSystem)
		{
			while (pending.Count > 0)
			{
				var namespaceName = pending.Dequeue();
				if (!catalog.TryGetValue(namespaceName, out var matches))
				{
					continue;
				}

				foreach (var entry in matches)
				{
					Select(entry);
				}
			}
		}

		selected.Sort((left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
		var sources = selected.Select(entry => entry.FilePath).ToList();
		var baseSources = selected
			.Where(entry => entry.Tier == SdkTier.Base)
			.Select(entry => entry.FilePath)
			.ToList();
		var systemSources = selected
			.Where(entry => entry.Tier == SdkTier.System)
			.Select(entry => entry.FilePath)
			.ToList();

		var requiredList = required.ToList();
		requiredList.Sort(StringComparer.Ordinal);

		return new SdkResolution(sources, baseSources, systemSources, requiredList, mismatches);
	}

	/// <summary>
	/// Classifies an SDK source file into a tier and expected namespace from its directory.
	/// </summary>
	/// <param name="libraryRoot">Root directory containing SDK modules.</param>
	/// <param name="filePath">SDK source file being classified.</param>
	/// <param name="tier">Receives the classified SDK tier.</param>
	/// <param name="expectedNamespace">Receives the namespace implied by the module directory.</param>
	/// <returns>
	/// True when the file belongs to a recognized SDK module.
	/// </returns>
	private static bool TryClassifyTier(string libraryRoot, string filePath, out SdkTier tier, out string expectedNamespace)
	{
		// The module directory (the file's directory relative to the library root) names the
		// namespace; the file name itself never contributes. The first directory segment
		// selects the tier so nested directories (System/Math/Int.cvl) and dotted module
		// directories (System.Memory/Heap.cvl) classify identically and deterministically.
		// No tier is inferred from a file name and no module is skipped for being nested.
		var relative = Path.GetRelativePath(libraryRoot, filePath).Replace('\\', '/');
		var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length < 2)
		{
			// A file directly in the library root belongs to no module.
			tier = SdkTier.System;
			expectedNamespace = "";

			return false;
		}

		var directorySegments = segments[..^1];
		var first = directorySegments[0];

		if (first == "Base" || first.StartsWith("Base.", StringComparison.Ordinal))
		{
			// Base is the always-available tier and carries the global namespace.
			tier = SdkTier.Base;
			expectedNamespace = "";

			return true;
		}

		if (first == "System" || first.StartsWith("System.", StringComparison.Ordinal))
		{
			tier = SdkTier.System;
			expectedNamespace = string.Join('.', directorySegments);

			return true;
		}

		tier = SdkTier.System;
		expectedNamespace = "";

		return false;
	}

	/// <summary>
	/// Computes a library-relative path with forward separators.
	/// </summary>
	/// <param name="libraryRoot">Root directory containing SDK modules.</param>
	/// <param name="filePath">Source file path to normalize.</param>
	/// <returns>
	/// The normalized library-relative path.
	/// </returns>
	private static string NormalizeRelative(string libraryRoot, string filePath)
	{
		return Path.GetRelativePath(libraryRoot, filePath).Replace('\\', '/');
	}

	/// <summary>
	/// Checks whether a namespace belongs to the system tier root.
	/// </summary>
	/// <param name="namespaceName">Namespace name to classify.</param>
	/// <returns>
	/// True for the System namespace and its descendants.
	/// </returns>
	private static bool IsSystemRooted(string namespaceName)
	{
		return namespaceName.Equals("System", StringComparison.Ordinal)
			|| namespaceName.StartsWith("System.", StringComparison.Ordinal);
	}

	/// <summary>
	/// Parses one SDK or project source file using an optional in-memory override.
	/// </summary>
	/// <param name="filePath">Path of the source file.</param>
	/// <param name="sourceOverrides">Optional in-memory source overrides keyed by path.</param>
	/// <returns>
	/// The parsed compilation unit, or null when the file cannot be read.
	/// </returns>
	private static CompilationUnitSyntax? ParseUnit(string filePath, IReadOnlyDictionary<string, string>? sourceOverrides)
	{
		try
		{
			var text = sourceOverrides is not null && sourceOverrides.TryGetValue(filePath, out var overrideText)
				? overrideText
				: File.ReadAllText(filePath);
			var parser = new AntlrSyntaxParser();

			return parser.Parse(new CompilationContext(text, filePath));
		}
		catch (IOException)
		{
			return null;
		}
	}

	/// <summary>
	/// Collects imports, re-exports, and aliases from a parsed SDK module.
	/// </summary>
	/// <param name="entry">Catalog entry that receives the collected directives.</param>
	private static void CollectUsings(Entry entry)
	{
		var unit = entry.Unit!;

		foreach (var directive in unit.Usings)
		{
			// Alias targets still select SDK modules even though aliases do not import members.
			if (directive.IsAlias)
			{
				entry.Aliases[directive.AliasName!] = directive.NamespaceName;

				continue;
			}

			if (directive.IsExposed)
			{
				entry.ReExports.Add(directive.NamespaceName);
			}
			else
			{
				entry.Usings.Add(directive.NamespaceName);
			}
		}

		if (unit.NamespaceDeclaration is not null)
		{
			foreach (var directive in unit.NamespaceDeclaration.Usings)
			{
				if (directive.IsAlias)
				{
					entry.Aliases[directive.AliasName!] = directive.NamespaceName;

					continue;
				}

				if (directive.IsExposed)
				{
					entry.ReExports.Add(directive.NamespaceName);
				}
				else
				{
					entry.Usings.Add(directive.NamespaceName);
				}
			}
		}
	}

	/// <summary>
	/// Collects ordinary imported namespace names from a compilation unit.
	/// </summary>
	/// <param name="unit">Compilation unit to inspect.</param>
	/// <returns>
	/// Active imported namespaces in declaration order.
	/// </returns>
	private static List<string> ActiveUsings(CompilationUnitSyntax unit)
	{
		var active = new List<string>();

		foreach (var directive in unit.Usings)
		{
			if (!directive.IsExposed && !directive.IsAlias)
			{
				active.Add(directive.NamespaceName);
			}
		}

		if (unit.NamespaceDeclaration is not null)
		{
			foreach (var directive in unit.NamespaceDeclaration.Usings)
			{
				if (!directive.IsExposed && !directive.IsAlias)
				{
					active.Add(directive.NamespaceName);
				}
			}
		}

		return active;
	}

	/// <summary>
	/// Collects alias mappings active in a compilation unit.
	/// </summary>
	/// <param name="unit">Compilation unit to inspect.</param>
	/// <returns>
	/// Alias name to target namespace mappings.
	/// </returns>
	private static IReadOnlyDictionary<string, string> ActiveAliases(CompilationUnitSyntax unit)
	{
		var aliases = new Dictionary<string, string>(StringComparer.Ordinal);

		foreach (var directive in unit.Usings)
		{
			if (directive.IsAlias)
			{
				aliases[directive.AliasName!] = directive.NamespaceName;
			}
		}

		if (unit.NamespaceDeclaration is not null)
		{
			foreach (var directive in unit.NamespaceDeclaration.Usings)
			{
				if (directive.IsAlias)
				{
					aliases[directive.AliasName!] = directive.NamespaceName;
				}
			}
		}

		return aliases;
	}

	/// <summary>
	/// Finds catalog namespaces referenced by calls and member accesses in a unit.
	/// </summary>
	/// <param name="unit">Compilation unit to inspect.</param>
	/// <param name="activeUsings">Namespaces imported by the unit.</param>
	/// <param name="aliases">Namespace aliases active in the unit.</param>
	/// <param name="namespaces">All catalog namespaces available for resolution.</param>
	/// <returns>
	/// Referenced catalog namespaces in discovery order.
	/// </returns>
	private static IEnumerable<string> ReferencedCandidates(
		CompilationUnitSyntax unit,
		IReadOnlyList<string> activeUsings,
		IReadOnlyDictionary<string, string> aliases,
		IReadOnlyCollection<string> namespaces
	)
	{
		var results = new HashSet<string>(StringComparer.Ordinal);

		// <summary>
		// Adds a dotted reference when it or a qualified expansion is a catalog namespace.
		// </summary>
		void Add(string dotted)
		{
			if (namespaces.Contains(dotted))
			{
				results.Add(dotted);
			}

			foreach (var usingName in activeUsings)
			{
				var candidate = usingName + "." + dotted;
				if (namespaces.Contains(candidate))
				{
					results.Add(candidate);
				}
			}

			var separator = dotted.IndexOf('.');
			var root = separator < 0 ? dotted : dotted[..separator];
			if (!aliases.TryGetValue(root, out var aliasTarget))
			{
				return;
			}

			var expanded = separator < 0 ? aliasTarget : aliasTarget + dotted[separator..];
			if (namespaces.Contains(expanded))
			{
				results.Add(expanded);
			}
		}

		foreach (var node in Descendants(RewriteForReferences(unit)))
		{
			switch (node)
			{
				case CallExpressionSyntax call:
					foreach (var prefix in Prefixes(call.FunctionName))
					{
						Add(prefix);
					}

					break;
				case MemberAccessExpressionSyntax memberAccess:
					var dotted = DottedName(memberAccess.Expression);
					if (dotted is not null)
					{
						Add(dotted);
					}

					break;
			}
		}

		return results;
	}

	/// <summary>
	/// Enumerates dotted-name prefixes from shortest to full name.
	/// </summary>
	/// <param name="dotted">Dotted name to split.</param>
	/// <returns>
	/// Namespace prefixes of the dotted name.
	/// </returns>
	private static IEnumerable<string> Prefixes(string dotted)
	{
		var index = dotted.IndexOf('.', StringComparison.Ordinal);

		while (index >= 0)
		{
			yield return dotted[..index];
			index = dotted.IndexOf('.', index + 1);
		}

		yield return dotted;
	}

	/// <summary>
	/// Reconstructs a dotted name from an expression tree.
	/// </summary>
	/// <param name="expression">Expression to qualify.</param>
	/// <returns>
	/// The dotted name when the expression is identifier or member access syntax.
	/// </returns>
	private static string? DottedName(ExpressionSyntax expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => identifier.Name,
			MemberAccessExpressionSyntax memberAccess => DottedName(memberAccess.Expression) is { } left
				? left + "." + memberAccess.MemberName
				: null,
			_ => null
		};
	}

	/// <summary>
	/// Normalizes interpolated strings before scanning for references.
	/// </summary>
	/// <param name="unit">Compilation unit to normalize.</param>
	/// <returns>
	/// The normalized unit, or the original unit when normalization fails.
	/// </returns>
	private static SyntaxNode RewriteForReferences(CompilationUnitSyntax unit)
	{
		try
		{
			return new Cvolo.Syntax.Normalization.InterpolatedStringSyntaxNormalizer(new AntlrSyntaxParser()).Rewrite(unit);
		}
		catch (InvalidOperationException)
		{
			return unit;
		}
	}

	/// <summary>
	/// Enumerates all non-null descendants of a syntax node.
	/// </summary>
	/// <param name="node">Root node whose children are traversed.</param>
	/// <returns>
	/// Descendant syntax nodes in depth-first order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		foreach (var child in node.GetChildren())
		{
			// Incomplete editor buffers may have missing syntax children.
			if (child is null)
			{
				continue;
			}

			yield return child;

			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
