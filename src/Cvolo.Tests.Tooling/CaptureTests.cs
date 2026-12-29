using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Packages;
using Cvolo.Packaging;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Covers the frozen-capture producer/consumer contract: <c>CaptureUniverseV1</c> records every
/// input byte, and <c>BuildSnapshotFromCaptureV1</c> reconstructs an equivalent snapshot with no
/// further file-system access and fresh, generation-owned syntax.
/// </summary>
public sealed class CaptureTests
{
	private static readonly string MainSource = "int main() { return 0; }\n";
	private static readonly string LibSource = "int Helper() { return 42; }\n";
	private const string LayoutSource = """
		public struct Header { public byte Kind; public int Length; }
		public struct Payload { public byte Tag; public long Value; }
		int main() { return 0; }
		""";

	[Fact]
	public void CaptureUniverse_RecordsEverySourceRead()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource), ("Lib.cvl", LibSource));
		var workspace = CvoloWorkspace.Create();
		var reader = new RecordingCompilerInputReader(FileSystemCompilerInputReader.Instance);

		var result = workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), reader, cancellation: TestContext.Current.CancellationToken);

		var captured = Assert.IsType<CaptureResult.Captured>(result);
		Assert.Contains(Path.GetFullPath(fixture.GetPath("Main.cvl")), reader.Reads);
		Assert.Contains(Path.GetFullPath(fixture.GetPath("Lib.cvl")), reader.Reads);
		Assert.Contains(captured.Capture.Sources, s => s.Path == Path.GetFullPath(fixture.GetPath("Main.cvl")));
	}

	[Fact]
	public void CaptureUniverse_RejectsUnsupportedTarget()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();

		var result = workspace.CaptureUniverseV1(
			new ToolingCaptureRequest(fixture.ProjectFilePath, RequestedTarget: "aarch64-linux-gnu"),
			FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken);

		var unavailable = Assert.IsType<CaptureResult.Unavailable>(result);
		Assert.Equal(CaptureUnavailableReason.UnsupportedTarget, unavailable.Reason);
	}

	[Fact]
	public void Build_RestoresEquivalentSnapshot_WithNoDiskAccess()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource), ("Lib.cvl", LibSource));
		var workspace = CvoloWorkspace.Create();
		var reader = new RecordingCompilerInputReader(FileSystemCompilerInputReader.Instance);

		var captured = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), reader, cancellation: TestContext.Current.CancellationToken));

		// Remove the project sources after capture: a build must not need them again.
		File.Delete(fixture.GetPath("Main.cvl"));
		File.Delete(fixture.GetPath("Lib.cvl"));

		var build = workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken);

		var ready = Assert.IsType<BuildResult.Ready>(build);
		Assert.True(ready.Project.TryGetDocumentId(fixture.GetPath("Main.cvl"), out var mainId));
		Assert.Equal(MainSource, ready.Snapshot.GetDocument(mainId).Text.ToString());
		Assert.DoesNotContain(ready.Snapshot.GetDocument(mainId).GetDiagnostics(),
			d => d.Severity == DiagnosticSeverity.Error);

		using var canonicalFixture = TempProject.Create(("Main.cvl", MainSource));
		var canonicalWorkspace = CvoloWorkspace.Create();
		var canonical = CaptureWithLibrary(canonicalWorkspace, canonicalFixture, CanonicalDefaultsMetadata());
		File.Delete(canonicalFixture.GetPath("Main.cvl"));
		File.Delete(Path.Combine(canonicalFixture.GetPath("libs"), "Defaults.cvlib"));

		var restored = Assert.IsType<BuildResult.Ready>(canonicalWorkspace.BuildSnapshotFromCaptureV1(canonical.Capture, cancellation: TestContext.Current.CancellationToken));
		var restoredDefaults = Assert.Single(restored.Snapshot.ExternalUnits, unit => unit.PackageId == "Defaults").CallableDefaults;
		Assert.NotNull(restoredDefaults);
		Assert.Equal("80000000", restoredDefaults["Defaults|ReadFloat|float|0"].FloatingBits);
		Assert.Equal("type-key-v1:producer", restoredDefaults["Defaults|ReadMode|Defaults.Mode|0"].EnumIdentity);
		Assert.Equal("8000000000000000", restoredDefaults["Defaults|ReadMode|Defaults.Mode|0"].EnumBits);
	}

	/// <summary>
	/// Cancellation during capture discovery or restore is external to capture and
	/// build results; it throws instead of reporting a failure or publishing partial
	/// restored callable defaults, and a later uncancelled restore succeeds fully.
	/// </summary>
	[Fact]
	public void CaptureAndRestore_PreserveCancellationWithoutPartialDefaults()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();

		Assert.Throws<OperationCanceledException>(() => workspace.CaptureUniverseV1(
			new ToolingCaptureRequest(fixture.ProjectFilePath),
			FileSystemCompilerInputReader.Instance,
			cancellation.Token));

		using var canonicalFixture = TempProject.Create(("Main.cvl", MainSource));
		var canonicalWorkspace = CvoloWorkspace.Create();
		var captured = CaptureWithLibrary(canonicalWorkspace, canonicalFixture, CanonicalDefaultsMetadata());

		Assert.Throws<OperationCanceledException>(() => canonicalWorkspace.BuildSnapshotFromCaptureV1(
			captured.Capture,
			cancellation: cancellation.Token));

		var restored = Assert.IsType<BuildResult.Ready>(canonicalWorkspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		var defaults = Assert.Single(restored.Snapshot.ExternalUnits, unit => unit.PackageId == "Defaults").CallableDefaults;
		Assert.NotNull(defaults);
		Assert.Equal("80000000", defaults["Defaults|ReadFloat|float|0"].FloatingBits);
		Assert.Equal("8000000000000000", defaults["Defaults|ReadMode|Defaults.Mode|0"].EnumBits);
	}

	[Fact]
	public void Build_AppliesSourceOverrides()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		var mainPath = Path.GetFullPath(fixture.GetPath("Main.cvl"));
		const string Overlay = "int main() { return 7; }\n";

		var captured = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(
				new ToolingCaptureRequest(fixture.ProjectFilePath, new Dictionary<string, string> { [mainPath] = Overlay }),
				FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));

		var ready = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));

		Assert.True(ready.Project.TryGetDocumentId(mainPath, out var mainId));
		Assert.Equal(Overlay, ready.Snapshot.GetDocument(mainId).Text.ToString());
	}

	[Fact]
	public void Build_ProducesFreshSyntaxObjects_PerGeneration()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();

		var captured = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));

		var first = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		var second = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));

		Assert.True(first.Project.TryGetDocumentId(fixture.GetPath("Main.cvl"), out var firstId));
		Assert.True(second.Project.TryGetDocumentId(fixture.GetPath("Main.cvl"), out var secondId));

		Assert.True(first.Snapshot.TryGetParsedUnit(firstId, out var firstUnit));
		Assert.True(second.Snapshot.TryGetParsedUnit(secondId, out var secondUnit));

		Assert.NotNull(firstUnit);
		Assert.NotNull(secondUnit);
		Assert.NotSame(firstUnit, secondUnit);
	}

	[Fact]
	public void Build_PreservesDocumentIds_FromPriorProject()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		var mainPath = Path.GetFullPath(fixture.GetPath("Main.cvl"));

		var captured = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));

		var first = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		Assert.True(first.Project.TryGetDocumentId(mainPath, out var firstId));

		var second = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, first.Project, cancellation: TestContext.Current.CancellationToken));
		Assert.True(second.Project.TryGetDocumentId(mainPath, out var secondId));

		Assert.Equal(firstId, secondId);
	}

	[Fact]
	public void Build_ProducesDeterministicCaptureDigest()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();

		var first = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));
		var second = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));

		Assert.Equal(first.Capture.CaptureDigest, second.Capture.CaptureDigest);

		using var canonicalFixture = TempProject.Create(("Main.cvl", MainSource));
		var canonical = CaptureWithLibrary(workspace, canonicalFixture, CanonicalDefaultsMetadata());
		var repeated = CaptureWithLibrary(CvoloWorkspace.Create(), canonicalFixture, CanonicalDefaultsMetadata());
		Assert.Equal(canonical.Capture.CaptureDigest, repeated.Capture.CaptureDigest);

		var changedBits = CaptureWithLibrary(CvoloWorkspace.Create(), canonicalFixture, CanonicalDefaultsMetadata(nanBits: "7FC00001"));
		Assert.NotEqual(canonical.Capture.CaptureDigest, changedBits.Capture.CaptureDigest);

		var changedIdentity = CaptureWithLibrary(CvoloWorkspace.Create(), canonicalFixture, CanonicalDefaultsMetadata(enumIdentity: "type-key-v1:other"));
		Assert.NotEqual(canonical.Capture.CaptureDigest, changedIdentity.Capture.CaptureDigest);

		var changedEnumBits = CaptureWithLibrary(CvoloWorkspace.Create(), canonicalFixture, CanonicalDefaultsMetadata(enumBits: "0000000000000001"));
		Assert.NotEqual(canonical.Capture.CaptureDigest, changedEnumBits.Capture.CaptureDigest);
	}

	[Fact]
	public void ReorderedLayoutQueries_FromCapturedSnapshot_ReturnIdenticalResults()
	{
		using var fixture = TempProject.Create(("Main.cvl", LayoutSource));
		var workspace = CvoloWorkspace.Create();
		var captured = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(new ToolingCaptureRequest(fixture.ProjectFilePath), FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));

		var first = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		var second = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		Assert.True(first.Project.TryGetDocumentId(fixture.GetPath("Main.cvl"), out var firstId));
		Assert.True(second.Project.TryGetDocumentId(fixture.GetPath("Main.cvl"), out var secondId));

		var firstHeader = LayoutAt(first, firstId, "Header");
		var firstPayload = LayoutAt(first, firstId, "Payload");
		var secondPayload = LayoutAt(second, secondId, "Payload");
		var secondHeader = LayoutAt(second, secondId, "Header");

		Assert.Equal(Signature(firstHeader), Signature(secondHeader));
		Assert.Equal(Signature(firstPayload), Signature(secondPayload));
	}

	private static Cvolo.Compiler.Tooling.TypeLayoutInspection? LayoutAt(BuildResult.Ready ready, DocumentId document, string typeName)
	{
		var source = ready.Snapshot.GetDocument(document).Text.ToString();
		var nameIndex = source.IndexOf($"struct {typeName}", StringComparison.Ordinal);
		Assert.True(nameIndex >= 0);
		return ready.Snapshot.GetTypeLayoutAtPosition(document, nameIndex + "struct ".Length);
	}

	private static string Signature(Cvolo.Compiler.Tooling.TypeLayoutInspection? layout)
	{
		Assert.NotNull(layout);
		return string.Join('|', layout!.TypeDisplay, layout.TargetDisplay, layout.Size, layout.Alignment,
			layout.PayloadSize, layout.PaddingSize, layout.Stride, layout.ElementCount, layout.ElementSize,
			layout.ElementAlignment,
			string.Join(';', layout.Members.Select(member => $"{member.Name}:{member.Offset}:{member.Size}:{member.Alignment}")),
			string.Join(';', layout.Padding.Select(padding => $"{padding.Kind}:{padding.Offset}:{padding.Size}")));
	}

	[Fact]
	public void PrepareAnalysisV1_ReturnsHandleForSnapshot()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);

		var handle = project.InitialSnapshot.PrepareAnalysisV1();

		Assert.Same(project.InitialSnapshot, handle.Snapshot);
	}

	[Fact]
	public void CaptureRoundTrip_PreservesCanonicalFloatingAndEnumDefaultPayloads()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		var captured = CaptureWithLibrary(workspace, fixture, CanonicalDefaultsMetadata());

		var external = Assert.Single(captured.Capture.ExternalUnits, unit => unit.PackageId == "Defaults");
		Assert.NotNull(external.CallableDefaults);
		var capturedDefaults = external.CallableDefaults!;
		Assert.Equal("-0", capturedDefaults["Defaults|ReadFloat|float|0"].Value);
		Assert.Equal("80000000", capturedDefaults["Defaults|ReadFloat|float|0"].FloatingBits);
		Assert.Equal("16777216", capturedDefaults["Defaults|ReadDouble|double|0"].Value);
		Assert.Equal("4170000000000000", capturedDefaults["Defaults|ReadDouble|double|0"].FloatingBits);
		Assert.Equal("7FC00000", capturedDefaults["Defaults|ReadNaN|float|0"].FloatingBits);
		Assert.Equal("type-key-v1:producer", capturedDefaults["Defaults|ReadMode|Defaults.Mode|0"].EnumIdentity);
		Assert.Equal("8000000000000000", capturedDefaults["Defaults|ReadMode|Defaults.Mode|0"].EnumBits);
		Assert.Equal("2", capturedDefaults["Defaults|ReadHidden|int|0"].Value);

		var ready = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		var closure = Assert.IsType<WorkspaceSemanticInputs.WorkspaceModuleClosure>(
			ready.Snapshot.CompilationInputs.Read(WorkspaceSemanticInputs.ModuleClosure).Value);
		var packageClosure = Assert.Single(closure.Packages, package => package.PackageId == "Defaults");
		Assert.Contains("\"FloatingBits\":\"80000000\"", packageClosure.Contracts, StringComparison.Ordinal);
		Assert.Contains("\"EnumIdentity\":\"type-key-v1:producer\"", packageClosure.Contracts, StringComparison.Ordinal);
		Assert.Contains("\"EnumBits\":\"8000000000000000\"", packageClosure.Contracts, StringComparison.Ordinal);
		var restoredDefaults = Assert.Single(ready.Snapshot.ExternalUnits, unit => unit.PackageId == "Defaults").CallableDefaults;
		Assert.NotNull(restoredDefaults);
		Assert.Equal(capturedDefaults.Count, restoredDefaults!.Count);
		foreach (var (key, capturedDefault) in capturedDefaults)
		{
			var restored = restoredDefaults[key];
			Assert.Equal(capturedDefault.Kind, restored.Kind.ToString());
			Assert.Equal(capturedDefault.TypeName, restored.TypeName);
			Assert.Equal(capturedDefault.Value, restored.Value);
			Assert.Equal(capturedDefault.EnumTypeName, restored.EnumTypeName);
			Assert.Equal(capturedDefault.FloatingBits, restored.FloatingBits);
			Assert.Equal(capturedDefault.EnumIdentity, restored.EnumIdentity);
			Assert.Equal(capturedDefault.EnumBits, restored.EnumBits);
		}
	}

	[Fact]
	public void CaptureDigest_ChangesWhenCanonicalDefaultBitsChange()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var original = CaptureWithLibrary(CvoloWorkspace.Create(), fixture, CanonicalDefaultsMetadata());

		var nanBits = CaptureWithLibrary(CvoloWorkspace.Create(), fixture, CanonicalDefaultsMetadata(nanBits: "7FC00001"));
		var enumIdentity = CaptureWithLibrary(CvoloWorkspace.Create(), fixture, CanonicalDefaultsMetadata(enumIdentity: "type-key-v1:other"));
		var enumBits = CaptureWithLibrary(CvoloWorkspace.Create(), fixture, CanonicalDefaultsMetadata(enumBits: "0000000000000001"));

		Assert.NotEqual(original.Capture.CaptureDigest, nanBits.Capture.CaptureDigest);
		Assert.NotEqual(original.Capture.CaptureDigest, enumIdentity.Capture.CaptureDigest);
		Assert.NotEqual(original.Capture.CaptureDigest, enumBits.Capture.CaptureDigest);
	}

	[Fact]
	public void CaptureSnapshot_RestoresCanonicalDefaultDisplayText()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		var captured = CaptureWithLibrary(workspace, fixture, CanonicalDefaultsMetadata());
		var ready = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));

		var defaults = Assert.Single(ready.Snapshot.ExternalUnits, unit => unit.PackageId == "Defaults").CallableDefaults;
		Assert.NotNull(defaults);
		Assert.Equal("-0", defaults!["Defaults|ReadFloat|float|0"].DisplayText);
		Assert.Equal("16777216", defaults["Defaults|ReadDouble|double|0"].DisplayText);
		Assert.Equal("NaN", defaults["Defaults|ReadNaN|float|0"].DisplayText);
		Assert.Equal("Defaults.Mode.High", defaults["Defaults|ReadMode|Defaults.Mode|0"].DisplayText);
		Assert.Equal("2", defaults["Defaults|ReadHidden|int|0"].DisplayText);
	}

	/// <summary>
	/// Tooling capture and restore expose the same canonical defaults, payload
	/// fields, and display text as the source package metadata without rebinding
	/// by consumer-visible names.
	/// </summary>
	[Fact]
	public void ToolingAndPackageDefaultsMatchSource()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		var metadata = CanonicalDefaultsMetadata();
		var captured = CaptureWithLibrary(workspace, fixture, metadata);
		var ready = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		var restoredDefaults = Assert.Single(ready.Snapshot.ExternalUnits, unit => unit.PackageId == "Defaults").CallableDefaults;
		Assert.NotNull(restoredDefaults);

		var packageDefaults = metadata.GetCallableDefaults();
		Assert.Equal(packageDefaults.Count, restoredDefaults!.Count);
		foreach (var (key, packageDefault) in packageDefaults)
		{
			var restored = restoredDefaults[key];
			Assert.Equal(packageDefault.Kind.ToString(), restored.Kind.ToString());
			Assert.Equal(packageDefault.TypeName, restored.TypeName);
			Assert.Equal(packageDefault.Value, restored.Value);
			Assert.Equal(packageDefault.EnumTypeName, restored.EnumTypeName);
			Assert.Equal(packageDefault.FloatingBits, restored.FloatingBits);
			Assert.Equal(packageDefault.EnumIdentity, restored.EnumIdentity);
			Assert.Equal(packageDefault.EnumBits, restored.EnumBits);
			Assert.Equal(packageDefault.DisplayText, restored.DisplayText);
		}

		Assert.Equal("-0", restoredDefaults["Defaults|ReadFloat|float|0"].DisplayText);
		Assert.Equal("80000000", restoredDefaults["Defaults|ReadFloat|float|0"].FloatingBits);
		Assert.Equal("16777216", restoredDefaults["Defaults|ReadDouble|double|0"].DisplayText);
		Assert.Equal("4170000000000000", restoredDefaults["Defaults|ReadDouble|double|0"].FloatingBits);
		Assert.Equal("NaN", restoredDefaults["Defaults|ReadNaN|float|0"].DisplayText);
		Assert.Equal("7FC00000", restoredDefaults["Defaults|ReadNaN|float|0"].FloatingBits);
		Assert.Equal("Defaults.Mode.High", restoredDefaults["Defaults|ReadMode|Defaults.Mode|0"].DisplayText);
		Assert.Equal("8000000000000000", restoredDefaults["Defaults|ReadMode|Defaults.Mode|0"].EnumBits);
		Assert.Equal("2", restoredDefaults["Defaults|ReadHidden|int|0"].DisplayText);
	}

	[Fact]
	public void Build_RejectsCorruptCallableDefaultPayload_NoSilentDrop()
	{
		var capture = CreateCaptureWithDefaults(new Dictionary<string, CapturedCallableDefault>
		{
			["Defaults|Read|float|0"] = new("Floating", "float", "-0", FloatingBits: "00000000")
		});

		var failed = Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(capture, cancellation: TestContext.Current.CancellationToken));

		Assert.Contains("Defaults|Read|float|0", failed.Reason, StringComparison.Ordinal);
		Assert.Contains("invalid canonical payload", failed.Reason, StringComparison.Ordinal);
		Assert.Equal("test-digest", failed.CaptureDigest);
	}

	[Fact]
	public void Build_RejectsUnknownDefaultKind()
	{
		var capture = CreateCaptureWithDefaults(new Dictionary<string, CapturedCallableDefault>
		{
			["Defaults|Read|float|0"] = new("Mystery", "float", "0")
		});

		var failed = Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(capture, cancellation: TestContext.Current.CancellationToken));

		Assert.Contains("unknown kind 'Mystery'", failed.Reason, StringComparison.Ordinal);
		Assert.Equal("test-digest", failed.CaptureDigest);
	}

	[Fact]
	public void Build_RejectsMissingCanonicalFloatingOrEnumFields_FromLegacySchemaAsPolicyRequires()
	{
		var legacy = CreateCaptureWithDefaults(
			new Dictionary<string, CapturedCallableDefault>
			{
				["Defaults|Read|float|0"] = new("Floating", "float", "-0")
			},
			schemaVersion: 3);
		var unavailable = Assert.IsType<BuildResult.Unavailable>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(legacy, cancellation: TestContext.Current.CancellationToken));
		Assert.Contains("schema version 3", unavailable.Reason, StringComparison.Ordinal);

		var missingEnumBits = CreateCaptureWithDefaults(new Dictionary<string, CapturedCallableDefault>
		{
			["Defaults|Read|float|0"] = new("EnumValue", "Defaults.Mode", "High", "Defaults.Mode")
			{
				EnumIdentity = "type-key-v1:producer"
			}
		});
		var failed = Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(missingEnumBits, cancellation: TestContext.Current.CancellationToken));
		Assert.Contains("invalid canonical payload", failed.Reason, StringComparison.Ordinal);
	}

	[Fact]
	public void Build_RejectsNontrailingCapturedDefaults()
	{
		const string source = "namespace Defaults;\npublic float Read(float first, float second) { return first; }\n";
		var capture = CreateCaptureWithDefaults(
			new Dictionary<string, CapturedCallableDefault>
			{
				["Defaults|Read|float,float|0"] = new("Floating", "float", "0", FloatingBits: "00000000")
			},
			source: source);

		var failed = Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(capture, cancellation: TestContext.Current.CancellationToken));

		Assert.Contains("trailing", failed.Reason, StringComparison.Ordinal);
	}

	private static PackageApiMetadata CanonicalDefaultsMetadata(
		string nanBits = "7FC00000",
		string enumIdentity = "type-key-v1:producer",
		string enumBits = "8000000000000000")
	{
		return new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Defaults",
					Enums =
					[
						new PackageApiEnum
						{
							Name = "Mode",
							StorageType = "ulong",
							Variants =
							[
								new PackageApiEnumVariant
								{
									Name = "High",
									Value = new PackageApiEnumExpression
									{
										Kind = "integer",
										IntegerValue = 9223372036854775808UL,
										IntegerType = "ulong"
									}
								}
							]
						}
					],
					Functions =
					[
						new PackageApiFunction
						{
							Name = "ReadFloat",
							ReturnType = "float",
							Parameters =
							[
								new PackageApiParameter("float", "value", new PackageApiParameterDefault("Floating", "float", "-0")
								{
									FloatingBits = "80000000"
								})
							]
						},
						new PackageApiFunction
						{
							Name = "ReadDouble",
							ReturnType = "double",
							Parameters =
							[
								new PackageApiParameter("double", "value", new PackageApiParameterDefault("Floating", "double", "16777216")
								{
									FloatingBits = "4170000000000000"
								})
							]
						},
						new PackageApiFunction
						{
							Name = "ReadNaN",
							ReturnType = "float",
							Parameters =
							[
								new PackageApiParameter("float", "value", new PackageApiParameterDefault("Floating", "float", "NaN")
								{
									FloatingBits = nanBits
								})
							]
						},
						new PackageApiFunction
						{
							Name = "ReadMode",
							ReturnType = "Defaults.Mode",
							Parameters =
							[
								new PackageApiParameter("Defaults.Mode", "value", new PackageApiParameterDefault("EnumValue", "Defaults.Mode", "High", "Defaults.Mode")
								{
									EnumIdentity = enumIdentity,
									EnumBits = enumBits
								})
							]
						},
						new PackageApiFunction
						{
							Name = "ReadHidden",
							ReturnType = "int",
							Parameters =
							[
								new PackageApiParameter("int", "value", new PackageApiParameterDefault("Integer", "int", "2"))
							]
						}
					]
				}
			]
		};
	}

	private static CaptureResult.Captured CaptureWithLibrary(
		CvoloWorkspace workspace,
		TempProject fixture,
		PackageApiMetadata metadata)
	{
		var libraries = fixture.GetPath("libs");
		Directory.CreateDirectory(libraries);
		WriteLibrary(Path.Combine(libraries, "Defaults.cvlib"), metadata);
		File.Delete(fixture.ProjectFilePath);
		return Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(
				new ToolingCaptureRequest(Path.GetDirectoryName(fixture.ProjectFilePath)!, LibraryPaths: [libraries]),
				FileSystemCompilerInputReader.Instance));
	}

	private static void WriteLibrary(string path, PackageApiMetadata metadata)
	{
		if (File.Exists(path))
		{
			File.Delete(path);
		}

		var manifestJson = JsonSerializer.Serialize(new
		{
			Format = "cvlib.slice-manifest.v1",
			PackageId = "Defaults",
			Version = "1.0.0",
			Dependencies = Array.Empty<object>(),
			Slices = Array.Empty<object>(),
		});

		var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
		var api = metadata.Serialize();
		var sector1 = new byte[4 + manifestBytes.Length + api.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)manifestBytes.Length);
		manifestBytes.CopyTo(sector1, 4);
		api.CopyTo(sector1, 4 + manifestBytes.Length);

		var writer = new CvlArchiveWriter();
		writer.SetSector(1, sector1);
		writer.WriteUnsigned(path);
	}

	[Fact]
	public void CaptureRestore_PreservesGenericConstraintsDefaultsAndPrintsClauses()
	{
		using var fixture = TempProject.Create(("Main.cvl", MainSource));
		var workspace = CvoloWorkspace.Create();
		var captured = CaptureWithLibrary(workspace, fixture, GenericTemplateMetadata("IValue", "int"));
		var external = Assert.Single(captured.Capture.ExternalUnits, unit => unit.PackageId == "Defaults");
		Assert.NotNull(external.GenericMetadata);
		Assert.Equal("function|GenericPkg|Identity|T,A|T", Assert.Single(external.GenericMetadata!.Keys, key => key.StartsWith("function|", StringComparison.Ordinal)));

		File.Delete(fixture.GetPath("Main.cvl"));
		File.Delete(Path.Combine(fixture.GetPath("libs"), "Defaults.cvlib"));
		var restored = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(captured.Capture, cancellation: TestContext.Current.CancellationToken));
		var unit = Assert.Single(restored.Snapshot.ExternalUnits, candidate => candidate.PackageId == "Defaults");
		Assert.Contains("where T : IValue", unit.Unit.Context.Source, StringComparison.Ordinal);
		Assert.Contains("where default A : int", unit.Unit.Context.Source, StringComparison.Ordinal);
		Assert.Contains("struct Box<T>", unit.Unit.Context.Source, StringComparison.Ordinal);
		Assert.Contains("where T : IValue", unit.Unit.Context.Source, StringComparison.Ordinal);

		using var changedFixture = TempProject.Create(("Main.cvl", MainSource));
		var changed = CaptureWithLibrary(CvoloWorkspace.Create(), changedFixture, GenericTemplateMetadata("IOther", "long"));
		Assert.NotEqual(captured.Capture.CaptureDigest, changed.Capture.CaptureDigest);
	}

	[Fact]
	public void Build_RejectsCorruptMissingAndUnknownGenericMetadata()
	{
		const string source = "namespace GenericPkg;\npublic int Identity<T>(T value) where T : IValue { return 0; }\n";
		var valid = new CapturedGenericMetadata(
			"function|GenericPkg|Identity|T|T",
			"function",
			"GenericPkg",
			"Identity",
			["T"],
			new Dictionary<string, IReadOnlyList<string>> { ["T"] = ["IValue"] },
			new Dictionary<string, string>());

		var corruptSchema = CreateCaptureWithGenericMetadata(source, valid, schemaVersion: 2);
		Assert.Contains("generic metadata schema version", Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(corruptSchema, cancellation: TestContext.Current.CancellationToken)).Reason, StringComparison.Ordinal);

		var missing = CreateCaptureWithGenericMetadata(source, null);
		Assert.Contains("missing generic metadata", Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(missing, cancellation: TestContext.Current.CancellationToken)).Reason, StringComparison.Ordinal);

		var unknownParameter = valid with { Defaults = new Dictionary<string, string> { ["U"] = "int" } };
		Assert.Contains("invalid generic metadata", Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(CreateCaptureWithGenericMetadata(source, unknownParameter), cancellation: TestContext.Current.CancellationToken)).Reason, StringComparison.Ordinal);

		var changedConstraint = valid with { Constraints = new Dictionary<string, IReadOnlyList<string>> { ["T"] = ["IOther"] } };
		Assert.Contains("does not match declaration", Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(CreateCaptureWithGenericMetadata(source, changedConstraint), cancellation: TestContext.Current.CancellationToken)).Reason, StringComparison.Ordinal);

		var extra = CreateCaptureWithGenericMetadata("namespace GenericPkg;\npublic int Identity(int value) { return value; }\n", valid);
		Assert.Contains("unknown declaration", Assert.IsType<BuildResult.Failed>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(extra, cancellation: TestContext.Current.CancellationToken)).Reason, StringComparison.Ordinal);
	}

	[Fact]
	public void CaptureRestore_PreservesEvidenceKeysAndInvalidatesDigestWhenWitnessChanges()
	{
		var firstKey = MakeEvidenceKey("requirement:Demo.IAlpha");
		var secondKey = MakeEvidenceKey("requirement:Demo.IBeta");
		Assert.NotEqual(firstKey, secondKey);

		using var firstFixture = TempProject.Create(("Main.cvl", MainSource));
		var firstCapture = CaptureWithLibrary(CvoloWorkspace.Create(), firstFixture, EvidenceMetadata(firstKey));
		var firstExternal = Assert.Single(firstCapture.Capture.ExternalUnits, unit => unit.PackageId == "Defaults");
		Assert.Equal(firstKey, firstExternal.SpecializationEvidenceKeys!["Demo.Use<int>"]);

		using var secondFixture = TempProject.Create(("Main.cvl", MainSource));
		var secondCapture = CaptureWithLibrary(CvoloWorkspace.Create(), secondFixture, EvidenceMetadata(secondKey));
		Assert.NotEqual(firstCapture.Capture.CaptureDigest, secondCapture.Capture.CaptureDigest);

		File.Delete(firstFixture.GetPath("Main.cvl"));
		File.Delete(Path.Combine(firstFixture.GetPath("libs"), "Defaults.cvlib"));
		var restored = Assert.IsType<BuildResult.Ready>(CvoloWorkspace.Create().BuildSnapshotFromCaptureV1(firstCapture.Capture, cancellation: TestContext.Current.CancellationToken));
		var restoredUnit = Assert.Single(restored.Snapshot.ExternalUnits, unit => unit.PackageId == "Defaults");
		Assert.Equal(firstKey, restoredUnit.SpecializationEvidenceKeys!["Demo.Use<int>"]);
	}

	private static string MakeEvidenceKey(string requirementToken)
	{
		var universe = new Cvolo.Analysis.Symbols.Base.TypeUniverse();
		var definition = universe.AllocateDeclaration(stableToken: "namespace:Demo:declaration:function:Use");
		var instance = Cvolo.Analysis.Symbols.Base.TypeIdentity.Constructed(definition, [Cvolo.Analysis.Symbols.Base.TypeSymbol.Int]);
		var evidence = Cvolo.Analysis.Symbols.Base.TypeIdentity.WithEvidence(instance,
			[Cvolo.Analysis.Symbols.Base.TypeIdentity.ForStableToken(requirementToken)]);
		Assert.True(evidence.TryGetExternalKey(out var key));
		return key;
	}

	private static PackageApiMetadata EvidenceMetadata(string externalKey)
	{
		return new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Defaults",
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Use",
							ReturnType = "int",
							Parameters = []
						}
					]
				}
			],
			SpecializationEvidence = [new PackageSpecializationEvidence("Demo.Use<int>", externalKey)]
		};
	}

	private static PackageApiMetadata GenericTemplateMetadata(string bound, string defaultType)
	{
		return new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "GenericPkg",
					Structs =
					[
						new PackageApiStruct
						{
							Name = "Box",
							GenericParameters = ["T"],
							GenericParameterConstraints = new Dictionary<string, List<string>> { ["T"] = [bound] },
							Fields = [new PackageApiStructField("T", "Value", Visibility.Public)]
						}
					],
					Unions =
					[
						new PackageApiUnion
						{
							Name = "Choice",
							GenericParameters = ["T"],
							GenericParameterDefaults = new Dictionary<string, string> { ["T"] = defaultType },
							Fields = [new PackageApiUnionField("T", "Value", Visibility.Public)]
						}
					],
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Identity",
							ReturnType = "T",
							GenericParameters = ["T", "A"],
							GenericParameterConstraints = new Dictionary<string, List<string>> { ["T"] = [bound] },
							GenericParameterDefaults = new Dictionary<string, string> { ["A"] = defaultType },
							Parameters = [new PackageApiParameter("T", "value")]
						}
					]
				}
			]
		};
	}

	private static FrozenUniverseCapture CreateCaptureWithGenericMetadata(
		string source,
		CapturedGenericMetadata? metadata,
		int schemaVersion = 1)
	{
		var external = new CapturedExternalUnit(
			"<package:GenericPkg@1.0.0:0>",
			source,
			CapturedExternalUnitKind.ExternalPackageApi,
			"GenericPkg",
			"1.0.0",
			GenericMetadata: metadata is null ? null : new Dictionary<string, CapturedGenericMetadata> { [metadata.DeclarationKey] = metadata },
			GenericMetadataSchemaVersion: schemaVersion);
		return new FrozenUniverseCapture(
			FrozenUniverseCapture.CurrentSchemaVersion,
			"C:\\test\\Fixture.cvlproj",
			"host",
			[],
			[],
			[external],
			[],
			[],
			"test-digest");
	}

	private static FrozenUniverseCapture CreateCaptureWithDefaults(
		IReadOnlyDictionary<string, CapturedCallableDefault> defaults,
		int schemaVersion = FrozenUniverseCapture.CurrentSchemaVersion,
		string? source = null)
	{
		const string DefaultSource = "namespace Defaults;\npublic float Read(float value) { return value; }\n";
		var external = new CapturedExternalUnit(
			"<package:Defaults@1.0.0:0>",
			source ?? DefaultSource,
			CapturedExternalUnitKind.ExternalPackageApi,
			"Defaults",
			"1.0.0",
			CallableDefaults: defaults);
		return new FrozenUniverseCapture(
			schemaVersion,
			"C:\\\\test\\\\Fixture.cvlproj",
			"host",
			[],
			[],
			[external],
			[],
			[],
			"test-digest");
	}
}
