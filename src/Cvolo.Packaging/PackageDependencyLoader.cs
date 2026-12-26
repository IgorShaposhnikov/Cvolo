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
	/// <summary>Producer-authored authoritative layouts for imported public unions.</summary>
	public IReadOnlyDictionary<string, UnionLayoutPlan>? UnionLayouts { get; init; }
	internal string? ImplementationTriple { get; init; }
	internal int? ImplementationPointerBytes { get; init; }

	/// <summary>
	/// SHA-256 of the selected Sector 3 range in the verified archive,
	/// not of an arbitrary file already present in the extraction cache.
	/// </summary>
	public string? BitcodeFingerprint { get; internal init; }
	internal PackageArtifactAuthorization? Authorization { get; init; }

	/// <summary>
	/// Registers the selected implementation and the archive-issued ABI
	/// interface. A copied artifact cannot substitute metadata or identity.
	/// </summary>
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
	internal void ValidateArchiveInterface(PackageImplementationInput input)
	{
		if (Authorization is not { } authorization || authorization.Input != input
			|| authorization.ApiFingerprint != Convert.ToHexStringLower(SHA256.HashData(ApiMetadata.Serialize()))
			|| !Enumerable.SequenceEqual<NativeLibraryInfo>(NativeLibraries, ApiMetadata.NativeLibraries))
			throw new PackageException(PackageDiagnosticIds.ExtractedArtifactMismatch,
				$"Package '{PackageId}@{Version}' has no matching archive interface receipt.");

	}

	internal static PackageArtifactAuthorization CaptureAuthorization(string packageId, string version, string archiveFingerprint,
		string bitcodeFingerprint, string triple, PackageApiMetadata api, int? pointerBytes = null)
	{
		var effectivePointerBytes = pointerBytes ?? IntPtr.Size;
		var input = new PackageImplementationInput(packageId, version, archiveFingerprint, bitcodeFingerprint, triple, effectivePointerBytes);
		var contracts = api.GetAbiContracts(triple, effectivePointerBytes) ?? new Dictionary<string, string>();
		var plainCallableKeys = api.Units.SelectMany(unit => unit.Functions
			.Where(function => function.GenericParameters.Count == 0 && function.Modifier is (null or SafetyTier.Safe)
				&& !function.IsAssociated && !function.HasUnsafeBody && !function.HasExplicitNoAlias
				&& function.Parameters.All(parameter => parameter.Default is null && !parameter.HasExplicitNoAlias))
			.Select(function => BindingContext.CallableAbiContractKey(unit.Namespace, function.Name, function.Parameters.Select(parameter => parameter.Type))));
		var layouts = api.ResolveStructLayouts(triple, effectivePointerBytes);
		_ = api.ResolveUnionLayouts(triple, effectivePointerBytes);
		var structures = new Dictionary<string, PackageStructInterface>(StringComparer.Ordinal);
		foreach (var unit in api.Units)
		{
			foreach (var structure in unit.Structs)
			{
				if (structure.GenericParameters.Count != 0 || structure.EmbeddedType is not null
					|| structure.Attributes.Any(attribute => attribute != "SequentialLayout"))
					continue;

				var name = string.IsNullOrEmpty(unit.Namespace) ? structure.Name : unit.Namespace + "." + structure.Name;
				if (!layouts.TryGetValue(name, out var layout))
					continue;

				var certificate = structure.Defaultability is { } value
					? new ImportedDefaultCertificate(value.State, value.Reason, value.Fingerprint) : null;
				structures.Add(name, new PackageStructInterface(
					PackageApiMetadata.ComputeStructFingerprint(structure.Name, structure.EmbeddedType, structure.Fields, structure.Attributes),
					layout.Fingerprint, layout.CanonicalIdentity, certificate));
			}
		}

		var slice = api.TargetLayouts.SingleOrDefault(entry => entry.Target == triple && entry.PointerBytes == effectivePointerBytes);
		slice?.ValidateVerifiedClosure();
		var apiUnitFingerprints = api.CreateCompilationUnits(packageId, version)
			.Concat(api.CreateCompilationUnits(packageId, version, skipGenericTemplates: true))
			.Select(PackageApiUnitContract.Fingerprint)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
		return new PackageArtifactAuthorization(input, Convert.ToHexStringLower(SHA256.HashData(api.Serialize())), contracts, plainCallableKeys, structures,
			slice?.DeferredSdkContracts, slice?.VerifiedDependencies, slice?.RequiresHostedRuntime,
			slice?.VerifiedEffectSummaries?.Select(summary => new PackageEffectSummaryTrustRecord(
				summary.RecordVersion, summary.SubjectImplementation, summary.SubjectRevision, summary.EffectiveSignature,
				new EffectArtifactIdentity(summary.PackageId, summary.Version, summary.ArchiveFingerprint,
					summary.BitcodeFingerprint, summary.TargetTriple, summary.PointerBytes),
				summary.AbiRevision, summary.EffectSchemaRevision, summary.SemanticPolicyRevision,
				summary.TrustAuthority, summary.ProofDigest, summary.OutcomesExhaustive,
				[.. summary.Outcomes],
				summary.Dependencies.Select(dependency => new EffectDependencyRecord(dependency.PackageId,
					dependency.Version, dependency.ArchiveFingerprint, dependency.BitcodeFingerprint,
					dependency.TargetTriple, dependency.PointerBytes, dependency.ImplementationRevision,
					dependency.EffectSchemaRevision)).ToImmutableArray())).ToArray(),
			apiUnitFingerprints,
			CaptureRuntimeRequirements(packageId, triple, effectivePointerBytes, slice));
	}

	/// <summary>
	/// Maps persisted producer hook requirements without selecting any
	/// provider. Legacy slices that only asserted hosted runtime demand keep
	/// a conservative allocator, deallocator, and panic demand.
	/// </summary>
	private static Cvolo.Analysis.Link.RuntimeRequirement[]? CaptureRuntimeRequirements(string packageId,
		string triple, int pointerBytes, PackageApiTargetLayout? slice)
	{
		if (slice?.RuntimeRequirements is { } requirements)
		{
			return requirements.Select(requirement => new Cvolo.Analysis.Link.RuntimeRequirement(
				Enum.Parse<Cvolo.Analysis.Link.RuntimeHookFamily>(requirement.Family, ignoreCase: false),
				requirement.ContractRevision, requirement.SignatureAbiKey, requirement.TargetCompatibility,
				requirement.OriginBodyOrArtifact, requirement.RequiredSymbolIdentity)
			{
				RequiredHookImports = System.Collections.Immutable.ImmutableArray.CreateRange(requirement.RequiredHookImports ?? []),
				RequiredTypeIdentities = System.Collections.Immutable.ImmutableArray.CreateRange(requirement.RequiredTypeIdentities ?? [])
			}).ToArray();
		}

		if (slice?.RequiresHostedRuntime != true)
			return null;

		var origin = $"legacy-package:{packageId}:{triple}/{pointerBytes}";
		return Cvolo.Analysis.Link.RuntimeRequirementCollector.FromSignals(origin, triple + "/" + pointerBytes,
			pointerBytes, requiresAllocator: true, requiresDeallocator: true, requiresPanic: true).ToArray();
	}

	/// <summary>
	/// Identifies the selected host implementation independently of its
	/// extraction path. API-only and source-backed inputs have no bitcode receipt.
	/// </summary>
	public PackageImplementationInput? GetImplementationInput()
	{
		if (BitcodePath is null)
			return null;

		if (string.IsNullOrEmpty(ArtifactFingerprint) || string.IsNullOrEmpty(BitcodeFingerprint))
			throw new PackageException(PackageDiagnosticIds.ExtractedArtifactMismatch,
				$"Package '{PackageId}@{Version}' has no verified implementation identity.", BitcodePath);

		return new PackageImplementationInput(PackageId, Version, ArtifactFingerprint, BitcodeFingerprint, ImplementationTriple ?? TargetTriple.HostTriple(), ImplementationPointerBytes ?? IntPtr.Size);
	}

	/// <summary>
	/// SHA-256 of the selected Sector 2 range in the verified archive.
	/// </summary>
	public string? NativeObjectFingerprint { get; internal init; }

	/// <summary>
	/// Rechecks the selected native implementation before consumption.
	/// </summary>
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
	public string? GetVerifiedBitcodePath()
	{
		if (BitcodePath is null)
			return null;

		VerifiedPackageSlice.Validate(BitcodePath, BitcodeFingerprint, PackageId, Version, "Sector 3 bitcode");
		return BitcodePath;
	}
}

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
public sealed class PackageDependencyLoader(PackageCache cache, PackageInstaller installer)
{
	private readonly PackageCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
	private readonly PackageInstaller _installer = installer ?? throw new ArgumentNullException(nameof(installer));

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
			throw new PackageException(
				PackageDiagnosticIds.LockOutOfSync,
				"cvolo.lock.json is missing; run 'cvolo pkg install'.");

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
			.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
			.ThenBy(p => p.Value.Resolved, StringComparer.Ordinal))
		{
			artifacts.Add(LoadPackage(extractionRoot, package.Key, package.Value, effectiveTarget, effectivePointerBytes));
		}

		return artifacts;
	}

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
				throw new PackageException(
					PackageDiagnosticIds.BuildCacheContentMismatch,
					$"Cached package '{packageId}@{locked.Resolved}' does not match cvolo.lock.json.",
					$"Expected {locked.ContentHash}; cache metadata records {installed.ContentHash}. Run 'cvolo pkg install'.");
			}

			var archive = cached.Archive;
			// Validate backend, identity, schema, and verified contract
			// revisions before selecting any host slice or thinning path.
			PackageBackendCompatibility.ValidateDependencyMetadata(archive, packageId, locked.Resolved, null, out var apiMetadata);
			var triple = targetTriple;
			var slice = archive.Manifest.Slices.SingleOrDefault(s => string.Equals(s.Triple, triple, StringComparison.Ordinal));

			// Current packages must provide their compiled host slice. Missing slices or
			// bitcode reject for rebuild; legacy Sector 5 source fallback is not executed.
			if (slice is null || slice.Sector3.Length == 0 || archive.Sectors.Count < 3)
			{
				var code = slice is null ? CvlFormatDiagnosticIds.MissingTargetSlice : PackageDiagnosticIds.BitcodeUnavailable;
				throw new PackageException(
					code,
					slice is null
						? $"Cached package '{packageId}@{locked.Resolved}' has no host slice for '{triple}'. Rebuild the package for this compiler and target."
						: $"Package '{packageId}@{locked.Resolved}' has no Sector 3 bitcode for host triple '{triple}'. Rebuild the package for this compiler and target.",
					"Legacy Sector 5 source fallback is retired; the package must provide a fresh compiled target slice.");
			}

			var structLayouts = apiMetadata.ResolveStructLayouts(triple, pointerBytes);
			var unionLayouts = apiMetadata.ResolveUnionLayouts(triple, pointerBytes);
			var templateUnits = PackageTemplateSource.Read(archive, packageId, locked.Resolved);
			var packageDirectory = Path.Combine(extractionRoot, packageId.ToLowerInvariant(), locked.Resolved);
			Directory.CreateDirectory(packageDirectory);
			var sourceFiles = ExtractSourceFiles(archive, packageId, locked.Resolved, packageDirectory);

			var bitcodePath = Path.Combine(packageDirectory, packageId + ".bc");
			var bitcodeFingerprint = VerifiedPackageSlice.Extract(archive, sectorIndex: 2, slice.Sector3, bitcodePath, packageId, locked.Resolved, "Sector 3 bitcode");

			string? objectPath = null;
			string? objectFingerprint = null;
			if (slice.Sector2.Length > 0 && archive.Sectors.Count >= 2)
			{
				var objectExtension = OperatingSystem.IsWindows() ? ".obj" : ".o";
				objectPath = Path.Combine(packageDirectory, packageId + objectExtension);
				objectFingerprint = VerifiedPackageSlice.Extract(archive, sectorIndex: 1, slice.Sector2, objectPath, packageId, locked.Resolved, "Sector 2 native object");
			}

			return new ResolvedPackageArtifacts(
				packageId, locked.Resolved, objectPath, bitcodePath, apiMetadata, apiMetadata.NativeLibraries, templateUnits, [], UsesSourceFallback: false, sourceFiles, structLayouts, Convert.ToHexStringLower(archive.MerkleRootHash))
			{
				BitcodeFingerprint = bitcodeFingerprint,
				NativeObjectFingerprint = objectFingerprint,
				UnionLayouts = unionLayouts,
				ImplementationTriple = triple,
				ImplementationPointerBytes = pointerBytes,
				Authorization = ResolvedPackageArtifacts.CaptureAuthorization(packageId, locked.Resolved, Convert.ToHexStringLower(archive.MerkleRootHash), bitcodeFingerprint, triple, apiMetadata, pointerBytes)
			};
		}
		catch (CvlFormatException ex)
		{
			throw new PackageException(
				ex.Code,
				$"Cached package '{packageId}@{locked.Resolved}' failed archive verification.",
				ex.Detail);
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			throw MissingFromCache(packageId, locked.Resolved);
		}
		catch (InvalidDataException ex)
		{
			throw new PackageException(
				PackageDiagnosticIds.LockOutOfSync,
				$"Cached package '{packageId}@{locked.Resolved}' is invalid; run 'cvolo pkg install'.",
				ex.Message);
		}
	}

	private static IReadOnlyList<PackageSourceFile> ExtractSourceFiles(
		CvlArchive archive,
		string packageId,
		string version,
		string packageDirectory)
	{
		var sourceRoot = Path.GetFullPath(Path.Combine(packageDirectory, "source"));
		Directory.CreateDirectory(sourceRoot);
		var rootPrefix = sourceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
		var pathComparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var seenPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		var sourceFiles = new List<PackageSourceFile>();

		foreach (var sourceFile in PackageSourceBundle.Parse(archive.ReadSourceBuffer()))
		{
			var relativePath = sourceFile.RelativePath.Replace('\\', '/');
			var segments = relativePath.Split('/');
			if (relativePath.Length == 0 ||
				Path.IsPathRooted(relativePath) ||
				segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
			{
				throw new PackageException(
					PackageDiagnosticIds.InvalidSourceBundle,
					$"Package '{packageId}@{version}' contains an invalid source path.");
			}

			if (!seenPaths.Add(relativePath))
			{
				throw new PackageException(
					PackageDiagnosticIds.InvalidSourceBundle,
					$"Package '{packageId}@{version}' contains duplicate source path '{relativePath}'.");
			}

			var filePath = Path.GetFullPath(Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
			if (!filePath.StartsWith(rootPrefix, pathComparer))
			{
				throw new PackageException(
					PackageDiagnosticIds.InvalidSourceBundle,
					$"Package '{packageId}@{version}' source path '{relativePath}' escapes its extraction directory.");
			}

			Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
			WriteSourceFile(filePath, sourceFile.Source);
			sourceFiles.Add(new PackageSourceFile(packageId, version, relativePath, filePath, sourceFile.Source));
		}

		return sourceFiles;
	}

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
				File.Delete(temporaryPath);
		}
	}

	private static PackageException MissingFromCache(string packageId, string version)
	{
		return new(
			PackageDiagnosticIds.LockOutOfSync,
			$"Locked package '{packageId}@{version}' is missing from the local cache; run 'cvolo pkg install'.");
	}
}
