using System.Collections.Immutable;
using Cvolo.Analysis.Execution;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Declaration;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax;

namespace Cvolo.Analysis;

/// <summary>
/// Coordinates declaration binding, validation, analysis passes, and emission preparation.
/// </summary>
public sealed class Binder
{
	private readonly BindingContext _context;
	private bool _importsValidated;
	private bool _deferBoundaryPublication;
	private CompilationUnitSyntax[]? _loweredUnits;
	private CompilationUnitSyntax[]? _sourceUnits;
	private CompilationUnitSyntax[]? _boundUnits;

	/// <summary>
	/// Creates a standalone binder backed by an isolated compilation input domain.
	/// </summary>
	public Binder()
		: this(CompilationInputDomain.CreateStandaloneSnapshot())
	{
	}

	/// <summary>
	/// Creates a binder over the supplied query snapshot.
	/// </summary>
	internal Binder(QuerySnapshot queries)
	{
		_context = new BindingContext(queries);
	}

	/// <summary>
	/// Gets the binding context shared by the compiler passes.
	/// </summary>
	public BindingContext Context
	{
		get => _context;
	}

	/// <summary>
	/// Gets the diagnostic bag owned by the binding context.
	/// </summary>
	public DiagnosticBag Diagnostics
	{
		get => _context.Diagnostics;
	}

	/// <summary>
	/// Runs the current executable prebinding preparation once for all
	/// source consumers. External API units retain their original identity;
	/// rewritten source and package-template units retain their registered
	/// file context. Optional tracked units let the package adapter keep
	/// its export membership without moving package policy into binding.
	/// This is a compatibility preparation stage, not verified lowering.
	/// </summary>
	public List<CompilationUnitSyntax> PrepareExecutableSources(IReadOnlyList<CompilationUnitSyntax> units, ISyntaxParser parser, bool strictOption, ISet<CompilationUnitSyntax>? trackedUnits = null)
	{
		_context.EnableBoundTryExecution = true;

		return ExecutableSourceProjection.Prepare(units, parser, strictOption, _context, trackedUnits);
	}

	/// <summary>
	/// Performs the existing post-binding executable source expansion.
	/// All clients use the same selected call, constructor and try bindings
	/// and register every synthesized binary operation. External API units
	/// stay untouched; rewritten units retain their source registration
	/// and optional export membership. This remains an AST compatibility
	/// stage until verified MIR replaces executable source expansion.
	/// </summary>
	public List<CompilationUnitSyntax> LowerExecutableSources(IReadOnlyList<CompilationUnitSyntax> units, ISet<CompilationUnitSyntax>? trackedUnits = null)
	{
		var lowered = ExecutableSourceProjection.Lower(units, _context, trackedUnits);
		_sourceUnits = units.ToArray();
		_loweredUnits = lowered.ToArray();

		return lowered;
	}

	/// <summary>
	/// Prepares the current source adapter's executable product after
	/// binding, import validation and post-binding expansion. The check
	/// and emission clients consume the same independently checked heap
	/// plans. This is an intermediate compatibility boundary, not a
	/// VerifiedModule or a guarantee of complete MIR coverage.
	/// </summary>
	public PreparedExecutableCompilation PrepareEmission(IReadOnlyList<CompilationUnitSyntax> units, IReadOnlySet<string>? definedGlobalNames = null)
	{
		if (HasInvalidEmissionPreparation(units))
			throw new InvalidOperationException("Emission requires the successfully bound, lowered units of this compilation.");

		// HasInvalidEmissionPreparation returned false, so the prepared unit arrays are non-null.
		var sourceUnits = _sourceUnits!;
		var loweredUnits = _loweredUnits!;
		var inspection = new PreparedMirInspection(_context);
		var plans = _context.PrepareVerifiedHeapCleanupPlans(inspection);

		foreach (var declaration in _context.DirectHeapReturnPlans.Keys)
		{
			if (!plans.TryGetValue(declaration, out var plan) || plan.PartialTerminalReleases is not null)
				throw new InvalidOperationException($"Heap return selection for '{declaration.Name}' is missing its verified MIR projection.");
		}

		var inventory = _context.InspectExecutableBodies(sourceUnits, loweredUnits, inspection);
		var globals = _context.PrepareGlobalStorage(definedGlobalNames, sourceUnits, loweredUnits);
		var omittedDefinitions = new HashSet<TypeIdentity>();
		var referencedDefinitions = CollectReferencedDefinitions(inventory);
		var definitions = _context.PrepareFunctionBodies(units);
		var functions = definitions
			.Where(definition => !ShouldOmitDefinition(definition))
			.ToImmutableArray();
		var signatures = _context.PrepareFunctionSignatures(units)
			.Where(signature => signature.CallableIdentity is null || !omittedDefinitions.Contains(signature.CallableIdentity))
			.ToImmutableArray();
		var delegates = _context.PrepareDelegateDemand(inventory, inspection);
		var dependencies = _context.InspectExecutableDependencies(functions, signatures, inventory, globals, inspection);
		var coverage = PreparedModuleCoverage.Inspect(dependencies, functions, signatures, inventory, globals, inspection, _context.Target);
		BodyGraphBoundary.PublishExecutableBodies(_context, inspection, inventory);

		return new PreparedExecutableCompilation(units, _context, plans, inventory, globals, definedGlobalNames, functions, signatures, delegates, dependencies, coverage);

		// <summary>
		// Decides whether a prepared function body lacks verified executable evidence and can be omitted.
		// </summary>
		bool ShouldOmitDefinition(PreparedFunctionBody definition)
		{
			if (definition.EmissionName == "main" || definition.CallableIdentity is not { } identity)
				return false;

			var entry = inventory.FirstOrDefault(candidate => ReferenceEquals(candidate.Declaration, definition.Source));
			if (entry is { Hir: HirConcreteBody, Mir: MirLoweredBody })
				return false;

			var callable = definition.Source switch
			{
				FunctionDeclarationSyntax function => _context.DeclaredFunctionSymbols.GetValueOrDefault(function)
					?? _context.FindDeclaredExtensionSymbol(function),
				DestructorDeclarationSyntax destructor => _context.FindDeclaredDestructor(destructor),
				_ => definition.SelectedSymbol
			};
			if (callable?.IsExported == true || referencedDefinitions.Contains(identity))
				return false;

			omittedDefinitions.Add(identity);

			return true;
		}
	}

