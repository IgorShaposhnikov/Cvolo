using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using Cvolo.Packaging;
using Cvolo.Projects;
using Cvolo.Tests.Shared;
using NSec.Cryptography;

namespace Cvolo.Tests.Packaging;

public sealed class PackageDependencyLoaderTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-dep-loader-" + Guid.NewGuid().ToString("N"));

	public PackageDependencyLoaderTests()
	{
		Directory.CreateDirectory(_root);
	}

	[Fact]
	public void Load_ExtractsLockedHostObjectIntoDeterministicProjectDirectory()
	{
		var project = CreateProject("app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x10, 0x20, 0x30, 0x40]);
		var cache = new PackageCache(Path.Combine(_root, "cache"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var artifacts = new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile);

		var artifact = Assert.Single(artifacts);
		Assert.Equal("Foo", artifact.PackageId);
		Assert.Equal("1.0.0", artifact.Version);
		Assert.False(string.IsNullOrEmpty(artifact.ArtifactFingerprint));
		Assert.NotNull(artifact.NativeObjectPath);
		Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 0x40 }, File.ReadAllBytes(artifact.NativeObjectPath!));
		Assert.Equal(new byte[] { 0x42 }, File.ReadAllBytes(artifact.BitcodePath!));
		Assert.StartsWith(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), artifact.BitcodePath!, StringComparison.OrdinalIgnoreCase);
		Assert.EndsWith(Path.Combine("foo", "1.0.0", "Foo.bc"), artifact.BitcodePath!, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Rejects obsolete compiled API metadata before extracting executable artifacts,
	/// including packages that still carry source files.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Load_ObsoleteCompiledApi_RequiresRebuild(bool includeSource)
	{
		var project = CreateProject("obsolete-api-app", [new PackageReference("Foo", "1.0.0")]);
		var sourceBuffer = includeSource ? TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl") : null;
		var source = CreateArchive("Foo", "1.0.0", [0x10], sourceBuffer: sourceBuffer, apiFormat: "cvolo.package-api.v5");
		var cache = new PackageCache(Path.Combine(_root, "cache-obsolete-api"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		void Load()
		{
			loader.Load(project, lockFile);
		}

		var exception = Assert.Throws<PackageException>(Load);
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
		Assert.Contains("Rebuild the package", exception.Message);

		var buildDirectory = Path.Combine(project.ProjectDirectory, ".cvolo", "build");
		Assert.Empty(Directory.EnumerateFiles(buildDirectory, "*.bc", SearchOption.AllDirectories));
	}

	/// <summary>
	/// An obsolete API cannot bypass the rebuild boundary through the source fallback path,
	/// including after the installer has thinned a foreign implementation slice.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Load_ObsoleteApi_WithSourceFallback_RequiresRebuild(bool foreignSlice)
	{
		var project = CreateProject("obsolete-fallback-app", [new PackageReference("Foo", "1.0.0")]);
		var triple = foreignSlice ? TargetTriple.HostTriple() + "-foreign" : TargetTriple.HostTriple();
		byte[] bitcode = foreignSlice ? [0x42] : [];
		var source = CreateArchive("Foo", "1.0.0", [0x10], bitcodeBytes: bitcode,
			sourceBuffer: TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl"),
			triple: triple, apiFormat: "cvolo.package-api.v5");
		var cache = new PackageCache(Path.Combine(_root, "cache-obsolete-fallback"));
		var installer = new PackageInstaller(cache);
		if (foreignSlice)
		{
			var installError = Assert.Throws<PackageException>(() => installer.InstallFromFile(source));
			Assert.Equal(PackageDiagnosticIds.MissingHostSlice, installError.Code);
			return;
		}

		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		var exception = Assert.Throws<PackageException>(() => loader.Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
		Assert.Contains("Rebuild the package", exception.Message);
		Assert.Empty(Directory.EnumerateFiles(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), "*", SearchOption.AllDirectories));
	}

	/// <summary>
	/// A cached archive produced for an incompatible backend is rejected before
	/// source fallback or implementation extraction, even when Sector 5 is available.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Load_IncompatibleBackendVersion_RequiresRebuild(bool includeSource)
	{
		var project = CreateProject("backend-app", [new PackageReference("Foo", "1.0.0")]);
		var sourceBuffer = includeSource ? TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl") : null;
		var source = CreateArchive("Foo", "1.0.0", [0x10], sourceBuffer: sourceBuffer, backendVersion: 999);
		var cache = new PackageCache(Path.Combine(_root, "cache-backend"));
		using (var archive = CvlArchiveReader.Read(source))
		{
			var metadata = PackageMetadata.Read(archive);
			var directory = cache.GetPackageDirectory(metadata.PackageId, metadata.Version);
			Directory.CreateDirectory(directory);
			File.Copy(source, Path.Combine(directory, metadata.PackageId + ".cvlib"));
			File.WriteAllText(Path.Combine(directory, ".metadata.json"), JsonSerializer.Serialize(
				new InstalledPackageMetadata(metadata.PackageId, metadata.Version, source, LocalFeed.ComputeHash(source), DateTimeOffset.UtcNow)));
		}

		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, new PackageInstaller(cache));

		var exception = Assert.Throws<PackageException>(() => loader.Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.IncompatibleBackendVersion, exception.Code);
		Assert.Contains("Rebuild the package", exception.Message);
		Assert.Empty(Directory.EnumerateFiles(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), "*.bc", SearchOption.AllDirectories));
	}

	/// <summary>
	/// A consumer target without a published slice and without a source bundle is rejected
	/// before extracting any implementation artifact.
	/// </summary>
	[Fact]
	public void Load_UnsupportedTargetSlice_WithoutSourceFallback_ReportsMissingTargetSlice()
	{
		var project = CreateProject("unsupported-target-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x10]);
		var cache = new PackageCache(Path.Combine(_root, "cache-unsupported-target"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		var exception = Assert.Throws<PackageException>(
			() => loader.Load(project, lockFile, targetTriple: "aarch64-unknown-none", pointerBytes: 8));

		Assert.Equal(CvlFormatDiagnosticIds.MissingTargetSlice, exception.Code);
		Assert.Contains("no host slice", exception.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Empty(Directory.EnumerateFiles(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), "*.bc", SearchOption.AllDirectories));
	}

	[Fact]
	public void Load_Twice_ProducesByteIdenticalObjects()
	{
		var project = CreateProject("determinism-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0xDE, 0xAD, 0xBE, 0xEF]);
		var cache = new PackageCache(Path.Combine(_root, "cache-determinism"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		var first = Assert.Single(loader.Load(project, lockFile));
		var firstObjectBytes = File.ReadAllBytes(first.NativeObjectPath!);
		var firstBitcodeBytes = File.ReadAllBytes(first.BitcodePath!);
		var firstObjectPath = first.NativeObjectPath;
		var firstBitcodePath = first.BitcodePath;

		var second = Assert.Single(loader.Load(project, lockFile));
		var secondObjectBytes = File.ReadAllBytes(second.NativeObjectPath!);
		var secondBitcodeBytes = File.ReadAllBytes(second.BitcodePath!);

		Assert.Equal(firstObjectPath, second.NativeObjectPath);
		Assert.Equal(firstBitcodePath, second.BitcodePath);
		Assert.Equal(firstObjectBytes, secondObjectBytes);
		Assert.Equal(firstBitcodeBytes, secondBitcodeBytes);
	}

	/// <summary>
	/// A verified archive cannot authorize an unrelated existing slice
	/// in the deterministic extraction cache, even at the same length.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Load_RejectsReplacedExtractedImplementation(bool bitcode)
	{
		var project = CreateProject("replaced-artifact", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x10]);
		var cache = new PackageCache(Path.Combine(_root, "cache-replaced"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);
		var artifact = Assert.Single(loader.Load(project, lockFile));
		Assert.Equal(artifact.BitcodePath, artifact.GetVerifiedBitcodePath());
		var path = bitcode ? artifact.BitcodePath! : artifact.NativeObjectPath!;
		File.WriteAllBytes(path, [0xFF]);

		var exception = Assert.Throws<PackageException>(() => loader.Load(project, lockFile));
		Assert.Equal(PackageDiagnosticIds.ExtractedArtifactMismatch, exception.Code);
		Assert.Equal(new byte[] { 0xFF }, File.ReadAllBytes(path));
	}

	/// <summary>
	/// Link input verification rejects replacement, removal or a path
	/// without an archive-derived receipt after package selection.
	/// </summary>
	[Theory]
	[InlineData(true, 0)]
	[InlineData(true, 1)]
	[InlineData(true, 2)]
	[InlineData(false, 0)]
	[InlineData(false, 1)]
	[InlineData(false, 2)]
	public void SelectedImplementation_RejectsChangedLinkInput(bool bitcode, int mutation)
	{
		var project = CreateProject("changed-link-input", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x10]);
		var cache = new PackageCache(Path.Combine(_root, "cache-link-input"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var artifact = Assert.Single(new PackageDependencyLoader(cache, installer).Load(project, lockFile));
		Assert.NotNull(bitcode ? artifact.BitcodeFingerprint : artifact.NativeObjectFingerprint);
		var path = bitcode ? artifact.BitcodePath! : artifact.NativeObjectPath!;
		Assert.Equal(path, bitcode ? artifact.GetVerifiedBitcodePath() : artifact.GetVerifiedNativeObjectPath());
		switch (mutation)
		{
			case 0:
				File.WriteAllBytes(path, [0xFF]);
				break;
			case 1:
				File.Delete(path);
				break;
			case 2:
				artifact = new ResolvedPackageArtifacts(artifact.PackageId, artifact.Version, bitcode ? null : path, bitcode ? path : null,
					artifact.ApiMetadata, artifact.NativeLibraries, artifact.TemplateUnits, artifact.SourceFallbackUnits, false);
				break;
		}

		var exception = Assert.Throws<PackageException>(() => bitcode ? artifact.GetVerifiedBitcodePath() : artifact.GetVerifiedNativeObjectPath());
		Assert.Equal(PackageDiagnosticIds.ExtractedArtifactMismatch, exception.Code);
	}

	[Fact]
	public void Load_BitcodePackage_ExtractsVerifiedSourceFiles()
	{
		var project = CreateProject("source-app", [new PackageReference("Foo", "1.0.0")]);
		var sourceDirectory = Path.Combine(_root, "source-app-src");
		Directory.CreateDirectory(Path.Combine(sourceDirectory, "Native"));
		TestCases.CopyFile("PackageDependencyLoader/SourceBundle/API.cvl", Path.Combine(sourceDirectory, "API.cvl"));
		TestCases.CopyFile("PackageDependencyLoader/SourceBundle/Native/Impl.cvl", Path.Combine(sourceDirectory, "Native", "Impl.cvl"));
		var sourceBuffer = PackageSourceBundle.Build(
			[Path.Combine(sourceDirectory, "API.cvl"), Path.Combine(sourceDirectory, "Native", "Impl.cvl")],
			sourceDirectory);
		var source = CreateArchive("Foo", "1.0.0", [0x10], sourceBuffer: sourceBuffer);
		var cache = new PackageCache(Path.Combine(_root, "cache-source"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var artifact = Assert.Single(new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.NotNull(artifact.SourceFiles);
		Assert.Equal(2, artifact.SourceFiles!.Count);
		var api = Assert.Single(artifact.SourceFiles, file => file.RelativePath == "API.cvl");
		Assert.Equal("Foo", api.PackageId);
		Assert.Equal("1.0.0", api.Version);
		Assert.Equal(TestCases.ReadText("PackageDependencyLoader/SourceBundle/API.cvl"), api.Source);
		Assert.Equal(api.Source, File.ReadAllText(api.FilePath));
		Assert.StartsWith(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), api.FilePath, StringComparison.OrdinalIgnoreCase);
		Assert.Contains(Path.Combine("foo", "1.0.0", "source"), api.FilePath, StringComparison.OrdinalIgnoreCase);
		Assert.EndsWith(Path.Combine("source", "Native", "Impl.cvl"), Assert.Single(artifact.SourceFiles, file => file.RelativePath == "Native/Impl.cvl").FilePath, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void Load_SourceBundleEscapingPackageDirectory_IsRejected()
	{
		var project = CreateProject("escaping-source-app", [new PackageReference("Foo", "1.0.0")]);
		var projectDirectory = Path.Combine(_root, "escaping-project");
		Directory.CreateDirectory(projectDirectory);
		var outsideSource = Path.Combine(_root, "outside.cvl");
		TestCases.CopyFile("PackageDependencyLoader/Escaping/Outside.cvl", outsideSource);
		var sourceBuffer = PackageSourceBundle.Build([outsideSource], projectDirectory);
		var source = CreateArchive("Foo", "1.0.0", [0x10], sourceBuffer: sourceBuffer);
		var cache = new PackageCache(Path.Combine(_root, "cache-escaping-source"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var exception = Assert.Throws<PackageException>(
			() => new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.InvalidSourceBundle, exception.Code);
	}

	[Fact]
	public async Task Load_ConcurrentBuilds_ShareAtomicExtractionWithoutDeletingEachOthersArtifacts()
	{
		var project = CreateProject("parallel-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0xCA, 0xFE, 0xBA, 0xBE]);
		var cache = new PackageCache(Path.Combine(_root, "cache-parallel"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		var loads = Enumerable.Range(0, 8)
			.Select(_ => Task.Run(() => Assert.Single(loader.Load(project, lockFile))))
			.ToArray();
		var artifacts = await Task.WhenAll(loads);

		var first = artifacts[0];
		Assert.All(artifacts, artifact =>
		{
			Assert.Equal(first.NativeObjectPath, artifact.NativeObjectPath);
			Assert.Equal(first.BitcodePath, artifact.BitcodePath);
			Assert.Equal(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE }, File.ReadAllBytes(artifact.NativeObjectPath!));
			Assert.Equal(new byte[] { 0x42 }, File.ReadAllBytes(artifact.BitcodePath!));
		});

		var packageDirectory = Path.GetDirectoryName(first.BitcodePath!)!;
		Assert.Empty(Directory.EnumerateFiles(packageDirectory, "*.tmp_*", SearchOption.TopDirectoryOnly));
	}

	[Fact]
	public void Load_UsesAllLockedPackagesIncludingTransitivesInDeterministicOrder()
	{
		var project = CreateProject("transitive-app", [new PackageReference("Zulu", "1.0.0")]);
		var cache = new PackageCache(Path.Combine(_root, "cache"));
		var zulu = CreateArchive("Zulu", "1.0.0", [0x5A]);
		var alpha = CreateArchive("Alpha", "2.0.0", [0x41]);
		new PackageInstaller(cache).InstallFromFile(zulu);
		new PackageInstaller(cache).InstallFromFile(alpha);
		var lockFile = new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["Zulu"] = new("1.0.0", LocalFeed.ComputeHash(zulu), new Dictionary<string, string> { ["Alpha"] = "2.0.0" }),
				["Alpha"] = new("2.0.0", LocalFeed.ComputeHash(alpha), new Dictionary<string, string>())
			}
		};
		lockFile.Write(LockFile.GetPath(project));

		var artifacts = new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, LockFile.Read(LockFile.GetPath(project)));

		Assert.Equal(["Alpha", "Zulu"], artifacts.Select(a => a.PackageId).ToArray());
	}

	[Fact]
	public void Load_BitcodeOnlyHostSlice_IsValidForPhase4Build()
	{
		var project = CreateProject("bitcode-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", []);
		var cache = new PackageCache(Path.Combine(_root, "cache"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var artifact = Assert.Single(new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Null(artifact.NativeObjectPath);
		Assert.Equal(new byte[] { 0x42 }, File.ReadAllBytes(artifact.BitcodePath!));
	}

	[Fact]
	public void Load_NativeObjectOnlyHostSlice_ReportsBitcodeUnavailable()
	{
		var project = CreateProject("object-only-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x10], bitcodeBytes: []);
		var cache = new PackageCache(Path.Combine(_root, "cache-object-only"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var ex = Assert.Throws<PackageException>(() => new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.BitcodeUnavailable, ex.Code);
	}

	[Fact]
	public void Load_ObjectOnlyHostSlice_WithSector5_RejectsSourceFallback()
	{
		var project = CreateProject("source-fallback-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive(
			"Foo", "1.0.0", [0x10], bitcodeBytes: [],
			sourceBuffer: TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl"));
		var cache = new PackageCache(Path.Combine(_root, "cache-source-fallback"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var error = Assert.Throws<PackageException>(() =>
			new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.BitcodeUnavailable, error.Code);
		Assert.Contains("source fallback is retired", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void Install_ForeignSlice_WithSector5_IsRejectedWithoutHostSlice()
	{
		var project = CreateProject("foreign-source-fallback-app", [new PackageReference("Foo", "1.0.0")]);
		var foreignTriple = TargetTriple.HostTriple() + "-foreign";
		var source = CreateArchive(
			"Foo", "1.0.0", [0x10], bitcodeBytes: [0x42],
			sourceBuffer: TestCases.ReadText("PackageDependencyLoader/ForeignFallback/Implementation.cvl"),
			triple: foreignTriple);
		var cache = new PackageCache(Path.Combine(_root, "cache-foreign-source-fallback"));
		var error = Assert.Throws<PackageException>(() => new PackageInstaller(cache).InstallFromFile(source));

		Assert.Equal(PackageDiagnosticIds.MissingHostSlice, error.Code);
	}

	[Fact]
	public void Load_MissingCachedPackage_ReportsLockOutOfSync()
	{
		var project = CreateProject("missing-app", [new PackageReference("Foo", "1.0.0")]);
		var cache = new PackageCache(Path.Combine(_root, "cache"));
		var lockFile = WriteLock(project, "Foo", "1.0.0", ValidHash("foo"));

		var ex = Assert.Throws<PackageException>(() => new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.LockOutOfSync, ex.Code);
		Assert.Contains("cvolo pkg install", ex.Message);
	}

	[Fact]
	public void Load_CacheMetadataHashMismatch_ReportsCVLP3032()
	{
		var project = CreateProject("hash-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x01, 0x02]);
		var cache = new PackageCache(Path.Combine(_root, "cache"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", ValidHash("different"));

		var ex = Assert.Throws<PackageException>(() => new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.BuildCacheContentMismatch, ex.Code);
	}

	[Fact]
	public void Load_TamperedCachedArchive_WithoutSourceFallback_ReportsCVLF1904()
	{
		var project = CreateProject("tamper-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive("Foo", "1.0.0", [0x01, 0x02, 0x03]);
		var cache = new PackageCache(Path.Combine(_root, "cache"));
		var installed = new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		long sector2Offset;
		using (var archive = CvlArchiveReader.Read(installed.OutputPath, verifySignature: false))
			sector2Offset = checked((long)archive.Sectors[1].Offset);
		using (var stream = File.OpenWrite(installed.OutputPath))
		{
			stream.Position = sector2Offset;
			stream.WriteByte(0xFF);
		}

		var ex = Assert.Throws<PackageException>(() => new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.Equal(CvlFormatDiagnosticIds.FatalStripSource, ex.Code);
	}

	private ProjectManifest CreateProject(string name, IReadOnlyList<PackageReference> dependencies)
	{
		var directory = Path.Combine(_root, name);
		Directory.CreateDirectory(directory);
		var references = string.Join(Environment.NewLine, dependencies.Select(d => $"    <PackageReference Include=\"{d.Id}\" Version=\"{d.Version}\" />"));
		var itemGroup = dependencies.Count == 0 ? string.Empty : $"\n  <ItemGroup>\n{references}\n  </ItemGroup>";
		File.WriteAllText(Path.Combine(directory, "App.cvlproj"), $$"""
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>{{itemGroup}}
</Project>
""");
		return ProjectManifest.Load(directory);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Load_StaleSpecializationEvidenceSchema_RequiresRebuild(bool includeSource)
	{
		var project = CreateProject("stale-evidence-app", [new PackageReference("Foo", "1.0.0")]);
		var sourceBuffer = includeSource ? TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl") : null;
		var source = CreateArchive("Foo", "1.0.0", [0x10], sourceBuffer: sourceBuffer, evidenceSchemaVersion: 2);
		var cache = new PackageCache(Path.Combine(_root, "cache-stale-evidence"));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		var exception = Assert.Throws<PackageException>(() => loader.Load(project, lockFile));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
		Assert.Contains("evidence schema version", exception.Message + exception.Detail, StringComparison.OrdinalIgnoreCase);
		Assert.Empty(Directory.EnumerateFiles(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), "*", SearchOption.AllDirectories));
	}

	private string CreateArchive(
		string id,
		string version,
		byte[] objectBytes,
		byte[]? bitcodeBytes = null,
		string? sourceBuffer = null,
		string? triple = null,
		string apiFormat = PackageApiMetadata.FormatId,
		ushort backendVersion = 210,
		int evidenceSchemaVersion = 1)
	{
		var path = Path.Combine(_root, $"{id}.{version}.{Guid.NewGuid():N}.cvlib");
		bitcodeBytes ??= [0x42];
		triple ??= TargetTriple.HostTriple();
		var slice = new CvlSliceEntry(triple, new(0, (ulong)objectBytes.Length), new(0, (ulong)bitcodeBytes.Length));
		var json = JsonSerializer.SerializeToUtf8Bytes(new
		{
			Format = "cvlib.slice-manifest.v1",
			MetadataSchemaVersion = PackageMetadata.CurrentSchemaVersion,
			PackageId = id,
			Version = version,
			Dependencies = Array.Empty<PackageReference>(),
			Slices = new[] { slice }
		});
		var sourceLayout = new PackageApiTargetLayout
		{
			Target = triple,
			PointerBytes = IntPtr.Size,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			PublicationMode = PackageApiTargetLayout.VerifiedPublicationMode,
			DeferredSdkContracts = new Dictionary<string, string>(),
			VerifiedClosureRevision = PackageApiTargetLayout.CurrentVerifiedClosureRevision,
			VerifiedDependencies = [],
			RequiresHostedRuntime = false,
			VerifiedContractRevision = PackageApiTargetLayout.CurrentVerifiedContractRevision,
			VerifiedEffectRevision = PackageApiTargetLayout.CurrentVerifiedEffectRevision,
			VerifiedEffectSummaries = [],
			ProducerPlans = new Dictionary<string, StructLayoutPlan>(),
			ProducerUnionPlans = new Dictionary<string, UnionLayoutPlan>(),
		};
		var layoutJson = new PackageApiMetadata
		{
			Format = apiFormat,
			EvidenceSchemaVersion = evidenceSchemaVersion,
			TargetLayouts = [PackageApiTargetLayout.FromProducer([], sourceLayout)],
		}.Serialize();
		var sector1 = new byte[4 + json.Length + layoutJson.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)json.Length);
		json.CopyTo(sector1, 4);
		layoutJson.CopyTo(sector1.AsSpan(4 + json.Length));
		var writer = new CvlArchiveWriter { IntendedLlvmBackendVersion = backendVersion };
		writer.SetSector(1, sector1);
		writer.SetSector(2, objectBytes);
		writer.SetSector(3, bitcodeBytes);
		if (sourceBuffer is not null)
			writer.SetSourceBuffer(sourceBuffer);
		using var key = Key.Create(SignatureAlgorithm.Ed25519);
		writer.Write(path, key);
		return path;
	}

	private static LockFile WriteLock(ProjectManifest project, string id, string version, string contentHash)
	{
		var lockFile = new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				[id] = new(version, contentHash, new Dictionary<string, string>())
			}
		};
		lockFile.Write(LockFile.GetPath(project));
		return LockFile.Read(LockFile.GetPath(project));
	}

	private static string ValidHash(string value) =>
		"blake3:" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(value)).PadRight(64, '0')[..64];

	public void Dispose()
	{
		if (Directory.Exists(_root))
			Directory.Delete(_root, recursive: true);
	}
}
