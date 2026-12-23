using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using NSec.Cryptography;

namespace Cvolo.Packaging;

/// <summary>
/// The cvolo pack pipeline: resolves targets, compiles the project once per target into LLVM IR,
/// produces native object files and bitcode via clang, assembles the .cvlib sectors
/// (1 = slice manifest, 2 = objects, 3 = bitcode, 5 = source buffer), and writes the
/// signed or unsigned container.
/// </summary>
public sealed class PackPipeline
{
	private const string FormatId = "cvlib.slice-manifest.v1";

	public static PackResult Execute(string pathOrDirectory, PackOptions options)
	{
		var manifest = ProjectManifest.Load(pathOrDirectory);

		// 1. Target resolution: explicit --target list, else every declared framework when
		//    amalgamating, else the host triple.
		var requested = options.Amalgamate
			? manifest.TargetFrameworks
			: options.Targets is { Count: > 0 }
				? options.Targets
				: [TargetTriple.HostTriple()];

		if (requested.Count == 0)
			throw new InvalidOperationException("The project declares no <TargetFrameworks>; add TargetFrameworks to .cvlproj or pass --target.");

		var targets = requested
			.Select(TargetTriple.Resolve)
			.Distinct(StringComparer.Ordinal)
			.ToList();

		// 2. Output resolution and directory creation.
		var outputPath = string.IsNullOrEmpty(options.OutputPath)
			? Path.Combine(manifest.ProjectDirectory, "bin", $"{manifest.PackageId}.cvlib")
			: Path.GetFullPath(options.OutputPath);

		var outputDirectory = Path.GetDirectoryName(outputPath);
		if (!string.IsNullOrEmpty(outputDirectory))
			Directory.CreateDirectory(outputDirectory);

		// 3. In-process front-end compile. A slice is only publishable when its IR, layouts and
		//    objects all describe that slice's ABI, so each target gets its own full compile.
		var compiles = new List<PackCompileResult>(targets.Count);
		foreach (var target in targets)
		{
			compiles.Add(PackCompilation.Compile(manifest, options.Verbose, options.Configuration, target, options.RequireVerifiedModule));
		}

		try
		{
			var compileByTarget = compiles.ToDictionary(compile => compile.LayoutTarget!, StringComparer.Ordinal);
			var primary = compiles[0];

			if (options.Verbose)
			{
				Console.WriteLine($"{AnsiConsoleStyle.Success("Compiled")} {AnsiConsoleStyle.Value(primary.SourceFiles.Count.ToString())} project file(s) per target to LLVM IR.");
				Console.WriteLine(AnsiConsoleStyle.Header("Packing targets:"));
				foreach (var target in targets)
				{
					Console.WriteLine($"  -> {AnsiConsoleStyle.Value(target)}");
				}
			}

			// Every target must expose the same declared Cvolo API. differing internal layout facts
			// are expected and persisted separately below.
			var apiShape = JsonSerializer.Serialize(
				PackageApiMetadata.FromCompilationUnits(primary.ProjectUnits, callableDefaults: primary.CallableDefaults).Units);
			foreach (var compile in compiles.Skip(1))
			{
				var otherShape = JsonSerializer.Serialize(
					PackageApiMetadata.FromCompilationUnits(compile.ProjectUnits, callableDefaults: compile.CallableDefaults).Units);
				if (!string.Equals(apiShape, otherShape, StringComparison.Ordinal))
				{
					throw new PackageException(
						PackageDiagnosticIds.LayoutMetadataInvalid,
						"Target compiles disagree about the public package API.",
						"Cannot publish slices whose declaration surfaces differ; build from one deterministic source tree.");
				}
			}

			// 4. Produce per-target object code and target-specific bitcode from that target's IR.
			var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			var bitcodes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			foreach (var target in targets)
			{
				var compile = compileByTarget[target];
				objects[target] = compile.ProduceObjectFile(target);
				bitcodes[target] = compile.ProduceBitcode(target);
			}

			// 5. Assemble Sector 1 (slice manifest), Sector 2 (concatenated objects per triple),
			//    Sector 3 (bitcode ranges), Sector 5 (LZ4 source buffer unless stripped).
			var sector2Stream = new MemoryStream();
			var sector3Stream = new MemoryStream();
			var slices = new List<CvlSliceEntry>(targets.Count);

			foreach (var target in targets)
			{
				var obj = objects[target];
				var sector2Offset = (ulong)sector2Stream.Length;
				sector2Stream.Write(obj);

				var bitcode = bitcodes[target];
				var sector3Offset = (ulong)sector3Stream.Length;
				sector3Stream.Write(bitcode);

				slices.Add(new CvlSliceEntry(
					target,
					new CvlSectorRange(sector2Offset, (ulong)obj.Length),
					new CvlSectorRange(sector3Offset, (ulong)bitcode.Length)));
			}

			var manifestJson = JsonSerializer.Serialize(new
			{
				Format = FormatId,
				MetadataSchemaVersion = PackageMetadata.CurrentSchemaVersion,
				manifest.PackageId,
				manifest.Version,
				manifest.Dependencies,
				Slices = slices.Select(s => new
				{
					s.Triple,
					Sector2 = new { s.Sector2.Offset, s.Sector2.Length },
					Sector3 = new { s.Sector3.Offset, s.Sector3.Length }
				})
			});

			// Sector 1 = [uint32_le JSON length][JSON][language/layout metadata]. The public
			// Cvolo API is declaration metadata only; implementations remain in Sector 3. Every
			// published slice carries its own authoritative physical layouts.
			var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
			var targetLayouts = compiles
				.Select(compile => new PackageApiTargetLayout
				{
					Target = compile.LayoutTarget!,
					PointerBytes = compile.LayoutPointerBytes,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					ProducerPlans = compile.StructLayouts,
					ProducerUnionPlans = compile.UnionLayouts,
					AbiRevision = Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision,
					AbiContracts = compile.AbiContracts,
					PublicationMode = compile.IsVerifiedPublication
						? PackageApiTargetLayout.VerifiedPublicationMode
						: PackageApiTargetLayout.LegacyPublicationMode,
					DeferredSdkContracts = compile.IsVerifiedPublication ? compile.DeferredSdkContracts : null,
					VerifiedClosureRevision = compile.IsVerifiedPublication ? PackageApiTargetLayout.CurrentVerifiedClosureRevision : null,
					VerifiedDependencies = compile.IsVerifiedPublication ? compile.VerifiedDependencies : null,
					RequiresHostedRuntime = compile.IsVerifiedPublication ? compile.RequiresHostedRuntime : null,
					VerifiedContractRevision = compile.IsVerifiedPublication ? PackageApiTargetLayout.CurrentVerifiedContractRevision : null,
					VerifiedEffectRevision = compile.IsVerifiedPublication ? PackageApiTargetLayout.CurrentVerifiedEffectRevision : null,
					VerifiedEffectSummaries = compile.VerifiedEffectSummaries is { } summaries
						? summaries.Select(summary => summary with
						{
							BitcodeFingerprint = Convert.ToHexStringLower(SHA256.HashData(bitcodes[compile.LayoutTarget!]))
						}).ToArray()
						: null,
				})
				.ToArray();

			var layoutMetadata = PackageApiMetadata
				.FromCompilationUnits(
					primary.ProjectUnits,
					primary.DefaultabilityCertificates,
					targetLayouts,
					primary.CallableDefaults,
					primary.SpecializationEvidence)
				.Serialize();

			var sector1 = new byte[4 + manifestBytes.Length + layoutMetadata.Length];
			BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)manifestBytes.Length);
			manifestBytes.CopyTo(sector1, 4);
			layoutMetadata.CopyTo(sector1, 4 + manifestBytes.Length);

