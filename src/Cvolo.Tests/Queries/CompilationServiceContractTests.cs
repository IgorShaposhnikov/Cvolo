using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;
using TestFileSystem = Cvolo.Tests.Shared.TestFileSystem;

namespace Cvolo.Tests.Queries;

/// <summary>
/// Locks the shared managed compilation service contract: one immutable
/// snapshot owns declarations, types, layout/ABI, bodies, MIR, analysis,
/// check, and verification for an exact input/target/policy revision.
/// </summary>
public sealed class CompilationServiceContractTests
{
	private const string Source = """
struct Pair {
    int A;
    int B;
}

int Compute(int value) {
    return value + 1;
}

int main() {
    var Pair pair = Pair { A: Compute(1), B: 2 };
    return pair.A;
}
""";

	[Fact]
	public void DeclarationsTypesBodiesAndMirQueriesShareOneSnapshot()
	{
		using var service = CreateService(Source, out var snapshot, out var main);
		Assert.NotNull(snapshot);
		Assert.Equal(service.Revision, snapshot.Revision);
		Assert.Equal(service.Target, snapshot.Target);

		var declarations = snapshot.GetDeclarations();
		Assert.Equal(SemanticFactStatus.Available, declarations.Status);
		Assert.Contains(declarations.Value!, callable => callable.Name == "main");
		Assert.Contains(declarations.Value!, callable => callable.Name.StartsWith("Compute", StringComparison.Ordinal));

		var types = snapshot.GetTypeFacts();
		Assert.Equal(SemanticFactStatus.Available, types.Status);
		var pair = Assert.Single(types.Value!, type => type.Name == "Pair");
		Assert.True(snapshot.GetLayout(pair).IsAvailable);
		Assert.True(snapshot.GetLayout(TypeSymbol.Int).IsAvailable);

		var compute = Assert.Single(declarations.Value!, callable => callable.Name.StartsWith("Compute", StringComparison.Ordinal));
		Assert.True(snapshot.GetAbiPlan(compute).IsAvailable);

		var bound = snapshot.GetBoundBody(main);
		Assert.Equal(SemanticFactStatus.Available, bound.Status);
		Assert.True(bound.Value!.HasBoundBody);

		var mir = snapshot.GetMir(main);
		Assert.Equal(SemanticFactStatus.Available, mir.Status);
		Assert.True(mir.Value!.BlockCount > 0);
		Assert.True(mir.Value.InstructionCount > 0);

		var analysis = snapshot.GetAnalysis(main);
		Assert.Equal(SemanticFactStatus.Available, analysis.Status);
		Assert.True(snapshot.Check().Succeeded);
		Assert.True(snapshot.VerifyExecutable().IsAvailable);
	}

	[Fact]
	public void RecoveryAndDependentResultsAreExplicitAndNonExecutable()
	{
		const string invalidSource = "int main() { return missingValue; }";
		var parser = new AntlrSyntaxParser();
		var target = CompilationTargetProfile.ResolveHost();
		using var service = CompilationService.Create(target,
			[new CompilationSourceInput("main.cvl", "main.cvl", invalidSource, SourceOrigin.Project)]);
		var file = new CompilationContext(invalidSource, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		service.RegisterSourceUnit(unit, file);
		var prepared = service.PrepareExecutableSources([unit], parser, false);
		service.BindAndValidateImports(prepared);
		Assert.True(service.Diagnostics.HasErrors);

		var snapshot = service.PublishSnapshot();
		Assert.Equal(SemanticFactStatus.Recoverable, snapshot.GetDeclarations().Status);
		Assert.False(snapshot.Check().Succeeded);
		Assert.Equal(SemanticFactStatus.Recoverable, snapshot.Check().Status);
		Assert.Equal(SemanticFactStatus.Unavailable, snapshot.VerifyExecutable().Status);
		var mainSymbol = snapshot.GetDeclarations().Value!.Single(symbol => symbol.Name == "main");
		var body = snapshot.GetBoundBody(mainSymbol);
		Assert.NotEqual(SemanticFactStatus.Available, body.Status);
		Assert.False(snapshot.GetMir(mainSymbol).IsAvailable);
		Assert.False(snapshot.GetVerifiedModule().IsAvailable);

		const string dependentSource = "T Identity<T>(T value) { return value; }";
		using var dependentService = CompilationService.Create(target,
			[new CompilationSourceInput("template.cvl", "template.cvl", dependentSource, SourceOrigin.Project)]);
		var dependentFile = new CompilationContext(dependentSource, "template.cvl");
		var dependentUnit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(dependentFile));
		dependentService.RegisterSourceUnit(dependentUnit, dependentFile);
		var dependentPrepared = dependentService.PrepareExecutableSources([dependentUnit], parser, false);
		dependentService.BindAndValidateImports(dependentPrepared);
		dependentService.PrepareEmission(dependentService.LowerExecutableSources(dependentPrepared));
		var dependentSnapshot = dependentService.PublishSnapshot();
		var dependentIdentity = Assert.Single(dependentPrepared.SelectMany(unit => unit.Members).OfType<FunctionDeclarationSyntax>(), declaration => declaration.Name == "Identity");
		Assert.Equal(SemanticFactStatus.Dependent, dependentSnapshot.GetBoundBody(dependentIdentity).Status);
		Assert.False(dependentSnapshot.GetMir(dependentIdentity).IsAvailable);
		Assert.False(dependentSnapshot.GetVerifiedModule().IsAvailable);
	}

