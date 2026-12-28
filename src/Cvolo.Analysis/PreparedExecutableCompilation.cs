using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Intermediate managed product of the current executable source
/// adapter. Only the binder constructs it after import validation and
/// checked heap projection. Unit order and plan membership are frozen;
/// the existing mutable binding context remains a temporary dependency.
/// This is deliberately not the final immutable VerifiedModule proof.
/// </summary>
public sealed class PreparedExecutableCompilation
{
	private readonly ImmutableHashSet<CompilationUnitSyntax> _externalUnits;
	private readonly ImmutableArray<SyntaxNode> _generatedDeclarations;
	private readonly ImmutableArray<CompilationContext> _unitContexts;
	private readonly ImmutableDictionary<CompilationUnitSyntax, CompilationContext> _sdkContexts;
	private readonly ImmutableDictionary<CompilationContext, SourceOrigin> _sourceOrigins;
	private readonly ImmutableHashSet<string>? _definedGlobalNames;
	private readonly PreparedCallableRevisions _callableRevisions;
	private readonly BindingContext.PreparedImportContracts _imports;
	private readonly ImmutableDictionary<TypeSymbol, (DefaultabilityState State, string? Reason)> _publicationDefaults;
	private readonly ImmutableHashSet<string> _compileTimeOnlyBuiltinTypes;
	private readonly object _verifiedModuleSync = new();
	private VerifiedModule? _uncheckedVerifiedModule;
	private VerifiedModule? _checkedVerifiedModule;

	/// <summary>
	/// Captures the prepared executable demand, physical contracts and
	/// verification inputs for one bound compilation universe.
	/// </summary>
	internal PreparedExecutableCompilation(IReadOnlyList<CompilationUnitSyntax> units, BindingContext context,
		IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> heapCleanupPlans, ImmutableArray<PreparedBodyEntry> bodies,
		ImmutableArray<PreparedGlobalStorage> globals, IReadOnlySet<string>? definedGlobalNames, ImmutableArray<PreparedFunctionBody> functions, ImmutableArray<PreparedFunctionSignature> signatures, PreparedDelegateDemand delegates, PreparedDependencyGraph dependencies, PreparedModuleCoverage coverage)
	{
		Units = units.ToImmutableArray();
		Context = context;
		HeapCleanupPlans = heapCleanupPlans.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
		Bodies = bodies;
		Globals = globals;
		Functions = functions;
		Signatures = signatures;
		Delegates = delegates;
		Dependencies = dependencies;
		Coverage = coverage;
		Target = context.Target;
		NativeLibraries = context.NativeLibraries.Values.ToImmutableArray();
		_callableRevisions = context.CapturePreparedCallableRevisions(functions, signatures);
		_compileTimeOnlyBuiltinTypes = context.CompileTimeOnlyBuiltinTypes.ToImmutableHashSet(StringComparer.Ordinal);
		PhysicalContracts = new PreparedPhysicalContracts(context, coverage.CheckedGraphs, globals, _callableRevisions.EnumerateAbiPlans());
		_unitContexts = [.. Units.Select(unit => context.FileContexts[unit])];
		_definedGlobalNames = definedGlobalNames?.ToImmutableHashSet(StringComparer.Ordinal);
		// Package preparation has an explicit definition scope. Ordinary
		// compilation need not demand unrelated type-level certificates.
		_publicationDefaults = _definedGlobalNames is null
			? ImmutableDictionary<TypeSymbol, (DefaultabilityState State, string? Reason)>.Empty.WithComparers(ReferenceEqualityComparer.Instance)
			: PhysicalContracts.Structures
				.Cast<TypeSymbol>()
				.Concat(PhysicalContracts.Unions)
				.Distinct<TypeSymbol>(ReferenceEqualityComparer.Instance)
				.ToImmutableDictionary(
					type => type,
					type => CapturePublicationDefault(context, type),
					(IEqualityComparer<TypeSymbol>)ReferenceEqualityComparer.Instance);
		_externalUnits = context.ExternalPackageUnits.ToImmutableHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		_imports = context.CapturePreparedImports();
		SourceSnapshot = new PreparedExecutableSourceSnapshot(context, Units, functions, signatures, globals, dependencies);
		_sourceOrigins = context.FileContexts.Values
			.Distinct<CompilationContext>(ReferenceEqualityComparer.Instance)
			.ToImmutableDictionary(
				file => file,
				file => file.Origin,
				(IEqualityComparer<CompilationContext>)ReferenceEqualityComparer.Instance);
		_sdkContexts = _externalUnits
			.Where(unit => IsDeferredSdkContext(context, unit))
			.ToImmutableDictionary(
				unit => unit,
				unit => context.FileContexts[unit],
				(IEqualityComparer<CompilationUnitSyntax>)ReferenceEqualityComparer.Instance);
		VerifiedDemand = PreparedEmissionDemand.Capture(this, _sdkContexts.Keys);
		_generatedDeclarations =
		[
			.. context.MonomorphizedFunctionDecls.Cast<SyntaxNode>(),
			.. context.MonomorphizedExtensionDecls,
		];
	}

