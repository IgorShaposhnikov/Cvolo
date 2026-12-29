using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// A verified, host-specific package artifact extracted from the local cache for linking.
/// Sector 3 bitcode is the Phase 4 build input. Sector 2 is retained when present for
/// future AOT/release paths but is not the primary dependency input for normal builds.
/// </summary>
/// <param name="PackageId">
/// The package identifier recorded in the lock file.
/// </param>
/// <param name="Version">
/// The resolved package version recorded in the lock file.
/// </param>
/// <param name="NativeObjectPath">
/// The verified Sector 2 native object path, or <see langword="null"/> when absent.
/// </param>
/// <param name="BitcodePath">
/// The verified Sector 3 bitcode path, or <see langword="null"/> for non-implementation imports.
/// </param>
/// <param name="ApiMetadata">
/// The validated package API metadata used for rehydration.
/// </param>
/// <param name="NativeLibraries">
/// The native-library requirements declared by the package API metadata.
/// </param>
/// <param name="TemplateUnits">
/// The source-backed template units parsed from Sector 5.
/// </param>
/// <param name="SourceFallbackUnits">
/// The source units retained for legacy source fallback.
/// </param>
/// <param name="UsesSourceFallback">
/// Whether the artifact relies on source fallback instead of a compiled slice.
/// </param>
/// <param name="SourceFiles">
/// The optional source files extracted for source-backed templates.
/// </param>
/// <param name="StructLayouts">
/// The optional producer-authored struct layout plans keyed by canonical type name.
/// </param>
/// <param name="ArtifactFingerprint">
/// The archive fingerprint captured when the artifact was extracted.
/// </param>
public sealed record ResolvedPackageArtifacts(
	string PackageId,
	string Version,
	string? NativeObjectPath,
	string? BitcodePath,
	PackageApiMetadata ApiMetadata,
	IReadOnlyList<NativeLibraryInfo> NativeLibraries,
	IReadOnlyList<Cvolo.Core.AST.Base.CompilationUnitSyntax> TemplateUnits,
	IReadOnlyList<Cvolo.Core.AST.Base.CompilationUnitSyntax> SourceFallbackUnits,
	bool UsesSourceFallback,
	IReadOnlyList<PackageSourceFile>? SourceFiles = null,
	IReadOnlyDictionary<string, StructLayoutPlan>? StructLayouts = null,
	string? ArtifactFingerprint = null)
{
	/// <summary>
	/// Producer-authored authoritative layouts for imported public unions.
	/// </summary>
	public IReadOnlyDictionary<string, UnionLayoutPlan>? UnionLayouts { get; init; }

	/// <summary>
	/// The implementation target triple captured during extraction, when available.
	/// </summary>
	internal string? ImplementationTriple { get; init; }

	/// <summary>
	/// The implementation pointer width in bytes captured during extraction, when available.
	/// </summary>
	internal int? ImplementationPointerBytes { get; init; }

	/// <summary>
	/// SHA-256 of the selected Sector 3 range in the verified archive,
	/// not of an arbitrary file already present in the extraction cache.
	/// </summary>
	public string? BitcodeFingerprint { get; internal init; }

	/// <summary>
	/// The archive-issued authorization receipt bound to the selected implementation.
	/// </summary>
	internal PackageArtifactAuthorization? Authorization { get; init; }

	/// <summary>
	/// Registers the selected implementation and the archive-issued ABI
	/// interface. A copied artifact cannot substitute metadata or identity.
	/// </summary>
	/// <param name="context">
	/// The binding context that receives the authorized package interface.
	/// </param>
	public void RegisterImplementation(BindingContext context)
	{
		if (GetImplementationInput() is not { } input)
			return;

		ValidateArchiveInterface(input);
		GetVerifiedBitcodePath();
		context.RegisterAuthorizedPackage(Authorization!);
	}

	/// <summary>
	/// The final link adapter must reject metadata substituted after
	/// the archive was selected, including its native-library requirements.
	/// </summary>
	/// <param name="input">
	/// The selected implementation input being validated.
	/// </param>
	internal void ValidateArchiveInterface(PackageImplementationInput input)
	{
		if (IsArchiveInterfaceValid(input))
			return;

		var message = $"Package '{PackageId}@{Version}' has no matching archive interface receipt.";

		throw new PackageException(PackageDiagnosticIds.ExtractedArtifactMismatch, message);
	}

	/// <summary>
	/// Checks the archive-issued receipt against the selected implementation metadata and native libraries.
	/// </summary>
	/// <param name="input">
	/// The selected implementation input being validated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the receipt matches the current metadata; otherwise <see langword="false"/>.
	/// </returns>
	private bool IsArchiveInterfaceValid(PackageImplementationInput input)
	{
		if (Authorization is not { } authorization)
			return false;

		if (authorization.Input != input)
			return false;

		var apiFingerprint = Convert.ToHexStringLower(SHA256.HashData(ApiMetadata.Serialize()));
		if (authorization.ApiFingerprint != apiFingerprint)
			return false;

		if (!Enumerable.SequenceEqual<NativeLibraryInfo>(NativeLibraries, ApiMetadata.NativeLibraries))
			return false;

		return true;
	}

	/// <summary>
	/// Captures the archive-issued authorization receipt for a verified package implementation.
	/// </summary>
	/// <param name="packageId">
	/// The package identifier.
	/// </param>
	/// <param name="version">
	/// The resolved package version.
	/// </param>
	/// <param name="archiveFingerprint">
	/// The verified archive fingerprint.
	/// </param>
	/// <param name="bitcodeFingerprint">
	/// The SHA-256 digest of the selected Sector 3 bitcode range.
	/// </param>
	/// <param name="triple">
	/// The selected target triple.
	/// </param>
	/// <param name="api">
	/// The verified package API metadata.
	/// </param>
	/// <param name="pointerBytes">
	/// The selected pointer width in bytes, or <see langword="null"/> to use the host pointer width.
	/// </param>
	/// <returns>
	/// The authorization receipt bound to the implementation input.
	/// </returns>
	internal static PackageArtifactAuthorization CaptureAuthorization(
		string packageId,
		string version,
		string archiveFingerprint,
		string bitcodeFingerprint,
		string triple,
		PackageApiMetadata api,
		int? pointerBytes = null)
	{
		var effectivePointerBytes = pointerBytes ?? IntPtr.Size;
		var input = new PackageImplementationInput(packageId, version, archiveFingerprint, bitcodeFingerprint, triple, effectivePointerBytes);
		var contracts = api.GetAbiContracts(triple, effectivePointerBytes) ?? new Dictionary<string, string>();
		var plainCallableKeys = api.Units
			.SelectMany(SelectPlainCallableKeys);
		var layouts = api.ResolveStructLayouts(triple, effectivePointerBytes);
		_ = api.ResolveUnionLayouts(triple, effectivePointerBytes);
		var structures = new Dictionary<string, PackageStructInterface>(StringComparer.Ordinal);

		foreach (var unit in api.Units)
		{
			foreach (var structure in unit.Structs)
			{
				if (IsUnsupportedStructInterface(structure))
					continue;

				var name = string.IsNullOrEmpty(unit.Namespace) ? structure.Name : unit.Namespace + "." + structure.Name;
				if (!layouts.TryGetValue(name, out var layout))
					continue;

				var certificate = structure.Defaultability is { } value
					? new ImportedDefaultCertificate(value.State, value.Reason, value.Fingerprint)
					: null;
				structures.Add(name, new PackageStructInterface(
					PackageApiMetadata.ComputeStructFingerprint(structure.Name, structure.EmbeddedType, structure.Fields, structure.Attributes),
					layout.Fingerprint,
					layout.CanonicalIdentity,
					certificate));
			}
		}

		var slice = api.TargetLayouts.SingleOrDefault(entry => entry.Target == triple && entry.PointerBytes == effectivePointerBytes);
		slice?.ValidateVerifiedClosure();
		var apiUnitFingerprints = api.CreateCompilationUnits(packageId, version)
			.Concat(api.CreateCompilationUnits(packageId, version, skipGenericTemplates: true))
			.Select(PackageApiUnitContract.Fingerprint)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
		var apiFingerprint = Convert.ToHexStringLower(SHA256.HashData(api.Serialize()));
		var deferredSdkContracts = slice?.DeferredSdkContracts;
		var verifiedDependencies = slice?.VerifiedDependencies;
		var requiresHostedRuntime = slice?.RequiresHostedRuntime;
		var effectSummaries = slice?.VerifiedEffectSummaries?
			.Select(summary => new PackageEffectSummaryTrustRecord(
				summary.RecordVersion,
				summary.SubjectImplementation,
				summary.SubjectRevision,
				summary.EffectiveSignature,
				new EffectArtifactIdentity(
					summary.PackageId,
					summary.Version,
					summary.ArchiveFingerprint,
					summary.BitcodeFingerprint,
					summary.TargetTriple,
					summary.PointerBytes),
				summary.AbiRevision,
				summary.EffectSchemaRevision,
				summary.SemanticPolicyRevision,
				summary.TrustAuthority,
				summary.ProofDigest,
				summary.OutcomesExhaustive,
				[.. summary.Outcomes],
				summary.Dependencies
					.Select(dependency => new EffectDependencyRecord(
						dependency.PackageId,
						dependency.Version,
						dependency.ArchiveFingerprint,
						dependency.BitcodeFingerprint,
						dependency.TargetTriple,
						dependency.PointerBytes,
						dependency.ImplementationRevision,
						dependency.EffectSchemaRevision))
					.ToImmutableArray()))
			.ToArray();

		return new PackageArtifactAuthorization(
			input,
			apiFingerprint,
			contracts,
			plainCallableKeys,
			structures,
			deferredSdkContracts,
			verifiedDependencies,
			requiresHostedRuntime,
			effectSummaries,
			apiUnitFingerprints,
			CaptureRuntimeRequirements(packageId, triple, effectivePointerBytes, slice));
	}

	/// <summary>
	/// Projects the plain callable ABI contract keys of all eligible functions in one API unit.
	/// </summary>
	/// <param name="unit">
	/// The package API unit to inspect.
	/// </param>
	/// <returns>
	/// The callable ABI contract keys contributed by the unit's plain functions.
	/// </returns>
	private static IEnumerable<string> SelectPlainCallableKeys(PackageApiUnit unit)
	{
		return unit.Functions
			.Where(IsPlainCallableFunction)
			.Select(function => BindingContext.CallableAbiContractKey(
				unit.Namespace,
				function.Name,
				function.Parameters.Select(parameter => parameter.Type)));
	}

	/// <summary>
	/// Checks whether a function is eligible to contribute a plain callable ABI contract key.
	/// </summary>
	/// <param name="function">
	/// The package API function to test.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the function has no generic, associated, unsafe, or no-alias qualifiers.
	/// </returns>
	private static bool IsPlainCallableFunction(PackageApiFunction function)
	{
		if (function.GenericParameters.Count != 0)
			return false;

		if (function.Modifier is not (null or SafetyTier.Safe))
			return false;

		if (function.IsAssociated)
			return false;

		if (function.HasUnsafeBody)
			return false;

		if (function.HasExplicitNoAlias)
			return false;

		return function.Parameters.All(parameter => parameter.Default is null && !parameter.HasExplicitNoAlias);
	}

	/// <summary>
	/// Checks whether a struct declaration is excluded from the captured public struct interface set.
	/// </summary>
	/// <param name="structure">
	/// The package API struct to test.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the struct is generic, embedded, or uses a non-sequential layout attribute.
	/// </returns>
	private static bool IsUnsupportedStructInterface(PackageApiStruct structure)
	{
		if (structure.GenericParameters.Count != 0)
			return true;

		if (structure.EmbeddedType is not null)
			return true;

		return structure.Attributes.Any(attribute => attribute != "SequentialLayout");
	}

	/// <summary>
	/// Maps persisted producer hook requirements without selecting any
	/// provider. Legacy slices that only asserted hosted runtime demand keep
	/// a conservative allocator, deallocator, and panic demand.
	/// </summary>
	/// <param name="packageId">
	/// The package identifier used for legacy requirement origins.
	/// </param>
	/// <param name="triple">
	/// The selected target triple.
	/// </param>
	/// <param name="pointerBytes">
	/// The selected pointer width in bytes.
	/// </param>
	/// <param name="slice">
	/// The optional published target layout slice.
	/// </param>
	/// <returns>
	/// The runtime requirements to record, or <see langword="null"/> when none are needed.
	/// </returns>
	private static Cvolo.Analysis.Link.RuntimeRequirement[]? CaptureRuntimeRequirements(
		string packageId,
		string triple,
		int pointerBytes,
		PackageApiTargetLayout? slice)
	{
		if (slice?.RuntimeRequirements is { } requirements)
		{
			return requirements
				.Select(requirement => new Cvolo.Analysis.Link.RuntimeRequirement(
					Enum.Parse<Cvolo.Analysis.Link.RuntimeHookFamily>(requirement.Family, ignoreCase: false),
					requirement.ContractRevision,
					requirement.SignatureAbiKey,
					requirement.TargetCompatibility,
					requirement.OriginBodyOrArtifact,
					requirement.RequiredSymbolIdentity)
				{
					RequiredHookImports = System.Collections.Immutable.ImmutableArray.CreateRange(requirement.RequiredHookImports ?? []),
					RequiredTypeIdentities = System.Collections.Immutable.ImmutableArray.CreateRange(requirement.RequiredTypeIdentities ?? [])
				})
				.ToArray();
		}

		if (slice?.RequiresHostedRuntime != true)
			return null;

		var origin = $"legacy-package:{packageId}:{triple}/{pointerBytes}";

		return Cvolo.Analysis.Link.RuntimeRequirementCollector.FromSignals(
			origin,
			triple + "/" + pointerBytes,
			pointerBytes,
			requiresAllocator: true,
			requiresDeallocator: true,
			requiresPanic: true)
			.ToArray();
	}

	/// <summary>
	/// Identifies the selected host implementation independently of its
	/// extraction path. API-only and source-backed inputs have no bitcode receipt.
	/// </summary>
	/// <returns>
	/// The implementation input, or <see langword="null"/> when no bitcode implementation exists.
	/// </returns>
	public PackageImplementationInput? GetImplementationInput()
	{
		if (BitcodePath is null)
			return null;

		if (string.IsNullOrEmpty(ArtifactFingerprint) || string.IsNullOrEmpty(BitcodeFingerprint))
		{
			var message = $"Package '{PackageId}@{Version}' has no verified implementation identity.";

			throw new PackageException(PackageDiagnosticIds.ExtractedArtifactMismatch, message, BitcodePath);
		}

		return new PackageImplementationInput(PackageId, Version, ArtifactFingerprint, BitcodeFingerprint, ImplementationTriple ?? TargetTriple.HostTriple(), ImplementationPointerBytes ?? IntPtr.Size);
	}

	/// <summary>
	/// SHA-256 of the selected Sector 2 range in the verified archive.
	/// </summary>
	public string? NativeObjectFingerprint { get; internal init; }

	/// <summary>
	/// Rechecks the selected native implementation before consumption.
	/// </summary>
	/// <returns>
	/// The verified native object path, or <see langword="null"/> when no native object exists.
	/// </returns>
	public string? GetVerifiedNativeObjectPath()
	{
		if (NativeObjectPath is null)
			return null;

		VerifiedPackageSlice.Validate(NativeObjectPath, NativeObjectFingerprint, PackageId, Version, "Sector 2 native object");

		return NativeObjectPath;
	}

	/// <summary>
	/// Rechecks the actual linker input at the consumer boundary.
	/// Source-backed and declaration-only imports have no bitcode input.
	/// </summary>
	/// <returns>
	/// The verified bitcode path, or <see langword="null"/> when no bitcode input exists.
	/// </returns>
	public string? GetVerifiedBitcodePath()
	{
		if (BitcodePath is null)
			return null;

		VerifiedPackageSlice.Validate(BitcodePath, BitcodeFingerprint, PackageId, Version, "Sector 3 bitcode");

		return BitcodePath;
	}
}

