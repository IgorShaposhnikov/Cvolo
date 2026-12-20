using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Declaration;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax;
using Cvolo.Syntax.Rewriters;

namespace Cvolo.Analysis;

public sealed class Binder
{
	private readonly BindingContext _context;
	private bool _importsValidated;
	private bool _deferBoundaryPublication;
	private CompilationUnitSyntax[]? _loweredUnits;
	private CompilationUnitSyntax[]? _sourceUnits;
	private CompilationUnitSyntax[]? _boundUnits;

	public Binder()
		: this(CompilationInputDomain.CreateStandaloneSnapshot())
	{
	}

	internal Binder(QuerySnapshot queries)
	{
		_context = new BindingContext(queries);
	}

	public BindingContext Context => _context;

	public DiagnosticBag Diagnostics => _context.Diagnostics;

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
		var declarations = DeclarationIndex.Build(units);
		var prepared = new List<CompilationUnitSyntax>(units.Count);
		foreach (var unit in units)
		{
			if (_context.ExternalPackageUnits.Contains(unit))
			{
				prepared.Add(unit);
				continue;
			}

			var rewritten = unit;
			if (_context.FileContexts.TryGetValue(unit, out var file))
			{
				rewritten = (CompilationUnitSyntax)new TryCatchRewriter(Diagnostics, file, declarations, preserveBoundTry: true).Rewrite(rewritten);
				rewritten = (CompilationUnitSyntax)new DeferRewriter(Diagnostics, file).Rewrite(rewritten);
			}

			rewritten = (CompilationUnitSyntax)new StringInterpolationRewriter(parser).Rewrite(rewritten);
			if (_context.FileContexts.TryGetValue(unit, out file))
			{
				rewritten = (CompilationUnitSyntax)new OptionalSyntaxRewriter(strictOption, Diagnostics, file).Rewrite(rewritten);
				_context.FileContexts[rewritten] = file;
				if (!ReferenceEquals(rewritten, unit))
					_context.FileContexts.Remove(unit);
			}

			if (trackedUnits?.Remove(unit) == true)
				trackedUnits.Add(rewritten);

			if (_context.PackageTemplateUnits.Remove(unit))
				_context.PackageTemplateUnits.Add(rewritten);

			prepared.Add(rewritten);
		}

		return prepared;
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
		var rewriter = new ForeachLoweringRewriter(binary =>
			_context.RegisterCompilerGeneratedBinaryExpression(binary, TypeSymbol.Int, TypeSymbol.Int),
			_context.TransferLoweredCallableBinding, _context.TransferLoweredConstructorBinding, _context.GetExecutableTry, _context.GetExecutableCatchStatements, _context.RecordExecutionDeclaration);
		var lowered = new List<CompilationUnitSyntax>(units.Count);
		foreach (var unit in units)
		{
			if (_context.ExternalPackageUnits.Contains(unit))
			{
				lowered.Add(unit);
				continue;
			}

			var expanded = (CompilationUnitSyntax)rewriter.Rewrite(unit);
			if (_context.FileContexts.TryGetValue(unit, out var file))
			{
				// Bound declarations, specialization origins and HIR continue to
				// refer to the checked source unit. Keep its exact registration
				// alongside the compatibility execution view.
				_context.FileContexts[expanded] = file;
			}

			if (trackedUnits?.Remove(unit) == true)
				trackedUnits.Add(expanded);

			if (_context.PackageTemplateUnits.Remove(unit))
				_context.PackageTemplateUnits.Add(expanded);

			lowered.Add(expanded);
		}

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
		if (!_importsValidated || _context.Diagnostics.HasErrors || _loweredUnits is null || _sourceUnits is null || _boundUnits is null
			|| !_sourceUnits.SequenceEqual(_boundUnits, ReferenceEqualityComparer.Instance)
			|| !units.SequenceEqual(_loweredUnits, ReferenceEqualityComparer.Instance)
			|| units.Any(unit => !_context.FileContexts.ContainsKey(unit)))
			throw new InvalidOperationException("Emission requires the successfully bound, lowered units of this compilation.");

		var inspection = new PreparedMirInspection(_context);
		var plans = _context.PrepareVerifiedHeapCleanupPlans(inspection);
		foreach (var declaration in _context.DirectHeapReturnPlans.Keys)
		{
			if (!plans.TryGetValue(declaration, out var plan) || plan.PartialTerminalReleases is not null)
				throw new InvalidOperationException($"Heap return selection for '{declaration.Name}' is missing its verified MIR projection.");
		}

		var inventory = _context.InspectExecutableBodies(_sourceUnits, _loweredUnits, inspection);
		var globals = _context.PrepareGlobalStorage(definedGlobalNames, _sourceUnits, _loweredUnits);
		var functions = _context.PrepareFunctionBodies(units);
		var signatures = _context.PrepareFunctionSignatures(units);
		var delegates = _context.PrepareDelegateDemand(inventory, inspection);
		var dependencies = _context.InspectExecutableDependencies(functions, signatures, inventory, globals, inspection);
		var coverage = PreparedModuleCoverage.Inspect(dependencies, functions, signatures, inventory, globals, inspection, _context.Target);
		BodyGraphBoundary.PublishExecutableBodies(_context, inspection, inventory);
		return new PreparedExecutableCompilation(units, _context, plans, inventory, globals, definedGlobalNames, functions, signatures, delegates, dependencies, coverage);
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
		=> Bind(units, NoopCompilerObserver.Instance, parentOperationId: null);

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

		// Pass 1: Gather all symbols (Cross-file visibility)
		RunPass("declaration", () => new DeclarationPass(_context).Process(units));

		// Pass 2: Check types, function bodies, and logic
		RunPass("validation", () =>
		{
			new ValidationPass(_context).Process(units);
			_context.CompleteDestructorChildAuthority();
			if (!_context.Diagnostics.HasErrors)
				new DestructorValidator(_context).ValidateDepth(units, checkedBodies: true);
		});

		// Pass 3: Check logic flow before safety rules
		RunPass("flow", () => new FlowAnalysisPass(_context).Process(units));

		// Pass 4: Enforce Memory Safety (Borrow Checker, Moves, Lifetimes)
		RunPass("safety", () => new SafetyPass(_context).Process(units));

		// Pass 5: Bind flow-sensitive ownership decisions for replacement and partial-move cleanup
		RunPass("ownership", () =>
		{
			new OwnershipPass(_context).Process(units);
			_context.PublishOwnedLocalHir();
			_context.PublishReadyGeneratedHir(ownershipReady: true);
			_context.PublishValidatedConstructorHir(ownershipReady: true);
			_context.RetryOwnedHeapReturnPlans();
			_context.FinalizeSourceHir(units);
			_context.FinalizeGeneratedHir();
			NoAliasAnalyzer.CompleteMir(_context);
		});

		if (!_deferBoundaryPublication)
		{
			BodyGraphBoundary.PublishBoundBodies(_context);
		}
	}
}
