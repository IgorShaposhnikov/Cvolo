using System.Collections.Concurrent;
using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Explicit outcome of one semantic query result. Recovery and dependent facts
/// are never reported as executable success.
/// </summary>
public enum SemanticFactStatus
{
	/// <summary>
	/// The result is complete and authoritative for the exact snapshot.
	/// </summary>
	Available,

	/// <summary>
	/// The result is usable only as explicit diagnostic recovery.
	/// </summary>
	Recoverable,

	/// <summary>
	/// The result depends on template substitution before concrete use.
	/// </summary>
	Dependent,

	/// <summary>
	/// The result is unavailable and carries the explicit reason.
	/// </summary>
	Unavailable
}

/// <summary>
/// One immutable semantic query result with explicit availability status.
/// </summary>
public sealed record SemanticFact<T>(SemanticFactStatus Status, T? Value, string? Reason = null)
{
	/// <summary>
	/// Whether the result is complete and authoritative for the exact snapshot.
	/// </summary>
	public bool IsAvailable => Status == SemanticFactStatus.Available;

	/// <summary>
	/// Creates a complete available result.
	/// </summary>
	public static SemanticFact<T> Available(T value)
	{
		return new SemanticFact<T>(SemanticFactStatus.Available, value);
	}

	/// <summary>
	/// Creates an explicitly recoverable result.
	/// </summary>
	public static SemanticFact<T> Recoverable(T? value, string reason)
	{
		return new SemanticFact<T>(SemanticFactStatus.Recoverable, value, reason);
	}

	/// <summary>
	/// Creates an explicitly dependent result awaiting concrete substitution.
	/// </summary>
	public static SemanticFact<T> Dependent(T? value, string reason)
	{
		return new SemanticFact<T>(SemanticFactStatus.Dependent, value, reason);
	}

	/// <summary>
	/// Creates an unavailable result with the exact reason.
	/// </summary>
	public static SemanticFact<T> Unavailable(string reason)
	{
		return new SemanticFact<T>(SemanticFactStatus.Unavailable, default, reason);
	}
}

/// <summary>
/// Plain immutable metadata of a bound body available to managed consumers.
/// </summary>
public sealed record BoundBodyFact(string? OriginPath, bool HasBoundBody, bool HasMir)
{
	internal HirBodyResult? Result { get; init; }
}

/// <summary>
/// Plain immutable metadata of one lowered MIR body.
/// </summary>
public sealed record MirBodyFact(int BlockCount, int InstructionCount)
{
	internal MirBody? Graph { get; init; }
}

/// <summary>
/// Plain immutable metadata of one managed body analysis result.
/// </summary>
public sealed record BodyAnalysisFact(int DiagnosticCount, int ReadCount);

/// <summary>
/// Full semantic check result shared by check and compile clients. Every
/// executable input must obtain an admitted <see cref="VerifiedModule"/>;
/// a failed admission is reported as unavailable rather than falling back
/// to source emission.
/// </summary>
public sealed record CompilationCheckResult(
	SemanticFactStatus Status,
	bool Succeeded,
	bool UsesVerifiedModule,
	bool RequiresLegacyCompatibility,
	IReadOnlyList<Diagnostic> Diagnostics,
	string? Reason);

/// <summary>
/// Immutable semantic facts captured for one exact input/target/policy revision.
/// Completed values stay readable after the originating session is disposed.
/// </summary>
public sealed class SemanticSnapshot
{
	private readonly Dictionary<TypeIdentity, SemanticFact<TypeLayout>> _layouts;
	private readonly Dictionary<string, SemanticFact<AbiSignaturePlan>> _abiPlans;
	private readonly Dictionary<FunctionSymbol, SyntaxNode> _symbolDeclarations;

	/// <summary>
	/// Captures the immutable semantic facts published for one exact revision.
	/// </summary>
	internal SemanticSnapshot(CompilationSession session, TargetContext target, CompilationSessionPolicy policy, string revision,
		IReadOnlyList<Diagnostic> diagnostics, SemanticFact<IReadOnlyList<FunctionSymbol>> declarations,
		SemanticFact<IReadOnlyList<TypeSymbol>> types, Dictionary<SyntaxNode, HirBodyResult> boundBodies,
		Dictionary<SyntaxNode, MirBody> mirBodies, Dictionary<SyntaxNode, MirLoweringResult> mirResults,
		MirCallEffects? inspectionEffects, Func<SyntaxNode, InspectionMirEntry?>? inspectionProvider,
		Dictionary<SyntaxNode, BodyAnalysisFact> analyses,
		Dictionary<TypeIdentity, SemanticFact<TypeLayout>> layouts,
		Dictionary<string, SemanticFact<AbiSignaturePlan>> abiPlans,
		CompilationCheckResult check, SemanticFact<VerifiedModule> verification,
		Dictionary<FunctionSymbol, SyntaxNode> symbolDeclarations)
	{
		Session = session;
		Target = target;
		Policy = policy;
		Revision = revision;
		Diagnostics = diagnostics;
		Declarations = declarations;
		Types = types;
		_boundBodies = boundBodies;
		_mirBodies = mirBodies;
		_mirResults = mirResults;
		InspectionEffects = inspectionEffects;
		_inspectionProvider = inspectionProvider;
		_analyses = analyses;
		_layouts = layouts;
		_abiPlans = abiPlans;
		CheckResult = check;
		Verification = verification;
		_symbolDeclarations = symbolDeclarations;
	}