	/// <summary>
	/// Ordered executable source containers, including external API units.
	/// </summary>
	public ImmutableArray<CompilationUnitSyntax> Units { get; }

	/// <summary>
	/// Transitional source binding consumed by existing physical emitters.
	/// </summary>
	public BindingContext Context { get; }

	/// <summary>
	/// Exact immutable target of the binding universe.
	/// </summary>
	public TargetContext Target { get; }

	/// <summary>
	/// Indicates whether package preparation restricted the executable scope.
	/// </summary>
	internal bool HasDefinitionFilter => _definedGlobalNames is not null;

	/// <summary>
	/// Frozen package definition demand captured with this preparation.
	/// A null filter remains distinct from an empty definition set.
	/// </summary>
	internal ImmutableHashSet<string>? DefinedGlobalNames
	{
		get => _definedGlobalNames;
	}

	/// <summary>
	/// Strict declaration demand distinguishes unused SDK source declarations
	/// deferred to the application from archive-backed package interfaces.
	/// </summary>
	internal PreparedEmissionDemand VerifiedDemand { get; }

	/// <summary>
	/// Exact source registrations, definition scope and debug source facts.
	/// Native admission must not reread the current file map.
	/// </summary>
	internal PreparedExecutableSourceSnapshot SourceSnapshot { get; }

	/// <summary>
	/// The native-library requirements selected during binding. Final
	/// configuration resolves these names without reinterpreting source.
	/// </summary>
	internal ImmutableArray<NativeLibraryInfo> NativeLibraries { get; }

	/// <summary>
	/// Ordered static storage definitions and external declarations.
	/// The native emitter encodes these already selected plans.
	/// </summary>
	public ImmutableArray<PreparedGlobalStorage> Globals { get; }

	/// <summary>
	/// Ordered top-level body demand consumed by the source emitter.
	/// This does not yet enumerate backend-generated helper functions.
	/// </summary>
	public ImmutableArray<PreparedFunctionBody> Functions { get; }

	/// <summary>
	/// Ordered top-level native and managed signature requests, including
	/// declarations that do not require a local definition.
	/// </summary>
	public ImmutableArray<PreparedFunctionSignature> Signatures { get; }

	/// <summary>
	/// Bound closure formation and forwarding contracts, with independent
	/// MIR inspection of represented forwarding bodies.
	/// </summary>
	public PreparedDelegateDemand Delegates { get; }

	/// <summary>
	/// Represented dependency inventory with exact MIR references and
	/// explicit unresolved edges. Not the final executable proof.
	/// </summary>
	internal PreparedDependencyGraph Dependencies { get; }

	/// <summary>
	/// Exact strict-producer coverage and remaining represented closure
	/// obligations. Does not authorize final production emission.
	/// </summary>
	internal PreparedModuleCoverage Coverage { get; }

	/// <summary>
	/// Target-bound storage and generated callable transport receipts.
	/// Availability is tracked separately from strict graph inspection.
	/// </summary>
	internal PreparedPhysicalContracts PhysicalContracts { get; }

	/// <summary>
	/// Reads a captured concrete layout for the exact semantic symbol.
	/// Intended for physical consumers after ValidateForEmission.
	/// An absent receipt remains unavailable; it is not a verified fact.
	/// </summary>
	public bool TryGetPreparedLayout(TypeSymbol type, out TypeLayout layout)
	{
		return PhysicalContracts.TryGetLayout(type, out layout);
	}

	/// <summary>
	/// Reads the original authoritative struct plan without recomputing
	/// physical field order at the backend boundary.
	/// </summary>
	public bool TryGetPreparedStructPlan(StructTypeSymbol type, out StructLayoutPlan plan)
	{
		return PhysicalContracts.TryGetStructPlan(type, out plan);
	}

