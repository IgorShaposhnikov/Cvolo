using System.Text.Json;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;

namespace Cvolo.Packaging;

/// <summary>
/// Language-level public API carried in Sector 1 layout metadata. This is compiler metadata,
/// not a C ABI surface: package consumers bind ordinary Cvolo declarations against these
/// synthetic units while Sector 3 supplies executable implementations and data definitions.
/// </summary>
public sealed class PackageApiMetadata
{
	public const string FormatId = "cvolo.package-api.v2";
	private const string LegacyFormatId = "cvolo.package-api.v1";

	public string Format { get; init; } = FormatId;
	public IReadOnlyList<PackageApiUnit> Units { get; init; } = [];
	public IReadOnlyList<NativeLibraryInfo> NativeLibraries { get; init; } = [];

	/// <summary>
	/// Independent revision of the physical struct layout rules used to produce this metadata.
	/// Null means the archive predates layout metadata and must not be consumed as precompiled
	/// code; source-only templates are rebuilt with the current compiler instead.
	/// </summary>
	public int? LayoutRevision { get; init; }

	/// <summary>
	/// Target triple the persisted layouts were computed for.
	/// </summary>
	public string? LayoutTarget { get; init; }

	/// <summary>
	/// Native pointer width the persisted layouts were computed for.
	/// </summary>
	public int? LayoutPointerBytes { get; init; }

	/// <summary>
	/// Producer-authored physical layouts for the non-generic API structs.
	/// </summary>
	public IReadOnlyList<PackageStructLayout> StructLayouts { get; init; } = [];

	public static PackageApiMetadata FromCompilationUnits(
		IEnumerable<CompilationUnitSyntax> units,
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultability = null,
		IReadOnlyDictionary<string, StructLayoutPlan>? structLayouts = null,
		string? layoutTarget = null,
		int? layoutPointerBytes = null)
	{
		var compilationUnits = units.ToArray();
		var sourceBackedContractNames = PackageTemplateSource.CollectPublicContractNames(compilationUnits);
		var apiUnits = new List<PackageApiUnit>();
		foreach (var unit in compilationUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			string Qualified(string name) => string.IsNullOrEmpty(ns?.Name) ? name : $"{ns!.Name}.{name}";
			PackageApiDefaultability? Cert(string name) =>
				defaultability is not null && defaultability.TryGetValue(Qualified(name), out var c) ? c : null;
			var functions = members
				.OfType<FunctionDeclarationSyntax>()
				.Where(function => function.Visibility == Visibility.Public
					&& !function.Parameters.Any(parameter => PackageTemplateSource.ReferencesContract(parameter.Type, sourceBackedContractNames)))
				.Select(function => new PackageApiFunction
				{
					Name = function.Name,
					ReturnType = function.ReturnType,
					GenericParameters = function.GenericParameters.ToArray(),
					Parameters = function.Parameters
						.Select(parameter => new PackageApiParameter(parameter.Type, parameter.Name))
						.ToArray(),
					Modifier = function.Modifier,
					IsAssociated = function.IsAssociated,
					GenericParameterConstraints = function.GenericParameterConstraints,
					GenericParameterDefaults = function.GenericParameterDefaults
				})
				.ToArray();

			var structs = members
				.OfType<StructDeclarationSyntax>()
				.Select(type => new PackageApiStruct
				{
					Name = type.Name,
					GenericParameters = type.GenericParameters.ToArray(),
					EmbeddedType = type.EmbeddedType,
					Fields = type.Fields.Select(field => new PackageApiStructField(field.Type, field.Name, field.Visibility)).ToArray(),
					Attributes = SerializableAttributeNames(type.Attributes),
					GenericParameterConstraints = type.GenericParameterConstraints,
					GenericParameterDefaults = type.GenericParameterDefaults,
					// Generic templates have no single concrete proof; only non-generic
					// declarations carry a producer-emitted type-level certificate.
					Defaultability = type.GenericParameters.Count == 0
						? WithStructFingerprint(Cert(type.Name), type)
						: null
				})
				.ToArray();

			var unions = members
				.OfType<UnionDeclarationSyntax>()
				.Select(type => new PackageApiUnion
				{
					Name = type.Name,
					GenericParameters = type.GenericParameters.ToArray(),
					IsUnsafe = type.IsUnsafe,
					Fields = type.Fields.Select(field => new PackageApiUnionField(field.Type, field.Name, field.Visibility)).ToArray(),
					Attributes = SerializableAttributeNames(type.Attributes),
					GenericParameterConstraints = type.GenericParameterConstraints,
					GenericParameterDefaults = type.GenericParameterDefaults,
					Defaultability = type.GenericParameters.Count == 0
						? WithUnionFingerprint(Cert(type.Name), type)
						: null
				})
				.ToArray();

			var enums = members
				.OfType<EnumDeclarationSyntax>()
				.Where(type => type.Visibility == Visibility.Public)
				.Select(type => new PackageApiEnum
				{
					Name = type.Name,
					StorageType = type.StorageType,
					Attributes = SerializableAttributeNames(type.Attributes),
					Variants = type.Variants.Select(SerializeVariant).ToArray()
				})
				.ToArray();

			var globals = members
				.OfType<GlobalVariableDeclarationSyntax>()
				.Where(global => global.Visibility == Visibility.Public)
				.Select(SerializeGlobal)
				.Concat(members
					.OfType<ExternBlockSyntax>()
					.SelectMany(SerializeExternBlockGlobals))
				.ToArray();

			var delegates = members
				.OfType<DelegateDeclarationSyntax>()
				.Where(type => type.Visibility == Visibility.Public && type.GenericParameters.Count == 0)
				.Select(type => SerializeDelegate(type, inheritedConvention: null))
				.Concat(members
					.OfType<DelegateBlockDeclarationSyntax>()
					.SelectMany(block => block.Delegates
						.Where(type => type.Visibility == Visibility.Public && type.GenericParameters.Count == 0)
						.Select(type => SerializeDelegate(type, block.CallingConvention))))
				.ToArray();

			if (functions.Length == 0 && structs.Length == 0 && unions.Length == 0 && enums.Length == 0 && globals.Length == 0 && delegates.Length == 0)
				continue;

			apiUnits.Add(new PackageApiUnit
			{
				Namespace = ns?.Name,
				// Namespace aliases are local source conveniences and are never serialized: a consumer
				// re-declares its own aliases over the namespaces rehydrated from this metadata.
				FileUsings = unit.Usings.Where(u => !u.IsExposed && !u.IsAlias).Select(u => u.NamespaceName).ToArray(),
				NamespaceUsings = ns?.Usings.Where(u => !u.IsExposed && !u.IsAlias).Select(u => u.NamespaceName).ToArray() ?? [],
				Functions = functions,
				Structs = structs,
				Unions = unions,
				Enums = enums,
				Globals = globals,
				Delegates = delegates
			});
		}

		var normalizedUnits = NormalizeUnits(apiUnits);
		return new PackageApiMetadata
		{
			Units = normalizedUnits,
			NativeLibraries = CollectNativeLibraries(compilationUnits),
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			LayoutTarget = layoutTarget ?? TargetTriple.HostTriple(),
			LayoutPointerBytes = layoutPointerBytes ?? IntPtr.Size,
			StructLayouts = BuildStructLayouts(normalizedUnits, structLayouts)
		};
	}

