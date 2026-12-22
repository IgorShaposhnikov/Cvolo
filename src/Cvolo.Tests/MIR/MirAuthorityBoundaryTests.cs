using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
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
		Assert.NotNull(executable.GetVerifiedModule());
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

		var legacyIr = generator.Emit(executable, file);
		Assert.False(string.IsNullOrWhiteSpace(legacyIr));
		Assert.False(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out _));

		Assert.NotNull(executable.GetVerifiedModule());
		Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, BodyGraphStage.Verify, key, out var verified));
		Assert.NotNull(verified);
		Assert.Equal(BodyGraphStatus.Success, verified!.Status);
	}

	/// <summary>
	/// The syntax manifest keeps every syntax kind on the typed MIR lowering
	/// path while legacy resolved maps remain explicitly gated, rather than
	/// claiming source-lowering retirement during INC 11.6.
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