/// <summary>
/// One source file extracted from a package source bundle for template rehydration.
/// </summary>
/// <param name="PackageId">
/// The package identifier that owns the source file.
/// </param>
/// <param name="Version">
/// The package version that owns the source file.
/// </param>
/// <param name="RelativePath">
/// The normalized bundle-relative source path.
/// </param>
/// <param name="FilePath">
/// The extracted absolute file path.
/// </param>
/// <param name="Source">
/// The source file contents.
/// </param>
public sealed record PackageSourceFile(
	string PackageId,
	string Version,
	string RelativePath,
	string FilePath,
	string Source);

/// <summary>
/// Resolves every package pinned by cvolo.lock.json from the local package cache,
/// verifies it at build start, and extracts deterministic host artifacts into a
/// project-local build directory.
/// </summary>
/// <param name="cache">
/// The local package cache used to locate pinned package directories.
/// </param>
/// <param name="installer">
/// The package installer used to verify and open cached packages.
/// </param>
public sealed class PackageDependencyLoader(PackageCache cache, PackageInstaller installer)
{
	private readonly PackageCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
	private readonly PackageInstaller _installer = installer ?? throw new ArgumentNullException(nameof(installer));

	/// <summary>
	/// Loads and verifies every package pinned by the lock file in deterministic dependency order.
	/// </summary>
	/// <param name="manifest">
	/// The project manifest that owns the lock file and extraction directory.
	/// </param>
	/// <param name="lockFile">
	/// The parsed lock file listing pinned packages.
	/// </param>
	/// <param name="targetTriple">
	/// The requested target triple, or <see langword="null"/> to use the host triple.
	/// </param>
	/// <param name="pointerBytes">
	/// The requested pointer width in bytes, or <see langword="null"/> to use the host width.
	/// </param>
	/// <returns>
	/// The verified and extracted package artifacts in lock-file order.
	/// </returns>
	public IReadOnlyList<ResolvedPackageArtifacts> Load(ProjectManifest manifest, LockFile lockFile, string? targetTriple = null, int? pointerBytes = null)
	{
		var effectiveTarget = targetTriple ?? TargetTriple.HostTriple();
		var effectivePointerBytes = pointerBytes ?? IntPtr.Size;
		ArgumentNullException.ThrowIfNull(manifest);
		ArgumentNullException.ThrowIfNull(lockFile);

		if (lockFile.Packages.Count == 0)
			return [];

		var lockPath = LockFile.GetPath(manifest);
		if (!File.Exists(lockPath))
		{
			var message = "cvolo.lock.json is missing; run 'cvolo pkg install'.";

			throw new PackageException(PackageDiagnosticIds.LockOutOfSync, message);
		}

		var lockHash = LocalFeed.ComputeHash(lockPath);
		var lockHashHex = lockHash.StartsWith("blake3:", StringComparison.OrdinalIgnoreCase)
			? lockHash["blake3:".Length..]
			: lockHash;
		var extractionRoot = Path.Combine(manifest.ProjectDirectory, ".cvolo", "build", lockHashHex);

		// The lock hash makes this directory content-addressed for the current dependency graph.
		// Never delete it at build start: another compiler process may be linking files from the
		// same graph. Individual artifacts are published atomically below and are immutable.
		Directory.CreateDirectory(extractionRoot);

		var artifacts = new List<ResolvedPackageArtifacts>(lockFile.Packages.Count);

		foreach (var package in lockFile.Packages
			.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
			.ThenBy(entry => entry.Value.Resolved, StringComparer.Ordinal))
		{
			artifacts.Add(LoadPackage(extractionRoot, package.Key, package.Value, effectiveTarget, effectivePointerBytes));
		}

		return artifacts;
	}

