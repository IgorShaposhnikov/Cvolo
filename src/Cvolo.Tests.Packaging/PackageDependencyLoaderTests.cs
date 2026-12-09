using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Core.Layout;
using Cvolo.Analysis.ABI;
using Cvolo.Core.Packages;
using Cvolo.Packaging;
using Cvolo.Projects;
using NSec.Cryptography;
using Cvolo.Tests.Shared;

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
		Assert.Contains("'Foo@1.0.0'", exception.Message);
		Assert.Contains("'cvolo.package-api.v5'", exception.Message);
		Assert.Contains($"expected '{PackageApiMetadata.FormatId}'", exception.Message);
		Assert.Equal("Unsupported API metadata format 'cvolo.package-api.v5'.", exception.Detail);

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
		installer.InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));
		var loader = new PackageDependencyLoader(cache, installer);

		var exception = Assert.Throws<PackageException>(() => loader.Load(project, lockFile));

		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
		Assert.Contains("Rebuild the package", exception.Message);
		Assert.Contains("'Foo@1.0.0'", exception.Message);
		Assert.Contains("'cvolo.package-api.v5'", exception.Message);
		Assert.Contains($"expected '{PackageApiMetadata.FormatId}'", exception.Message);
		Assert.Equal("Unsupported API metadata format 'cvolo.package-api.v5'.", exception.Detail);
		Assert.Empty(Directory.EnumerateFiles(Path.Combine(project.ProjectDirectory, ".cvolo", "build"), "*", SearchOption.AllDirectories));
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

	/// <summary>
	/// The editor-only load retains independent verified packages, reports all
	/// direct failures and excludes their transitive dependents. The strict
	/// compiler load must still fail on the same graph.
	/// </summary>
	[Fact]
	public void LoadForAnalysis_ExcludesFailedPackagesAndTheirTransitiveDependents()
	{
		var project = CreateProject("partial-app", [new PackageReference("Alpha", "1.0.0"), new PackageReference("Good", "1.0.0"), new PackageReference("Missing", "1.0.0")]);
		var cache = new PackageCache(Path.Combine(_root, "cache-partial"));
		var installer = new PackageInstaller(cache);
		var alpha = CreateArchive("Alpha", "1.0.0", [0x41], dependencies: [new PackageReference("Middle", "1.0.0")]);
		var middle = CreateArchive("Middle", "1.0.0", [0x42], dependencies: [new PackageReference("Obsolete", "1.0.0")]);
		var obsolete = CreateArchive("Obsolete", "1.0.0", [0x43], apiFormat: "cvolo.package-api.v5");
		var good = CreateArchive("Good", "1.0.0", [0x44], bitcodeBytes: [],
			sourceBuffer: TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl"));

		foreach (var archive in new[] { alpha, middle, obsolete, good })
		{
			installer.InstallFromFile(archive);
		}

		var lockFile = new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["Alpha"] = new("1.0.0", LocalFeed.ComputeHash(alpha), new Dictionary<string, string> { ["Middle"] = "1.0.0" }),
				["Middle"] = new("1.0.0", LocalFeed.ComputeHash(middle), new Dictionary<string, string> { ["Obsolete"] = "1.0.0" }),
				["Obsolete"] = new("1.0.0", LocalFeed.ComputeHash(obsolete), new Dictionary<string, string>()),
				["Good"] = new("1.0.0", LocalFeed.ComputeHash(good), new Dictionary<string, string>()),
				["Missing"] = new("1.0.0", ValidHash("missing"), new Dictionary<string, string>())
			}
		};
		lockFile.Write(LockFile.GetPath(project));
		var loader = new PackageDependencyLoader(cache, installer);
		var locked = LockFile.Read(LockFile.GetPath(project));

		var analysis = loader.LoadForAnalysis(project, locked);

		Assert.Equal("Good", Assert.Single(analysis.Artifacts).PackageId);
		Assert.Equal(["Alpha", "Middle", "Missing", "Obsolete"], analysis.Failures.Select(failure => failure.PackageId).ToArray());
		var failures = analysis.Failures.ToDictionary(failure => failure.PackageId);
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, failures["Obsolete"].Code);
		Assert.Contains("Obsolete@1.0.0", failures["Obsolete"].Message);
		Assert.Contains("cvolo.package-api.v5", failures["Obsolete"].Message);
		Assert.Equal(PackageDiagnosticIds.LockOutOfSync, failures["Missing"].Code);
		Assert.Null(failures["Middle"].Code);
		Assert.Contains("Obsolete@1.0.0", failures["Middle"].Message);
		Assert.Null(failures["Alpha"].Code);
		Assert.Contains("Middle@1.0.0", failures["Alpha"].Message);
		Assert.Throws<PackageException>(() => loader.Load(project, locked));

		var mainPath = Path.Combine(project.ProjectDirectory, "Main.cvl");
		TestCases.CopyFile("PackageDependencyLoader/PartialAnalysis/Main.cvl", mainPath);
		var request = new ProjectUniverseRequest(project.ProjectDirectory, PackageCache: cache, RestorePackages: false);
		Assert.Throws<PackageException>(() => ProjectUniverseLoader.Load(request));

		var universe = ProjectUniverseLoader.Load(request with { AllowPartialPackageAnalysis = true });

		Assert.Contains(mainPath, universe.SourceFiles);
		Assert.Equal("Good", Assert.Single(universe.PackageArtifacts).PackageId);
		var external = Assert.Single(universe.ExternalUnits);
		Assert.Equal("Good", external.PackageId);
		Assert.Equal(ExternalSemanticUnitKind.PackageTemplate, external.Kind);
		Assert.Equal(analysis.Failures.ToArray(), universe.PackageFailures.ToArray());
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
	public void Load_ObjectOnlyHostSlice_WithSector5_UsesSourceFallback()
	{
		var project = CreateProject("source-fallback-app", [new PackageReference("Foo", "1.0.0")]);
		var source = CreateArchive(
			"Foo", "1.0.0", [0x10], bitcodeBytes: [],
			sourceBuffer: TestCases.ReadText("PackageDependencyLoader/SourceFallback/Implementation.cvl"));
		var cache = new PackageCache(Path.Combine(_root, "cache-source-fallback"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var artifact = Assert.Single(new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.True(artifact.UsesSourceFallback);
		Assert.Null(artifact.BitcodePath);
		Assert.Null(artifact.NativeObjectPath);
		Assert.Empty(artifact.TemplateUnits);
		Assert.Single(artifact.SourceFallbackUnits);
		var sourceFile = Assert.Single(artifact.SourceFiles!);
		Assert.Contains("System.Console.WriteLine", sourceFile.Source, StringComparison.Ordinal);
		Assert.Contains("System.Console", PackageSdkDependencyResolver.Collect([artifact]));
	}

	[Fact]
	public void Install_ForeignSlice_WithSector5_RewritesCacheForHostSourceFallback()
	{
		var project = CreateProject("foreign-source-fallback-app", [new PackageReference("Foo", "1.0.0")]);
		var foreignTriple = TargetTriple.HostTriple() + "-foreign";
		var source = CreateArchive(
			"Foo", "1.0.0", [0x10], bitcodeBytes: [0x42],
			sourceBuffer: TestCases.ReadText("PackageDependencyLoader/ForeignFallback/Implementation.cvl"),
			triple: foreignTriple);
		var cache = new PackageCache(Path.Combine(_root, "cache-foreign-source-fallback"));
		new PackageInstaller(cache).InstallFromFile(source);
		var lockFile = WriteLock(project, "Foo", "1.0.0", LocalFeed.ComputeHash(source));

		var artifact = Assert.Single(new PackageDependencyLoader(cache, new PackageInstaller(cache)).Load(project, lockFile));

		Assert.True(artifact.UsesSourceFallback);
		Assert.Null(artifact.BitcodePath);
		Assert.Single(artifact.SourceFallbackUnits);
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

	private string CreateArchive(
		string id,
		string version,
		byte[] objectBytes,
		byte[]? bitcodeBytes = null,
		string? sourceBuffer = null,
		string? triple = null,
		string apiFormat = PackageApiMetadata.FormatId,
		IReadOnlyList<PackageReference>? dependencies = null)
	{
		var path = Path.Combine(_root, $"{id}.{version}.{Guid.NewGuid():N}.cvlib");
		bitcodeBytes ??= [0x42];
		triple ??= TargetTriple.HostTriple();
		var slice = new CvlSliceEntry(triple, new(0, (ulong)objectBytes.Length), new(0, (ulong)bitcodeBytes.Length));
		var json = JsonSerializer.SerializeToUtf8Bytes(new
		{
			Format = "cvlib.slice-manifest.v1",
			PackageId = id,
			Version = version,
			Dependencies = dependencies ?? [],
			Slices = new[] { slice }
		});
		var layoutJson = new PackageApiMetadata
		{
			Format = apiFormat,
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = triple,
					PointerBytes = IntPtr.Size,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
				},
			],
		}.Serialize();
		var sector1 = new byte[4 + json.Length + layoutJson.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)json.Length);
		json.CopyTo(sector1, 4);
		layoutJson.CopyTo(sector1.AsSpan(4 + json.Length));
		var writer = new CvlArchiveWriter();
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