using System.Text.RegularExpressions;

namespace Cvolo.Tests.Queries;

/// <summary>
/// Locks the managed consumer ledger to the shared semantic session/input domain and verifies
/// that audited synchronization and emitter boundaries do not regress to ambient or process-wide
/// state.
/// </summary>
public sealed partial class ConsumerLedgerTests
{
	[Fact]
	public void ManagedConsumersRouteThroughSharedSessionAndInputDomain()
	{
		var sourceRoot = FindSourceRoot();
		Assert.Contains("CompilationSession.Create", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.Contains("session.CreateBinder()", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.Contains("CompilationSession.Create", Read(sourceRoot, "Cvolo.Packaging/PackCompilation.cs"));
		Assert.Contains("session.CreateBinder()", Read(sourceRoot, "Cvolo.Packaging/PackCompilation.cs"));
		Assert.Contains("CompilationInputDomain.Capture", Read(sourceRoot, "Cvolo.Compiler.Tooling/Internal/WorkspaceSemanticInputs.cs"));
		Assert.Contains("CompilationInputDomain.CreateSnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs"));
		Assert.Contains("new Binder(snapshot.SemanticQueries)", Read(sourceRoot, "Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs"));
		Assert.Contains("CompilationSession.Create", Read(sourceRoot, "Cvolo.Tests.Shared/CompilerHarness.cs"));
		Assert.Contains("session.CreateBinder()", Read(sourceRoot, "Cvolo.Tests.Shared/CompilerHarness.cs"));
	}

	[Fact]
	public void EmitterNeverMutatesAmbientBinderLexicalState()
	{
		var sourceRoot = FindSourceRoot();
		var emitterRoot = Path.Combine(sourceRoot, "Cvolo.Emitter.LLVM");
		var offenders = new List<string>();
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories))
		{
			var text = File.ReadAllText(file);
			if (AmbientBinderMutation.IsMatch(text))
			{
				offenders.Add(Path.GetRelativePath(sourceRoot, file));
			}
		}

		Assert.Empty(offenders);
		Assert.Contains("EnterResolutionEnvironment(definition.Unit)", Read(sourceRoot, "Cvolo.Emitter.LLVM/CodeGenerator.cs"));
		Assert.Contains("EnterResolutionEnvironment(signature.Unit)", Read(sourceRoot, "Cvolo.Emitter.LLVM/Codegen/Emitters/DeclarationEmitter.cs"));
	}

	[Fact]
	public void ToolingUsesPerContextResolutionGateAndRetiresStaticDeclarationIndexCache()
	{
		var sourceRoot = FindSourceRoot();
		var toolingRoot = Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling", "Internal");
		var rawContextLocks = new List<string>();
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories))
		{
			var text = File.ReadAllText(file);
			if (RawContextMonitor.IsMatch(text))
			{
				rawContextLocks.Add(Path.GetRelativePath(sourceRoot, file));
			}
		}

		Assert.Empty(rawContextLocks);
		Assert.Contains("ResolutionGate", Read(sourceRoot, "Cvolo.Analysis/BindingContext.cs"));
		Assert.DoesNotContain("ConditionalWeakTable", Read(sourceRoot, "Cvolo.Analysis/Semantics/DeclarationIndex.cs"));
	}

	private static string FindSourceRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
		{
			directory = directory.Parent;
		}

		Assert.NotNull(directory);
		return Path.Combine(directory!.FullName, "src");
	}

	private static string Read(string sourceRoot, string relativePath)
	{
		var path = Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
		Assert.True(File.Exists(path), $"Expected production source '{relativePath}'.");
		return File.ReadAllText(path);
	}

	[GeneratedRegex(@"\b(?:CurrentUnit|CurrentNamespace)\s*=(?![=>])")]
	private static partial Regex AmbientBinderMutation { get; }

	[GeneratedRegex(@"lock\s*\((?:context|_binderContext)\)")]
	private static partial Regex RawContextMonitor { get; }
}