			// 6. Build the container.
			var sourceBuffer = options.StripSource
				? null
				: PackageSourceBundle.Build(primary.SourceFiles, manifest.ProjectDirectory);

			var writer = new CvlArchiveWriter();
			writer.SetSector(1, sector1);
			writer.SetSector(2, sector2Stream.ToArray());
			writer.SetSector(3, sector3Stream.ToArray());
			if (sourceBuffer is not null)
				writer.SetSourceBuffer(sourceBuffer);

			var signed = !options.NoSign;
			if (options.NoSign)
			{
				writer.WriteUnsigned(outputPath);
			}
			else if (!string.IsNullOrEmpty(options.SigningKeyPath))
			{
				var seed = File.ReadAllBytes(options.SigningKeyPath);
				if (seed.Length != 32)
					throw new InvalidOperationException($"Signing key '{options.SigningKeyPath}' must contain exactly 32 raw Ed25519 seed bytes.");

				using var key = Key.Import(SignatureAlgorithm.Ed25519, seed, KeyBlobFormat.RawPrivateKey);
				writer.Write(outputPath, key);
			}
			else
			{
				// v0.2.6 requires install/build-time Ed25519 verification. Use the stable local
				// machine key for ordinary local packs; CI/publishers can supply --sign for a
				// pinned publisher key. --no-sign remains an explicit unsupported-by-install escape hatch.
				var packageCache = new PackageCache();
				using var key = packageCache.LoadSigningKey();
				writer.Write(outputPath, key);
			}

			// 7. Read back the container to report authoritative size and Merkle root.
			using var archive = CvlArchiveReader.Read(outputPath, verifySignature: signed);

			if (options.Verbose)
				Console.WriteLine($"Wrote {outputPath}");

			return new PackResult
			{
				PackageId = manifest.PackageId,
				Version = manifest.Version,
				OutputPath = outputPath,
				FileSize = archive.Header.FileSize,
				MerkleRootHex = Convert.ToHexStringLower(archive.MerkleRootHash),
				Targets = targets
			};
		}
		finally
		{
			foreach (var compile in compiles)
			{
				compile.Dispose();
			}
		}
	}
}