	/// <summary>
	/// Resolves the declaration node captured for one callable symbol.
	/// </summary>
	internal SyntaxNode? FindDeclaration(FunctionSymbol callable)
	{
		return _symbolDeclarations.TryGetValue(callable, out var declaration) ? declaration : null;
	}

	internal CompilationSession Session { get; }
	private readonly Dictionary<SyntaxNode, HirBodyResult> _boundBodies;
	private readonly Dictionary<SyntaxNode, MirBody> _mirBodies;
	private readonly Dictionary<SyntaxNode, MirLoweringResult> _mirResults;
	private readonly Func<SyntaxNode, InspectionMirEntry?>? _inspectionProvider;
	private readonly ConcurrentDictionary<SyntaxNode, InspectionMirEntry> _inspectionCache = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<SyntaxNode, BodyAnalysisFact> _analyses;

	/// <summary>
	/// One declaration-scoped managed MIR inspection result and the exact
	/// effect evidence used to lower it. The result is memoized only for this
	/// immutable snapshot; inspecting one declaration never lowers unrelated
	/// declarations in other documents.
	/// </summary>
	internal sealed record InspectionMirEntry(MirLoweringResult? Result, MirCallEffects? Effects);

	/// <summary>
	/// Shared effect environment captured with executable publication. For lazy
	/// inspection publications each declaration retains its own narrow effect
	/// evidence instead.
	/// </summary>
	internal MirCallEffects? InspectionEffects { get; }

	/// <summary>
	/// Number of declarations whose inspection MIR was actually lowered.
	/// </summary>
	internal int InspectionMirLoweringCount
	{
		get => _inspectionCache.Count(pair => pair.Value.Result is not null);
	}

	/// <summary>
	/// Returns the exact managed lowering result retained for one declaration.
	/// </summary>
	internal MirLoweringResult? GetInspectionMir(SyntaxNode declaration)
	{
		return GetInspectionMirEntry(declaration)?.Result;
	}

	/// <summary>
	/// Returns the effect evidence captured for one declaration's inspection lowering.
	/// </summary>
	internal MirCallEffects? GetInspectionEffects(SyntaxNode declaration)
	{
		return GetInspectionMirEntry(declaration)?.Effects;
	}

	/// <summary>
	/// Resolves the memoized inspection entry for one declaration, preferring an
	/// existing publication before invoking the lazy inspection provider.
	/// </summary>
	private InspectionMirEntry? GetInspectionMirEntry(SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(declaration);

		if (_mirResults.TryGetValue(declaration, out var result))
		{
			return new InspectionMirEntry(result, InspectionEffects);
		}

		if (_inspectionProvider is null)
		{
			return null;
		}

		return _inspectionCache.GetOrAdd(
			declaration,
			key => _inspectionProvider(key) ?? new InspectionMirEntry(null, null));
	}

	/// <summary>
	/// Exact target used to bind and verify this snapshot.
	/// </summary>
	public TargetContext Target { get; }

	/// <summary>
	/// Explicit language/project policy of this snapshot.
	/// </summary>
	public CompilationSessionPolicy Policy { get; }

	/// <summary>
	/// Stable closure identity of the exact inputs, target, and policy.
	/// </summary>
	public string Revision { get; }

	/// <summary>
	/// Binder diagnostics captured at publication.
	/// </summary>
	public IReadOnlyList<Diagnostic> Diagnostics { get; }

	/// <summary>
	/// Declaration facts for the snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<FunctionSymbol>> Declarations { get; }

	/// <summary>
	/// Canonical type facts known to the binding revision.
	/// </summary>
	public SemanticFact<IReadOnlyList<TypeSymbol>> Types { get; }

	/// <summary>
	/// Shared check result for check/compile parity.
	/// </summary>
	public CompilationCheckResult CheckResult { get; }

	/// <summary>
	/// Explicit verified executable result; never fabricated on failure.
	/// </summary>
	public SemanticFact<VerifiedModule> Verification { get; }

	/// <summary>
	/// Returns declaration facts for this immutable snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<FunctionSymbol>> GetDeclarations()
	{
		return Declarations;
	}

	/// <summary>
	/// Returns canonical type facts for this immutable snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<TypeSymbol>> GetTypeFacts()
	{
		return Types;
	}

	/// <summary>
	/// Returns the layout fact captured for one concrete type.
	/// </summary>
	public SemanticFact<TypeLayout> GetLayout(TypeSymbol type)
	{
		ArgumentNullException.ThrowIfNull(type);

		return _layouts.TryGetValue(type.Identity, out var layout)
			? layout
			: SemanticFact<TypeLayout>.Unavailable("Type has no captured layout fact.");
	}

