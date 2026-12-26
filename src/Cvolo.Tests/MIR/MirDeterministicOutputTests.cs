using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Observability.Abstractions;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Deterministic managed output parity across shuffled demand, repeated
/// independent builds, cache/observer states, source/package inputs and
/// declaration-scoped inspection demand. All assertions read authoritative
/// shared HIR/MIR/CFG or package revision output; no second semantic route is
/// introduced.
/// </summary>
public sealed class MirDeterministicOutputTests : CompilerTestBase
{
	private const string BranchFixture = "DefiniteAssignment/ScalarMirBranch.cvl";
	private const string SourceText = """
		/// <summary>
		/// Feature: Deterministic inspection dumps retain selected defaults and
		/// branch/loop structure with stable normalized revisions.
		/// </summary>
		int Compute(int value, int step = 2)
		{
		    return value + step;
		}

		int main()
		{
		    if (Compute(1) > 0)
		    {
		        return Compute(2);
		    }

		    return 0;
		}
		""";

	[Fact]
	public void ShuffledDemandProducesIdenticalSemanticDump()
	{
		var first = DumpOrder(BranchFixture, ["Read", "Choose", "main"]);
		var second = DumpOrder(BranchFixture, ["main", "Read", "Choose"]);
		Assert.Equal(first.Count, second.Count);
		foreach (var (name, dump) in first)
		{
			Assert.Equal(dump, second[name]);
		}
	}

	[Fact]
	public void RepeatedBuildsProduceIdenticalDumpAndArtifactKeys()
	{
		using var first = BuildSourceService(SourceText, "Main.cvl");
		using var second = BuildSourceService(SourceText, "Main.cvl");
		var firstSnapshot = first.PublishInspectionSnapshot();
		var secondSnapshot = second.PublishInspectionSnapshot();
		Assert.Equal(firstSnapshot.Revision, secondSnapshot.Revision);
		foreach (var name in new[] { "Compute", "main" })
		{
			var firstDump = DumpFunction(firstSnapshot, first.Context, name);
			var secondDump = DumpFunction(secondSnapshot, second.Context, name);
			Assert.Equal(firstDump, secondDump);
			var graphRevision = Regex.Match(firstDump, @"graph-revision=([0-9a-f]{64})");
			Assert.True(graphRevision.Success, firstDump);
			Assert.Contains(graphRevision.Groups[1].Value, secondDump, StringComparison.Ordinal);
		}
	}

	[Fact]
	public void ColdWarmAndObserverStatesProduceIdenticalResults()
	{
		using var cold = BuildSourceService(SourceText, "Main.cvl", observer: new DisabledObserver());
		using var warm = BuildSourceService(SourceText, "Main.cvl", previous: cold.Session, observer: new EnabledObserver());
		using var failing = BuildSourceService(SourceText, "Main.cvl", observer: new ThrowingObserver());
		var coldSnapshot = cold.PublishInspectionSnapshot();
		var warmSnapshot = warm.PublishInspectionSnapshot();
		var failingSnapshot = failing.PublishInspectionSnapshot();
		Assert.Equal(coldSnapshot.Revision, warmSnapshot.Revision);
		Assert.Equal(coldSnapshot.Revision, failingSnapshot.Revision);
		foreach (var name in new[] { "Compute", "main" })
		{
			var expected = NormalizeSemanticDump(DumpFunction(coldSnapshot, cold.Context, name));
			Assert.Equal(expected, NormalizeSemanticDump(DumpFunction(warmSnapshot, warm.Context, name)));
			Assert.Equal(expected, NormalizeSemanticDump(DumpFunction(failingSnapshot, failing.Context, name)));
		}

		Assert.Equal(0, new QuerySnapshot(new QueryInputs(), observer: new DisabledObserver(), mode: QueryCacheMode.Cold).Statistics.Entries);
	}