	/// <summary>
	/// Checks whether emission preparation has the bound, lowered, and registered units
	/// required to build a prepared executable compilation.
	/// </summary>
	private bool HasInvalidEmissionPreparation(IReadOnlyList<CompilationUnitSyntax> units)
	{
		if (!_importsValidated)
		{
			return true;
		}

		if (_context.Diagnostics.HasErrors)
		{
			return true;
		}

		if (_loweredUnits is null || _sourceUnits is null || _boundUnits is null)
		{
			return true;
		}

		if (!_sourceUnits.SequenceEqual(_boundUnits, ReferenceEqualityComparer.Instance))
		{
			return true;
		}

		if (!units.SequenceEqual(_loweredUnits, ReferenceEqualityComparer.Instance))
		{
			return true;
		}

		return units.Any(unit => !_context.FileContexts.ContainsKey(unit));
	}

	/// <summary>
	/// Collects every callable identity referenced by the represented HIR or
	/// MIR of the prepared inventory. A definition without a verified body is
	/// omitted only when no retained body can reach it; referenced helpers
	/// stay in the schedule so coverage reports their exact gap instead of a
	/// missing call target.
	/// </summary>
	private static HashSet<TypeIdentity> CollectReferencedDefinitions(ImmutableArray<PreparedBodyEntry> inventory)
	{
		var referenced = new HashSet<TypeIdentity>();

		foreach (var entry in inventory)
		{
			if (entry.Hir is HirConcreteBody concrete)
			{
				foreach (var operation in concrete.Body.Operations)
				{
					if (operation is HirCall call && call.Selection.Signature.Callable is { } callable)
					{
						referenced.Add(callable);
					}
				}
			}

			if (entry.Mir is MirLoweredBody lowered)
			{
				foreach (var dependency in PreparedDependencyGraph.CaptureRequests(lowered.Body))
				{
					referenced.Add(dependency.Target);
				}
			}
		}

		return referenced;
	}

	/// <summary>
	/// Selects the bodies actually emitted by a package before binding.
	/// Keep deferred sources in name/type analysis; do not grant them
	/// the stronger local implementation guarantees of this module.
	/// </summary>
	internal void ConfigurePackageDefinitionScope(IReadOnlyList<CompilationUnitSyntax> units, IReadOnlySet<CompilationUnitSyntax> definitions)
	{
		if (definitions.Any(unit => !units.Contains(unit) || _context.ExternalPackageUnits.Contains(unit)))
			throw new InvalidOperationException("Package definition scope contains a unit outside the local source universe.");

		_context.ConfigureDeferredImplementations(units.Where(unit => !definitions.Contains(unit)));
	}

	/// <summary>
	/// Binds declaration signatures, type layouts, and imports without running
	/// body validation, flow, safety, ownership, or body-graph publication.
	/// Tooling requests whose answer depends only on declaration facts (for
	/// example aggregate field-name completion) use this lighter path instead
	/// of eagerly analyzing every function body in a large document.
	/// </summary>
	internal void BindDeclarations(IReadOnlyList<CompilationUnitSyntax> units)
	{
		_context.SealDefinitionScope();
		BodyEnvironmentInputs.Prepare(_context, units);
		new DeclarationPass(_context).Process(units);
	}