	/// <summary>
	/// Materializes the producer's authoritative plans into portable metadata. Every non-generic
	/// API struct must have a plan: otherwise a consumer would silently recompute a different ABI
	/// for that type. Generic templates are rebuilt from source in the consumer and need no plan.
	/// </summary>
	private static IReadOnlyList<PackageStructLayout> BuildStructLayouts(
		IReadOnlyList<PackageApiUnit> units,
		IReadOnlyDictionary<string, StructLayoutPlan>? plans)
	{
		if (plans is null)
			return [];

		var result = new List<PackageStructLayout>();
		foreach (var unit in units)
		{
			string Qualified(string name) => string.IsNullOrEmpty(unit.Namespace) ? name : $"{unit.Namespace}.{name}";
			foreach (var type in unit.Structs.Where(type => type.GenericParameters.Count == 0))
			{
				var qualified = Qualified(type.Name);
				if (!plans.TryGetValue(qualified, out var plan))
				{
					throw new PackageException(
						PackageDiagnosticIds.LayoutMetadataInvalid,
						$"Producer did not compute a physical layout for '{qualified}'.",
						"Every non-generic struct persisted in package API metadata requires an authoritative layout plan.");
				}

				var identity = ComputeStructFingerprint(type.Name, type.EmbeddedType, type.Fields, type.Attributes);
				result.Add(PackageStructLayout.From(qualified, identity, plan));
			}
		}

		return result;
	}

	/// <summary>
	/// Validates and resolves every imported layout for the consumer's target. This is the single
	/// gate that turns portable producer metadata into authoritative consumer-side plans.
	/// </summary>
	public IReadOnlyDictionary<string, StructLayoutPlan> ResolveStructLayouts(string targetDisplay, int pointerBytes)
	{
		if (LayoutRevision is null)
		{
			throw new PackageException(
				PackageDiagnosticIds.MissingLayoutRevision,
				"Precompiled package metadata has no struct layout revision.",
				$"Expected layout revision {LayoutCompatibility.CurrentRevision}. Rebuild the package with the current compiler.");
		}

		if (!LayoutCompatibility.IsSupported(LayoutRevision.Value))
		{
			throw new PackageException(
				PackageDiagnosticIds.UnsupportedLayoutRevision,
				$"Struct layout revision {LayoutRevision.Value} is not supported.",
				$"This compiler supports revisions {LayoutCompatibility.MinimumRevision} through {LayoutCompatibility.MaximumRevision}. Rebuild the package.");
		}

		var structs = new Dictionary<string, PackageApiStruct>(StringComparer.Ordinal);
		foreach (var unit in Units)
		{
			string Qualified(string name) => string.IsNullOrEmpty(unit.Namespace) ? name : $"{unit.Namespace}.{name}";
			foreach (var type in unit.Structs)
			{
				structs[Qualified(type.Name)] = type;
			}
		}

		var hasNonGenericStructs = structs.Values.Any(type => type.GenericParameters.Count == 0);
		if (StructLayouts.Count == 0)
		{
			if (hasNonGenericStructs)
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutMetadataInvalid,
					"Precompiled package API structs have no physical layout metadata.",
					"Rebuild the package with the current compiler.");
			}

