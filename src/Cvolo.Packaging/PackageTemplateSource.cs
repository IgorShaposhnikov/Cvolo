using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Packages;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Packaging;

/// <summary>
/// Rehydrates source-backed generic templates from Sector 5. Generic bodies cannot be represented
/// by Sector 1 ABI metadata: they must be monomorphized in the consuming compilation after concrete
/// type arguments are known. Parsed source is conservatively lowered in the consumer and is never
/// accepted as a prebuilt MIR proof or producer semantic authority.
/// </summary>
public static class PackageTemplateSource
{
	/// <summary>
	/// Reads source-backed templates only after the archive's current schema,
	/// verified publication mode, backend compatibility, and API/layout
	/// contract have been validated. The exact archive fingerprint is retained
	/// in each template origin so consumers cannot confuse producer closures.
	/// </summary>
	/// <param name="archive">
	/// The verified package archive to read templates from.
	/// </param>
	/// <param name="packageId">
	/// The expected package identifier.
	/// </param>
	/// <param name="version">
	/// The expected package version.
	/// </param>
	/// <returns>
	/// The source-backed template compilation units.
	/// </returns>
	public static IReadOnlyList<CompilationUnitSyntax> Read(CvlArchive archive, string packageId, string version)
	{
		ArgumentNullException.ThrowIfNull(archive);
		var metadata = PackageMetadata.Read(archive);
		if (HasMismatchedIdentity(metadata, packageId, version))
		{
			var message = $"Package archive identity '{metadata.PackageId}@{metadata.Version}' does not match requested template closure '{packageId}@{version}'.";

			throw new PackageException(PackageDiagnosticIds.PackageIdMismatch, message);
		}

		var rebuildMessage = $"Rebuild package '{packageId}@{version}' with the current compiler.";
		PackageBackendCompatibility.Validate(archive, packageId, version, rebuildMessage);
		_ = PackageApiMetadata.Read(archive);
		var parsedUnits = ParseAll(archive, packageId, version);
		if (parsedUnits.Count == 0)
			return [];

		var contractNames = CollectPublicContractNames(parsedUnits.Select(parsedUnit => parsedUnit.Unit));
		var hasSourceBackedDeclarations = parsedUnits
			.SelectMany(parsedUnit => GetMembers(parsedUnit.Unit))
			.Any(member => IsSourceBackedPublicDeclaration(member, contractNames));
		var templates = new List<CompilationUnitSyntax>();

		foreach (var (unit, context) in parsedUnits)
		{
			var namespaceDeclaration = unit.NamespaceDeclaration;
			var members = GetMembers(unit);
			var sourceBackedMembers = members
				.Where(member => IsSourceBackedPublicDeclaration(member, contractNames))
				.ToArray();

			if (hasSourceBackedDeclarations)
			{
				var helpers = members.Where(IsProducerPrivateHelper);
				sourceBackedMembers = sourceBackedMembers
					.Concat(helpers)
					.Distinct()
					.ToArray();
			}

			if (sourceBackedMembers.Length == 0)
				continue;

			NamespaceDeclarationSyntax? templateNamespace = null;
			IReadOnlyList<SyntaxNode> topLevelMembers = sourceBackedMembers;

			if (namespaceDeclaration is not null)
			{
				templateNamespace = new NamespaceDeclarationSyntax(
					namespaceDeclaration.Span,
					namespaceDeclaration.Name,
					namespaceDeclaration.Usings,
					sourceBackedMembers);
				topLevelMembers = [];
			}

			templates.Add(new CompilationUnitSyntax(unit.Span, context, unit.Usings, templateNamespace, topLevelMembers));
		}

		return templates;
	}

