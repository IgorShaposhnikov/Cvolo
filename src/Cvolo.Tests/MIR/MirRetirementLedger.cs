using System.Collections.Immutable;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Disposition of a tracked compatibility adapter or retained engine mechanism.
/// </summary>
internal enum MirRetirementDisposition
{
	/// <summary>
	/// The helper remains only as bounded compatibility evidence and has no final authority.
	/// </summary>
	Retired,
	/// <summary>
	/// The helper is retained as a physical or verification engine mechanism.
	/// </summary>
	RetainedMechanism,
	/// <summary>
	/// The legacy helper still supplies a source path that has not yet been migrated.
	/// </summary>
	NotMigrated,
	/// <summary>
	/// The helper remains temporarily as a bounded adapter while its replacement lands.
	/// </summary>
	AdapterTemporary,
	/// <summary>
	/// The helper has been replaced by the authoritative verified pipeline path.
	/// </summary>
	Migrated,
	/// <summary>
	/// The helper is a pure syntax or display index that makes no semantic decision.
	/// </summary>
	RetainedNonCompeting
}

/// <summary>
/// Semantic gate that owns a tracked compatibility adapter or retained mechanism.
/// </summary>
internal enum MirRetirementGate
{
	Ownership,
	Flow,
	Effects,
	Cleanup,
	Emission,
	Cutover,
	Shared,
	Resolution,
	Syntax,
	Package,
	Tooling
}

/// <summary>
/// Component responsible for cutting over a tracked compatibility adapter or
/// retaining a non-competing engine mechanism.
/// </summary>
internal enum MirRetirementCutoverOwner
{
	RetainedEngine,
	DeferredCompatibilityCutover
}

/// <summary>
/// Typed migration milestone naming the concrete cutover step that owns a
/// temporary adapter. The enum avoids milestone text as an authority identity
/// while preserving a machine-checkable schedule.
/// </summary>
internal enum MirRetirementMilestone
{
	None,
	SharedSession,
	VerifiedBoundary,
	LegacySourceRetirement,
	FinalAcceptance
}

/// <summary>
/// One test-support ledger row distinguishing temporary compatibility adapters
/// and live compatibility debt from retained engine mechanisms. Each row records
/// its owning gate, replacement contract, live consumers, verification boundary,
/// milestone and cutover responsibility.
/// </summary>
internal sealed record MirRetirementLedgerEntry(
	string Helper,
	string Owner,
	MirRetirementDisposition Disposition,
	string Contract,
	string Replacement,
	MirRetirementGate Gate,
	MirRetirementCutoverOwner CutoverOwner,
	bool ReplacementRequired,
	string Producer = "",
	ImmutableArray<string> Consumers = default,
	string SemanticQuestion = "",
	string HirMirMapping = "",
	string VerificationBoundary = "",
	MirRetirementMilestone Milestone = MirRetirementMilestone.None,
	string TestsAndResults = "",
	string RemainingCallSites = "",
	ImmutableArray<string> RelatedSymbols = default);

/// <summary>
/// Test-only compatibility and retention ledger for the semantic boundary.
/// Production verification contracts consume the verified MIR route directly
/// and do not reference this inventory.
/// </summary>
internal static class MirRetirementLedger
{
	private const string DefaultVerificationBoundary =
		"MirRetirementLedger inventory validation and static source/assembly boundary guards";

	private const string DefaultTests =
		"MirPipelineRetirementTests; MirRetirementBoundaryTests; consumer-specific acceptance tests";

	internal static readonly ImmutableArray<MirRetirementLedgerEntry> Entries = BuildEntries();

	/// <summary>
	/// Builds the inventory of live compatibility adapters, retained mechanisms
	/// and non-competing syntax indexes.
	/// </summary>
	private static ImmutableArray<MirRetirementLedgerEntry> BuildEntries()
	{
		var builders = ImmutableArray.CreateBuilder<MirRetirementLedgerEntry>();

		AddCompatibilityAdapterRows(builders);
		AddPipelineAdapterRows(builders);
		AddRetainedMechanismRows(builders);
		AddNonCompetingSyntaxRow(builders);

		return builders.ToImmutable();
	}