	/// <summary>
	/// Returns a captured layout for one signature's ABI plan.
	/// </summary>
	public SemanticFact<AbiSignaturePlan> GetAbiPlan(FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(callable);

		var parameterTypes = callable.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();
		var kind = callable.IsNativeAbi || callable.IsExported ? AbiSignatureKind.Native : AbiSignatureKind.Internal;
		var key = BuildAbiKey(
			callable.ReturnType,
			parameterTypes,
			kind,
			callable.CallingConvention,
			callable.IsVariadic);

		return _abiPlans.TryGetValue(key, out var plan)
			? plan
			: SemanticFact<AbiSignaturePlan>.Unavailable("Callable signature has no captured ABI plan.");
	}

	/// <summary>
	/// Returns the explicit bound body result for one callable.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(callable);

		return FindDeclaration(callable) is { } declaration
			? GetBoundBody(declaration)
			: SemanticFact<BoundBodyFact>.Unavailable("Callable has no declaration in this snapshot.");
	}

	/// <summary>
	/// Returns the lowered MIR fact for one callable.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(callable);

		return FindDeclaration(callable) is { } declaration
			? GetMir(declaration)
			: SemanticFact<MirBodyFact>.Unavailable("Callable has no declaration in this snapshot.");
	}

	/// <summary>
	/// Returns the managed body analysis fact for one callable.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(callable);

		return FindDeclaration(callable) is { } declaration
			? GetAnalysis(declaration)
			: SemanticFact<BodyAnalysisFact>.Unavailable("Callable has no declaration in this snapshot.");
	}

	/// <summary>
	/// Returns the explicit bound body result for one declaration.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(declaration);

		if (!_boundBodies.TryGetValue(declaration, out var hir))
		{
			return SemanticFact<BoundBodyFact>.Unavailable("Declaration has no bound body result.");
		}

		return hir switch
		{
			HirConcreteBody concrete => SemanticFact<BoundBodyFact>.Available(new BoundBodyFact(
				concrete.Body.Root.Origin.FilePath, true, _mirBodies.ContainsKey(declaration))
			{
				Result = hir
			}),
			HirUnavailableBody unavailable when unavailable.Kind == HirUnavailableBodyKind.Recovery
				=> CreateRecoverableBodyFact(unavailable, hir),
			HirUnavailableBody unavailable when unavailable.Kind == HirUnavailableBodyKind.Dependent
				=> CreateDependentBodyFact(unavailable, hir),
			_ => SemanticFact<BoundBodyFact>.Unavailable("Body has no concrete HIR publication.")
		};
	}

	/// <summary>
	/// Returns the lowered MIR fact for one concrete declaration.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(declaration);

		if (!_mirBodies.TryGetValue(declaration, out var graph))
		{
			if (_inspectionProvider is null)
			{
				return SemanticFact<MirBodyFact>.Unavailable("Declaration has no lowered MIR body.");
			}

			var inspected = GetInspectionMir(declaration);
			if (inspected is not MirLoweredBody lowered)
			{
				return SemanticFact<MirBodyFact>.Unavailable("Declaration has no lowered MIR body.");
			}

			graph = lowered.Body;
		}

		var instructionCount = graph.Blocks.Sum(block => block.Instructions.Length);

		return SemanticFact<MirBodyFact>.Available(new MirBodyFact(graph.Blocks.Length, instructionCount) { Graph = graph });
	}

	/// <summary>
	/// Returns the managed flow/analysis fact for one declaration.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(declaration);

		return _analyses.TryGetValue(declaration, out var analysis)
			? SemanticFact<BodyAnalysisFact>.Available(analysis)
			: SemanticFact<BodyAnalysisFact>.Unavailable("Declaration has no completed managed analysis.");
	}

	/// <summary>
	/// Returns the shared full semantic check result.
	/// </summary>
	public CompilationCheckResult Check()
	{
		return CheckResult;
	}

	/// <summary>
	/// Returns the explicit verified executable result.
	/// </summary>
	public SemanticFact<VerifiedModule> VerifyExecutable()
	{
		return Verification;
	}

	/// <summary>
	/// Returns the verified module only when the exact snapshot verified.
	/// </summary>
	public SemanticFact<VerifiedModule> GetVerifiedModule()
	{
		return Verification;
	}

	/// <summary>
	/// Builds the canonical string key for one ABI signature request.
	/// </summary>
	internal static string BuildAbiKey(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind,
		string? convention, bool variadic)
	{
		return string.Join(
			"|",
			returnType.Identity.ToString(),
			string.Join(",", parameters.Select(parameter => parameter.Identity.ToString())),
			kind.ToString(),
			convention ?? string.Empty,
			variadic ? "1" : "0");
	}

	/// <summary>
	/// Creates the recoverable bound-body fact for a declaration whose HIR body is
	/// available only as explicit diagnostic recovery.
	/// </summary>
	private static SemanticFact<BoundBodyFact> CreateRecoverableBodyFact(HirUnavailableBody unavailable, HirBodyResult hir)
	{
		var message = "Body is available only as explicit diagnostic recovery.";
		var fact = new BoundBodyFact(unavailable.Origin.FilePath, false, false) { Result = hir };

		return SemanticFact<BoundBodyFact>.Recoverable(fact, message);
	}

	/// <summary>
	/// Creates the dependent bound-body fact for a declaration whose HIR body awaits
	/// concrete template substitution.
	/// </summary>
	private static SemanticFact<BoundBodyFact> CreateDependentBodyFact(HirUnavailableBody unavailable, HirBodyResult hir)
	{
		var message = "Body is a dependent template awaiting concrete substitution.";
		var fact = new BoundBodyFact(unavailable.Origin.FilePath, false, false) { Result = hir };

		return SemanticFact<BoundBodyFact>.Dependent(fact, message);
	}
}

