using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// Producer/consumer regression coverage for deterministic struct layout metadata. Producer plans
/// are stored per target in Sector 1, validated on load, then registered into the consumer's single
/// layout service so imported ABI types are never recomputed with different field order or offsets.
/// </summary>
public sealed class PackageLayoutCompatibilityTests
{
	private const string TypeName = "Layout.Data";

	/// <summary>Producer plan survives Sector 1 serialization and consumer validation unchanged.</summary>
	[Fact]
	public void ProducerConsumer_RoundTrip_PreservesAuthoritativeLayoutPlan()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateProducerMetadata(target);

		var consumer = RoundTripThroughArchive(metadata, target);
		var targetLayout = Assert.Single(consumer.TargetLayouts);

		Assert.Equal(LayoutCompatibility.CurrentRevision, targetLayout.LayoutRevision);
		Assert.Equal(target, targetLayout.Target);
		Assert.Equal(IntPtr.Size, targetLayout.PointerBytes);

		var persisted = Assert.Single(targetLayout.StructLayouts);
		Assert.Equal(TypeName, persisted.Name);
		Assert.Equal(StructLayoutPolicy.Optimized.ToString(), persisted.Policy);
		Assert.Equal(8, persisted.Size);
		Assert.Equal(4, persisted.Alignment);
		Assert.Equal(6, persisted.PayloadSize);
		Assert.Collection(
			persisted.Fields.OrderBy(field => field.DeclarationIndex),
			field =>
			{
				Assert.Equal("Kind", field.Name);
				Assert.Equal("byte", field.Type);
				Assert.Equal(0, field.DeclarationIndex);
				Assert.Equal(1, field.PhysicalIndex);
				Assert.Equal(4, field.Offset);
			},
			field =>
			{
				Assert.Equal("Value", field.Name);
				Assert.Equal("int", field.Type);
				Assert.Equal(1, field.DeclarationIndex);
				Assert.Equal(0, field.PhysicalIndex);
				Assert.Equal(0, field.Offset);
			},
			field =>
			{
				Assert.Equal("Flags", field.Name);
				Assert.Equal("byte", field.Type);
				Assert.Equal(2, field.DeclarationIndex);
				Assert.Equal(2, field.PhysicalIndex);
				Assert.Equal(5, field.Offset);
			});