	/// <summary>
	/// Adds the live ownership, flow and safety compatibility adapters and the
	/// passes that project verified graph facts.
	/// </summary>
	private static void AddCompatibilityAdapterRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(CompatibilityDebtRow(
			"OwnershipAnalyzer",
			"Verified graph facts diagnostic projection",
			"OwnershipAnalyzer requires verified BindingOwnershipFlowFactsSource facts for every supported executable body and fails closed on missing, stale, policy-mismatched, or revision-mismatched facts; moved and declaration availability state queries read verified GraphFacts.IsMovedAt facts. The remaining syntax-tree diagnostic projection in OwnershipAnalyzer is accepted compatibility debt gated on final cutover rather than Migrated authority; verified MIR ownership and cleanup facts remain the sole final authority.",
			"MirOwnershipFlowFacts and MirCleanupFactSnapshot",
			MirRetirementGate.Ownership,
			"OwnershipAnalyzer",
			[
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/Ownership/State/IndexedAccessProof.cs",
				"src/Cvolo.Analysis/Passes/OwnershipPass.cs"
			],
			"Which legacy source ownership analysis still inspects source facts?",
			"OwnershipAnalyzer -> MirOwnershipFlowFacts/MirCleanupFactSnapshot -> verified MIR facts; syntax diagnostic projection remains accepted compatibility debt gated on final cutover"));
		builders.Add(MigratedRow(
			"OwnershipPass",
			"Verified graph facts diagnostic projection",
			"OwnershipPass requires the BindingOwnershipFlowFactsSource supplied by Binder and projects binding-time diagnostics through the ledgered OwnershipAnalyzer compatibility-debt projection against exact verified graph facts; the analyzer fails closed when executable facts are unavailable or mismatched, and verified MIR ownership obligations remain final.",
			"Verified MIR ownership obligations",
			MirRetirementGate.Ownership,
			"OwnershipPass",
			[
				"src/Cvolo.Analysis/Binder.cs",
				"src/Cvolo.Analysis/Ownership/State/OwnershipDomain.cs",
				"src/Cvolo.Analysis/Passes/OwnershipPass.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"Can the legacy ownership pass publish executable ownership obligations?",
			"OwnershipPass -> verified MIR ownership obligations -> MirProof admission"));
		builders.Add(MigratedRow(
			"FlowAnalysisPass",
			"Verified graph facts diagnostic projection",
			"FlowAnalysisPass requires the BindingOwnershipFlowFactsSource supplied by Binder, fails closed when a supported executable body cannot resolve matching verified graph facts, and records flow diagnostics through the ledgered DefiniteAssignmentAnalyzer compatibility-debt projection against exact verified graph revisions; verified MIR flow revision facts remain final.",
			"MirOwnershipFlowFacts",
			MirRetirementGate.Flow,
			"FlowAnalysisPass",
			[
				"src/Cvolo.Analysis/Binder.cs",
				"src/Cvolo.Analysis/Passes/FlowAnalysisPass.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs"
			],
			"Can syntax flow publication establish final liveness or initialization?",
			"FlowAnalysisPass -> MirOwnershipFlowFacts -> verified flow revision"));
		builders.Add(CompatibilityDebtRow(
			"DefiniteAssignmentAnalyzer",
			"Verified graph facts diagnostic projection",
			"DefiniteAssignmentAnalyzer requires and validates verified graph facts for executable bodies, fails closed on missing or mismatched facts, and consumes GraphFacts.IsMovedAt for moved-local declaration projection. The remaining syntax-tree definite-assignment diagnostic projection is accepted compatibility debt gated on final cutover rather than Migrated authority; revision-local recovery stays isolated to tooling snapshots and verified MIR flow revision facts remain the published authority.",
			"Verified MIR flow revision facts",
			MirRetirementGate.Flow,
			"DefiniteAssignmentAnalyzer",
			[
				"src/Cvolo.Analysis/Ownership/State/OwnershipDomain.cs",
				"src/Cvolo.Analysis/Ownership/State/InitializeDomain.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/FlowAnalysisPass.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs"
			],
			"Does definite assignment derive from a verified graph revision?",
			"DefiniteAssignmentAnalyzer -> verified MIR flow revision facts -> final proof; syntax diagnostic projection remains accepted compatibility debt gated on final cutover"));
		builders.Add(CompatibilityDebtRow(
			"SafetyPass",
			"Verified graph facts diagnostic projection",
			"SafetyPass and SafetyAnalysisServices require the BindingOwnershipFlowFactsSource supplied by Binder; FunctionSafetyAnalyzer validates resolved facts, fails closed on missing or mismatched executable facts, and threads GraphFacts into MoveAnalyzer and SafetyTraversal so moved-variable state queries read verified graph facts. The remaining syntax-tree safety diagnostic projection in FunctionSafetyAnalyzer is accepted compatibility debt gated on final cutover rather than Migrated authority; canonical verified MIR facts remain final.",
			"Canonical MIR borrow and delegate facts",
			MirRetirementGate.Ownership,
			"SafetyPass",
			[
				"src/Cvolo.Syntax/Rewriters/OptionalSyntaxRewriter.cs",
				"src/Cvolo.Analysis/Visibility/VisibilityChecker.cs",
				"src/Cvolo.Analysis/Symbols/FunctionSymbol.cs",
				"src/Cvolo.Analysis/Binder.cs",
				"src/Cvolo.Analysis/Passes/SafetyPass.cs",
				"src/Cvolo.Analysis/Passes/Safety/FunctionSafetyAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Safety/SafetyTraversal.cs",
				"src/Cvolo.Analysis/Passes/Safety/MoveAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Validation/StatementValidator.cs",
				"src/Cvolo.Analysis/Passes/Declaration/GlobalVariableRegistrar.cs"
			],
			"Which source safety pass can supply final borrow or escape facts?",
			"SafetyPass -> FunctionSafetyAnalyzer -> SafetyTraversal/MoveAnalyzer -> canonical MIR borrow, move, and delegate facts -> verified safety admission; syntax diagnostic projection in FunctionSafetyAnalyzer remains accepted compatibility debt gated on final cutover"));
	}