/// <summary>
/// Authoritative shared managed compilation service. It owns one exact
/// input/target/policy revision, binder, query snapshot, executable preparation,
/// and the check/verification products consumed by CLI, packaging, tooling, and tests.
/// </summary>
public sealed partial class CompilationService : IDisposable
{
	private readonly CompilationSession _session;
	private readonly Binder _binder;
	private readonly bool _ownedSession;
	private readonly bool _adoptedSnapshot;
	private List<CompilationUnitSyntax>? _preparedUnits;
	private List<CompilationUnitSyntax>? _loweredUnits;
	private PreparedExecutableCompilation? _executable;
	private SemanticSnapshot? _lastSnapshot;
	private SemanticSnapshot? _inspectionSnapshot;

	/// <summary>
	/// Creates one session and binder through the shared managed input domain.
	/// </summary>
	public static CompilationService Create(TargetContext target, IEnumerable<CompilationSourceInput> sources,
		IEnumerable<CompilationPackageInput>? packages = null, CompilationSessionPolicy? policy = null,
		CompilationSession? previous = null, IReadOnlyDictionary<string, object?>? additionalInputs = null,
		ICompilerObserver? observer = null)
	{
		var session = CompilationSession.Create(target, sources, packages, policy, previous, additionalInputs, observer);

		return new CompilationService(session, session.CreateBinder(), ownedSession: true);
	}

	/// <summary>
	/// Attaches the service to an existing session and its single binder.
	/// </summary>
	internal static CompilationService Attach(CompilationSession session, Binder binder)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(binder);