	[Fact]
	public void ClientAdaptersNeverConstructBindersDirectly()
	{
		var root = FindSourceRoot();
		var adapters = new[]
		{
			"Cvolo/Drivers/CompilerDriver.cs",
			"Cvolo.Packaging/PackCompilation.cs",
			"Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs",
			"Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs",
			"Cvolo.Compiler.Tooling/Internal/WorkspaceSemanticInputs.cs",
			"Cvolo.Tests.Shared/CompilerHarness.cs"
		};
		foreach (var adapter in adapters)
		{
			var text = File.ReadAllText(Path.Combine(root, adapter.Replace('/', Path.DirectorySeparatorChar)));
			Assert.DoesNotContain("new Binder(", text);
			Assert.DoesNotContain("new Binder ()", text);
		}

		Assert.Contains("CompilationService.Attach", File.ReadAllText(Path.Combine(root, "Cvolo", "Drivers", "CompilerDriver.cs")));
		Assert.Contains("CompilationService.Attach", File.ReadAllText(Path.Combine(root, "Cvolo.Packaging", "PackCompilation.cs")));
		Assert.Contains("CompilationService.FromQuerySnapshot", File.ReadAllText(Path.Combine(root, "Cvolo.Compiler.Tooling", "Internal", "BinderAdapter.cs")));
		Assert.Contains("CompilationSession.CreateWorkspaceSnapshot", File.ReadAllText(Path.Combine(root, "Cvolo.Compiler.Tooling", "Workspace", "ProjectSnapshot.cs")));
	}

	[Fact]
	public void TargetAndPolicyRevisionIsExplicitAndMutableInputsRejected()
	{
		var target = CompilationTargetProfile.ResolveHost();
		var sources = new[] { new CompilationSourceInput("main.cvl", "main.cvl", "int main() { return 0; }", SourceOrigin.Project) };
		var defaultPolicy = new CompilationSessionPolicy(false, false, [], []);
		var changedPolicy = defaultPolicy with { StrictOption = true };

		using var first = CompilationService.Create(target, sources, policy: defaultPolicy);
		using var same = CompilationService.Create(target, sources, policy: defaultPolicy with { });
		using var changed = CompilationService.Create(target, sources, policy: changedPolicy);
		Assert.Equal(first.Revision, same.Revision);
		Assert.NotEqual(first.Revision, changed.Revision);
		Assert.Equal(target, first.Target);
		Assert.Equal(target.DataLayout, changed.Target.DataLayout);

		Assert.ThrowsAny<ArgumentException>(() =>
			CompilationService.Create(null!, sources));
		Assert.ThrowsAny<ArgumentNullException>(() =>
			CompilationService.Create(target, null!));
	}