	/// <summary>
	/// Reads the captured logical field schedule, not the live symbol list.
	/// Field names and type references are immutable on each selected slot.
	/// </summary>
	internal bool TryGetPreparedStructFields(StructTypeSymbol type, out ImmutableArray<StructFieldSymbol> fields)
	{
		return PhysicalContracts.TryGetStructFields(type, out fields);
	}

	/// <summary>
	/// Reads the original union representation, including the selected
	/// alignment carrier and tag placement.
	/// </summary>
	public bool TryGetPreparedUnionPlan(UnionTypeSymbol type, out UnionLayoutPlan plan)
	{
		return PhysicalContracts.TryGetUnionPlan(type, out plan);
	}

	/// <summary>
	/// Resolves a union variant against the prepared declaration order.
	/// </summary>
	internal bool TryGetPreparedUnionVariantOrdinal(UnionTypeSymbol type, string name, out int ordinal)
	{
		return PhysicalContracts.TryGetUnionVariantOrdinal(type, name, out ordinal);
	}

	/// <summary>
	/// Reads a previously captured physical transport for exact semantic
	/// types, target, ABI family, convention and variadic policy. Sharing
	/// a transport never establishes callable or generated-body identity.
	/// Call only after ValidateForEmission.
	/// </summary>
	public bool TryGetPreparedAbi(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind,
		string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		return PhysicalContracts.TryGetAbi(returnType, parameters, kind, callingConvention, isVariadic, out plan);
	}

	/// <summary>
	/// Reads the exact captured ABI without resolving a source callable.
	/// </summary>
	internal bool TryGetPreparedCallableAbi(TypeIdentity identity, out AbiSignaturePlan plan)
	{
		return _callableRevisions.TryGetCallableAbi(identity, out plan);
	}

	/// <summary>
	/// Maps a pre-expansion public declaration to its frozen callable
	/// identity without asking the live binder to resolve it again.
	/// </summary>
	internal bool TryGetScheduledCallableIdentity(FunctionSymbol symbol, out TypeIdentity identity)
	{
		return _callableRevisions.TryGetScheduledCallableIdentity(symbol, out identity);
	}

	/// <summary>
	/// Package certificates are semantic query results in the same target
	/// preparation. Retain the existing producer structural default rule,
	/// not a new imported implementation proof or a physical zero rule.
	/// </summary>
	internal bool TryGetPublicationDefaultability(TypeSymbol type, out (DefaultabilityState State, string? Reason) fact)
	{
		return _publicationDefaults.TryGetValue(type, out fact);
	}

	/// <summary>
	/// Reads a captured ordinary parameter default for the exact declaration.
	/// </summary>
	internal bool TryGetPublicationDefaultArgument(FunctionSymbol symbol, int index, out BoundDefaultArgument? argument)
	{
		return _callableRevisions.TryGetDeclaredDefault(symbol, index, out argument);
	}

	/// <summary>
	/// Only final admission may combine captured declaration facts with
	/// the exact local body inventory. The resulting publication product
	/// does not retain the semantic preparation.
	/// </summary>
	internal VerifiedPublicationContracts CaptureVerifiedPublication(VerifiedModuleBoundaries boundaries)
	{
		return _callableRevisions.CapturePublication(boundaries, Target, _publicationDefaults);
	}

	/// <summary>
	/// Evaluates the producer structural defaultability rule for one captured type.
	/// </summary>
	private static (DefaultabilityState State, string? Reason) CapturePublicationDefault(BindingContext context, TypeSymbol type)
	{
		var plan = context.Defaultability.GetDefaultPlan(type, GeneralFormationContext.Instance, SafetyTier.Safe, isImportedType: null);

		return (plan.State, plan.Reason);
	}

	/// <summary>
	/// Reads the exact definition policy without consulting the current
	/// callable registry or re-inferring alias evidence in LLVM.
	/// </summary>
	internal bool TryGetPreparedDefinitionPolicy(TypeIdentity identity, AbiSignaturePlan abi, out PreparedDefinitionPolicy policy)
	{
		return _callableRevisions.TryGetDefinitionPolicy(identity, abi, out policy);
	}

