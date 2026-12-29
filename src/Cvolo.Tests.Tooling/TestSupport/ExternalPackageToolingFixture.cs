using System.Text.Json;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Core.AST.Base;
using Cvolo.Packaging;
using Cvolo.Projects;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Builds a tooling snapshot whose external declarations come from the same PackageApiMetadata
/// rehydration path used for installed .cvlib dependencies, without touching the machine package cache.
/// </summary>
internal static class ExternalPackageToolingFixture
{
	internal static (ProjectSnapshot Snapshot, DocumentSnapshot Document) Create(
		string consumerSource,
		PackageApiMetadata metadata,
		string packageId = "NativeApi",
		string version = "1.0.0",
		IReadOnlyList<PackageSourceDocument>? packageSources = null,
		string? targetDisplay = null,
		int pointerBytes = 0,
		WorkspaceSemanticInputs.TargetInput? target = null)
	{
		var session = Guid.NewGuid();
		var projectId = new ProjectId(session, 0);
		var documentId = new DocumentId(session, 0);
		var document = new DocumentSnapshot(
			documentId,
			Path.Combine(Path.GetTempPath(), $"cvolo-tooling-{Guid.NewGuid():N}.cvl"),
			SourceText.From(consumerSource),
			null);
		var externalUnits = CreateUnits(packageId, version, metadata, targetDisplay, pointerBytes);
		var snapshot = ProjectSnapshot.CreateOwned(
			projectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [documentId] = document },
			externalUnits,
			packageSources,
			target: target);
		return (snapshot, snapshot.GetDocument(documentId));
	}

	internal static PackageApiMetadata NormalizeMetadata(PackageApiMetadata metadata)
	{
		return new PackageApiMetadata
		{
			Units = metadata.Units,
			NativeLibraries = metadata.NativeLibraries,
			TargetLayouts = metadata.TargetLayouts
				.Select(entry => PackageApiTargetLayout.FromProducer(metadata.Units, new PackageApiTargetLayout
				{
					Target = entry.Target,
					PointerBytes = entry.PointerBytes,
					LayoutRevision = entry.LayoutRevision,
					StructLayouts = entry.StructLayouts,
					UnionLayouts = entry.UnionLayouts,
					AbiRevision = entry.AbiRevision,
					AbiContracts = entry.AbiContracts,
					DeferredSdkContracts = entry.DeferredSdkContracts,
					VerifiedClosureRevision = entry.VerifiedClosureRevision,
					VerifiedDependencies = entry.VerifiedDependencies,
					RequiresHostedRuntime = entry.RequiresHostedRuntime,
					PublicationMode = entry.PublicationMode,
					VerifiedContractRevision = entry.VerifiedContractRevision,
					VerifiedEffectRevision = entry.VerifiedEffectRevision,
					VerifiedEffectSummaries = entry.VerifiedEffectSummaries,
					ProducerPlans = entry.StructLayouts.ToDictionary(layout => layout.Name, layout => layout.ToPlan(), StringComparer.Ordinal),
					ProducerUnionPlans = entry.UnionLayouts.ToDictionary(layout => layout.Name, layout => layout.ToPlan(), StringComparer.Ordinal),
				}))
				.ToArray(),
			EvidenceSchemaVersion = metadata.EvidenceSchemaVersion,
			SpecializationEvidence = metadata.SpecializationEvidence
		};
	}

	internal static ExternalSemanticUnit[] CreateUnits(
		string packageId,
		string version,
		PackageApiMetadata metadata,
		string? targetDisplay = null,
		int pointerBytes = 0)
	{
		// Exercise the serialized package boundary before tooling sees any declarations. This keeps
		// the fixture honest: hover/completion/signature help consume reconstructed metadata, not
		// syntax objects shared with the producer side of the test.
		var producerMetadata = NormalizeMetadata(metadata);
		var roundTripped = JsonSerializer.Deserialize<PackageApiMetadata>(producerMetadata.Serialize())
			?? throw new InvalidOperationException("Package API metadata did not deserialize.");
		var structLayouts = targetDisplay is null ? null : roundTripped.ResolveStructLayouts(targetDisplay, pointerBytes);
		var abiContracts = targetDisplay is null ? null : roundTripped.GetAbiContracts(targetDisplay, pointerBytes);
		var callableDefaults = roundTripped.GetCallableDefaults();
		return roundTripped.CreateCompilationUnits(packageId, version)
			.Select((unit, index) => new ExternalSemanticUnit(unit, ExternalSemanticUnitKind.ExternalPackageApi, packageId, version,
				SpecializationEvidenceKeys: roundTripped.GetSpecializationEvidenceKeys().Count > 0 ? roundTripped.GetSpecializationEvidenceKeys() : null,
				SpecializationEvidenceSchemaVersion: roundTripped.EvidenceSchemaVersion)
			{
				CallableDefaults = callableDefaults,
				StructLayouts = structLayouts,
				AbiContracts = abiContracts,
				SerializedApi = Convert.ToBase64String(roundTripped.Serialize()),
				SyntaxFactory = () => roundTripped.CreateCompilationUnits(packageId, version)[index]
			})
			.ToArray();
	}

	internal static PackageApiMetadata NativeSurface() => new()
	{
		Units =
		[
			new PackageApiUnit
			{
				Namespace = "NativeApi",
				Unions =
				[
					new PackageApiUnion
					{
						Name = "Payload",
						IsUnsafe = true,
						Fields = [new PackageApiUnionField("int", "Value", Visibility.Public)]
					}
				],
				Delegates =
				[
					new PackageApiDelegate
					{
						Name = "Callback",
						ReturnType = "int",
						Parameters = [new PackageApiParameter("int", "value")],
						IsNative = true,
						CallingConvention = "C"
					}
				],
				Globals =
				[
					new PackageApiGlobal
					{
						Name = "Counter",
						Type = "int",
						IsMutable = true,
						IsForeign = true,
						CallingConvention = "system",
						ImportName = "native_counter",
						LibraryName = "native",
						WinPath = "native.lib",
						LinuxPath = "./libnative.so",
						MacPath = "./libnative.dylib"
					}
				]
			}
		],
		NativeLibraries =
		[
			new Cvolo.Analysis.Symbols.FFI.NativeLibraryInfo(
				"native", "native.lib", "./libnative.so", "./libnative.dylib")
		]
	};
}
