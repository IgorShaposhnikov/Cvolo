using System.Collections.Immutable;
using System.Reflection;
using Binder = Cvolo.Analysis.Binder;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Guards the verified-only emitter boundary for ownership, cleanup and
/// effect decisions. Emission consumes sealed MIR plans and never chooses
/// owner cleanup or suppresses it from source state.
/// </summary>
public sealed class MirEmitterOwnershipBoundaryTests : CompilerTestBase
{
	/// <summary>
	/// The emitter context has no switch for owner transfer or blanket heap
	/// cleanup; only the explicit verified plan projection marker remains.
	/// </summary>
	[Fact]
	public void EmitterCannotChooseOwnerCleanupOrState()
	{
		var type = typeof(Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext);
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		Assert.Null(type.GetProperty("OwnershipTransferFunction", flags));
		Assert.Null(type.GetProperty("HasCompleteHeapCleanup", flags));
		Assert.Null(type.GetProperty("HasCompleteOrdinaryHeapCleanup", flags));
		Assert.Null(type.GetProperty("HasCompleteExactHeapCleanup", flags));
		Assert.Null(type.GetProperty("HasCompletePartialHeapCleanup", flags));
		Assert.Null(type.GetMethod("SelectCompatibilityCleanupOwners", flags));
		Assert.NotNull(type.GetProperty("HasVerifiedCleanupProjection", flags));
	}

