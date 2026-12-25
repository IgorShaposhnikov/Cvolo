using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Effects;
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

	/// <summary>
	/// Current package production always publishes the verified MIR contract;
	/// the retired legacy producer flag cannot make default builds publish
	/// source-compatibility metadata.
	/// </summary>
	[Fact]
	public void PackDefaultUsesVerifiedPublication()
	{
		RequireClang();
		var package = PackLibrary("LegacyApi", PublicEchoSource, requireVerified: false);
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
		var package = PackLibrary("BoundaryApi", PublicEchoSource, requireVerified: true);
		using var archive = CvlArchiveReader.Read(package);
		var api = PackageApiMetadata.Read(archive);
		var layout = Assert.Single(api.TargetLayouts);

		Assert.NotNull(layout.VerifiedEffectSummaries);
		var summary = Assert.Single(layout.VerifiedEffectSummaries!);
		Assert.Equal(PackageApiTargetLayout.VerifiedPublicationMode, layout.PublicationMode);
		Assert.Contains("Echo", summary.SubjectImplementation, StringComparison.Ordinal);
		Assert.Contains("mir-module:", summary.SubjectRevision, StringComparison.Ordinal);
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
		Assert.Equal(EffectTrustAuthority.LocalVerifiedBody.ToString(), summary.TrustAuthority);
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
		var package = PackLibrary("BoundaryApi", PublicEchoSource, requireVerified: true);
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
		var package = PackLibrary("BoundaryApi", PublicEchoSource, requireVerified: true);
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
			Targets = [TargetTriple.HostTriple()],
			RequireVerifiedModule = false,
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
		var package = PackLibrary("LegacyEffectsApi", PublicEchoSource, requireVerified: false);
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
		var package = PackLibrary("VerifiedFactsApi", PublicEchoSource, requireVerified: true);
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
		var package = PackLibrary("StalePolicyApi", PublicEchoSource, requireVerified: true);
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
		var package = PackLibrary("ForeignProofApi", PublicEchoSource, requireVerified: true);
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
	public void PackageConsumerRecomputesBodyGraphWithExactDigests()
	{
		RequireClang();
		var package = PackLibrary("ConsumerDigestApi", PublicEchoSource, requireVerified: true);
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
			"using BoundaryApi;\nint Call() { return Echo(1) == 1 ? 0 : 1; }\n", loaded.Artifact, registerImplementation: true);
		var module = executable.GetVerifiedModule();
		var local = Assert.Single(module.Plan.Bodies);
		Assert.NotNull(local.EffectRevision);
		Assert.True(local.EffectRevision!.Matches(local.Graph));
		var closure = local.EffectRevision.FinalFacts;
		Assert.NotNull(closure);
		Assert.True(IsDigest(closure!.ClosureDigest));
		Assert.Equal(PackageApiTargetLayout.CurrentOwnershipPolicyRevision, summary.OwnershipPolicyRevision);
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