			return new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		}

		if (string.IsNullOrWhiteSpace(LayoutTarget) || !string.Equals(LayoutTarget, targetDisplay, StringComparison.Ordinal) || LayoutPointerBytes != pointerBytes)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutTargetMismatch,
				$"Package layouts target '{LayoutTarget}' with {LayoutPointerBytes?.ToString() ?? "unknown"}-byte pointers; consumer target is '{targetDisplay}' with {pointerBytes}-byte pointers.",
				"Rebuild the package for the consumer target.");
		}

		var result = new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		foreach (var layout in StructLayouts)
		{
			layout.ValidateSelf();
			if (!string.Equals(layout.Target, targetDisplay, StringComparison.Ordinal) || layout.PointerBytes != pointerBytes)
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutTargetMismatch,
					$"Layout for '{layout.Name}' targets '{layout.Target}' with {layout.PointerBytes}-byte pointers.",
					$"Consumer target is '{targetDisplay}' with {pointerBytes}-byte pointers.");
			}

			if (!structs.TryGetValue(layout.Name, out var type))
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutIdentityMismatch,
					$"Persisted layout '{layout.Name}' has no matching API struct.",
					"Package layout metadata and API metadata are inconsistent; rebuild the package.");
			}

			if (type.GenericParameters.Count > 0)
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutMetadataInvalid,
					$"Persisted layout '{layout.Name}' refers to a generic template.",
					"Generic structs are rebuilt from source in the consumer and cannot carry a single physical layout.");
			}

			var identity = ComputeStructFingerprint(type.Name, type.EmbeddedType, type.Fields, type.Attributes);
			if (!string.Equals(layout.CanonicalIdentity, identity, StringComparison.Ordinal))
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutIdentityMismatch,
					$"Persisted layout '{layout.Name}' does not match its canonical type shape.",
					"Package metadata was modified or produced by an incompatible compiler; rebuild the package.");
			}

			result[layout.Name] = layout.ToPlan();
		}

		foreach (var (name, type) in structs.Where(entry => entry.Value.GenericParameters.Count == 0))
		{
			if (!result.ContainsKey(name))
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutMetadataInvalid,
					$"API struct '{name}' has no physical layout metadata.",
					"Rebuild the package with the current compiler.");
			}
		}

		return result;
	}

	/// <summary>
	/// Produces the canonical shape digest that binds a producer certificate to the exact
	/// serialized type shape. Producer (syntax) and consumer (rehydrated DTO) compute the same
	/// value so a consumer can detect a certificate that no longer matches its metadata.
	/// </summary>
	public static string ComputeStructFingerprint(string name, string? embeddedType, IEnumerable<PackageApiStructField> fields, IEnumerable<string> attributes)
		=> DefaultabilityFingerprint.Struct(name, embeddedType, fields.Select(f => (f.Type, f.Name, f.Visibility.ToString())), attributes);

	public static string ComputeUnionFingerprint(string name, bool isUnsafe, IEnumerable<PackageApiUnionField> fields, IEnumerable<string> attributes)
		=> DefaultabilityFingerprint.Union(name, isUnsafe, fields.Select(f => (f.Type, f.Name, f.Visibility.ToString())), attributes);

	/// <summary>Zero-argument attribute names, matching <see cref="SerializableAttributeNames"/>.</summary>
	public static IEnumerable<string> ZeroArgumentAttributeNames(IEnumerable<AttributeSyntax> attributes)
		=> attributes.Where(attribute => attribute.Arguments.Count == 0).Select(attribute => attribute.Name);

	private static PackageApiDefaultability? WithStructFingerprint(PackageApiDefaultability? cert, StructDeclarationSyntax type)
	{
		if (cert is null)
			return null;
		var fields = type.Fields.Select(f => new PackageApiStructField(f.Type, f.Name, f.Visibility));
		return AttachFingerprint(cert, ComputeStructFingerprint(type.Name, type.EmbeddedType, fields, SerializableAttributeNames(type.Attributes)));
	}

	private static PackageApiDefaultability? WithUnionFingerprint(PackageApiDefaultability? cert, UnionDeclarationSyntax type)
	{
		if (cert is null)
			return null;
		var fields = type.Fields.Select(f => new PackageApiUnionField(f.Type, f.Name, f.Visibility));
		return AttachFingerprint(cert, ComputeUnionFingerprint(type.Name, type.IsUnsafe, fields, SerializableAttributeNames(type.Attributes)));
	}

	private static PackageApiDefaultability AttachFingerprint(PackageApiDefaultability cert, string fingerprint) => new()
	{
		State = cert.State,
		Reason = cert.Reason,
		Target = cert.Target,
		Fingerprint = fingerprint
	};

	/// <summary>
	/// Collects the producer-emitted type-level defaultability certificates, keyed by the
	/// namespace-qualified type name (matching <c>BindingContext.GetMangledName</c>).
	/// </summary>
	public IReadOnlyDictionary<string, PackageApiDefaultability> GetDefaultabilityCertificates()
	{
		var result = new Dictionary<string, PackageApiDefaultability>(StringComparer.Ordinal);
		foreach (var unit in Units)
		{
			string Qualified(string name) => string.IsNullOrEmpty(unit.Namespace) ? name : $"{unit.Namespace}.{name}";
			foreach (var type in unit.Structs)
			{
				if (type.Defaultability is { } cert)
					result[Qualified(type.Name)] = cert;
			}

			foreach (var type in unit.Unions)
			{
				if (type.Defaultability is { } cert)
					result[Qualified(type.Name)] = cert;
			}
		}

		return result;
	}

	private static IReadOnlyList<NativeLibraryInfo> CollectNativeLibraries(IEnumerable<CompilationUnitSyntax> units)
	{
		var libraries = new Dictionary<string, NativeLibraryInfo>(StringComparer.Ordinal);
		foreach (var unit in units)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var block in members.OfType<ExternBlockSyntax>())
			{
				foreach (var attr in block.Attributes.Where(IsLibraryImportAttribute))
					AddNativeLibrary(libraries, attr);
			}

			// Standalone foreign globals own their [LibraryImport] directly rather than inheriting it
			// from an extern block. Their libraries must travel with the package as well, including
			// when the global itself is internal but is used by a public wrapper in Sector 3.
			foreach (var global in members.OfType<GlobalVariableDeclarationSyntax>().Where(global => global.IsForeign))
			{
				foreach (var attr in global.Attributes.Where(IsLibraryImportAttribute))
					AddNativeLibrary(libraries, attr);
			}
		}

		return libraries.Values.ToArray();
	}

	private static bool IsLibraryImportAttribute(AttributeSyntax attribute) =>
		string.Equals(attribute.Name, "LibraryImport", StringComparison.Ordinal)
		|| string.Equals(attribute.Name, "LibraryImportAttribute", StringComparison.Ordinal);

	private static void AddNativeLibrary(IDictionary<string, NativeLibraryInfo> libraries, AttributeSyntax attr)
	{
		var libraryName = ExtractStringArgument(attr, null);
		if (string.IsNullOrWhiteSpace(libraryName))
			return;

		var winPath = ExtractStringArgument(attr, "win");
		var linuxPath = ExtractStringArgument(attr, "linux");
		var macPath = ExtractStringArgument(attr, "mac");
		if (libraries.TryGetValue(libraryName, out var existing))
		{
			// A library can be referenced by multiple declarations that contribute different
			// target-specific paths. Preserve every known path instead of letting declaration
			// order silently discard metadata required by a different consumer platform.
			winPath ??= existing.WinPath;
			linuxPath ??= existing.LinuxPath;
			macPath ??= existing.MacPath;
		}

		libraries[libraryName] = new NativeLibraryInfo(libraryName, winPath, linuxPath, macPath);
	}

	private static PackageApiDelegate SerializeDelegate(DelegateDeclarationSyntax type, string? inheritedConvention) => new()
	{
		Name = type.Name,
		ReturnType = type.ReturnType,
		Parameters = type.Parameters
			.Select(parameter => new PackageApiParameter(parameter.Type, parameter.Name))
			.ToArray(),
		IsNative = type.IsNative || inheritedConvention is not null,
		CallingConvention = type.CallingConvention ?? inheritedConvention
	};

	private static PackageApiGlobal SerializeGlobal(GlobalVariableDeclarationSyntax global)
	{
		var libraryImport = global.Attributes.FirstOrDefault(IsLibraryImportAttribute);
		var importName = global.Attributes
			.FirstOrDefault(attribute => string.Equals(attribute.Name, "ImportName", StringComparison.Ordinal)
				|| string.Equals(attribute.Name, "ImportNameAttribute", StringComparison.Ordinal));

		return new PackageApiGlobal
		{
			Name = global.Name,
			Type = global.Type,
			IsMutable = global.IsMutable,
			IsForeign = global.IsForeign,
			CallingConvention = global.CallingConvention,
			ImportName = importName is null ? null : ExtractStringArgument(importName, null),
			LibraryName = libraryImport is null ? null : ExtractStringArgument(libraryImport, null),
			WinPath = libraryImport is null ? null : ExtractStringArgument(libraryImport, "win"),
			LinuxPath = libraryImport is null ? null : ExtractStringArgument(libraryImport, "linux"),
			MacPath = libraryImport is null ? null : ExtractStringArgument(libraryImport, "mac")
		};
	}

	private static IEnumerable<PackageApiGlobal> SerializeExternBlockGlobals(ExternBlockSyntax block)
	{
		var libraryImport = block.Attributes.FirstOrDefault(IsLibraryImportAttribute);
		var libraryName = libraryImport is null ? null : ExtractStringArgument(libraryImport, null);
		var winPath = libraryImport is null ? null : ExtractStringArgument(libraryImport, "win");
		var linuxPath = libraryImport is null ? null : ExtractStringArgument(libraryImport, "linux");
		var macPath = libraryImport is null ? null : ExtractStringArgument(libraryImport, "mac");
		var convention = block.CallingConvention ?? "C";

		foreach (var global in block.Globals.Where(global => global.Visibility == Visibility.Public))
		{
			var importNameAttribute = global.Attributes.FirstOrDefault(attribute =>
				string.Equals(attribute.Name, "ImportName", StringComparison.Ordinal)
				|| string.Equals(attribute.Name, "ImportNameAttribute", StringComparison.Ordinal));

			yield return new PackageApiGlobal
			{
				Name = global.Name,
				Type = global.Type,
				IsMutable = global.IsMutable,
				IsForeign = true,
				CallingConvention = convention,
				ImportName = importNameAttribute is null ? null : ExtractStringArgument(importNameAttribute, null),
				LibraryName = libraryName,
				WinPath = winPath,
				LinuxPath = linuxPath,
				MacPath = macPath
			};
		}
	}

	private static string? ExtractStringArgument(AttributeSyntax attr, string? name)
	{
		for (var i = 0; i < attr.Arguments.Count; i++)
		{
			var argumentName = attr.ArgumentNames.Count > i ? attr.ArgumentNames[i] : null;
			if (!string.Equals(argumentName, name, StringComparison.Ordinal))
				continue;

			return attr.Arguments[i] is StringLiteralExpressionSyntax literal ? literal.Value : null;
		}

		return null;
	}

	private static IReadOnlyList<PackageApiUnit> NormalizeUnits(IReadOnlyList<PackageApiUnit> units) => units
		.GroupBy(unit => (
			unit.Namespace,
			FileUsings: string.Join("\u001f", unit.FileUsings),
			NamespaceUsings: string.Join("\u001f", unit.NamespaceUsings)))
		.Select(group => new PackageApiUnit
		{
			Namespace = group.Key.Namespace,
			FileUsings = group.First().FileUsings,
			NamespaceUsings = group.First().NamespaceUsings,
			Functions = group.SelectMany(unit => unit.Functions)
				.DistinctBy(function => (
					function.Name,
					GenericParameters: string.Join("\u001f", function.GenericParameters),
					Parameters: string.Join("\u001f", function.Parameters.Select(parameter => parameter.Type)),
					function.Modifier,
					function.IsAssociated))
				.ToArray(),
			Structs = group.SelectMany(unit => unit.Structs)
				.DistinctBy(type => type.Name)
				.ToArray(),
			Unions = group.SelectMany(unit => unit.Unions)
				.DistinctBy(type => type.Name)
				.ToArray(),
			Enums = group.SelectMany(unit => unit.Enums)
				.DistinctBy(type => type.Name)
				.ToArray(),
			Globals = group.SelectMany(unit => unit.Globals)
				.DistinctBy(global => global.Name)
				.ToArray(),
			Delegates = group.SelectMany(unit => unit.Delegates)
				.DistinctBy(type => type.Name)
				.ToArray()
		})
		.ToArray();

	public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this);

	public static PackageApiMetadata Read(Cvolo.Core.Packages.CvlArchive archive)
	{
		ArgumentNullException.ThrowIfNull(archive);
		var metadata = archive.Manifest.LayoutMetadata.Span;
		if (metadata.IsEmpty)
			return new PackageApiMetadata();

		try
		{
			var api = JsonSerializer.Deserialize<PackageApiMetadata>(metadata);
			return api is not null && (string.Equals(api.Format, FormatId, StringComparison.Ordinal)
				|| string.Equals(api.Format, LegacyFormatId, StringComparison.Ordinal))
				? api
				: new PackageApiMetadata();
		}
		catch (JsonException)
		{
			// Older packages used "{}" as the layout metadata placeholder. Treat unknown
			// metadata as having no language API rather than turning it into a container error.
			return new PackageApiMetadata();
		}
	}

	public IReadOnlyList<CompilationUnitSyntax> CreateCompilationUnits(string packageId, string version, bool skipGenericTemplates = false)
	{
		var result = new List<CompilationUnitSyntax>(Units.Count);
		for (var i = 0; i < Units.Count; i++)
		{
			var unit = Units[i];
			var span = new TextSpan(0, 0);
			var filePath = $"<package:{packageId}@{version}:{i}>";
			var context = new CompilationContext(string.Empty, filePath);
			var members = new List<SyntaxNode>();

			var availableStructs = skipGenericTemplates
				? unit.Structs.Where(type => type.GenericParameters.Count == 0)
				: unit.Structs;
			var availableUnions = skipGenericTemplates
				? unit.Unions.Where(type => type.GenericParameters.Count == 0)
				: unit.Unions;
			var availableFunctions = skipGenericTemplates
				? unit.Functions.Where(function => function.GenericParameters.Count == 0)
				: unit.Functions;

			members.AddRange(availableStructs.Select(type => (SyntaxNode)new StructDeclarationSyntax(
				span,
				type.Name,
				type.GenericParameters,
				type.Fields.Select(field => new StructFieldSyntax(span, field.Type, field.Name, field.Visibility)).ToArray(),
				type.EmbeddedType,
				CreateAttributes(type.Attributes, span),
				Visibility.Public,
				type.GenericParameterDefaults,
				type.GenericParameterConstraints)));

			members.AddRange(availableUnions.Select(type => (SyntaxNode)new UnionDeclarationSyntax(
				span,
				type.Name,
				type.GenericParameters,
				type.Fields.Select(field => new UnionFieldSyntax(span, field.Type, field.Name, field.Visibility)).ToArray(),
				CreateAttributes(type.Attributes, span),
				Visibility.Public,
				type.GenericParameterDefaults,
				isUnsafe: type.IsUnsafe,
				genericParameterConstraints: type.GenericParameterConstraints)));

			members.AddRange(unit.Enums.Select(type => (SyntaxNode)new EnumDeclarationSyntax(
				span,
				type.Name,
				type.StorageType,
				type.Variants.Select(variant => new EnumVariantDeclarationSyntax(span, variant.Name, CreateEnumValue(variant, span))).ToArray(),
				CreateAttributes(type.Attributes, span),
				Visibility.Public)));

			members.AddRange(unit.Globals.Select(global => (SyntaxNode)CreateGlobalDeclaration(global, span)));

			members.AddRange(availableFunctions.Select(function =>
				(SyntaxNode)new FunctionDeclarationSyntax(
					span,
					function.ReturnType,
					function.Name,
					function.GenericParameters,
					function.Parameters.Select(parameter => new ParameterSyntax(span, parameter.Type, parameter.Name)).ToArray(),
					null!,
					modifier: function.Modifier,
					visibility: Visibility.Public,
					bindingKind: function.IsAssociated ? FunctionBindingKind.Associated : FunctionBindingKind.Default,
					genericParameterConstraints: function.GenericParameterConstraints,
					genericParameterDefaults: function.GenericParameterDefaults)));

			members.AddRange(unit.Delegates.Select(type =>
				(SyntaxNode)new DelegateDeclarationSyntax(
					span,
					type.ReturnType,
					type.Name,
					[],
					type.Parameters.Select(parameter => new ParameterSyntax(span, parameter.Type, parameter.Name)).ToArray(),
					visibility: Visibility.Public,
					isNative: type.IsNative,
					callingConvention: type.CallingConvention)));

			var fileUsings = unit.FileUsings.Select(ns => new UsingDirectiveSyntax(span, ns)).ToArray();
			NamespaceDeclarationSyntax? namespaceDeclaration = null;
			IReadOnlyList<SyntaxNode> topLevelMembers = members;
			if (!string.IsNullOrWhiteSpace(unit.Namespace))
			{
				var namespaceUsings = unit.NamespaceUsings.Select(ns => new UsingDirectiveSyntax(span, ns)).ToArray();
				namespaceDeclaration = new NamespaceDeclarationSyntax(span, unit.Namespace!, namespaceUsings, members);
				topLevelMembers = [];
			}

			result.Add(new CompilationUnitSyntax(span, context, fileUsings, namespaceDeclaration, topLevelMembers));
		}

		return result;
	}

	private static GlobalVariableDeclarationSyntax CreateGlobalDeclaration(PackageApiGlobal global, TextSpan span)
	{
		var attributes = new List<AttributeSyntax>();
		if (global.IsForeign && !string.IsNullOrWhiteSpace(global.LibraryName))
		{
			var arguments = new List<ExpressionSyntax> { new StringLiteralExpressionSyntax(span, global.LibraryName!) };
			var argumentNames = new List<string?> { null };
			AddNamedStringArgument(arguments, argumentNames, span, "win", global.WinPath);
			AddNamedStringArgument(arguments, argumentNames, span, "linux", global.LinuxPath);
			AddNamedStringArgument(arguments, argumentNames, span, "mac", global.MacPath);
			attributes.Add(new AttributeSyntax(span, "LibraryImport", arguments, argumentNames));
		}

		if (global.IsForeign && !string.IsNullOrWhiteSpace(global.ImportName))
		{
			attributes.Add(new AttributeSyntax(
				span,
				"ImportName",
				[new StringLiteralExpressionSyntax(span, global.ImportName!)]));
		}

		return new GlobalVariableDeclarationSyntax(
			span,
			global.Type,
			global.Name,
			null,
			global.IsMutable,
			Visibility.Public,
			attributes,
			isForeign: global.IsForeign,
			callingConvention: global.CallingConvention);
	}

	private static void AddNamedStringArgument(
		ICollection<ExpressionSyntax> arguments,
		ICollection<string?> argumentNames,
		TextSpan span,
		string name,
		string? value)
	{
		if (value is null)
			return;

		arguments.Add(new StringLiteralExpressionSyntax(span, value));
		argumentNames.Add(name);
	}

	private static IReadOnlyList<string> SerializableAttributeNames(IReadOnlyList<AttributeSyntax> attributes) =>
		attributes.Where(attribute => attribute.Arguments.Count == 0).Select(attribute => attribute.Name).ToArray();

	private static IReadOnlyList<AttributeSyntax> CreateAttributes(IReadOnlyList<string> names, TextSpan span) =>
		names.Select(name => new AttributeSyntax(span, name, [])).ToArray();

	private static PackageApiEnumVariant SerializeVariant(EnumVariantDeclarationSyntax variant) =>
		new() { Name = variant.Name, Value = SerializeEnumExpression(variant.Value) };

	private static PackageApiEnumExpression? SerializeEnumExpression(ExpressionSyntax? expression) => expression switch
	{
		null => null,
		IntegerLiteralExpressionSyntax integer => new PackageApiEnumExpression
		{
			Kind = "integer",
			IntegerValue = integer.Value,
			IntegerType = integer.LiteralType
		},
		IdentifierExpressionSyntax identifier => new PackageApiEnumExpression
		{
			Kind = "identifier",
			Identifier = identifier.Name
		},
		UnaryExpressionSyntax unary => new PackageApiEnumExpression
		{
			Kind = "unary",
			Operator = unary.Operator,
			Left = SerializeEnumExpression(unary.Operand)
		},
		BinaryExpressionSyntax binary => new PackageApiEnumExpression
		{
			Kind = "binary",
			Operator = binary.Operator,
			Left = SerializeEnumExpression(binary.Left),
			Right = SerializeEnumExpression(binary.Right)
		},
		_ => throw new PackageException("PACKAGE_API", "Unsupported public enum constant expression.",
			$"Public enum metadata currently supports integer, identifier, unary, and binary constant expressions; found {expression.Kind}.")
	};

	private static ExpressionSyntax? CreateEnumValue(PackageApiEnumVariant variant, TextSpan span) =>
		CreateEnumExpression(variant.Value, span);

	private static ExpressionSyntax? CreateEnumExpression(PackageApiEnumExpression? expression, TextSpan span)
	{
		if (expression is null)
			return null;
		return expression.Kind switch
		{
			"integer" when expression.IntegerValue is not null => new IntegerLiteralExpressionSyntax(span, expression.IntegerValue.Value, expression.IntegerType),
			"identifier" when !string.IsNullOrWhiteSpace(expression.Identifier) => new IdentifierExpressionSyntax(span, expression.Identifier!),
			"unary" when expression.Left is not null => new UnaryExpressionSyntax(span, expression.Operator ?? string.Empty, CreateEnumExpression(expression.Left, span)!),
			"binary" when expression.Left is not null && expression.Right is not null => new BinaryExpressionSyntax(
				span,
				CreateEnumExpression(expression.Left, span)!,
				expression.Operator ?? string.Empty,
				CreateEnumExpression(expression.Right, span)!),
			_ => throw new PackageException("PACKAGE_API", "Malformed public enum metadata.")
		};
	}

}