	/// <summary>
	/// Verifies, extracts, and authorizes one pinned package into the content-addressed build directory.
	/// </summary>
	/// <param name="extractionRoot">
	/// The content-addressed root directory for extracted artifacts.
	/// </param>
	/// <param name="packageId">
	/// The package identifier from the lock file.
	/// </param>
	/// <param name="locked">
	/// The locked package metadata and resolved version.
	/// </param>
	/// <param name="targetTriple">
	/// The selected target triple.
	/// </param>
	/// <param name="pointerBytes">
	/// The selected pointer width in bytes.
	/// </param>
	/// <returns>
	/// The verified and extracted package artifacts.
	/// </returns>
	private ResolvedPackageArtifacts LoadPackage(string extractionRoot, string packageId, LockedPackage locked, string targetTriple, int pointerBytes)
	{
		var cacheDirectory = _cache.GetPackageDirectory(packageId, locked.Resolved);
		if (!File.Exists(Path.Combine(cacheDirectory, ".metadata.json")))
			throw MissingFromCache(packageId, locked.Resolved);

		try
		{
			// OpenFromCache performs the single build-start signature/Merkle verification
			// (or permitted unsigned-Merkle verification) and leaves that exact mapping open.
			using var cached = _installer.OpenFromCache(packageId, locked.Resolved);
			var installed = cached.Result;
			if (!string.Equals(installed.ContentHash, locked.ContentHash, StringComparison.OrdinalIgnoreCase))
			{
				var message = $"Cached package '{packageId}@{locked.Resolved}' does not match cvolo.lock.json.";
				var detail = $"Expected {locked.ContentHash}; cache metadata records {installed.ContentHash}. Run 'cvolo pkg install'.";

				throw new PackageException(PackageDiagnosticIds.BuildCacheContentMismatch, message, detail);
			}

			var archive = cached.Archive;
			// Validate backend, identity, schema, and verified contract
			// revisions before selecting any host slice or thinning path.
			PackageBackendCompatibility.ValidateDependencyMetadata(archive, packageId, locked.Resolved, null, out var apiMetadata);
			var triple = targetTriple;
			var slice = archive.Manifest.Slices.SingleOrDefault(candidateSlice =>
				string.Equals(candidateSlice.Triple, triple, StringComparison.Ordinal));

			// Current packages must provide their compiled host slice. Missing slices or
			// bitcode reject for rebuild; legacy Sector 5 source fallback is not executed.
			if (slice is null || slice.Sector3.Length == 0 || archive.Sectors.Count < 3)
			{
				var diagnosticCode = slice is null ? CvlFormatDiagnosticIds.MissingTargetSlice : PackageDiagnosticIds.BitcodeUnavailable;
				string message;

				if (slice is null)
				{
					message = $"Cached package '{packageId}@{locked.Resolved}' has no host slice for '{triple}'. Rebuild the package for this compiler and target.";
				}
				else
				{
					message = $"Package '{packageId}@{locked.Resolved}' has no Sector 3 bitcode for host triple '{triple}'. Rebuild the package for this compiler and target.";
				}

				var detail = "Legacy Sector 5 source fallback is retired; the package must provide a fresh compiled target slice.";

				throw new PackageException(diagnosticCode, message, detail);
			}

			var structLayouts = apiMetadata.ResolveStructLayouts(triple, pointerBytes);
			var unionLayouts = apiMetadata.ResolveUnionLayouts(triple, pointerBytes);
			var templateUnits = PackageTemplateSource.Read(archive, packageId, locked.Resolved);
			var packageDirectory = Path.Combine(extractionRoot, packageId.ToLowerInvariant(), locked.Resolved);
			Directory.CreateDirectory(packageDirectory);
			var sourceFiles = ExtractSourceFiles(archive, packageId, locked.Resolved, packageDirectory);

			var bitcodePath = Path.Combine(packageDirectory, packageId + ".bc");
			var bitcodeFingerprint = VerifiedPackageSlice.Extract(
				archive,
				sectorIndex: 2,
				slice.Sector3,
				bitcodePath,
				packageId,
				locked.Resolved,
				"Sector 3 bitcode");

			string? objectPath = null;
			string? objectFingerprint = null;

			if (slice.Sector2.Length > 0 && archive.Sectors.Count >= 2)
			{
				var objectExtension = OperatingSystem.IsWindows() ? ".obj" : ".o";
				objectPath = Path.Combine(packageDirectory, packageId + objectExtension);
				objectFingerprint = VerifiedPackageSlice.Extract(
					archive,
					sectorIndex: 1,
					slice.Sector2,
					objectPath,
					packageId,
					locked.Resolved,
					"Sector 2 native object");
			}

			return new ResolvedPackageArtifacts(
				packageId,
				locked.Resolved,
				objectPath,
				bitcodePath,
				apiMetadata,
				apiMetadata.NativeLibraries,
				templateUnits,
				[],
				UsesSourceFallback: false,
				sourceFiles,
				structLayouts,
				Convert.ToHexStringLower(archive.MerkleRootHash))
			{
				BitcodeFingerprint = bitcodeFingerprint,
				NativeObjectFingerprint = objectFingerprint,
				UnionLayouts = unionLayouts,
				ImplementationTriple = triple,
				ImplementationPointerBytes = pointerBytes,
				Authorization = ResolvedPackageArtifacts.CaptureAuthorization(
					packageId,
					locked.Resolved,
					Convert.ToHexStringLower(archive.MerkleRootHash),
					bitcodeFingerprint,
					triple,
					apiMetadata,
					pointerBytes)
			};
		}
		catch (CvlFormatException ex)
		{
			var message = $"Cached package '{packageId}@{locked.Resolved}' failed archive verification.";

			throw new PackageException(ex.Code, message, ex.Detail);
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			throw MissingFromCache(packageId, locked.Resolved);
		}
		catch (InvalidDataException ex)
		{
			var message = $"Cached package '{packageId}@{locked.Resolved}' is invalid; run 'cvolo pkg install'.";

			throw new PackageException(PackageDiagnosticIds.LockOutOfSync, message, ex.Message);
		}
	}

