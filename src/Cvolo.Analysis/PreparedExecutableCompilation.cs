using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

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
	private readonly ILookup<(TypeIdentity Return, AbiSignatureKind Kind), AbiSignaturePlan> _abiPlans;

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
		PhysicalContracts = new PreparedPhysicalContracts(context, coverage.CheckedGraphs, globals, _callableRevisions.EnumerateAbiPlans());
		_abiPlans = _callableRevisions.EnumerateAbiPlans()
			.Concat(PhysicalContracts.NativeAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(PhysicalContracts.GeneratedAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(PhysicalContracts.SafeDelegateAbi.Values.OfType<AbiSignaturePlan>())
			.Concat(PhysicalContracts.ConstructorAbi.Values.OfType<AbiSignaturePlan>())
			.ToLookup(plan => (plan.Return.SemanticType.Identity, plan.Kind));
		_unitContexts = Units.Select(unit => context.FileContexts[unit]).ToImmutableArray();
		_definedGlobalNames = definedGlobalNames?.ToImmutableHashSet(StringComparer.Ordinal);
		_externalUnits = context.ExternalPackageUnits.ToImmutableHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		_imports = context.CapturePreparedImports();
		_sourceOrigins = context.FileContexts.Values.Distinct<CompilationContext>(ReferenceEqualityComparer.Instance)
			.ToImmutableDictionary(file => file, file => file.Origin, (IEqualityComparer<CompilationContext>)ReferenceEqualityComparer.Instance);
		_sdkContexts = _externalUnits.Where(unit => _definedGlobalNames is not null && context.FileContexts.TryGetValue(unit, out var file)
			&& file.Origin is (SourceOrigin.BaseSdk or SourceOrigin.SystemSdk) && context.IsDeferredImplementation(unit) && !_imports.HasProducerOwnership(file)
			&& !_imports.HasProducerOwnership(unit.Context))
			.ToImmutableDictionary(unit => unit, unit => context.FileContexts[unit], (IEqualityComparer<CompilationUnitSyntax>)ReferenceEqualityComparer.Instance);
		VerifiedDemand = PreparedEmissionDemand.Capture(this, _sdkContexts.Keys);
		_generatedDeclarations = context.MonomorphizedFunctionDecls.Cast<SyntaxNode>().Concat(context.MonomorphizedExtensionDecls).ToImmutableArray();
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

	internal bool HasDefinitionFilter => _definedGlobalNames is not null;

	/// <summary>
	/// Strict declaration demand distinguishes unused SDK source declarations
	/// deferred to the application from archive-backed package interfaces.
	/// </summary>
	internal PreparedEmissionDemand VerifiedDemand { get; }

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
		layout = default;
		if (!PhysicalContracts.TryGetStorage(type.Identity, out var receipt)
			|| !ReferenceEquals(receipt.Symbol, type) || receipt.Layout is not { } concrete)
			return false;

		layout = concrete;
		return true;
	}

	/// <summary>
	/// Reads the original authoritative struct plan without recomputing
	/// physical field order at the backend boundary.
	/// </summary>
	public bool TryGetPreparedStructPlan(StructTypeSymbol type, out StructLayoutPlan plan)
	{
		plan = null!;
		if (!PhysicalContracts.TryGetStorage(type.Identity, out var receipt)
			|| !ReferenceEquals(receipt.Symbol, type) || receipt.Structure is not { } concrete)
			return false;

		plan = concrete;
		return true;
	}

	/// <summary>
	/// Reads the captured logical field schedule, not the live symbol list.
	/// Field names and type references are immutable on each selected slot.
	/// </summary>
	internal bool TryGetPreparedStructFields(StructTypeSymbol type, out ImmutableArray<StructFieldSymbol> fields)
	{
		fields = default;
		if (!PhysicalContracts.TryGetStorage(type.Identity, out var receipt) || !ReferenceEquals(receipt.Symbol, type)
			|| receipt.Structure is null || !PhysicalContracts.TypeRevisions.TryGetValue(type.Identity, out var revision))
			return false;

		fields = revision.StructFields;
		return true;
	}

	/// <summary>
	/// Reads the original union representation, including the selected
	/// alignment carrier and tag placement.
	/// </summary>
	public bool TryGetPreparedUnionPlan(UnionTypeSymbol type, out UnionLayoutPlan plan)
	{
		plan = null!;
		if (!PhysicalContracts.TryGetStorage(type.Identity, out var receipt)
			|| !ReferenceEquals(receipt.Symbol, type) || receipt.Union is not { } concrete)
			return false;

		plan = concrete;
		return true;
	}

	/// <summary>
	/// Resolves a union variant against the prepared declaration order.
	/// </summary>
	internal bool TryGetPreparedUnionVariantOrdinal(UnionTypeSymbol type, string name, out int ordinal)
	{
		ordinal = -1;
		return PhysicalContracts.TryGetStorage(type.Identity, out var receipt) && ReferenceEquals(receipt.Symbol, type)
			&& receipt.Union is not null && PhysicalContracts.TypeRevisions.TryGetValue(type.Identity, out var revision)
			&& revision.TryGetUnionVariantOrdinal(name, out ordinal);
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
		plan = null!;
		var convention = kind == AbiSignatureKind.Native ? callingConvention ?? "C" : callingConvention;
		foreach (var candidate in _abiPlans[(returnType.Identity, kind)])
		{
			if (!ReferenceEquals(candidate.Target, Target) || !ReferenceEquals(candidate.Return.SemanticType, returnType)
				|| !string.Equals(candidate.CallingConvention, convention, StringComparison.Ordinal) || candidate.IsVariadic != isVariadic
				|| !Enumerable.SequenceEqual<TypeSymbol>(candidate.Parameters.Select(parameter => parameter.SemanticType), parameters, ReferenceEqualityComparer.Instance))
				continue;

			if (plan is not null && !plan.IsCompatibleWith(candidate))
				throw new InvalidOperationException("Conflicting prepared ABI transport plans.");

			plan ??= candidate;
		}

		return plan is not null;
	}

	/// <summary>
	/// Reads the exact captured ABI without resolving a source callable.
	/// </summary>
	internal bool TryGetPreparedCallableAbi(TypeIdentity identity, out AbiSignaturePlan plan)
	{
		return _callableRevisions.TryGetCallableAbi(identity, out plan);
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
		if (!global.DefinesStorage || !Globals.Any(candidate => ReferenceEquals(candidate, global))
			|| global.BoundInitializer is not { ForwardingBody: { } source } initializer)
			return false;

		var edges = Dependencies.StaticRelocations.Where(edge => edge.Kind == PreparedDependencyKind.StaticForwarder
			&& ReferenceEquals(edge.StaticInitializer, initializer)).Take(2).ToArray();
		if (edges.Length != 1 || edges[0].Resolution != PreparedDependencyResolution.LocalMir || edges[0].Body is not { } graph
			|| !Coverage.Proofs.Any(proof => ReferenceEquals(proof.Graph, graph) && ReferenceEquals(proof.Source, source))
			|| !PhysicalContracts.GeneratedAbi.TryGetValue(graph, out var selected) || selected is null
			|| selected.Kind != AbiSignatureKind.SafeDelegateThunk)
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
		if (_definedGlobalNames is null ? definedGlobalNames is not null
			: definedGlobalNames is null || !_definedGlobalNames.SetEquals(definedGlobalNames))
			throw new InvalidOperationException("Prepared global definition demand differs from emission demand.");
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
		return VerifiedModule.Verify(this, cancellationToken);
	}

	/// <summary>
	/// Imported API units need a separate validated artifact boundary.
	/// Their presence must not silently become local source evidence.
	/// </summary>
	internal bool HasExternalUnits => !_externalUnits.IsEmpty;

	internal bool HasUnauthorizedExternalUnits => _externalUnits.Any(unit => !_sdkContexts.ContainsKey(unit) && !_imports.AuthorizesPlainUnit(unit, PhysicalContracts));

	/// <summary>
	/// A source body excluded before binding cannot be reintroduced as
	/// a verified local definition by changing only the emission filter.
	/// </summary>
	internal bool HasDeferredLocalDefinitions => Functions.Any(function => !Context.HasLocalEffectImplementation(function.Unit));

	/// <summary>
	/// SDK provenance is distinct from an archive producer. Deferred
	/// requirements and final local providers must use the same origin.
	/// </summary>
	internal bool TryGetSdkOrigin(CompilationUnitSyntax? unit, bool deferred, out SourceOrigin origin)
	{
		origin = default;
		if (unit is null || deferred != _sdkContexts.ContainsKey(unit)
			|| !Context.FileContexts.TryGetValue(unit, out var file)
			|| !_sourceOrigins.TryGetValue(file, out origin)
			|| origin is not (SourceOrigin.BaseSdk or SourceOrigin.SystemSdk)
			|| _imports.HasProducerOwnership(file) || _imports.HasProducerOwnership(unit.Context))
			return false;

		return deferred || Context.HasLocalEffectImplementation(unit);
	}

	internal bool TryGetImportedCallableAuthorization(PreparedFunctionSignature signature, AbiSignaturePlan abi, out PackageArtifactAuthorization authorization)
	{
		authorization = null!;
		return signature.IsExternalDeclaration && signature.Unit is { } unit && _externalUnits.Contains(unit)
			&& signature.Declaration is FunctionDeclarationSyntax declaration
			&& _imports.TryGetCallableAuthorization(unit, declaration, abi, out authorization);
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
		if (Context.Diagnostics.HasErrors || !ReferenceEquals(Target, Context.Target)
			|| !Enumerable.SequenceEqual<NativeLibraryInfo>(NativeLibraries, Context.NativeLibraries.Values)
			|| Units.Where((unit, index) => !ReferenceEquals(Context.FileContexts.GetValueOrDefault(unit), _unitContexts[index])).Any()
			|| !_externalUnits.SetEquals(Context.ExternalPackageUnits) || !_imports.MatchesCurrent(Context)
			|| _sourceOrigins.Any(pair => pair.Key.Origin != pair.Value)
			|| _sdkContexts.Any(pair => !ReferenceEquals(Context.FileContexts.GetValueOrDefault(pair.Key), pair.Value))
			|| Globals.Length != Context.GlobalVariables.Count
			|| Globals.Where((global, index) => !global.MatchesCurrent(Context.GlobalVariables[index].Node, Context.GlobalVariables[index].Symbol)).Any()
			|| !Enumerable.SequenceEqual<SyntaxNode>(_generatedDeclarations, Context.MonomorphizedFunctionDecls.Cast<SyntaxNode>().Concat(Context.MonomorphizedExtensionDecls), ReferenceEqualityComparer.Instance)
			|| Bodies.Any(body => !body.MatchesCurrentPublication(Context)) || !Delegates.MatchesCurrent(Context)
			|| !_callableRevisions.MatchesCurrent(Context) || !PhysicalContracts.MatchesCurrent(Context))
			throw new InvalidOperationException("Prepared executable compilation no longer matches its binding context.");
	}
}
