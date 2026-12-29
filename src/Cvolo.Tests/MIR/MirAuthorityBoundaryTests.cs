using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.MIR;

public sealed class MirAuthorityBoundaryTests
{
	/// <summary>
	/// A recovery or unavailable HIR body cannot acquire a successful body
	/// graph result, and the independent MIR producer must return unavailable
	/// instead of fabricating a graph.
	/// </summary>
	[Fact]
	public void BodyGraphBoundaryNeverPublishesSuccessForUnavailableMir()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Broken() { return missing; }\n", "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.True(binder.Diagnostics.HasErrors);

		var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Broken");
		var unavailableHir = Assert.IsType<HirUnavailableBody>(binder.Context.GetHirBodyResult(declaration));
		var unavailableMir = Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(unavailableHir));
		Assert.Equal(MirUnavailableKind.UnavailableHir, unavailableMir.Kind);

		var key = BodyGraphBoundary.GetBodyGraphKey(binder.Context, declaration);
		Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Bind, key, out var result));
		Assert.NotNull(result);
		Assert.NotEqual(BodyGraphStatus.Success, result!.Status);
	}

	/// <summary>
	/// A previously published stage is rejected once a graph revision input
	/// changes, and stale prepared reuse cannot remain authoritative.
	/// </summary>
	[Fact]
	public void BodyGraphBoundaryRejectsStaleGraphRevision()
	{
		var (binder, executable, _) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n");
		Assert.NotNull(executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Compute");
		var key = BodyGraphBoundary.GetBodyGraphKey(binder.Context, declaration);
		Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out var fresh));
		Assert.NotNull(fresh);
		Assert.Equal(BodyGraphStatus.Success, fresh!.Status);

		binder.Context.SemanticQueries.SetBindingInput(BodyEnvironmentInputs.GraphRevision, "stale-graph-revision");
		Assert.False(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out var stale));
		Assert.Null(stale);
	}

	/// <summary>
	/// Legacy source emission may produce its existing provisional LLVM module,
	/// but only the VerifiedModule admission gate can publish the verified MIR
	/// proof stage.
	/// </summary>
	[Fact]
	public void LegacyEmissionCannotAuthorizeMirProof()
	{
		using var generator = new CodeGenerator("legacy-authority-boundary", new TargetLayout());
		var (binder, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Compute");
		var key = BodyGraphBoundary.GetBodyGraphKey(binder.Context, declaration);

		Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Bind, key, out _));
		Assert.False(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out _));

		Assert.Null(typeof(CodeGenerator).GetMethod("Emit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public,
			null, [typeof(PreparedExecutableCompilation), typeof(CompilationContext)], null));
		Assert.False(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out _));

		Assert.NotNull(executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out var verified));
		Assert.NotNull(verified);
		Assert.Equal(BodyGraphStatus.Success, verified!.Status);
	}

	/// <summary>
	/// The syntax manifest keeps every syntax kind on the typed MIR lowering
	/// path while legacy resolved maps remain explicitly gated, rather than
	/// claiming source-lowering retirement.
	/// </summary>
	[Fact]
	public void HirSyntaxCoverageRetirementMatchesOwnedStage()
	{
		Assert.NotEmpty(HirSyntaxCoverageManifest.SyntaxKinds);
		Assert.All(HirSyntaxCoverageManifest.SyntaxKinds, row =>
		{
			Assert.False(string.IsNullOrWhiteSpace(row.MirLowering));
			Assert.False(string.IsNullOrWhiteSpace(row.VerifierRule));
		});
		Assert.NotEmpty(HirResolvedMapLedger.Entries);
		Assert.All(HirResolvedMapLedger.Entries, entry =>
		{
			Assert.Equal(HirResolvedMapDisposition.RetirementGate, entry.Disposition);
			Assert.False(string.IsNullOrWhiteSpace(entry.HirReplacement));
			Assert.False(string.IsNullOrWhiteSpace(entry.Owner));
		});
	}

	/// <summary>
	/// The production emitter API exposes only the verified capability and
	/// admits no source or prepared compilation overload.
	/// </summary>
	[Fact]
	public void ProductionEmitterExposesOnlyVerifiedCapability()
	{
		var emitMethods = typeof(CodeGenerator).GetMethods(System.Reflection.BindingFlags.Instance |
			System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
			.Where(method => method.Name == "Emit")
			.ToArray();
		Assert.Equal(2, emitMethods.Length);
		Assert.All(emitMethods, emit => Assert.Equal(typeof(VerifiedModule), emit.GetParameters()[0].ParameterType));
		var publicEmit = Assert.Single(emitMethods, emit => emit.IsPublic);
		Assert.Equal([typeof(VerifiedModule), typeof(CompilationContext), typeof(CancellationToken)],
			publicEmit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
		var runtimeEmit = Assert.Single(emitMethods, emit => !emit.IsPublic);
		Assert.Equal(
			[typeof(VerifiedModule), typeof(CompilationContext), typeof(RuntimePlanResolution), typeof(FinalRuntimeInputs), typeof(CancellationToken)],
			runtimeEmit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
		var interfaceEmit = Assert.Single(typeof(IEmitter).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public));
		Assert.Equal(typeof(VerifiedModule), interfaceEmit.GetParameters()[0].ParameterType);
		Assert.Empty(typeof(VerifiedModule).GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance));

		var emitterRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM");
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("EmitCore", source, StringComparison.Ordinal);
			Assert.DoesNotContain("RequireLegacySourceResolution", source, StringComparison.Ordinal);
			Assert.DoesNotContain("MirLegacyInferenceOptIn", source, StringComparison.Ordinal);
		}
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}

	private static (Binder Binder, PreparedExecutableCompilation Executable, CompilationContext File) Prepare(
		string source,
		CodeGenerator? generator = null)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		if (generator is not null)
		{
			var module = generator.Module;
			binder.Context.ConfigureTarget(TargetContext.Create(module.Target, TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		}

		var file = new CompilationContext(source, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		return (binder, executable, file);
	}
}