public sealed class PackageApiUnit
{
	public string? Namespace { get; init; }
	public IReadOnlyList<string> FileUsings { get; init; } = [];
	public IReadOnlyList<string> NamespaceUsings { get; init; } = [];
	public IReadOnlyList<PackageApiFunction> Functions { get; init; } = [];
	public IReadOnlyList<PackageApiStruct> Structs { get; init; } = [];
	public IReadOnlyList<PackageApiUnion> Unions { get; init; } = [];
	public IReadOnlyList<PackageApiEnum> Enums { get; init; } = [];
	public IReadOnlyList<PackageApiGlobal> Globals { get; init; } = [];
	public IReadOnlyList<PackageApiDelegate> Delegates { get; init; } = [];
}

public sealed class PackageApiFunction
{
	public string Name { get; init; } = string.Empty;
	public string ReturnType { get; init; } = "void";
	public IReadOnlyList<string> GenericParameters { get; init; } = [];
	public IReadOnlyList<PackageApiParameter> Parameters { get; init; } = [];
	public SafetyTier? Modifier { get; init; }
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; init; } = new Dictionary<string, List<string>>();
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// True when the source declaration was a receiverless associated function (leading dot).
	/// Preserved so the API surface round-trips the callable kind instead of silently turning an
	/// associated function into a receiver-backed extension method on reload.
	/// </summary>
	public bool IsAssociated { get; init; }
}