	/// <summary>
	/// Reads frozen alias attributes for the exact scheduled symbol and
	/// definition/declaration demand, independently of shared ABI shape.
	/// This preserves existing explicit and inferred evidence boundaries.
	/// Call only after ValidateForEmission.
	/// </summary>
	public bool TryGetPreparedNoAlias(FunctionSymbol symbol, AbiSignaturePlan? nativeAbi, bool isDefinition, out IReadOnlyList<AbiNoAliasPlan> attributes)
	{
		return _callableRevisions.TryGetNoAlias(symbol, nativeAbi, isDefinition, out attributes);
	}

	/// <summary>
	/// Reads the generated ABI only for the exact defined global whose
	/// frozen forwarding graph has a strict proof in this module.
	/// Other global initializers cannot borrow that graph's transport.
	/// </summary>
	public bool TryGetStaticForwarderAbi(PreparedGlobalStorage global, out AbiSignaturePlan plan)
	{
		plan = null!;

		if (!global.DefinesStorage || !Globals.Any(candidate => ReferenceEquals(candidate, global)))
			return false;

		if (global.BoundInitializer is not { ForwardingBody: { } source } initializer)
			return false;

		var edges = Dependencies.StaticRelocations
			.Where(edge => edge.Kind == PreparedDependencyKind.StaticForwarder && ReferenceEquals(edge.StaticInitializer, initializer))
			.Take(2)
			.ToArray();
		if (edges.Length != 1)
			return false;

		if (edges[0].Resolution != PreparedDependencyResolution.LocalMir)
			return false;

		if (edges[0].Body is not { } graph)
			return false;

		if (!Coverage.Proofs.Any(proof => ReferenceEquals(proof.Graph, graph) && ReferenceEquals(proof.Source, source)))
			return false;

		if (!PhysicalContracts.GeneratedAbi.TryGetValue(graph, out var selected))
			return false;

		if (selected is null)
			return false;

		if (selected.Kind != AbiSignatureKind.SafeDelegateThunk)
			return false;

		plan = selected;

		return true;
	}

	/// <summary>
	/// The package definition filter is part of the prepared demand.
	/// A null filter is distinct from an empty package definition set.
	/// </summary>
	public void ValidateDefinitionFilter(IReadOnlySet<string>? definedGlobalNames)
	{
		if (!MatchesDefinitionFilter(definedGlobalNames))
			throw new InvalidOperationException("Prepared global definition demand differs from emission demand.");
	}

	/// <summary>
	/// Checks the prepared package definition filter against the requested filter.
	/// </summary>
	private bool MatchesDefinitionFilter(IReadOnlySet<string>? definedGlobalNames)
	{
		if (_definedGlobalNames is null)
			return definedGlobalNames is null;

		if (definedGlobalNames is null)
			return false;

		return _definedGlobalNames.SetEquals(definedGlobalNames);
	}

	/// <summary>
	/// Checked selections computed once at the managed preparation boundary.
	/// Missing ordinary or partial projections still have their existing
	/// explicitly temporary compatibility behavior.
	/// </summary>
	public IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> HeapCleanupPlans { get; }

	/// <summary>
	/// Exact source and generated body inspection for this preparation.
	/// An unavailable result is retained rather than counted as verified.
	/// </summary>
	internal ImmutableArray<PreparedBodyEntry> Bodies { get; }

	/// <summary>
	/// Requests strict executable admission for this exact preparation.
	/// A failed or cancelled request never publishes a capability.
	/// </summary>
	public VerifiedModule GetVerifiedModule(CancellationToken cancellationToken = default)
	{
		return GetVerifiedModule(checkedFfiBounds: false, cancellationToken: cancellationToken);
	}

