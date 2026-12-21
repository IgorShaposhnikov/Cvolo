using System.Diagnostics;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using Cvolo.Drivers;
using Cvolo.Observability.Abstractions;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// End-to-end packaging acceptance evidence for producer archive replacement,
/// compilation session HIR/MIR/proof outputs, deterministic module closure, and
/// declaration-shape metadata persisted in real package archives.
/// </summary>
public sealed class PackageProducerSwapAcceptanceTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-package-swap-" + Guid.NewGuid().ToString("N"));

	public PackageProducerSwapAcceptanceTests()
	{
		Directory.CreateDirectory(_root);
	}

	/// <summary>
	/// Replacing the installed producer archive changes the effective default for
	/// an unchanged consumer source while the original archive keeps its metadata.
	/// </summary>
	[Fact]
	public void ReplacementProducerArchiveChangesDefaultForInstalledConsumer()
	{
		RequireClang();

		var producerDirectory = Path.Combine(_root, "producer");
		Directory.CreateDirectory(producerDirectory);
		File.WriteAllText(Path.Combine(producerDirectory, "DefaultApi.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>DefaultApi</AssemblyName>
    <PackageId>DefaultApi</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		var producerSourcePath = Path.Combine(producerDirectory, "DefaultApi.cvl");
		File.WriteAllText(producerSourcePath, """
namespace DefaultApi;

public int Add(int first, int second = 5)
{
    return first + second;
}
""");
		var signingKey = Path.Combine(_root, "default-parameters.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(64, 32).Select(value => (byte)value).ToArray());
		var firstArchive = Path.Combine(_root, "DefaultApi.first.cvlib");
		Pack(producerDirectory, signingKey, firstArchive);
		AssertArchiveDefault(firstArchive, "5");
		RunInstalledConsumer(firstArchive, "first", 6);

		var originalSource = File.ReadAllText(producerSourcePath);
		var replacementSource = originalSource.Replace("second = 5", "second = 7", StringComparison.Ordinal);
		Assert.NotEqual(originalSource, replacementSource);
		File.WriteAllText(producerSourcePath, replacementSource);
		var secondArchive = Path.Combine(_root, "DefaultApi.second.cvlib");
		Pack(producerDirectory, signingKey, secondArchive);
		AssertArchiveDefault(firstArchive, "5");
		AssertArchiveDefault(secondArchive, "7");
		RunInstalledConsumer(secondArchive, "second", 8);
	}

	/// <summary>
	/// A real compilation session changes published HIR, MIR, and proof inventories
	/// for an unedited caller after a callee default change, and reports computed
	/// events while unchanged revisions reuse all stages.
	/// </summary>
	[Fact]
	public void CompilationSessionDefaultChangeUpdatesHirMirAndProofDigests()
	{
		const string source = "int Read(int value = 5) { return value; }\nint main() { return Read(); }\n";
		var observer = new SemanticQueryEventObserver();
		using var firstSession = CreateSession(source, null, observer);
		var first = CompileSession(firstSession, source, ["Read", "main"]);
		AssertAllSuccessful(first);
		var initialMain = first[("main", BodyGraphStage.Bind)];
		Assert.False(string.IsNullOrEmpty(initialMain.Inventory.HirDigest));
		Assert.False(string.IsNullOrEmpty(initialMain.Inventory.MirDigest));
		Assert.False(string.IsNullOrEmpty(initialMain.Inventory.ProofDigest));
		var computedBefore = observer.Count(BodyGraphBoundary.Bind.Name, "computed");
		var reuseBefore = observer.Count(BodyGraphBoundary.Bind.Name, "reuse");

		using var unchangedSession = CreateSession(source, firstSession, observer);
		var unchanged = CompileSession(unchangedSession, source, ["Read", "main"]);
		AssertAllSuccessful(unchanged);
		foreach (var pair in first)
		{
			Assert.Equal(pair.Value.Revision, unchanged[pair.Key].Revision);
			Assert.Equal(pair.Value.Inventory, unchanged[pair.Key].Inventory);
		}

		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > reuseBefore);
		Assert.True(unchangedSession.Snapshot.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Reuses > 0);

		const string editedSource = "int Read(int value = 7) { return value; }\nint main() { return Read(); }\n";
		using var changedSession = CreateSession(editedSource, unchangedSession, observer);
		var changed = CompileSession(changedSession, editedSource, ["Read", "main"]);
		AssertAllSuccessful(changed);
		var changedMain = changed[("main", BodyGraphStage.Bind)];
		Assert.NotEqual(initialMain.Revision.Graph, changedMain.Revision.Graph);
		Assert.NotEqual(initialMain.Inventory.DefaultMetadataDigest, changedMain.Inventory.DefaultMetadataDigest);
		var initialLower = first[("main", BodyGraphStage.Lower)];
		var changedLower = changed[("main", BodyGraphStage.Lower)];
		Assert.NotEqual("none", initialLower.Inventory.MirDigest);
		Assert.NotEqual(initialLower.Inventory.MirDigest, changedLower.Inventory.MirDigest);
		foreach (var stage in new[] { BodyGraphStage.Bind, BodyGraphStage.Lower, BodyGraphStage.Analyze, BodyGraphStage.Verify })
		{
			Assert.NotEqual(first[("main", stage)].Inventory.DefaultMetadataDigest, changed[("main", stage)].Inventory.DefaultMetadataDigest);
			Assert.NotEqual(first[("main", stage)].Inventory.HirDigest, changed[("main", stage)].Inventory.HirDigest);
			if (stage != BodyGraphStage.Bind)
			{
				Assert.NotEqual(first[("main", stage)].Inventory.MirDigest, changed[("main", stage)].Inventory.MirDigest);
			}
		}

		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > computedBefore);
		Assert.True(changedSession.Snapshot.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
	}

	/// <summary>
	/// A real compilation session reflects a declaration shape edit in dependent
	/// body graph revisions and published HIR/MIR inventories with computation events.
	/// </summary>
	[Fact]
	public void CompilationSessionDeclarationShapeChangeUpdatesPublishedOutputs()
	{
		const string source = "public struct Header { public int Length; }\nint Read(Header header) { return header.Length; }\nint main() { return 0; }\n";
		var observer = new SemanticQueryEventObserver();
		using var firstSession = CreateSession(source, null, observer);
		var first = CompileSession(firstSession, source, ["Read", "main"]);
		AssertAllSuccessful(first);
		var firstRead = first[("Read", BodyGraphStage.Bind)];
		Assert.False(string.IsNullOrEmpty(firstRead.Inventory.HirDigest));
		Assert.False(string.IsNullOrEmpty(firstRead.Inventory.MirDigest));
		var computedBefore = observer.Count(BodyGraphBoundary.Bind.Name, "computed");

		const string editedSource = "public struct Header { public int Length; public int Width; }\nint Read(Header header) { return header.Length; }\nint main() { return 0; }\n";
		using var changedSession = CreateSession(editedSource, firstSession, observer);
		var changed = CompileSession(changedSession, editedSource, ["Read", "main"]);
		AssertAllSuccessful(changed);
		var changedRead = changed[("Read", BodyGraphStage.Bind)];
		Assert.NotEqual(firstRead.Revision.Graph, changedRead.Revision.Graph);
		Assert.NotEqual(firstRead.Inventory.HirDigest, changedRead.Inventory.HirDigest);
		var firstReadLower = first[("Read", BodyGraphStage.Lower)];
		var changedReadLower = changed[("Read", BodyGraphStage.Lower)];
		Assert.NotEqual("none", firstReadLower.Inventory.MirDigest);
		Assert.NotEqual(firstReadLower.Inventory.MirDigest, changedReadLower.Inventory.MirDigest);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > computedBefore);
		Assert.True(changedSession.Snapshot.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
	}

	/// <summary>
	/// Real producer archives persist declaration shape and target layout metadata;
	/// adding a field changes both API fields and resolved layout while the old
	/// archive keeps its prior contract.
	/// </summary>
	[Fact]
	public void RealArchiveMetadataTracksDeclarationShapeAndLayoutParity()
	{
		var producerDirectory = Path.Combine(_root, "shape-producer");
		Directory.CreateDirectory(producerDirectory);
		File.WriteAllText(Path.Combine(producerDirectory, "ShapeApi.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>ShapeApi</AssemblyName>
    <PackageId>ShapeApi</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		var sourcePath = Path.Combine(producerDirectory, "ShapeApi.cvl");
		File.WriteAllText(sourcePath, """
namespace ShapeApi;

public struct Header
{
    public int Length;
}

public int Read(Header header)
{
    return header.Length;
}
""");
		var signingKey = Path.Combine(_root, "shape.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(64, 32).Select(value => (byte)value).ToArray());
		var firstArchive = Path.Combine(_root, "ShapeApi.first.cvlib");
		Pack(producerDirectory, signingKey, firstArchive);
		var target = TargetTriple.HostTriple();
		using (var archive = CvlArchiveReader.Read(firstArchive))
		{
			var api = PackageApiMetadata.Read(archive);
			var unit = Assert.Single(api.Units);
			var header = Assert.Single(unit.Structs, candidate => candidate.Name == "Header");
			Assert.Single(header.Fields);
			var layout = Assert.Single(api.ResolveStructLayouts(target, IntPtr.Size)).Value;
			Assert.Equal(4, layout.Size);
			Assert.Equal(0, Assert.Single(layout.Fields).Offset);
		}

		File.WriteAllText(sourcePath, """
namespace ShapeApi;

public struct Header
{
    public int Length;
    public int Width;
}

public int Read(Header header)
{
    return header.Length;
}
""");
		var secondArchive = Path.Combine(_root, "ShapeApi.second.cvlib");
		Pack(producerDirectory, signingKey, secondArchive);
		using (var archive = CvlArchiveReader.Read(secondArchive))
		{
			var api = PackageApiMetadata.Read(archive);
			var unit = Assert.Single(api.Units);
			var header = Assert.Single(unit.Structs, candidate => candidate.Name == "Header");
			Assert.Equal(2, header.Fields.Count);
			var layout = Assert.Single(api.ResolveStructLayouts(target, IntPtr.Size)).Value;
			Assert.Equal(8, layout.Size);
			Assert.Equal(new long[] { 0, 4 }, layout.Fields.OrderBy(field => field.DeclarationIndex).Select(field => field.Offset));
		}

		using (var archive = CvlArchiveReader.Read(firstArchive))
		{
			var original = PackageApiMetadata.Read(archive);
			var header = Assert.Single(Assert.Single(original.Units).Structs, candidate => candidate.Name == "Header");
			Assert.Single(header.Fields);
			Assert.Equal(4, Assert.Single(original.ResolveStructLayouts(target, IntPtr.Size)).Value.Size);
		}
	}

	/// <summary>
	/// Module closure and published stage inventories are deterministic when the
	/// closure and body stages are demanded in reversed order.
	/// </summary>
	[Fact]
	public void SessionOutputsStayDeterministicAcrossDemandOrder()
	{
		const string main = "int main() { return Helper(); }\n";
		const string library = "int Helper() { return 4; }\n";
		const string source = main + library;
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project),
		};
		using var forwardSession = CompilationSession.Create(target, sources, [], policy);
		using var reverseSession = CompilationSession.Create(target, sources, [], policy);
		var forwardClosure = CompilationSession.ReadModuleClosure(forwardSession.Snapshot);
		Assert.Equal(forwardClosure, CompilationSession.ReadModuleClosure(forwardSession.Snapshot));

		var reverse = CompileSession(reverseSession, source, ["Helper", "main"]);
		var reverseClosure = CompilationSession.ReadModuleClosure(reverseSession.Snapshot);
		var forward = CompileSession(forwardSession, source, ["main", "Helper"]);
		Assert.Equal(forwardClosure, reverseClosure);
		Assert.Equal(forwardClosure, CompilationSession.ReadModuleClosure(forwardSession.Snapshot));
		foreach (var key in forward.Keys)
		{
			Assert.Equal(forward[key].Revision, reverse[key].Revision);
			Assert.Equal(forward[key].Inventory, reverse[key].Inventory);
		}

		Assert.True(forwardSession.Snapshot.GetFamilyStatistics("compilation.module-closure.read").Computations > 0);
		Assert.True(reverseSession.Snapshot.GetFamilyStatistics("compilation.module-closure.read").Computations > 0);
	}

	/// <summary>
	/// Creates a compilation session for a single source revision and optional observer.
	/// </summary>
	private static CompilationSession CreateSession(
		string source,
		CompilationSession? previous,
		SemanticQueryEventObserver? observer = null)
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project),
		};
		return CompilationSession.Create(target, sources, [], policy, previous: previous, observer: observer);
	}

	/// <summary>
	/// Parses and compiles source text inside an existing assembly session and
	/// reads the bind, lower, analyze, and verify results for each named function.
	/// </summary>
	private static Dictionary<(string Name, BodyGraphStage Stage), BodyGraphResult> CompileSession(
		CompilationSession session,
		string text,
		IReadOnlyList<string> names)
	{
		var file = new CompilationContext(text, "main.cvl");
		var parser = new AntlrSyntaxParser();
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		var binder = session.CreateBinder();
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		var verified = executable.GetVerifiedModule();
		Assert.NotNull(verified);
		var results = new Dictionary<(string Name, BodyGraphStage Stage), BodyGraphResult>();
		foreach (var name in names)
		{
			var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, function => string.Equals(function.Name, name, StringComparison.Ordinal));
			var key = BodyGraphBoundary.GetBodyGraphKey(binder.Context, declaration);
			foreach (var stage in new[] { BodyGraphStage.Bind, BodyGraphStage.Lower, BodyGraphStage.Analyze, BodyGraphStage.Verify })
			{
				Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, stage, key, out var result));
				Assert.NotNull(result);
				results[(name, stage)] = result!;
			}
		}

		return results;
	}

	/// <summary>
	/// Packs a producer project into a real signed archive at the requested path.
	/// </summary>
	private static void Pack(string producerDirectory, string signingKey, string outputPath)
	{
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = outputPath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});
	}

	/// <summary>
	/// Reads archive metadata and asserts the serialized default for Add's second parameter.
	/// </summary>
	private static void AssertArchiveDefault(string archivePath, string expected)
	{
		using var archive = CvlArchiveReader.Read(archivePath);
		var api = PackageApiMetadata.Read(archive);
		var unit = Assert.Single(api.Units);
		var function = Assert.Single(unit.Functions, candidate => candidate.Name == "Add");
		var parameter = Assert.Single(function.Parameters, candidate => candidate.Name == "second");
		Assert.NotNull(parameter.Default);
		Assert.Equal(expected, parameter.Default!.Value);
	}

	/// <summary>
	/// Installs one archive into a dedicated cache, compiles a consumer that checks
	/// Add(1) against the expected sum, and runs the produced executable.
	/// </summary>
	private static void RunInstalledConsumer(string packagePath, string suffix, int expectedSum)
	{
		var root = Path.Combine(Path.GetDirectoryName(packagePath)!, "consumer-" + suffix);
		Directory.CreateDirectory(root);
		var cache = new PackageCache(Path.Combine(root, "cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);
		var projectDirectory = Path.Combine(root, "project");
		Directory.CreateDirectory(projectDirectory);
		var projectPath = Path.Combine(projectDirectory, "Consumer.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Consumer</AssemblyName>
    <PackageId>Consumer</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="DefaultApi" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(projectDirectory, "Main.cvl"), $"using DefaultApi;\nint main() {{ return Add(1) == {expectedSum} ? 0 : 1; }}\n");
		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["DefaultApi"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(projectDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, output) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, output);
		var executable = Path.Combine(projectDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "Consumer.exe" : "Consumer");
		Assert.True(File.Exists(executable), $"Expected compiler output '{executable}'.");
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}

	/// <summary>
	/// Invokes the compiler driver while capturing its console output.
	/// </summary>
	private static (int ExitCode, string Output) CompileWithCapturedOutput(ICompilerDriver driver, string projectPath)
	{
		var originalOut = Console.Out;
		var originalError = Console.Error;
		using var output = new StringWriter();
		using var error = new StringWriter();
		try
		{
			Console.SetOut(output);
			Console.SetError(error);
			var exitCode = driver.Compile(projectPath, llvmOnly: false, isShared: false, emitIr: false, optLevel: "O0", verbose: false);
			return (exitCode, output.ToString() + error.ToString());
		}
		finally
		{
			Console.SetOut(originalOut);
			Console.SetError(originalError);
		}
	}

	/// <summary>
	/// Asserts every collected body graph result across all requested stages succeeded.
	/// </summary>
	private static void AssertAllSuccessful(IReadOnlyDictionary<(string Name, BodyGraphStage Stage), BodyGraphResult> results)
	{
		Assert.Equal(8, results.Count);
		Assert.All(results.Values, result => Assert.Equal(BodyGraphStatus.Success, result.Status));
	}

	/// <summary>
	/// Skips the packaging execution test when the native clang toolchain is absent.
	/// </summary>
	private static void RequireClang()
	{
		if (NativeToolchain.FindClang() is null)
		{
			Assert.Skip("clang not available; package producer swap requires clang/LLVM.");
		}
	}

	public void Dispose()
	{
		GC.SuppressFinalize(this);
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	/// <summary>
	/// Captures completed semantic query events by family and outcome.
	/// </summary>
	private sealed class SemanticQueryEventObserver : ICompilerObserver
	{
		private readonly List<(string Family, string Outcome)> _completed = [];

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Event != "semantic.query.completed")
			{
				return;
			}

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
			{
				return;
			}

			lock (_completed)
			{
				_completed.Add((family, value.Outcome ?? string.Empty));
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}

		public int Count(string family, string outcome)
		{
			lock (_completed)
			{
				return _completed.Count(item => item.Family == family && item.Outcome == outcome);
			}
		}
	}
}