public sealed class PackageApiStruct
{
	public string Name { get; init; } = string.Empty;
	public IReadOnlyList<string> GenericParameters { get; init; } = [];
	public string? EmbeddedType { get; init; }
	public IReadOnlyList<string> Attributes { get; init; } = [];
	public IReadOnlyList<PackageApiStructField> Fields { get; init; } = [];
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; init; } = new Dictionary<string, List<string>>();
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// The producer's type-level defaultability proof for this (non-generic) struct.
	/// Null means the producer emitted no proof; consumers must treat the type as
	/// <see cref="PackageApiDefaultability.Unverified"/> rather than assuming eligibility.
	/// </summary>
	public PackageApiDefaultability? Defaultability { get; init; }
}

public sealed class PackageApiUnion
{
	public string Name { get; init; } = string.Empty;
	public IReadOnlyList<string> GenericParameters { get; init; } = [];
	public bool IsUnsafe { get; init; }
	public IReadOnlyList<string> Attributes { get; init; } = [];
	public IReadOnlyList<PackageApiUnionField> Fields { get; init; } = [];
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; init; } = new Dictionary<string, List<string>>();
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// The producer's type-level defaultability proof for this (non-generic) union.
	/// Null means no proof was emitted; consumers must fail closed.
	/// </summary>
	public PackageApiDefaultability? Defaultability { get; init; }
}