	/// <summary>
	/// Production emitter code never reads ownership resolved maps or asks
	/// the binding context for cleanup/whole-owner decisions.
	/// </summary>
	[Fact]
	public void EmitterNeverConsultsResolvedOwnershipMaps()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var forbidden = new[]
		{
			"ResolvedAssignments",
			"ResolvedWholeOwnerMoves",
			"ResolvedConditionalArrayResults",
			"ResolvedOwnedProjectionMoves",
			"ResolvedIsLiveQueries",
			"ResolvedCapturedIndexLoans",
			"ResolvedDynamicMoves",
			"ResolvedReferenceRebinds",
			"ResolvedDeclarationMoves",
			"GetResolvedWholeOwnerMove",
			"GetResolvedOwnedProjectionMove",
			"GetResolvedConditionalArrayResult",
			"GetDirectHeapReturnPlan"
		};
		var files = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).ToArray();
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			foreach (var symbol in forbidden)
			{
				Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
			}
		}
	}

	/// <summary>
	/// Legacy transfer hints and blanket heap cleanup suppression symbols are
	/// absent from the production emitter and from its context type.
	/// </summary>
	[Fact]
	public void LegacyTransferSuppressionIsAbsent()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("OwnershipTransferFunction", source, StringComparison.Ordinal);
			Assert.DoesNotContain("SelectCompatibilityCleanupOwners", source, StringComparison.Ordinal);
			Assert.DoesNotContain("TypeEscapesHeap", source, StringComparison.Ordinal);
			Assert.DoesNotContain("skipHeapFree", source, StringComparison.Ordinal);
		}
		Assert.Null(typeof(Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext).GetProperty("OwnershipTransferFunction"));
	}

	/// <summary>
	/// A generated closure or thunk body with an unverified cleanup state is
	/// rejected during module admission rather than emitted through legacy
	/// source code.
	/// </summary>
	[Fact]
	public void EmitterRejectsUnverifiedGeneratedCleanupBody()
	{
		const string source = """
			delegate int UnaryInt(int value);
			int Increment(int value) { return value + 1; }
			int main()
			{
				int offset = 5;
				UnaryInt snapshot = (value) => value + offset;
				UnaryInt group = Increment;
				return snapshot(2) + group(2) - 10;
			}
			""";
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		using var generator = new CodeGenerator("unverified-generated-cleanup", new TargetLayout());
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target, TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(source, "unverified-generated.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources(new List<CompilationUnitSyntax> { unit }, parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		var inspection = new PreparedMirInspection(binder.Context);
		var generated = Assert.Single(executable.Bodies, entry => entry.Mir is MirLoweredBody lowered
			&& (lowered.Body.LambdaOrigin is not null || lowered.Body.ForwardingThunk is not null));
		var graph = Assert.IsType<MirLoweredBody>(generated.Mir).Body;
		var unverified = graph with { GraphState = MirGraphState.StructurallyValid, CleanupReceipt = null, CleanupFacts = null };
		var entries = executable.Bodies.Select(entry => ReferenceEquals(entry, generated)
			? entry with { Mir = new MirLoweredBody(unverified) }
			: entry).ToImmutableArray();
		var dependencies = binder.Context.InspectExecutableDependencies(executable.Functions, executable.Signatures, entries, executable.Globals, inspection);
		var coverage = PreparedModuleCoverage.Inspect(dependencies, executable.Functions, executable.Signatures, entries, executable.Globals, inspection, executable.Target);
		var altered = new PreparedExecutableCompilation(executable.Units, executable.Context, executable.HeapCleanupPlans, entries,
			executable.Globals, null, executable.Functions, executable.Signatures, executable.Delegates, dependencies, coverage);

		Assert.Throws<InvalidOperationException>(() => altered.GetVerifiedModule());
	}

	/// <summary>
	/// Verified cleanup state is explicit in the sealed graph: every exit plan
	/// binds to the exact graph revision, owner obligations and allocations.
	/// </summary>
	[Fact]
	public void CleanupStateIsExplicitInVerifiedPlan()
	{
		var (_, context) = AnalyzeProject("Memory/BoundHeapBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;

		Assert.Equal(MirGraphState.Verified, body.GraphState);
		Assert.NotNull(body.CleanupReceipt);
		Assert.NotNull(body.CleanupFacts);
		Assert.NotEmpty(body.CleanupFacts!.Owners);
		Assert.NotEmpty(body.CleanupFacts.Allocations);
		Assert.NotEmpty(body.CleanupFacts.Plans);
		Assert.True(MirCleanupPlanner.Validate(body, body.CleanupFacts, out var failure), failure);
		Assert.All(body.CleanupFacts.Plans.Values, plan => Assert.True(plan.IsFor(body, plan.Edge)));
		Assert.Contains(body.CleanupFacts.Plans.Values, plan => !plan.OrderedActions.IsEmpty);
	}

	/// <summary>
	/// Generated thunk, destructor and cleanup bodies carry a verified graph,
	/// cleanup facts and an effect revision receipt.
	/// </summary>
	[Fact]
	public void GeneratedThunkDestructorAndCleanupHaveVerifiedProofs()
	{
		const string source = """
			delegate int UnaryInt(int value);
			int Increment(int value) { return value + 1; }
			int main()
			{
				int offset = 5;
				UnaryInt snapshot = (value) => value + offset;
				UnaryInt group = Increment;
				return snapshot(2) + group(2) - 10;
			}
			""";
		using var generator = new CodeGenerator("generated-proofs", new TargetLayout());
		var (executable, _) = PrepareFixture(source, generator);
		var module = executable.GetVerifiedModule();
		Assert.Contains(module.Plan.Bodies, body =>
			body.Graph.LambdaOrigin is not null || body.Graph.ForwardingThunk is not null);
		Assert.All(module.Plan.Bodies, body =>
		{
			Assert.Equal(MirGraphState.Verified, body.Graph.GraphState);
			Assert.NotNull(body.Graph.CleanupReceipt);
			Assert.NotNull(body.Graph.CleanupFacts);
			Assert.NotNull(body.EffectRevision);
			Assert.True(body.EffectRevision!.Matches(body.Graph));
		});
	}

	/// <summary>
	/// A physical consumer demand mismatch is rejected before any module
	/// declarations or bodies are emitted.
	/// </summary>
	[Fact]
	public void PhysicalPlanMismatchRejectedBeforeEmission()
	{
		using var producer = new CodeGenerator("physical-producer", new TargetLayout());
		var (executable, file) = PrepareFixture("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", producer);
		var module = executable.GetVerifiedModule();
		using var consumer = new CodeGenerator("physical-consumer", new TargetLayout(),
			definedGlobalNames: new HashSet<string>(StringComparer.Ordinal));
		var original = consumer.Module.PrintToString();

		Assert.Throws<InvalidOperationException>(() => consumer.Emit(module, file));
		Assert.Equal(original, consumer.Module.PrintToString());
	}

	/// <summary>
	/// Verification failure cannot silently fall back to the legacy source
	/// emitter; the legacy route remains an explicit opt-in that must be
	/// enabled by the compatibility consumer.
	/// </summary>
	[Fact]
	public void VerificationFailureNeverFallsBackToLegacySource()
	{
		using var generator = new CodeGenerator("verification-no-fallback", new TargetLayout());
		var executable = PrepareFixturePath("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		executable.Context.DisableLegacySourceResolution();
		var file = executable.Context.FileContexts.Values
			.First(candidate => candidate.FilePath.EndsWith("ForeignNestedBooleanStorage.cvl", StringComparison.OrdinalIgnoreCase));

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		var error = Assert.Throws<InvalidOperationException>(() => generator.Emit(executable, file));
		Assert.Contains("explicit legacy source-resolution compatibility route", error.Message, StringComparison.Ordinal);
	}

	private static PreparedExecutableCompilation PrepareFixturePath(string fixture, CodeGenerator generator)
	{
		var file = new CompilationContext(Cvolo.Tests.Shared.TestCases.ReadText(fixture), Cvolo.Tests.Shared.TestCases.PathOf(fixture));
		var result = PrepareFixture(file.Source, generator, file.FilePath);
		return result.Executable;
	}

	private static (PreparedExecutableCompilation Executable, CompilationContext File) PrepareFixture(
		string source, CodeGenerator generator, string? filePath = null)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target,
			TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(source, filePath ?? "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		return (executable, file);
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
}