		return new CompilationService(session, binder, ownedSession: false);
	}

	/// <summary>
	/// Adopts a workspace query snapshot for tooling analysis without constructing
	/// a binder directly.
	/// </summary>
	internal static CompilationService FromQuerySnapshot(QuerySnapshot snapshot, TargetContext target, CompilationSessionPolicy? policy = null)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(target);

		var session = CompilationSession.AttachSnapshot(snapshot, target, policy);

		return new CompilationService(session, session.CreateBinder(), ownedSession: false, adoptedSnapshot: true);
	}

	/// <summary>
	/// Initializes the service from an existing session and binder ownership flags.
	/// </summary>
	private CompilationService(CompilationSession session, Binder binder, bool ownedSession, bool adoptedSnapshot = false)
	{
		_session = session;
		_binder = binder;
		_session.AttachService(this);
		_ownedSession = ownedSession;
		_adoptedSnapshot = adoptedSnapshot;
	}

	/// <summary>
	/// The immutable input/target/policy session backing this service.
	/// </summary>
	public CompilationSession Session
	{
		get => _session;
	}

	/// <summary>
	/// The single managed binder bound to this service.
	/// </summary>
	public Binder Binder
	{
		get => _binder;
	}

	/// <summary>
	/// The managed binding context of this service.
	/// </summary>
	public BindingContext Context
	{
		get => _binder.Context;
	}

	/// <summary>
	/// Explicit target profile for this service revision.
	/// </summary>
	public TargetContext Target
	{
		get => _session.Target;
	}

	/// <summary>
	/// Checked FFI entry policy of the requested executable admission.
	/// </summary>
	public bool CheckedFfiBounds { get; set; }

	/// <summary>
	/// Whether the requested executable is a freestanding module.
	/// </summary>
	public bool Freestanding { get; set; }

	/// <summary>
	/// Stable closure identity of the exact input/target/policy revision.
	/// </summary>
	public string Revision
	{
		get => _session.Revision;
	}

	/// <summary>
	/// Diagnostics collected by the managed binder.
	/// </summary>
	public DiagnosticBag Diagnostics
	{
		get => _binder.Diagnostics;
	}

	/// <summary>
	/// Registers one parsed source unit and its file context.
	/// </summary>
	public void RegisterSourceUnit(CompilationUnitSyntax unit, CompilationContext context)
	{
		ArgumentNullException.ThrowIfNull(unit);
		ArgumentNullException.ThrowIfNull(context);

		Context.FileContexts[unit] = context;
	}

	/// <summary>
	/// Normalizes executable source units through the shared preparation stage.
	/// </summary>
	public List<CompilationUnitSyntax> PrepareExecutableSources(IReadOnlyList<CompilationUnitSyntax> units, ISyntaxParser parser,
		bool strictOption, ISet<CompilationUnitSyntax>? trackedUnits = null)
	{
		Context.StrictOption = strictOption;
		_preparedUnits = _binder.PrepareExecutableSources(units, parser, strictOption, trackedUnits);
		_loweredUnits = null;
		_executable = null;
		_lastSnapshot = null;
		_inspectionSnapshot = null;

		return _preparedUnits;
	}

	/// <summary>
	/// Binds declaration-level facts for a tooling request that does not need body analysis.
	/// </summary>
	public void BindDeclarations(IReadOnlyList<CompilationUnitSyntax> units)
	{
		_binder.BindDeclarations(units);
		_executable = null;
		_lastSnapshot = null;
		_inspectionSnapshot = null;
	}

	/// <summary>
	/// Binds the prepared units and validates imported contracts through the shared stage.
	/// </summary>
	public void BindAndValidateImports(IReadOnlyList<CompilationUnitSyntax> units, ICompilerObserver? observer = null, string? parentOperationId = null)
	{
		_binder.BindAndValidateImports(units, observer ?? NoopCompilerObserver.Instance, parentOperationId);
		_executable = null;
		_lastSnapshot = null;
		_inspectionSnapshot = null;
	}

	/// <summary>
	/// Lowers post-binding executable units through the shared stage.
	/// </summary>
	public List<CompilationUnitSyntax> LowerExecutableSources(IReadOnlyList<CompilationUnitSyntax> units, ISet<CompilationUnitSyntax>? trackedUnits = null)
	{
		_loweredUnits = _binder.LowerExecutableSources(units, trackedUnits);
		_executable = null;
		_lastSnapshot = null;
		_inspectionSnapshot = null;

		return _loweredUnits;
	}

	/// <summary>
	/// Prepares the checked executable compilation through the shared stage.
	/// </summary>
	public PreparedExecutableCompilation PrepareEmission(IReadOnlyList<CompilationUnitSyntax> units, IReadOnlySet<string>? definedGlobalNames = null)
	{
		_executable = _binder.PrepareEmission(units, definedGlobalNames);
		_lastSnapshot = null;
		_inspectionSnapshot = null;

		return _executable;
	}

	/// <summary>
	/// Exposes the currently prepared executable product, when one exists.
	/// </summary>
	internal PreparedExecutableCompilation? Executable
	{
		get => _executable;
	}

	/// <summary>
	/// Publishes immutable semantic facts for the current revision.
	/// </summary>
	public SemanticSnapshot PublishSnapshot()
	{
		return _lastSnapshot ??= BuildSnapshot(inspectionOnly: false);
	}

	/// <summary>
	/// Publishes immutable facts for tooling inspection, including explicit
	/// managed HIR/MIR outcomes without demanding a verified executable module.
	/// The produced snapshot and its dump evidence stay immutable for this revision.
	/// </summary>
	internal SemanticSnapshot PublishInspectionSnapshot()
	{
		return _inspectionSnapshot ??= BuildSnapshot(inspectionOnly: true);
	}

	/// <summary>
	/// Builds the immutable semantic snapshot for the current revision, including
	/// declarations, types, bodies, layouts, ABI plans, and verification facts.
	/// </summary>
	private SemanticSnapshot BuildSnapshot(bool inspectionOnly)
	{
		var context = _binder.Context;
		var revision = _session.Revision;
		var diagnostics = _binder.Diagnostics.Diagnostics.ToImmutableArray();
		var declarationValues = context.DeclaredFunctionSymbols.Values
			.Cast<FunctionSymbol>()
			.Distinct<FunctionSymbol>(ReferenceEqualityComparer.Instance)
			.ToImmutableArray();

		var hasErrors = diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		var declarations = hasErrors
			? SemanticFact<IReadOnlyList<FunctionSymbol>>.Recoverable(declarationValues, "Binding diagnostics require explicit source recovery.")
			: SemanticFact<IReadOnlyList<FunctionSymbol>>.Available(declarationValues);

		var typeValues = context.StructTypes.Values
			.Cast<TypeSymbol>()
			.Concat(context.UnionTypes.Values)
			.Concat(context.EnumTypes.Values)
			.Distinct<TypeSymbol>(ReferenceEqualityComparer.Instance)
			.ToImmutableArray();

		var types = hasErrors
			? SemanticFact<IReadOnlyList<TypeSymbol>>.Recoverable(typeValues, "Type facts are partial while binding diagnostics remain.")
			: SemanticFact<IReadOnlyList<TypeSymbol>>.Available(typeValues);

		var boundBodies = new Dictionary<SyntaxNode, HirBodyResult>(ReferenceEqualityComparer.Instance);
		var analyses = new Dictionary<SyntaxNode, BodyAnalysisFact>(ReferenceEqualityComparer.Instance);

		if (_executable is not null)
		{
			foreach (var entry in _executable.Bodies)
			{
				if (entry.Hir is not null)
				{
					boundBodies[entry.Declaration] = entry.Hir;
				}

				if (entry.Declaration is not FunctionDeclarationSyntax function)
				{
					continue;
				}

				var flow = context.GetBodyFlowAnalysis(function);
				if (flow is null)
				{
					continue;
				}

				analyses[entry.Declaration] = new BodyAnalysisFact(flow.Diagnostics.Count, flow.Reads.Count);
			}
		}

		foreach (var declaration in context.DeclaredFunctionSymbols.Keys)
		{
			if (context.GetHirBodyResult(declaration) is { } bodyResult)
			{
				boundBodies[declaration] = bodyResult;
			}

			if (declaration is not FunctionDeclarationSyntax function)
			{
				continue;
			}

			var flow = context.GetBodyFlowAnalysis(function);
			if (flow is null)
			{
				continue;
			}

			analyses[declaration] = new BodyAnalysisFact(flow.Diagnostics.Count, flow.Reads.Count);
		}

		var mirBodies = new Dictionary<SyntaxNode, MirBody>(ReferenceEqualityComparer.Instance);
		var mirResults = new Dictionary<SyntaxNode, MirLoweringResult>(ReferenceEqualityComparer.Instance);
		MirCallEffects? inspectionEffects = null;
		Func<SyntaxNode, SemanticSnapshot.InspectionMirEntry?>? inspectionProvider = null;

		if (_executable is not null)
		{
			foreach (var entry in _executable.Bodies)
			{
				if (entry.Mir is not { } mirResult)
				{
					continue;
				}

				mirResults[entry.Declaration] = mirResult;

				if (mirResult is MirLoweredBody lowered)
				{
					mirBodies[entry.Declaration] = lowered.Body;
				}
			}
		}
		else if (inspectionOnly && boundBodies.Count > 0)
		{
			// Managed inspection lowers declarations on demand using narrow
			// file-scoped effect evidence; inspecting one document never lowers
			// unrelated declarations in other documents.
			var effectsByFile = new ConcurrentDictionary<string, MirCallEffects>(StringComparer.Ordinal);
			inspectionProvider = declaration => LowerInspectionDeclaration(declaration, context, boundBodies, effectsByFile);
		}

		var layouts = new Dictionary<TypeIdentity, SemanticFact<TypeLayout>>();

		foreach (var type in typeValues)
		{
			layouts[type.Identity] = context.LayoutService.TryGetLayout(type, out var layout)
				? SemanticFact<TypeLayout>.Available(layout)
				: SemanticFact<TypeLayout>.Unavailable("Type layout is unavailable for the current target.");
		}

		var primitiveTypes = new TypeSymbol[]
		{
			TypeSymbol.Void, TypeSymbol.Bool, TypeSymbol.Char, TypeSymbol.NChar, TypeSymbol.Byte, TypeSymbol.SByte,
			TypeSymbol.Short, TypeSymbol.UShort, TypeSymbol.Int, TypeSymbol.UInt, TypeSymbol.Long,
			TypeSymbol.ULong, TypeSymbol.NInt, TypeSymbol.NUInt, TypeSymbol.Float, TypeSymbol.Double,
			TypeSymbol.String
		};

		foreach (var primitive in primitiveTypes)
		{
			if (layouts.ContainsKey(primitive.Identity))
			{
				continue;
			}

			layouts[primitive.Identity] = context.LayoutService.TryGetLayout(primitive, out var layout)
				? SemanticFact<TypeLayout>.Available(layout)
				: SemanticFact<TypeLayout>.Unavailable("Type layout is unavailable for the current target.");
		}

		var abiPlans = new Dictionary<string, SemanticFact<AbiSignaturePlan>>(StringComparer.Ordinal);

		foreach (var callable in declarationValues)
		{
			var kind = callable.IsNativeAbi || callable.IsExported ? AbiSignatureKind.Native : AbiSignatureKind.Internal;
			var parameterTypes = callable.Parameters
				.Select(parameter => parameter.Type)
				.ToArray();
			var key = SemanticSnapshot.BuildAbiKey(
				callable.ReturnType,
				parameterTypes,
				kind,
				callable.CallingConvention,
				callable.IsVariadic);
			if (abiPlans.ContainsKey(key))
			{
				continue;
			}

			var signatureAvailable = context.AbiPlans.TryGetSignature(
				callable.ReturnType,
				parameterTypes,
				kind,
				callable.CallingConvention,
				callable.IsVariadic,
				out var plan);

			abiPlans[key] = signatureAvailable
				? SemanticFact<AbiSignaturePlan>.Available(plan)
				: SemanticFact<AbiSignaturePlan>.Unavailable("Signature ABI is unavailable for the current target.");
		}

		var (check, verification) = EvaluateCheck(diagnostics, inspectionOnly);
		var symbolDeclarations = new Dictionary<FunctionSymbol, SyntaxNode>(ReferenceEqualityComparer.Instance);

		foreach (var (declaration, symbol) in context.DeclaredFunctionSymbols)
		{
			symbolDeclarations[symbol] = declaration;
		}

		return new SemanticSnapshot(
			_session,
			Target,
			_session.Policy,
			revision,
			diagnostics,
			declarations,
			types,
			boundBodies,
			mirBodies,
			mirResults,
			inspectionEffects,
			inspectionProvider,
			analyses,
			layouts,
			abiPlans,
			check,
			verification,
			symbolDeclarations);
	}

	/// <summary>
	/// Lowers one declaration on demand for tooling inspection using the effect
	/// evidence cached for its file.
	/// </summary>
	private static SemanticSnapshot.InspectionMirEntry? LowerInspectionDeclaration(SyntaxNode declaration,
		BindingContext context, IReadOnlyDictionary<SyntaxNode, HirBodyResult> boundBodies,
		ConcurrentDictionary<string, MirCallEffects> effectsByFile)
	{
		if (!boundBodies.TryGetValue(declaration, out var hirResult))
		{
			return null;
		}

		var filePath = BodyFilePath(hirResult) ?? string.Empty;
		var effects = effectsByFile.GetOrAdd(filePath, path => AnalyzeInspectionEffects(context, path));
		MirLoweringResult lowered = hirResult switch
		{
			HirConcreteBody concrete => MirLowerer.Lower(concrete, effects),
			HirUnavailableBody unavailable => new MirUnavailableBody(
				MirUnavailableKind.UnavailableHir, unavailable.Origin, unavailable.Kind.ToString(), unavailable),
			_ => new MirUnavailableBody(MirUnavailableKind.UnavailableHir, default!, "Missing HIR publication.")
		};

		return new SemanticSnapshot.InspectionMirEntry(lowered, effects);
	}

	/// <summary>
	/// Analyzes the shared call effects for all published function declarations in
	/// one source file so inspection lowering reuses narrow file-scoped evidence.
	/// </summary>
	private static MirCallEffects AnalyzeInspectionEffects(BindingContext context, string filePath)
	{
		var declarations = context.GetPublishedFunctionDeclarations()
			.Where(function => string.Equals(BodyFilePath(context.GetHirBodyResult(function)), filePath, StringComparison.Ordinal))
			.ToArray();

		return MirCallEffects.Analyze(context, declarations.Length == 0 ? null : declarations);
	}

	/// <summary>
	/// Resolves the source file path carried by a published HIR body result.
	/// </summary>
	private static string? BodyFilePath(HirBodyResult? result)
	{
		return result switch
		{
			HirConcreteBody concrete => concrete.Body.Root.Origin.FilePath,
			HirUnavailableBody unavailable => unavailable.Origin.FilePath,
			_ => null
		};
	}

	/// <summary>
	/// Evaluates the shared check result and executable admission for one snapshot,
	/// reporting failed admission as unavailable rather than falling back to emission.
	/// </summary>
	private (CompilationCheckResult Check, SemanticFact<VerifiedModule> Verification) EvaluateCheck(ImmutableArray<Diagnostic> diagnostics, bool inspectionOnly = false)
	{
		if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
		{
			var reason = "Semantic binding diagnostics contain errors.";
			var check = new CompilationCheckResult(SemanticFactStatus.Recoverable, false, false, false, diagnostics, reason);

			return (check, SemanticFact<VerifiedModule>.Unavailable(reason));
		}

		if (_executable is null)
		{
			var reason = inspectionOnly
				? "Managed inspection snapshot has not admitted an executable module."
				: "Executable preparation has not completed for this revision.";
			var check = new CompilationCheckResult(SemanticFactStatus.Unavailable, false, false, false, diagnostics, reason);

			return (check, SemanticFact<VerifiedModule>.Unavailable(reason));
		}

		try
		{
			var verified = _executable.GetVerifiedModule(CheckedFfiBounds);

			if (Freestanding)
			{
				verified.ValidateFreestanding();
			}

			var check = new CompilationCheckResult(SemanticFactStatus.Available, true, true, false, diagnostics, null);

			return (check, SemanticFact<VerifiedModule>.Available(verified));
		}
		catch (InvalidOperationException ex)
		{
			var reason = $"Executable verification failed: {ex.Message}";
			var failed = new CompilationCheckResult(SemanticFactStatus.Unavailable, false, false, false, diagnostics, reason);

			return (failed, SemanticFact<VerifiedModule>.Unavailable(reason));
		}
	}

	/// <summary>
	/// Returns declaration facts for a published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<FunctionSymbol>> GetDeclarations(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetDeclarations();
	}

	/// <summary>
	/// Returns canonical type facts for a published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<TypeSymbol>> GetTypeFacts(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetTypeFacts();
	}

	/// <summary>
	/// Returns the captured layout for one type.
	/// </summary>
	public SemanticFact<TypeLayout> GetLayout(SemanticSnapshot snapshot, TypeSymbol type)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetLayout(type);
	}

	/// <summary>
	/// Returns the captured ABI plan for one callable signature.
	/// </summary>
	public SemanticFact<AbiSignaturePlan> GetAbiPlan(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetAbiPlan(callable);
	}

	/// <summary>
	/// Returns the explicit bound body result for one callable.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(callable);

		var declaration = snapshot.FindDeclaration(callable);
		if (declaration is null)
		{
			return SemanticFact<BoundBodyFact>.Unavailable("Callable has no declaration in this snapshot.");
		}

		return snapshot.GetBoundBody(declaration);
	}

	/// <summary>
	/// Returns the lowered MIR fact for one callable.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(callable);

		var declaration = snapshot.FindDeclaration(callable);
		if (declaration is null)
		{
			return SemanticFact<MirBodyFact>.Unavailable("Callable has no declaration in this snapshot.");
		}

		return snapshot.GetMir(declaration);
	}

	/// <summary>
	/// Returns the managed body analysis fact for one callable.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(callable);

		var declaration = snapshot.FindDeclaration(callable);
		if (declaration is null)
		{
			return SemanticFact<BodyAnalysisFact>.Unavailable("Callable has no declaration in this snapshot.");
		}

		return snapshot.GetAnalysis(declaration);
	}

	/// <summary>
	/// Returns the explicit bound body result for one declaration.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(SemanticSnapshot snapshot, SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetBoundBody(declaration);
	}

	/// <summary>
	/// Returns the lowered MIR fact for one declaration.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(SemanticSnapshot snapshot, SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetMir(declaration);
	}

	/// <summary>
	/// Returns the managed body analysis fact for one declaration.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(SemanticSnapshot snapshot, SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetAnalysis(declaration);
	}

	/// <summary>
	/// Runs and returns the shared full semantic check for this revision.
	/// </summary>
	public CompilationCheckResult Check(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.Check();
	}

	/// <summary>
	/// Returns the explicit verified executable result for this revision.
	/// </summary>
	public SemanticFact<VerifiedModule> VerifyExecutable(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.VerifyExecutable();
	}

	/// <summary>
	/// Returns the verified module only when the exact revision verified.
	/// </summary>
	public SemanticFact<VerifiedModule> GetVerifiedModule(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetVerifiedModule();
	}

	/// <summary>
	/// Returns diagnostics accumulated by the binder.
	/// </summary>
	public DiagnosticBag GetDiagnostics()
	{
		return _binder.Diagnostics;
	}

	/// <summary>
	/// Returns declaration facts for the latest published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<FunctionSymbol>> GetDeclarations()
	{
		return PublishSnapshot().GetDeclarations();
	}

	/// <summary>
	/// Returns canonical type facts for the latest published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<TypeSymbol>> GetTypeFacts()
	{
		return PublishSnapshot().GetTypeFacts();
	}

	/// <summary>
	/// Returns the captured layout for one type in the latest published snapshot.
	/// </summary>
	public SemanticFact<TypeLayout> GetLayout(TypeSymbol type)
	{
		return PublishSnapshot().GetLayout(type);
	}

	/// <summary>
	/// Returns the captured ABI plan for one callable in the latest published snapshot.
	/// </summary>
	public SemanticFact<AbiSignaturePlan> GetAbiPlan(FunctionSymbol callable)
	{
		return PublishSnapshot().GetAbiPlan(callable);
	}

	/// <summary>
	/// Returns the explicit bound body result for one declaration.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(SyntaxNode declaration)
	{
		return PublishSnapshot().GetBoundBody(declaration);
	}

	/// <summary>
	/// Returns the lowered MIR fact for one declaration.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(SyntaxNode declaration)
	{
		return PublishSnapshot().GetMir(declaration);
	}

	/// <summary>
	/// Returns the managed body analysis fact for one declaration.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(SyntaxNode declaration)
	{
		return PublishSnapshot().GetAnalysis(declaration);
	}

	/// <summary>
	/// Runs the shared full semantic check for the latest snapshot.
	/// </summary>
	public CompilationCheckResult Check()
	{
		return PublishSnapshot().Check();
	}

	/// <summary>
	/// Returns the explicit verified executable result for the latest snapshot.
	/// </summary>
	public SemanticFact<VerifiedModule> VerifyExecutable()
	{
		return PublishSnapshot().VerifyExecutable();
	}

	/// <summary>
	/// Returns the verified module only when the latest snapshot verified.
	/// </summary>
	public SemanticFact<VerifiedModule> GetVerifiedModule()
	{
		return PublishSnapshot().GetVerifiedModule();
	}

	/// <summary>
	/// Creates a binder session for the same immutable workspace snapshot.
	/// </summary>
	internal Binder CreateBinderForCurrentSnapshot()
	{
		return _session.CreateBinder();
	}

	/// <summary>
	/// Reports whether this service adopted a query snapshot owned by another boundary.
	/// </summary>
	internal bool AdoptedSnapshot
	{
		get => _adoptedSnapshot;
	}

	/// <summary>
	/// Disposes the owned session snapshot; adopted workspace snapshots remain caller-owned.
	/// </summary>
	public void Dispose()
	{
		if (_ownedSession && !_adoptedSnapshot)
		{
			_session.Dispose();
		}
	}
}