	[Fact]
	public void SourceAndPackageInputsProduceParityDumps()
	{
		const string helper = "int Helper(int value, int step = 3)\n{\n    return value + step;\n}\n";
		const string main = "int main()\n{\n    return Helper(1);\n}\n";
		using var sourceService = BuildMultiSourceService([("Helper.cvl", helper), ("Main.cvl", main)]);
		var sourceSnapshot = sourceService.PublishInspectionSnapshot();
		var sourceHelper = Assert.Single(sourceService.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Helper");
		var expected = NormalizeSemanticDump(DumpDeclaration(sourceSnapshot, sourceHelper));

		var target = CompilationTargetProfile.ResolveHost();
		var package = new CompilationPackageInput("PackageTemplate", "DeterministicPackage", "1.0.0", "package-fingerprint",
			"Helper.cvl", helper, null)
		{
			IsTemplate = true,
			ImplementationRevision = "package-fingerprint"
		};
		using var packageService = CompilationService.Create(target,
			[new CompilationSourceInput("Main.cvl", "Main.cvl", main, SourceOrigin.Project)],
			[package], new CompilationSessionPolicy(false, false, [], []));
		var parser = new AntlrSyntaxParser();
		var packageContext = new CompilationContext(helper, "Helper.cvl");
		var packageUnit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(packageContext));
		var mainContext = new CompilationContext(main, "Main.cvl");
		var mainUnit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(mainContext));
		packageService.RegisterSourceUnit(mainUnit, mainContext);
		packageService.RegisterWorkspacePackages(
		[
			new WorkspacePackageBindingInput(packageUnit, false, "DeterministicPackage", "1.0.0", "package-fingerprint")
		], [mainUnit]);
		var units = packageService.PrepareExecutableSources([mainUnit, packageUnit], parser, false);
		packageService.BindAndValidateImports(units);
		var packageSnapshot = packageService.PublishInspectionSnapshot();
		var packageHelper = Assert.Single(packageService.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Helper");
		Assert.Equal(expected, NormalizeSemanticDump(DumpDeclaration(packageSnapshot, packageHelper)));
	}

