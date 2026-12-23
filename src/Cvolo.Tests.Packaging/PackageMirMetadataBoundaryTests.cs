using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// Verifies the explicit package publication metadata boundary: verified
/// slices record exact contract, effect, closure, and target digests and
/// reject stale revisions, while consumed implementations still require
/// consumer-side verification and never reuse metadata as a local MIR proof.
/// </summary>
public sealed class PackageMirMetadataBoundaryTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-mir-metadata-" + Guid.NewGuid().ToString("N"));
	private readonly string _signingKey;

	public PackageMirMetadataBoundaryTests()
	{
		Directory.CreateDirectory(_root);
		_signingKey = Path.Combine(_root, "signing.key");
		File.WriteAllBytes(_signingKey, Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
	}

	[Fact]
	public void VerifiedArchiveCarriesExactTargetAndClosureRevision()
	{
		RequireClang();
		var package = PackLibrary("BoundaryApi", PublicEchoSource, requireVerified: true);

		using var archive = CvlArchiveReader.Read(package);
		var metadata = PackageMetadata.Read(archive);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.Equal(PackageMetadata.CurrentSchemaVersion, metadata.MetadataSchemaVersion);
		Assert.Equal(PackageApiTargetLayout.VerifiedPublicationMode, layout.PublicationMode);
		Assert.Equal(TargetTriple.HostTriple(), layout.Target);
		Assert.Equal(IntPtr.Size, layout.PointerBytes);
		Assert.Equal(LayoutCompatibility.CurrentRevision, layout.LayoutRevision);
		Assert.Equal(AbiSignaturePlan.ContractRevision, layout.AbiRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedClosureRevision, layout.VerifiedClosureRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedContractRevision, layout.VerifiedContractRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedEffectRevision, layout.VerifiedEffectRevision);
		Assert.NotNull(layout.VerifiedDependencies);
		Assert.NotNull(layout.RequiresHostedRuntime);
		Assert.NotNull(layout.DeferredSdkContracts);
		Assert.True(IsDigest(layout.VerifiedTargetDigest));
		Assert.True(IsDigest(layout.VerifiedAbiDigest));
		Assert.True(IsDigest(layout.VerifiedEffectDigest));
		Assert.Empty(api.ResolveStructLayouts(layout.Target, layout.PointerBytes));
		Assert.Empty(api.ResolveUnionLayouts(layout.Target, layout.PointerBytes));
	}

	[Fact]
	public void PackageReadRejectsStaleVerifiedClosureRevision()
	{
		var target = TargetTriple.HostTriple();
		var stale = new PackageApiMetadata
		{
			Format = PackageApiMetadata.FormatId,
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = target,
					PointerBytes = IntPtr.Size,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					PublicationMode = PackageApiTargetLayout.VerifiedPublicationMode,
					VerifiedClosureRevision = PackageApiTargetLayout.CurrentVerifiedClosureRevision - 1,
					VerifiedContractRevision = PackageApiTargetLayout.CurrentVerifiedContractRevision,
					VerifiedEffectRevision = PackageApiTargetLayout.CurrentVerifiedEffectRevision,
					VerifiedDependencies = [],
					RequiresHostedRuntime = false,
					DeferredSdkContracts = new Dictionary<string, string>(),
					VerifiedTargetDigest = new string('0', 64),
					VerifiedAbiDigest = new string('0', 64),
					VerifiedEffectDigest = new string('0', 64),
				},
			],
		};
		var path = WriteRawArchive("StaleApi", target, stale);
		using var archive = CvlArchiveReader.Read(path, verifySignature: false);
		var exception = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));

		Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, exception.Code);
		Assert.Contains("closure revision", exception.Detail, StringComparison.OrdinalIgnoreCase);

		var current = new PackageApiMetadata
		{
			Format = PackageApiMetadata.FormatId,
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = target,
					PointerBytes = IntPtr.Size,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					PublicationMode = PackageApiTargetLayout.VerifiedPublicationMode,
					VerifiedClosureRevision = PackageApiTargetLayout.CurrentVerifiedClosureRevision,
					VerifiedContractRevision = PackageApiTargetLayout.CurrentVerifiedContractRevision,
					VerifiedEffectRevision = PackageApiTargetLayout.CurrentVerifiedEffectRevision,
					VerifiedDependencies = [],
					RequiresHostedRuntime = false,
					DeferredSdkContracts = new Dictionary<string, string>(),
					VerifiedTargetDigest = new string('0', 64),
					VerifiedAbiDigest = new string('0', 64),
					VerifiedEffectDigest = new string('0', 64),
				},
			],
		};
		var digestPath = WriteRawArchive("DigestApi", target, current);
		using var digestArchive = CvlArchiveReader.Read(digestPath, verifySignature: false);
		var digestError = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(digestArchive));
		Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, digestError.Code);
		Assert.Contains("digest", digestError.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void PackageMetadataCannotAuthorizeLocalMirProof()
	{
		RequireClang();
		var package = PackLibrary("MetadataOnlyApi", PublicEchoSource, requireVerified: true);
		PackageApiMetadata api;
		using (var archive = CvlArchiveReader.Read(package))
		{
			api = PackageApiMetadata.Read(archive);
		}

		var (_, executable) = PrepareConsumer(api, "MetadataOnlyApi", "1.0.0",
			"using BoundaryApi;\nint Call() { return Echo(1); }\n", artifact: null, registerImplementation: false);
		var exception = Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());

		Assert.Contains("validated import boundaries", exception.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void SourceStrippedPackageReAdmittedWithoutHiddenFallback()
	{
		RequireClang();
		var package = PackLibrary("StrippedApi", PublicEchoSource, requireVerified: true, stripSource: true);
		using (var archive = CvlArchiveReader.Read(package))
		{
			Assert.Equal(string.Empty, archive.ReadSourceBuffer());
		}

		var loaded = LoadPackage(package, "StrippedApi");
		Assert.False(loaded.Artifact.UsesSourceFallback);
		Assert.Empty(loaded.Artifact.SourceFiles ?? []);
		Assert.NotNull(loaded.Artifact.NativeObjectPath);
		Assert.NotNull(loaded.Artifact.BitcodePath);
		Assert.Equal(loaded.Artifact.BitcodePath, loaded.Artifact.GetVerifiedBitcodePath());

		var missingTarget = Assert.Throws<PackageException>(() => loaded.Loader.Load(
			loaded.Manifest, loaded.LockFile, targetTriple: "aarch64-unknown-linux-gnu", pointerBytes: 8));
		Assert.Equal(CvlFormatDiagnosticIds.MissingTargetSlice, missingTarget.Code);

		var (_, executable) = PrepareConsumer(loaded.Artifact.ApiMetadata, "StrippedApi", "1.0.0",
			"using BoundaryApi;\nint Call() { return Echo(1); }\n", loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule();
		Assert.Single(module.Plan.Bodies);
	}

	[Fact]
	public void PackageDependencyImplementationDoesNotSupplyLocalEffects()
	{
		RequireClang();
		var package = PackLibrary("EffectsApi", PublicEchoSource, requireVerified: true);
		var loaded = LoadPackage(package, "EffectsApi");
		var (_, executable) = PrepareConsumer(loaded.Artifact.ApiMetadata, "EffectsApi", "1.0.0",
			"using BoundaryApi;\nint Call() { return Echo(1) == 1 ? 0 : 1; }\n", loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule();

		var imported = Assert.Single(module.Boundaries.ImportedCallables.Values);
		Assert.NotNull(imported.Authorization);
		Assert.Equal("EffectsApi", imported.Authorization!.Input.PackageId);
		Assert.Null(imported.Sdk);
		var local = Assert.Single(module.Plan.Bodies);
		Assert.NotNull(local.EffectRevision);
		Assert.Equal("local-mir-ownership-effect-analysis", local.EffectRevision!.Authority);
		Assert.DoesNotContain(module.Plan.Bodies, body =>
			body.Graph.Signature.Callable.ToDebugString().Contains("BoundaryApi.Echo", StringComparison.Ordinal));
	}

	[Fact]
	public void BackendCompatibilityMismatchRejectedBeforeLoad()
	{
		var id = "WrongBackend";
		var version = "1.0.0";
		var target = TargetTriple.HostTriple();
		var legacy = new PackageApiMetadata
		{
			Format = PackageApiMetadata.FormatId,
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = target,
					PointerBytes = IntPtr.Size,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					PublicationMode = PackageApiTargetLayout.LegacyPublicationMode,
					AbiContracts = new Dictionary<string, string>(),
				},
			],
		};
		var archivePath = WriteRawArchive(id, target, legacy, backendVersion: 999);
		var cache = new PackageCache(Path.Combine(_root, "cache-wrong-backend"));
		var directory = cache.GetPackageDirectory(id, version);
		Directory.CreateDirectory(directory);
		var cachedPath = Path.Combine(directory, id + ".cvlib");
		File.Copy(archivePath, cachedPath);
		var contentHash = LocalFeed.ComputeHash(archivePath);
		File.WriteAllText(Path.Combine(directory, ".metadata.json"), JsonSerializer.Serialize(
			new InstalledPackageMetadata(id, version, archivePath, contentHash, DateTimeOffset.UtcNow)));
		var projectDirectory = Path.Combine(_root, "wrong-backend-project");
		Directory.CreateDirectory(projectDirectory);
		File.WriteAllText(Path.Combine(projectDirectory, "App.cvlproj"), ProjectXml(id, "1.0.0", isLibrary: false));
		var manifest = ProjectManifest.Load(projectDirectory);
		var lockFile = WriteLock(manifest, id, version, contentHash);
		var loader = new PackageDependencyLoader(cache, new PackageInstaller(cache));

		var exception = Assert.Throws<PackageException>(() => loader.Load(manifest, lockFile));

		Assert.Equal(PackageDiagnosticIds.IncompatibleBackendVersion, exception.Code);
		Assert.Empty(Directory.EnumerateFiles(Path.Combine(projectDirectory, ".cvolo", "build"), "*.bc", SearchOption.AllDirectories));
	}

	[Fact]
	public void PackWithoutVerifiedModuleRemainsExplicitLegacyMode()
	{
		RequireClang();
		var package = PackLibrary("LegacyApi", PublicEchoSource, requireVerified: false);
		using var archive = CvlArchiveReader.Read(package);
		var metadata = PackageMetadata.Read(archive);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.Equal(PackageMetadata.CurrentSchemaVersion, metadata.MetadataSchemaVersion);
		Assert.Equal(PackageApiTargetLayout.LegacyPublicationMode, layout.PublicationMode);
		Assert.Null(layout.VerifiedClosureRevision);
		Assert.Null(layout.VerifiedContractRevision);
		Assert.Null(layout.VerifiedEffectRevision);
		Assert.Null(layout.VerifiedDependencies);
		Assert.Null(layout.RequiresHostedRuntime);
		Assert.Null(layout.DeferredSdkContracts);
		Assert.Null(layout.VerifiedTargetDigest);
		Assert.Null(layout.VerifiedAbiDigest);
		Assert.Null(layout.VerifiedEffectDigest);
		Assert.Equal(LayoutCompatibility.CurrentRevision, layout.LayoutRevision);
		Assert.Equal(AbiSignaturePlan.ContractRevision, layout.AbiRevision);
	}

	private const string PublicEchoSource = """
		namespace BoundaryApi;

		public int Echo(int value)
		{
		    return value;
		}
		""";

	private string PackLibrary(string packageId, string source, bool requireVerified = true, bool stripSource = false)
	{
		var projectDirectory = Path.Combine(_root, "producer-" + packageId);
		Directory.CreateDirectory(projectDirectory);
		File.WriteAllText(Path.Combine(projectDirectory, packageId + ".cvlproj"), ProjectXml(packageId, "1.0.0", isLibrary: true));
		File.WriteAllText(Path.Combine(projectDirectory, packageId + ".cvl"), source);
		var outputPath = Path.Combine(_root, packageId + ".1.0.0.cvlib");
		PackPipeline.Execute(projectDirectory, new PackOptions
		{
			OutputPath = outputPath,
			SigningKeyPath = _signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = stripSource,
			RequireVerifiedModule = requireVerified,
		});
		return outputPath;
	}

	private (ResolvedPackageArtifacts Artifact, PackageDependencyLoader Loader, ProjectManifest Manifest, LockFile LockFile) LoadPackage(
		string packagePath, string packageId, string version = "1.0.0")
	{
		var projectDirectory = Path.Combine(_root, "consumer-" + packageId + "-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(projectDirectory);
		File.WriteAllText(Path.Combine(projectDirectory, "App.cvlproj"), ProjectXml(packageId, version, isLibrary: false));
		var manifest = ProjectManifest.Load(projectDirectory);
		var cache = new PackageCache(Path.Combine(_root, "cache-" + packageId));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(packagePath);
		var lockFile = WriteLock(manifest, packageId, version, LocalFeed.ComputeHash(packagePath));
		var loader = new PackageDependencyLoader(cache, installer);
		var artifact = Assert.Single(loader.Load(manifest, lockFile));
		return (artifact, loader, manifest, lockFile);
	}

	private static (Binder Binder, PreparedExecutableCompilation Executable) PrepareConsumer(
		PackageApiMetadata api, string packageId, string version, string source,
		ResolvedPackageArtifacts? artifact, bool registerImplementation)
	{
		var host = TargetTriple.HostTriple();
		var pointerBytes = IntPtr.Size;
		var target = TargetContext.Create(host, pointerBytes, dataLayout: null);
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		binder.Context.ConfigureTarget(target);
		var consumerContext = new CompilationContext(source, "consumer.cvl");
		var consumerUnit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(consumerContext));
		binder.Context.FileContexts[consumerUnit] = consumerContext;
		var units = new List<CompilationUnitSyntax> { consumerUnit };

		foreach (var (name, certificate) in api.GetDefaultabilityCertificates())
		{
			binder.Context.ImportedDefaultCertificates[name] =
				new ImportedDefaultCertificate(certificate.State, certificate.Reason, certificate.Fingerprint);
		}

		var structLayouts = api.ResolveStructLayouts(host, pointerBytes);
		foreach (var plan in structLayouts.Values)
		{
			binder.Context.LayoutService.RegisterImportedPlan(plan, new PackageModuleKey(packageId, version));
		}

		var unionLayouts = api.ResolveUnionLayouts(host, pointerBytes);
		foreach (var plan in unionLayouts.Values)
		{
			binder.Context.LayoutService.RegisterImportedUnionPlan(plan, new PackageModuleKey(packageId, version));
		}

		foreach (var packageUnit in api.CreateCompilationUnits(packageId, version))
		{
			units.Add(packageUnit);
			binder.Context.FileContexts[packageUnit] = packageUnit.Context;
			binder.Context.ExternalPackageUnits.Add(packageUnit);
			binder.Context.RegisterPackageUnit(packageUnit.Context, packageId, version,
				artifactFingerprint: artifact?.ArtifactFingerprint,
				requiresProducerLayout: structLayouts.Count > 0 || unionLayouts.Count > 0);
			if (api.GetAbiContracts(host, pointerBytes) is { } contracts)
			{
				binder.Context.RegisterImportedAbiContracts(packageUnit.Context, contracts);
			}
		}

		if (artifact is not null && registerImplementation)
		{
			artifact.RegisterImplementation(binder.Context);
		}

		var prepared = binder.PrepareExecutableSources(units, parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		return (binder, executable);
	}

	private string WriteRawArchive(string packageId, string target, PackageApiMetadata api, ushort backendVersion = 210)
	{
		var id = packageId + "." + Guid.NewGuid().ToString("N");
		var path = Path.Combine(_root, id + ".cvlib");
		var version = "1.0.0";
		var manifest = JsonSerializer.SerializeToUtf8Bytes(new
		{
			Format = "cvlib.slice-manifest.v1",
			MetadataSchemaVersion = PackageMetadata.CurrentSchemaVersion,
			PackageId = packageId,
			Version = version,
			Dependencies = Array.Empty<PackageReference>(),
			Slices = new[]
			{
				new CvlSliceEntry(target, new CvlSectorRange(0, 1), new CvlSectorRange(0, 1)),
			},
		});
		var layout = api.Serialize();
		var sector1 = new byte[4 + manifest.Length + layout.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)manifest.Length);
		manifest.CopyTo(sector1, 4);
		layout.CopyTo(sector1, 4 + manifest.Length);
		var writer = new CvlArchiveWriter { IntendedLlvmBackendVersion = backendVersion };
		writer.SetSector(1, sector1);
		writer.SetSector(2, new byte[] { 0 });
		writer.SetSector(3, new byte[] { 0 });
		writer.WriteUnsigned(path);
		return path;
	}

	private static LockFile WriteLock(ProjectManifest manifest, string id, string version, string contentHash)
	{
		var lockFile = new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				[id] = new(version, contentHash, new Dictionary<string, string>()),
			},
		};
		lockFile.Write(LockFile.GetPath(manifest));
		return LockFile.Read(LockFile.GetPath(manifest));
	}

	private static string ProjectXml(string packageId, string version, bool isLibrary) => $"""
		<Project Sdk="Cvolo.Sdk">
		  <PropertyGroup>
		    <OutputType>{(isLibrary ? "Library" : "Exe")}</OutputType>
		    <AssemblyName>{packageId}</AssemblyName>
		    <PackageId>{packageId}</PackageId>
		    <Version>{version}</Version>
		  </PropertyGroup>
		  <ItemGroup>
		    <PackageReference Include="{packageId}" Version="{version}" />
		  </ItemGroup>
		</Project>
		""";

	private static bool IsDigest(string? value)
	{
		return value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
	}

	private static void RequireClang()
	{
		if (NativeToolchain.FindClang() is null)
		{
			Assert.Skip("clang not available; package metadata boundary tests require clang/LLVM.");
		}
	}

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			try
			{
				Directory.Delete(_root, recursive: true);
			}
			catch (IOException)
			{
				// Compiler outputs can remain briefly locked on Windows; cleanup is best effort.
			}
		}
	}
}
