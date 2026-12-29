using System.Text.Json;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.Packaging;

public sealed class CompilationSessionReuseTests
{
	/// <summary>
	/// The packaging compilation session consumes the production module-closure query.
	/// An unchanged source revision returns the same result through reuse and emits the
	/// runtime reuse event, while a changed source recomputes and emits a computed event.
	/// </summary>
	[Fact]
	public void CompilationSessionReusesModuleClosureResultAndEmitsObservabilityEvents()
	{
		const string family = "compilation.module-closure.read";
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", "int main() { return 0; }", SourceOrigin.Project),
		};
		var observer = new SemanticQueryEventObserver();
		using var first = CompilationSession.Create(target, sources, [], policy, observer: observer);
		var originalClosure = CompilationSession.ReadModuleClosure(first.Snapshot);
		Assert.Contains("\"Version\":2", originalClosure, StringComparison.Ordinal);
		Assert.Equal(1, first.Snapshot.GetFamilyStatistics(family).Computations);
		var computedEvents = observer.Count(family, "computed");

		using var unchanged = CompilationSession.Create(target, sources, [], policy, previous: first, observer: observer);
		var reusedClosure = CompilationSession.ReadModuleClosure(unchanged.Snapshot);
		Assert.Equal(originalClosure, reusedClosure);
		Assert.Equal(1, unchanged.Snapshot.GetFamilyStatistics(family).Reuses);
		Assert.Equal(0, unchanged.Snapshot.GetFamilyStatistics(family).Computations);
		Assert.True(observer.Count(family, "reuse") > 0);

