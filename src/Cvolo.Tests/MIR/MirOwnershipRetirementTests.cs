using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;
using BindingFlags = System.Reflection.BindingFlags;
using ReflectionBindingFlags = System.Reflection.BindingFlags;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Guards the retirement of source ownership and flow analyses as semantic
/// authorities. Verified MIR facts remain the sole source of ownership,
/// cleanup and revision decisions.
/// </summary>
public sealed class MirOwnershipRetirementTests : CompilerTestBase
{
	/// <summary>
	/// The source ownership pass requires the explicit legacy route and
	/// cannot mutate or override verified graph facts.
	/// </summary>
	[Fact]
	public void SourceOwnershipPassCannotOverrideVerifiedFacts()
	{
		using var generator = new CodeGenerator("ownership-pass-gate", new TargetLayout());
		var (context, executable, _) = Prepare("struct Pair { int X; int Y; }\nint Compute(int value) { var Pair first(X: value, Y: 2); var Pair second(X: 3, Y: 4); refvar cursor = refvar first; cursor = refvar second; return cursor.X; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var facts = context.Facts;
		Assert.True(facts.IsFrozen);
		var frozenFailure = Assert.Throws<InvalidOperationException>(() => context.FactsWriter);
		Assert.Contains("frozen", frozenFailure.Message, StringComparison.OrdinalIgnoreCase);
		var assignments = facts.Assignments.ToArray();
		var unit = context.FileContexts.Keys.First(candidate => candidate.Members
			.OfType<FunctionDeclarationSyntax>()
			.Any(function => function.Name == "Compute"));

		Assert.Throws<InvalidOperationException>(() => new OwnershipPass(context, new BindingOwnershipFlowFactsSource(context)).Process([unit]));
		Assert.Equal(assignments, facts.Assignments.ToArray());
		Assert.All(module.Plan.Bodies, body => Assert.Equal(MirGraphState.Verified, body.Graph.GraphState));
		Assert.Null(typeof(BindingContext).GetMethod("DisableLegacySourceResolution", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		Assert.Null(typeof(BindingContext).GetMethod("EnableLegacySourceResolution", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		Assert.Null(typeof(BindingContext).GetMethod("RequireLegacySourceResolution", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		Assert.Null(typeof(BindingContext).GetProperty("LegacySourceResolutionEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
	}

	/// <summary>
	/// Verified module construction and emission do not require mutable
	/// ownership maps in the binding context.
	/// </summary>
	[Fact]
	public void ResolvedOwnershipMapsAbsentStillVerifies()
	{
		using var generator = new CodeGenerator("ownership-maps-absent", new TargetLayout());
		var (context, executable, file) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		AssertFrozenFactsWithoutResolvedMaps(context);

		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.All(module.Plan.Bodies, body =>
		{
			Assert.Equal(MirGraphState.Verified, body.Graph.GraphState);
			Assert.NotNull(body.EffectRevision);
		});
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Syntax-only flow facts are never published as verified graph facts,
	/// and the retired ownership authorities cannot return as alternate
	/// sources of success.
	/// </summary>
	[Fact]
	public void LegacySourceAnalysisFactsNeverPublishSuccess()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var flow = context.GetBodyFlowAnalysis(declaration);
		Assert.NotNull(flow);
		Assert.NotNull(flow!.GraphRevision);
		Assert.Equal(MirOwnershipFlowFacts.SemanticPolicyRevision, flow.PolicyRevision);
		Assert.True(MirRetirementLedger.IsComplete());
		AssertMigratedBindingProjectionAuthority("OwnershipPass");
		AssertMigratedBindingProjectionAuthority("FlowAnalysisPass");
		AssertCompatibilityDebtBindingProjection("OwnershipAnalyzer");
		AssertCompatibilityDebtBindingProjection("DefiniteAssignmentAnalyzer");
		AssertCompatibilityDebtBindingProjection("SafetyPass");

		var resolved = new BindingOwnershipFlowFactsSource(context).Resolve(declaration);
		Assert.NotNull(resolved);
		Assert.Same(resolved!.Revision, flow.GraphRevision);
		Assert.Equal(resolved.PolicyRevision, flow.PolicyRevision);

		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
		var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(facts);
		Assert.True(facts!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.Equal(MirOwnershipFlowFacts.SemanticPolicyRevision, facts.PolicyRevision);
		Assert.Equal(flow.PolicyRevision, facts.PolicyRevision);
	}

	/// <summary>
	/// Ownership flow facts are rejected when the graph revision or cleanup
	/// receipt no longer matches their captured revision.
	/// </summary>
	[Fact]
	public void GraphFactsRevisionMismatchRejected()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
		var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(facts);

		var reElaborated = new MirCleanupElaboration(body).Elaborate() with { GraphState = MirGraphState.Verified };
		Assert.False(facts!.Matches(reElaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		var refreshed = MirOwnershipFlowFacts.Capture(reElaborated, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(refreshed);
		Assert.NotSame(facts.Revision, refreshed!.Revision);
		Assert.True(refreshed.Matches(reElaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.False(facts.Matches(reElaborated, "other.ownership-flow-policy"));
		Assert.Null(MirOwnershipFlowFacts.Capture(body with { CleanupReceipt = null }, cancellationToken: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Generic templates retain their nondependent ownership obligations and
	/// every concrete specialization receives its own checked ownership body.
	/// </summary>
	[Fact]
	public void GenericTemplateKeepsNondependentObligations()
	{
		var (_, context) = AnalyzeProject("Generics/BoundGenericOwnership.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var calls = caller.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		Assert.Equal(2, context.MonomorphizedFunctionDecls.Count);

		var specializations = new HashSet<TypeIdentity>();
		foreach (var call in calls)
		{
			var generated = Assert.Single(context.MonomorphizedFunctionDecls, function =>
				context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(function)).Equals(call.Signature.Callable));
			var body = Assert.IsType<HirBody>(context.GetHirBody(generated));
			Assert.True(HirVerifier.IsValid(body));
			Assert.NotNull(body.Specialization);
			Assert.False(body.Specialization!.IsDependent);
			var shape = Assert.Single(body.StorageShapes.Values.OfType<HirStructShape>());
			Assert.NotNull(shape.Destructor);
			var locals = body.Operations.OfType<HirDeclaration>().ToArray();
			Assert.Equal(2, locals.Length);
			Assert.IsType<HirOwnedMove>(body.GetOperation(locals[1].Initializer!.Value));
			Assert.Equal(new[] { locals[1].Local, locals[0].Local }, body.Root.OwnedCleanup.ToArray());
			specializations.Add(body.Specialization!);
		}

		Assert.Equal(2, specializations.Count);
	}

	/// <summary>
	/// Each substituted concrete body owns verified cleanup and effect facts
	/// bound to its own graph revision.
	/// </summary>
	[Fact]
	public void ConcreteSubstitutionChecksOwnership()
	{
		var (_, context) = AnalyzeProject("Generics/BoundGenericOwnership.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Assert.Equal(2, context.MonomorphizedFunctionDecls.Count);
		var revisions = new HashSet<MirGraphRevision>();

		foreach (var generated in context.MonomorphizedFunctionDecls)
		{
			var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(generated));
			var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
			Assert.Equal(MirGraphState.Verified, body.GraphState);
			Assert.NotNull(body.CleanupReceipt);
			Assert.NotNull(body.CleanupFacts);
			Assert.NotEmpty(body.CleanupFacts!.Owners);
			Assert.NotEmpty(body.CleanupFacts.Plans);
			Assert.All(body.CleanupFacts.Plans.Values, plan => Assert.True(plan.IsFor(body, plan.Edge)));
			Assert.True(MirCleanupPlanner.Validate(body, body.CleanupFacts, out var failure), failure);
			var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
			Assert.NotNull(facts);
			Assert.True(facts!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));
			Assert.True(revisions.Add(body.Revision));
		}

		Assert.Equal(2, revisions.Count);
	}

	/// <summary>
	/// Every ownership resolved map is recorded in the manifest with an
	/// explicit retirement gate, an owner and a MIR replacement.
	/// </summary>
	[Fact]
	public void ResolvedMapLedgerAllOwnershipMapsRetirementGated()
	{
		Assert.NotEmpty(HirResolvedMapLedger.Entries);
		var entries = HirResolvedMapLedger.Entries;
		foreach (var name in HirResolvedMapLedger.OwnershipMapNames)
		{
			var entry = Assert.Single(entries, candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
			Assert.Equal(HirResolvedMapDisposition.RetirementGate, entry.Disposition);
			Assert.False(string.IsNullOrWhiteSpace(entry.HirReplacement));
			Assert.False(string.IsNullOrWhiteSpace(entry.Owner));
			Assert.True(HirResolvedMapLedger.IsOwnershipMapRetirementGated(entry));
		}
		Assert.All(entries, entry => Assert.Equal(HirResolvedMapDisposition.RetirementGate, entry.Disposition));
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

	private static void AssertMigratedBindingProjectionAuthority(string helper)
	{
		Assert.False(MirRetirementLedger.IsRetired(helper));
		var row = Assert.Single(MirRetirementLedger.Entries, entry => string.Equals(entry.Helper, helper, StringComparison.Ordinal));
		Assert.Equal(MirRetirementDisposition.Migrated, row.Disposition);
		Assert.False(row.ReplacementRequired);
	}

	private static void AssertCompatibilityDebtBindingProjection(string helper)
	{
		Assert.False(MirRetirementLedger.IsRetired(helper));
		var row = Assert.Single(MirRetirementLedger.Entries, entry => string.Equals(entry.Helper, helper, StringComparison.Ordinal));
		Assert.Equal(MirRetirementDisposition.AdapterTemporary, row.Disposition);
		Assert.Equal(MirRetirementMilestone.FinalAcceptance, row.Milestone);
		Assert.True(row.ReplacementRequired);
		Assert.Equal(MirRetirementCutoverOwner.DeferredCompatibilityCutover, row.CutoverOwner);
		Assert.Contains("compatibility debt", row.Contract, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("final cutover", row.Contract, StringComparison.OrdinalIgnoreCase);
	}
}