	/// <summary>
	/// Checks whether the archive metadata identifies the requested package closure.
	/// </summary>
	/// <param name="metadata">
	/// The metadata read from the archive.
	/// </param>
	/// <param name="packageId">
	/// The expected package identifier.
	/// </param>
	/// <param name="version">
	/// The expected package version.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when either identity field mismatches; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasMismatchedIdentity(PackageMetadata metadata, string packageId, string version)
	{
		if (!string.Equals(metadata.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
			return true;

		return !string.Equals(metadata.Version, version, StringComparison.Ordinal);
	}

	/// <summary>
	/// Returns the top-level members declared either directly on the unit or inside its namespace declaration.
	/// </summary>
	/// <param name="unit">
	/// The compilation unit to inspect.
	/// </param>
	/// <returns>
	/// The top-level member list for the unit.
	/// </returns>
	private static IReadOnlyList<SyntaxNode> GetMembers(CompilationUnitSyntax unit)
	{
		if (unit.NamespaceDeclaration is null)
			return unit.Members;

		return unit.NamespaceDeclaration.Members;
	}

	/// <summary>
	/// Parses all source files from the archive source bundle into compilation units with origins.
	/// </summary>
	/// <param name="archive">
	/// The verified package archive containing the source bundle.
	/// </param>
	/// <param name="packageId">
	/// The package identifier used in synthetic source file paths.
	/// </param>
	/// <param name="version">
	/// The package version used in synthetic source file paths.
	/// </param>
	/// <returns>
	/// The parsed source units and their compilation contexts.
	/// </returns>
	private static List<(CompilationUnitSyntax Unit, CompilationContext Context)> ParseAll(CvlArchive archive, string packageId, string version)
	{
		ArgumentNullException.ThrowIfNull(archive);
		var sourceBuffer = archive.ReadSourceBuffer();
		if (string.IsNullOrEmpty(sourceBuffer))
			return [];

		var artifactFingerprint = Convert.ToHexStringLower(archive.MerkleRootHash);
		var parsedUnits = new List<(CompilationUnitSyntax Unit, CompilationContext Context)>();

		foreach (var sourceFile in PackageSourceBundle.Parse(sourceBuffer))
		{
			var filePath = $"<package-source:{packageId}@{version}@{artifactFingerprint}:{sourceFile.RelativePath}>";
			var context = new CompilationContext(sourceFile.Source, filePath);
			var parser = new AntlrSyntaxParser();
			var unit = parser.Parse(context);
			if (unit is null || parser.Diagnostics.HasErrors)
			{
				var detail = string.Join(
					Environment.NewLine,
					parser.Diagnostics.Diagnostics.Select(diagnostic => diagnostic.Message));
				var message = $"Package '{packageId}@{version}' contains invalid Sector 5 source.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message, detail);
			}

			parsedUnits.Add((unit, context));
		}

		return parsedUnits;
	}

	/// <summary>
	/// Collects public interface and protocol contract names, including namespace-qualified aliases and aliases to contracts.
	/// </summary>
	/// <param name="units">
	/// The parsed source units to scan.
	/// </param>
	/// <returns>
	/// The set of contract names recognized by consumers.
	/// </returns>
	internal static HashSet<string> CollectPublicContractNames(IEnumerable<CompilationUnitSyntax> units)
	{
		var names = new HashSet<string>(StringComparer.Ordinal);

		foreach (var unit in units)
		{
			var namespaceDeclaration = unit.NamespaceDeclaration;
			var members = namespaceDeclaration is null ? unit.Members : namespaceDeclaration.Members;

			foreach (var member in members)
			{
				string? name = member switch
				{
					InterfaceDeclarationSyntax type when type.Visibility == Visibility.Public => type.Name,
					ProtocolDeclarationSyntax type when type.Visibility == Visibility.Public => type.Name,
					_ => null
				};
				if (name is null)
					continue;

				names.Add(name);

				if (!string.IsNullOrWhiteSpace(namespaceDeclaration?.Name))
				{
					names.Add($"{namespaceDeclaration!.Name}.{name}");
				}
			}
		}

		// An alias to a public contract must be recognized as a contract reference too; the
		// alias is erased during binding, so consumers see the closed contract identity.
		foreach (var unit in units)
		{
			var namespaceDeclaration = unit.NamespaceDeclaration;
			var members = namespaceDeclaration is null ? unit.Members : namespaceDeclaration.Members;

			foreach (var member in members)
			{
				if (member is not TypeAliasDeclarationSyntax alias)
					continue;

				if (alias.GenericParameters.Count != 0)
					continue;

				if (!ReferencesContract(alias.Type, names))
					continue;

				names.Add(alias.Name);
			}
		}

		return names;
	}

	/// <summary>
	/// Checks whether a declaration must remain in source because it is a public template entry point or a contract reference.
	/// </summary>
	/// <param name="node">
	/// The declaration to classify.
	/// </param>
	/// <param name="contractNames">
	/// The public contract names referenced by template declarations.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the declaration is source-backed; otherwise <see langword="false"/>.
	/// </returns>
	internal static bool IsSourceBackedPublicDeclaration(SyntaxNode node, IReadOnlySet<string> contractNames)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax function:
				return IsPublicSourceBackedFunction(function, contractNames);
			case StructDeclarationSyntax structType:
				return structType.Visibility == Visibility.Public && structType.GenericParameters.Count > 0;
			case UnionDeclarationSyntax unionType:
				return unionType.Visibility == Visibility.Public && unionType.GenericParameters.Count > 0;
			case DelegateDeclarationSyntax delegateType:
				return delegateType.Visibility == Visibility.Public && delegateType.GenericParameters.Count > 0;
			case InterfaceDeclarationSyntax interfaceType:
				return interfaceType.Visibility == Visibility.Public;
			case ProtocolDeclarationSyntax protocolType:
				return protocolType.Visibility == Visibility.Public;
			case ExtensionDeclarationSyntax extension:
				return extension.Visibility == Visibility.Public;
			default:
				return false;
		}
	}