	[Fact]
	public void DumpInspectionIssuesNoUnrelatedBodyDemand()
	{
		const string targetSource = "int Target(int value) { return value + 1; }\n";
		const string unrelatedSource = "int Unrelated(int value) { return value + 2; }\n";
		using var service = BuildMultiSourceService([("Target.cvl", targetSource), ("Unrelated.cvl", unrelatedSource)]);
		var snapshot = service.PublishInspectionSnapshot();
		var target = Assert.Single(service.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Target");
		var unrelated = Assert.Single(service.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Unrelated");
		Assert.Equal(0, snapshot.InspectionMirLoweringCount);

		var lowered = snapshot.GetInspectionMir(target);
		Assert.NotNull(lowered);
		Assert.Equal(1, snapshot.InspectionMirLoweringCount);
		Assert.NotNull(DumpDeclaration(snapshot, target));
		Assert.Equal(1, snapshot.InspectionMirLoweringCount);
		Assert.False(ReferenceEquals(target, unrelated));
	}

	[Fact]
	public void RecoveryDumpNeverClaimsVerifiedStatus()
	{
		const string source = "int Broken()\n{\n    return MissingRecoveryValue;\n}\n";
		using var service = BuildSourceService(source, "Recovery.cvl");
		var snapshot = service.PublishInspectionSnapshot();
		var declaration = Assert.Single(service.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Broken");
		var bound = snapshot.GetBoundBody(declaration);
		Assert.Equal(SemanticFactStatus.Recoverable, bound.Status);
		var hir = HirDump.Write(bound.Value?.Result);
		Assert.Contains("HIR unavailable kind=Recovery", hir, StringComparison.Ordinal);
		Assert.DoesNotContain("HIR body ", hir, StringComparison.Ordinal);
		var mir = snapshot.GetInspectionMir(declaration);
		Assert.NotNull(mir);
		var mirText = MirDump.Write(mir);
		var cfgText = MirControlFlowDump.Write(mir);
		Assert.Contains("MIR unavailable kind=UnavailableHir status=recovery concrete=false verified=false", mirText, StringComparison.Ordinal);
		Assert.Contains("CFG unavailable kind=UnavailableHir status=recovery concrete=false verified=false", cfgText, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", mirText, StringComparison.Ordinal);
		Assert.DoesNotContain("CFG body ", cfgText, StringComparison.Ordinal);
		Assert.DoesNotContain("state=Verified", mirText, StringComparison.Ordinal);
		Assert.DoesNotContain("verified=true", cfgText, StringComparison.Ordinal);
	}

	[Fact]
	public void CfgAndMirBlockEdgeOrderIsNormalized()
	{
		using var service = BuildSourceService(SourceText, "Main.cvl");
		var snapshot = service.PublishInspectionSnapshot();
		var declaration = Assert.Single(service.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var mir = snapshot.GetInspectionMir(declaration);
		Assert.NotNull(mir);
		var first = MirControlFlowDump.Write(mir, effects: snapshot.GetInspectionEffects(declaration));
		var second = MirControlFlowDump.Write(mir, effects: snapshot.GetInspectionEffects(declaration));
		Assert.Equal(first, second);
		var blockOrdinals = Regex.Matches(first, @"(?m)^\s+block B(\d+) ")
			.Select(match => int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
			.ToArray();
		Assert.NotEmpty(blockOrdinals);
		Assert.Equal(blockOrdinals.OrderBy(ordinal => ordinal), blockOrdinals);
		Assert.Contains("edge \"true\" target=B", first, StringComparison.Ordinal);
		Assert.Contains("edge \"false\" target=B", first, StringComparison.Ordinal);
		Assert.DoesNotContain("System.Object", first, StringComparison.Ordinal);
		Assert.DoesNotContain("RuntimeHelpers", first, StringComparison.Ordinal);
	}

	[Fact]
	public void PackageAbiOutputsStableAcrossDemandOrder()
	{
		const string wide = "x86_64-pc-linux-gnu";
		const string narrow = "i686-pc-linux-gnu";
		var fields = new[]
		{
			new PackageApiStructField("byte", "Kind", Visibility.Public),
			new PackageApiStructField("nint", "Word", Visibility.Public),
			new PackageApiStructField("byte", "Flags", Visibility.Public),
		};
		var identity = PackageApiMetadata.ComputeStructFingerprint("Data", null, fields, []);
		var widePlan = new StructLayoutPlan("Layout.Data", wide, 8, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 8, 8, 8),
			new StructLayoutField("Flags", "byte", 2, 2, 16, 1, 1),
		], 24, 8, 10,
		[
			new TypeLayoutPaddingInfo(1, 7, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(17, 7, TypeLayoutPaddingKind.Tail),
		]);
		var narrowPlan = new StructLayoutPlan("Layout.Data", narrow, 4, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 4, 4, 4),
			new StructLayoutField("Flags", "byte", 2, 2, 8, 1, 1),
		], 12, 4, 6,
		[
			new TypeLayoutPaddingInfo(1, 3, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(9, 3, TypeLayoutPaddingKind.Tail),
		]);
		var units = new[]
		{
			new PackageApiUnit
			{
				Namespace = "Layout",
				Structs = [new PackageApiStruct { Name = "Data", Fields = fields }]
			}
		};
		var wideLayout = PackageApiTargetLayout.FromProducer(units, new PackageApiTargetLayout
		{
			Target = wide,
			PointerBytes = 8,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision,
			StructLayouts = [PackageStructLayout.From("Layout.Data", identity, widePlan)],
			ProducerPlans = new Dictionary<string, StructLayoutPlan> { ["Layout.Data"] = widePlan }
		});
		var narrowLayout = PackageApiTargetLayout.FromProducer(units, new PackageApiTargetLayout
		{
			Target = narrow,
			PointerBytes = 4,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision,
			StructLayouts = [PackageStructLayout.From("Layout.Data", identity, narrowPlan)],
			ProducerPlans = new Dictionary<string, StructLayoutPlan> { ["Layout.Data"] = narrowPlan }
		});
		var first = new PackageApiMetadata { Units = units, TargetLayouts = [wideLayout, narrowLayout] };
		var second = new PackageApiMetadata { Units = units, TargetLayouts = [narrowLayout, wideLayout] };
		var wideFirst = Assert.Single(first.ResolveStructLayouts(wide, 8)).Value;
		var wideSecond = Assert.Single(second.ResolveStructLayouts(wide, 8)).Value;
		var narrowFirst = Assert.Single(first.ResolveStructLayouts(narrow, 4)).Value;
		var narrowSecond = Assert.Single(second.ResolveStructLayouts(narrow, 4)).Value;
		Assert.Equal(wideFirst.Size, wideSecond.Size);
		Assert.Equal(wideFirst.Fields.Select(field => field.Offset), wideSecond.Fields.Select(field => field.Offset));
		Assert.Equal(narrowFirst.Size, narrowSecond.Size);
		Assert.Equal(narrowFirst.Fields.Select(field => field.Offset), narrowSecond.Fields.Select(field => field.Offset));
		Assert.Equal(wideLayout.VerifiedTargetDigest, wideLayout.WithVerifiedDigests().VerifiedTargetDigest);
		Assert.Equal(narrowLayout.VerifiedAbiDigest, narrowLayout.WithVerifiedDigests().VerifiedAbiDigest);
	}

	private Dictionary<string, string> DumpOrder(string fixture, IReadOnlyList<string> names)
	{
		var (_, context) = AnalyzeProject(fixture);
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var name in names)
		{
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			result[name] = DumpDeclaration(context, declaration);
		}

		return result;
	}

	private static string DumpDeclaration(BindingContext context, SyntaxNode declaration)
	{
		var hir = context.GetHirBodyResult(declaration);
		var mir = Lower(hir);
		return HirDump.Write(hir) + "\n---MIR---\n" + MirDump.Write(mir) + "\n---CFG---\n" + MirControlFlowDump.Write(mir);
	}

	private static string NormalizeSemanticDump(string dump)
	{
		return Regex.Replace(dump, @"body#\d+", "body#", RegexOptions.CultureInvariant);
	}

	private static string DumpDeclaration(SemanticSnapshot snapshot, FunctionSymbol symbol)
	{
		return DumpDeclaration(snapshot, snapshot.FindDeclaration(symbol)!);
	}

	private static string DumpDeclaration(SemanticSnapshot snapshot, SyntaxNode declaration)
	{
		var bound = snapshot.GetBoundBody(declaration).Value?.Result;
		var mir = snapshot.GetInspectionMir(declaration) ?? new MirUnavailableBody(MirUnavailableKind.UnavailableHir, default!, "Missing HIR publication.");
		var effects = snapshot.GetInspectionEffects(declaration);
		return HirDump.Write(bound) + "\n---MIR---\n" + MirDump.Write(mir, effects: effects) + "\n---CFG---\n" + MirControlFlowDump.Write(mir, effects: effects);
	}

	private static string DumpFunction(SemanticSnapshot snapshot, BindingContext context, string name)
	{
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		return DumpDeclaration(snapshot, declaration);
	}

	private static MirLoweringResult Lower(HirBodyResult? hir)
	{
		return hir switch
		{
			HirConcreteBody concrete => MirLowerer.Lower(concrete),
			HirUnavailableBody unavailable => new MirUnavailableBody(MirUnavailableKind.UnavailableHir, unavailable.Origin, unavailable.Kind.ToString(), unavailable),
			_ => new MirUnavailableBody(MirUnavailableKind.UnavailableHir, default!, "Missing HIR publication.")
		};
	}

	private static CompilationService BuildSourceService(string source, string fileName, ICompilerObserver? observer = null,
		CompilationSession? previous = null)
	{
		var service = CompilationService.Create(CompilationTargetProfile.ResolveHost(),
			[new CompilationSourceInput(fileName, fileName, source, SourceOrigin.Project)],
			policy: new CompilationSessionPolicy(false, false, [], []), previous: previous, observer: observer);
		var parser = new AntlrSyntaxParser();
		var context = new CompilationContext(source, fileName);
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
		service.RegisterSourceUnit(unit, context);
		var prepared = service.PrepareExecutableSources([unit], parser, false);
		service.BindAndValidateImports(prepared);
		return service;
	}

	private static CompilationService BuildMultiSourceService(IReadOnlyList<(string FileName, string Source)> files)
	{
		var inputs = files.Select(file => new CompilationSourceInput(file.FileName, file.FileName, file.Source, SourceOrigin.Project)).ToArray();
		var service = CompilationService.Create(CompilationTargetProfile.ResolveHost(), inputs,
			policy: new CompilationSessionPolicy(false, false, [], []));
		var parser = new AntlrSyntaxParser();
		var units = new List<CompilationUnitSyntax>();
		foreach (var file in files)
		{
			var context = new CompilationContext(file.Source, file.FileName);
			var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
			service.RegisterSourceUnit(unit, context);
			units.Add(unit);
		}

		var prepared = service.PrepareExecutableSources(units, parser, false);
		service.BindAndValidateImports(prepared);
		return service;
	}

	private sealed class DisabledObserver : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail) => false;

		public IOperationScope BeginOperation(in OperationStart start) => throw new InvalidOperationException("disabled gate must not open an operation");

		public void Emit(in CompilerEvent value) => throw new InvalidOperationException("disabled gate must not emit");

		public void EmitLifecycle(in CompilerEvent value) => throw new InvalidOperationException("disabled gate must not emit lifecycle");
	}

	private sealed class EnabledObserver : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail) => true;

		public IOperationScope BeginOperation(in OperationStart start) => NoopCompilerObserver.Instance.BeginOperation(start);

		public void Emit(in CompilerEvent value)
		{
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}
	}

	private sealed class ThrowingObserver : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail) => true;

		public IOperationScope BeginOperation(in OperationStart start) => throw new InvalidOperationException("observer operation failed");

		public void Emit(in CompilerEvent value) => throw new InvalidOperationException("observer emit failed");

		public void EmitLifecycle(in CompilerEvent value) => throw new InvalidOperationException("observer lifecycle failed");
	}
}