	/// <summary>
	/// Binds the selected source environment and checks reconstructed
	/// callable ABI contracts against the imported producer evidence.
	/// Recovery and executable clients share this sequence; raw binding
	/// remains available for isolated semantic tests.
	/// </summary>
	public void BindAndValidateImports(IReadOnlyList<CompilationUnitSyntax> units, ICompilerObserver? observer = null, string? parentOperationId = null)
	{
		_deferBoundaryPublication = true;

		try
		{
			Bind(units, observer ?? NoopCompilerObserver.Instance, parentOperationId);
		}
		finally
		{
			_deferBoundaryPublication = false;
		}

		_context.ValidateImportedAbiContracts();
		_importsValidated = !_context.Diagnostics.HasErrors;
		_boundUnits = _importsValidated ? units.ToArray() : null;
		BodyGraphBoundary.PublishBoundBodies(_context);
	}

	/// <summary>
	/// Binds without observability (standalone compiler default; §30: disabled telemetry
	/// must not change compiler semantics).
	/// </summary>
	public void Bind(IReadOnlyList<CompilationUnitSyntax> units)
	{
		Bind(units, NoopCompilerObserver.Instance, parentOperationId: null);
	}

	/// <summary>
	/// Binds with observability: one <c>bind.pass</c> span per compiler pass, in pass
	/// order, parented to <paramref name="parentOperationId"/> when provided (§38).
	/// A throwing pass records its own faulted terminal and rethrows — semantics unchanged.
	/// </summary>
	public void Bind(IReadOnlyList<CompilationUnitSyntax> units, ICompilerObserver observer, string? parentOperationId = null)
	{
		ArgumentNullException.ThrowIfNull(observer);
		_importsValidated = false;
		_loweredUnits = null;
		_sourceUnits = null;
		_boundUnits = null;

		// Seal target and implementation scope before any pass can publish facts.
		_context.SealDefinitionScope();
		BodyEnvironmentInputs.Prepare(_context, units);

		// Pass 1: Gather all symbols (Cross-file visibility)
		RunPass("declaration", () => new DeclarationPass(_context).Process(units));

		// Pass 2: Check types, function bodies, and logic
		RunPass("validation", RunValidationPass);

		var graphFacts = new BindingOwnershipFlowFactsSource(_context);

		// Pass 3: Check logic flow before safety rules
		RunPass("flow", () => new FlowAnalysisPass(_context, graphFacts).Process(units));

		// Pass 4: Enforce Memory Safety (Borrow Checker, Moves, Lifetimes)
		RunPass("safety", () => new SafetyPass(_context, graphFacts).Process(units));

		// Pass 5: Bind flow-sensitive ownership decisions for replacement and partial-move cleanup
		RunPass("ownership", RunOwnershipPass);

		// Sealing after ownership publishes immutable snapshots consumed by boundary
		// publication, import validation, lowering, emission and tooling.
		_context.Facts.Freeze();

		if (!_deferBoundaryPublication)
		{
			BodyGraphBoundary.PublishBoundBodies(_context);
		}

		// <summary>
		// Runs one named binding pass inside an observer scope and records its terminal outcome.
		// </summary>
		void RunPass(string passName, Action run)
		{
			using var scope = observer.BeginOperation(new OperationStart
			{
				Event = "bind.pass.started",
				Stage = $"bind.pass.{passName}",
				Kind = CompilerEventKind.Phase,
				Detail = DiagnosticDetail.L1,
				ParentOperationId = parentOperationId,
				Attributes = [new KeyValuePair<string, string>("pass", passName)],
			});

			try
			{
				run();
			}
			catch (OperationCanceledException)
			{
				scope.Complete("cancelled", reason: "client_cancelled");

				throw;
			}
			catch (Exception)
			{
				// Honest faulted terminal; exception facts are recorded by the adapter's
				// analysis.faulted event. Never swallow or mask (§12).
				scope.Complete("faulted", reason: "exception");

				throw;
			}

			scope.Complete("success");
		}

		// <summary>
		// Runs validation, completes destructor child authority, and checks destructor depth when valid.
		// </summary>
		void RunValidationPass()
		{
			new ValidationPass(_context).Process(units);
			_context.CompleteDestructorChildAuthority();

			if (!_context.Diagnostics.HasErrors)
			{
				new DestructorValidator(_context).ValidateDepth(units, checkedBodies: true);
			}
		}

		// <summary>
		// Runs ownership analysis and publishes the ownership-dependent HIR and MIR facts.
		// </summary>
		void RunOwnershipPass()
		{
			new OwnershipPass(_context, graphFacts).Process(units);
			_context.PublishOwnedLocalHir();
			_context.PublishReadyGeneratedHir(ownershipReady: true);
			_context.PublishValidatedConstructorHir(ownershipReady: true);
			_context.RetryOwnedHeapReturnPlans();
			_context.FinalizeSourceHir(units);
			_context.FinalizeGeneratedHir();
			NoAliasAnalyzer.CompleteMir(_context);
		}
	}
}
