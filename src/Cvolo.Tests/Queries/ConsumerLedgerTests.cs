using System.Text.RegularExpressions;
using Cvolo.Analysis.MIR;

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
		Assert.Contains("CompilationService.Attach", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.Contains("CompilationSession.Create", Read(sourceRoot, "Cvolo.Packaging/PackCompilation.cs"));
		Assert.Contains("session.CreateBinder()", Read(sourceRoot, "Cvolo.Packaging/PackCompilation.cs"));
		Assert.Contains("CompilationService.Attach", Read(sourceRoot, "Cvolo.Packaging/PackCompilation.cs"));
		Assert.Contains("CompilationSession.CaptureWorkspaceRevision", Read(sourceRoot, "Cvolo.Compiler.Tooling/Internal/WorkspaceSemanticInputs.cs"));
		Assert.Contains("CompilationSession.CreateWorkspaceSnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs"));
		Assert.Contains("CompilationService.FromQuerySnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs"));
		Assert.Contains("CompilationService.Create", Read(sourceRoot, "Cvolo.Tests.Shared/CompilerHarness.cs"));
		Assert.Contains("session.Binder", Read(sourceRoot, "Cvolo.Tests.Shared/CompilerHarness.cs"));
		foreach (var adapter in new[]
		{
			"Cvolo/Drivers/CompilerDriver.cs",
			"Cvolo.Packaging/PackCompilation.cs",
			"Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs",
			"Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs",
			"Cvolo.Tests.Shared/CompilerHarness.cs"
		})
		{
			var text = Read(sourceRoot, adapter);
			Assert.DoesNotContain("new Binder(", text);
		}

		Assert.DoesNotContain("CompilationInputDomain.CreateSnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs"));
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
		Assert.DoesNotContain("EnterResolutionEnvironment", Read(sourceRoot, "Cvolo.Emitter.LLVM/CodeGenerator.cs"));
		Assert.DoesNotContain("EnterResolutionEnvironment", Read(sourceRoot, "Cvolo.Emitter.LLVM/Codegen/Emitters/DeclarationEmitter.cs"));
	}

	[Fact]
	public void ToolingSemanticQueriesUseSnapshotIsolationWithoutProcessWideMonitor()
	{
		var sourceRoot = FindSourceRoot();
		var toolingRoot = Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling", "Internal");
		var rawContextLocks = new List<string>();
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories))
		{
			var text = File.ReadAllText(file);
			if (RawContextMonitor.IsMatch(text) || text.Contains("ResolutionGate", StringComparison.Ordinal))
			{
				rawContextLocks.Add(Path.GetRelativePath(sourceRoot, file));
			}
		}

		Assert.Empty(rawContextLocks);
		var bindingContext = Read(sourceRoot, "Cvolo.Analysis/BindingContext.cs");
		Assert.DoesNotContain("ResolutionGate", bindingContext);
		Assert.DoesNotContain("lock (", bindingContext);
		Assert.Contains("Interlocked.CompareExchange", bindingContext);
		Assert.DoesNotContain("ConditionalWeakTable", Read(sourceRoot, "Cvolo.Analysis/Semantics/DeclarationIndex.cs"));
		Assert.Contains("CreateWorkspaceSnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs"));
	}

	[Fact]
	public void ProductionOrchestrationAndPackageAdaptersAreLedgered()
	{
		var required = new[]
		{
			"GetEffectiveCallArguments",
			"GetEffectiveConstructorArguments",
			"CompilerDriver.CompileOrchestration",
			"PackCompilation.CompileOrchestration",
			"CompilationSession.Create",
			"BinderAdapter",
			"ProjectSnapshot",
			"UsesSourceFallback",
			"LegacyPublicationMode",
			"ResolvedPackageSelection",
			"PackageTemplateSource",
			"PackCompilation.LegacyMetadataPublication",
			"ToolingInspectionConsumers",
			"SourceSyntaxRewriters",
			"ResolvedStructTypeName"
		};
		Assert.True(MirRetirementLedger.IsComplete());
		foreach (var helper in required)
		{
			var row = Assert.Single(MirRetirementLedger.Entries, entry => entry.Helper == helper);
			Assert.Equal(MirRetirementDisposition.AdapterTemporary, row.Disposition);
			Assert.NotEqual(MirRetirementMilestone.None, row.Milestone);
			Assert.True(row.ReplacementRequired);
			Assert.NotEmpty(row.Consumers);
			Assert.False(string.IsNullOrWhiteSpace(row.RemainingCallSites));
		}

		var sourceRoot = FindSourceRoot();
		Assert.Contains("GetEffectiveCallArguments", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.Contains("GetEffectiveConstructorArguments", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.DoesNotContain("MirLegacyInferenceOptIn", Read(sourceRoot, "Cvolo.Analysis/BindingContext.BodyAnalysis.cs"));
		Assert.DoesNotContain("RequireLegacySourceResolution", Read(sourceRoot, "Cvolo.Analysis/BindingContext.cs"));
		Assert.True(MirRetirementLedger.IsRetired("MirLegacyInferenceOptIn"));
		Assert.True(MirRetirementLedger.IsRetired("RequireLegacySourceResolution"));
		Assert.True(MirRetirementLedger.IsRetired("LegacySourceAstEmission"));
		Assert.Contains("CompilationSession.Create", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.Contains("CompilationSession.Create", Read(sourceRoot, "Cvolo.Packaging/PackCompilation.cs"));
		Assert.Contains("CompilationService.FromQuerySnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs"));
		Assert.Contains("CompilationSession.CreateWorkspaceSnapshot", Read(sourceRoot, "Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs"));
		Assert.Contains("UsesSourceFallback", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
		Assert.Contains("VerifiedPublicationMode", Read(sourceRoot, "Cvolo.Packaging/PackPipeline.cs"));
		Assert.Contains("PrintLowered", Read(sourceRoot, "Cvolo/Drivers/CompilerDriver.cs"));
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