	/// <summary>
	/// Requests strict admission with the existing checked native-entry
	/// policy. The resulting module cannot be emitted under another policy.
	/// </summary>
	public VerifiedModule GetVerifiedModule(bool checkedFfiBounds, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		Context.RejectSpecializationsWithFailedDependencies();
		Context.PromoteValidatedSpecializations();
		ValidateForEmission();

		lock (_verifiedModuleSync)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var cached = checkedFfiBounds ? _checkedVerifiedModule : _uncheckedVerifiedModule;
			if (cached is not null)
				return cached;

			var verified = VerifiedModule.Verify(this, checkedFfiBounds, cancellationToken);

			if (checkedFfiBounds)
			{
				_checkedVerifiedModule = verified;
			}
			else
			{
				_uncheckedVerifiedModule = verified;
			}

			return verified;
		}
	}

	/// <summary>
	/// Imported API units need a separate validated artifact boundary.
	/// Their presence must not silently become local source evidence.
	/// </summary>
	internal bool HasExternalUnits => !_externalUnits.IsEmpty;

	/// <summary>
	/// Reports whether an imported unit lacks SDK or package authorization.
	/// </summary>
	internal bool HasUnauthorizedExternalUnits
	{
		get => _externalUnits.Any(IsUnauthorizedExternalUnit);
	}

	/// <summary>
	/// Reads the package authorization for one exact external source unit.
	/// </summary>
	internal bool TryGetExternalPackageAuthorization(CompilationUnitSyntax? unit, out PackageArtifactAuthorization authorization)
	{
		authorization = null!;

		if (unit is null)
			return false;

		if (!_externalUnits.Contains(unit))
			return false;

		if (!_imports.TryGetAuthorization(unit, out authorization))
			return false;

		return _imports.AuthorizesPlainUnit(unit, PhysicalContracts);
	}

	/// <summary>
	/// A source body excluded before binding cannot be reintroduced as
	/// a verified local definition by changing only the emission filter.
	/// </summary>
	internal bool HasDeferredLocalDefinitions
	{
		get => Functions.Any(function => !SourceSnapshot.HasLocalImplementation(function.Unit));
	}

	/// <summary>
	/// SDK provenance is distinct from an archive producer. Deferred
	/// requirements and final local providers must use the same origin.
	/// </summary>
	internal bool TryGetSdkOrigin(CompilationUnitSyntax? unit, bool deferred, out SourceOrigin origin)
	{
		origin = default;

		if (unit is null)
			return false;

		if (deferred != _sdkContexts.ContainsKey(unit))
			return false;

		if (!SourceSnapshot.TryGetFile(unit, out var file))
			return false;

		if (!_sourceOrigins.TryGetValue(file, out origin))
			return false;

		if (origin is not (SourceOrigin.BaseSdk or SourceOrigin.SystemSdk))
			return false;

		if (_imports.HasProducerOwnership(file))
			return false;

		if (_imports.HasProducerOwnership(unit.Context))
			return false;

		return deferred || SourceSnapshot.HasLocalImplementation(unit);
	}

	/// <summary>
	/// Reads the package authorization for one exact imported callable.
	/// </summary>
	internal bool TryGetImportedCallableAuthorization(PreparedFunctionSignature signature, AbiSignaturePlan abi, out PackageArtifactAuthorization authorization)
	{
		authorization = null!;

		if (!signature.IsExternalDeclaration)
			return false;

		if (signature.Unit is not { } unit)
			return false;

		if (!_externalUnits.Contains(unit))
			return false;

		if (signature.Declaration is not FunctionDeclarationSyntax declaration)
			return false;

		return _imports.TryGetCallableAuthorization(unit, declaration, abi, out authorization);
	}

	/// <summary>
	/// Final linker selection must retain the same implementation bytes
	/// that were selected before semantic binding. This is not an effect proof.
	/// </summary>
	public void ValidatePackageImplementations(IEnumerable<PackageImplementationInput> implementations)
	{
		_imports.ValidateImplementations(implementations);
	}

	/// <summary>
	/// The archive publication and final link share the exact compiled
	/// dependency selection, rather than inferring it from source names.
	/// </summary>
	internal ImmutableArray<PackageImplementationInput> CaptureVerifiedPackageClosure()
	{
		return _imports.CaptureVerifiedClosure();
	}

	/// <summary>
	/// Publish the verified implementation and authorization inventory
	/// independently of the live binding context and source registrations.
	/// </summary>
	internal VerifiedPackageInputs CaptureVerifiedPackageInputs()
	{
		return _imports.CaptureVerifiedInputs();
	}

	/// <summary>
	/// Validates that freestanding package inputs carry complete evidence.
	/// </summary>
	internal void ValidateFreestandingPackages()
	{
		_imports.ValidateFreestanding();
	}

	/// <summary>
	/// A strict final link must preserve the exact archive receipts,
	/// in addition to the implementation byte identities.
	/// </summary>
	internal void ValidatePackageAuthorizations(IEnumerable<PackageArtifactAuthorization> authorizations)
	{
		_imports.ValidateAuthorizations(authorizations);
	}

	/// <summary>
	/// Rejects a product whose registered source containers were replaced
	/// or whose context has acquired errors. This does not constitute
	/// general mutation tracking of the legacy context.
	/// </summary>
	public void ValidateForEmission()
	{
		RequireCurrent(!Context.Diagnostics.HasErrors && ReferenceEquals(Target, Context.Target), "target or diagnostics");
		RequireCurrent(Enumerable.SequenceEqual<NativeLibraryInfo>(NativeLibraries, Context.NativeLibraries.Values), "native libraries");
		RequireCurrent(MatchesSelectedUnits(), "selected source units");
		RequireCurrent(_externalUnits.SetEquals(Context.ExternalPackageUnits) && _imports.MatchesCurrent(Context), "import boundaries");
		RequireCurrent(MatchesSourceRegistrationAndScope(Context), "source registration and definition scope");
		RequireCurrent(MatchesGlobalStorage(Context), "global storage");
		RequireCurrent(
			Enumerable.SequenceEqual<SyntaxNode>(
				_generatedDeclarations,
				Context.MonomorphizedFunctionDecls
					.Cast<SyntaxNode>()
					.Concat(Context.MonomorphizedExtensionDecls),
				ReferenceEqualityComparer.Instance),
			"generated declarations");
		RequireCurrent(!Bodies.Any(body => !body.MatchesCurrentPublication(Context)), "body publications");
		RequireCurrent(Delegates.MatchesCurrent(Context), "delegate selections");
		RequireCurrent(_callableRevisions.MatchesCurrent(Context), "callable revisions");
		RequireCurrent(PhysicalContracts.MatchesCurrent(Context), "physical type and ABI receipts");
		RequireCurrent(_compileTimeOnlyBuiltinTypes.SetEquals(Context.CompileTimeOnlyBuiltinTypes), "compile-time-only builtin policy");
		RequireCurrent(!_publicationDefaults.Any(pair => pair.Value != CapturePublicationDefault(Context, pair.Key)), "publication defaults");

		// <summary>
		// Throws when a prepared component no longer matches the current binding context.
		// </summary>
		static void RequireCurrent(bool matches, string component)
		{
			if (!matches)
			{
				var message = $"Prepared executable compilation no longer matches its binding context ({component}).";

				throw new InvalidOperationException(message);
			}
		}
	}

	/// <summary>
	/// Checks that selected source units still map to their captured file contexts.
	/// </summary>
	private bool MatchesSelectedUnits()
	{
		for (var index = 0; index < Units.Length; index++)
		{
			var unit = Units[index];
			if (!ReferenceEquals(Context.FileContexts.GetValueOrDefault(unit), _unitContexts[index]))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks captured source origins and deferred SDK context registrations
	/// against the current file map without rebuilding the preparation.
	/// </summary>
	private bool MatchesSourceRegistrationAndScope(BindingContext context)
	{
		if (!SourceSnapshot.MatchesCurrent(context))
			return false;

		if (_sourceOrigins.Any(pair => pair.Key.Origin != pair.Value))
			return false;

		return !_sdkContexts.Any(pair => !ReferenceEquals(context.FileContexts.GetValueOrDefault(pair.Key), pair.Value));
	}

	/// <summary>
	/// Checks that global storage definitions still match the live declarations.
	/// </summary>
	private bool MatchesGlobalStorage(BindingContext context)
	{
		if (Globals.Length != context.GlobalVariables.Count)
			return false;

		for (var index = 0; index < Globals.Length; index++)
		{
			var global = Globals[index];
			var current = context.GlobalVariables[index];
			if (!global.MatchesCurrent(current.Node, current.Symbol))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks whether an external unit escaped both SDK scope and package authorization.
	/// </summary>
	private bool IsUnauthorizedExternalUnit(CompilationUnitSyntax unit)
	{
		if (_sdkContexts.ContainsKey(unit))
			return false;

		return !_imports.AuthorizesPlainUnit(unit, PhysicalContracts);
	}

	/// <summary>
	/// Checks whether an external unit belongs to the deferred SDK source scope
	/// already owned by the package boundary.
	/// </summary>
	private bool IsDeferredSdkContext(BindingContext context, CompilationUnitSyntax unit)
	{
		if (_definedGlobalNames is null)
			return false;

		if (!context.FileContexts.TryGetValue(unit, out var file))
			return false;

		if (file.Origin is not (SourceOrigin.BaseSdk or SourceOrigin.SystemSdk))
			return false;

		if (!SourceSnapshot.IsDeferred(unit))
			return false;

		if (_imports.HasProducerOwnership(file))
			return false;

		return !_imports.HasProducerOwnership(unit.Context);
	}
}