		var resolved = consumer.ResolveStructLayouts(target, IntPtr.Size);
		var imported = Assert.Single(resolved);
		Assert.Equal(TypeName, imported.Key);
		Assert.Equal(ProducerPlan(target).Fingerprint, imported.Value.Fingerprint);
		Assert.Equal(persisted.CanonicalIdentity, imported.Value.CanonicalIdentity);
		Assert.Equal(8, imported.Value.Size);
		Assert.Equal(4, imported.Value.Field("Kind").Offset);
		Assert.Equal(0, imported.Value.Field("Value").Offset);
		Assert.Equal(5, imported.Value.Field("Flags").Offset);
	}

	/// <summary>Imported plans are authoritative in the consumer's single layout service.</summary>
	[Fact]
	public void Consumer_LayoutService_UsesRegisteredProducerPlan()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateProducerMetadata(target);
		var plan = Assert.Single(metadata.ResolveStructLayouts(target, IntPtr.Size)).Value;
		var unit = Parse("""
namespace Layout;

struct Data
{
    byte Kind;
    int Value;
    byte Flags;
}
""");

		var binder = new Binder();
		binder.Context.FileContexts[unit] = unit.Context;
		binder.Context.NativeTargetDisplay = target;
		binder.Context.NativePointerBytes = IntPtr.Size;
		binder.Bind([unit]);
		binder.Context.LayoutService.RegisterImportedPlan(plan);

		var symbol = binder.Context.StructTypes[TypeName];
		var consumerPlan = binder.Context.LayoutService.GetStructPlan(symbol);

		Assert.Equal(plan.Fingerprint, consumerPlan.Fingerprint);
		Assert.Equal(plan.CanonicalIdentity, consumerPlan.CanonicalIdentity);
		Assert.Equal(plan.Fields.Select(field => (field.Name, field.TypeDisplay, field.DeclarationIndex, field.PhysicalIndex, field.Offset)),
			consumerPlan.Fields.Select(field => (field.Name, field.TypeDisplay, field.DeclarationIndex, field.PhysicalIndex, field.Offset)));
	}

	/// <summary>Missing and unknown revisions are rejected before any layout is trusted.</summary>
	[Fact]
	public void Resolve_RejectsMissingOrUnsupportedLayoutRevision()
	{
		var target = TargetTriple.HostTriple();
		var original = Assert.Single(CreateProducerMetadata(target).TargetLayouts);

		var missing = Assert.Throws<PackageException>(() => WithMissingRevision(original)
			.ResolveStructLayouts(target, IntPtr.Size));
		Assert.Equal(PackageDiagnosticIds.MissingLayoutRevision, missing.Code);

		var unsupported = Assert.Throws<PackageException>(() => WithTargetLayout(original, revision: LayoutCompatibility.MaximumRevision + 1)
			.ResolveStructLayouts(target, IntPtr.Size));
		Assert.Equal(PackageDiagnosticIds.UnsupportedLayoutRevision, unsupported.Code);
	}

	/// <summary>
	/// A compiled artifact must explicitly identify its current API format before semantic import.
	/// </summary>
	[Theory]
	[InlineData("")]
	[InlineData("{}")]
	[InlineData("null")]
	[InlineData("[]")]
	[InlineData("{")]
	[InlineData("{\"Format\":null}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v5\"}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v999\"}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v7\"}")]
	[InlineData("{\"Format\":\"" + PackageApiMetadata.FormatId + "\",\"Format\":\"" + PackageApiMetadata.FormatId + "\"}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v8\",\"Units\":null}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v8\",\"Units\":[],\"NativeLibraries\":[],\"TargetLayouts\":null}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v8\",\"Units\":\"invalid\"}")]
	[InlineData("{\"Format\":\"cvolo.package-api.v8\",\"Units\":[],\"NativeLibraries\":[],\"TargetLayouts\":[}")]
	public void Read_RejectsMissingMalformedOrObsoleteApiFormat(string metadata)
	{
		var target = TargetTriple.HostTriple();
		PackageApiMetadata ReadArchive()
		{
			return RoundTripThroughArchive(System.Text.Encoding.UTF8.GetBytes(metadata), target);
		}

		var exception = Assert.Throws<PackageException>(ReadArchive);
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
		Assert.Contains("Rebuild the package", exception.Message);
	}

	/// <summary>A package built for another triple or pointer width cannot be consumed.</summary>
	[Fact]
	public void Resolve_RejectsTargetMismatch()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateProducerMetadata(target);

		var tripleMismatch = Assert.Throws<PackageException>(() => metadata.ResolveStructLayouts("not-the-producer-target", IntPtr.Size));
		Assert.Equal(PackageDiagnosticIds.LayoutTargetMismatch, tripleMismatch.Code);

		var pointerMismatch = Assert.Throws<PackageException>(() => metadata.ResolveStructLayouts(target, IntPtr.Size == 8 ? 4 : 8));
		Assert.Equal(PackageDiagnosticIds.LayoutTargetMismatch, pointerMismatch.Code);
	}

	/// <summary>
	/// A consumer target without a matching producer plan is rejected with rebuild guidance
	/// instead of receiving the host layout or attempting a fallback computation.
	/// </summary>
	[Fact]
	public void Resolve_RejectsUnsupportedConsumerTargetWithoutHostFallback()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateProducerMetadata(target);

		var exception = Assert.Throws<PackageException>(() => metadata.ResolveStructLayouts("aarch64-unknown-none", IntPtr.Size));

		Assert.Equal(PackageDiagnosticIds.LayoutTargetMismatch, exception.Code);
		Assert.Contains("Rebuild the package for the consumer target", exception.Message);
	}

	/// <summary>The persisted layout must describe the exact canonical API struct shape.</summary>
	[Fact]
	public void Resolve_RejectsCanonicalIdentityMismatch()
	{
		var target = TargetTriple.HostTriple();
		var original = Assert.Single(CreateProducerMetadata(target).TargetLayouts);
		var persisted = Assert.Single(original.StructLayouts);
		var tampered = WithTargetLayout(original,
			structLayouts:
			[
				new PackageStructLayout
				{
					Name = persisted.Name,
					CanonicalIdentity = "tampered-identity",
					Target = persisted.Target,
					PointerBytes = persisted.PointerBytes,
					Policy = persisted.Policy,
					Size = persisted.Size,
					Alignment = persisted.Alignment,
					PayloadSize = persisted.PayloadSize,
					Fingerprint = persisted.Fingerprint,
					Fields = persisted.Fields,
					Padding = persisted.Padding,
				},
			]);

		var exception = Assert.Throws<PackageException>(() => tampered.ResolveStructLayouts(target, IntPtr.Size));

		Assert.Equal(PackageDiagnosticIds.LayoutIdentityMismatch, exception.Code);
	}

	/// <summary>Bound field names may carry the producer namespace while the API keeps source spelling.</summary>
	[Fact]
	public void Resolve_AcceptsNamespaceQualifiedFieldTypeFromTheSameUnit()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateNestedProducerMetadata(target, "Layout.Data");

		var resolved = metadata.ResolveStructLayouts(target, IntPtr.Size);
		var container = resolved["Layout.Container"];

		Assert.Equal("Layout.Data", container.Field("Item").TypeDisplay);
		Assert.Equal(2, resolved.Count);
	}

	/// <summary>A field type from another namespace is still rejected as an identity mismatch.</summary>
	[Fact]
	public void Resolve_RejectsFieldTypeQualifiedWithADifferentNamespace()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateNestedProducerMetadata(target, "Other.Data");

		var exception = Assert.Throws<PackageException>(() => metadata.ResolveStructLayouts(target, IntPtr.Size));

		Assert.Equal(PackageDiagnosticIds.LayoutIdentityMismatch, exception.Code);
	}

	/// <summary>Tampered byte facts are caught by recomputing the plan fingerprint.</summary>
	[Fact]
	public void Resolve_RejectsFingerprintThatDoesNotMatchPersistedFacts()
	{
		var target = TargetTriple.HostTriple();
		var original = Assert.Single(CreateProducerMetadata(target).TargetLayouts);
		var persisted = Assert.Single(original.StructLayouts);
		var tampered = WithTargetLayout(original,
			structLayouts:
			[
				new PackageStructLayout
				{
					Name = persisted.Name,
					CanonicalIdentity = persisted.CanonicalIdentity,
					Target = persisted.Target,
					PointerBytes = persisted.PointerBytes,
					Policy = persisted.Policy,
					Size = persisted.Size,
					Alignment = persisted.Alignment,
					PayloadSize = persisted.PayloadSize,
					Fingerprint = new string('0', 64),
					Fields = persisted.Fields,
					Padding = persisted.Padding,
				},
			]);

		var exception = Assert.Throws<PackageException>(() => tampered.ResolveStructLayouts(target, IntPtr.Size));

		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
	}

	/// <summary>Duplicate persisted layouts for one type are rejected instead of silently overwriting.</summary>
	[Fact]
	public void Resolve_RejectsDuplicateLayoutEntriesForSameType()
	{
		var target = TargetTriple.HostTriple();
		var original = Assert.Single(CreateProducerMetadata(target).TargetLayouts);
		var persisted = Assert.Single(original.StructLayouts);
		var duplicated = WithTargetLayout(original, structLayouts: [persisted, persisted]);

		var exception = Assert.Throws<PackageException>(() => duplicated.ResolveStructLayouts(target, IntPtr.Size));

		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
	}

	/// <summary>
	/// Even an API without callable declarations must identify its ABI revision.
	/// Old artifacts cannot bypass the rebuild boundary by carrying an empty contract set.
	/// </summary>
	[Theory]
	[InlineData(null)]
	[InlineData(0)]
	[InlineData(int.MaxValue)]
	public void Resolve_RejectsMissingOrUnsupportedAbiRevision(int? revision)
	{
		var target = TargetTriple.HostTriple();
		var original = CreateProducerMetadata(target);
		var layout = Assert.Single(original.TargetLayouts);
		var metadata = new PackageApiMetadata
		{
			Format = PackageApiMetadata.FormatId,
			Units = original.Units,
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = layout.Target,
					PointerBytes = layout.PointerBytes,
					LayoutRevision = layout.LayoutRevision,
					StructLayouts = layout.StructLayouts,
					AbiRevision = revision,
					AbiContracts = layout.AbiContracts,
				}.WithVerifiedDigests(),
			],
		};

		var persisted = RoundTripThroughArchive(metadata, target);
		var exception = Assert.Throws<PackageException>(() => persisted.ResolveStructLayouts(target, IntPtr.Size));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
	}

	/// <summary>
	/// A concrete function contract must match the slice revision and target encoded in
	/// its durable descriptor, not merely begin with an ABI signature prefix.
	/// </summary>
	[Theory]
	[InlineData("revision")]
	[InlineData("target")]
	[InlineData("legacy")]
	public void Resolve_RejectsAbiContractRevisionOrTargetMismatch(string mutation)
	{
		var target = TargetTriple.HostTriple();
		var validContract = $"abi-signature:{AbiSignaturePlan.ContractRevision}:{target.Length}:{target}:";
		var validMetadata = CreateFunctionMetadata(target, validContract);
		Assert.Empty(validMetadata.ResolveStructLayouts(target, IntPtr.Size));

		var otherTarget = target + "-other";
		var tampered = mutation switch
		{
			"revision" => $"abi-signature:{AbiSignaturePlan.ContractRevision + 1}:{target.Length}:{target}:",
			"target" => $"abi-signature:{AbiSignaturePlan.ContractRevision}:{otherTarget.Length}:{otherTarget}:",
			"legacy" => "abi-signature:3:legacy",
			_ => throw new ArgumentOutOfRangeException(nameof(mutation))
		};
		var baseline = Assert.Single(validMetadata.TargetLayouts);
		var tamperedMetadata = new PackageApiMetadata
		{
			Format = PackageApiMetadata.FormatId,
			Units = validMetadata.Units,
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = baseline.Target,
					PointerBytes = baseline.PointerBytes,
					LayoutRevision = baseline.LayoutRevision,
					StructLayouts = baseline.StructLayouts,
					UnionLayouts = baseline.UnionLayouts,
					AbiRevision = baseline.AbiRevision,
					AbiContracts = new Dictionary<string, string>(StringComparer.Ordinal)
					{
						[Assert.Single(baseline.AbiContracts).Key] = tampered,
					},
					DeferredSdkContracts = baseline.DeferredSdkContracts,
					VerifiedClosureRevision = baseline.VerifiedClosureRevision,
					VerifiedDependencies = baseline.VerifiedDependencies,
					RequiresHostedRuntime = baseline.RequiresHostedRuntime,
				}.WithVerifiedDigests(),
			],
		};
		var persisted = RoundTripThroughArchive(tamperedMetadata, target);

		var exception = Assert.Throws<PackageException>(() => persisted.ResolveStructLayouts(target, IntPtr.Size));
		Assert.Equal(PackageDiagnosticIds.LayoutMetadataInvalid, exception.Code);
	}

	private static PackageApiMetadata CreateFunctionMetadata(string target, string contract)
	{
		var units = new[] { Parse("""
namespace Layout;

public int Add(int value)
{
    return value;
}
""") };
		var key = BindingContext.CallableAbiContractKey("Layout", "Add", ["int"]);
		var targetLayout = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = IntPtr.Size,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			AbiContracts = new Dictionary<string, string>(StringComparer.Ordinal)
			{
				[key] = contract,
			},
		};

		return PackageApiMetadata.FromCompilationUnits(units, targetLayouts: [targetLayout]);
	}

	private static PackageApiMetadata CreateProducerMetadata(string target)
	{
		var plan = ProducerPlan(target);
		var units = new[] { Parse("""
namespace Layout;

struct Data
{
    byte Kind;
    int Value;
    byte Flags;
}
""") };
		var targetLayout = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = IntPtr.Size,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			ProducerPlans = new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal)
			{
				[TypeName] = plan,
			},
		};

		return PackageApiMetadata.FromCompilationUnits(units, targetLayouts: [targetLayout]);
	}

	private static StructLayoutPlan ProducerPlan(string target)
	{
		var service = new TypeLayoutService(IntPtr.Size, target);
		var type = new StructTypeSymbol(TypeName,
		[
			new StructFieldSymbol("Kind", TypeSymbol.Byte),
			new StructFieldSymbol("Value", TypeSymbol.Int),
			new StructFieldSymbol("Flags", TypeSymbol.Byte),
		]);
		return service.GetStructPlan(type);
	}

	private static PackageApiMetadata CreateNestedProducerMetadata(string target, string itemTypeDisplay)
	{
		var service = new TypeLayoutService(IntPtr.Size, target);
		var dataFields = new[] { new StructFieldSymbol("Value", TypeSymbol.Byte) };
		var dataPlan = service.GetStructPlan(new StructTypeSymbol("Layout.Data", dataFields));
		var itemType = new StructTypeSymbol(itemTypeDisplay, dataFields);
		var containerPlan = service.GetStructPlan(new StructTypeSymbol("Layout.Container",
		[
			new StructFieldSymbol("Tag", TypeSymbol.Byte),
			new StructFieldSymbol("Item", itemType),
			new StructFieldSymbol("Tail", TypeSymbol.Byte),
		]));

		var units = new[] { Parse("""
namespace Layout;

struct Data
{
    byte Value;
}

struct Container
{
    byte Tag;
    Data Item;
    byte Tail;
}
""") };
		var targetLayout = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = IntPtr.Size,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			ProducerPlans = new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal)
			{
				["Layout.Data"] = dataPlan,
				["Layout.Container"] = containerPlan,
			},
		};

		return PackageApiMetadata.FromCompilationUnits(units, targetLayouts: [targetLayout]);
	}

	private static PackageApiMetadata WithTargetLayout(
		PackageApiTargetLayout targetLayout,
		int? revision = null,
		IReadOnlyList<PackageStructLayout>? structLayouts = null) => new()
		{
			Format = PackageApiMetadata.FormatId,
			Units = CreateProducerMetadata(targetLayout.Target).Units,
			TargetLayouts =
		[
			new PackageApiTargetLayout
			{
				Target = targetLayout.Target,
				PointerBytes = targetLayout.PointerBytes,
				LayoutRevision = revision ?? targetLayout.LayoutRevision,
				AbiRevision = targetLayout.AbiRevision,
				AbiContracts = targetLayout.AbiContracts,
				StructLayouts = structLayouts ?? targetLayout.StructLayouts,
			}.WithVerifiedDigests(),
		],
		};

	/// <summary>Emits a v3 metadata envelope with an explicit null revision to exercise the load-time gate.</summary>
	private static PackageApiMetadata WithMissingRevision(PackageApiTargetLayout targetLayout) => new()
	{
		Format = PackageApiMetadata.FormatId,
		Units = CreateProducerMetadata(targetLayout.Target).Units,
		TargetLayouts =
		[
			new PackageApiTargetLayout
			{
				Target = targetLayout.Target,
				PointerBytes = targetLayout.PointerBytes,
				LayoutRevision = null,
				AbiRevision = targetLayout.AbiRevision,
				AbiContracts = targetLayout.AbiContracts,
				StructLayouts = targetLayout.StructLayouts,
			}.WithVerifiedDigests(),
		],
	};

	private static CompilationUnitSyntax Parse(string source)
	{
		var context = new CompilationContext(source, "<layout-compat-test>");
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(context);
		Assert.NotNull(unit);
		Assert.False(parser.Diagnostics.HasErrors, string.Join(Environment.NewLine, parser.Diagnostics.Diagnostics.Select(diagnostic => diagnostic.Message)));
		return unit!;
	}

	private static PackageApiMetadata RoundTripThroughArchive(PackageApiMetadata metadata, string target)
	{
		return RoundTripThroughArchive(metadata.Serialize(), target);
	}

	/// <summary>
	/// Writes raw API metadata through the archive container so invalid envelopes exercise the real reader.
	/// </summary>
	private static PackageApiMetadata RoundTripThroughArchive(byte[] api, string target)
	{
		var path = Path.Combine(Path.GetTempPath(), $"cvolo-layout-compat-{Guid.NewGuid():N}.cvlib");
		try
		{
			var manifest = JsonSerializer.SerializeToUtf8Bytes(new
			{
				Format = "cvlib.slice-manifest.v1",
				MetadataSchemaVersion = PackageMetadata.CurrentSchemaVersion,
				PackageId = "LayoutLib",
				Version = "1.0.0",
				Dependencies = Array.Empty<object>(),
				Slices = new[] { new CvlSliceEntry(target, new(0, 1), new(0, 1)) },
			});
			var sector1 = new byte[4 + manifest.Length + api.Length];
			BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)manifest.Length);
			manifest.CopyTo(sector1, 4);
			api.CopyTo(sector1, 4 + manifest.Length);

			var writer = new CvlArchiveWriter();
			writer.SetSector(1, sector1);
			writer.SetSector(2, new byte[] { 0 });
			writer.SetSector(3, new byte[] { 0 });
			writer.WriteUnsigned(path);

			using var archive = CvlArchiveReader.Read(path, verifySignature: false);
			return PackageApiMetadata.Read(archive);
		}
		finally
		{
			if (File.Exists(path))
				File.Delete(path);
		}
	}

	/// <summary>Repeated resolve/reordered reads return identical authoritative plans (no target/order drift).</summary>
	[Fact]
	public void Resolve_IsDeterministicAcrossRepeatedReads()
	{
		var target = TargetTriple.HostTriple();
		var metadata = CreateProducerMetadata(target);

		var first = metadata.ResolveStructLayouts(target, IntPtr.Size);
		var second = metadata.ResolveStructLayouts(target, IntPtr.Size);

		var a = Assert.Single(first).Value;
		var b = Assert.Single(second).Value;
		Assert.Equal(a.Fingerprint, b.Fingerprint);
		Assert.Equal(a.CanonicalIdentity, b.CanonicalIdentity);
		Assert.Equal(a.Size, b.Size);
		Assert.Equal(a.Alignment, b.Alignment);
		Assert.Equal(a.PayloadSize, b.PayloadSize);
		Assert.Equal(
			a.Fields.Select(field => (field.Name, field.TypeDisplay, field.DeclarationIndex, field.PhysicalIndex, field.Offset, field.Size, field.Alignment)),
			b.Fields.Select(field => (field.Name, field.TypeDisplay, field.DeclarationIndex, field.PhysicalIndex, field.Offset, field.Size, field.Alignment)));
	}
}