	/// <summary>
	/// Checks whether a public function is a generic template or mentions a public contract in its parameters.
	/// </summary>
	/// <param name="function">
	/// The function declaration to classify.
	/// </param>
	/// <param name="contractNames">
	/// The public contract names referenced by template declarations.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the function is a source-backed template entry point; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsPublicSourceBackedFunction(FunctionDeclarationSyntax function, IReadOnlySet<string> contractNames)
	{
		if (function.Visibility != Visibility.Public)
			return false;

		if (function.GenericParameters.Count > 0)
			return true;

		return function.Parameters.Any(parameter => ReferencesContract(parameter.Type, contractNames));
	}

	/// <summary>
	/// Definition-scope dependencies needed by source-backed templates. API rehydration skips
	/// generic aggregate declarations when Sector 5 supplies templates, so non-public generic
	/// aggregates must also retain their source declaration and visibility. Non-generic
	/// structs/unions remain in API metadata to avoid duplicate definitions. Contracts and
	/// aliases have no independent ABI declaration and must retain their defining source.
	/// </summary>
	/// <param name="node">
	/// The declaration to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the declaration must be retained as a producer-private helper; otherwise <see langword="false"/>.
	/// </returns>
	internal static bool IsProducerPrivateHelper(SyntaxNode node)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax function:
				return function.Visibility != Visibility.Public;
			case StructDeclarationSyntax structType:
				return structType.Visibility != Visibility.Public && structType.GenericParameters.Count > 0;
			case UnionDeclarationSyntax unionType:
				return unionType.Visibility != Visibility.Public && unionType.GenericParameters.Count > 0;
			case InterfaceDeclarationSyntax interfaceType:
				return interfaceType.Visibility != Visibility.Public;
			case ProtocolDeclarationSyntax protocolType:
				return protocolType.Visibility != Visibility.Public;
			case ExtensionDeclarationSyntax extension:
				return extension.Visibility != Visibility.Public;
			case EnumDeclarationSyntax enumeration:
				return enumeration.Visibility != Visibility.Public;
			case DelegateDeclarationSyntax delegateType:
				return delegateType.Visibility != Visibility.Public;
			case DelegateBlockDeclarationSyntax block:
				return block.Delegates.Any(nestedDelegate => nestedDelegate.Visibility != Visibility.Public);
			case TypeAliasDeclarationSyntax:
				return true;
			default:
				return false;
		}
	}

	/// <summary>
	/// Checks whether a type spelling references any named public contract, including nested generic arguments and qualified names.
	/// </summary>
	/// <param name="typeText">
	/// The type spelling to scan.
	/// </param>
	/// <param name="contractNames">
	/// The public contract names accepted as references.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type spelling references a contract; otherwise <see langword="false"/>.
	/// </returns>
	internal static bool ReferencesContract(string typeText, IReadOnlySet<string> contractNames)
	{
		if (string.IsNullOrWhiteSpace(typeText) || contractNames.Count == 0)
			return false;

		// Scan the type spelling as identifier/qualified-name tokens, including nested generic
		// arguments and pointer/slice/array wrappers, instead of truncating at the first generic
		// argument or stripping only one outer qualifier.
		var index = 0;

		while (index < typeText.Length)
		{
			if (!IsTypeIdentifierStart(typeText[index]))
			{
				index++;

				continue;
			}

			var start = index;
			index++;

			while (index < typeText.Length && IsTypeIdentifierPart(typeText[index]))
			{
				index++;
			}

			var qualified = new System.Text.StringBuilder(typeText[start..index]);

			while (index < typeText.Length)
			{
				var probe = index;

				while (probe < typeText.Length && char.IsWhiteSpace(typeText[probe]))
				{
					probe++;
				}

				if (probe >= typeText.Length || typeText[probe] != '.')
					break;

				probe++;

				while (probe < typeText.Length && char.IsWhiteSpace(typeText[probe]))
				{
					probe++;
				}

				if (probe >= typeText.Length || !IsTypeIdentifierStart(typeText[probe]))
					break;

				var segmentStart = probe;
				probe++;

				while (probe < typeText.Length && IsTypeIdentifierPart(typeText[probe]))
				{
					probe++;
				}

				qualified.Append('.').Append(typeText.AsSpan(segmentStart, probe - segmentStart));
				index = probe;
			}

			var candidate = qualified.ToString();
			var simpleStart = candidate.LastIndexOf('.');
			var simple = simpleStart >= 0 ? candidate[(simpleStart + 1)..] : candidate;
			if (contractNames.Contains(candidate) || contractNames.Contains(simple))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a character can start a type identifier segment.
	/// </summary>
	/// <param name="value">
	/// The character to test.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is a letter or underscore; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsTypeIdentifierStart(char value)
	{
		return char.IsLetter(value) || value == '_';
	}

	/// <summary>
	/// Checks whether a character can continue a type identifier segment.
	/// </summary>
	/// <param name="value">
	/// The character to test.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the character is a letter, digit, or underscore; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsTypeIdentifierPart(char value)
	{
		return char.IsLetterOrDigit(value) || value == '_';
	}
}