	/// <summary>
	/// Adds the live source call, orchestration, package, tooling and syntax
	/// adapters that remain until their replacement cutovers land.
	/// </summary>
	private static void AddPipelineAdapterRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(AdapterRow(
			"GetEffectiveCallArguments",
			"Legacy source call-selection adapter",
			"Effective call argument selection is compatibility-only until call selection is read exclusively from verified MIR.",
			"HirCallSelection and verified MIR call argument facts",
			MirRetirementGate.Flow,
			"BindingContext.GetEffectiveCallArguments",
			[
				"src/Cvolo.Analysis/BodyGraphBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.ConstructorDelegation.cs",
				"src/Cvolo.Analysis/BindingContext.CallArguments.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/NoAliasAnalyzer.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/CallEmitter.cs",
				"src/Cvolo.Analysis/Passes/BodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/Safety/StructReferenceProvenanceTracker.cs",
				"src/Cvolo.Analysis/Passes/Safety/SafetyTraversal.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs"
			],
			"Which effective call argument list should consumers select?",
			"GetEffectiveCallArguments -> HirCallSelection -> verified MIR call argument facts"));
		builders.Add(AdapterRow(
			"GetEffectiveConstructorArguments",
			"Legacy source constructor-delegation adapter",
			"Constructor delegation argument selection remains temporary until verified MIR call facts own it.",
			"HirCallSelection constructor delegation and verified MIR facts",
			MirRetirementGate.Flow,
			"BindingContext.GetEffectiveConstructorArguments",
			[
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Analysis/BindingContext.ConstructorDelegation.cs"
			],
			"Which constructor delegation arguments should the source compatibility route expose?",
			"GetEffectiveConstructorArguments -> HirCallSelection -> verified MIR constructor call facts"));
		builders.Add(AdapterRow(
			"CompilerDriver.CompileOrchestration",
			"CLI compile orchestration adapter",
			"CompilerDriver manually coordinates source preparation, binding, lowering and emission until the shared session cutover owns orchestration.",
			"Shared managed compilation session orchestration",
			MirRetirementGate.Cutover,
			"CompilerDriver.Compile",
			[
				"src/Cvolo/Drivers/CompilerDriver.cs"
			],
			"Which component owns the exact compile pipeline input and stage boundary?",
			"CompilerDriver.Compile -> CompilationSession/QuerySnapshot -> shared verification and emission"));
		builders.Add(AdapterRow(
			"PackCompilation.CompileOrchestration",
			"Package compile orchestration adapter",
			"PackCompilation repeats source orchestration and metadata publication until package cutover uses the shared session pipeline.",
			"Shared managed compilation session package orchestration",
			MirRetirementGate.Package,
			"PackCompilation.Compile",
			[
				"src/Cvolo.Packaging/PackCompilation.cs"
			],
			"Which component owns package semantic orchestration and publication?",
			"PackCompilation.Compile -> shared session -> verified package publication"));
		builders.Add(AdapterRow(
			"CompilationSession.Create",
			"Shared managed session entry adapter",
			"Session creation is the approved shared input boundary, but tooling and harness callers still route around its query contract until cutover completes.",
			"Shared CompilationSession query and snapshot contract",
			MirRetirementGate.Cutover,
			"CompilationSession.Create",
			[
				"src/Cvolo.Packaging/PackCompilation.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Analysis/Queries/CompilationSession.cs"
			],
			"Which component owns immutable compilation inputs and semantic query lifecycle?",
			"CompilationSession.Create -> exact input snapshot -> shared semantic queries"));
		builders.Add(AdapterRow(
			"BinderAdapter",
			"Tooling binder orchestration adapter",
			"Tooling BinderAdapter still constructs and configures a binder directly instead of using the shared semantic query contract.",
			"Shared session semantic snapshot queries",
			MirRetirementGate.Tooling,
			"BinderAdapter",
			[
				"src/Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs",
				"src/Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs"
			],
			"May tooling construct an independent binder state outside the shared session?",
			"BinderAdapter -> shared session semantic queries and recovery status"));
		builders.Add(AdapterRow(
			"ProjectSnapshot",
			"Tooling immutable snapshot adapter",
			"ProjectSnapshot owns snapshot inputs and query objects that move behind the shared compilation session boundary.",
			"Shared session snapshot handle over exact immutable inputs",
			MirRetirementGate.Tooling,
			"ProjectSnapshot",
			[
				"src/Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs",
				"src/Cvolo.Compiler.Tooling/Workspace/CvoloWorkspace.cs"
			],
			"Which component owns immutable tooling snapshot input and semantic revision identity?",
			"ProjectSnapshot -> CompilationInputDomain and shared session snapshot"));
		builders.Add(AdapterRow(
			"UsesSourceFallback",
			"Package source compatibility adapter",
			"Source fallback flags keep package loading on the legacy source route instead of released verified package facts.",
			"Released verified package artifacts and exact target contracts",
			MirRetirementGate.Package,
			"UsesSourceFallback",
			[
				"src/Cvolo.Projects/ProjectUniverse.cs",
				"src/Cvolo.Packaging/ResolvedPackageSelection.cs",
				"src/Cvolo.Packaging/PackageDependencyLoader.cs",
				"src/Cvolo.Packaging/ProjectReferenceArtifactLoader.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs"
			],
			"May package consumers read source fallback paths instead of verified artifacts?",
			"UsesSourceFallback -> verified package artifacts -> shared session"));
		builders.Add(AdapterRow(
			"LegacyPublicationMode",
			"Package publication compatibility mode",
			"Legacy publication mode remains a temporary package adapter until fresh verified publication is mandatory.",
			"Fresh verified package publication mode",
			MirRetirementGate.Package,
			"LegacyPublicationMode",
			[
				"src/Cvolo.Packaging/PackPipeline.cs",
				"src/Cvolo.Packaging/PackageApiTargetLayout.cs"
			],
			"Which package publication mode is authoritative?",
			"LegacyPublicationMode -> fresh verified package publication"));
		builders.Add(AdapterRow(
			"ResolvedPackageSelection",
			"Package selection compatibility result",
			"Resolved package selection still records source fallback and artifact selection outside a verified publication receipt.",
			"Verified package artifact selection bound to target and revision",
			MirRetirementGate.Package,
			"ResolvedPackageSelection",
			[
				"src/Cvolo.Packaging/ResolvedPackageSelection.cs",
				"src/Cvolo.Packaging/PackageDependencyLoader.cs"
			],
			"Which package artifact selection facts are authoritative for a target?",
			"ResolvedPackageSelection -> verified package artifact selection"));
		builders.Add(AdapterRow(
			"PackageTemplateSource",
			"Package template source compatibility path",
			"Package template source materialization remains an adapter until template closure is emitted from verified package inputs.",
			"Verified package template closure metadata",
			MirRetirementGate.Package,
			"PackageTemplateSource",
			[
				"src/Cvolo.Projects/ProjectUniverse.cs",
				"src/Cvolo.Packaging/ProjectReferenceArtifactLoader.cs",
				"src/Cvolo.Packaging/PackCompilation.cs",
				"src/Cvolo.Packaging/PackageTemplateSource.cs",
				"src/Cvolo.Packaging/PackageApiMetadata.cs",
				"src/Cvolo.Packaging/PackageDependencyLoader.cs"
			],
			"Where do package template declarations and metadata originate?",
			"PackageTemplateSource -> verified package template inputs"));
		builders.Add(AdapterRow(
			"PackCompilation.LegacyMetadataPublication",
			"Package metadata publication adapter",
			"Callable defaults, ABI contracts and defaultability certificates still use legacy package computation paths until verified publication replaces them.",
			"Verified package API metadata and target layout receipts",
			MirRetirementGate.Package,
			"PackCompilation.CaptureMetadata",
			[
				"src/Cvolo.Packaging/PackCompilation.cs",
				"src/Cvolo.Packaging/PackageApiMetadata.cs"
			],
			"Which package metadata computation is authoritative?",
			"PackCompilation metadata capture -> verified package API metadata"));
		builders.Add(AdapterRow(
			"ToolingInspectionConsumers",
			"Tooling inspection service consumers",
			"Tooling inspection services read binding context and lower per declaration until shared immutable publication queries own them.",
			"Shared immutable HIR/MIR publication query facts",
			MirRetirementGate.Tooling,
			"ToolingInspectionConsumers",
			[
				"src/Cvolo.Compiler.Tooling/Internal/CompletionService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/NavigationService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/SignatureHelpService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/SemanticTokenService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/MirDumpService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/HirDumpService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/ToolingCaptureService.cs"
			],
			"Which facts may tooling inspection consume without driving compilation?",
			"Tooling inspection -> shared immutable query snapshot",
			relatedSymbols:
			[
				"CompletionService",
				"NavigationService",
				"SignatureHelpService",
				"SemanticTokenService",
				"MirDumpService",
				"HirDumpService",
				"ToolingCaptureService"
			]));
		builders.Add(AdapterRow(
			"SourceSyntaxRewriters",
			"Source syntax rewriter compatibility path",
			"Source syntax rewriters still transform executable AST before binding until typed HIR lowering owns those projections.",
			"Typed HIR lowering over immutable syntax with no semantic AST rewrite authority",
			MirRetirementGate.Syntax,
			"SourceSyntaxRewriters",
			[
				"src/Cvolo.Syntax/Rewriters/DeferRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/StringInterpolationRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/OptionalSyntaxRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/ForeachLoweringRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/TryCatchRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/SelectedTryLowering.cs"
			],
			"Which phase owns syntax-level desugaring of executable constructs?",
			"SourceSyntaxRewriters -> typed HIR lowering -> verified MIR facts",
			relatedSymbols:
			[
				"DeferRewriter",
				"StringInterpolationRewriter",
				"OptionalSyntaxRewriter",
				"ForeachLoweringRewriter",
				"TryCatchRewriter",
				"SelectedTryLowering"
			]));
		builders.Add(AdapterRow(
			"CompilationService.RequiresLegacyCompatibility",
			"Shared compilation service migration adapter",
			"Unrepresented HIR/MIR revisions may reach the source emitter only behind this explicit compatibility status; it cannot authorize a verified module or proof.",
			"VerifiedModule-only admission for every required concrete body",
			MirRetirementGate.Cutover,
			"CompilationService.RequiresLegacyCompatibility",
			[
				"src/Cvolo.Analysis/Queries/CompilationService.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Packaging/PackCompilation.cs"
			],
			"Can a source revision without complete HIR/MIR facts use the source emitter as a verified result?",
			"CompilationService.RequiresLegacyCompatibility -> explicit compatibility status -> retired at verified-only cutover"));
	}

	/// <summary>
	/// Adds retained verification and emission mechanisms that remain the
	/// canonical engine implementation rather than compatibility adapters.
	/// </summary>
	private static void AddRetainedMechanismRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(RetainedRow(
			"MirCallEffects",
			"MIR effect analysis",
			"Revision-scoped call effect evidence supplied to the final proof.",
			"Revision-scoped MIR effect facts supplier",
			MirRetirementGate.Effects,
			"MirCallEffects",
			[
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/VerifiedModule.cs",
				"src/Cvolo.Analysis/PreparedCallableRevisions.cs",
				"src/Cvolo.Analysis/Passes/Validation/NoAliasAnalyzer.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirStructuralVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirSemanticVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirProof.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirCleanupActivationVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirCapturedLoanVerifier.cs",
				"src/Cvolo.Analysis/MIR/MirDump.cs",
				"src/Cvolo.Analysis/MIR/MirDropRecipes.cs",
				"src/Cvolo.Analysis/MIR/MirScalarModulePlan.cs",
				"src/Cvolo.Analysis/MIR/MirCleanupElaboration.cs",
				"src/Cvolo.Analysis/MIR/MirCallEffects.cs",
				"src/Cvolo.Analysis/Passes/Safety/BorrowTracker.cs",
				"src/Cvolo.Analysis/MIR/MirArrayStateFlow.cs",
				"src/Cvolo.Analysis/MIR/MirOwnershipFlowFacts.cs"
			],
			"Which revision-bound effect evidence is consumed by final proof?",
			"MirCallEffects -> revision-scoped MIR effect facts supplier"));
		builders.Add(RetainedRow(
			"MirDropRecipes",
			"MIR cleanup elaboration",
			"Canonical logical drop recipes consumed by cleanup elaboration.",
			"Canonical logical drop recipe engine",
			MirRetirementGate.Cleanup,
			"MirDropRecipes",
			[
				"src/Cvolo.Analysis/MIR/Verification/MirSemanticVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/MirDropRecipes.cs",
				"src/Cvolo.Analysis/MIR/MirArrayStateFlow.cs",
				"src/Cvolo.Analysis/MIR/Lowering/BodyLowerer.cs"
			],
			"Which logical drop recipe set is canonical for cleanup?",
			"MirDropRecipes -> retained cleanup elaboration mechanism"));
		builders.Add(RetainedRow(
			"MirCleanupElaboration",
			"MIR cleanup elaboration",
			"Inserted cleanup effects and receipt bound to the elaborated revision.",
			"Revision-scoped cleanup receipt",
			MirRetirementGate.Cleanup,
			"MirCleanupElaboration",
			[
				"src/Cvolo.Analysis/MIR/Verification/MirSemanticVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirProof.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/MirScalarModulePlan.cs",
				"src/Cvolo.Analysis/MIR/MirCleanupElaboration.cs",
				"src/Cvolo.Analysis/MIR/MirOwnershipFlowFacts.cs",
				"src/Cvolo.Analysis/MIR/MirReplacementTransaction.cs",
				"src/Cvolo.Analysis/MIR/Lowering/BodyLowerer.cs"
			],
			"How are cleanup effects inserted and bound to a graph revision?",
			"MirCleanupElaboration -> revision-scoped cleanup receipt"));
		builders.Add(RetainedRow(
			"MirScalarModulePlan",
			"Verified module admission",
			"Physical inventory that consumes the composed MIR proof and cleanup contract.",
			"Verified scalar module inventory",
			MirRetirementGate.Cutover,
			"MirScalarModulePlan",
			[
				"src/Cvolo.Analysis/VerifiedModuleBoundaries.cs",
				"src/Cvolo.Analysis/VerifiedModule.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/MirScalarBodyEmitter.cs",
				"src/Cvolo.Analysis/BodyGraphBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/MirScalarModulePlan.cs"
			],
			"Which physical inventory consumes the verified module proof?",
			"MirScalarModulePlan -> verified scalar module inventory"));
		builders.Add(RetainedRow(
			"MirScalarBodyEmitter",
			"LLVM backend",
			"Physical realization only; never selects source semantics or cleanup order.",
			"Physical scalar body realization",
			MirRetirementGate.Emission,
			"MirScalarBodyEmitter",
			[
				"src/Cvolo.Emitter.LLVM/CodeGenerator.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/MirScalarBodyEmitter.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"How is a verified scalar MIR body physically realized?",
			"MirScalarBodyEmitter -> physical realization of verified MIR only"));
	}

	/// <summary>
	/// Adds the pure syntax navigation index that remains non-competing with
	/// semantic HIR and MIR facts.
	/// </summary>
	private static void AddNonCompetingSyntaxRow(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(new MirRetirementLedgerEntry(
			"DeclarationIndex",
			"Pure syntax navigation index",
			MirRetirementDisposition.RetainedNonCompeting,
			"Pure syntax declaration navigation indexes declaration spelling and error attribute shapes only; it makes no callable, overload, overload-ranking, Result, payload, default or semantic decision.",
			"RETAINED pure syntax navigation; semantic declarations come from HIR/MIR facts",
			MirRetirementGate.Syntax,
			MirRetirementCutoverOwner.RetainedEngine,
			false,
			Producer: "Cvolo.Syntax.DeclarationIndex",
			Consumers: ["src/Cvolo.Syntax/DeclarationIndex.cs"],
			SemanticQuestion: "Where is a declaration name spelled in syntax for navigation?",
			HirMirMapping: "DeclarationIndex -> syntax spelling index only; non-competing with HIR declaration facts",
			VerificationBoundary: "PureSyntaxIndexesAreDocumentedAsNonCompeting and tooling syntax-only checks",
			Milestone: MirRetirementMilestone.None,
			TestsAndResults: "MirPipelineRetirementTests.PureSyntaxIndexesAreDocumentedAsNonCompeting",
			RemainingCallSites: "None; retained as a non-competing pure syntax navigation index.",
			RelatedSymbols: ["DeclarationIndex"]));
	}

	/// <summary>
	/// Creates a migration row for a helper replaced by the authoritative
	/// verified pipeline path.
	/// </summary>
	private static MirRetirementLedgerEntry MigratedRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.Migrated,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.LegacySourceRetirement,
			relatedSymbols);
	}

	/// <summary>
	/// Creates a row for accepted syntax diagnostic compatibility debt that is
	/// explicitly owned by the final cutover milestone.
	/// </summary>
	private static MirRetirementLedgerEntry CompatibilityDebtRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.AdapterTemporary,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.FinalAcceptance,
			relatedSymbols);
	}

	/// <summary>
	/// Creates a temporary adapter row that records its deferred compatibility
	/// cutover owner and remaining production call sites.
	/// </summary>
	private static MirRetirementLedgerEntry AdapterRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null,
		MirRetirementMilestone milestone = MirRetirementMilestone.LegacySourceRetirement)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.AdapterTemporary,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			milestone,
			relatedSymbols);
	}

	/// <summary>
	/// Creates a row for a canonical engine mechanism retained by the verified
	/// pipeline.
	/// </summary>
	private static MirRetirementLedgerEntry RetainedRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.RetainedMechanism,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.VerifiedBoundary,
			null);
	}

	/// <summary>
	/// Creates a normalized row with derived cutover ownership, remaining call
	/// sites and related-symbol metadata.
	/// </summary>
	private static MirRetirementLedgerEntry CreateRow(
		string helper,
		string owner,
		MirRetirementDisposition disposition,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		MirRetirementMilestone milestone,
		string[]? relatedSymbols)
	{
		var deferred = RequiresDeferredCutover(disposition);
		var cutoverOwner = deferred
			? MirRetirementCutoverOwner.DeferredCompatibilityCutover
			: MirRetirementCutoverOwner.RetainedEngine;
		return new MirRetirementLedgerEntry(
			helper,
			owner,
			disposition,
			contract,
			replacement,
			gate,
			cutoverOwner,
			deferred,
			Producer: producer,
			Consumers: [.. consumers],
			SemanticQuestion: question,
			HirMirMapping: mapping,
			VerificationBoundary: DefaultVerificationBoundary,
			Milestone: milestone,
			TestsAndResults: DefaultTests,
			RemainingCallSites: deferred
				? string.Join(", ", consumers)
				: "None; retained non-competing or retained engine mechanism.",
			RelatedSymbols: relatedSymbols is { Length: > 0 }
				? [.. relatedSymbols]
				: DefaultRelatedSymbols(helper));
	}

	/// <summary>
	/// Derives the tracked symbols for a qualified helper name from its full
	/// spelling and member components.
	/// </summary>
	private static ImmutableArray<string> DefaultRelatedSymbols(string helper)
	{
		var separator = helper.IndexOf('.', StringComparison.Ordinal);
		if (separator <= 0)
		{
			return [helper];
		}

		return
		[
			helper,
			helper[..separator],
			helper[(separator + 1)..]
		];
	}

	/// <summary>
	/// Confirms whether a disposition requires deferred compatibility cutover
	/// rather than retained engine ownership.
	/// </summary>
	private static bool RequiresDeferredCutover(MirRetirementDisposition disposition)
	{
		return disposition is MirRetirementDisposition.Retired
			or MirRetirementDisposition.AdapterTemporary
			or MirRetirementDisposition.NotMigrated;
	}

	/// <summary>
	/// Confirms that a named helper is recorded as retired rather than as an
	/// alternate authority.
	/// </summary>
	internal static bool IsRetired(string helper)
	{
		return Entries.Any(entry => entry.Helper == helper && entry.Disposition == MirRetirementDisposition.Retired);
	}

	/// <summary>
	/// Confirms that every ledger row has an owner, live consumers, explicit
	/// verification metadata and a replacement or retained-contract description.
	/// </summary>
	internal static bool IsComplete()
	{
		return Entries.Length > 0
			&& Entries.Select(entry => entry.Helper).Distinct(StringComparer.Ordinal).Count() == Entries.Length
			&& Entries.All(entry => !string.IsNullOrWhiteSpace(entry.Helper)
				&& !string.IsNullOrWhiteSpace(entry.Owner)
				&& !string.IsNullOrWhiteSpace(entry.Contract)
				&& !string.IsNullOrWhiteSpace(entry.Replacement)
				&& !string.IsNullOrWhiteSpace(entry.Producer)
				&& !string.IsNullOrWhiteSpace(entry.SemanticQuestion)
				&& !string.IsNullOrWhiteSpace(entry.HirMirMapping)
				&& !string.IsNullOrWhiteSpace(entry.VerificationBoundary)
				&& !string.IsNullOrWhiteSpace(entry.TestsAndResults)
				&& !string.IsNullOrWhiteSpace(entry.RemainingCallSites)
				&& !entry.Consumers.IsDefaultOrEmpty
				&& entry.Consumers.All(consumer => !string.IsNullOrWhiteSpace(consumer))
				&& !entry.RelatedSymbols.IsDefaultOrEmpty
				&& entry.RelatedSymbols.All(symbol => !string.IsNullOrWhiteSpace(symbol))
				&& Enum.IsDefined(entry.Disposition)
				&& Enum.IsDefined(entry.Gate)
				&& Enum.IsDefined(entry.CutoverOwner)
				&& Enum.IsDefined(entry.Milestone)
				&& (RequiresDeferredCutover(entry.Disposition)
					? entry.ReplacementRequired
						&& entry.CutoverOwner == MirRetirementCutoverOwner.DeferredCompatibilityCutover
						&& entry.Milestone != MirRetirementMilestone.None
					: !entry.ReplacementRequired
						&& entry.CutoverOwner == MirRetirementCutoverOwner.RetainedEngine));
	}

	/// <summary>
	/// Confirms that deferred compatibility authorities still require the
	/// explicit compatibility cutover owner rather than acting as retained
	/// engines.
	/// </summary>
	internal static bool DeferredAuthoritiesAwaitCutover()
	{
		var deferred = Entries
			.Where(entry => RequiresDeferredCutover(entry.Disposition))
			.ToArray();
		return deferred.Length > 0
			&& deferred.All(entry => entry.ReplacementRequired
				&& entry.CutoverOwner == MirRetirementCutoverOwner.DeferredCompatibilityCutover);
	}
}
