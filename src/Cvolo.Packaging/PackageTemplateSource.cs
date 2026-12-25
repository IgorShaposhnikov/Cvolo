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
	public static IReadOnlyList<CompilationUnitSyntax> Read(CvlArchive archive, string packageId, string version)
	{
		ArgumentNullException.ThrowIfNull(archive);
		var metadata = PackageMetadata.Read(archive);
		if (!string.Equals(metadata.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
			|| !string.Equals(metadata.Version, version, StringComparison.Ordinal))
		{
			throw new PackageException(
				PackageDiagnosticIds.PackageIdMismatch,
				$"Package archive identity '{metadata.PackageId}@{metadata.Version}' does not match requested template closure '{packageId}@{version}'.");
		}

		PackageBackendCompatibility.Validate(archive, packageId, version,
			$"Rebuild package '{packageId}@{version}' with the current compiler.");
		_ = PackageApiMetadata.Read(archive);
		var parsedUnits = ParseAll(archive, packageId, version);
		if (parsedUnits.Count == 0)
			return [];

		var contractNames = CollectPublicContractNames(parsedUnits.Select(item => item.Unit));
		var hasSourceBackedDeclarations = parsedUnits
			.SelectMany(item => GetMembers(item.Unit))
			.Any(member => IsSourceBackedPublicDeclaration(member, contractNames));
		var templates = new List<CompilationUnitSyntax>();
		foreach (var (unit, context) in parsedUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = GetMembers(unit);
			var sourceBackedMembers = members.Where(member => IsSourceBackedPublicDeclaration(member, contractNames)).ToArray();
			if (hasSourceBackedDeclarations)
			{
				var helpers = members.Where(IsProducerPrivateHelper);
				sourceBackedMembers = sourceBackedMembers.Concat(helpers).Distinct().ToArray();
			}
			if (sourceBackedMembers.Length == 0)
				continue;

			NamespaceDeclarationSyntax? templateNamespace = null;
			IReadOnlyList<SyntaxNode> topLevelMembers = sourceBackedMembers;
			if (ns is not null)
			{
				templateNamespace = new NamespaceDeclarationSyntax(ns.Span, ns.Name, ns.Usings, sourceBackedMembers);
				topLevelMembers = [];
			}


			templates.Add(new CompilationUnitSyntax(unit.Span, context, unit.Usings, templateNamespace, topLevelMembers));
		}

		return templates;
	}

	private static IReadOnlyList<SyntaxNode> GetMembers(CompilationUnitSyntax unit) =>
		unit.NamespaceDeclaration is null ? unit.Members : unit.NamespaceDeclaration.Members;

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
				var detail = string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics.Select(d => d.Message));
				throw new PackageException(
					PackageDiagnosticIds.InvalidSourceBundle,
					$"Package '{packageId}@{version}' contains invalid Sector 5 source.",
					detail);
			}

			parsedUnits.Add((unit, context));
		}

		return parsedUnits;
	}

	internal static HashSet<string> CollectPublicContractNames(IEnumerable<CompilationUnitSyntax> units)
	{
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var unit in units)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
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
				if (!string.IsNullOrWhiteSpace(ns?.Name))
					names.Add($"{ns!.Name}.{name}");
			}
		}

		// An alias to a public contract must be recognized as a contract reference too; the
		// alias is erased during binding, so consumers see the closed contract identity.
		foreach (var unit in units)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var member in members)
			{
				if (member is TypeAliasDeclarationSyntax alias && alias.GenericParameters.Count == 0 && ReferencesContract(alias.Type, names))
					names.Add(alias.Name);
			}
		}

		return names;
	}

	internal static bool IsSourceBackedPublicDeclaration(SyntaxNode node, IReadOnlySet<string> contractNames) => node switch
	{
		FunctionDeclarationSyntax function => function.Visibility == Visibility.Public
			&& (function.GenericParameters.Count > 0 || function.Parameters.Any(parameter => ReferencesContract(parameter.Type, contractNames))),
		StructDeclarationSyntax type => type.Visibility == Visibility.Public && type.GenericParameters.Count > 0,
		UnionDeclarationSyntax type => type.Visibility == Visibility.Public && type.GenericParameters.Count > 0,
		DelegateDeclarationSyntax type => type.Visibility == Visibility.Public && type.GenericParameters.Count > 0,
		InterfaceDeclarationSyntax type => type.Visibility == Visibility.Public,
		ProtocolDeclarationSyntax type => type.Visibility == Visibility.Public,
		ExtensionDeclarationSyntax extension => extension.Visibility == Visibility.Public,
		_ => false
	};

	/// <summary>
	/// Definition-scope dependencies needed by source-backed templates. API rehydration skips
	/// generic aggregate declarations when Sector 5 supplies templates, so non-public generic
	/// aggregates must also retain their source declaration and visibility. Non-generic
	/// structs/unions remain in API metadata to avoid duplicate definitions. Contracts and
	/// aliases have no independent ABI declaration and must retain their defining source.
	/// </summary>
	internal static bool IsProducerPrivateHelper(SyntaxNode node) => node switch
	{
		FunctionDeclarationSyntax function => function.Visibility != Visibility.Public,
		StructDeclarationSyntax type => type.Visibility != Visibility.Public && type.GenericParameters.Count > 0,
		UnionDeclarationSyntax type => type.Visibility != Visibility.Public && type.GenericParameters.Count > 0,
		InterfaceDeclarationSyntax type => type.Visibility != Visibility.Public,
		ProtocolDeclarationSyntax type => type.Visibility != Visibility.Public,
		ExtensionDeclarationSyntax extension => extension.Visibility != Visibility.Public,
		EnumDeclarationSyntax enumeration => enumeration.Visibility != Visibility.Public,
		DelegateDeclarationSyntax @delegate => @delegate.Visibility != Visibility.Public,
		DelegateBlockDeclarationSyntax block => block.Delegates.Any(@delegate => @delegate.Visibility != Visibility.Public),
		TypeAliasDeclarationSyntax => true,
		_ => false
	};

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
				index++;

			var qualified = new System.Text.StringBuilder(typeText[start..index]);
			while (index < typeText.Length)
			{
				var probe = index;
				while (probe < typeText.Length && char.IsWhiteSpace(typeText[probe]))
					probe++;
				if (probe >= typeText.Length || typeText[probe] != '.')
					break;

				probe++;
				while (probe < typeText.Length && char.IsWhiteSpace(typeText[probe]))
					probe++;
				if (probe >= typeText.Length || !IsTypeIdentifierStart(typeText[probe]))
					break;

				var segmentStart = probe;
				probe++;
				while (probe < typeText.Length && IsTypeIdentifierPart(typeText[probe]))
					probe++;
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

	private static bool IsTypeIdentifierStart(char value)
		=> char.IsLetter(value) || value == '_';

	private static bool IsTypeIdentifierPart(char value)
		=> char.IsLetterOrDigit(value) || value == '_';
}