	[Fact]
	public void CheckAndCompileUseSameResolvedTargetDataLayout()
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-service-target-");
		try
		{
			var path = Path.Combine(directory.FullName, "main.cvl");
			File.WriteAllText(path, "int main() { return 0; }");
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var check = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true);
			var compile = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: true, optLevel: "O0");
			Assert.Equal(0, check);
			Assert.Equal(0, compile);

			var target = CompilationTargetProfile.ResolveHost();
			Assert.Equal(CompilationTargetProfile.ResolvePointerBytes(CompilationTargetProfile.HostTriple()), target.PointerBytes);
			Assert.False(string.IsNullOrWhiteSpace(target.DataLayout));
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	[Fact]
	public void SessionReusesUnchangedBodyAndLayoutQueries()
	{
		var parser = new AntlrSyntaxParser();
		var target = CompilationTargetProfile.ResolveHost();
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[] { new CompilationSourceInput("main.cvl", "main.cvl", Source, SourceOrigin.Project) };
		using var first = CompilationService.Create(target, sources, policy: policy);
		var firstFile = new CompilationContext(Source, "main.cvl");
		var firstUnit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(firstFile));
		first.RegisterSourceUnit(firstUnit, firstFile);
		var firstPrepared = first.PrepareExecutableSources([firstUnit], parser, false);
		first.BindAndValidateImports(firstPrepared);
		Assert.False(first.Diagnostics.HasErrors);
		first.PrepareEmission(first.LowerExecutableSources(firstPrepared));
		var firstSnapshot = first.PublishSnapshot();

		using var second = CompilationService.Create(target, sources, policy: policy, previous: first.Session);
		var secondRevision = second.Revision;
		Assert.Equal(firstSnapshot.Revision, secondRevision);
		Assert.True(second.Session.Snapshot.GetFamilyStatistics("compilation.module-closure.read").Reuses > 0);
	}

	[Fact]
	public void SessionSnapshotDisposalDoesNotInvalidateCompletedImmutableResults()
	{
		var service = CreateService(Source, out var snapshot, out var main);
		var declarations = snapshot.GetDeclarations();
		var types = snapshot.GetTypeFacts();
		var pair = Assert.Single(types.Value!, type => type.Name == "Pair");
		var layout = snapshot.GetLayout(pair);
		var body = snapshot.GetBoundBody(main);
		var mir = snapshot.GetMir(main);
		var check = snapshot.Check();
		var verification = snapshot.VerifyExecutable();
		service.Dispose();

		Assert.Equal(SemanticFactStatus.Available, snapshot.GetDeclarations().Status);
		Assert.Equal(declarations.Value!.Count, snapshot.GetDeclarations().Value!.Count);
		Assert.Equal(SemanticFactStatus.Available, snapshot.GetTypeFacts().Status);
		Assert.True(snapshot.GetLayout(pair).IsAvailable);
		Assert.Equal(layout.Value, snapshot.GetLayout(pair).Value);
		Assert.Equal(SemanticFactStatus.Available, snapshot.GetBoundBody(main).Status);
		Assert.Equal(body.Value!.HasBoundBody, snapshot.GetBoundBody(main).Value!.HasBoundBody);
		Assert.Equal(SemanticFactStatus.Available, snapshot.GetMir(main).Status);
		Assert.Equal(mir.Value!.BlockCount, snapshot.GetMir(main).Value!.BlockCount);
		Assert.True(snapshot.Check().Succeeded);
		Assert.Equal(check.Status, snapshot.Check().Status);
		Assert.Equal(verification.Status, snapshot.VerifyExecutable().Status);
	}

	private static CompilationService CreateService(string source, out SemanticSnapshot snapshot, out Cvolo.Analysis.Symbols.FunctionSymbol main)
	{
		var parser = new AntlrSyntaxParser();
		var target = CompilationTargetProfile.ResolveHost();
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var service = CompilationService.Create(target,
			[new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project)], policy: policy);
		var file = new CompilationContext(source, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		service.RegisterSourceUnit(unit, file);
		var prepared = service.PrepareExecutableSources([unit], parser, false);
		service.BindAndValidateImports(prepared);
		Assert.False(service.Diagnostics.HasErrors, string.Join(Environment.NewLine, service.Diagnostics.Diagnostics));
		var executable = service.PrepareEmission(service.LowerExecutableSources(prepared));
		Assert.NotNull(executable);
		snapshot = service.PublishSnapshot();
		Assert.True(snapshot.Check().Succeeded);
		main = Assert.Single(snapshot.GetDeclarations().Value!, callable => callable.Name == "main");
		return service;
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
}
