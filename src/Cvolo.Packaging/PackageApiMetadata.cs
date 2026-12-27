using System.Text.Json;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Packaging;

/// <summary>
/// Versioned external identity for one evidence-specialized package instance. The schema
/// version gates stale proof layouts; the key uses stable producer/evidence encodings only.
/// </summary>
public sealed record PackageSpecializationEvidence(string SymbolKey, string ExternalKey, int SchemaVersion = 1);

/// <summary>
/// Language-level public API carried in Sector 1 layout metadata. This is compiler metadata,
/// not a C ABI surface: package consumers bind ordinary Cvolo declarations against these
/// synthetic units while Sector 3 supplies executable implementations and data definitions.
/// </summary>
public sealed class PackageApiMetadata
{
	/// <summary>
	/// The package API revision at the INC 11 compatibility boundary.
	/// Earlier compiled artifacts must be rebuilt rather than interpreted as current metadata.
	/// </summary>
	public const string FormatId = "cvolo.package-api.v10";

	public string Format { get; init; } = FormatId;
	public IReadOnlyList<PackageApiUnit> Units { get; init; } = [];
	public IReadOnlyList<NativeLibraryInfo> NativeLibraries { get; init; } = [];

	/// <summary>
	/// Authoritative layout sets, one per published target slice. Every precompiled slice must have
	/// a matching entry; source-only archives carry none and are rebuilt with the current compiler.
	/// </summary>
	public IReadOnlyList<PackageApiTargetLayout> TargetLayouts { get; init; } = [];

	/// <summary>
	/// Schema version of <see cref="SpecializationEvidence"/>. Older or newer proof layouts
	/// must be rebuilt rather than reinterpreted.
	/// </summary>
	public int EvidenceSchemaVersion { get; init; } = 1;

	/// <summary>
	/// Stable external keys exported for evidence-specialized instances. Declarations without
	/// stable producer identities are never exported.
	/// </summary>
	public IReadOnlyList<PackageSpecializationEvidence> SpecializationEvidence { get; init; } = [];

	/// <summary>
	/// Stable identity for one callable parameter's default value. The key uses only the public
	/// declaration surface, so it can be computed independently by producer and consumer.
	/// </summary>
	public static string DefaultArgumentKey(string? namespaceName, string functionName, IReadOnlyList<string> parameterTypes, int parameterIndex)
		=> $"{namespaceName ?? string.Empty}|{functionName}|{string.Join(",", parameterTypes)}|{parameterIndex}";

	public static PackageApiMetadata FromCompilationUnits(
		IEnumerable<CompilationUnitSyntax> units,
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultability = null,
		IReadOnlyList<PackageApiTargetLayout>? targetLayouts = null,
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults = null,
		IReadOnlyList<PackageSpecializationEvidence>? specializationEvidence = null)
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
				.Select(function =>
				{
					var parameterTypes = function.Parameters.Select(parameter => parameter.Type).ToArray();
					return new PackageApiFunction
					{
						Name = function.Name,
						ReturnType = function.ReturnType,
						GenericParameters = function.GenericParameters.ToArray(),
						Parameters = function.Parameters
							.Select((parameter, index) =>
							{
								var key = DefaultArgumentKey(ns?.Name, function.Name, parameterTypes, index);
								var boundDefault = callableDefaults is not null && callableDefaults.TryGetValue(key, out var value)
									? value
									: null;
								return new PackageApiParameter(parameter.Type, parameter.Name, PackageApiParameterDefault.From(boundDefault))
								{
									HasExplicitNoAlias = HasCallableAttribute(parameter.Attributes, "NoAlias")
								};
							})
							.ToArray(),
						Modifier = function.Modifier,
						IsAssociated = function.IsAssociated,
						HasExplicitNoAlias = HasCallableAttribute(function.Attributes, "NoAlias"),
						HasUnsafeBody = HasCallableAttribute(function.Attributes, "UnsafeBody"),
						GenericParameterConstraints = function.GenericParameterConstraints,
						GenericParameterDefaults = function.GenericParameterDefaults
					};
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
			TargetLayouts = (targetLayouts ?? [])
				.Select(entry => PackageApiTargetLayout.FromProducer(normalizedUnits, entry))
				.ToArray(),
			SpecializationEvidence = specializationEvidence?.ToArray() ?? []
		};
	}

