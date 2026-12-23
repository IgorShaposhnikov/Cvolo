using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;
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
		var (context, executable, _) = Prepare("int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n", generator);
		var module = executable.GetVerifiedModule();
		var unit = context.FileContexts.Keys.First(candidate => candidate.Members
			.OfType<FunctionDeclarationSyntax>()
			.Any(function => function.Name == "Compute"));
		context.DisableLegacySourceResolution();

		var error = Assert.Throws<InvalidOperationException>(() => new OwnershipPass(context).Process([unit]));
		Assert.Contains("explicit legacy source-resolution compatibility route", error.Message, StringComparison.Ordinal);
		Assert.All(module.Plan.Bodies, body => Assert.Equal(MirGraphState.Verified, body.Graph.GraphState));

		context.EnableLegacySourceResolution();
		new OwnershipPass(context).Process([unit]);
		Assert.All(module.Plan.Bodies, body => Assert.Equal(MirGraphState.Verified, body.Graph.GraphState));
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
		ClearResolvedMaps(context);

		var module = executable.GetVerifiedModule();
		Assert.All(module.Plan.Bodies, body =>
		{
			Assert.Equal(MirGraphState.Verified, body.Graph.GraphState);
			Assert.NotNull(body.EffectRevision);
		});
		var ir = generator.Emit(module, file);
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
		Assert.Null(flow!.GraphRevision);
		Assert.Equal("definite-assignment.syntax.v1", flow.PolicyRevision);
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.IsRetired("OwnershipAnalyzer"));
		Assert.True(MirRetirementLedger.IsRetired("OwnershipPass"));
		Assert.True(MirRetirementLedger.IsRetired("FlowAnalysisPass"));
		Assert.True(MirRetirementLedger.IsRetired("DefiniteAssignmentAnalyzer"));
		Assert.True(MirRetirementLedger.IsRetired("SafetyPass"));

		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
		var facts = MirOwnershipFlowFacts.Capture(body);
		Assert.NotNull(facts);
		Assert.True(facts!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.Equal(MirOwnershipFlowFacts.SemanticPolicyRevision, facts.PolicyRevision);
		Assert.NotEqual(flow.PolicyRevision, facts.PolicyRevision);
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
		var facts = MirOwnershipFlowFacts.Capture(body);
		Assert.NotNull(facts);

		var reElaborated = new MirCleanupElaboration(body).Elaborate() with { GraphState = MirGraphState.Verified };
		Assert.False(facts!.Matches(reElaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		var refreshed = MirOwnershipFlowFacts.Capture(reElaborated);
		Assert.NotNull(refreshed);
		Assert.NotSame(facts.Revision, refreshed!.Revision);
		Assert.True(refreshed.Matches(reElaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.False(facts.Matches(reElaborated, "other.ownership-flow-policy"));
		Assert.Null(MirOwnershipFlowFacts.Capture(body with { CleanupReceipt = null }));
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
			var facts = MirOwnershipFlowFacts.Capture(body);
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

	private static readonly HashSet<string> PreservedPreparationMaps =
	[
		"ResolvedCalls",
		"ResolvedNativeFunctionAddresses",
		"ResolvedLambdas",
		"ResolvedFunctionConversions",
		"ResolvedDelegateCalls",
		"ResolvedDelegateTargets"
	];

	private static void ClearResolvedMaps(BindingContext context)
	{
		const ReflectionBindingFlags flags = ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Instance;
		foreach (var property in typeof(BindingContext).GetProperties(flags))
		{
			if (!property.Name.StartsWith("Resolved", StringComparison.Ordinal)
				|| property.GetIndexParameters().Length != 0
				|| PreservedPreparationMaps.Contains(property.Name))
			{
				continue;
			}

			if (property.GetValue(context) is { } value)
			{
				ClearMap(value);
			}
		}

		foreach (var field in typeof(BindingContext).GetFields(flags))
		{
			if (!field.Name.StartsWith("Resolved", StringComparison.Ordinal)
				|| PreservedPreparationMaps.Contains(field.Name))
			{
				continue;
			}

			if (field.GetValue(context) is { } value)
			{
				ClearMap(value);
			}
		}
	}

	private static void ClearMap(object value)
	{
		var method = value.GetType().GetMethod("Clear", ReflectionBindingFlags.Public | ReflectionBindingFlags.Instance, null, Type.EmptyTypes, null);
		method?.Invoke(value, null);
	}
}