/// <summary>
/// A build-scoped, producer-emitted type-level defaultability certificate.
/// <see cref="State"/> is one of <c>Eligible</c>, <c>Ineligible</c>, <c>Unverified</c>.
/// <see cref="Target"/> and <see cref="Fingerprint"/> bind the proof to the selected build/ABI so a
/// consumer never reuses a positive proof across a content/target/lifecycle change.
/// </summary>
public sealed class PackageApiDefaultability
{
	public const string Eligible = "Eligible";
	public const string Ineligible = "Ineligible";
	public const string Unverified = "Unverified";

	public string State { get; init; } = Unverified;
	public string? Reason { get; init; }

	/// <summary>Producer target triple the proof was computed for.</summary>
	public string? Target { get; init; }

	/// <summary>Digest of the producer-side type shape (fields, modifiers, embedded type).</summary>
	public string? Fingerprint { get; init; }
}

public sealed class PackageApiEnum
{
	public string Name { get; init; } = string.Empty;
	public string? StorageType { get; init; }
	public IReadOnlyList<string> Attributes { get; init; } = [];
	public IReadOnlyList<PackageApiEnumVariant> Variants { get; init; } = [];
}

public sealed class PackageApiGlobal
{
	public string Name { get; init; } = string.Empty;
	public string Type { get; init; } = string.Empty;
	public bool IsMutable { get; init; }
	public bool IsForeign { get; init; }
	public string? CallingConvention { get; init; }
	public string? ImportName { get; init; }
	public string? LibraryName { get; init; }
	public string? WinPath { get; init; }
	public string? LinuxPath { get; init; }
	public string? MacPath { get; init; }
}

public sealed class PackageApiDelegate
{
	public string Name { get; init; } = string.Empty;
	public string ReturnType { get; init; } = "void";
	public IReadOnlyList<PackageApiParameter> Parameters { get; init; } = [];
	public bool IsNative { get; init; }
	public string? CallingConvention { get; init; }
}

public sealed class PackageApiEnumVariant
{
	public string Name { get; init; } = string.Empty;
	public PackageApiEnumExpression? Value { get; init; }
}

public sealed class PackageApiEnumExpression
{
	public string Kind { get; init; } = string.Empty;
	public ulong? IntegerValue { get; init; }
	public string? IntegerType { get; init; }
	public string? Identifier { get; init; }
	public string? Operator { get; init; }
	public PackageApiEnumExpression? Left { get; init; }
	public PackageApiEnumExpression? Right { get; init; }
}

public sealed record PackageApiStructField(string Type, string Name, Visibility Visibility);
public sealed record PackageApiUnionField(string Type, string Name, Visibility Visibility);
public sealed record PackageApiParameter(string Type, string Name);
