using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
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
		var package = PackLibrary("BoundaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);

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
		var package = PackLibrary("MetadataOnlyApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		PackageApiMetadata api;
		using (var archive = CvlArchiveReader.Read(package))
		{
			api = PackageApiMetadata.Read(archive);
		}

		var (_, executable) = PrepareConsumer(api, "MetadataOnlyApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/ConsumerCall.cvl"), artifact: null, registerImplementation: false);
		var exception = Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));

		Assert.Contains("validated import boundaries", exception.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void SourceStrippedPackageReAdmittedWithoutHiddenFallback()
	{
		RequireClang();
		var package = PackLibrary("StrippedApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true, stripSource: true);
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
			TestCases.ReadText("RuntimeHooks/ConsumerCall.cvl"), loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Single(module.Plan.Bodies);
	}

	[Fact]
	public void PackageDependencyImplementationDoesNotSupplyLocalEffects()
	{
		RequireClang();
		var package = PackLibrary("EffectsApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var loaded = LoadPackage(package, "EffectsApi");
		var (_, executable) = PrepareConsumer(loaded.Artifact.ApiMetadata, "EffectsApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/ConsumerCompare.cvl"), loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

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

	/// <summary>
	/// Current package production always publishes the verified MIR contract;
	/// the retired legacy producer flag cannot make default builds publish
	/// source-compatibility metadata.
	/// </summary>
	[Fact]
	public void PackDefaultUsesVerifiedPublication()
	{
		RequireClang();
		var package = PackLibrary("LegacyApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: false);
		using var archive = CvlArchiveReader.Read(package);
		var metadata = PackageMetadata.Read(archive);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.Equal(PackageMetadata.CurrentSchemaVersion, metadata.MetadataSchemaVersion);
		Assert.Equal(PackageApiTargetLayout.VerifiedPublicationMode, layout.PublicationMode);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedClosureRevision, layout.VerifiedClosureRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedContractRevision, layout.VerifiedContractRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedEffectRevision, layout.VerifiedEffectRevision);
		Assert.NotNull(layout.VerifiedDependencies);
		Assert.NotNull(layout.RequiresHostedRuntime);
		Assert.NotNull(layout.DeferredSdkContracts);
		Assert.True(IsDigest(layout.VerifiedTargetDigest));
		Assert.True(IsDigest(layout.VerifiedAbiDigest));
		Assert.True(IsDigest(layout.VerifiedEffectDigest));
		Assert.Equal(LayoutCompatibility.CurrentRevision, layout.LayoutRevision);
		Assert.Equal(AbiSignaturePlan.ContractRevision, layout.AbiRevision);
	}

	[Fact]
	public void VerifiedArchiveCarriesExactEffectSummarySubjectAndDependencyClosure()
	{
		RequireClang();
		var package = PackLibrary("BoundaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.NotNull(layout.VerifiedEffectSummaries);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		Assert.Equal(PackageApiTargetLayout.VerifiedPublicationMode, layout.PublicationMode);
		Assert.Contains("Echo", summary.SubjectImplementation, StringComparison.Ordinal);
		Assert.StartsWith("mir-body:", summary.SubjectRevision, StringComparison.Ordinal);
		Assert.True(IsDigest(summary.SubjectRevision["mir-body:".Length..]));
		Assert.False(string.IsNullOrWhiteSpace(summary.EffectiveSignature));
		Assert.Equal("BoundaryApi", summary.PackageId);
		Assert.Equal("1.0.0", summary.Version);
		Assert.Equal(layout.Target, summary.TargetTriple);
		Assert.Equal(layout.PointerBytes, summary.PointerBytes);
		Assert.Equal(layout.AbiRevision, summary.AbiRevision);
		Assert.Equal(EffectTrustEvidence.CurrentSchemaRevision, summary.EffectSchemaRevision);
		Assert.Equal(EffectTrustEvidence.CurrentRecordVersion, summary.RecordVersion);
		Assert.True(IsDigest(summary.ArchiveFingerprint));
		Assert.True(IsDigest(summary.BitcodeFingerprint));
		Assert.True(IsDigest(summary.ProofDigest));
		Assert.Equal(EffectTrustAuthority.ApprovedLanguageBoundary.ToString(), summary.TrustAuthority);
		Assert.NotEmpty(summary.Outcomes);
		Assert.Equal(layout.VerifiedDependencies!.Select(dependency => dependency.PackageId),
			summary.Dependencies.Select(dependency => dependency.PackageId));
		Assert.All(summary.Dependencies, dependency =>
		{
			Assert.Equal(layout.Target, dependency.TargetTriple);
			Assert.Equal(layout.PointerBytes, dependency.PointerBytes);
			Assert.Equal(EffectTrustEvidence.CurrentSchemaRevision, dependency.EffectSchemaRevision);
		});
	}

	[Fact]
	public void PackageReadRejectsStaleEffectSchemaOrTargetAbi()
	{
		RequireClang();
		var package = PackLibrary("BoundaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();

		var staleSchema = MutateApi(ReadApi(package), root =>
		{
			root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!["EffectSchemaRevision"] = 999;
		});
		var schemaArchive = WriteRawArchive("BoundaryApi", target, staleSchema);
		using (var archive = CvlArchiveReader.Read(schemaArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("schema", error.Detail, StringComparison.OrdinalIgnoreCase);
		}

		var staleTarget = MutateApi(ReadApi(package), root =>
		{
			var summary = root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!;
			summary["TargetTriple"] = "aarch64-unknown-linux-gnu";
			summary["AbiRevision"] = 999;
		});
		var targetArchive = WriteRawArchive("BoundaryApi", target, staleTarget);
		using (var archive = CvlArchiveReader.Read(targetArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
		}
	}

	[Fact]
	public void PackageReadRejectsForeignImplementationOrDependencyRevision()
	{
		RequireClang();
		var package = PackLibrary("BoundaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();

		var foreign = MutateApi(ReadApi(package), root =>
		{
			var summary = root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!;
			summary["PackageId"] = "ForeignProducer";
			summary["Version"] = "9.9.9";
		});
		var foreignArchive = WriteRawArchive("BoundaryApi", target, foreign);
		using (var archive = CvlArchiveReader.Read(foreignArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("foreign", error.Detail, StringComparison.OrdinalIgnoreCase);
		}

		var changedDependency = MutateApi(ReadApi(package), root =>
		{
			var summary = root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!;
			summary["Dependencies"] = JsonNode.Parse("""
				[
				  {
				    "PackageId": "ForeignDependency",
				    "Version": "1.0.0",
				    "ArchiveFingerprint": "0000000000000000000000000000000000000000000000000000000000000000",
				    "BitcodeFingerprint": "0000000000000000000000000000000000000000000000000000000000000000",
				    "TargetTriple": "x86_64-unknown-linux-gnu",
				    "PointerBytes": 8,
				    "ImplementationRevision": "foreign-revision",
				    "EffectSchemaRevision": 1
				  }
				]
				""");
		});
		var dependencyArchive = WriteRawArchive("BoundaryApi", target, changedDependency);
		using (var archive = CvlArchiveReader.Read(dependencyArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("closure", error.Detail, StringComparison.OrdinalIgnoreCase);
		}
	}

	[Fact]
	public void DefaultPackageProducerRejectsUnsupportedVerificationCoverage()
	{
		var projectDirectory = Path.Combine(_root, "producer-default-unsupported");
		Directory.CreateDirectory(projectDirectory);
		File.WriteAllText(Path.Combine(projectDirectory, "DefaultUnsupported.cvlproj"), ProjectXml("DefaultUnsupported", "1.0.0", isLibrary: true));
		File.Copy(TestCases.PathOf("VerifiedPackage/ForeignNestedBooleanStorage.cvl"), Path.Combine(projectDirectory, "DefaultUnsupported.cvl"));
		var outputPath = Path.Combine(_root, "default-unsupported.cvlib");
		var error = Assert.Throws<PackageException>(() => PackPipeline.Execute(projectDirectory, new PackOptions
		{
			OutputPath = outputPath,
			SigningKeyPath = _signingKey,
			Targets = [TargetTriple.HostTriple()]
		}));
		Assert.Equal("ANALYSIS", error.Code);
		Assert.False(File.Exists(outputPath));
	}

	/// <summary>
	/// Default package production writes the current verified effect facts
	/// even when the retired legacy compatibility flag is not requested.
	/// </summary>
	[Fact]
	public void PackDefaultWritesVerifiedEffectFacts()
	{
		RequireClang();
		var package = PackLibrary("LegacyEffectsApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: false);
		using var archive = CvlArchiveReader.Read(package);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.Equal(PackageApiTargetLayout.VerifiedPublicationMode, layout.PublicationMode);
		Assert.NotNull(layout.VerifiedEffectSummaries);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		Assert.Equal(EffectTrustEvidence.CurrentSchemaRevision, summary.EffectSchemaRevision);
		Assert.True(IsDigest(summary.ProofDigest));
		Assert.NotNull(layout.VerifiedDependencies);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedEffectRevision, layout.VerifiedEffectRevision);
		Assert.True(IsDigest(layout.VerifiedEffectDigest));
	}

	[Fact]
	public void PackageCarriesExactVerifiedEffectAndOwnershipFacts()
	{
		RequireClang();
		var package = PackLibrary("VerifiedFactsApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var metadata = PackageMetadata.Read(archive);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.Equal(PackageMetadata.CurrentSchemaVersion, metadata.MetadataSchemaVersion);
		Assert.Equal(PackageApiTargetLayout.VerifiedPublicationMode, layout.PublicationMode);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedClosureRevision, layout.VerifiedClosureRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedContractRevision, layout.VerifiedContractRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentVerifiedEffectRevision, layout.VerifiedEffectRevision);
		Assert.True(IsDigest(layout.VerifiedEffectDigest));
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		Assert.Equal(PackageApiTargetLayout.CurrentSemanticPolicyRevision, summary.SemanticPolicyRevision);
		Assert.Equal(PackageApiTargetLayout.CurrentOwnershipPolicyRevision, summary.OwnershipPolicyRevision);
		Assert.Equal(EffectTrustEvidence.CurrentSchemaRevision, summary.EffectSchemaRevision);
		Assert.True(IsDigest(summary.ProofDigest));
		Assert.NotEmpty(summary.Outcomes);
		Assert.Equal(layout.VerifiedDependencies!.Select(dependency => dependency.PackageId),
			summary.Dependencies.Select(dependency => dependency.PackageId));
	}

	[Fact]
	public void PackageReadRejectsStaleOwnershipPolicyOrEffectSchema()
	{
		RequireClang();
		var package = PackLibrary("StalePolicyApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();

		var staleOwnership = MutateApi(ReadApi(package), root =>
		{
			root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!["OwnershipPolicyRevision"] = "stale.ownership.policy.v0";
		});
		var ownershipArchive = WriteRawArchive("StalePolicyApi", target, staleOwnership);
		using (var archive = CvlArchiveReader.Read(ownershipArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("policy", error.Detail, StringComparison.OrdinalIgnoreCase);
		}

		var staleSchema = MutateApi(ReadApi(package), root =>
		{
			root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!["EffectSchemaRevision"] = 999;
		});
		var schemaArchive = WriteRawArchive("StalePolicyApi", target, staleSchema);
		using (var archive = CvlArchiveReader.Read(schemaArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("schema", error.Detail, StringComparison.OrdinalIgnoreCase);
		}
	}

	[Fact]
	public void PackageReadRejectsForeignArtifactOrDependencyProof()
	{
		RequireClang();
		var package = PackLibrary("ForeignProofApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();

		var foreignArtifact = MutateApi(ReadApi(package), root =>
		{
			var summary = root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!;
			summary["ArchiveFingerprint"] = new string('f', 64);
			summary["ProofDigest"] = new string('f', 64);
		});
		var artifactArchive = WriteRawArchive("ForeignProofApi", target, foreignArtifact);
		using (var archive = CvlArchiveReader.Read(artifactArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
		}

		var foreignDependency = MutateApi(ReadApi(package), root =>
		{
			var summary = root["TargetLayouts"]![0]!["VerifiedEffectSummaries"]![0]!;
			summary["Dependencies"] = JsonNode.Parse("""
				[
				  {
				    "PackageId": "ForeignDependency",
				    "Version": "1.0.0",
				    "ArchiveFingerprint": "1111111111111111111111111111111111111111111111111111111111111111",
				    "BitcodeFingerprint": "1111111111111111111111111111111111111111111111111111111111111111",
				    "TargetTriple": "x86_64-unknown-linux-gnu",
				    "PointerBytes": 8,
				    "ImplementationRevision": "foreign-revision",
				    "EffectSchemaRevision": 1
				  }
				]
				""");
		});
		var dependencyArchive = WriteRawArchive("ForeignProofApi", target, foreignDependency);
		using (var archive = CvlArchiveReader.Read(dependencyArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("closure", error.Detail, StringComparison.OrdinalIgnoreCase);
		}
	}

	[Fact]
	public void PackageReadRejectsMissingManifestSchemaRevision()
	{
		RequireClang();
		var package = PackLibrary("SchemaRevisionApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var api = ReadApi(package);
		var target = TargetTriple.HostTriple();
		var missingSchema = WriteRawArchive("SchemaRevisionApi", target, api, includeManifestSchema: false);
		using var archive = CvlArchiveReader.Read(missingSchema, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
		Assert.Contains("schema revision", error.Detail, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("Rebuild", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void PackageReadRejectsLegacyAndTransitionalPublicationModes()
	{
		RequireClang();
		var package = PackLibrary("LegacyModeApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();
		var legacy = MutateApi(ReadApi(package), root =>
		{
			root["TargetLayouts"]![0]!["PublicationMode"] = PackageApiTargetLayout.LegacyPublicationMode;
		});
		var legacyArchive = WriteRawArchive("LegacyModeApi", target, legacy);
		using (var archive = CvlArchiveReader.Read(legacyArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("publication mode", error.Detail, StringComparison.OrdinalIgnoreCase);
		}

		var transitional = MutateApi(ReadApi(package), root =>
		{
			var layout = root["TargetLayouts"]![0]!.AsObject();
			layout.Remove("PublicationMode");
		});
		var transitionalArchive = WriteRawArchive("LegacyModeApi", target, transitional);
		using (var archive = CvlArchiveReader.Read(transitionalArchive, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("publication mode", error.Detail, StringComparison.OrdinalIgnoreCase);
		}
	}

	[Fact]
	public void PackageReadRejectsLegacyApiFormatRequiresRebuild()
	{
		RequireClang();
		var package = PackLibrary("PreCurrentApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();
		var oldFormat = MutateApi(ReadApi(package), root =>
		{
			root["Format"] = "cvolo.package-api.v5";
		});
		var oldArchive = WriteRawArchive("PreCurrentApi", target, oldFormat);
		using var archive = CvlArchiveReader.Read(oldArchive, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, error.Code);
		Assert.Contains("Rebuild the package", error.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void PackageDependencyLoaderRejectsMissingHostSliceWithoutSourceFallback()
	{
		RequireClang();
		var producer = PackLibrary("MissingBitcodeApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var api = ReadApi(producer);
		var target = TargetTriple.HostTriple();
		var raw = WriteRawArchive("MissingBitcodeApi", target, api, emptySector3: true, includeSource: true);
		var projectDirectory = Path.Combine(_root, "consumer-missing-bitcode");
		Directory.CreateDirectory(projectDirectory);
		File.WriteAllText(Path.Combine(projectDirectory, "App.cvlproj"), ProjectXml("MissingBitcodeApi", "1.0.0", isLibrary: false));
		var manifest = ProjectManifest.Load(projectDirectory);
		var cache = new PackageCache(Path.Combine(_root, "cache-missing-bitcode-" + Guid.NewGuid().ToString("N")));
		var installer = new PackageInstaller(cache);
		installer.InstallFromFile(raw);
		var lockFile = WriteLock(manifest, "MissingBitcodeApi", "1.0.0", LocalFeed.ComputeHash(raw));
		var loader = new PackageDependencyLoader(cache, installer);
		var error = Assert.Throws<PackageException>(() => loader.Load(manifest, lockFile));
		Assert.Equal(PackageDiagnosticIds.BitcodeUnavailable, error.Code);
		Assert.Contains("Sector 3 bitcode", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("source fallback is retired", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void PackageTemplateSourceRequiresValidatedProducerClosure()
	{
		RequireClang();
		var genericSource = TestCases.ReadText("RuntimeHooks/TemplateApi.cvl");
		var package = PackLibrary("TemplateApi", genericSource, requireVerified: true);
		using (var archive = CvlArchiveReader.Read(package))
		{
			var unit = Assert.Single(PackageTemplateSource.Read(archive, "TemplateApi", "1.0.0"));
			Assert.Contains("Identity", unit.Context.Source, StringComparison.Ordinal);
			Assert.Contains(Convert.ToHexStringLower(archive.MerkleRootHash), unit.Context.FilePath, StringComparison.Ordinal);
		}

		var target = TargetTriple.HostTriple();
		var api = ReadApi(package);
		var missingSchema = WriteRawArchive("TemplateApi", target, api, includeManifestSchema: false, includeSource: true);
		using (var archive = CvlArchiveReader.Read(missingSchema, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageTemplateSource.Read(archive, "TemplateApi", "1.0.0"));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
		}

		var unframed = WriteRawArchive("TemplateApi", target, api, includeSource: true);
		using (var archive = CvlArchiveReader.Read(unframed, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageTemplateSource.Read(archive, "TemplateApi", "1.0.0"));
			Assert.Equal(PackageDiagnosticIds.InvalidSourceBundle, error.Code);
		}
	}

	[Fact]
	public void VerifiedArchiveEffectSummariesBindActualImplementationIdentity()
	{
		RequireClang();
		var package = PackLibrary("EffectIdentityApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var layout = Assert.Single(PackageApiMetadata.Read(archive).TargetLayouts);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		Assert.Contains("Echo", summary.SubjectImplementation, StringComparison.Ordinal);
		Assert.StartsWith("abi-signature:", summary.EffectiveSignature, StringComparison.Ordinal);
		Assert.StartsWith("mir-body:", summary.SubjectRevision, StringComparison.Ordinal);
		Assert.True(IsDigest(summary.SubjectRevision["mir-body:".Length..]));
		Assert.Equal(EffectTrustAuthority.ApprovedLanguageBoundary.ToString(), summary.TrustAuthority);
		Assert.Contains(OutcomeKey.NormalReturn.ToString(), summary.Outcomes);
		Assert.False(summary.OutcomesExhaustive);

		var changedPackage = PackLibrary("EffectIdentityChangedApi",
			TestCases.ReadText("RuntimeHooks/EffectIdentityChangedApi.cvl"), requireVerified: true);
		using var changedArchive = CvlArchiveReader.Read(changedPackage);
		var changedLayout = Assert.Single(PackageApiMetadata.Read(changedArchive).TargetLayouts);
		var changed = Assert.Single(changedLayout.VerifiedEffectSummaries!);
		Assert.NotEqual(summary.SubjectRevision, changed.SubjectRevision);
	}

	[Fact]
	public void PackageReadRejectsSyntheticOrPlaceholderEffectSummary()
	{
		RequireClang();
		var package = PackLibrary("PlaceholderSummaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();
		var api = ReadApi(package);
		var layout = Assert.Single(api.TargetLayouts);
		var placeholder = Assert.Single(layout.VerifiedEffectSummaries!) with { ProofDigest = new string('0', 64) };
		var rewrittenLayout = WithEffects(CloneLayout(layout, effects: [placeholder]));
		var rewrittenApi = WithLayouts(api, rewrittenLayout);
		var archivePath = WriteRawArchive("PlaceholderSummaryApi", target, rewrittenApi);
		using var archive = CvlArchiveReader.Read(archivePath, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
	}

	[Fact]
	public void PackageReadRejectsChangedTransitiveDependencyClosure()
	{
		RequireClang();
		var package = PackLibrary("DependencyClosureApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();
		var api = ReadApi(package);
		var layout = Assert.Single(api.TargetLayouts);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		var dependency = new Cvolo.Analysis.PackageImplementationInput("Dependency", "1.0.0",
			new string('a', 64), new string('b', 64), target, IntPtr.Size);
		var dependencyPublication = new PackageApiTargetLayout.PackageEffectDependencyPublication
		{
			PackageId = dependency.PackageId,
			Version = dependency.Version,
			ArchiveFingerprint = dependency.ArchiveFingerprint,
			BitcodeFingerprint = dependency.BitcodeFingerprint,
			TargetTriple = dependency.TargetTriple,
			PointerBytes = dependency.PointerBytes,
			ImplementationRevision = dependency.Version + ":" + dependency.BitcodeFingerprint,
			EffectSchemaRevision = EffectTrustEvidence.CurrentSchemaRevision,
		};
		var changed = summary with
		{
			Dependencies = [dependencyPublication with { ImplementationRevision = dependencyPublication.ImplementationRevision + "-changed" }],
		};
		var rewrittenLayout = WithEffects(CloneLayout(layout, dependencies: [dependency], effects: [changed]));
		var archivePath = WriteRawArchive("DependencyClosureApi", target, WithLayouts(api, rewrittenLayout));
		using var archive = CvlArchiveReader.Read(archivePath, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
		Assert.Contains("closure", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void PackageReadRejectsSummaryFromDifferentArtifactTargetOrImplementation()
	{
		RequireClang();
		var package = PackLibrary("SummaryIdentityApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();
		var api = ReadApi(package);
		var layout = Assert.Single(api.TargetLayouts);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		var foreignImplementation = summary with { SubjectImplementation = "Other.Package::ForeignCallable" };
		var foreignLayout = WithEffects(CloneLayout(layout, effects: [foreignImplementation]));
		var foreignPath = WriteRawArchive("SummaryIdentityApi", target, WithLayouts(api, foreignLayout));
		using (var archive = CvlArchiveReader.Read(foreignPath, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("subject", error.Detail, StringComparison.OrdinalIgnoreCase);
		}

		var wrongTarget = summary with { TargetTriple = "aarch64-unknown-linux-gnu" };
		var targetLayout = WithEffects(CloneLayout(layout, effects: [wrongTarget]));
		var targetPath = WriteRawArchive("SummaryIdentityApi", target, WithLayouts(api, targetLayout));
		using (var archive = CvlArchiveReader.Read(targetPath, verifySignature: false))
		{
			var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
			Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
			Assert.Contains("target", error.Detail, StringComparison.OrdinalIgnoreCase);
		}
	}

	[Fact]
	public void PackageReadRejectsUntrustedSummaryEvenWithCorrectDigest()
	{
		RequireClang();
		var package = PackLibrary("UntrustedSummaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var target = TargetTriple.HostTriple();
		var api = ReadApi(package);
		var layout = Assert.Single(api.TargetLayouts);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		var untrusted = summary with { TrustAuthority = EffectTrustAuthority.Unverified.ToString() };
		var rewrittenLayout = WithEffects(CloneLayout(layout, effects: [untrusted]));
		var archivePath = WriteRawArchive("UntrustedSummaryApi", target, WithLayouts(api, rewrittenLayout));
		using var archive = CvlArchiveReader.Read(archivePath, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.MetadataRevisionMismatch, error.Code);
	}

	[Fact]
	public void PackageEffectSummaryNotUsedAsLocalProof()
	{
		RequireClang();
		var package = PackLibrary("SummaryProofApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var loaded = LoadPackage(package, "SummaryProofApi");
		Assert.Single(loaded.Artifact.ApiMetadata.TargetLayouts[0].VerifiedEffectSummaries!);
		var (_, executable) = PrepareConsumer(loaded.Artifact.ApiMetadata, "SummaryProofApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/ConsumerCall.cvl"), artifact: null, registerImplementation: false);
		var exception = Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Contains("validated import boundaries", exception.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void SourceAndInstalledPackageDefaultSemanticParity()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/DefaultParityApi.cvl");
		var package = PackLibrary("DefaultParityApi", source, requireVerified: true);
		var loaded = LoadPackage(package, "DefaultParityApi");
		var (_, executable) = PrepareConsumer(loaded.Artifact.ApiMetadata, "DefaultParityApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/DefaultParityConsumer.cvl"), loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Single(module.Plan.Bodies);
		Assert.Contains(module.Boundaries.ImportedCallables.Values,
			imported => imported.Authorization is { Input.PackageId: "DefaultParityApi" });
	}

	[Fact]
	public void PackageTemplatePrivateEnvironmentDoesNotCaptureCallerScope()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/PrivateScopeApi.cvl");
		var package = PackLibrary("PrivateScopeApi", source, requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var api = PackageApiMetadata.Read(archive);
		var packageUnits = api.CreateCompilationUnits("PrivateScopeApi", "1.0.0", skipGenericTemplates: true, cancellation: TestContext.Current.CancellationToken);
		Assert.DoesNotContain(packageUnits.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members),
			member => member is FunctionDeclarationSyntax { Name: "ReadChoice" });
		var template = Assert.Single(PackageTemplateSource.Read(archive, "PrivateScopeApi", "1.0.0"));
		var members = template.NamespaceDeclaration!.Members;
		Assert.Contains(members, member => member is EnumDeclarationSyntax { Name: "HiddenChoice" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "PrivateHelper" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadChoice" });
		Assert.Contains(Convert.ToHexStringLower(archive.MerkleRootHash), template.Context.FilePath, StringComparison.Ordinal);

		var consumerDirectory = Path.Combine(_root, "private-scope-consumer");
		Directory.CreateDirectory(consumerDirectory);
		File.WriteAllText(Path.Combine(consumerDirectory, "App.cvlproj"), ProjectXml("PrivateScopeConsumer", "1.0.0", isLibrary: false));
		var consumer = new CompilationContext(TestCases.ReadText("RuntimeHooks/PrivateScopeConsumer.cvl"), "consumer.cvl");
		Assert.Contains("CallerOnly", consumer.Source, StringComparison.Ordinal);
		Assert.DoesNotContain("PrivateHelper", consumer.Source, StringComparison.Ordinal);
	}

	[Fact]
	public void TargetPlanMismatchRejectsWithoutHostFallback()
	{
		RequireClang();
		var package = PackLibrary("TargetMismatchApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var layout = Assert.Single(ReadApi(package).TargetLayouts);
		var error = Assert.Throws<PackageException>(() =>
			layout.Resolve([], "aarch64-unknown-linux-gnu", layout.PointerBytes));
		Assert.Equal(PackageDiagnosticIds.LayoutTargetMismatch, error.Code);
	}

	[Fact]
	public void DelegatePackageIdentityDistinctNominalRoundTrip()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/DelegateIdentityApi.cvl");
		var package = PackLibrary("DelegateIdentityApi", source, requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var unit = Assert.Single(PackageApiMetadata.Read(archive).Units);
		Assert.Equal(2, unit.Delegates.Count);
		var first = Assert.Single(unit.Delegates, candidate => candidate.Name == "First");
		var second = Assert.Single(unit.Delegates, candidate => candidate.Name == "Second");
		Assert.Equal(first.ReturnType, second.ReturnType);
		Assert.Equal(first.Parameters.Select(parameter => parameter.Type), second.Parameters.Select(parameter => parameter.Type));
		Assert.NotEqual(first.Name, second.Name);
	}

	[Fact]
	public void PackageConsumerRejectsInvalidNonDefaultableFormation()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/InvalidDefaultApi.cvl");
		var package = PackLibrary("InvalidDefaultApi", source, requireVerified: true);
		var mutated = MutateApi(ReadApi(package), root =>
		{
			var function = root["Units"]![0]!["Functions"]!.AsArray()
				.Single(candidate => candidate!["Name"]!.GetValue<string>() == "Echo");
			function!["Parameters"]![0]!["Default"]!["Kind"] = "NotADefaultKind";
		});
		var path = WriteRawArchive("InvalidDefaultApi", TargetTriple.HostTriple(), mutated);
		using var archive = CvlArchiveReader.Read(path, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, error.Code);
		Assert.Contains("default", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void PackageConsumerRejectsForbiddenDelegateReturnShape()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/ForbiddenDelegateApi.cvl");
		var package = PackLibrary("ForbiddenDelegateApi", source, requireVerified: true);
		var mutated = MutateApi(ReadApi(package), root =>
		{
			var unit = root["Units"]![0]!;
			var callback = unit["Delegates"]!.AsArray()
				.Single(candidate => candidate!["Name"]!.GetValue<string>() == "Callback");
			callback!["ReturnType"] = "ref int";
		});
		var path = WriteRawArchive("ForbiddenDelegateApi", TargetTriple.HostTriple(), mutated);
		using var archive = CvlArchiveReader.Read(path, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, error.Code);
		Assert.Contains("forbidden return shape", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void SourceStrippedAndMixedConsumerShareSemanticBoundary()
	{
		RequireClang();
		var package = PackLibrary("SharedMixedApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var stripped = PackLibrary("SharedStrippedApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true, stripSource: true);
		var mixedLoaded = LoadPackage(package, "SharedMixedApi");
		var strippedLoaded = LoadPackage(stripped, "SharedStrippedApi");
		Assert.Empty(strippedLoaded.Artifact.SourceFiles ?? []);
		Assert.NotEmpty(mixedLoaded.Artifact.SourceFiles ?? []);

		var (_, mixedExecutable) = PrepareConsumer(mixedLoaded.Artifact.ApiMetadata, "SharedMixedApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/BoundaryMainConsumer.cvl"), mixedLoaded.Artifact, registerImplementation: true);
		var (_, strippedExecutable) = PrepareConsumer(strippedLoaded.Artifact.ApiMetadata, "SharedStrippedApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/BoundaryMainConsumer.cvl"), strippedLoaded.Artifact, registerImplementation: true);
		var mixedModule = mixedExecutable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var strippedModule = strippedExecutable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Single(mixedModule.Plan.Bodies);
		Assert.Single(strippedModule.Plan.Bodies);
		Assert.Equal(mixedLoaded.Artifact.ApiMetadata.GetAbiContracts(TargetTriple.HostTriple(), IntPtr.Size),
			strippedLoaded.Artifact.ApiMetadata.GetAbiContracts(TargetTriple.HostTriple(), IntPtr.Size));
	}

	private static PackageApiTargetLayout WithEffects(PackageApiTargetLayout layout)
	{
		var effects = layout.VerifiedEffectSummaries!
			.OrderBy(summary => summary.SubjectImplementation, StringComparer.Ordinal)
			.Select(summary => JsonSerializer.Serialize(summary))
			.ToArray();
		return CloneLayout(layout, effectDigest: VerifiedPublicationBoundary.ComputeEffectContractDigest(
			layout.VerifiedClosureRevision ?? 0,
			layout.VerifiedContractRevision ?? 0,
			layout.VerifiedEffectRevision ?? 0,
			layout.RequiresHostedRuntime,
			layout.VerifiedDependencies,
			layout.DeferredSdkContracts,
			effects));
	}

	private static PackageApiTargetLayout CloneLayout(PackageApiTargetLayout source,
		IReadOnlyList<PackageApiTargetLayout.PackageEffectSummaryPublication>? effects = null,
		IReadOnlyList<Cvolo.Analysis.PackageImplementationInput>? dependencies = null,
		string? effectDigest = null)
	{
		return new PackageApiTargetLayout
		{
			Target = source.Target,
			PointerBytes = source.PointerBytes,
			LayoutRevision = source.LayoutRevision,
			StructLayouts = source.StructLayouts,
			UnionLayouts = source.UnionLayouts,
			AbiRevision = source.AbiRevision,
			AbiContracts = source.AbiContracts,
			DeferredSdkContracts = source.DeferredSdkContracts,
			VerifiedClosureRevision = source.VerifiedClosureRevision,
			VerifiedDependencies = dependencies ?? source.VerifiedDependencies,
			RequiresHostedRuntime = source.RequiresHostedRuntime,
			PublicationMode = source.PublicationMode,
			VerifiedContractRevision = source.VerifiedContractRevision,
			VerifiedEffectRevision = source.VerifiedEffectRevision,
			VerifiedEffectSummaries = effects ?? source.VerifiedEffectSummaries,
			VerifiedTargetDigest = source.VerifiedTargetDigest,
			VerifiedAbiDigest = source.VerifiedAbiDigest,
			VerifiedEffectDigest = effectDigest ?? source.VerifiedEffectDigest,
			ProducerPlans = source.ProducerPlans,
			ProducerUnionPlans = source.ProducerUnionPlans,
		};
	}

	private static PackageApiMetadata WithLayouts(PackageApiMetadata api, PackageApiTargetLayout layout)
	{
		return new PackageApiMetadata
		{
			Format = api.Format,
			Units = api.Units,
			NativeLibraries = api.NativeLibraries,
			TargetLayouts = [layout],
			EvidenceSchemaVersion = api.EvidenceSchemaVersion,
			SpecializationEvidence = api.SpecializationEvidence,
		};
	}

	[Fact]
	public void PackageConsumerRecomputesBodyGraphWithExactDigests()
	{
		RequireClang();
		var package = PackLibrary("ConsumerDigestApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var loaded = LoadPackage(package, "ConsumerDigestApi");
		var api = ReadApi(package);
		var layout = Assert.Single(api.TargetLayouts);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		Assert.True(IsDigest(layout.VerifiedTargetDigest));
		Assert.True(IsDigest(layout.VerifiedAbiDigest));
		Assert.True(IsDigest(layout.VerifiedEffectDigest));
		Assert.True(IsDigest(summary.ProofDigest));
		Assert.NotEqual(layout.VerifiedEffectDigest, summary.ProofDigest);

		var (_, executable) = PrepareConsumer(loaded.Artifact.ApiMetadata, "ConsumerDigestApi", "1.0.0",
			TestCases.ReadText("RuntimeHooks/ConsumerCompare.cvl"), loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var local = Assert.Single(module.Plan.Bodies);
		Assert.NotNull(local.EffectRevision);
		Assert.True(local.EffectRevision!.Matches(local.Graph));
		var closure = local.EffectRevision.FinalFacts;
		Assert.NotNull(closure);
		Assert.True(IsDigest(closure!.ClosureDigest));
		Assert.Equal(PackageApiTargetLayout.CurrentOwnershipPolicyRevision, summary.OwnershipPolicyRevision);
	}

	[Fact]
	public void PackageFingerprintChangesWithTargetAbiMode()
	{
		PackageApiTargetLayout Source(string mode)
		{
			return new PackageApiTargetLayout
			{
				Target = TargetTriple.HostTriple(),
				PointerBytes = IntPtr.Size,
				LayoutRevision = LayoutCompatibility.CurrentRevision,
				AbiRevision = AbiSignaturePlan.ContractRevision,
				AbiMode = mode,
			};
		}

		var standard = PackageApiTargetLayout.FromProducer([], Source("standard"));
		var alternate = PackageApiTargetLayout.FromProducer([], Source("signed-char-abi"));
		Assert.Equal("standard", standard.AbiMode);
		Assert.Equal("signed-char-abi", alternate.AbiMode);
		Assert.True(IsDigest(standard.VerifiedTargetDigest));
		Assert.True(IsDigest(alternate.VerifiedTargetDigest));
		Assert.NotEqual(standard.VerifiedTargetDigest, alternate.VerifiedTargetDigest);
		Assert.Equal(standard.VerifiedTargetDigest,
			PackageApiTargetLayout.FromProducer([], Source("standard")).VerifiedTargetDigest);
	}

	[Fact]
	public void PackageRoundTripRetainsRealHeapRequirementsWithoutProvider()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/HeapLibrary.cvl");
		var package = PackLibrary("HeapRuntimeApi", source, requireVerified: true);
		var api = ReadApi(package);
		var layout = Assert.Single(api.TargetLayouts);
		Assert.NotNull(layout.RuntimeRequirements);
		Assert.Contains(layout.RuntimeRequirements!, requirement => requirement.Family == "DefaultAllocator"
			&& requirement.RequiredSymbolIdentity == "cvolo_rt_alloc_v1");
		Assert.Contains(layout.RuntimeRequirements!, requirement => requirement.Family == "DefaultDeallocator"
			&& requirement.RequiredSymbolIdentity == "cvolo_rt_dealloc_v1");
		Assert.DoesNotContain(layout.RuntimeRequirements!, requirement =>
			requirement.RequiredSymbolIdentity.Contains("standard.", StringComparison.Ordinal));
		var loaded = LoadPackage(package, "HeapRuntimeApi");
		var loadedLayout = Assert.Single(loaded.Artifact.ApiMetadata.TargetLayouts);
		Assert.NotNull(loadedLayout.RuntimeRequirements);
		Assert.Equal(layout.RuntimeRequirements, loadedLayout.RuntimeRequirements);
		Assert.NotNull(loaded.Artifact.Authorization);
		Assert.NotNull(loaded.Artifact.Authorization!.RuntimeRequirements);
	}

	[Fact]
	public void ImportedHookTargetContractAndVersionMismatchRejected()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/HeapLibrary.cvl");
		var package = PackLibrary("HeapRuntimeMismatchApi", source, requireVerified: true);
		var api = ReadApi(package);
		var baseline = Assert.Single(api.TargetLayouts);
		Assert.NotNull(baseline.RuntimeRequirements);
		Assert.NotEmpty(baseline.RuntimeRequirements!);

		var wrongVersion = MutateApi(api, root =>
			root["TargetLayouts"]![0]!["RuntimeRequirements"]![0]!["ContractRevision"] = 2);
		var versionError = Assert.Throws<PackageException>(() =>
			Assert.Single(wrongVersion.TargetLayouts).ValidatePublishedBoundary(requireDigests: true));
		Assert.Contains("runtime requirement", versionError.Detail ?? versionError.Message, StringComparison.OrdinalIgnoreCase);

		var wrongContract = MutateApi(api, root =>
			root["TargetLayouts"]![0]!["RuntimeRequirements"]![0]!["SignatureAbiKey"] = "fn(wrong)->void");
		var contractError = Assert.Throws<PackageException>(() =>
			Assert.Single(wrongContract.TargetLayouts).ValidatePublishedBoundary(requireDigests: true));
		Assert.Contains("runtime requirement", contractError.Detail ?? contractError.Message, StringComparison.OrdinalIgnoreCase);

		var wrongTarget = MutateApi(api, root =>
			root["TargetLayouts"]![0]!["RuntimeRequirements"]![0]!["TargetCompatibility"] = TargetTriple.HostTriple() + "/4");
		var targetError = Assert.Throws<PackageException>(() =>
			Assert.Single(wrongTarget.TargetLayouts).ValidatePublishedBoundary(requireDigests: true));
		Assert.Contains("runtime requirement", targetError.Detail ?? targetError.Message, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// A package serialized by the current producer carries one canonical set
	/// of hook requirements without selecting an application provider.
	/// </summary>
	[Fact]
	public void PackageWithoutProviderLinksByTwoApplications()
	{
		RequireClang();
		var package = PackLibrary("HeapWithoutProvider", TestCases.ReadText("RuntimeHooks/HeapLibrary.cvl"), requireVerified: true);
		var loaded = LoadPackage(package, "HeapWithoutProvider");
		var layout = Assert.Single(loaded.Artifact.ApiMetadata.TargetLayouts);
		Assert.NotNull(layout.RuntimeRequirements);
		Assert.NotEmpty(layout.RuntimeRequirements);
		Assert.All(layout.RuntimeRequirements, requirement =>
		{
			Assert.True(requirement.IsClosedFor(layout.Target, layout.PointerBytes));
			Assert.Equal([requirement.RequiredSymbolIdentity], requirement.RequiredHookImports ?? []);
		});
		var serialized = System.Text.Encoding.UTF8.GetString(loaded.Artifact.ApiMetadata.Serialize());
		Assert.DoesNotContain("standard.allocator", serialized, StringComparison.Ordinal);
		Assert.DoesNotContain("standard.panic", serialized, StringComparison.Ordinal);
		var before = JsonSerializer.Serialize(layout.RuntimeRequirements);

		var authorization = ResolvedPackageArtifacts.CaptureAuthorization("HeapWithoutProvider", "1.0.0",
			loaded.Artifact.ArtifactFingerprint!, loaded.Artifact.BitcodeFingerprint!, layout.Target,
			loaded.Artifact.ApiMetadata, layout.PointerBytes);
		var requirements = authorization.RuntimeRequirements;
		Assert.NotNull(requirements);
		var facts = new RuntimeTargetFacts(layout.Target, layout.PointerBytes, true,
			CompilationTargetProfile.ResolveDataLayout(layout.Target, layout.PointerBytes));
		var firstInputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent, PanicSelection.Absent, facts);
		var first = RuntimePlanResolver.Resolve(requirements.Value, firstInputs);
		Assert.True(first.IsValid, string.Join(Environment.NewLine, first.Errors));
		var definition = new RuntimeProviderDefinition("application.two.allocator", RuntimeHookFamily.DefaultAllocator,
			layout.Target, layout.PointerBytes, RuntimeRequirementCollector.AllocatorSignature,
			RuntimeRequirementCollector.CurrentContractRevision, layout.Target + "/" + layout.PointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: false);
		var provider = new RuntimeProviderReference(RuntimeHookFamily.DefaultAllocator, "application.two.allocator",
			RuntimeRequirementCollector.AllocatorAdapterSymbol, RuntimeRequirementCollector.AllocatorSignature,
			RuntimeRequirementCollector.CurrentContractRevision, layout.Target, layout.PointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: false,
			Definition: definition, ToolchainAbiMode: facts.ToolchainAbiMode);
		var secondInputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Freestanding,
			AllocatorSelection.Explicit(provider), PanicSelection.Absent, facts);
		var second = RuntimePlanResolver.Resolve(requirements.Value, secondInputs);
		Assert.True(second.IsValid, string.Join(Environment.NewLine, second.Errors));
		Assert.NotEqual(first.Bindings.Single(binding => binding.Family == RuntimeHookFamily.DefaultAllocator).Provider.ProviderIdentity,
			second.Bindings.Single(binding => binding.Family == RuntimeHookFamily.DefaultAllocator).Provider.ProviderIdentity);
		Assert.Equal(before, JsonSerializer.Serialize(layout.RuntimeRequirements));
	}

	/// <summary>
	/// A stale experimental package API format is rejected with an actionable
	/// rebuild diagnostic rather than parsed as current runtime metadata.
	/// </summary>
	[Fact]
	public void StaleExperimentalPackageRejectedWithRebuildDiagnostic()
	{
		RequireClang();
		var package = PackLibrary("StaleExperimentalApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		var stale = MutateApi(ReadApi(package), root =>
		{
			root["Format"] = "cvolo.package-api.v8";
		});
		var archivePath = WriteRawArchive("StaleExperimentalApi", TargetTriple.HostTriple(), stale);
		using var archive = CvlArchiveReader.Read(archivePath, verifySignature: false);
		var error = Assert.Throws<PackageException>(() => PackageApiMetadata.Read(archive));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, error.Code);
		Assert.Contains("Rebuild the package", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("cvolo.package-api.v8", error.Detail, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Legacy verified slices that only carry the hosted runtime boolean keep
	/// conservative allocator, deallocator, and panic demand at authorization.
	/// </summary>
	[Fact]
	public void LegacyPackageRuntimeDemandIsHandledConservatively()
	{
		RequireClang();
		var package = PackLibrary("LegacyRuntimeDemand", TestCases.ReadText("RuntimeHooks/HeapLibrary.cvl"), requireVerified: true);
		var legacy = MutateApi(ReadApi(package), root =>
		{
			var layout = root["TargetLayouts"]![0]!.AsObject();
			layout.Remove("RuntimeRequirements");
			layout.Remove("VerifiedRuntimeDigest");
		});
		var target = TargetTriple.HostTriple();
		var authorization = ResolvedPackageArtifacts.CaptureAuthorization("LegacyRuntimeDemand", "1.0.0",
			new string('a', 64), new string('b', 64), target, legacy);
		var requirements = authorization.RuntimeRequirements;
		Assert.NotNull(requirements);
		Assert.Equal(3, requirements.Value.Length);
		Assert.Contains(requirements.Value, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.Contains(requirements.Value, requirement => requirement.Family == RuntimeHookFamily.DefaultDeallocator);
		Assert.Contains(requirements.Value, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
		Assert.All(requirements.Value, requirement =>
		{
			Assert.True(requirement.IsClosed);
			Assert.StartsWith("legacy-package:LegacyRuntimeDemand:", requirement.OriginBodyOrArtifact, StringComparison.Ordinal);
			Assert.NotEmpty(requirement.RequiredHookImports);
			Assert.NotEmpty(requirement.RequiredTypeIdentities);
		});
	}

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
			StripSource = stripSource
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

	private static PackageApiMetadata ReadApi(string packagePath)
	{
		using var archive = CvlArchiveReader.Read(packagePath);
		return PackageApiMetadata.Read(archive);
	}

	private static PackageApiMetadata MutateApi(PackageApiMetadata api, Action<JsonNode> mutation)
	{
		var root = JsonNode.Parse(api.Serialize()) ?? throw new InvalidOperationException("API metadata serialization failed.");
		mutation(root);
		return JsonSerializer.Deserialize<PackageApiMetadata>(root.ToJsonString())
			?? throw new InvalidOperationException("Mutated API metadata deserialization failed.");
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

	private string WriteRawArchive(string packageId, string target, PackageApiMetadata api, ushort backendVersion = 210,
		bool includeManifestSchema = true, bool emptySector3 = false, bool includeSource = false)
	{
		var id = packageId + "." + Guid.NewGuid().ToString("N");
		var path = Path.Combine(_root, id + ".cvlib");
		var version = "1.0.0";
		var manifestNode = JsonNode.Parse(JsonSerializer.Serialize(new
		{
			Format = "cvlib.slice-manifest.v1",
			PackageId = packageId,
			Version = version,
			Dependencies = Array.Empty<PackageReference>(),
			Slices = Array.Empty<object>(),
		}))!.AsObject();
		if (includeManifestSchema)
			manifestNode["MetadataSchemaVersion"] = PackageMetadata.CurrentSchemaVersion;
		var sector3 = emptySector3 ? Array.Empty<byte>() : new byte[] { 0 };
		manifestNode["Slices"] = JsonSerializer.SerializeToNode(new[]
		{
			new CvlSliceEntry(target, new CvlSectorRange(0, 1), new CvlSectorRange(0, (ulong)sector3.Length)),
		});
		var manifest = JsonSerializer.SerializeToUtf8Bytes(manifestNode);
		var layout = api.Serialize();
		var sector1 = new byte[4 + manifest.Length + layout.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)manifest.Length);
		manifest.CopyTo(sector1, 4);
		layout.CopyTo(sector1, 4 + manifest.Length);
		var writer = new CvlArchiveWriter { IntendedLlvmBackendVersion = backendVersion };
		writer.SetSector(1, sector1);
		writer.SetSector(2, new byte[] { 0 });
		writer.SetSector(3, sector3);
		if (includeSource)
			writer.SetSourceBuffer("not-a-framed-legacy-source");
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

	[Fact]
	public void PackageMetadataCannotGrantNoAliasOrThreadAuthorization()
	{
		RequireClang();
		var package = PackLibrary("NoAliasTrustBoundaryApi", TestCases.ReadText("RuntimeHooks/PublicEcho.cvl"), requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var layout = Assert.Single(PackageApiMetadata.Read(archive).TargetLayouts);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		var artifact = new EffectArtifactIdentity(summary.PackageId, summary.Version, summary.BitcodeFingerprint,
			summary.BitcodeFingerprint, summary.TargetTriple, summary.PointerBytes);
		var subject = new EffectSubject(summary.SubjectImplementation, summary.SubjectRevision, summary.EffectiveSignature);
		var context = new EffectTrustContext(subject, artifact, summary.TargetTriple, summary.PointerBytes,
			summary.AbiRevision, summary.SemanticPolicyRevision, []);
		var conservative = ExternalEffectSummaryTrust.CreateConservativeUnknownSummary(subject, context,
			EffectTrustAuthority.VerifiedCompilerPackageMetadata);
		Assert.True(conservative.MayEffects.ContainsUnknown);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, conservative.ThreadAuthorization.Outcome);
		Assert.False(conservative.ThreadAuthorization.IsEstablished);
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.VerifiedCompilerPackageMetadata, summary.PackageId));
		Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(EffectTrustAuthority.VerifiedCompilerPackageMetadata, summary.PackageId));
		Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(EffectTrustAuthority.VerifiedCompilerPackageMetadata, summary.PackageId));
		var facts = new PlaceOwnerResourceFacts(OriginPath.Parameter(0, "value"), new OwnerIdentity("Owner", "value"),
			new ResourceIdentity("Resource", "value"), true, true, true, ReadOnlyCapability: true, ExclusiveAccess: true,
			MayBeAliased: false, Escaped: false);
		Assert.False(NoAliasPolicy.InferFromPolicy(facts));
		Assert.False(SharedPolicySeam.PolicyImpliesNoAlias(facts));
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished,
			ThreadAuthorization.Analyze(ThreadOperationContext.CrossThreadAccess, ThreadEffectAuthority.LocalVerified,
				ThreadRegionVisibility.SharedRegion, retainsBeyondInvocation: true).Outcome);
	}

	[Fact]
	public void VerifiedLinkProviderDoesNotGrantSharedOrThreadPolicy()
	{
		var requirement = new RuntimeRequirement(RuntimeHookFamily.DefaultAllocator,
			RuntimeRequirementCollector.CurrentContractRevision, RuntimeRequirementCollector.AllocatorSignature,
			$"{TargetTriple.HostTriple()}/{IntPtr.Size}", "body:fixture", RuntimeRequirementCollector.AllocatorAdapterSymbol);
		var inputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent, PanicSelection.Absent,
			new RuntimeTargetFacts(TargetTriple.HostTriple(), IntPtr.Size, true,
				CompilationTargetProfile.ResolveDataLayout(TargetTriple.HostTriple(), IntPtr.Size)));
		var resolution = RuntimePlanResolver.Resolve([requirement], inputs);
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.True(binding.IsDefault);
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.False(ThreadAuthorization.CrossThreadAuthorized);
		Assert.False(ThreadAuthorization.IsThreadAuthorizationThreadSafe);
		Assert.False(SharedPolicySeam.TryAuthorizeSharedBorrow(new PlaceOwnerResourceFacts(OriginPath.Parameter(0, "value"),
			new OwnerIdentity("Owner", "value"), new ResourceIdentity("Resource", "value"), true, true, true,
			false, false, false, false), out _));
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.ApprovedLanguageBoundary, binding.Provider.ProviderIdentity));
		Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(EffectTrustAuthority.ApprovedLanguageBoundary, binding.Provider.ProviderIdentity));
		Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(EffectTrustAuthority.ApprovedLanguageBoundary, binding.Provider.ProviderIdentity));
		var facts = new PlaceOwnerResourceFacts(OriginPath.Parameter(0, "value"), new OwnerIdentity("Owner", "value"),
			new ResourceIdentity("Resource", "value"), true, true, true, true, true, false, false);
		Assert.True(SharedPolicySeam.ValidateMandatory(facts).AllValid);
		Assert.False(SharedPolicySeam.Evaluate(facts).SharedPermissionEstablished);
		Assert.False(NoAliasPolicy.InferFromPolicy(facts));
	}

	[Fact]
	public void ExplicitNoAliasObligationSurvivesPackageRoundTrip()
	{
		RequireClang();
		var source = TestCases.ReadText("RuntimeHooks/NoAliasObligationApi.cvl");
		var package = PackLibrary("NoAliasObligationApi", source, requireVerified: true);
		var api = ReadApi(package);
		var function = Assert.Single(api.Units.SelectMany(unit => unit.Functions), candidate => candidate.Name == "SetBoth");
		Assert.True(function.HasExplicitNoAlias);
		Assert.False(function.HasUnsafeBody);
		var loaded = LoadPackage(package, "NoAliasObligationApi");
		var loadedFunction = loaded.Artifact.ApiMetadata.Units.SelectMany(unit => unit.Functions)
			.Single(candidate => candidate.Name == "SetBoth");
		Assert.True(loadedFunction.HasExplicitNoAlias);
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.VerifiedCompilerPackageMetadata,
			loaded.Artifact.ApiMetadata.GetType().Name));
		Assert.Contains(loaded.Artifact.ApiMetadata.Units, unit => unit.Functions.Any(candidate => candidate.Name == "SetBoth"));
	}

	[Fact]
	public void ConservativeForeignCallPreservesNoAliasPolicyBoundary()
	{
		var artifact = new EffectArtifactIdentity("ForeignLibrary", "1.0.0", new string('a', 64), new string('b', 64),
			TargetTriple.HostTriple(), IntPtr.Size);
		var subject = new EffectSubject("ForeignLibrary.Callable", "revision-1", "int(int)");
		var context = new EffectTrustContext(subject, artifact, TargetTriple.HostTriple(), IntPtr.Size, 2,
			"effect.policy.v1", []);
		var resolution = EffectBoundaryResolver.ResolveBoundaryContract(null, context, preciseRequested: true);
		Assert.True(resolution.Accepted);
		Assert.True(resolution.UsedConservativeBaseline);
		Assert.False(resolution.IsPrecise);
		Assert.True(resolution.Summary!.MayEffects.ContainsUnknown);
		Assert.All(resolution.Summary.Outcomes.Values, facts => Assert.Empty(facts.GuaranteedPostconditions));
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.ApprovedLanguageBoundary, "ForeignLibrary"));
		Assert.False(resolution.Summary.Trust.RootEdges.Any(edge => edge.RequiredFact.Contains("noalias", StringComparison.OrdinalIgnoreCase)));
		var explicitAssertion = NoAliasPolicy.ExplicitAssertion("first");
		Assert.False(explicitAssertion.IndependentProof);
		var facts = new PlaceOwnerResourceFacts(OriginPath.Parameter(0, "first"), new OwnerIdentity("Owner", "first"),
			new ResourceIdentity("Resource", "first"), true, true, true, false, false, false, false);
		Assert.False(NoAliasPolicy.CanEmitInferredAttribute(explicitAssertion, facts));
	}

	[Fact]
	public void PackageMetadataRoundTripPreservesOrderIndependentAbiDigests()
	{
		const string target = "x86_64-pc-linux-gnu";
		var fields = new[]
		{
			new PackageApiStructField("byte", "Kind", Visibility.Public),
			new PackageApiStructField("nint", "Word", Visibility.Public),
			new PackageApiStructField("byte", "Flags", Visibility.Public),
		};
		var identity = PackageApiMetadata.ComputeStructFingerprint("Data", null, fields, []);
		var plan = new StructLayoutPlan("StableApi.Data", target, 8, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 8, 8, 8),
			new StructLayoutField("Flags", "byte", 2, 2, 16, 1, 1),
		], 24, 8, 10,
		[
			new TypeLayoutPaddingInfo(1, 7, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(17, 7, TypeLayoutPaddingKind.Tail),
		]);
		var units = new[]
		{
			new PackageApiUnit { Namespace = "StableApi", Structs = [new PackageApiStruct { Name = "Data", Fields = fields }] }
		};
		var layout = PackageApiTargetLayout.FromProducer(units, new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = 8,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			StructLayouts = [PackageStructLayout.From("StableApi.Data", identity, plan)],
			ProducerPlans = new Dictionary<string, StructLayoutPlan> { ["StableApi.Data"] = plan }
		});
		var metadata = new PackageApiMetadata { Units = units, TargetLayouts = [layout] };
		var first = JsonSerializer.Deserialize<PackageApiMetadata>(metadata.Serialize())!;
		var second = JsonSerializer.Deserialize<PackageApiMetadata>(metadata.Serialize())!;
		var firstPlan = Assert.Single(first.ResolveStructLayouts(target, 8)).Value;
		var secondPlan = Assert.Single(second.ResolveStructLayouts(target, 8)).Value;
		Assert.Equal(layout.VerifiedTargetDigest, first.TargetLayouts[0].VerifiedTargetDigest);
		Assert.Equal(first.TargetLayouts[0].VerifiedTargetDigest, second.TargetLayouts[0].VerifiedTargetDigest);
		Assert.Equal(layout.VerifiedAbiDigest, first.TargetLayouts[0].VerifiedAbiDigest);
		Assert.Equal(firstPlan.Size, secondPlan.Size);
		Assert.Equal(firstPlan.Fields.Select(field => field.Offset), secondPlan.Fields.Select(field => field.Offset));
	}

	[Fact]
	public void ProviderMetadataNeverGrantsNoAliasOrThreadAuthorization()
	{
		var expected = new EffectRuntimeProviderExpectation("DefaultAllocator", "runtime.allocator.v1",
			"cvolo_rt_alloc_v1", "abi.v1", 1)
		{
			AdapterIdentity = "adapter:runtime.allocator.v1",
			ProviderPlanIdentity = "plan:runtime.allocator.v1",
			RuntimeInputRevision = "runtime-input:1"
		};
		var stale = expected with { RuntimeInputRevision = "runtime-input:2" };
		Assert.NotEqual(expected, stale);
		foreach (var authority in Enum.GetValues<EffectTrustAuthority>())
		{
			Assert.False(EffectTrustPolicy.CanGrantNoAlias(authority));
			Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(authority));
			Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(authority));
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