	/// <summary>
	/// Returns the contracts belonging to the selected target slice, not another
	/// slice with an equal source API.
	/// </summary>
	public IReadOnlyDictionary<string, string>? GetAbiContracts(string target, int pointerBytes)
	{
		var slice = TargetLayouts.SingleOrDefault(entry => string.Equals(entry.Target, target, StringComparison.Ordinal) && entry.PointerBytes == pointerBytes);
		return slice?.AbiContracts;
	}

	/// <summary>
	/// Deferred SDK contracts belong to the exact selected target slice.
	/// </summary>
	internal IReadOnlyDictionary<string, string>? GetDeferredSdkContracts(string target, int pointerBytes)
	{
		return TargetLayouts.SingleOrDefault(entry => entry.Target == target && entry.PointerBytes == pointerBytes)?.DeferredSdkContracts;
	}

	/// <summary>
	/// Resolves the authoritative layout set for one consumer target. Each published slice must have
	/// exactly one matching target entry; source-only archives have none and are rebuilt from source.
	/// </summary>
	public IReadOnlyDictionary<string, StructLayoutPlan> ResolveStructLayouts(string targetDisplay, int pointerBytes)
	{
		var matches = TargetLayouts
			.Where(entry => string.Equals(entry.Target, targetDisplay, StringComparison.Ordinal)
				&& entry.PointerBytes == pointerBytes)
			.ToArray();

		if (matches.Length == 0)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutTargetMismatch,
				$"Package has no layout metadata for target '{targetDisplay}' with {pointerBytes}-byte pointers. Rebuild the package for the consumer target.",
				"Missing a persisted producer layout plan for the selected consumer target.");
		}

		if (matches.Length > 1)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutMetadataInvalid,
				$"Package has duplicate layout metadata for target '{targetDisplay}'.",
				"Rebuild the package with the current compiler.");
		}

		return matches[0].Resolve(Units, targetDisplay, pointerBytes);
	}

	public IReadOnlyDictionary<string, UnionLayoutPlan> ResolveUnionLayouts(string targetDisplay, int pointerBytes)
	{
		var matches = TargetLayouts
			.Where(entry => string.Equals(entry.Target, targetDisplay, StringComparison.Ordinal)
				&& entry.PointerBytes == pointerBytes)
			.ToArray();

		if (matches.Length == 0)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutTargetMismatch,
				$"Package has no layout metadata for target '{targetDisplay}' with {pointerBytes}-byte pointers. Rebuild the package for the consumer target.",
				"Missing a persisted producer layout plan for the selected consumer target.");
		}

		if (matches.Length > 1)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutMetadataInvalid,
				$"Package has duplicate layout metadata for target '{targetDisplay}'.",
				"Rebuild the package with the current compiler.");
		}

		return matches[0].ResolveUnionLayouts(Units, targetDisplay, pointerBytes);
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

	/// <summary>
	/// Projects serialized canonical callable defaults back into the stable declaration-scope key
	/// used by tooling capture and package rehydration.
	/// </summary>
	/// <summary>
	/// Projects the validated stable evidence keys into the declaration-keyed surface used by
	/// imported package units and tooling capture.
	/// </summary>
	public IReadOnlyDictionary<string, string> GetSpecializationEvidenceKeys()
	{
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var entry in SpecializationEvidence)
			result[entry.SymbolKey] = entry.ExternalKey;
		return result;
	}

	public IReadOnlyDictionary<string, BoundDefaultArgument> GetCallableDefaults()
	{
		var result = new Dictionary<string, BoundDefaultArgument>(StringComparer.Ordinal);
		foreach (var unit in Units)
		{
			foreach (var function in unit.Functions)
			{
				var parameterTypes = function.Parameters.Select(parameter => parameter.Type).ToArray();
				for (var index = 0; index < function.Parameters.Count; index++)
				{
					var serialized = function.Parameters[index].Default;
					if (serialized is null)
						continue;

					var bound = serialized.ToBoundArgument() ?? throw InvalidApiMetadata($"Invalid default payload for '{function.Name}' parameter {index}.");

					result[DefaultArgumentKey(unit.Namespace, function.Name, parameterTypes, index)] = bound;
				}
			}
		}

		return result;
	}

	public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this);

	/// <summary>
	/// Reads the explicitly versioned API envelope before any package declarations are reconstructed.
	/// Missing, obsolete and malformed metadata cannot stand in for a valid empty API.
	/// </summary>
	public static PackageApiMetadata Read(Cvolo.Core.Packages.CvlArchive archive)
	{
		ArgumentNullException.ThrowIfNull(archive);
		var metadata = archive.Manifest.LayoutMetadata;
		if (metadata.IsEmpty)
		{
			throw InvalidApiMetadata("The API metadata envelope is missing.");
		}

		try
		{
			// The producer-side Format initializer must not supply a missing on-disk version.
			using var document = JsonDocument.Parse(metadata);
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				throw InvalidApiMetadata("The API metadata envelope must be a JSON object.");
			}

			var hasFormat = false;
			foreach (var property in root.EnumerateObject())
			{
				if (!property.NameEquals(nameof(Format)))
					continue;

				if (hasFormat || property.Value.ValueKind != JsonValueKind.String)
				{
					throw InvalidApiMetadata("The API metadata envelope has an invalid or duplicate format identifier.");
				}

				hasFormat = true;
				if (!string.Equals(property.Value.GetString(), FormatId, StringComparison.Ordinal))
				{
					throw InvalidApiMetadata($"Unsupported API metadata format '{property.Value.GetString()}'.");
				}
			}

			if (!hasFormat)
			{
				throw InvalidApiMetadata("The API metadata format identifier is missing.");
			}

			var api = root.Deserialize<PackageApiMetadata>();
			if (api is null || api.Units is null || api.NativeLibraries is null || api.TargetLayouts is null
				|| api.SpecializationEvidence is null)
			{
				throw InvalidApiMetadata("The API metadata envelope contains invalid declaration or layout collections.");
			}

			api.ValidateCallableDefaults();
			api.ValidateDelegateMetadata();
			api.ValidateSpecializationEvidence();
			api.ValidateGenericMetadata();
			var manifestMetadata = PackageMetadata.Read(archive);
			api.ValidatePublishedTargetBoundaries(manifestMetadata);
			if (api.HasPublishedBoundary() && manifestMetadata.MetadataSchemaVersion != PackageMetadata.CurrentSchemaVersion)
			{
				throw new PackageException(
					PackageDiagnosticIds.MetadataRevisionMismatch,
					"Package metadata schema revision is missing or incompatible.",
					$"Verified publication metadata requires manifest schema revision {PackageMetadata.CurrentSchemaVersion} but found {manifestMetadata.MetadataSchemaVersion?.ToString() ?? "missing"}. Rebuild the package.");
			}

			return api;
		}
		catch (JsonException exception)
		{
			throw InvalidApiMetadata($"Malformed API metadata: {exception.Message}");
		}
	}

	/// <summary>
	/// Rejects stale or malformed evidence identities before any package declaration consumes them.
	/// </summary>
	internal void ValidateSpecializationEvidence()
	{
		if (EvidenceSchemaVersion != 1)
			throw InvalidApiMetadata($"Unsupported specialization evidence schema version {EvidenceSchemaVersion}; rebuild the package.");

		var symbols = new HashSet<string>(StringComparer.Ordinal);
		foreach (var entry in SpecializationEvidence)
		{
			if (entry is null)
				throw InvalidApiMetadata("A specialization evidence entry is null.");

			if (entry.SchemaVersion != 1)
				throw InvalidApiMetadata($"Specialization '{entry.SymbolKey}' uses stale or incompatible evidence schema version {entry.SchemaVersion}.");

			if (string.IsNullOrWhiteSpace(entry.SymbolKey))
				throw InvalidApiMetadata("A specialization evidence entry has an empty symbol key.");

			if (!TypeIdentity.TryValidateExternalKey(entry.ExternalKey, out var error))
				throw InvalidApiMetadata($"Specialization '{entry.SymbolKey}' has an invalid external evidence key: {error}");

			if (!symbols.Add(entry.SymbolKey))
				throw InvalidApiMetadata($"Specialization '{entry.SymbolKey}' has duplicate evidence metadata.");
		}
	}

	/// <summary>
	/// Reports an incompatible semantic envelope without changing the archive container format.
	/// </summary>
	private static PackageException InvalidApiMetadata(string detail)
	{
		return new PackageException(
			PackageDiagnosticIds.LayoutMetadataInvalid,
			$"Package API metadata is incompatible. Rebuild the package with the current compiler (expected '{FormatId}').",
			detail);
	}

	/// <summary>
	/// Rejects persisted delegate return shapes that cannot cross the safe
	/// delegate or native ABI boundary as a plain value. Reference and slice
	/// returns carry borrow provenance beyond the call.
	/// </summary>
	private void ValidateDelegateMetadata()
	{
		foreach (var unit in Units)
		{
			if (unit is null)
				throw InvalidApiMetadata("The API metadata contains a null unit.");
			foreach (var @delegate in unit.Delegates)
			{
				if (@delegate is null)
					throw InvalidApiMetadata("The API metadata contains a null delegate declaration.");
				var tokens = @delegate.ReturnType.Split([' ', '\t', '\r', '\n', '<', '>', ',', '[', ']'],
					StringSplitOptions.RemoveEmptyEntries);
				if (tokens.Contains("ref", StringComparer.Ordinal)
					|| tokens.Contains("refvar", StringComparer.Ordinal)
					|| @delegate.ReturnType.Contains("[]", StringComparison.Ordinal))
				{
					throw InvalidApiMetadata(
						$"Delegate '{@delegate.Name}' has a forbidden return shape '{@delegate.ReturnType}'.");
				}
			}
		}
	}

	/// <summary>
	/// Rejects malformed defaults before any synthetic declaration can lose an
	/// optional parameter or acquire a value with an incompatible representation.
	/// </summary>
	private void ValidateCallableDefaults(CancellationToken cancellation = default)
	{
		foreach (var unit in Units)
		{
			cancellation.ThrowIfCancellationRequested();
			foreach (var function in unit.Functions)
			{
				var seenDefault = false;
				for (var index = 0; index < function.Parameters.Count; index++)
				{
					var parameter = function.Parameters[index];
					if (parameter.Default is { } value)
					{
						if (value.ToBoundArgument() is null)
							throw InvalidApiMetadata($"Invalid default payload for '{function.Name}' parameter {index}.");

						seenDefault = true;
					}
					else if (seenDefault)
					{
						throw InvalidApiMetadata($"Nontrailing default on '{function.Name}'.");
					}
				}
			}
		}
	}

	/// <summary>
	/// Validates every target slice's explicit verified publication boundary
	/// before declarations or layout facts can be consumed. Transitional and
	/// legacy slices without verified contracts remain readable under their
	/// existing compatibility contracts.
	/// </summary>
	internal void ValidatePublishedTargetBoundaries(PackageMetadata? producer = null)
	{
		foreach (var layout in TargetLayouts)
		{
			if (layout is null)
			{
				throw InvalidApiMetadata("The API metadata contains a null target layout.");
			}

			layout.ValidatePublishedBoundary(requireDigests: true, producer?.PackageId, producer?.Version);
		}
	}

	/// <summary>
	/// Reports whether any target slice carries an explicit publication mode or
	/// versioned verified contract facts. Such metadata must match the manifest
	/// schema revision even though no serialized MIR proof is accepted.
	/// </summary>
	internal bool HasPublishedBoundary()
	{
		return TargetLayouts.Any(layout => layout is not null && (layout.PublicationMode is not null
			|| layout.VerifiedClosureRevision is not null || layout.VerifiedDependencies is not null
			|| layout.RequiresHostedRuntime is not null || layout.VerifiedContractRevision is not null
			|| layout.VerifiedEffectRevision is not null || layout.VerifiedTargetDigest is not null
			|| layout.VerifiedAbiDigest is not null || layout.VerifiedEffectDigest is not null
			|| layout.VerifiedRuntimeDigest is not null || layout.RuntimeRequirements is not null
			|| layout.VerifiedEffectSummaries is not null));
	}

	/// <summary>
	/// Rejects malformed or conflicting generic declarations before any consumer reconstructs
	/// templates or accepts imported generic contracts. Generic metadata is producer-owned and
	/// cannot be repaired by normalizing conflicting duplicates.
	/// </summary>
	internal void ValidateGenericMetadata(CancellationToken cancellation = default)
	{
		var functions = new Dictionary<string, string>(StringComparer.Ordinal);
		var aggregates = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var unit in Units)
		{
			cancellation.ThrowIfCancellationRequested();
			if (unit is null)
				throw InvalidApiMetadata("The API metadata contains a null unit.");

			var namespaceName = unit.Namespace ?? string.Empty;
			foreach (var function in unit.Functions)
			{
				if (function is null)
					throw InvalidApiMetadata("The API metadata contains a null function declaration.");

				var genericSignature = ValidateGenericDeclaration(
					"function",
					function.Name,
					function.GenericParameters,
					function.GenericParameterConstraints,
					function.GenericParameterDefaults);
				if (function.GenericParameters.Count == 0)
					continue;

				var key = $"{namespaceName}|function|{function.Name}|{string.Join("\u001f", function.GenericParameters)}|{string.Join("\u001f", function.Parameters.Select(parameter => parameter?.Type ?? "<null>"))}|{function.IsAssociated}|{function.Modifier}";
				var bodySignature = $"{function.ReturnType}|{genericSignature}|{string.Join("\u001f", function.Parameters.Select(parameter => $"{parameter?.Type}:{parameter?.Name}:{parameter?.Default?.Kind}:{parameter?.Default?.TypeName}:{parameter?.Default?.Value}"))}";
				RecordDeclaration(functions, key, bodySignature, "function", function.Name);
			}

			foreach (var type in unit.Structs)
			{
				if (type is null)
					throw InvalidApiMetadata("The API metadata contains a null struct declaration.");

				var genericSignature = ValidateGenericDeclaration(
					"struct",
					type.Name,
					type.GenericParameters,
					type.GenericParameterConstraints,
					type.GenericParameterDefaults);
				if (type.GenericParameters.Count == 0)
					continue;

				var key = $"{namespaceName}|struct|{type.Name}";
				var bodySignature = $"{genericSignature}|{type.EmbeddedType}|{string.Join("\u001f", type.Fields.Select(field => $"{field?.Type}:{field?.Name}"))}";
				RecordDeclaration(aggregates, key, bodySignature, "struct", type.Name);
			}

			foreach (var type in unit.Unions)
			{
				if (type is null)
					throw InvalidApiMetadata("The API metadata contains a null union declaration.");

				var genericSignature = ValidateGenericDeclaration(
					"union",
					type.Name,
					type.GenericParameters,
					type.GenericParameterConstraints,
					type.GenericParameterDefaults);
				if (type.GenericParameters.Count == 0)
					continue;

				var key = $"{namespaceName}|union|{type.Name}";
				var bodySignature = $"{genericSignature}|{type.IsUnsafe}|{string.Join("\u001f", type.Fields.Select(field => $"{field?.Type}:{field?.Name}"))}";
				RecordDeclaration(aggregates, key, bodySignature, "union", type.Name);
			}
		}
	}

	private static void RecordDeclaration(
		Dictionary<string, string> seen,
		string key,
		string signature,
		string kind,
		string name)
	{
		if (seen.TryGetValue(key, out var existing) && !string.Equals(existing, signature, StringComparison.Ordinal))
			throw InvalidApiMetadata($"Conflicting duplicate generic {kind} declaration '{name}'.");

		seen[key] = signature;
	}

	private static string ValidateGenericDeclaration(
		string kind,
		string name,
		IReadOnlyList<string>? genericParameters,
		IReadOnlyDictionary<string, List<string>>? constraints,
		IReadOnlyDictionary<string, string>? defaults)
	{
		if (genericParameters is null || constraints is null || defaults is null)
			throw InvalidApiMetadata($"Generic metadata collections are missing on {kind} '{name}'.");

		if (genericParameters.Count == 0)
		{
			if (constraints.Count > 0 || defaults.Count > 0)
				throw InvalidApiMetadata($"Non-generic {kind} '{name}' carries generic constraints or defaults.");

			return string.Empty;
		}

		var parameters = new HashSet<string>(StringComparer.Ordinal);
		foreach (var parameter in genericParameters)
		{
			if (string.IsNullOrWhiteSpace(parameter))
				throw InvalidApiMetadata($"Generic {kind} '{name}' has an empty parameter name.");

			if (!parameters.Add(parameter))
				throw InvalidApiMetadata($"Generic {kind} '{name}' has duplicate parameter '{parameter}'.");
		}

		foreach (var (parameter, bounds) in constraints)
		{
			if (!parameters.Contains(parameter))
				throw InvalidApiMetadata($"Generic {kind} '{name}' constrains unknown parameter '{parameter}'.");

			if (bounds is null || bounds.Count == 0 || bounds.Any(string.IsNullOrWhiteSpace))
				throw InvalidApiMetadata($"Generic {kind} '{name}' has an invalid constraint list for '{parameter}'.");
		}

		foreach (var (parameter, value) in defaults)
		{
			if (!parameters.Contains(parameter))
				throw InvalidApiMetadata($"Generic {kind} '{name}' defaults unknown parameter '{parameter}'.");

			if (string.IsNullOrWhiteSpace(value))
				throw InvalidApiMetadata($"Generic {kind} '{name}' has an empty default for '{parameter}'.");
		}

		var constraintText = string.Join("\u001d", constraints
			.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => $"{pair.Key}={string.Join(",", pair.Value)}"));
		var defaultText = string.Join("\u001d", defaults
			.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => $"{pair.Key}={pair.Value}"));
		return $"{string.Join(",", genericParameters)}|{constraintText}|{defaultText}";
	}

	public IReadOnlyList<CompilationUnitSyntax> CreateCompilationUnits(string packageId, string version, bool skipGenericTemplates = false, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();
		ValidateCallableDefaults(cancellation);
		ValidateDelegateMetadata();
		ValidateGenericMetadata(cancellation);
		var result = new List<CompilationUnitSyntax>(Units.Count);
		for (var i = 0; i < Units.Count; i++)
		{
			cancellation.ThrowIfCancellationRequested();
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
					function.Parameters
					.Select(parameter => new ParameterSyntax(
						span,
						parameter.Type,
						parameter.Name,
						attributes: parameter.HasExplicitNoAlias ? [new AttributeSyntax(span, "NoAlias", [])] : [],
						defaultValue: parameter.Default?.ToBoundArgument()?.CreateExpression(span))
					{
						ImportedDefault = parameter.Default is { } defaultValue
							? new ImportedDefaultContract(defaultValue.TypeName,
								defaultValue.Kind == nameof(BoundDefaultArgumentKind.Integer) && defaultValue.TypeName is ("nint" or "nuint") ? defaultValue.Value : null)
							{
								EnumIdentity = defaultValue.EnumIdentity,
								EnumBits = defaultValue.EnumBits
							}
							: null
					})
					.ToArray(),
					null!,
					attributes: CreateCallableAttributes(function, span),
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

	/// <summary>
	/// Captures only written assertions, never a body-derived optimization
	/// proof. Match the binder's qualified and Attribute-suffixed names.
	/// </summary>
	private static bool HasCallableAttribute(IReadOnlyList<AttributeSyntax> attributes, string name)
	{
		return attributes.Any(attribute =>
		{
			var simple = attribute.Name[(attribute.Name.LastIndexOf('.') + 1)..];
			return attribute.Arguments.Count == 0 && (simple == name || simple == name + "Attribute");
		});
	}

	/// <summary>
	/// Reconstructs the unsafe calling obligation, including the tier
	/// that authorizes an explicit NoAlias assertion on the declaration.
	/// Imported declarations do not acquire verified definition evidence.
	/// </summary>
	private static IReadOnlyList<AttributeSyntax> CreateCallableAttributes(PackageApiFunction function, TextSpan span)
	{
		var attributes = new List<AttributeSyntax>();
		if (function.HasUnsafeBody)
			attributes.Add(new AttributeSyntax(span, "UnsafeBody", []));

		if (function.HasExplicitNoAlias)
			attributes.Add(new AttributeSyntax(span, "NoAlias", []));

		return attributes;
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

	/// <summary>
	/// Explicit programmer assertion on the callable, not inferred alias evidence.
	/// </summary>
	public bool HasExplicitNoAlias { get; init; }

	/// <summary>
	/// Retains the source-level unsafe body tier independently of caller obligations.
	/// </summary>
	public bool HasUnsafeBody { get; init; }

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
public sealed record PackageApiParameter(string Type, string Name, PackageApiParameterDefault? Default = null)
{
	/// <summary>
	/// Explicit parameter assertion retained across the compiled API boundary.
	/// Inferred definition-level attributes must not be serialized here.
	/// </summary>
	public bool HasExplicitNoAlias { get; init; }
}

/// <summary>
/// Canonical, already-bound value for an omitted ordinary argument. Only serializable facts cross
/// the package boundary; a consumer rebuilds a fresh expression in its own declaration scope.
/// </summary>
public sealed record PackageApiParameterDefault(
	string Kind,
	string TypeName,
	string Value,
	string? EnumTypeName = null)
{
	/// <summary>
	/// Optional exact floating payload for current producers. The text field
	/// remains compatible with the existing versioned API envelope.
	/// </summary>
	public string? FloatingBits { get; init; }

	/// <summary>
	/// Producer enum identity and exact value of the selected variant.
	/// These additive facts do not contain process-local type handles.
	/// </summary>
	public string? EnumIdentity { get; init; }
	public string? EnumBits { get; init; }

	public static PackageApiParameterDefault? From(BoundDefaultArgument? argument)
	{
		if (argument is null)
			return null;

		return new PackageApiParameterDefault(argument.Kind.ToString(), argument.TypeName, argument.Value, argument.EnumTypeName)
		{
			FloatingBits = argument.FloatingBits,
			EnumIdentity = argument.EnumIdentity,
			EnumBits = argument.EnumBits
		};
	}

	public BoundDefaultArgument? ToBoundArgument()
	{
		if (!Enum.TryParse<BoundDefaultArgumentKind>(Kind, ignoreCase: false, out var kind) || !Enum.IsDefined(kind))
			return null;

		var bound = new BoundDefaultArgument(kind, TypeName, Value, EnumTypeName)
		{
			FloatingBits = FloatingBits,
			EnumIdentity = EnumIdentity,
			EnumBits = EnumBits
		};
		return bound.HasValidPayload() ? bound : null;
	}
}