	/// <summary>
	/// Extracts validated source files from the package source bundle into the package directory.
	/// </summary>
	/// <param name="archive">
	/// The verified package archive containing the source bundle.
	/// </param>
	/// <param name="packageId">
	/// The package identifier recorded in extracted source files.
	/// </param>
	/// <param name="version">
	/// The package version recorded in extracted source files.
	/// </param>
	/// <param name="packageDirectory">
	/// The package extraction directory that bounds all extracted source paths.
	/// </param>
	/// <returns>
	/// The extracted source file records.
	/// </returns>
	private static IReadOnlyList<PackageSourceFile> ExtractSourceFiles(
		CvlArchive archive,
		string packageId,
		string version,
		string packageDirectory)
	{
		var sourceRoot = Path.GetFullPath(Path.Combine(packageDirectory, "source"));
		Directory.CreateDirectory(sourceRoot);
		var rootPrefix = sourceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
			+ Path.DirectorySeparatorChar;
		var pathComparer = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;
		var pathStringComparer = OperatingSystem.IsWindows()
			? StringComparer.OrdinalIgnoreCase
			: StringComparer.Ordinal;
		var seenPaths = new HashSet<string>(pathStringComparer);
		var sourceFiles = new List<PackageSourceFile>();

		foreach (var sourceFile in PackageSourceBundle.Parse(archive.ReadSourceBuffer()))
		{
			var relativePath = sourceFile.RelativePath.Replace('\\', '/');
			var segments = relativePath.Split('/');
			if (IsInvalidSourcePath(relativePath, segments))
			{
				var message = $"Package '{packageId}@{version}' contains an invalid source path.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
			}

			var isNewPath = seenPaths.Add(relativePath);
			if (!isNewPath)
			{
				var message = $"Package '{packageId}@{version}' contains duplicate source path '{relativePath}'.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
			}

			var filePath = Path.GetFullPath(Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
			if (!filePath.StartsWith(rootPrefix, pathComparer))
			{
				var message = $"Package '{packageId}@{version}' source path '{relativePath}' escapes its extraction directory.";

				throw new PackageException(PackageDiagnosticIds.InvalidSourceBundle, message);
			}

			Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
			WriteSourceFile(filePath, sourceFile.Source);
			sourceFiles.Add(new PackageSourceFile(packageId, version, relativePath, filePath, sourceFile.Source));
		}

		return sourceFiles;
	}

	/// <summary>
	/// Checks whether a relative source path is empty, rooted, or contains an invalid segment.
	/// </summary>
	/// <param name="relativePath">
	/// The normalized bundle-relative path to validate.
	/// </param>
	/// <param name="segments">
	/// The path segments split on forward slashes.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the source path is invalid; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInvalidSourcePath(string relativePath, string[] segments)
	{
		if (relativePath.Length == 0)
			return true;

		if (Path.IsPathRooted(relativePath))
			return true;

		return segments.Any(IsInvalidSourcePathSegment);
	}

	/// <summary>
	/// Checks whether one source path segment is empty, a traversal marker, or contains invalid filename characters.
	/// </summary>
	/// <param name="segment">
	/// The path segment to test.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the segment is invalid; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInvalidSourcePathSegment(string segment)
	{
		if (segment.Length == 0)
			return true;

		if (segment is "." or "..")
			return true;

		return segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;
	}

	/// <summary>
	/// Writes one source file atomically without overwriting an already published file.
	/// </summary>
	/// <param name="outputPath">
	/// The destination file path.
	/// </param>
	/// <param name="source">
	/// The UTF-8 source contents to publish.
	/// </param>
	private static void WriteSourceFile(string outputPath, string source)
	{
		if (File.Exists(outputPath))
			return;

		var temporaryPath = outputPath + ".tmp_" + Guid.NewGuid().ToString("N");

		try
		{
			File.WriteAllText(temporaryPath, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

			try
			{
				File.Move(temporaryPath, outputPath);
			}
			catch (IOException) when (File.Exists(outputPath))
			{
				return;
			}
		}
		finally
		{
			if (File.Exists(temporaryPath))
			{
				File.Delete(temporaryPath);
			}
		}
	}

	/// <summary>
	/// Creates the diagnostic raised when a locked package is absent from the local cache.
	/// </summary>
	/// <param name="packageId">
	/// The missing package identifier.
	/// </param>
	/// <param name="version">
	/// The missing package version.
	/// </param>
	/// <returns>
	/// A package exception describing the cache miss.
	/// </returns>
	private static PackageException MissingFromCache(string packageId, string version)
	{
		var message = $"Locked package '{packageId}@{version}' is missing from the local cache; run 'cvolo pkg install'.";

		return new(PackageDiagnosticIds.LockOutOfSync, message);
	}
}
