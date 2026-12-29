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
/// <param name="SymbolKey">
/// Stable key of the declaration that owns the specialized evidence.
/// </param>
/// <param name="ExternalKey">
/// Stable external evidence key encoded for package transport.
/// </param>
/// <param name="SchemaVersion">
/// Version of the evidence schema that governs the key encoding.
/// </param>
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

	/// <summary>
	/// Serialized API metadata format identifier carried in the envelope.
	/// </summary>
	public string Format { get; init; } = FormatId;

	/// <summary>
	/// Synthetic API units exported by the package.
	/// </summary>
	public IReadOnlyList<PackageApiUnit> Units { get; init; } = [];

	/// <summary>
	/// Native libraries referenced by exported foreign declarations.
	/// </summary>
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
	{
		return $"{namespaceName ?? string.Empty}|{functionName}|{string.Join(",", parameterTypes)}|{parameterIndex}";
	}

	/// <summary>
	/// Captures the public synthetic API surface and layout metadata from parsed compilation units.
	/// </summary>
	/// <param name="units">
	/// Compilation units produced by the frontend; declarations are filtered to the public surface.
	/// </param>
	/// <param name="defaultability">
	/// Producer-emitted defaultability certificates keyed by namespace-qualified type name.
	/// </param>
	/// <param name="targetLayouts">
	/// Authoritative layout sets for published target slices, if any.
	/// </param>
	/// <param name="callableDefaults">
	/// Serialized callable defaults keyed by <see cref="DefaultArgumentKey"/>.
	/// </param>
	/// <param name="specializationEvidence">
	/// Stable external evidence keys exported for specialized instances.
	/// </param>
	/// <returns>
	/// The normalized API metadata envelope for the supplied units.
	/// </returns>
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
			var namespaceDeclaration = unit.NamespaceDeclaration;
			var members = namespaceDeclaration is null ? unit.Members : namespaceDeclaration.Members;
			var namespaceName = namespaceDeclaration?.Name;

			var functions = members
				.OfType<FunctionDeclarationSyntax>()
				.Where(function => IsExportedFunction(function, sourceBackedContractNames))
				.Select(function => CreateApiFunction(function, namespaceName, callableDefaults))
				.ToArray();

			var structs = members
				.OfType<StructDeclarationSyntax>()
				.Select(type => CreateApiStruct(type, namespaceName, defaultability))
				.ToArray();

			var unions = members
				.OfType<UnionDeclarationSyntax>()
				.Select(type => CreateApiUnion(type, namespaceName, defaultability))
				.ToArray();

			var enums = members
				.OfType<EnumDeclarationSyntax>()
				.Where(type => type.Visibility == Visibility.Public)
				.Select(CreateApiEnum)
				.ToArray();

			var globals = members
				.OfType<GlobalVariableDeclarationSyntax>()
				.Where(global => global.Visibility == Visibility.Public)
				.Select(SerializeGlobal)
				.Concat(
					members
						.OfType<ExternBlockSyntax>()
						.SelectMany(SerializeExternBlockGlobals))
				.ToArray();

			var delegates = members
				.OfType<DelegateDeclarationSyntax>()
				.Where(type => type.Visibility == Visibility.Public && type.GenericParameters.Count == 0)
				.Select(type => SerializeDelegate(type, inheritedConvention: null))
				.Concat(
					members
						.OfType<DelegateBlockDeclarationSyntax>()
						.SelectMany(block => block.Delegates
							.Where(type => type.Visibility == Visibility.Public && type.GenericParameters.Count == 0)
							.Select(type => SerializeDelegate(type, block.CallingConvention))))
				.ToArray();

			if (!HasApiDeclarations(functions, structs, unions, enums, globals, delegates))
			{
				continue;
			}

			apiUnits.Add(new PackageApiUnit
			{
				Namespace = namespaceName,
				// Namespace aliases are local source conveniences and are never serialized: a consumer
				// re-declares its own aliases over the namespaces rehydrated from this metadata.
				FileUsings = unit.Usings
					.Where(usingDirective => !usingDirective.IsExposed && !usingDirective.IsAlias)
					.Select(usingDirective => usingDirective.NamespaceName)
					.ToArray(),
				NamespaceUsings = namespaceDeclaration?.Usings
					.Where(usingDirective => !usingDirective.IsExposed && !usingDirective.IsAlias)
					.Select(usingDirective => usingDirective.NamespaceName)
					.ToArray() ?? [],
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
	/// Selects public functions whose parameter types do not reference source-backed contracts.
	/// </summary>
	private static bool IsExportedFunction(
		FunctionDeclarationSyntax function,
		IReadOnlySet<string> sourceBackedContractNames)
	{
		if (function.Visibility != Visibility.Public)
		{
			return false;
		}

		return !function.Parameters.Any(parameter =>
			PackageTemplateSource.ReferencesContract(parameter.Type, sourceBackedContractNames));
	}

	/// <summary>
	/// Creates the serialized function metadata, including parameter defaults and callable attributes.
	/// </summary>
	private static PackageApiFunction CreateApiFunction(
		FunctionDeclarationSyntax function,
		string? namespaceName,
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults)
	{
		var parameterTypes = function.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();

		return new PackageApiFunction
		{
			Name = function.Name,
			ReturnType = function.ReturnType,
			GenericParameters = function.GenericParameters.ToArray(),
			Parameters = function.Parameters
				.Select((parameter, index) => CreateApiParameter(
					parameter,
					namespaceName,
					function.Name,
					parameterTypes,
					index,
					callableDefaults))
				.ToArray(),
			Modifier = function.Modifier,
			IsAssociated = function.IsAssociated,
			HasExplicitNoAlias = HasCallableAttribute(function.Attributes, "NoAlias"),
			HasUnsafeBody = HasCallableAttribute(function.Attributes, "UnsafeBody"),
			GenericParameterConstraints = function.GenericParameterConstraints,
			GenericParameterDefaults = function.GenericParameterDefaults
		};
	}

	/// <summary>
	/// Creates one serialized parameter and binds its producer-captured default when present.
	/// </summary>
	private static PackageApiParameter CreateApiParameter(
		ParameterSyntax parameter,
		string? namespaceName,
		string functionName,
		string[] parameterTypes,
		int index,
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults)
	{
		var key = DefaultArgumentKey(namespaceName, functionName, parameterTypes, index);
		BoundDefaultArgument? boundDefault = null;

		if (callableDefaults is not null)
		{
			if (callableDefaults.TryGetValue(key, out var value))
			{
				boundDefault = value;
			}
		}

		return new PackageApiParameter(parameter.Type, parameter.Name, PackageApiParameterDefault.From(boundDefault))
		{
			HasExplicitNoAlias = HasCallableAttribute(parameter.Attributes, "NoAlias")
		};
	}

	/// <summary>
	/// Creates struct metadata and attaches the type-level fingerprint only to non-generic declarations.
	/// </summary>
	private static PackageApiStruct CreateApiStruct(
		StructDeclarationSyntax type,
		string? namespaceName,
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultability)
	{
		var name = type.Name;
		var genericParameters = type.GenericParameters.ToArray();
		var embeddedType = type.EmbeddedType;
		var fields = type.Fields
			.Select(field => new PackageApiStructField(field.Type, field.Name, field.Visibility))
			.ToArray();
		var attributes = SerializableAttributeNames(type.Attributes);
		var constraints = type.GenericParameterConstraints;
		var defaults = type.GenericParameterDefaults;

		// Generic templates have no single concrete proof; only non-generic
		// declarations carry a producer-emitted type-level certificate.
		PackageApiDefaultability? proof = null;

		if (type.GenericParameters.Count == 0)
		{
			var certificate = ResolveDefaultabilityCertificate(defaultability, namespaceName, name);
			proof = WithStructFingerprint(certificate, type);
		}

		return new PackageApiStruct
		{
			Name = name,
			GenericParameters = genericParameters,
			EmbeddedType = embeddedType,
			Fields = fields,
			Attributes = attributes,
			GenericParameterConstraints = constraints,
			GenericParameterDefaults = defaults,
			Defaultability = proof
		};
	}

	/// <summary>
	/// Creates union metadata and attaches the type-level fingerprint only to non-generic declarations.
	/// </summary>
	private static PackageApiUnion CreateApiUnion(
		UnionDeclarationSyntax type,
		string? namespaceName,
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultability)
	{
		var name = type.Name;
		var genericParameters = type.GenericParameters.ToArray();
		var isUnsafe = type.IsUnsafe;
		var fields = type.Fields
			.Select(field => new PackageApiUnionField(field.Type, field.Name, field.Visibility))
			.ToArray();
		var attributes = SerializableAttributeNames(type.Attributes);
		var constraints = type.GenericParameterConstraints;
		var defaults = type.GenericParameterDefaults;

		PackageApiDefaultability? proof = null;

		if (type.GenericParameters.Count == 0)
		{
			var certificate = ResolveDefaultabilityCertificate(defaultability, namespaceName, name);
			proof = WithUnionFingerprint(certificate, type);
		}

		return new PackageApiUnion
		{
			Name = name,
			GenericParameters = genericParameters,
			IsUnsafe = isUnsafe,
			Fields = fields,
			Attributes = attributes,
			GenericParameterConstraints = constraints,
			GenericParameterDefaults = defaults,
			Defaultability = proof
		};
	}

	/// <summary>
	/// Creates serialized metadata for one public enum declaration.
	/// </summary>
	private static PackageApiEnum CreateApiEnum(EnumDeclarationSyntax type)
	{
		return new PackageApiEnum
		{
			Name = type.Name,
			StorageType = type.StorageType,
			Attributes = SerializableAttributeNames(type.Attributes),
			Variants = type.Variants
				.Select(SerializeVariant)
				.ToArray()
		};
	}

	/// <summary>
	/// Checks whether a unit contributes at least one declaration to the serialized API surface.
	/// </summary>
	private static bool HasApiDeclarations(
		PackageApiFunction[] functions,
		PackageApiStruct[] structs,
		PackageApiUnion[] unions,
		PackageApiEnum[] enums,
		PackageApiGlobal[] globals,
		PackageApiDelegate[] delegates)
	{
		if (functions.Length > 0)
		{
			return true;
		}

		if (structs.Length > 0)
		{
			return true;
		}

		if (unions.Length > 0)
		{
			return true;
		}

		if (enums.Length > 0)
		{
			return true;
		}

		if (globals.Length > 0)
		{
			return true;
		}

		return delegates.Length > 0;
	}

	/// <summary>
	/// Looks up a producer certificate by namespace-qualified type name, preserving absence as null.
	/// </summary>
	private static PackageApiDefaultability? ResolveDefaultabilityCertificate(
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultability,
		string? namespaceName,
		string name)
	{
		if (defaultability is null)
		{
			return null;
		}

		if (!defaultability.TryGetValue(QualifyName(namespaceName, name), out var certificate))
		{
			return null;
		}

		return certificate;
	}

	/// <summary>
	/// Prefixes a declaration name with its namespace when the namespace is present.
	/// </summary>
	private static string QualifyName(string? namespaceName, string name)
	{
		return string.IsNullOrEmpty(namespaceName) ? name : $"{namespaceName}.{name}";
	}

	/// <summary>
	/// Returns the contracts belonging to the selected target slice, not another
	/// slice with an equal source API.
	/// </summary>
	public IReadOnlyDictionary<string, string>? GetAbiContracts(string target, int pointerBytes)
	{
		var slice = TargetLayouts.SingleOrDefault(entry => MatchesTargetSlice(entry, target, pointerBytes));

		return slice?.AbiContracts;
	}

	/// <summary>
	/// Deferred SDK contracts belong to the exact selected target slice.
	/// </summary>
	internal IReadOnlyDictionary<string, string>? GetDeferredSdkContracts(string target, int pointerBytes)
	{
		var slice = TargetLayouts.SingleOrDefault(entry => MatchesTargetSlice(entry, target, pointerBytes));

		return slice?.DeferredSdkContracts;
	}

	/// <summary>
	/// Checks whether a target layout entry matches the requested ordinal target and pointer width.
	/// </summary>
	private static bool MatchesTargetSlice(PackageApiTargetLayout entry, string target, int pointerBytes)
	{
		if (!string.Equals(entry.Target, target, StringComparison.Ordinal))
		{
			return false;
		}

		return entry.PointerBytes == pointerBytes;
	}

	/// <summary>
	/// Resolves the authoritative layout set for one consumer target. Each published slice must have
	/// exactly one matching target entry; source-only archives have none and are rebuilt from source.
	/// </summary>
	public IReadOnlyDictionary<string, StructLayoutPlan> ResolveStructLayouts(string targetDisplay, int pointerBytes)
	{
		var layout = ResolveTargetLayout(targetDisplay, pointerBytes);

		return layout.Resolve(Units, targetDisplay, pointerBytes);
	}

	/// <summary>
	/// Resolves the authoritative union layout set for one consumer target using the same single-slice contract.
	/// </summary>
	public IReadOnlyDictionary<string, UnionLayoutPlan> ResolveUnionLayouts(string targetDisplay, int pointerBytes)
	{
		var layout = ResolveTargetLayout(targetDisplay, pointerBytes);

		return layout.ResolveUnionLayouts(Units, targetDisplay, pointerBytes);
	}

	/// <summary>
	/// Selects the unique published target layout and reports missing or duplicate slices with the
	/// producer diagnostics expected by layout consumers.
	/// </summary>
	private PackageApiTargetLayout ResolveTargetLayout(string targetDisplay, int pointerBytes)
	{
		var matches = TargetLayouts
			.Where(entry => MatchesTargetSlice(entry, targetDisplay, pointerBytes))
			.ToArray();

		if (matches.Length == 0)
		{
			var message = $"Package has no layout metadata for target '{targetDisplay}' with {pointerBytes}-byte pointers. Rebuild the package for the consumer target.";

			throw new PackageException(
				PackageDiagnosticIds.LayoutTargetMismatch,
				message,
				"Missing a persisted producer layout plan for the selected consumer target.");
		}

		if (matches.Length > 1)
		{
			var message = $"Package has duplicate layout metadata for target '{targetDisplay}'.";

			throw new PackageException(
				PackageDiagnosticIds.LayoutMetadataInvalid,
				message,
				"Rebuild the package with the current compiler.");
		}

		return matches[0];
	}

	/// <summary>
	/// Produces the canonical shape digest that binds a producer certificate to the exact
	/// serialized type shape. Producer (syntax) and consumer (rehydrated DTO) compute the same
	/// value so a consumer can detect a certificate that no longer matches its metadata.
	/// </summary>
	public static string ComputeStructFingerprint(string name, string? embeddedType, IEnumerable<PackageApiStructField> fields, IEnumerable<string> attributes)
	{
		return DefaultabilityFingerprint.Struct(
			name,
			embeddedType,
			fields.Select(field => (field.Type, field.Name, field.Visibility.ToString())),
			attributes);
	}

	/// <summary>
	/// Produces the canonical shape digest for a union, matching the producer and consumer encodings.
	/// </summary>
	public static string ComputeUnionFingerprint(string name, bool isUnsafe, IEnumerable<PackageApiUnionField> fields, IEnumerable<string> attributes)
	{
		return DefaultabilityFingerprint.Union(
			name,
			isUnsafe,
			fields.Select(field => (field.Type, field.Name, field.Visibility.ToString())),
			attributes);
	}

	/// <summary>
	/// Returns zero-argument attribute names, matching <see cref="SerializableAttributeNames"/>.
	/// </summary>
	public static IEnumerable<string> ZeroArgumentAttributeNames(IEnumerable<AttributeSyntax> attributes)
	{
		return attributes
			.Where(attribute => attribute.Arguments.Count == 0)
			.Select(attribute => attribute.Name);
	}

	/// <summary>
	/// Attaches the struct shape fingerprint to a producer-emitted defaultability certificate.
	/// </summary>
	private static PackageApiDefaultability? WithStructFingerprint(PackageApiDefaultability? cert, StructDeclarationSyntax type)
	{
		if (cert is null)
			return null;

		var fields = type.Fields.Select(field => new PackageApiStructField(field.Type, field.Name, field.Visibility));

		return AttachFingerprint(
			cert,
			ComputeStructFingerprint(type.Name, type.EmbeddedType, fields, SerializableAttributeNames(type.Attributes)));
	}

	/// <summary>
	/// Attaches the union shape fingerprint to a producer-emitted defaultability certificate.
	/// </summary>
	private static PackageApiDefaultability? WithUnionFingerprint(PackageApiDefaultability? cert, UnionDeclarationSyntax type)
	{
		if (cert is null)
			return null;

		var fields = type.Fields.Select(field => new PackageApiUnionField(field.Type, field.Name, field.Visibility));

		return AttachFingerprint(
			cert,
			ComputeUnionFingerprint(type.Name, type.IsUnsafe, fields, SerializableAttributeNames(type.Attributes)));
	}

	/// <summary>
	/// Copies the certificate facts while replacing the fingerprint with the computed shape digest.
	/// </summary>
	private static PackageApiDefaultability AttachFingerprint(PackageApiDefaultability cert, string fingerprint)
	{
		return new PackageApiDefaultability
		{
			State = cert.State,
			Reason = cert.Reason,
			Target = cert.Target,
			Fingerprint = fingerprint
		};
	}

	/// <summary>
	/// Collects the producer-emitted type-level defaultability certificates, keyed by the
	/// namespace-qualified type name (matching <c>BindingContext.GetMangledName</c>).
	/// </summary>
	public IReadOnlyDictionary<string, PackageApiDefaultability> GetDefaultabilityCertificates()
	{
		var result = new Dictionary<string, PackageApiDefaultability>(StringComparer.Ordinal);

		foreach (var unit in Units)
		{
			foreach (var type in unit.Structs)
			{
				if (type.Defaultability is { } cert)
				{
					result[QualifyName(unit.Namespace, type.Name)] = cert;
				}
			}

			foreach (var type in unit.Unions)
			{
				if (type.Defaultability is { } cert)
				{
					result[QualifyName(unit.Namespace, type.Name)] = cert;
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Collects every native library referenced by extern blocks or standalone foreign globals.
	/// </summary>
	private static IReadOnlyList<NativeLibraryInfo> CollectNativeLibraries(IEnumerable<CompilationUnitSyntax> units)
	{
		var libraries = new Dictionary<string, NativeLibraryInfo>(StringComparer.Ordinal);

		foreach (var unit in units)
		{
			var namespaceDeclaration = unit.NamespaceDeclaration;
			var members = namespaceDeclaration is null ? unit.Members : namespaceDeclaration.Members;

			foreach (var block in members.OfType<ExternBlockSyntax>())
			{
				foreach (var attribute in block.Attributes.Where(IsLibraryImportAttribute))
				{
					AddNativeLibrary(libraries, attribute);
				}
			}

			// Standalone foreign globals own their [LibraryImport] directly rather than inheriting it
			// from an extern block. Their libraries must travel with the package as well, including
			// when the global itself is internal but is used by a public wrapper in Sector 3.
			foreach (var global in members
				.OfType<GlobalVariableDeclarationSyntax>()
				.Where(global => global.IsForeign))
			{
				foreach (var attribute in global.Attributes.Where(IsLibraryImportAttribute))
				{
					AddNativeLibrary(libraries, attribute);
				}
			}
		}

		return libraries.Values.ToArray();
	}

	/// <summary>
	/// Checks whether an attribute uses the short or suffixed LibraryImport spelling.
	/// </summary>
	private static bool IsLibraryImportAttribute(AttributeSyntax attribute)
	{
		if (string.Equals(attribute.Name, "LibraryImport", StringComparison.Ordinal))
		{
			return true;
		}

		return string.Equals(attribute.Name, "LibraryImportAttribute", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether an attribute uses the short or suffixed ImportName spelling.
	/// </summary>
	private static bool IsImportNameAttribute(AttributeSyntax attribute)
	{
		if (string.Equals(attribute.Name, "ImportName", StringComparison.Ordinal))
		{
			return true;
		}

		return string.Equals(attribute.Name, "ImportNameAttribute", StringComparison.Ordinal);
	}

	/// <summary>
	/// Finds the first attribute matching the import-name spelling.
	/// </summary>
	private static AttributeSyntax? FindImportNameAttribute(IReadOnlyList<AttributeSyntax> attributes)
	{
		return attributes.FirstOrDefault(IsImportNameAttribute);
	}

	/// <summary>
	/// Registers one library reference while preserving target-specific paths from all declarations.
	/// </summary>
	private static void AddNativeLibrary(IDictionary<string, NativeLibraryInfo> libraries, AttributeSyntax attribute)
	{
		var libraryName = ExtractStringArgument(attribute, null);
		if (string.IsNullOrWhiteSpace(libraryName))
			return;

		var winPath = ExtractStringArgument(attribute, "win");
		var linuxPath = ExtractStringArgument(attribute, "linux");
		var macPath = ExtractStringArgument(attribute, "mac");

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

	/// <summary>
	/// Serializes a delegate declaration, inheriting the enclosing block's native convention when present.
	/// </summary>
	private static PackageApiDelegate SerializeDelegate(DelegateDeclarationSyntax type, string? inheritedConvention)
	{
		return new PackageApiDelegate
		{
			Name = type.Name,
			ReturnType = type.ReturnType,
			Parameters = type.Parameters
				.Select(parameter => new PackageApiParameter(parameter.Type, parameter.Name))
				.ToArray(),
			IsNative = type.IsNative || inheritedConvention is not null,
			CallingConvention = type.CallingConvention ?? inheritedConvention
		};
	}

	/// <summary>
	/// Serializes one global variable declaration and its foreign attribute metadata.
	/// </summary>
	private static PackageApiGlobal SerializeGlobal(GlobalVariableDeclarationSyntax global)
	{
		var libraryImport = global.Attributes.FirstOrDefault(IsLibraryImportAttribute);
		var importName = FindImportNameAttribute(global.Attributes);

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

	/// <summary>
	/// Projects the public globals of an extern block with the block-level import metadata.
	/// </summary>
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
			var importNameAttribute = FindImportNameAttribute(global.Attributes);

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

	/// <summary>
	/// Reads the string literal bound to a named attribute argument, or the positional argument when
	/// <paramref name="name"/> is <see langword="null"/>.
	/// </summary>
	private static string? ExtractStringArgument(AttributeSyntax attribute, string? name)
	{
		for (var i = 0; i < attribute.Arguments.Count; i++)
		{
			var argumentName = attribute.ArgumentNames.Count > i ? attribute.ArgumentNames[i] : null;
			if (!string.Equals(argumentName, name, StringComparison.Ordinal))
				continue;

			return attribute.Arguments[i] is StringLiteralExpressionSyntax literal ? literal.Value : null;
		}

		return null;
	}

	/// <summary>
	/// Merges API units with identical namespaces and using directives, deduplicating declarations by identity.
	/// </summary>
	private static IReadOnlyList<PackageApiUnit> NormalizeUnits(IReadOnlyList<PackageApiUnit> units)
	{
		return units
			.GroupBy(unit => (
				unit.Namespace,
				FileUsings: string.Join("\u001f", unit.FileUsings),
				NamespaceUsings: string.Join("\u001f", unit.NamespaceUsings)))
			.Select(group => new PackageApiUnit
			{
				Namespace = group.Key.Namespace,
				FileUsings = group.First().FileUsings,
				NamespaceUsings = group.First().NamespaceUsings,
				Functions = group
					.SelectMany(unit => unit.Functions)
					.DistinctBy(function => (
						function.Name,
						GenericParameters: string.Join("\u001f", function.GenericParameters),
						Parameters: string.Join("\u001f", function.Parameters.Select(parameter => parameter.Type)),
						function.Modifier,
						function.IsAssociated))
					.ToArray(),
				Structs = group
					.SelectMany(unit => unit.Structs)
					.DistinctBy(type => type.Name)
					.ToArray(),
				Unions = group
					.SelectMany(unit => unit.Unions)
					.DistinctBy(type => type.Name)
					.ToArray(),
				Enums = group
					.SelectMany(unit => unit.Enums)
					.DistinctBy(type => type.Name)
					.ToArray(),
				Globals = group
					.SelectMany(unit => unit.Globals)
					.DistinctBy(global => global.Name)
					.ToArray(),
				Delegates = group
					.SelectMany(unit => unit.Delegates)
					.DistinctBy(type => type.Name)
					.ToArray()
			})
			.ToArray();
	}

	/// <summary>
	/// Projects the validated stable evidence keys into the declaration-keyed surface used by
	/// imported package units and tooling capture.
	/// </summary>
	public IReadOnlyDictionary<string, string> GetSpecializationEvidenceKeys()
	{
		var result = new Dictionary<string, string>(StringComparer.Ordinal);

		foreach (var entry in SpecializationEvidence)
		{
			result[entry.SymbolKey] = entry.ExternalKey;
		}

		return result;
	}

	/// <summary>
	/// Projects serialized callable defaults back into the stable declaration-scope key used by
	/// tooling capture and package rehydration.
	/// </summary>
	public IReadOnlyDictionary<string, BoundDefaultArgument> GetCallableDefaults()
	{
		var result = new Dictionary<string, BoundDefaultArgument>(StringComparer.Ordinal);

		foreach (var unit in Units)
		{
			foreach (var function in unit.Functions)
			{
				var parameterTypes = function.Parameters
					.Select(parameter => parameter.Type)
					.ToArray();

				for (var index = 0; index < function.Parameters.Count; index++)
				{
					var serialized = function.Parameters[index].Default;
					if (serialized is null)
						continue;

					var bound = serialized.ToBoundArgument();
					if (bound is null)
					{
						var message = $"Invalid default payload for '{function.Name}' parameter {index}.";

						throw InvalidApiMetadata(message);
					}

					result[DefaultArgumentKey(unit.Namespace, function.Name, parameterTypes, index)] = bound;
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Serializes the metadata envelope to UTF-8 JSON.
	/// </summary>
	public byte[] Serialize()
	{
		return JsonSerializer.SerializeToUtf8Bytes(this);
	}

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
					var message = "The API metadata envelope has an invalid or duplicate format identifier.";

					throw InvalidApiMetadata(message);
				}

				hasFormat = true;

				if (!string.Equals(property.Value.GetString(), FormatId, StringComparison.Ordinal))
				{
					var message = $"Unsupported API metadata format '{property.Value.GetString()}'.";

					throw InvalidApiMetadata(message);
				}
			}

			if (!hasFormat)
			{
				throw InvalidApiMetadata("The API metadata format identifier is missing.");
			}

			var api = root.Deserialize<PackageApiMetadata>();
			if (HasInvalidEnvelopeCollections(api))
			{
				var message = "The API metadata envelope contains invalid declaration or layout collections.";

				throw InvalidApiMetadata(message);
			}

			var validatedApi = api!;
			validatedApi.ValidateCallableDefaults();
			validatedApi.ValidateDelegateMetadata();
			validatedApi.ValidateSpecializationEvidence();
			validatedApi.ValidateGenericMetadata();
			var manifestMetadata = PackageMetadata.Read(archive);
			validatedApi.ValidatePublishedTargetBoundaries(manifestMetadata);
			var hasPublishedBoundary = validatedApi.HasPublishedBoundary();
			if (hasPublishedBoundary && manifestMetadata.MetadataSchemaVersion != PackageMetadata.CurrentSchemaVersion)
			{
				var revisionDetail = $"Verified publication metadata requires manifest schema revision {PackageMetadata.CurrentSchemaVersion} but found {manifestMetadata.MetadataSchemaVersion?.ToString() ?? "missing"}. Rebuild the package.";

				throw new PackageException(
					PackageDiagnosticIds.MetadataRevisionMismatch,
					"Package metadata schema revision is missing or incompatible.",
					revisionDetail);
			}

			return validatedApi;
		}
		catch (JsonException exception)
		{
			var message = $"Malformed API metadata: {exception.Message}";

			throw InvalidApiMetadata(message);
		}
	}

	/// <summary>
	/// Checks whether a deserialized envelope lacks any required declaration or layout collection.
	/// </summary>
	private static bool HasInvalidEnvelopeCollections(PackageApiMetadata? api)
	{
		if (api is null)
		{
			return true;
		}

		if (api.Units is null)
		{
			return true;
		}

		if (api.NativeLibraries is null)
		{
			return true;
		}

		if (api.TargetLayouts is null)
		{
			return true;
		}

		return api.SpecializationEvidence is null;
	}

	/// <summary>
	/// Rejects stale or malformed evidence identities before any package declaration consumes them.
	/// </summary>
	internal void ValidateSpecializationEvidence()
	{
		if (EvidenceSchemaVersion != 1)
		{
			var message = $"Unsupported specialization evidence schema version {EvidenceSchemaVersion}; rebuild the package.";

			throw InvalidApiMetadata(message);
		}

		var symbols = new HashSet<string>(StringComparer.Ordinal);

		foreach (var entry in SpecializationEvidence)
		{
			if (entry is null)
				throw InvalidApiMetadata("A specialization evidence entry is null.");

			if (entry.SchemaVersion != 1)
			{
				var message = $"Specialization '{entry.SymbolKey}' uses stale or incompatible evidence schema version {entry.SchemaVersion}.";

				throw InvalidApiMetadata(message);
			}

			if (string.IsNullOrWhiteSpace(entry.SymbolKey))
				throw InvalidApiMetadata("A specialization evidence entry has an empty symbol key.");

			if (!TypeIdentity.TryValidateExternalKey(entry.ExternalKey, out var error))
			{
				var message = $"Specialization '{entry.SymbolKey}' has an invalid external evidence key: {error}";

				throw InvalidApiMetadata(message);
			}

			var isAdded = symbols.Add(entry.SymbolKey);
			if (!isAdded)
			{
				var message = $"Specialization '{entry.SymbolKey}' has duplicate evidence metadata.";

				throw InvalidApiMetadata(message);
			}
		}
	}

	/// <summary>
	/// Reports an incompatible semantic envelope without changing the archive container format.
	/// </summary>
	private static PackageException InvalidApiMetadata(string detail)
	{
		var message = $"Package API metadata is incompatible. Rebuild the package with the current compiler (expected '{FormatId}').";

		return new PackageException(
			PackageDiagnosticIds.LayoutMetadataInvalid,
			message,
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

				var separatorCharacters = new[]
				{
					' ',
					'\t',
					'\r',
					'\n',
					'<',
					'>',
					',',
					'[',
					']'
				};
				var tokens = @delegate.ReturnType.Split(
					separatorCharacters,
					StringSplitOptions.RemoveEmptyEntries);
				if (HasForbiddenReturnShape(@delegate.ReturnType, tokens))
				{
					var message = $"Delegate '{@delegate.Name}' has a forbidden return shape '{@delegate.ReturnType}'.";

					throw InvalidApiMetadata(message);
				}
			}
		}
	}

	/// <summary>
	/// Detects return types that mention reference or slice forms forbidden on the delegate boundary.
	/// </summary>
	private static bool HasForbiddenReturnShape(string returnType, string[] tokens)
	{
		if (tokens.Contains("ref", StringComparer.Ordinal))
		{
			return true;
		}

		if (tokens.Contains("refvar", StringComparer.Ordinal))
		{
			return true;
		}

		return returnType.Contains("[]", StringComparison.Ordinal);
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
						{
							var message = $"Invalid default payload for '{function.Name}' parameter {index}.";

							throw InvalidApiMetadata(message);
						}

						seenDefault = true;
					}
					else if (seenDefault)
					{
						var message = $"Nontrailing default on '{function.Name}'.";

						throw InvalidApiMetadata(message);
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
		return TargetLayouts.Any(HasPublishedBoundaryFacts);
	}

	/// <summary>
	/// Rejects null target layouts while checking whether one carries publication boundary facts.
	/// </summary>
	private static bool HasPublishedBoundaryFacts(PackageApiTargetLayout? layout)
	{
		if (layout is null)
		{
			return false;
		}

		return HasPublicationBoundary(layout);
	}

	/// <summary>
	/// Checks whether one target layout carries any persisted publication boundary fact.
	/// </summary>
	private static bool HasPublicationBoundary(PackageApiTargetLayout layout)
	{
		if (layout.PublicationMode is not null)
		{
			return true;
		}

		if (layout.VerifiedClosureRevision is not null)
		{
			return true;
		}

		if (layout.VerifiedDependencies is not null)
		{
			return true;
		}

		if (layout.RequiresHostedRuntime is not null)
		{
			return true;
		}

		if (layout.VerifiedContractRevision is not null)
		{
			return true;
		}

		if (layout.VerifiedEffectRevision is not null)
		{
			return true;
		}

		if (layout.VerifiedTargetDigest is not null)
		{
			return true;
		}

		if (layout.VerifiedAbiDigest is not null)
		{
			return true;
		}

		if (layout.VerifiedEffectDigest is not null)
		{
			return true;
		}

		if (layout.VerifiedRuntimeDigest is not null)
		{
			return true;
		}

		if (layout.RuntimeRequirements is not null)
		{
			return true;
		}

		return layout.VerifiedEffectSummaries is not null;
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

	/// <summary>
	/// Records one generic declaration signature and rejects conflicting duplicates under the same key.
	/// </summary>
	private static void RecordDeclaration(
		Dictionary<string, string> seen,
		string key,
		string signature,
		string kind,
		string name)
	{
		if (seen.TryGetValue(key, out var existing))
		{
			if (!string.Equals(existing, signature, StringComparison.Ordinal))
			{
				var message = $"Conflicting duplicate generic {kind} declaration '{name}'.";

				throw InvalidApiMetadata(message);
			}
		}

		seen[key] = signature;
	}

	/// <summary>
	/// Validates generic parameter, constraint, and default collections and returns their canonical signature.
	/// </summary>
	private static string ValidateGenericDeclaration(
		string kind,
		string name,
		IReadOnlyList<string>? genericParameters,
		IReadOnlyDictionary<string, List<string>>? constraints,
		IReadOnlyDictionary<string, string>? defaults)
	{
		if (genericParameters is null || constraints is null || defaults is null)
		{
			var message = $"Generic metadata collections are missing on {kind} '{name}'.";

			throw InvalidApiMetadata(message);
		}

		if (genericParameters.Count == 0)
		{
			if (constraints.Count > 0 || defaults.Count > 0)
			{
				var message = $"Non-generic {kind} '{name}' carries generic constraints or defaults.";

				throw InvalidApiMetadata(message);
			}

			return string.Empty;
		}

		var parameters = new HashSet<string>(StringComparer.Ordinal);

		foreach (var parameter in genericParameters)
		{
			if (string.IsNullOrWhiteSpace(parameter))
			{
				var message = $"Generic {kind} '{name}' has an empty parameter name.";

				throw InvalidApiMetadata(message);
			}

			var isAdded = parameters.Add(parameter);
			if (!isAdded)
			{
				var message = $"Generic {kind} '{name}' has duplicate parameter '{parameter}'.";

				throw InvalidApiMetadata(message);
			}
		}

		foreach (var (parameter, bounds) in constraints)
		{
			if (!parameters.Contains(parameter))
			{
				var message = $"Generic {kind} '{name}' constrains unknown parameter '{parameter}'.";

				throw InvalidApiMetadata(message);
			}

			if (bounds is null || bounds.Count == 0 || bounds.Any(string.IsNullOrWhiteSpace))
			{
				var message = $"Generic {kind} '{name}' has an invalid constraint list for '{parameter}'.";

				throw InvalidApiMetadata(message);
			}
		}

		foreach (var (parameter, value) in defaults)
		{
			if (!parameters.Contains(parameter))
			{
				var message = $"Generic {kind} '{name}' defaults unknown parameter '{parameter}'.";

				throw InvalidApiMetadata(message);
			}

			if (string.IsNullOrWhiteSpace(value))
			{
				var message = $"Generic {kind} '{name}' has an empty default for '{parameter}'.";

				throw InvalidApiMetadata(message);
			}
		}

		var constraintText = string.Join(
			"\u001d",
			constraints
				.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.Select(pair => $"{pair.Key}={string.Join(",", pair.Value)}"));
		var defaultText = string.Join(
			"\u001d",
			defaults
				.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.Select(pair => $"{pair.Key}={pair.Value}"));

		return $"{string.Join(",", genericParameters)}|{constraintText}|{defaultText}";
	}

	/// <summary>
	/// Rehydrates the serialized API declarations as synthetic compilation units for a consumer.
	/// </summary>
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
				type.Fields
					.Select(field => new StructFieldSyntax(span, field.Type, field.Name, field.Visibility))
					.ToArray(),
				type.EmbeddedType,
				CreateAttributes(type.Attributes, span),
				Visibility.Public,
				type.GenericParameterDefaults,
				type.GenericParameterConstraints)));

			members.AddRange(availableUnions.Select(type => (SyntaxNode)new UnionDeclarationSyntax(
				span,
				type.Name,
				type.GenericParameters,
				type.Fields
					.Select(field => new UnionFieldSyntax(span, field.Type, field.Name, field.Visibility))
					.ToArray(),
				CreateAttributes(type.Attributes, span),
				Visibility.Public,
				type.GenericParameterDefaults,
				isUnsafe: type.IsUnsafe,
				genericParameterConstraints: type.GenericParameterConstraints)));

			members.AddRange(unit.Enums.Select(type => (SyntaxNode)new EnumDeclarationSyntax(
				span,
				type.Name,
				type.StorageType,
				type.Variants
					.Select(variant => new EnumVariantDeclarationSyntax(span, variant.Name, CreateEnumValue(variant, span)))
					.ToArray(),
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
							ImportedDefault = CreateImportedDefault(parameter.Default)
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
					type.Parameters
						.Select(parameter => new ParameterSyntax(span, parameter.Type, parameter.Name))
						.ToArray(),
					visibility: Visibility.Public,
					isNative: type.IsNative,
					callingConvention: type.CallingConvention)));

			var fileUsings = unit.FileUsings
				.Select(namespaceName => new UsingDirectiveSyntax(span, namespaceName))
				.ToArray();
			NamespaceDeclarationSyntax? namespaceDeclaration = null;
			IReadOnlyList<SyntaxNode> topLevelMembers = members;

			if (!string.IsNullOrWhiteSpace(unit.Namespace))
			{
				var namespaceUsings = unit.NamespaceUsings
					.Select(namespaceName => new UsingDirectiveSyntax(span, namespaceName))
					.ToArray();
				namespaceDeclaration = new NamespaceDeclarationSyntax(span, unit.Namespace!, namespaceUsings, members);
				topLevelMembers = [];
			}

			result.Add(new CompilationUnitSyntax(span, context, fileUsings, namespaceDeclaration, topLevelMembers));
		}

		return result;
	}

	/// <summary>
	/// Rebuilds the imported default contract for a rehydrated parameter, preserving enum identity facts.
	/// </summary>
	private static ImportedDefaultContract? CreateImportedDefault(PackageApiParameterDefault? parameterDefault)
	{
		if (parameterDefault is not { } defaultValue)
		{
			return null;
		}

		string? nativeIntegerValue = null;

		if (defaultValue.Kind == nameof(BoundDefaultArgumentKind.Integer))
		{
			if (defaultValue.TypeName is ("nint" or "nuint"))
			{
				nativeIntegerValue = defaultValue.Value;
			}
		}

		return new ImportedDefaultContract(defaultValue.TypeName, nativeIntegerValue)
		{
			EnumIdentity = defaultValue.EnumIdentity,
			EnumBits = defaultValue.EnumBits
		};
	}

	/// <summary>
	/// Reconstructs one global declaration with its foreign import attributes.
	/// </summary>
	private static GlobalVariableDeclarationSyntax CreateGlobalDeclaration(PackageApiGlobal global, TextSpan span)
	{
		var attributes = new List<AttributeSyntax>();

		if (global.IsForeign && !string.IsNullOrWhiteSpace(global.LibraryName))
		{
			var arguments = new List<ExpressionSyntax>
			{
				new StringLiteralExpressionSyntax(span, global.LibraryName!)
			};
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

	/// <summary>
	/// Appends one optional named string argument to parallel attribute argument lists.
	/// </summary>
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
		return attributes.Any(attribute => IsCallableAttribute(attribute, name));
	}

	/// <summary>
	/// Checks one attribute against a required callable assertion name.
	/// </summary>
	private static bool IsCallableAttribute(AttributeSyntax attribute, string name)
	{
		var simpleName = attribute.Name[(attribute.Name.LastIndexOf('.') + 1)..];

		if (attribute.Arguments.Count != 0)
		{
			return false;
		}

		if (simpleName == name)
		{
			return true;
		}

		return simpleName == name + "Attribute";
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
		{
			attributes.Add(new AttributeSyntax(span, "UnsafeBody", []));
		}

		if (function.HasExplicitNoAlias)
		{
			attributes.Add(new AttributeSyntax(span, "NoAlias", []));
		}

		return attributes;
	}

	/// <summary>
	/// Returns the names of attributes serialized with zero arguments.
	/// </summary>
	private static IReadOnlyList<string> SerializableAttributeNames(IReadOnlyList<AttributeSyntax> attributes)
	{
		return attributes
			.Where(attribute => attribute.Arguments.Count == 0)
			.Select(attribute => attribute.Name)
			.ToArray();
	}

	/// <summary>
	/// Rebuilds zero-argument attribute declarations from their serialized names.
	/// </summary>
	private static IReadOnlyList<AttributeSyntax> CreateAttributes(IReadOnlyList<string> names, TextSpan span)
	{
		return names
			.Select(name => new AttributeSyntax(span, name, []))
			.ToArray();
	}

	/// <summary>
	/// Serializes one enum variant and its constant expression tree.
	/// </summary>
	private static PackageApiEnumVariant SerializeVariant(EnumVariantDeclarationSyntax variant)
	{
		return new PackageApiEnumVariant
		{
			Name = variant.Name,
			Value = SerializeEnumExpression(variant.Value)
		};
	}

	/// <summary>
	/// Serializes an enum constant expression tree whose leaves must be integer literals or identifiers.
	/// </summary>
	private static PackageApiEnumExpression? SerializeEnumExpression(ExpressionSyntax? expression)
	{
		return expression switch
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
			_ => throw CreateUnsupportedEnumExpressionException(expression)
		};
	}

	/// <summary>
	/// Creates the diagnostic exception for an enum constant expression outside the serializable forms.
	/// </summary>
	private static PackageException CreateUnsupportedEnumExpressionException(ExpressionSyntax expression)
	{
		var detail = $"Public enum metadata currently supports integer, identifier, unary, and binary constant expressions; found {expression.Kind}.";

		return new PackageException(
			"PACKAGE_API",
			"Unsupported public enum constant expression.",
			detail);
	}

	/// <summary>
	/// Rehydrates one enum variant constant expression into a fresh syntax expression.
	/// </summary>
	private static ExpressionSyntax? CreateEnumValue(PackageApiEnumVariant variant, TextSpan span)
	{
		return CreateEnumExpression(variant.Value, span);
	}

	/// <summary>
	/// Rehydrates a serialized enum constant expression tree into syntax nodes.
	/// </summary>
	private static ExpressionSyntax? CreateEnumExpression(PackageApiEnumExpression? expression, TextSpan span)
	{
		if (expression is null)
			return null;

		return expression.Kind switch
		{
			"integer" when expression.IntegerValue is not null => new IntegerLiteralExpressionSyntax(
				span,
				expression.IntegerValue.Value,
				expression.IntegerType),
			"identifier" when !string.IsNullOrWhiteSpace(expression.Identifier) => new IdentifierExpressionSyntax(
				span,
				expression.Identifier!),
			"unary" when expression.Left is not null => new UnaryExpressionSyntax(
				span,
				expression.Operator ?? string.Empty,
				CreateEnumExpression(expression.Left, span)!),
			"binary" when expression.Left is not null && expression.Right is not null => new BinaryExpressionSyntax(
				span,
				CreateEnumExpression(expression.Left, span)!,
				expression.Operator ?? string.Empty,
				CreateEnumExpression(expression.Right, span)!),
			_ => throw new PackageException("PACKAGE_API", "Malformed public enum metadata.")
		};
	}
}

/// <summary>
/// Synthetic namespace-level API unit exported by a package.
/// </summary>
public sealed class PackageApiUnit
{
	/// <summary>
	/// Namespace enclosing the declarations, or null for the global namespace.
	/// </summary>
	public string? Namespace { get; init; }

	/// <summary>
	/// File-scoped using namespaces imported by this unit.
	/// </summary>
	public IReadOnlyList<string> FileUsings { get; init; } = [];

	/// <summary>
	/// Namespace-scoped using namespaces imported by this unit.
	/// </summary>
	public IReadOnlyList<string> NamespaceUsings { get; init; } = [];

	/// <summary>
	/// Exported function declarations in this unit.
	/// </summary>
	public IReadOnlyList<PackageApiFunction> Functions { get; init; } = [];

	/// <summary>
	/// Exported struct declarations in this unit.
	/// </summary>
	public IReadOnlyList<PackageApiStruct> Structs { get; init; } = [];

	/// <summary>
	/// Exported union declarations in this unit.
	/// </summary>
	public IReadOnlyList<PackageApiUnion> Unions { get; init; } = [];

	/// <summary>
	/// Exported enum declarations in this unit.
	/// </summary>
	public IReadOnlyList<PackageApiEnum> Enums { get; init; } = [];

	/// <summary>
	/// Exported global declarations in this unit.
	/// </summary>
	public IReadOnlyList<PackageApiGlobal> Globals { get; init; } = [];

	/// <summary>
	/// Exported delegate declarations in this unit.
	/// </summary>
	public IReadOnlyList<PackageApiDelegate> Delegates { get; init; } = [];
}

/// <summary>
/// Serialized declaration metadata for one exported function.
/// </summary>
public sealed class PackageApiFunction
{
	/// <summary>
	/// Source name of the function.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Source spelling of the return type.
	/// </summary>
	public string ReturnType { get; init; } = "void";

	/// <summary>
	/// Generic parameter names in declaration order.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; init; } = [];

	/// <summary>
	/// Parameters in declaration order with their default contracts.
	/// </summary>
	public IReadOnlyList<PackageApiParameter> Parameters { get; init; } = [];

	/// <summary>
	/// Optional safety tier modifier attached to the declaration.
	/// </summary>
	public SafetyTier? Modifier { get; init; }

	/// <summary>
	/// Explicit programmer assertion on the callable, not inferred alias evidence.
	/// </summary>
	public bool HasExplicitNoAlias { get; init; }

	/// <summary>
	/// Retains the source-level unsafe body tier independently of caller obligations.
	/// </summary>
	public bool HasUnsafeBody { get; init; }

	/// <summary>
	/// Generic parameter constraints keyed by generic parameter name.
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; init; } = new Dictionary<string, List<string>>();

	/// <summary>
	/// Generic parameter defaults keyed by generic parameter name.
	/// </summary>
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// True when the source declaration was a receiverless associated function (leading dot).
	/// Preserved so the API surface round-trips the callable kind instead of silently turning an
	/// associated function into a receiver-backed extension method on reload.
	/// </summary>
	public bool IsAssociated { get; init; }
}

/// <summary>
/// Serialized declaration metadata for one exported struct.
/// </summary>
public sealed class PackageApiStruct
{
	/// <summary>
	/// Source name of the struct.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Generic parameter names in declaration order.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; init; } = [];

	/// <summary>
	/// Optional embedded type spelling.
	/// </summary>
	public string? EmbeddedType { get; init; }

	/// <summary>
	/// Serialized zero-argument attribute names applied to the struct.
	/// </summary>
	public IReadOnlyList<string> Attributes { get; init; } = [];

	/// <summary>
	/// Struct fields in declaration order.
	/// </summary>
	public IReadOnlyList<PackageApiStructField> Fields { get; init; } = [];

	/// <summary>
	/// Generic parameter constraints keyed by generic parameter name.
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; init; } = new Dictionary<string, List<string>>();

	/// <summary>
	/// Generic parameter defaults keyed by generic parameter name.
	/// </summary>
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// The producer's type-level defaultability proof for this (non-generic) struct.
	/// Null means the producer emitted no proof; consumers must treat the type as
	/// <see cref="PackageApiDefaultability.Unverified"/> rather than assuming eligibility.
	/// </summary>
	public PackageApiDefaultability? Defaultability { get; init; }
}

/// <summary>
/// Serialized declaration metadata for one exported union.
/// </summary>
public sealed class PackageApiUnion
{
	/// <summary>
	/// Source name of the union.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Generic parameter names in declaration order.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; init; } = [];

	/// <summary>
	/// Indicates whether the union type is declared unsafe.
	/// </summary>
	public bool IsUnsafe { get; init; }

	/// <summary>
	/// Serialized zero-argument attribute names applied to the union.
	/// </summary>
	public IReadOnlyList<string> Attributes { get; init; } = [];

	/// <summary>
	/// Union fields in declaration order.
	/// </summary>
	public IReadOnlyList<PackageApiUnionField> Fields { get; init; } = [];

	/// <summary>
	/// Generic parameter constraints keyed by generic parameter name.
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; init; } = new Dictionary<string, List<string>>();

	/// <summary>
	/// Generic parameter defaults keyed by generic parameter name.
	/// </summary>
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
	/// <summary>
	/// State value marking the type as proven eligible for the defaultability contract.
	/// </summary>
	public const string Eligible = "Eligible";

	/// <summary>
	/// State value marking the type as proven ineligible for defaultability.
	/// </summary>
	public const string Ineligible = "Ineligible";

	/// <summary>
	/// State value marking the absence of a producer proof; consumers fail closed.
	/// </summary>
	public const string Unverified = "Unverified";

	/// <summary>
	/// Serialized state name of the proof.
	/// </summary>
	public string State { get; init; } = Unverified;

	/// <summary>
	/// Producer-provided reason when the proof is not eligible.
	/// </summary>
	public string? Reason { get; init; }

	/// <summary>
	/// Producer target triple the proof was computed for.
	/// </summary>
	public string? Target { get; init; }

	/// <summary>
	/// Digest of the producer-side type shape (fields, modifiers, embedded type).
	/// </summary>
	public string? Fingerprint { get; init; }
}

/// <summary>
/// Serialized declaration metadata for one exported enum.
/// </summary>
public sealed class PackageApiEnum
{
	/// <summary>
	/// Source name of the enum.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Optional source storage type spelling.
	/// </summary>
	public string? StorageType { get; init; }

	/// <summary>
	/// Serialized zero-argument attribute names applied to the enum.
	/// </summary>
	public IReadOnlyList<string> Attributes { get; init; } = [];

	/// <summary>
	/// Enum variants in declaration order.
	/// </summary>
	public IReadOnlyList<PackageApiEnumVariant> Variants { get; init; } = [];
}

/// <summary>
/// Serialized declaration metadata for one exported global variable.
/// </summary>
public sealed class PackageApiGlobal
{
	/// <summary>
	/// Source name of the global variable.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Source spelling of the global's type.
	/// </summary>
	public string Type { get; init; } = string.Empty;

	/// <summary>
	/// Indicates whether the global may be reassigned.
	/// </summary>
	public bool IsMutable { get; init; }

	/// <summary>
	/// Indicates whether the global is a foreign declaration.
	/// </summary>
	public bool IsForeign { get; init; }

	/// <summary>
	/// Optional native calling convention spelling.
	/// </summary>
	public string? CallingConvention { get; init; }

	/// <summary>
	/// Optional imported symbol name overriding the source name.
	/// </summary>
	public string? ImportName { get; init; }

	/// <summary>
	/// Optional native library name for foreign globals.
	/// </summary>
	public string? LibraryName { get; init; }

	/// <summary>
	/// Optional Windows-specific library path.
	/// </summary>
	public string? WinPath { get; init; }

	/// <summary>
	/// Optional Linux-specific library path.
	/// </summary>
	public string? LinuxPath { get; init; }

	/// <summary>
	/// Optional macOS-specific library path.
	/// </summary>
	public string? MacPath { get; init; }
}

/// <summary>
/// Serialized declaration metadata for one exported delegate.
/// </summary>
public sealed class PackageApiDelegate
{
	/// <summary>
	/// Source name of the delegate.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Source spelling of the delegate return type.
	/// </summary>
	public string ReturnType { get; init; } = "void";

	/// <summary>
	/// Delegate parameters in declaration order.
	/// </summary>
	public IReadOnlyList<PackageApiParameter> Parameters { get; init; } = [];

	/// <summary>
	/// Indicates whether the delegate crosses the native ABI boundary.
	/// </summary>
	public bool IsNative { get; init; }

	/// <summary>
	/// Optional native calling convention spelling.
	/// </summary>
	public string? CallingConvention { get; init; }
}

/// <summary>
/// Serialized metadata for one enum variant and its constant value.
/// </summary>
public sealed class PackageApiEnumVariant
{
	/// <summary>
	/// Source name of the variant.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Serialized constant expression tree for the variant value.
	/// </summary>
	public PackageApiEnumExpression? Value { get; init; }
}

/// <summary>
/// Serialized node of an enum constant expression tree.
/// </summary>
public sealed class PackageApiEnumExpression
{
	/// <summary>
	/// Expression kind discriminator: integer, identifier, unary, or binary.
	/// </summary>
	public string Kind { get; init; } = string.Empty;

	/// <summary>
	/// Integer literal value when <see cref="Kind"/> is integer.
	/// </summary>
	public ulong? IntegerValue { get; init; }

	/// <summary>
	/// Optional integer literal type spelling.
	/// </summary>
	public string? IntegerType { get; init; }

	/// <summary>
	/// Identifier name when <see cref="Kind"/> is identifier.
	/// </summary>
	public string? Identifier { get; init; }

	/// <summary>
	/// Unary or binary operator spelling for operator expressions.
	/// </summary>
	public string? Operator { get; init; }

	/// <summary>
	/// Left operand for unary or binary expressions.
	/// </summary>
	public PackageApiEnumExpression? Left { get; init; }

	/// <summary>
	/// Right operand for binary expressions.
	/// </summary>
	public PackageApiEnumExpression? Right { get; init; }
}

/// <summary>
/// Serialized metadata for one struct field.
/// </summary>
/// <param name="Type">
/// Source spelling of the field type.
/// </param>
/// <param name="Name">
/// Source name of the field.
/// </param>
/// <param name="Visibility">
/// Declared visibility of the field.
/// </param>
public sealed record PackageApiStructField(string Type, string Name, Visibility Visibility);

/// <summary>
/// Serialized metadata for one union field.
/// </summary>
/// <param name="Type">
/// Source spelling of the field type.
/// </param>
/// <param name="Name">
/// Source name of the field.
/// </param>
/// <param name="Visibility">
/// Declared visibility of the field.
/// </param>
public sealed record PackageApiUnionField(string Type, string Name, Visibility Visibility);

/// <summary>
/// Serialized metadata for one callable parameter.
/// </summary>
/// <param name="Type">
/// Source spelling of the parameter type.
/// </param>
/// <param name="Name">
/// Source name of the parameter.
/// </param>
/// <param name="Default">
/// Optional serialized default contract for the parameter.
/// </param>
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
/// <param name="Kind">
/// Name of the bound default argument kind.
/// </param>
/// <param name="TypeName">
/// Declared type spelling of the default value.
/// </param>
/// <param name="Value">
/// Serialized textual value of the default.
/// </param>
/// <param name="EnumTypeName">
/// Optional enum type name when the default selects an enum variant.
/// </param>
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

	/// <summary>
	/// Exact bit payload for the selected enum variant when supplied by the producer.
	/// </summary>
	public string? EnumBits { get; init; }

	/// <summary>
	/// Converts a bound default argument into its serialized package form.
	/// </summary>
	public static PackageApiParameterDefault? From(BoundDefaultArgument? argument)
	{
		if (argument is null)
			return null;

		return new PackageApiParameterDefault(
			argument.Kind.ToString(),
			argument.TypeName,
			argument.Value,
			argument.EnumTypeName)
		{
			FloatingBits = argument.FloatingBits,
			EnumIdentity = argument.EnumIdentity,
			EnumBits = argument.EnumBits
		};
	}

	/// <summary>
	/// Rebuilds the validated bound default argument, or returns null when the payload is malformed.
	/// </summary>
	public BoundDefaultArgument? ToBoundArgument()
	{
		if (!Enum.TryParse<BoundDefaultArgumentKind>(Kind, ignoreCase: false, out var kind))
		{
			return null;
		}

		if (!Enum.IsDefined(kind))
		{
			return null;
		}

		var bound = new BoundDefaultArgument(kind, TypeName, Value, EnumTypeName)
		{
			FloatingBits = FloatingBits,
			EnumIdentity = EnumIdentity,
			EnumBits = EnumBits
		};
		if (bound.HasValidPayload())
		{
			return bound;
		}

		return null;
	}
}