		var changedSources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", "int main() { return 1; }", SourceOrigin.Project),
		};
		using var changed = CompilationSession.Create(target, changedSources, [], policy, previous: unchanged, observer: observer);
		var changedClosure = CompilationSession.ReadModuleClosure(changed.Snapshot);
		Assert.NotEqual(originalClosure, changedClosure);
		Assert.Equal(0, changed.Snapshot.GetFamilyStatistics(family).Reuses);
		Assert.Equal(1, changed.Snapshot.GetFamilyStatistics(family).Computations);
		Assert.True(observer.Count(family, "computed") > computedEvents);
		GC.KeepAlive(first);
		GC.KeepAlive(unchanged);
	}

	[Fact]
	public void CompilationSessionBinderPublishesCompleteBodyGraphAcrossStages()
	{
		const string source = "int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n";
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var observer = new SemanticQueryEventObserver();
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project),
		};

		List<BodyGraphResult> Compile(CompilationSession session, string text)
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
			var results = new List<BodyGraphResult>();
			foreach (var name in new[] { "Compute", "main" })
			{
				var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, function => string.Equals(function.Name, name, StringComparison.Ordinal));
				var key = BodyGraphBoundary.GetBodyGraphKey(binder.Context, declaration);
				foreach (var stage in new[] { BodyGraphStage.Bind, BodyGraphStage.Lower, BodyGraphStage.Analyze, BodyGraphStage.Verify })
				{
					Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, stage, key, out var result));
					Assert.NotNull(result);
					Assert.Equal(BodyGraphStatus.Success, result!.Status);
					results.Add(result);
				}
			}

			var computedAfterPublication = observer.Count(BodyGraphBoundary.Bind.Name, "computed");
			var computedByStage = new[] { BodyGraphBoundary.Bind, BodyGraphBoundary.Lower, BodyGraphBoundary.Analyze, BodyGraphBoundary.Verify }
				.ToDictionary(definition => definition.Name, definition => observer.Count(definition.Name, "computed"));
			Assert.All(results, result =>
			{
				Assert.Equal(BodyGraphStatus.Success, result.Status);
				Assert.False(string.IsNullOrEmpty(result.Revision.Graph));
				Assert.False(string.IsNullOrEmpty(result.Revision.Policy));
			});
			Assert.All(results.Where(result => result.Stage == BodyGraphStage.Analyze), result =>
				Assert.False(string.IsNullOrEmpty(result.Inventory.MirDigest)));
			foreach (var name in new[] { "Compute", "main" })
			{
				var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, function => string.Equals(function.Name, name, StringComparison.Ordinal));
				var key = BodyGraphBoundary.GetBodyGraphKey(binder.Context, declaration);
				foreach (var stage in new[] { BodyGraphStage.Bind, BodyGraphStage.Lower, BodyGraphStage.Analyze, BodyGraphStage.Verify })
				{
					Assert.True(BodyGraphBoundary.TryGetPublishedResult(binder.Context, stage, key, out var result));
					Assert.Equal(BodyGraphStatus.Success, result!.Status);
				}
			}

			Assert.Equal(computedAfterPublication, observer.Count(BodyGraphBoundary.Bind.Name, "computed"));
			foreach (var pair in computedByStage)
			{
				Assert.Equal(pair.Value, observer.Count(pair.Key, "computed"));
			}

			return results;
		}

		using var first = CompilationSession.Create(target, sources, [], policy, observer: observer);
		var firstResults = Compile(first, source);
		Assert.Equal(8, firstResults.Count);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > 0);
		var firstReuseEvents = observer.Count(BodyGraphBoundary.Bind.Name, "reuse");

		using var unchanged = CompilationSession.Create(target, sources, [], policy, previous: first, observer: observer);
		var unchangedResults = Compile(unchanged, source);
		Assert.All(unchangedResults.Zip(firstResults), pair =>
		{
			Assert.Equal(pair.Second.Revision, pair.First.Revision);
			Assert.Equal(pair.Second.Inventory, pair.First.Inventory);
		});
		Assert.True(unchanged.Snapshot.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Reuses > 0);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > firstReuseEvents);

		var changedSource = source.Replace("Compute(1)", "Compute(2)", StringComparison.Ordinal);
		var changedSources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", changedSource, SourceOrigin.Project),
		};
		using var changed = CompilationSession.Create(target, changedSources, [], policy, previous: unchanged, observer: observer);
		var changedResults = Compile(changed, changedSource);
		Assert.NotEqual(unchangedResults[4].Revision.Graph, changedResults[4].Revision.Graph);
		Assert.Equal(unchangedResults[0].Revision, changedResults[0].Revision);
		Assert.True(changed.Snapshot.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
		GC.KeepAlive(first);
		GC.KeepAlive(unchanged);
	}

	/// <summary>
	/// A package consumer recomputes body graph revisions from the exact
	/// package metadata input digest rather than reusing producer graph state.
	/// Changing only the package implementation revision changes the package,
	/// graph, effect, and ABI revision stamps while identical input can reuse.
	/// </summary>
	[Fact]
	public void PackageConsumerRecomputesBodyGraphWithExactDigests()
	{
		const string source = "int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n";
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var observer = new SemanticQueryEventObserver();
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project),
		};
		var firstPackage = PackageInput("implementation-a");
		var changedPackage = PackageInput("implementation-b");

		Dictionary<(string Name, BodyGraphStage Stage), BodyGraphResult> Compile(CompilationSession session)
		{
			var file = new CompilationContext(source, "main.cvl");
			var parser = new AntlrSyntaxParser();
			var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
			var binder = session.CreateBinder();
			binder.Context.FileContexts.Add(unit, file);
			var prepared = binder.PrepareExecutableSources([unit], parser, false);
			binder.BindAndValidateImports(prepared);
			Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
			var lowered = binder.LowerExecutableSources(prepared);
			var executable = binder.PrepareEmission(lowered);
			Assert.NotNull(executable.GetVerifiedModule());
			var results = new Dictionary<(string Name, BodyGraphStage Stage), BodyGraphResult>();
			foreach (var name in new[] { "Compute", "main" })
			{
				var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys,
					function => string.Equals(function.Name, name, StringComparison.Ordinal));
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

		static string ExpectedPackageDigest(CompilationPackageInput package)
		{
			var entry = JsonSerializer.Serialize(new
			{
				package.Kind,
				package.PackageId,
				package.Version,
				package.ArtifactFingerprint,
				package.Contracts,
				package.IsTemplate,
				package.Api,
				package.TemplateClosure,
				package.ImplementationRevision,
			});
			return CompilationInputDomain.ContentDigest(JsonSerializer.Serialize(new[] { entry }));
		}

		using var first = CompilationSession.Create(target, sources, [firstPackage], policy, observer: observer);
		var firstResults = Compile(first);
		var firstMain = firstResults[("main", BodyGraphStage.Bind)];
		Assert.All(firstResults.Values, result => Assert.Equal(BodyGraphStatus.Success, result.Status));
		Assert.Equal(ExpectedPackageDigest(firstPackage), firstMain.Revision.Package);
		Assert.Equal(64, firstMain.Revision.Graph.Length);
		Assert.Equal(64, firstMain.Revision.Effect.Length);
		Assert.Equal(64, firstMain.Revision.Abi.Length);
		Assert.False(string.IsNullOrEmpty(firstMain.Inventory.MirDigest));
		Assert.False(string.IsNullOrEmpty(firstMain.Inventory.ProofDigest));

		using var unchanged = CompilationSession.Create(target, sources, [firstPackage], policy, previous: first, observer: observer);
		var unchangedResults = Compile(unchanged);
		foreach (var pair in firstResults)
		{
			Assert.Equal(pair.Value.Revision, unchangedResults[pair.Key].Revision);
			Assert.Equal(pair.Value.Inventory, unchangedResults[pair.Key].Inventory);
		}

		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > 0);
		var computedBefore = observer.Count(BodyGraphBoundary.Bind.Name, "computed");
		using var changed = CompilationSession.Create(target, sources, [changedPackage], policy, previous: unchanged, observer: observer);
		var changedResults = Compile(changed);
		var changedMain = changedResults[("main", BodyGraphStage.Bind)];
		Assert.Equal(ExpectedPackageDigest(changedPackage), changedMain.Revision.Package);
		Assert.NotEqual(firstMain.Revision.Package, changedMain.Revision.Package);
		Assert.NotEqual(firstMain.Revision.Graph, changedMain.Revision.Graph);
		Assert.NotEqual(firstMain.Revision.Effect, changedMain.Revision.Effect);
		Assert.NotEqual(firstMain.Revision.Abi, changedMain.Revision.Abi);
		Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > computedBefore);
		Assert.True(changed.Snapshot.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
		GC.KeepAlive(first);
		GC.KeepAlive(unchanged);
	}

	[Fact]
	public void SharedCompilationServiceExposesOneSnapshotRevisionAndTarget()
	{
		const string source = "int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n";
		var target = CompilationTargetProfile.ResolveHost();
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[]
		{
			new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project),
		};
		using var service = CompilationService.Create(target, sources, policy: policy);
		var parser = new AntlrSyntaxParser();
		var file = new CompilationContext(source, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		service.RegisterSourceUnit(unit, file);
		var prepared = service.PrepareExecutableSources([unit], parser, false);
		service.BindAndValidateImports(prepared);
		service.PrepareEmission(service.LowerExecutableSources(prepared));
		var snapshot = service.PublishSnapshot();
		Assert.Equal(service.Revision, snapshot.Revision);
		Assert.Equal(target, snapshot.Target);
		Assert.Equal(SemanticFactStatus.Available, snapshot.GetDeclarations().Status);
		Assert.Equal(SemanticFactStatus.Available, snapshot.GetTypeFacts().Status);
		Assert.True(snapshot.Check().Succeeded);
		Assert.True(snapshot.VerifyExecutable().IsAvailable);
	}

	[Fact]
	public void ColdWarmAndObserverSessionsProduceIdenticalInspectionDump()
	{
		const string source = "int Compute(int value, int step = 2) { return value + step; }\nint main() { return Compute(1); }\n";
		var target = CompilationTargetProfile.ResolveHost();
		var policy = new CompilationSessionPolicy(false, false, [], []);
		var sources = new[] { new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project) };

		string BuildAndDump(CompilationService service)
		{
			var parser = new AntlrSyntaxParser();
			var context = new CompilationContext(source, "main.cvl");
			var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
			service.RegisterSourceUnit(unit, context);
			var prepared = service.PrepareExecutableSources([unit], parser, false);
			service.BindAndValidateImports(prepared);
			var snapshot = service.PublishInspectionSnapshot();
			var declaration = Assert.Single(service.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
			var mir = snapshot.GetInspectionMir(declaration);
			Assert.NotNull(mir);
			return HirDump.Write(snapshot.GetBoundBody(declaration).Value?.Result) + "\n"
				+ MirDump.Write(mir, effects: snapshot.GetInspectionEffects(declaration)) + "\n"
				+ MirControlFlowDump.Write(mir, effects: snapshot.GetInspectionEffects(declaration));
		}

		using var cold = CompilationService.Create(target, sources, policy: policy, observer: new SemanticQueryEventObserver());
		var coldDump = BuildAndDump(cold);
		using var warm = CompilationService.Create(target, sources, policy: policy, previous: cold.Session, observer: new SemanticQueryEventObserver());
		var warmDump = BuildAndDump(warm);
		using var disabled = CompilationService.Create(target, sources, policy: policy, observer: NoopCompilerObserver.Instance);
		var disabledDump = BuildAndDump(disabled);
		Assert.Equal(cold.Revision, warm.Revision);
		Assert.Equal(Normalize(coldDump), Normalize(warmDump));
		Assert.Equal(Normalize(coldDump), Normalize(disabledDump));
	}

	private static string Normalize(string dump)
	{
		return System.Text.RegularExpressions.Regex.Replace(dump, @"body#\d+", "body#");
	}

	private static CompilationPackageInput PackageInput(string implementationRevision)
	{
		return new CompilationPackageInput(
			"ExternalPackageApi",
			"DependencyApi",
			"1.0.0",
			new string('a', 64),
			"<package:DependencyApi@1.0.0>",
			string.Empty,
			"{}")
		{
			Api = "cvolo.package-api.v8",
			ImplementationRevision = implementationRevision,
		};
	}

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
				return;

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
				return;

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
