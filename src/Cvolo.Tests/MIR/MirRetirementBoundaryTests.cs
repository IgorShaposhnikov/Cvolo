using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;
using ReflectionBindingFlags = System.Reflection.BindingFlags;

namespace Cvolo.Tests.MIR;

public sealed class MirRetirementBoundaryTests : CompilerTestBase
{
	/// <summary>
	/// A legacy source emitter cannot silently recompute a missing lowering
	/// decision from binding context; the verified route remains independent
	/// of the missing source map and exposes no prepared-source entry.
	/// </summary>
	[Fact]
	public void EmitterCannotResolveMissingLoweringFromBindingContext()
	{
		using var generator = new CodeGenerator("retirement-missing-binding", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.True(context.Facts.IsFrozen);
		var binaryCount = context.Facts.BinaryExpressions.Count;
		Assert.True(binaryCount > 0);
		var frozenFailure = Assert.Throws<InvalidOperationException>(() => context.FactsWriter);
		Assert.Contains("frozen", frozenFailure.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Equal(binaryCount, context.Facts.BinaryExpressions.Count);

		Assert.Null(typeof(CodeGenerator).GetMethod("Emit", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public,
			null, [typeof(PreparedExecutableCompilation), typeof(CompilationContext)], null));

		using var verifiedGenerator = new CodeGenerator("retirement-missing-binding-verified", new TargetLayout());
		var ir = verifiedGenerator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		verifiedGenerator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Once MIR is sealed, emission consumes only the verified graph and its
	/// revision contract; mutable source expressions and resolved maps are not
	/// required.
	/// </summary>
	[Fact]
	public void SourceExpressionNotRequiredAfterMirSealed()
	{
		using var generator = new CodeGenerator("retirement-sealed-source", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		AssertFrozenFactsWithoutResolvedMaps(context);
		Assert.All(module.Plan.Bodies, body => Assert.NotNull(body.EffectRevision));

		using var sealedGenerator = new CodeGenerator("retirement-sealed-emission", new TargetLayout());
		var ir = sealedGenerator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.True(sealedGenerator.VerifiedSemanticMapsDetached);
		Assert.Contains("mir_prologue", ir);
		sealedGenerator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Bounded legacy inference requires an explicit opt-in and cannot make a
	/// malformed or provisional graph eligible for final proof evidence.
	/// </summary>
	[Fact]
	public void ProvisionalInferenceCannotMakeInvalidGraphAccepted()
	{
		var (_, context) = AnalyzeProject("Memory/DirectHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
			ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(declaration, callable);
		Assert.True(provisional is not null, builder.CaptureFailure);
		var source = provisional!.Body;
		var effects = MirCallEffects.Analyze(context);

		Assert.Null(typeof(MirLowerer).GetMethod("InferBackingTransfers", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Static));
		Assert.Null(typeof(MirLowerer).GetMethod("InferPrivateBackingReleases", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Static));
		Assert.Null(typeof(BindingContext).Assembly.GetType("Cvolo.Analysis.MIR.MirLegacyInferenceOptIn"));

		var inferred = MirLowerer.InferVerifiedBackingTransfers(source, out var failure, effects);
		Assert.True(inferred.HasValue, failure);
		var graph = inferred.Value.Graph;
		var invalid = graph with { CleanupReceipt = null };
		Assert.False(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(invalid, effects, out _));
		Assert.False(MirEffectRevisionBoundary.TrySupplyReceipt(
			MirLocalOwnershipEffectFactsSupplier.Instance, invalid, effects, out _));
	}

	/// <summary>
	/// Absence of every legacy resolved map still allows verified module
	/// creation and emission from the sealed MIR contract.
	/// </summary>
	[Fact]
	public void ResolvedMapAbsenceStillAllowsVerifiedEmission()
	{
		using var generator = new CodeGenerator("retirement-empty-resolved", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		AssertFrozenFactsWithoutResolvedMaps(context);

		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Disabling source-resolution compatibility no longer changes executable
	/// emission because no production source emitter entry remains.
	/// </summary>
	[Fact]
	public void LegacyRouteRequiresExplicitOptOut()
	{
		using var generator = new CodeGenerator("retirement-legacy-opt-out", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

		Assert.Null(typeof(CodeGenerator).GetMethod("Emit", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public,
			null, [typeof(PreparedExecutableCompilation), typeof(CompilationContext)], null));
		using var verifiedGenerator = new CodeGenerator("retirement-legacy-opt-out-verified", new TargetLayout());
		var ir = verifiedGenerator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		verifiedGenerator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		Assert.Null(typeof(BindingContext).GetMethod("DisableLegacySourceResolution", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic));
		Assert.Null(typeof(BindingContext).GetMethod("EnableLegacySourceResolution", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic));
		Assert.Null(typeof(BindingContext).GetMethod("RequireLegacySourceResolution", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic));
	}

	/// <summary>
	/// The shared borrowing permission seam stays disabled and separate from
	/// every active ownership, flow and copy row.
	/// </summary>
	[Fact]
	public void SharedPolicyRemainsUnactivated()
	{
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.DoesNotContain(OwnershipPolicyTable.Rows, row => row.Gate == OwnershipPolicyGate.Shared && row.IsApproved);
		Assert.DoesNotContain(EffectPolicyTable.Rows, row => row.Gate == OwnershipPolicyGate.Shared && row.IsApproved);
	}

	/// <summary>
	/// Every accepted syntax form remains on the closed typed lowering path;
	/// excluded public forms have no coverage row or permission allowance.
	/// </summary>
	[Fact]
	public void NoNewPublicSourceFormsAccepted()
	{
		Assert.NotEmpty(HirSyntaxCoverageManifest.SyntaxKinds);
		Assert.All(HirSyntaxCoverageManifest.SyntaxKinds, row =>
		{
			Assert.True(Enum.IsDefined(row.Kind));
			Assert.False(string.IsNullOrWhiteSpace(row.MirLowering));
			Assert.False(string.IsNullOrWhiteSpace(row.VerifierRule));
		});
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
	}

	/// <summary>
	/// Retired ownership and effect authorities cannot become an implicit
	/// fallback when source-resolution maps are absent.
	/// </summary>
	[Fact]
	public void RetiredOwnershipAuthorityIsNotFallback()
	{
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.DeferredAuthoritiesAwaitCutover());
		Assert.Null(typeof(MirLowerer).GetMethod("InferBackingTransfers", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Static));
		Assert.Null(typeof(MirLowerer).GetMethod("InferPrivateBackingReleases", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Static));
		using var generator = new CodeGenerator("retirement-no-ownership-fallback", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		AssertFrozenFactsWithoutResolvedMaps(context);

		Assert.Null(typeof(CodeGenerator).GetMethod("Emit", ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public,
			null, [typeof(PreparedExecutableCompilation), typeof(CompilationContext)], null));
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		using var verifiedGenerator = new CodeGenerator("retirement-no-ownership-fallback-verified", new TargetLayout());
		var ir = verifiedGenerator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		Assert.True(verifiedGenerator.VerifiedSemanticMapsDetached);
	}

	/// <summary>
	/// Ownership flow facts are published from the exact verified graph and
	/// cleanup revision without consulting mutable source maps; stale or
	/// unelaborated revisions cannot reuse them.
	/// </summary>
	[Fact]
	public void OwnershipFlowFactsTrackExactGraphAndCleanupRevision()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
		var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(facts);
		Assert.True(facts!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.True(facts.FlowFacts.Matches(body.Revision, body.BodyInstanceId, MirOwnershipFlowFacts.SemanticPolicyRevision));
		AssertFrozenFactsWithoutResolvedMaps(context);
		var repeated = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(repeated);
		Assert.True(repeated!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.Equal(facts.DependencyVersions, repeated.DependencyVersions);

		var reElaborated = new MirCleanupElaboration(body).Elaborate() with { GraphState = MirGraphState.Verified };
		Assert.NotSame(body.Revision, reElaborated.Revision);
		Assert.False(facts.Matches(reElaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		var refreshed = MirOwnershipFlowFacts.Capture(reElaborated, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(refreshed);
		Assert.NotSame(facts.Revision, refreshed!.Revision);
		Assert.True(refreshed.Matches(reElaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.Null(MirOwnershipFlowFacts.Capture(body with { CleanupReceipt = null }, cancellationToken: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Emitter-scoped escape and heap-owner cleanup helpers remain absent, and
	/// renamed identifiers in the same semantic family cannot enter the emitter.
	/// </summary>
	[Fact]
	public void EscapingEmitterHelpersCannotEvadeRetirementByRenaming()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var pattern = new Regex(
			@"\b[A-Za-z0-9_]*(?:Escap|HeapOwner|HeapReference|ReturnOwner|ReturnOwners|CarriesHeap|ReturnEscape)[A-Za-z0-9_]*\b",
			RegexOptions.CultureInvariant);
		var identifiers = new HashSet<string>(StringComparer.Ordinal);
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories))
		{
			if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			{
				continue;
			}

			foreach (Match match in pattern.Matches(File.ReadAllText(file)))
			{
				identifiers.Add(match.Value);
			}
		}

		Assert.Empty(identifiers);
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

	private static (BindingContext Context, PreparedExecutableCompilation Executable, CompilationContext File) Prepare(
		string source, CodeGenerator generator)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target,
			TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(source, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		return (binder.Context, executable, file);
	}

	[Fact]
	public void EffectAssumptionsRequireProviderPlanIdentity()
	{
		var expected = new Cvolo.Analysis.Effects.EffectRuntimeProviderExpectation("DefaultAllocator",
			"runtime.allocator.v1", "cvolo_rt_alloc_v1", "abi.v1", 1)
		{
			ProviderPlanIdentity = "plan:a"
		};
		var changed = expected with { ProviderPlanIdentity = "plan:b" };
		Assert.NotEqual(expected, changed);
	}

	private static void AssertFrozenFactsWithoutResolvedMaps(BindingContext context)
	{
		Assert.True(context.Facts.IsFrozen);
		var frozenFailure = Assert.Throws<InvalidOperationException>(() => context.FactsWriter);
		Assert.Contains("frozen", frozenFailure.Message, StringComparison.OrdinalIgnoreCase);

		const ReflectionBindingFlags flags = ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Instance;
		Assert.DoesNotContain(typeof(BindingContext).GetProperties(flags),
			property => property.Name.StartsWith("Resolved", StringComparison.Ordinal));
		Assert.DoesNotContain(typeof(BindingContext).GetFields(flags),
			field => field.Name.StartsWith("Resolved", StringComparison.Ordinal));
	}
}
