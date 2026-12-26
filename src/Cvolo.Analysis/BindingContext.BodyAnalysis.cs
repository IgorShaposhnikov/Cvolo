using System.Collections.Immutable;
using System.Text.Json;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Completed flow diagnostics and the exact query observations made by the
/// current consumer. The ledger is revision-local even when the underlying
/// closed flow computation was reused from an earlier revision.
/// </summary>
internal sealed record BodyFlowAnalysisResult(IReadOnlyList<QueryDiagnostic> Diagnostics, IReadOnlyList<QueryDependency> Reads)
{
	/// <summary>
	/// Exact HIR body instance that owned the analysis when this result was produced.
	/// </summary>
	internal HirBodyInstanceId? BodyInstance { get; init; }

	/// <summary>
	/// Semantic policy revision that governed the analysis result.
	/// </summary>
	internal string? PolicyRevision { get; init; }

	/// <summary>
	/// Exact MIR graph revision when verified graph facts participated, or null
	/// for a revision-local source analysis.
	/// </summary>
	internal MirGraphRevision? GraphRevision { get; init; }

	/// <summary>
	/// Whether this result was computed against one exact HIR body instance.
	/// </summary>
	internal bool MatchesBodyInstance(HirBodyInstanceId? current)
	{
		return BodyInstance is not null && Equals(BodyInstance, current);
	}
}

/// <summary>
/// Distinguishes ordinary validation from completed finite-plan publication
/// and replay. Neither plan state implies a complete reusable HIR body.
/// </summary>
internal enum BodyBindingMode
{
	Ordinary,
	PublishedPlan,
	ReplayedPlan
}

/// <summary>
/// Completed callable validation observation, owned by this binding universe.
/// It is not itself a cross-revision query value or proof of a valid body.
/// </summary>
internal sealed record BodyBindingObservation(BodyBindingMode Mode, bool HasNewErrors, IReadOnlyList<QueryDependency> Reads);

/// <summary>
/// Stable source callable slot shared by body binding and flow. Only the
/// registered overload is eligible; recovery declarations and generated
/// specializations cannot claim its identity.
/// </summary>
internal sealed record SourceBodyIdentity(string FilePath, string CallableName)
{
	internal static SourceBodyIdentity? TryGet(BindingContext context, FunctionDeclarationSyntax function)
	{
		if (function.GenericParameters.Count != 0 || context.CurrentUnit is not { } unit
			|| !context.DeclaredFunctionSymbols.TryGetValue(function, out var symbol)
			|| !ReferenceEquals(symbol.DeclaringUnit, unit)
			|| !ReferenceEquals(context.Globals.Lookup(symbol.Name), symbol))
			return null;

		return new SourceBodyIdentity(context.FileContexts[unit].FilePath, symbol.Name);
	}
}

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionDeclarationSyntax, BodyBindingObservation> _bodyBindingObservations = new(ReferenceEqualityComparer.Instance);
	private HirPublicationCatalog _hirPublications = HirPublicationCatalog.Empty;
	private long _nextHirBodyInstanceOrdinal;
	private ImmutableDictionary<SyntaxNode, HirUnavailableBody> _unavailableHirBodies =
		ImmutableDictionary.Create<SyntaxNode, HirUnavailableBody>(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Allocates a body product identity within this binding snapshot.
	/// </summary>
	internal HirBodyInstanceId AllocateHirBodyInstance()
	{
		return new HirBodyInstanceId(SnapshotRevision, _nextHirBodyInstanceOrdinal++);
	}

	/// <summary>
	/// Captures the active structured generic substitution, falling back to
	/// the explicit resolution environment substitution when no scoped
	/// generated substitution is active.
	/// </summary>
	internal GenericSubstitutionIdentity CurrentHirSubstitution()
	{
		return ActiveGenericSubstitution?.GetEnvironmentIdentity() ?? CurrentResolution.Substitution;
	}

	/// <summary>
	/// Captures the exact immutable environment identity for a HIR body.
	/// </summary>
	internal HirEnvironmentId CaptureHirEnvironmentId()
	{
		return HirEnvironmentId.Capture(SnapshotRevision, CurrentResolution, CurrentHirSubstitution());
	}

	/// <summary>
	/// Captures the environment fields retained by the frozen body.
	/// </summary>
	internal HirDeclarationEnvironment CaptureHirDeclarationEnvironment()
	{
		return new HirDeclarationEnvironment(CurrentResolution.DeclaringFilePath, CurrentResolution.Namespace,
			CurrentHirSubstitution());
	}

	/// <summary>
	/// Assigns a fresh body product identity and current environment to a
	/// transformed body before it is republished.
	/// </summary>
	internal HirBody RefreshHirBodyIdentity(HirBody body)
	{
		return body with
		{
			BodyInstanceId = AllocateHirBodyInstance(),
			EnvironmentId = CaptureHirEnvironmentId(),
			DeclarationEnvironment = CaptureHirDeclarationEnvironment(),
			Substitution = CurrentHirSubstitution(),
			Status = HirBodyStatus.ValidConcrete,
			DiagnosticReferences = []
		};
	}

	/// <summary>
	/// Current immutable publication catalog. Exposed internally so tests can
	/// assert identity and compatibility-view provenance without a mutable
	/// dictionary becoming publication authority.
	/// </summary>
	internal HirPublicationCatalog HirPublicationState => _hirPublications;

	/// <summary>
	/// Shares effect-independent lowering only within this binding universe.
	/// Replacing a HIR object necessarily creates a distinct cache entry.
	/// </summary>
	internal IndependentMirLoweringCache EffectCandidateLowering { get; } = new();
	// Unpublished inputs are retained only for rechecking the bounded
	// release-only adapter, never for ordinary HIR or effect publication.
	private readonly Dictionary<FunctionDeclarationSyntax, ScalarHirBuilder.Publication> _privateReleaseInputs = new(ReferenceEqualityComparer.Instance);
	// Failed transfer attempts retry once after ownership-ready source bodies
	// replace the validation publications used by effect summaries.
	private readonly HashSet<FunctionDeclarationSyntax> _pendingOwnedHeapReturns = new(ReferenceEqualityComparer.Instance);

	// Execution containers refer to the original frozen publication.
	// They are not additional HIR bodies or call-effect identities.
	private readonly Dictionary<FunctionDeclarationSyntax, FunctionDeclarationSyntax> _loweredOrdinaryCleanupSources = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<SyntaxNode, CompilationUnitSyntax> _sourceBodyUnits = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<DestructorDeclarationSyntax, FunctionSymbol> _declaredDestructorSymbols = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<FunctionSymbol> _checkedDestructorChildren = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<DestructorDeclarationSyntax, FunctionDeclarationSyntax> _pendingDestructorHir = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionSymbol, (DestructorDeclarationSyntax Declaration, HirBody Body, ImmutableArray<(int Ordinal, TypeIdentity Type)> Fields)>
		_destructorChildPlans = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<OperatorDeclarationSyntax, FunctionSymbol> _declaredOperatorSymbols = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Retains the selected associated callable under its written operator declaration.
	/// The temporary function adapter is never the declaration identity.
	/// </summary>
	internal void RegisterDeclaredOperator(OperatorDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_declaredOperatorSymbols.Add(declaration, symbol);
	}

	internal void PublishOperatorHir(OperatorDeclarationSyntax declaration, FunctionDeclarationSyntax wrapper)
	{
		if (CurrentUnit is null || GetBodyBindingObservation(wrapper) is not { HasNewErrors: false }
			|| !_declaredOperatorSymbols.TryGetValue(declaration, out var callable)
			|| !ReferenceEquals(callable.DeclaringUnit, CurrentUnit))
			return;

		var filePath = FileContexts[CurrentUnit].FilePath;
		var bodyOrigin = HirOrigin.Generated(WrittenOrigin(filePath, declaration.Span),
			HirGeneratedPurpose.OperatorBody, HirGeneratedRole.OperatorBody);
		var builder = new ScalarHirBuilder(this, filePath, bodyOrigin: bodyOrigin);
		if (builder.Build(wrapper, callable) is { } publication)
			RegisterHirPublication(declaration, publication);
	}

	/// <summary>
	/// Records the original destructor declaration rather than its temporary
	/// function-shaped validation adapter.
	/// </summary>
	internal void RegisterDeclaredDestructor(DestructorDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_declaredDestructorSymbols.Add(declaration, symbol);
	}

	internal FunctionSymbol? FindDeclaredDestructor(DestructorDeclarationSyntax declaration)
	{
		return _declaredDestructorSymbols.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Declaration-time upper bound for the P02 epilogue. Only an
	/// actual local empty source definition is eligible. The depth check
	/// runs before body validation, so this is not yet cleanup authority.
	/// </summary>
	internal bool IsEmptyLocalDestructor(FunctionSymbol callable)
	{
		return !callable.IsExtern && !callable.IsNativeAbi && HasLocalEffectImplementation(callable.DeclaringUnit)
			&& _declaredDestructorSymbols.Any(pair => ReferenceEquals(pair.Value, callable)
				&& !pair.Key.IsBuiltin && !pair.Key.IsDeclarationOnly && pair.Key.Body.Statements.Count == 0);
	}

	/// <summary>
	/// The checked local body cannot consume, replace, expose or manually
	/// destroy a child. Its normal epilogue owns all remaining live children
	/// of the whole live receiver. Unproved bodies retain legacy behavior.
	/// </summary>
	public bool HasAutomaticDestructorChildren(FunctionSymbol callable)
	{
		return !Diagnostics.HasErrors && HasCheckedDestructorChildren(callable);
	}

	/// <summary>
	/// Identifies the checked empty-body compatibility path for the
	/// emitter when a finite MIR receiver shape is not available.
	/// </summary>
	public bool IsEmptyLocalDestructorForEmission(FunctionSymbol callable)
	{
		return HasAutomaticDestructorChildren(callable) && IsEmptyLocalDestructor(callable);
	}

	/// <summary>
	/// Identifies an explicitly discarded fresh scalar-field resource.
	/// Only a checked complete initializer creates this temporary
	/// obligation; discarding an existing place never grants a move.
	/// </summary>
	public StructTypeSymbol? GetDiscardedResourceLiteral(BinaryExpressionSyntax assignment)
	{
		if (assignment is not { Operator: "=", Left: IdentifierExpressionSyntax { Name: "_" }, Right: StructInitializationExpressionSyntax literal }
			|| !Facts.BinaryExpressions.TryGetValue(assignment, out var selected) || !selected.IsSuccess
			|| selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment || selected.LeftType is not null
			|| !Facts.OwnedInitializers.TryGetValue(literal, out var initializer)
			|| selected.RightType is not { } type || !type.Identity.Equals(initializer.Type.Identity)
			|| !Destructors.ContainsKey(type.Identity)
			|| !initializer.Type.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type.Identity)))
			return null;

		return initializer.Type;
	}

	/// <summary>
	/// Returns the shared normal-exit child projections selected by verified
	/// MIR for the exact destructor publication. Logical ordinals remain
	/// independent of the target's physical field layout.
	/// </summary>
	public IReadOnlyList<(int Ordinal, TypeIdentity Type)>? GetDestructorChildPlan(FunctionSymbol callable)
	{
		if (!HasAutomaticDestructorChildren(callable) || !_destructorChildPlans.TryGetValue(callable, out var plan)
			|| !ReferenceEquals(GetHirBody(plan.Declaration), plan.Body))
			return null;

		return plan.Fields;
	}

	/// <summary>
	/// Exact checked identities also drive the second cleanup-depth check;
	/// reporting a depth error cannot erase the other admitted obligations.
	/// </summary>
	internal bool HasCheckedDestructorChildren(FunctionSymbol callable)
	{
		return _checkedDestructorChildren.Contains(callable);
	}

	internal bool HasNonEmptyDestructorChildAuthority => _checkedDestructorChildren.Any(callable => !IsEmptyLocalDestructor(callable));

	/// <summary>
	/// Publishes the checked destructor body under its original declaration.
	/// The registered lifecycle symbol, not a spelling such as ~T, identifies it.
	/// </summary>
	internal void PublishDestructorHir(DestructorDeclarationSyntax declaration, FunctionDeclarationSyntax wrapper)
	{
		if (CurrentUnit is null || GetBodyBindingObservation(wrapper) is not { HasNewErrors: false }
			|| FindDeclaredDestructor(declaration) is not { } callable
			|| !ReferenceEquals(callable.DeclaringUnit, CurrentUnit))
			return;

		// Retain the exact checked identity even when its owning receiver
		// shape is not yet representable in the HIR migration seam.
		_checkedDestructorChildren.Remove(callable);
		_destructorChildPlans.Remove(callable);
		if (IsEmptyLocalDestructor(callable) && wrapper.Body.Statements.Count == 0)
			_checkedDestructorChildren.Add(callable);

		if (!TryPublishCheckedDestructorHir(declaration, wrapper, callable))
			_pendingDestructorHir[declaration] = wrapper;
	}

	/// <summary>
	/// Reuses the checked wrapper and its semantic facts. A failed shape
	/// capture publishes nothing and can be retried after child authority
	/// becomes available.
	/// </summary>
	private bool TryPublishCheckedDestructorHir(DestructorDeclarationSyntax declaration, FunctionDeclarationSyntax wrapper, FunctionSymbol callable)
	{
		var filePath = FileContexts[CurrentUnit!].FilePath;
		var bodyOrigin = HirOrigin.Generated(WrittenOrigin(filePath, declaration.Span),
			HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody);
		var builder = new ScalarHirBuilder(this, filePath, bodyOrigin: bodyOrigin);
		if (builder.Build(wrapper, callable, isDestructor: true) is not { } publication)
		{
			return false;
		}

		RegisterHirPublication(declaration, publication);
		return true;
	}

	/// <summary>
	/// Completes child authority after all source callees have been checked.
	/// Newly proved child definitions may unblock enclosing receiver shapes.
	/// Each iteration publishes previously unavailable evidence or stops;
	/// the checked wrappers are never validated a second time.
	/// Empty definitions outside the finite HIR seam retain their prior
	/// source compatibility path.
	/// </summary>
	internal void CompleteDestructorChildAuthority()
	{
		try
		{
			if (Diagnostics.HasErrors)
				return;

			bool changed;
			do
			{
				foreach (var (declaration, wrapper) in _pendingDestructorHir.ToArray())
				{
					var callable = FindDeclaredDestructor(declaration)!;
					using var resolution = EnterResolutionEnvironment(callable.DeclaringUnit);
					if (TryPublishCheckedDestructorHir(declaration, wrapper, callable))
						_pendingDestructorHir.Remove(declaration);
				}

				var pending = GetPublishedDestructorDeclarations().Where(declaration =>
					FindDeclaredDestructor(declaration) is { } symbol && !_destructorChildPlans.ContainsKey(symbol)
					&& GetHirBody(declaration) is { DestructorOwner: { } owner } body
					&& body.StorageShapes.GetValueOrDefault(owner) is HirStructShape shape
					&& shape.Fields.Any(field => MirTypeContracts.IsOwned(field.Type, body.StorageShapes))).ToArray();
				if (pending.Length == 0)
					break;

				var effects = MirCallEffects.Analyze(this);
				changed = false;
				foreach (var declaration in pending)
				{
					var symbol = FindDeclaredDestructor(declaration)!;
					var body = GetHirBody(declaration)!;
					if (effects.GetDestructorChildPlan(body) is not { } plan)
					{
						continue;
					}

					_destructorChildPlans[symbol] = (declaration, body, plan);
					_checkedDestructorChildren.Add(symbol);
					PublishDestructorReplacements(declaration, body);
					changed = true;
				}
			}
			while (changed && _pendingDestructorHir.Count != 0);

			// Do not expose a receiver replacement body as concrete HIR
			// when its whole receiver preservation proof did not close.
			foreach (var declaration in GetPublishedDestructorDeclarations().ToArray())
			{
				if (!_hirPublications.GetValueOrDefault(declaration)!.DestructorReplacements.IsEmpty
					&& FindDeclaredDestructor(declaration) is { } callable && !_destructorChildPlans.ContainsKey(callable))
					RemoveHirPublication(declaration);
			}
		}
		finally
		{
			_pendingDestructorHir.Clear();
		}
	}

	/// <summary>
	/// Projects the exact verified transaction to the existing assignment
	/// emission adapter. The checked syntax map contains no additional
	/// ownership or effect claims.
	/// </summary>
	private void PublishDestructorReplacements(DestructorDeclarationSyntax declaration, HirBody body)
	{
		foreach (var (syntax, id) in _hirPublications.GetValueOrDefault(declaration)!.DestructorReplacements)
		{
			var replacement = (HirOwnedReplace)body.GetOperation(id);
			var field = (HirFieldPlace)body.GetOperation(replacement.Place);
			var shape = (HirStructShape)body.StorageShapes[field.Owner];
			var type = syntax.Right switch
			{
				StructInitializationExpressionSyntax literal => Facts.OwnedInitializers[literal].Type,
				CallExpressionSyntax call => Facts.Calls[call].ReturnType,
				_ => throw new InvalidOperationException("Unsupported verified destructor replacement source.")
			};
			var path = new MovePath("this").Append(ProjectionStep.Field(shape.Fields[field.FieldOrdinal].Name));
			FactsWriter.Assignments[syntax] = new ResolvedAssignmentOperation(syntax.Left, type, path, null,
				replacement.PreviousState, replacement.Cleanup, ReplacementKind.Ordinary,
				SourceOwnershipAction.Copy, null, MovePathRelation.None);
		}
	}

	/// <summary>
	/// Generated lambda bodies have independent operation revisions but share
	/// the enclosing publication's lifetime and selected-call inspection index.
	/// </summary>
	private void RegisterHirPublication(SyntaxNode declaration, ScalarHirBuilder.Publication publication)
	{
		_hirPublications = _hirPublications.PublishTree(declaration, publication);
	}

	private void RemoveHirPublication(SyntaxNode declaration)
	{
		_hirPublications = _hirPublications.RemoveTree(declaration, out _);
	}

	private bool HasHirPublication(SyntaxNode declaration)
	{
		return _hirPublications.Contains(declaration);
	}

	/// <summary>
	/// Uses the current semantic universe's declaration identity for a lambda,
	/// independent of its target delegate type or display name.
	/// </summary>
	internal TypeIdentity AllocateThunkIdentity()
	{
		return _typeUniverse.AllocateDeclaration();
	}

	internal TypeIdentity GetLambdaIdentity(LambdaExpressionSyntax lambda)
	{
		return GetGenericOwner(lambda);
	}

	/// <summary>
	/// Freezes the identity of the exact registered global declaration.
	/// A display or linkage spelling cannot identify a storage slot.
	/// </summary>
	internal HirGlobalStorage? GetHirGlobalStorage(VariableSymbol symbol)
	{
		foreach (var (declaration, registered) in GlobalVariables)
		{
			if (ReferenceEquals(registered, symbol))
			{
				return new HirGlobalStorage(GetGenericOwner(declaration), symbol.QualifiedGlobalName,
					symbol.Type.Identity, symbol.IsMutable, symbol.IsForeign)
				{
					ForeignLinkage = symbol.IsForeign && symbol.LibraryName is { } library && symbol.CallingConvention is { } convention
						? new HirForeignGlobalLinkage(library, symbol.ImportName ?? symbol.Name, convention, symbol.Type.Equals(TypeSymbol.Bool))
						: null
				};
			}
		}

		return null;
	}

	/// <summary>
	/// Publishes static storage under the exact registered declaration.
	/// The legacy emitter reads the same immutable plan through its symbol.
	/// </summary>
	internal void PublishGlobalInitializer(GlobalVariableDeclarationSyntax declaration, VariableSymbol symbol, StaticInitializerPlan plan)
	{
		if (symbol.IsForeign || symbol.DeclaringUnit is not { } unit || ExternalPackageUnits.Contains(unit)
			|| !FileContexts.TryGetValue(unit, out var file) || GetHirGlobalStorage(symbol) is not { } storage)
			return;

		var kind = declaration.Initializer switch
		{
			null => HirGlobalInitializerKind.ImplicitStorage,
			DefaultExpressionSyntax => HirGlobalInitializerKind.ExplicitDefault,
			_ => HirGlobalInitializerKind.ExplicitValue
		};

		TypeIdentity? callable = null;
		HirBody? forwardingBody = null;
		if (plan is StaticFunctionInitializer relocation)
		{
			if (declaration.Initializer is not { } expression || !Facts.FunctionConversions.TryGetValue(expression, out var selected)
				|| selected.Name != relocation.FunctionName)
				return;

			callable = GetSelectedCallableIdentity(selected);
			if (symbol.Type is DelegateTypeSymbol delegateType)
				forwardingBody = new ScalarHirBuilder(this, file.FilePath).BuildStaticForwardingThunk(expression, delegateType, selected);
		}

		var writtenOrigin = WrittenOrigin(file.FilePath, declaration.Initializer?.Span ?? declaration.Span);
		var origin = HirOrigin.Generated(writtenOrigin, HirGeneratedPurpose.GlobalInitializer, HirGeneratedRole.StaticInitializer);
		var initializer = new HirGlobalInitializer(storage, origin, kind, plan, callable)
		{
			ForwardingBody = forwardingBody
		};
		if (initializer.MatchesStorage(symbol.Type, Target.PointerBytes * 8))
			symbol.BoundStaticInitializer = initializer;
	}

	internal HirGlobalInitializer? GetHirGlobalInitializer(GlobalVariableDeclarationSyntax declaration)
	{
		return GlobalVariables.FirstOrDefault(entry => ReferenceEquals(entry.Node, declaration)).Symbol?.BoundStaticInitializer;
	}

	internal Dictionary<FunctionDeclarationSyntax, HirAggregateBindings> HirAggregateInputs { get; } = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<BorrowExpressionSyntax, HirOperationId> _capturedLoans = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionDeclarationSyntax, BodyFlowAnalysisResult> _bodyFlowResults = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Captures the producer contracts actually registered with this binder.
	/// CLI and pack supply these directly, while tooling also retains the
	/// serialized producer API. Full values, not fingerprints alone, are
	/// compared across revisions.
	/// </summary>
	internal string CaptureRegisteredBodyEnvironment()
	{
		return JsonSerializer.Serialize(CaptureRegisteredBodyEnvironmentSnapshot());
	}

	/// <summary>
	/// Captures the complete typed producer/contract environment registered with this binder.
	/// Each category is an immutable value list so individual changes preserve their own identity.
	/// </summary>
	internal BodyEnvironmentInputs.BodyRegisteredContracts CaptureRegisteredBodyEnvironmentSnapshot()
	{
		return new BodyEnvironmentInputs.BodyRegisteredContracts(
			_projectPackageModule?.PackageId,
			_projectPackageModule?.Version,
			LegacyVisibility,
			StrictOption,
			// An unchanged API does not imply an unchanged implementation.
			// Keep the selected slice and archive-issued interface identity in
			// the same environment that governs body and flow query reuse.
			_packageImplementations.Values.OrderBy(input => input.PackageId, StringComparer.OrdinalIgnoreCase)
				.Select(input => JsonSerializer.Serialize(input)).ToImmutableArray(),
			_packageAuthorizations.Values.OrderBy(receipt => receipt.Input.PackageId, StringComparer.OrdinalIgnoreCase)
				.Select(receipt => JsonSerializer.Serialize(new { receipt.Input, receipt.ApiFingerprint })).ToImmutableArray(),
			ImportedDefaultCertificates.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.Select(pair => JsonSerializer.Serialize(pair)).ToImmutableArray(),
			LayoutService.CaptureImportedPlanFacts(),
			_importedAbiContracts.OrderBy(pair => pair.Key.FilePath, StringComparer.Ordinal)
				.Select(pair => JsonSerializer.Serialize(new
				{
					pair.Key.FilePath,
					Producer = _packageProducers.GetValueOrDefault(pair.Key),
					Contracts = pair.Value.OrderBy(contract => contract.Key, StringComparer.Ordinal).ToArray()
				})).ToImmutableArray());
	}

	/// <summary>
	/// Associates completed callable validation observations, including entry
	/// resolution, body and exit checks, with the exact current declaration.
	/// An abandoned validation never publishes a partial observation scope.
	/// </summary>
	internal void RecordBodyBinding(FunctionDeclarationSyntax declaration, BodyBindingMode mode, bool hasNewErrors, IReadOnlyList<QueryDependency> reads)
	{
		_bodyBindingObservations[declaration] = new BodyBindingObservation(mode, hasNewErrors, reads);
		RemoveHirPublication(declaration);

		HirAggregateInputs.Remove(declaration, out var aggregateInputs);

		// Both ordinary validation and replay provide selected descriptors.
		// The adapter publishes only completely represented, verified bodies;
		// this does not turn ordinary validation into a reusable query result.
		if (hasNewErrors || CurrentUnit is null)
			return;

		var callable = DeclaredFunctionSymbols.GetValueOrDefault(declaration) ?? FindDeclaredExtensionSymbol(declaration);
		if (callable is null)
			return;

		PublishHirBody(declaration, callable, aggregateInputs);
	}

	/// <summary>
	/// Generated bodies are eligible only after deferred validation and closure
	/// of rejected specialization dependencies. Reuse their registered symbol
	/// and canonical specialization key; do not bind their syntax a second time.
	/// After ownership analysis, retry unpublished bodies and refine ready
	/// callable heap returns without discarding their existing publication
	/// when the exact backing proof is unavailable.
	/// </summary>
	internal void PublishReadyGeneratedHir(bool ownershipReady = false)
	{
		if (ownershipReady && Diagnostics.HasErrors)
			return;

		var keys = new Dictionary<FunctionSymbol, TypeIdentity>(ReferenceEqualityComparer.Instance);
		foreach (var (key, symbol) in _functionSpecializations)
		{
			// One symbol can be reached by equivalent keys only after an explicit retry.
			keys.TryAdd(symbol, key);
		}

		foreach (var (syntax, symbol) in _generatedFunctionSymbols)
		{
			if (syntax is not FunctionDeclarationSyntax declaration
				|| GetMonomorphizationState(symbol) != MonomorphizationState.Ready
				|| symbol.DeclaringUnit is not { } unit || !FileContexts.ContainsKey(unit))
				continue;

			var specialization = keys.GetValueOrDefault(symbol);
			var existing = HasHirPublication(declaration);
			if (existing && (!ownershipReady || !CanInferHeapReturn(symbol) || HasInferredHeapReturnPlan(declaration)))
				continue;

			using var resolution = EnterResolutionEnvironment(unit);
			using var substitutionScope = EnterGeneratedGenericSubstitution(declaration);
			var owner = FindGeneratedExtensionOwner(declaration);
			var isDestructor = owner is not null && ReferenceEquals(Destructors.GetValueOrDefault(owner.Identity), symbol);
			if (existing)
			{
				if (!isDestructor)
					TryPublishInferredHeapReturn(declaration, symbol, null, specialization);

				continue;
			}

			PublishHirBody(declaration, symbol, null, specialization, ownershipReady, isDestructor);
		}
	}

	/// <summary>
	/// Selects transfers for ordinary source definitions from independently
	/// verified MIR. Each attempt uses the declaring unit; neither speculative
	/// bodies nor failed selections are published. The historical AST proof
	/// remains a regression oracle, not an alternate production authority.
	/// </summary>
	internal void CompleteHeapReturnPlans(IEnumerable<FunctionDeclarationSyntax> candidates)
	{
		if (Diagnostics.HasErrors)
			return;

		foreach (var declaration in candidates)
		{
			var callable = DeclaredFunctionSymbols.GetValueOrDefault(declaration) ?? FindDeclaredExtensionSymbol(declaration);
			if (callable is null || !CanInferHeapReturn(callable)
				|| callable.DeclaringUnit is not { } unit || !FileContexts.ContainsKey(unit))
				continue;

			using var resolution = EnterResolutionEnvironment(unit);
			DirectHeapReturnPlans.Remove(declaration);
			if (GetBodyBindingObservation(declaration) is { HasNewErrors: false }
				&& TryPublishInferredHeapReturn(declaration, callable, null))
			{
				_pendingOwnedHeapReturns.Remove(declaration);
			}
			else
			{
				_pendingOwnedHeapReturns.Add(declaration);
			}
		}
	}

	/// <summary>
	/// Publishes only a fully represented body and its exact invocation index.
	/// The specialization identity is already canonical, including any selected
	/// constraint evidence incorporated by the generic kernel.
	/// </summary>
	private void PublishHirBody(FunctionDeclarationSyntax declaration, FunctionSymbol callable, HirAggregateBindings? aggregateInputs, TypeIdentity? specialization = null, bool ownershipReady = false, bool isDestructor = false)
	{
		// Ordinary source functions have already attempted inference at
		// the end of ownership analysis. Generated concrete bodies use
		// the same proof with their exact registered specialization key.
		if (ownershipReady && !isDestructor && !DeclaredFunctionSymbols.ContainsKey(declaration)
			&& FindDeclaredExtensionSymbol(declaration) is null && CanInferHeapReturn(callable)
			&& TryPublishInferredHeapReturn(declaration, callable, aggregateInputs, specialization))
			return;

		var filePath = FileContexts[CurrentUnit!].FilePath;
		HirOrigin? bodyOrigin = null;
		if (specialization is null && FindGeneratedFunctionSymbol(declaration) is not null)
		{
			var purpose = isDestructor ? HirGeneratedPurpose.DestructorBody : HirGeneratedPurpose.GeneratedBody;
			var role = isDestructor ? HirGeneratedRole.DestructorBody : HirGeneratedRole.GeneratedBody;
			bodyOrigin = HirOrigin.Generated(WrittenOrigin(filePath, declaration.Span), purpose, role);
		}

		var builder = new ScalarHirBuilder(this, filePath, aggregateInputs, ownershipReady, bodyOrigin: bodyOrigin);
		// The second capture may succeed using ownership facts even when
		// the body contains no heap allocation or explicit destructor.
		// Publication depends on the checked body, not on the presence
		// of a particular ownership operation.
		if (builder.Build(declaration, callable, isDestructor: isDestructor) is not { } publication)
			return;


		if (specialization is not null)
		{
			var definitionOrigin = WrittenOrigin(filePath, declaration.Span);
			var demandOrigin = GetSpecializationDemandOrigin(callable);
			var root = publication.Body.Root with
			{
				Origin = HirOrigin.Instantiated(definitionOrigin, specialization, demandOrigin)
			};
			var body = RefreshHirBodyIdentity(publication.Body with { Root = root, Specialization = specialization });
			if (!HirVerifier.IsValid(body))
				return;

			publication = publication with { Body = body };
		}

		RegisterHirPublication(declaration, publication);
	}

	/// <summary>
	/// Ordinary extension definitions use the same inference entry as
	/// free functions. A selected instance receiver must independently
	/// satisfy the incoming scalar-storage contract in MIR; its presence
	/// is not ownership of the caller's backing.
	/// </summary>
	internal static bool CanInferHeapReturn(FunctionSymbol callable)
	{
		return callable.SafetyTier == SafetyTier.Unbound
			&& callable.CallableKind is (CallableKind.Free or CallableKind.Associated or CallableKind.InstanceExtension)
			&& callable.ReturnType is (PointerTypeSymbol or StructTypeSymbol or UnionTypeSymbol);
	}

	/// <summary>
	/// A failed speculative inference never changes the published body
	/// or the compatibility plan. On success the legacy emitter adapter
	/// is populated from the verified MIR reservations, not an AST proof.
	/// </summary>

	/// <summary>
	/// Reports the origin of the current checked publication, rather than
	/// whether a compatibility selection happens to exist for its syntax.
	/// </summary>
	internal bool HasInferredHeapReturnPlan(FunctionDeclarationSyntax declaration)
	{
		return _hirPublications.GetValueOrDefault(declaration)?.HasInferredHeapReturns == true;
	}

	/// <summary>
	/// Constructors have a void body signature and a caller-owned destination.
	/// Verify the complete delegation chain before publishing any such body.
	/// No synthetic wrapper becomes the public declaration identity.
	/// </summary>
	internal void PublishValidatedConstructorHir(bool ownershipReady = false)
	{
		if (ownershipReady && Diagnostics.HasErrors)
			return;

		var declarations = new Dictionary<FunctionSymbol, ConstructorDeclarationSyntax>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, symbol) in _validatedConstructors)
		{
			declarations.Add(symbol, declaration);
		}

		foreach (var (declaration, symbol) in _validatedConstructors)
		{
			if (symbol.DeclaringUnit is not { } unit || !FileContexts.TryGetValue(unit, out var file)
				|| !HasValidDelegationChain(declaration, symbol, declarations) || HasHirPublication(declaration))
				continue;

			var filePath = file.FilePath;
			var bodyOrigin = HirOrigin.Generated(WrittenOrigin(filePath, declaration.Span),
				HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody);
			var builder = new ScalarHirBuilder(this, filePath, ownershipReady: ownershipReady, bodyOrigin: bodyOrigin);
			var delegation = GetConstructorDelegationCall(declaration);
			if (builder.Build(declaration.ToFunctionDeclaration(), symbol, isConstructor: true, delegation: delegation) is not { } publication)
				continue;

			RegisterHirPublication(declaration, publication);
		}
	}

	/// <summary>
	/// Every selected target must have completed constructor validation.
	/// Generated targets must also remain ready after dependency closure.
	/// A missing or cyclic edge cannot publish an initialized destination.
	/// </summary>
	private bool HasValidDelegationChain(ConstructorDeclarationSyntax declaration, FunctionSymbol symbol,
		IReadOnlyDictionary<FunctionSymbol, ConstructorDeclarationSyntax> declarations)
	{
		var visited = new HashSet<FunctionSymbol>(ReferenceEqualityComparer.Instance);
		while (visited.Add(symbol))
		{
			if (FindGeneratedFunctionSymbol(declaration) is not null && GetMonomorphizationState(symbol) != MonomorphizationState.Ready)
				return false;

			if (!declaration.HasConstructorInitializer)
				return true;

			var call = GetConstructorDelegationCall(declaration);
			if (call is null || !Facts.Calls.TryGetValue(call, out var target)
				|| !declarations.TryGetValue(target, out var targetDeclaration))
				return false;

			symbol = target;
			declaration = targetDeclaration;
		}

		return false;
	}

	/// <summary>
	/// Admits ownership-dependent bodies only after the existing safety and
	/// ownership passes have supplied their facts. Already published bodies
	/// retain their revision and invocation index unless safety selected P04.
	/// </summary>
	internal void PublishOwnedLocalHir()
	{
		if (Diagnostics.HasErrors)
			return;

		foreach (var (declaration, callable) in DeclaredFunctionSymbols.Concat(_declaredExtensionSymbols))
		{
			if (!declaration.HasBody || GetBodyBindingObservation(declaration) is not { HasNewErrors: false }
				|| callable.DeclaringUnit is not { } unit || !FileContexts.ContainsKey(unit)
				|| callable.CallableKind is not (CallableKind.Free or CallableKind.Associated or CallableKind.InstanceExtension) || callable.IsExtern)
				continue;

			var captured = Facts.CapturedIndexLoans.Count != 0 && ContainsCapturedLoan(declaration.Body);
			if (HasHirPublication(declaration) && (!captured || HasInferredHeapReturnPlan(declaration)))
				continue;

			using var resolution = EnterResolutionEnvironment(unit);
			// The checked P04 selection may arrive after the first HIR publication.
			if (captured)
				RemoveHirPublication(declaration);

			PublishHirBody(declaration, callable, null, ownershipReady: true);
		}
	}

	/// <summary>
	/// Retries return-transfer inference after every ownership-dependent
	/// source body has been republished with its checked facts. Structural
	/// iterator and nested call effects need those final body revisions;
	/// failed attempts keep their provisional private-release inputs.
	/// </summary>
	internal void RetryOwnedHeapReturnPlans()
	{
		if (Diagnostics.HasErrors)
			return;

		try
		{
			foreach (var declaration in _pendingOwnedHeapReturns.ToArray())
			{
				var callable = DeclaredFunctionSymbols.GetValueOrDefault(declaration) ?? FindDeclaredExtensionSymbol(declaration);
				if (callable is null || !CanInferHeapReturn(callable) || GetDirectHeapReturnPlan(declaration) is not null
					|| callable.DeclaringUnit is not { } unit || !FileContexts.ContainsKey(unit)
					|| GetBodyBindingObservation(declaration) is not { HasNewErrors: false })
					continue;

				using var resolution = EnterResolutionEnvironment(unit);
				if (TryPublishInferredHeapReturn(declaration, callable, null))
				{
					_pendingOwnedHeapReturns.Remove(declaration);
				}
			}
		}
		finally
		{
			_pendingOwnedHeapReturns.Clear();
		}
	}

	/// <summary>
	/// Finds captured-loan selections by exact syntax identity.
	/// </summary>
	private bool ContainsCapturedLoan(SyntaxNode node)
	{
		return node is BorrowExpressionSyntax borrow && Facts.CapturedIndexLoans.ContainsKey(borrow)
			|| node.GetChildren().Any(ContainsCapturedLoan);
	}

	/// <summary>
	/// Finalizes source body availability against the completed diagnostics,
	/// including flow and ownership findings that follow initial HIR construction.
	/// A migration gap is neither a source error nor a dependent definition.
	/// </summary>
	internal void FinalizeSourceHir(IReadOnlyList<CompilationUnitSyntax> units)
	{
		var errors = Diagnostics.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
			.ToLookup(diagnostic => diagnostic.Context.FilePath, StringComparer.Ordinal);
		var templates = new HashSet<FunctionDeclarationSyntax>(GenericFunctionTemplates.Values, ReferenceEqualityComparer.Instance);
		templates.UnionWith(InterfaceFunctionTemplates.Values);
		templates.UnionWith(ProtocolFunctionTemplates.Values);
		templates.UnionWith(ProtocolDefaults.Values.SelectMany(defaults => defaults.Select(member => member.Decl)));

		foreach (var unit in units)
		{
			if (ExternalPackageUnits.Contains(unit) || !FileContexts.TryGetValue(unit, out var file))
				continue;

			var members = unit.NamespaceDeclaration?.Members ?? unit.Members;
			foreach (var member in members)
			{
				switch (member)
				{
					case FunctionDeclarationSyntax function when function.HasBody:
						Finalize(function, function.GenericParameters.Count != 0 || templates.Contains(function));
						break;

					case ExposeExternBlockSyntax exports:
						foreach (var exported in exports.Functions.Where(function => function.HasBody))
						{
							Finalize(exported, exported.GenericParameters.Count != 0 || templates.Contains(exported));
						}
						break;

					case ExtensionDeclarationSyntax extension:
						var dependent = extension.GenericParameters.Count != 0;
						foreach (var method in extension.Methods.Where(function => function.HasBody))
						{
							Finalize(method, dependent || method.GenericParameters.Count != 0 || templates.Contains(method));
						}

						foreach (var declaredOperator in extension.Operators.Where(declaration => declaration.HasBody))
						{
							Finalize(declaredOperator, dependent);
						}

						foreach (var constructor in extension.Constructors.Where(constructor => !constructor.IsDeclarationOnly))
						{
							Finalize(constructor, dependent);
						}

						foreach (var destructor in extension.Destructors.Where(destructor => !destructor.IsDeclarationOnly))
						{
							Finalize(destructor, dependent);
						}
						break;
				}
			}

			void Finalize(SyntaxNode declaration, bool dependent)
			{
				_sourceBodyUnits[declaration] = unit;
				var diagnostics = errors[file.FilePath]
					.Where(diagnostic => diagnostic.Span.Start >= declaration.Span.Start && diagnostic.Span.End <= declaration.Span.End)
					.Select(diagnostic => new HirRecoveryDiagnostic(WrittenOrigin(file.FilePath, diagnostic.Span), diagnostic.Id, diagnostic.Message))
					.ToImmutableArray();

				if (!diagnostics.IsEmpty)
				{
					RemoveHirPublication(declaration);
				}
				else if (HasHirPublication(declaration))
				{
					_unavailableHirBodies = _unavailableHirBodies.Remove(declaration);
					return;
				}

				var status = !diagnostics.IsEmpty ? HirUnavailableBodyKind.Recovery
					: dependent ? HirUnavailableBodyKind.Dependent : HirUnavailableBodyKind.Unrepresented;
				_unavailableHirBodies = _unavailableHirBodies.SetItem(declaration, new HirUnavailableBody(new HirBodyRevision(),
					WrittenOrigin(file.FilePath, declaration.Span), status, diagnostics));
			}
		}
	}

	/// <summary>
	/// Finalizes generated availability before any consumer can observe the
	/// completed binding snapshot. Failed instances discard their invocation
	/// indexes even when no consumer requests their body. Definition spans
	/// shared by different instances do not identify instance diagnostics.
	/// </summary>
	internal void FinalizeGeneratedHir()
	{
		foreach (var (declaration, symbol) in _generatedFunctionSymbols)
		{
			var state = GetMonomorphizationState(symbol);
			if (state is MonomorphizationState.Rejected or MonomorphizationState.Invalidated)
			{
				RemoveHirPublication(declaration);
				if (symbol.DeclaringUnit is { } unit && FileContexts.TryGetValue(unit, out var file))
				{
					_unavailableHirBodies = _unavailableHirBodies.SetItem(declaration,
						new HirUnavailableBody(new HirBodyRevision(),
							WrittenOrigin(file.FilePath, declaration.Span), HirUnavailableBodyKind.RejectedSpecialization, []));
				}
			}
			else if (state == MonomorphizationState.Ready && !HasHirPublication(declaration)
				&& symbol.DeclaringUnit is { } readyUnit && FileContexts.TryGetValue(readyUnit, out var readyFile))
			{
				_unavailableHirBodies = _unavailableHirBodies.SetItem(declaration,
					new HirUnavailableBody(new HirBodyRevision(),
						WrittenOrigin(readyFile.FilePath, declaration.Span), HirUnavailableBodyKind.Unrepresented, []));
			}
		}
	}

	/// <summary>
	/// Projects independently checked MIR return dispositions to the
	/// exact declaration identities still consumed by LLVM. Terminal
	/// alternatives retain their original branch identities. A missing or
	/// invalid projection cannot authorize the selected transfer in LLVM.
	/// The result is local to this emission, not a reusable body cache.
	/// </summary>
	public IReadOnlyDictionary<FunctionDeclarationSyntax, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>> PrepareVerifiedHeapReturnPlans()
	{
		var result = new Dictionary<FunctionDeclarationSyntax, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, plan) in PrepareVerifiedHeapCleanupPlans())
		{
			if (plan.PartialTerminalReleases is null && GetDirectHeapReturnPlan(declaration) is not null)
				result.Add(declaration, plan.Returns);
		}

		return result;
	}

	/// <summary>
	/// Projects terminal and direct jump obligations from the same strictly
	/// verified graph, retaining exact source identities for the adapter.
	/// </summary>
	public IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> PrepareVerifiedHeapCleanupPlans()
	{
		return PrepareVerifiedHeapCleanupPlans(new PreparedMirInspection(this));
	}

	/// <summary>
	/// Shares strict lowering and backing receipts with the executable
	/// body inventory of the same managed preparation.
	/// </summary>
	internal IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> PrepareVerifiedHeapCleanupPlans(PreparedMirInspection inspection)
	{
		var result = new Dictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan>(ReferenceEqualityComparer.Instance);
		var candidates = DirectHeapReturnPlans.Keys
			.Select(declaration => (Declaration: declaration, Plan: GetDirectHeapReturnPlan(declaration)!, Source: ResolveDirectSource(declaration)))
			.Where(candidate => _hirPublications.Contains(candidate.Source))
			.ToArray();
		var ordinaryCandidates = GetPublishedFunctionDeclarations()
			.Select(declaration => (Execution: declaration, Source: declaration))
			.Concat(_loweredOrdinaryCleanupSources.Where(pair => !HasHirPublication(pair.Key))
				.Select(pair => (Execution: pair.Key, Source: pair.Value)))
			.Where(candidate => GetDirectHeapReturnPlan(candidate.Execution) is null
				&& !_privateReleaseInputs.ContainsKey(candidate.Execution)
				&& _hirPublications.TryGetValue(candidate.Source, out var publication)
				&& CanProjectOrdinaryHeapCleanup(publication))
			.ToArray();
		if (Diagnostics.HasErrors || candidates.Length == 0 && ordinaryCandidates.Length == 0 && _privateReleaseInputs.Count == 0)
			return result;

		var effects = inspection.Effects;
		var verified = new Dictionary<IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>,
			(VerifiedHeapCleanupPlan Plan, ScalarHirBuilder.Publication Publication, MirBody Graph, IReadOnlySet<MirExitSite> ProjectedExits, bool CoversAllReleases)>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, plan, source) in candidates)
		{
			if (verified.ContainsKey(plan))
				continue;

			var publication = _hirPublications.GetValueOrDefault(source)!;
			var inspected = inspection.Lower(publication.Body);
			var projectedExits = new HashSet<MirExitSite>();
			if (inspected.Result is MirLoweredBody lowered
				&& MatchesVerifiedBackingDispositions(publication, lowered.Body, inspected.Dispositions)
				&& ProjectVerifiedHeapReturns(publication, lowered.Body, plan, projectedExits) is { } projection
				&& ProjectVerifiedDirectJumps(publication, lowered.Body, projectedExits: projectedExits) is { } jumps
				&& ProjectVerifiedScopeCompletions(publication, lowered.Body, projectedExits: projectedExits) is { } completions
				&& ProjectVerifiedCleanupBoundaries(publication, lowered.Body, declaration, projectedExits: projectedExits) is { } boundaries
				&& CoversConditionalBackingExits(lowered.Body.ExitCleanup, projectedExits))
			{
				verified.Add(plan, (new VerifiedHeapCleanupPlan(projection, jumps.Releases, completions, boundaries),
					publication, lowered.Body, projectedExits.ToImmutableHashSet(), CoversOrdinaryBackingExits(lowered.Body.ExitCleanup, projectedExits)));
			}
		}

		// Post-binding lowering preserves the original plan and syntax
		// identities under the new callable container. Share only completed
		// projections whose independent execution-site checks succeeded.
		var completedExact = new Dictionary<VerifiedHeapCleanupPlan, VerifiedHeapCleanupPlan>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, plan) in DirectHeapReturnPlans)
		{
			if (!verified.TryGetValue(plan, out var verifiedPlan))
				continue;

			var projection = verifiedPlan.Plan;
			// Complete MIR coverage is not enough: the actual source adapter
			// must also preserve every selected return, jump and owner group.
			// Keep the previous bounded projection if reconstruction requires
			// a mapping not yet expressible by the exact-transfer adapter.
			if (verifiedPlan.CoversAllReleases
				&& ProjectOrdinaryExecutionReturns(declaration, verifiedPlan.Publication, projection.Returns,
					projection.DirectJumpReleases, projection.NormalScopeReleases) is { } executableReturns
				&& executableReturns.Keys.All(projection.Returns.ContainsKey)
				&& ProjectOrdinaryIterators(declaration, verifiedPlan.Publication, verifiedPlan.Graph, verifiedPlan.ProjectedExits) is { } iterators)
			{
				if (completedExact.TryGetValue(projection, out var shared)
					&& SameCleanupMap(shared.StructuralIterators, iterators, (left, right) => left == right))
				{
					projection = shared;
				}
				else
				{
					var complete = projection with { IsCompleteExactCleanup = true, StructuralIterators = iterators };
					completedExact.TryAdd(projection, complete);
					projection = complete;
				}
			}
			else if (verifiedPlan.Publication.Body.Operations.OfType<HirForeach>().Any(loop => loop.RequiresIteratorCleanup))
			{
				// An admitted owning iterator requires a mapped value drop
				// program on the actual execution container, not just its
				// original binding. Never downgrade that proof to fallback.
				continue;
			}

			result.Add(declaration, projection);
		}

		// Detached ordinary returns cannot carry a backing to the caller.
		// The same verified projection supplies their release complement,
		// without inventing an exact backing-transfer claim in HIR.
		var ordinaryGraphs = new Dictionary<FunctionDeclarationSyntax, MirBody?>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, source) in ordinaryCandidates)
		{
			var publication = _hirPublications.GetValueOrDefault(source)!;
			if (!ordinaryGraphs.TryGetValue(source, out var graph))
			{
				var inspected = inspection.Lower(publication.Body);
				graph = inspected.Result is MirLoweredBody lowered
					&& MatchesVerifiedBackingDispositions(publication, lowered.Body, inspected.Dispositions) ? lowered.Body : null;
				ordinaryGraphs.Add(source, graph);
			}

			if (graph is null)
				continue;

			var projectedExits = new HashSet<MirExitSite>();
			if (ProjectVerifiedDirectJumps(publication, graph, projectedExits: projectedExits) is { } jumps
				&& ProjectVerifiedScopeCompletions(publication, graph, projectedExits: projectedExits) is { } completions
				&& ProjectOrdinaryFallthrough(publication, graph, completions, projectedExits) is { } fallthrough
				&& ProjectVerifiedHeapReturns(publication, graph, projectedExits: projectedExits, requireExactSelection: false,
					implicitTerminal: fallthrough.Terminal) is { } returns
				&& ProjectVerifiedCleanupBoundaries(publication, graph, declaration, projectedExits: projectedExits) is { } boundaries
				&& CoversOrdinaryBackingExits(graph.ExitCleanup, projectedExits)
				&& ProjectOrdinaryIterators(declaration, publication, graph, projectedExits) is { } iterators
				&& ProjectOrdinaryExecutionReturns(declaration, publication, returns, jumps.Releases, fallthrough.Completions) is { } executableReturns)
			{
				result.Add(declaration, new VerifiedHeapCleanupPlan(executableReturns, jumps.Releases, fallthrough.Completions, boundaries)
				{
					IsCompleteOrdinaryCleanup = true,
					StructuralIterators = iterators,
					HasVerifiedVoidFallthrough = publication.Body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity) ? fallthrough.Terminal.HasValue : null
				});
			}
		}

		// Recheck the exact provisional input at the emitter boundary.
		// No complete HIR/MIR publication is inferred from this subset.
		var completedPartial = new Dictionary<ScalarHirBuilder.Publication, VerifiedHeapCleanupPlan>(ReferenceEqualityComparer.Instance);
		var partialByInput = new Dictionary<ScalarHirBuilder.Publication, VerifiedHeapCleanupPlan>(ReferenceEqualityComparer.Instance);
		var reachablePrivateDeclarations = GetReachablePublishedFunctions();
		foreach (var (declaration, input) in _privateReleaseInputs)
		{
			if (result.ContainsKey(declaration) || GetDirectHeapReturnPlan(declaration) is not null
				|| !reachablePrivateDeclarations.Contains(declaration))
				continue;

			// An iterator-free projection has no syntax-keyed release
			// identities that differ between the original and lowered body.
			if (partialByInput.TryGetValue(input, out var aliased)
				&& aliased is not null && aliased.StructuralIterators.Count == 0)
			{
				result.Add(declaration, aliased);
				continue;
			}

			// Verify each container independently before sharing its immutable
			// projection. Rebuilt terminal or action identities must retain
			// their own checked program.
			if (ProjectPrivateBackingReleases(input, effects, declaration) is not { } partial)
				continue;

			if (completedPartial.TryGetValue(input, out var shared)
				&& partial.StructuralIterators.Count == 0
				&& shared is not null && shared.StructuralIterators.Count == 0
				&& SamePartialCleanup(shared, partial))
			{
				partial = shared;
			}
			else if (partial.IsCompletePartialCleanup)
			{
				completedPartial.TryAdd(input, partial);
			}

			partialByInput.TryAdd(input, partial);
			result.Add(declaration, partial);
		}

		return result;
	}

	/// <summary>
	/// Resolves the published HIR declaration whose selected plan is shared
	/// by an executable rebuilt callable container.
	/// </summary>
	private FunctionDeclarationSyntax ResolveDirectSource(FunctionDeclarationSyntax declaration)
	{
		var sourceNode = _executionDeclarationOrigins.GetValueOrDefault(declaration, declaration);
		var source = sourceNode as FunctionDeclarationSyntax ?? declaration;
		if (_hirPublications.Contains(source))
		{
			return source;
		}

		if (_loweredOrdinaryCleanupSources.TryGetValue(declaration, out var lowerSource) && _hirPublications.Contains(lowerSource))
		{
			return lowerSource;
		}

		var plan = GetDirectHeapReturnPlan(declaration);
		if (plan is not null)
		{
			foreach (var pair in DirectHeapReturnPlans)
			{
				if (ReferenceEquals(pair.Value, plan) && _hirPublications.Contains(pair.Key))
				{
					return pair.Key;
				}
			}
		}

		return source;
	}

	private bool TryPublishInferredHeapReturn(FunctionDeclarationSyntax declaration, FunctionSymbol callable, HirAggregateBindings? aggregateInputs, TypeIdentity? specialization = null)
	{
		MirCallEffects? effects = null;
		ScalarHirBuilder.Publication? privateReleaseInput = null;
		ScalarHirBuilder.Publication? privateConditionalInput = null;
		var privatePredecessorInputs = new List<ScalarHirBuilder.Publication>();

		_privateReleaseInputs.Remove(declaration);

		var attempt = TryInfer(splitConditionalReturns: false, splitPredecessorReturns: false);
		var hasConditional = ContainsConditionalReturn(declaration.Body);

		if (attempt is null && hasConditional)
			attempt = TryInfer(splitConditionalReturns: true, splitPredecessorReturns: false);

		if (attempt is null && ContainsBranch(declaration.Body))
		{
			attempt = TryInfer(splitConditionalReturns: false, splitPredecessorReturns: true);
			if (attempt is null && hasConditional)
			{
				attempt = TryInfer(splitConditionalReturns: true, splitPredecessorReturns: true);
			}
		}

		if (attempt is not { } verified)
			return Reject();

		var graphEffects = effects?.ForBackingInferenceCaller(verified.Publication.Body);
		if (MirOwnershipFlowFacts.Capture(verified.Graph, graphEffects) is not { } graphFacts
			|| graphFacts.Revision != verified.Graph.Revision)
			return Reject();

		if (ProjectVerifiedHeapReturns(verified.Publication, verified.Graph) is not { } plan
			|| !CanProjectConditionalAtomicExits(verified.Publication, verified.Graph, declaration, plan))
			return Reject();

		bool Reject()
		{
			if (privateReleaseInput is not null || privateConditionalInput is not null || privatePredecessorInputs.Count != 0)
			{
				// Prefer an explicitly checked split projection only when
				// its actual source shape and both terminal programs agree.
				// Preserve the original unsplit fallback for other bodies.
				effects ??= MirCallEffects.Analyze(this);
				if (privateConditionalInput is { } conditional && ProjectPrivateBackingReleases(conditional, effects, declaration) is not null)
				{
					_privateReleaseInputs[declaration] = conditional;
				}
				else
				{
					foreach (var predecessor in privatePredecessorInputs)
					{
						if (ProjectPrivateBackingReleases(predecessor, effects, declaration) is not { PartialSplitPredecessorReturns.Count: > 0 })
							continue;

						_privateReleaseInputs[declaration] = predecessor;
						break;
					}

					if (!_privateReleaseInputs.ContainsKey(declaration) && privateReleaseInput is { } input
						&& MirLowerer.InferVerifiedPrivateBackingReleases(input.Body, effects) is not null)
						_privateReleaseInputs[declaration] = input;
				}
			}

			return false;
		}

		// Replace the compatibility selection only after the inferred
		// graph has passed strict verification and every return maps to
		// its original syntax. A failed attempt leaves the old plan intact.
		DirectHeapReturnPlans[declaration] = plan;
		RemoveHirPublication(declaration);
		RegisterHirPublication(declaration, verified.Publication);

		return true;

		(ScalarHirBuilder.Publication Publication, MirBody Graph)? TryInfer(bool splitConditionalReturns, bool splitPredecessorReturns)
		{
			var builder = new ScalarHirBuilder(this, FileContexts[CurrentUnit!].FilePath, aggregateInputs,
				ownershipReady: true, inferBackingTransfers: true, splitConditionalReturns: splitConditionalReturns,
				splitPredecessorReturns: splitPredecessorReturns);
			if (builder.Build(declaration, callable) is not { } provisional
				|| !provisional.Body.Locals.Any(local => local.IsHeapAllocated))
				return null;

			var body = specialization is null ? provisional.Body : RefreshHirBodyIdentity(provisional.Body with
			{
				Root = provisional.Body.Root with
				{
					Origin = HirOrigin.Instantiated(
						WrittenOrigin(FileContexts[CurrentUnit!].FilePath, declaration.Span),
						specialization,
						GetSpecializationDemandOrigin(callable))
				},
				Specialization = specialization
			});
			// Structural foreach carries its selected calls in the iteration
			// plan rather than as separate HirCall operations.
			if (body.Operations.Any(operation => operation is HirCall or HirForeach { Selection.Enumerator: not null }))
				effects ??= MirCallEffects.Analyze(this);

			var privateInput = provisional with { Body = body };
			if (splitPredecessorReturns)
			{
				if (privateInput.HeapReturnSites.Values.Any(site => site.PredecessorStatements is not null))
				{
					privatePredecessorInputs.Add(privateInput);
				}
			}
			else if (splitConditionalReturns)
			{
				privateConditionalInput = privateInput;
			}
			else
			{
				privateReleaseInput = privateInput;
			}

			if (MirLowerer.InferVerifiedBackingTransfers(body, effects) is not { } inferred)
				return null;

			return (provisional with { Body = inferred.Source, HasInferredHeapReturns = true }, inferred.Graph);
		}

		static bool ContainsConditionalReturn(SyntaxNode? node)
		{
			return node is ReturnStatementSyntax { Expression: TernaryExpressionSyntax }
				|| node is not null && node.GetChildren().Any(ContainsConditionalReturn);
		}

		static bool ContainsBranch(SyntaxNode? node)
		{
			return node is IfStatementSyntax || node is not null && node.GetChildren().Any(ContainsBranch);
		}
	}

	/// <summary>
	/// Collects published functions reachable from a program entry point or
	/// an exported declaration through selected HIR calls. Unreferenced
	/// private helpers cannot become cleanup plans solely because a
	/// provisional release query mentions their body.
	/// </summary>
	private HashSet<FunctionDeclarationSyntax> GetReachablePublishedFunctions()
	{
		var list = GetPublishedFunctionDeclarations().ToList();
		foreach (var declaration in _privateReleaseInputs.Keys)
		{
			if (!list.Any(existing => ReferenceEquals(existing, declaration)))
				list.Add(declaration);
		}

		foreach (var declaration in DeclaredFunctionSymbols.Keys)
		{
			if (declaration.Name is "main" or "Main" && !list.Any(existing => ReferenceEquals(existing, declaration)))
				list.Add(declaration);
		}

		var declarations = list.ToArray();
		var byIdentity = new Dictionary<TypeIdentity, List<FunctionDeclarationSyntax>>();
		foreach (var declaration in declarations)
		{
			var symbol = DeclaredFunctionSymbols.GetValueOrDefault(declaration) ?? FindDeclaredExtensionSymbol(declaration);
			if (symbol is null)
				continue;

			var identity = GetSelectedCallableIdentity(symbol);
			if (!byIdentity.TryGetValue(identity, out var aliases))
			{
				aliases = [];
				byIdentity.Add(identity, aliases);
			}

			aliases.Add(declaration);
		}

		var reachable = new HashSet<FunctionDeclarationSyntax>(ReferenceEqualityComparer.Instance);
		var pending = new Queue<FunctionDeclarationSyntax>();
		foreach (var declaration in declarations)
		{
			var symbol = DeclaredFunctionSymbols.GetValueOrDefault(declaration) ?? FindDeclaredExtensionSymbol(declaration);
			var isEntry = declaration.Name is "main" or "Main";
			var isPrivateHelper = symbol?.IsExported != true && symbol?.Visibility is Cvolo.Core.AST.Base.Visibility.Private or null;
			if (!isEntry && isPrivateHelper)
				continue;

			if (reachable.Add(declaration))
				pending.Enqueue(declaration);
		}

		if (reachable.Count == 0)
			return new HashSet<FunctionDeclarationSyntax>(declarations, ReferenceEqualityComparer.Instance);

		while (pending.TryDequeue(out var declaration))
		{
			if (GetHirBodyResult(declaration) is not HirConcreteBody concrete)
				continue;

			foreach (var operation in concrete.Body.Operations)
			{
				if (operation is not HirCall call || !byIdentity.TryGetValue(call.Selection.Signature.Callable, out var targets))
					continue;

				foreach (var target in targets)
				{
					if (reachable.Add(target))
						pending.Enqueue(target);
				}
			}
		}

		var reachableInputs = new HashSet<ScalarHirBuilder.Publication>(ReferenceEqualityComparer.Instance);
		foreach (var declaration in reachable)
		{
			if (_privateReleaseInputs.TryGetValue(declaration, out var input))
				reachableInputs.Add(input);
		}

		foreach (var (declaration, input) in _privateReleaseInputs)
		{
			if (reachableInputs.Contains(input))
				reachable.Add(declaration);
		}

		return reachable;
	}

	private VerifiedHeapCleanupPlan? ProjectPrivateBackingReleases(ScalarHirBuilder.Publication input, MirCallEffects? effects, FunctionDeclarationSyntax declaration)
	{
		if (MirLowerer.InferVerifiedPrivateBackingReleases(input.Body, effects, out _, out var dispositions) is not { } verified)
			return null;

		var graph = verified.Graph;
		var releases = verified.Releases;
		if (!ReferenceEquals(graph.SourceRevision, input.Body.Revision))
			return null;

		if (!MirBackingReceipts.MatchesPrivate(graph, releases, dispositions)
			|| dispositions.Values.SelectMany(owners => owners).Any(owner => !input.HeapOwners.ContainsKey(owner.Local)
				|| owner.Kind == MirBackingDispositionKind.Unresolved
					&& IsUnresolvedOwnedLoan(owner.Local)))
			return null;

		bool IsUnresolvedOwnedLoan(HirLocalId local)
		{
			if (input.Body.StorageShapes.GetValueOrDefault(input.Body.Locals[local.Ordinal].Type) is not HirStructShape { Destructor: not null })
			{
				return false;
			}

			return input.Body.Operations.OfType<HirBorrow>().Any(borrow =>
				input.Body.GetOperation(borrow.Place) is HirLocalPlace place && place.Local == local);
		}

		var projectedExits = new HashSet<MirExitSite>();
		if (ProjectPrivateTerminalDispositions(input, graph, releases, dispositions, projectedExits) is not { } terminals)
			return null;

		if (ProjectVerifiedDirectJumps(input, graph, releases, dispositions, projectedExits) is not { } jumps
			|| ProjectVerifiedScopeCompletions(input, graph, releases, dispositions, projectedExits) is not { } completions
			|| ProjectVerifiedCleanupBoundaries(input, graph, declaration, releases, dispositions, projectedExits) is not { } boundaries)
			return null;

		var executableTerminals = ProjectPartialExecutionTerminals(declaration, input, terminals.Releases, terminals.Unresolved,
			terminals.SplitReturns, terminals.PredecessorReturns, jumps.Releases, completions);

		IReadOnlyDictionary<ForEachStatementSyntax, VerifiedStructuralIterator>? iterators = null;
		if (input.Body.Operations.OfType<HirForeach>().Any(loop => loop.RequiresIteratorCleanup))
		{
			var exhaustion = new HashSet<MirExitSite>();
			if (executableTerminals is null
				|| ProjectOrdinaryIterators(declaration, input, graph, projectedExits, releases, exhaustion) is not { } contracts
				|| exhaustion.Any(site => !dispositions.TryGetValue(site, out var active) || !active.IsEmpty))
				return null;

			projectedExits.UnionWith(exhaustion);
			iterators = contracts;
		}

		if (!CoversPrivateBackingExits(releases, dispositions, projectedExits))
			return null;

		return new VerifiedHeapCleanupPlan(ImmutableDictionary<ReturnStatementSyntax, HeapReturnSelection>.Empty,
			jumps.Releases, completions, boundaries)
		{
			IsCompletePartialCleanup = executableTerminals.HasValue,
			StructuralIterators = iterators ?? ImmutableDictionary<ForEachStatementSyntax, VerifiedStructuralIterator>.Empty,
			PartialTerminalReleases = executableTerminals?.Releases ?? terminals.Releases,
			PartialTerminalUnresolved = executableTerminals?.Unresolved ?? terminals.Unresolved,
			PartialSplitConditionalReturns = executableTerminals?.SplitReturns ?? terminals.SplitReturns,
			PartialSplitPredecessorReturns = executableTerminals?.PredecessorReturns ?? terminals.PredecessorReturns,
			PartialDirectJumpUnresolved = jumps.Unresolved
		};
	}

	/// <summary>
	/// Shares a complete partial projection only when all executable
	/// identities and ordered release and unresolved programs agree.
	/// The provisional input identity alone does not authorize reuse.
	/// </summary>
	private static bool SamePartialCleanup(VerifiedHeapCleanupPlan left, VerifiedHeapCleanupPlan right)
	{
		return left.IsCompletePartialCleanup && right.IsCompletePartialCleanup
			&& left.Returns.Count == 0 && right.Returns.Count == 0
			&& SameCleanupMap(left.DirectJumpReleases, right.DirectJumpReleases, SameCleanupSequence)
			&& SameCleanupMap(left.NormalScopeReleases, right.NormalScopeReleases, (first, second) =>
				SameCleanupSequence(first.Owners, second.Owners)
				&& SameCleanupSequence(first.ReleasedBackings, second.ReleasedBackings)
				&& SameCleanupSequence(first.UnresolvedBackings, second.UnresolvedBackings))
			&& SameCleanupMap(left.RoutedReleases, right.RoutedReleases, (first, second) =>
				SameCleanupSequence(first.Owners, second.Owners)
				&& SameCleanupSequence(first.ReleasedBackings, second.ReleasedBackings)
				&& SameCleanupSequence(first.UnresolvedBackings, second.UnresolvedBackings))
			&& SameCleanupMap(left.StructuralIterators, right.StructuralIterators, (first, second) => first == second)
			&& SameCleanupMap(left.PartialTerminalReleases, right.PartialTerminalReleases, SameCleanupSequence)
			&& SameCleanupMap(left.PartialTerminalUnresolved, right.PartialTerminalUnresolved, SameCleanupSequence)
			&& left.PartialSplitConditionalReturns is { } leftSplits
			&& right.PartialSplitConditionalReturns is { } rightSplits
			&& leftSplits.SetEquals(rightSplits)
			&& SameCleanupMap(left.PartialSplitPredecessorReturns, right.PartialSplitPredecessorReturns, SameCleanupSequence)
			&& SameCleanupMap(left.PartialDirectJumpUnresolved, right.PartialDirectJumpUnresolved, SameCleanupSequence);
	}

	/// <summary>
	/// Compares the projected edge keys and their checked programs.
	/// A missing map is distinct from a checked empty map.
	/// </summary>
	private static bool SameCleanupMap<TKey, TValue>(IReadOnlyDictionary<TKey, TValue>? left, IReadOnlyDictionary<TKey, TValue>? right, Func<TValue, TValue, bool> equals)
		where TKey : notnull
	{
		if (ReferenceEquals(left, right))
			return true;

		return left is not null && right is not null && left.Count == right.Count
			&& left.All(pair => right.TryGetValue(pair.Key, out var value) && equals(pair.Value, value));
	}

	/// <summary>
	/// Cleanup order and exact source identities are part of the program.
	/// </summary>
	private static bool SameCleanupSequence<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) where T : SyntaxNode
	{
		return Enumerable.SequenceEqual(left, right, ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// The ordinary source adapter admits detached return values and
	/// lexical heap owners with unique storage names. Action and error
	/// routes additionally require the exact lowered execution container.
	/// Indexed foreach retains its source iteration declarations; structural
	/// iteration additionally maps its checked hidden iterator lifetime.
	/// </summary>
	private static bool CanProjectOrdinaryHeapCleanup(ScalarHirBuilder.Publication publication)
	{
		var body = publication.Body;
		return publication.HasUniqueCleanupNames && !publication.HeapOwners.IsEmpty
			&& MirCallEffects.IsDetachedResult(body.Signature.ReturnType, body.StorageShapes)
			&& !body.AllowsUnsafe && body.ConstructorOwner is null && body.DestructorOwner is null
			&& body.NativeExport is null && body.LambdaOrigin is null && body.ForwardingThunk is null
			&& !body.Operations.Any(operation => operation is HirBlock { IsUnsafe: true })
			&& body.Operations.OfType<HirReturn>().All(returned => !returned.HasExactBackingSelection
				&& returned.TransferredBackings.IsEmpty && publication.HeapReturnSites.ContainsKey(returned.Id));
	}

	/// <summary>
	/// Relates structural loops to their bound occurrence and verified
	/// hidden iterator lifetime. Exhaustion and local break share the
	/// existing guarded common exit; outward jumps and returns clean
	/// the iterator in lexical order. Other hidden-owner routes remain
	/// outside the ordinary source adapter.
	/// </summary>
	private static IReadOnlyDictionary<ForEachStatementSyntax, VerifiedStructuralIterator>? ProjectOrdinaryIterators(
		FunctionDeclarationSyntax declaration, ScalarHirBuilder.Publication publication, MirBody graph, IReadOnlySet<MirExitSite> projectedExits,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>? privateReleases = null, HashSet<MirExitSite>? iteratorExhaustions = null)
	{
		var expected = new Dictionary<ForEachStatementSyntax, VerifiedStructuralIterator>(ReferenceEqualityComparer.Instance);
		foreach (var loop in publication.Body.Operations.OfType<HirForeach>().Where(loop => loop.Selection.Enumerator is not null))
		{
			if (!publication.StructuralIteratorSites.TryGetValue(loop.Id, out var source)
				|| loop.Iterator is not { } local || loop.Selection.Enumerator is not { } selection
				|| !MatchesOrdinaryIteratorExits(graph, loop, local, projectedExits, privateReleases, iteratorExhaustions))
				return null;

			var contract = new VerifiedStructuralIterator(selection.GetEnumerator.ReturnType, loop.RequiresIteratorCleanup,
				source.GetEnumeratorFunctionName, source.MoveNextFunctionName, source.CurrentFunctionName);
			if (contract.GetEnumerator is null || contract.MoveNext is null || contract.Current is null
				|| !expected.TryAdd(source, contract))
				return null;
		}

		var result = ImmutableDictionary.CreateBuilder<ForEachStatementSyntax, VerifiedStructuralIterator>(ReferenceEqualityComparer.Instance);
		var covered = new HashSet<ForEachStatementSyntax>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<SyntaxNode>();
		pending.Push(declaration.Body);
		while (pending.TryPop(out var node))
		{
			if (node is LambdaExpressionSyntax)
				continue;

			if (node is ForEachStatementSyntax { EnumeratorTypeName: not null } loop)
			{
				var source = loop.ExecutionOrigin ?? loop;
				if (!expected.TryGetValue(source, out var contract) || !contract.MatchesSelection(loop) || !covered.Add(source))
					return null;

				// A hidden owning value has an executable drop obligation.
				// Keep its actual loop occurrence, not merely the binding origin.
				// Nonowning selections can share the checked origin contract.
				var key = contract.RequiresDestruction ? loop : source;
				if (!result.TryAdd(key, contract))
					return null;
			}

			foreach (var child in node.GetChildren())
			{
				pending.Push(child);
			}
		}

		return covered.Count == expected.Count ? result.ToImmutable() : null;
	}

	/// <summary>
	/// Owned iterator destruction occurs on MoveNext false and mapped
	/// direct jumps or terminal exits. A nonowning iterator has no
	/// destruction obligation. The graph has already passed verification.
	/// </summary>
	internal static bool MatchesOrdinaryIteratorExits(MirBody graph, HirForeach loop, HirLocalId local, IReadOnlySet<MirExitSite> projectedExits,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>? privateReleases = null, HashSet<MirExitSite>? iteratorExhaustions = null)
	{
		var scope = graph.Scopes.Single(item => item.Id == loop.LoopScope);
		if (loop.RequiresIteratorCleanup ? !scope.OwnedCleanup.SequenceEqual(new[] { local }) : !scope.OwnedCleanup.IsEmpty)
			return false;

		// A partial result contains empty as well as nonempty checked exits.
		// Check the expected graph edges independently so a missing drop
		// cannot be mistaken for an edge that never exits the iterator.
		if (privateReleases is not null && loop.RequiresIteratorCleanup)
		{
			if (MirControlFlow.Create(graph) is not { } flow)
				return false;

			foreach (var block in graph.Blocks.Where(block => flow.IsReachable(block.Id)))
			{
				if (block.Terminator is MirReturn returned && returned.ExitedScopes.Contains(loop.LoopScope)
					&& !HasIteratorDrop(new MirExitSite(block.Id, null)))
					return false;

				foreach (var edge in MirControlFlow.Successors(block.Terminator))
				{
					if (edge.ExitedScopes.Contains(loop.LoopScope) && !HasIteratorDrop(new MirExitSite(block.Id, edge.Target)))
						return false;
				}
			}

			bool HasIteratorDrop(MirExitSite site)
			{
				return privateReleases.TryGetValue(site, out var obligations)
					&& obligations.Count(owner => owner.Local == local && owner.DestroysValue && !owner.ReleasesBacking) == 1;
			}
		}

		var exhaustion = 0;
		MirExitSite? exhaustionSite = null;
		foreach (var (site, obligations) in privateReleases ?? graph.ExitCleanup)
		{
			var owners = obligations.Where(owner => owner.Local == local).ToArray();
			if (owners.Length == 0)
				continue;

			if (!loop.RequiresIteratorCleanup || owners.Length != 1 || !owners[0].DestroysValue || owners[0].ReleasesBacking)
				return false;

			var block = graph.Blocks[site.Source.Ordinal];
			if (block.Terminator is MirBranch branch && site.Target == branch.WhenFalse.Target
				&& branch.WhenFalse.ExitedScopes.Contains(loop.LoopScope)
				&& graph.Blocks[branch.Condition.Block.Ordinal].Instructions[branch.Condition.Ordinal] is MirIteratorInvoke
				{ Phase: MirIteratorPhase.MoveNext } invoke && invoke.Iterator == local)
			{
				// The implicit loop exit can discharge only this hidden
				// owner in a partial program. Heap dispositions still need
				// their independently mapped source edge.
				if (privateReleases is not null && obligations.Length != 1)
					return false;

				exhaustion++;
				exhaustionSite = site;
				continue;
			}

			if (!projectedExits.Contains(site))
				return false;

			if (block.Terminator is MirReturn returned && returned.ExitedScopes.Contains(loop.LoopScope))
				continue;

			if (block.Terminator is MirGoto { SourceJump: not null } jump && jump.Edge.ExitedScopes.Contains(loop.LoopScope))
				continue;

			return false;
		}

		if (exhaustion != (loop.RequiresIteratorCleanup ? 1 : 0))
			return false;

		if (exhaustionSite is { } completed)
			iteratorExhaustions?.Add(completed);

		return true;
	}

	/// <summary>
	/// Projects checked returns to their exact executable syntax copies.
	/// A rebuilt return uses its explicit cleanup origin, never its span
	/// or position. Every source return, direct jump and backing owner
	/// must have a corresponding executable occurrence before publication.
	/// </summary>
	private static IReadOnlyDictionary<ReturnStatementSyntax, T>? ProjectOrdinaryExecutionReturns<T>(
		FunctionDeclarationSyntax declaration, ScalarHirBuilder.Publication publication,
		IReadOnlyDictionary<ReturnStatementSyntax, T> returns,
		IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>> jumps,
		IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> completions)
	{
		var sourceReturns = new Dictionary<ReturnStatementSyntax, T>(ReferenceEqualityComparer.Instance);
		foreach (var (returned, selection) in returns)
		{
			if (!sourceReturns.TryAdd(returned.CleanupOrigin ?? returned, selection))
				return null;
		}

		var expectedOwners = publication.HeapOwners.Values.Select(owner => owner.CleanupOrigin ?? owner)
			.ToHashSet(ReferenceEqualityComparer.Instance);
		var pending = new Stack<SyntaxNode>();
		pending.Push(declaration.Body);
		var result = ImmutableDictionary.CreateBuilder<ReturnStatementSyntax, T>(ReferenceEqualityComparer.Instance);
		var coveredReturns = new HashSet<ReturnStatementSyntax>(ReferenceEqualityComparer.Instance);
		var coveredOwners = new HashSet<VariableDeclarationSyntax>(ReferenceEqualityComparer.Instance);
		var coveredJumps = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
		var coveredCompletions = new HashSet<VerifiedHeapScopeCompletion>(ReferenceEqualityComparer.Instance);
		while (pending.TryPop(out var node))
		{
			if (node is LambdaExpressionSyntax)
				continue;

			// A prebinding defer splice can already be executable, but
			// a raw protected statement still requires post-binding lowering.
			if (node is TryStatementSyntax or DeferStatementSyntax or UnsafeBlockStatementSyntax)
				return null;

			if (node is ReturnStatementSyntax returned)
			{
				var identity = returned.CleanupOrigin ?? returned;
				if (!sourceReturns.TryGetValue(identity, out var selection)
					|| !result.TryAdd(returned, selection))
					return null;

				coveredReturns.Add(identity);
			}

			if (node is VariableDeclarationSyntax { Initializer: HeapAllocationExpressionSyntax or HeapArrayAllocationExpressionSyntax } owner)
			{
				var identity = owner.CleanupOrigin ?? owner;
				if (!expectedOwners.Contains(identity))
					return null;

				coveredOwners.Add(identity);
			}

			if (jumps.ContainsKey(node))
				coveredJumps.Add(node);

			// The emitter discharges these declarations as one lexical
			// group. A rewritten container must not split or reorder it.
			var declarations = node switch
			{
				BlockStatementSyntax block => block.Statements.OfType<VariableDeclarationSyntax>(),
				ForStatementSyntax loop => new[] { loop.Initializer }.AsEnumerable(),
				SwitchCaseSyntax branch => branch.Body.OfType<VariableDeclarationSyntax>(),
				_ => null
			};
			if (declarations is not null && !CoverOrdinaryScope(declarations, completions, coveredCompletions))
				return null;

			foreach (var child in node.GetChildren())
			{
				pending.Push(child);
			}
		}

		if (coveredReturns.Count != sourceReturns.Count || coveredJumps.Count != jumps.Count
			|| !expectedOwners.SetEquals(coveredOwners) || completions.Values.Any(completion => !coveredCompletions.Contains(completion)))
			return null;

		return result.ToImmutable();
	}

	/// <summary>
	/// Matches the normal completion program to the declarations that
	/// actually share a source cleanup scope, including generated copies.
	/// An empty or already routed scope creates no new backing authority.
	/// </summary>
	internal static bool CoverOrdinaryScope(IEnumerable<VariableDeclarationSyntax> declarations,
		IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> completions,
		HashSet<VerifiedHeapScopeCompletion> covered)
	{
		var identities = declarations
			.Where(declaration => declaration.Initializer is HeapAllocationExpressionSyntax or HeapArrayAllocationExpressionSyntax)
			.Reverse().Select(declaration => declaration.CleanupOrigin ?? declaration).ToArray();
		var completion = identities.Select(identity => completions.GetValueOrDefault(identity)).FirstOrDefault(plan => plan is not null);
		if (completion is null)
			return true;

		if (!identities.SequenceEqual(completion.Owners, ReferenceEqualityComparer.Instance)
			|| identities.Any(identity => !ReferenceEquals(completions.GetValueOrDefault(identity), completion)))
			return false;

		covered.Add(completion);
		return true;
	}

	/// <summary>
	/// A source-less void terminal represents normal completion of the
	/// root block, not another source return. Map its ordered releases
	/// to that block's existing lexical cleanup; parameter cleanup stays
	/// in the function epilogue. Absence of a terminal is distinct from
	/// a checked terminal with no heap obligations.
	/// </summary>
	private static (MirBlockId? Terminal, IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> Completions)? ProjectOrdinaryFallthrough(
		ScalarHirBuilder.Publication publication, MirBody graph, IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> completions,
		HashSet<MirExitSite> projectedExits)
	{
		var terminals = graph.Blocks.Where(block => block.Terminator is MirReturn { SourceReturn: null }).ToArray();
		if (terminals.Length == 0)
			return (null, completions);

		if (terminals.Length != 1 || !graph.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			return null;

		var block = terminals[0];
		var returned = (MirReturn)block.Terminator;
		if (block.Scope != graph.RootScope || returned.Origin != publication.Body.Root.Origin
			|| returned.Value is not null || returned.HasExactBackingSelection || !returned.TransferredBackings.IsEmpty
			|| returned.ExitedScopes.Length != 1 || returned.ExitedScopes[0] != graph.RootScope)
			return null;

		var root = graph.Scopes.Single(scope => scope.Id == graph.RootScope);
		var owners = new List<VariableDeclarationSyntax>();
		foreach (var local in root.OwnedCleanup.Where(local => graph.Locals[local.Ordinal].IsHeapAllocated))
		{
			if (!publication.HeapOwners.TryGetValue(local, out var declaration))
				return null;

			owners.Add(declaration);
		}

		var released = ProjectBackingReleases(publication, graph, returned.CleanupOperations);
		if (released is null || !owners.SequenceEqual(released, ReferenceEqualityComparer.Instance))
			return null;

		var identities = owners.Select(owner => owner.CleanupOrigin ?? owner).ToImmutableArray();
		if (identities.Distinct(ReferenceEqualityComparer.Instance).Count() != identities.Length)
			return null;

		var result = completions.ToImmutableDictionary(ReferenceEqualityComparer.Instance).ToBuilder();
		var completion = new VerifiedHeapScopeCompletion(identities, identities);
		foreach (var identity in identities)
		{
			if (!result.TryAdd(identity, completion))
				return null;
		}

		projectedExits.Add(new MirExitSite(block.Id, null));
		return (block.Id, result.ToImmutable());
	}

	/// <summary>
	/// Every actual heap release of a complete plan needs an
	/// exact source edge. Ordinary value destruction is still guarded by
	/// the source emitter and is not a backing release selection.
	/// </summary>
	internal static bool CoversOrdinaryBackingExits(
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> obligations, IReadOnlySet<MirExitSite> projectedExits)
	{
		return obligations.All(pair => pair.Value.All(owner => !owner.ReleasesBacking) || projectedExits.Contains(pair.Key));
	}

	/// <summary>
	/// Complete source projections must agree with the exact active
	/// reservations verified by the solver on every executable edge.
	/// A nonterminal edge cannot transfer backing; unreachable edges
	/// cannot authorize an elaborated release without activation evidence.
	/// </summary>
	private static bool MatchesVerifiedBackingDispositions(ScalarHirBuilder.Publication publication, MirBody graph,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		if (!ReferenceEquals(graph.SourceRevision, publication.Body.Revision) || !MirBackingReceipts.Matches(graph, dispositions))
			return false;

		foreach (var (site, owners) in dispositions)
		{
			var obligations = graph.ExitCleanup.GetValueOrDefault(site, []).Where(owner => owner.ReleasesBacking).ToArray();
			var releases = owners.Where(owner => owner.Kind == MirBackingDispositionKind.Release).ToArray();
			if (!MatchesAtomicBackingReceipts(obligations, releases) || owners.Any(owner => !publication.HeapOwners.ContainsKey(owner.Local)))
				return false;
		}

		return true;
	}

	/// <summary>
	/// A source heap declaration currently publishes one runtime flag
	/// only after successful formation. It can represent absence versus
	/// a complete value, not acquired but unpublished backing.
	/// </summary>
	internal static bool CanProjectAtomicBackingRelease(MirLocalCleanup owner)
	{
		return owner.ReleasesBacking && owner.DestroysValue && !owner.MayBeUnpublished
			&& owner.ConditionalBacking == owner.ConditionalValue;
	}

	/// <summary>
	/// The symbolic obligations and independently checked disposition
	/// receipts must identify the same ordered atomic release program.
	/// In particular, an absent path must not hide a reserved-only path.
	/// </summary>
	internal static bool MatchesAtomicBackingReceipts(IReadOnlyList<MirLocalCleanup> obligations, IReadOnlyList<MirBackingDisposition> releases)
	{
		if (obligations.Count != releases.Count)
			return false;

		for (var index = 0; index < obligations.Count; index++)
		{
			var obligation = obligations[index];
			var receipt = releases[index];
			if (!CanProjectAtomicBackingRelease(obligation) || receipt.Kind != MirBackingDispositionKind.Release
				|| obligation.Local != receipt.Local || obligation.ConditionalBacking != receipt.ConditionalBacking
				|| obligation.ConditionalValue != receipt.ConditionalValue || obligation.MayBeUnpublished != receipt.MayBeUnpublished)
				return false;
		}

		return true;
	}

	/// <summary>
	/// A mixed atomic release may only reach the source emitter through
	/// a mapped executable edge. An omitted conditional scope or action
	/// must not silently use the historical blanket cleanup path.
	/// </summary>
	internal static bool CoversConditionalBackingExits(
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> obligations, IReadOnlySet<MirExitSite> projectedExits)
	{
		return obligations.All(pair => pair.Value.All(owner => !owner.ReleasesBacking
			|| !owner.ConditionalBacking && !owner.ConditionalValue && !owner.MayBeUnpublished)
			|| projectedExits.Contains(pair.Key));
	}

	/// <summary>
	/// Before publishing a newly admitted conditional source selection,
	/// require its actual source projection. The emission boundary
	/// repeats the check on the executable source container.
	/// </summary>
	private bool CanProjectConditionalAtomicExits(ScalarHirBuilder.Publication publication, MirBody graph,
		FunctionDeclarationSyntax declaration, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection> plan)
	{
		var requiresIteratorCleanup = publication.Body.Operations.OfType<HirForeach>().Any(loop => loop.RequiresIteratorCleanup);
		if (!requiresIteratorCleanup && CoversConditionalBackingExits(graph.ExitCleanup, new HashSet<MirExitSite>()))
			return true;

		var projectedExits = new HashSet<MirExitSite>();
		if (ProjectVerifiedHeapReturns(publication, graph, plan, projectedExits) is not { } returns
			|| ProjectVerifiedDirectJumps(publication, graph, projectedExits: projectedExits) is not { } jumps
			|| ProjectVerifiedScopeCompletions(publication, graph, projectedExits: projectedExits) is not { } completions
			|| ProjectVerifiedCleanupBoundaries(publication, graph, declaration, projectedExits: projectedExits) is null
			|| !CoversConditionalBackingExits(graph.ExitCleanup, projectedExits))
			return false;

		return !requiresIteratorCleanup || CoversOrdinaryBackingExits(graph.ExitCleanup, projectedExits)
			&& ProjectOrdinaryExecutionReturns(declaration, publication, returns, jumps.Releases, completions) is { } executableReturns
			&& executableReturns.Keys.All(returns.ContainsKey)
			&& ProjectOrdinaryIterators(declaration, publication, graph, projectedExits) is not null;
	}

	/// <summary>
	/// Maps independently verified releases to exact source exits.
	/// No returned owner is selected and the provisional graph is not
	/// published. Every nonempty edge must have an executable source site.
	/// </summary>

	/// <summary>
	/// Both halves of a partial terminal must map to the same actual
	/// execution return. Unresolved is a positive disposition record,
	/// not the complement of the release names. Split predecessor
	/// replay still requires the original executable statement identities.
	/// </summary>
	private static (IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>> Releases,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>> Unresolved,
		IReadOnlySet<ReturnStatementSyntax> SplitReturns,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>> PredecessorReturns)? ProjectPartialExecutionTerminals(
		FunctionDeclarationSyntax declaration, ScalarHirBuilder.Publication input,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>> releases,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>> unresolved,
		IReadOnlySet<ReturnStatementSyntax> splitReturns,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>> predecessorReturns,
		IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>> jumps,
		IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> completions)
	{
		if (ProjectOrdinaryExecutionReturns(declaration, input, releases, jumps, completions) is not { } actualReleases
			|| ProjectOrdinaryExecutionReturns(declaration, input, unresolved, jumps, completions) is not { } actualUnresolved
			|| !actualReleases.Keys.ToHashSet(ReferenceEqualityComparer.Instance).SetEquals(actualUnresolved.Keys))
			return null;

		var splits = ImmutableHashSet.CreateBuilder<ReturnStatementSyntax>(ReferenceEqualityComparer.Instance);
		var predecessors = ImmutableDictionary.CreateBuilder<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>>(ReferenceEqualityComparer.Instance);
		foreach (var returned in actualReleases.Keys)
		{
			var origin = returned.CleanupOrigin ?? returned;
			var original = releases.Keys.SingleOrDefault(candidate => ReferenceEquals(candidate.CleanupOrigin ?? candidate, origin));
			if (original is null)
				return null;

			if (splitReturns.Contains(original))
			{
				if (returned.Expression is not TernaryExpressionSyntax)
					return null;

				splits.Add(returned);
			}

			if (predecessorReturns.TryGetValue(original, out var suffix))
			{
				if (!ReferenceEquals(returned, original))
					return null;

				predecessors.Add(returned, suffix);
			}
		}

		return (actualReleases, actualUnresolved, splits.ToImmutable(), predecessors.ToImmutable());
	}

	/// <summary>
	/// Projects every physical terminal. Conditional or predecessor arms
	/// share a source program only when their ordered release and unresolved
	/// sets agree. A replay also requires the same exact suffix identities.
	/// </summary>
	internal static (IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>> Releases,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>> Unresolved,
		IReadOnlySet<ReturnStatementSyntax> SplitReturns,
		IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>> PredecessorReturns)? ProjectPrivateTerminalDispositions(
		ScalarHirBuilder.Publication input, MirBody graph, IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> releases,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions, HashSet<MirExitSite> projectedExits)
	{
		if (!ReferenceEquals(graph.SourceRevision, input.Body.Revision))
			return null;

		var returns = ImmutableDictionary.CreateBuilder<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>(ReferenceEqualityComparer.Instance);
		var unresolved = ImmutableDictionary.CreateBuilder<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>(ReferenceEqualityComparer.Instance);
		var arms = new Dictionary<ReturnStatementSyntax, HashSet<ScalarHirBuilder.HeapReturnArm>>(ReferenceEqualityComparer.Instance);
		var replays = new Dictionary<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>?>(ReferenceEqualityComparer.Instance);
		var terminals = new HashSet<HirOperationId>();
		var sites = new HashSet<MirExitSite>();
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is not MirReturn returned)
				continue;

			var exit = new MirExitSite(block.Id, null);
			if (returned.SourceReturn is not { } site || !input.HeapReturnSites.TryGetValue(site, out var identity)
				|| !terminals.Add(site)
				|| ProjectPrivateEdgeReleases(input, releases, exit) is not { } owners
				|| !dispositions.TryGetValue(exit, out var active)
				|| active.Any(owner => !input.HeapOwners.ContainsKey(owner.Local)
					|| owner.Kind is not (MirBackingDispositionKind.Release or MirBackingDispositionKind.Unresolved)))
				return null;

			var unknown = active.Where(owner => owner.Kind == MirBackingDispositionKind.Unresolved)
				.Select(owner => input.HeapOwners[owner.Local]).ToImmutableArray();
			if (!arms.TryGetValue(identity.Syntax, out var alternatives))
			{
				alternatives = [];
				arms.Add(identity.Syntax, alternatives);
				replays.Add(identity.Syntax, identity.PredecessorStatements);
				returns.Add(identity.Syntax, owners);
				unresolved.Add(identity.Syntax, unknown);
			}
			else if (!returns[identity.Syntax].SequenceEqual(owners, ReferenceEqualityComparer.Instance)
				|| !unresolved[identity.Syntax].SequenceEqual(unknown, ReferenceEqualityComparer.Instance)
				|| (replays[identity.Syntax] is null) != (identity.PredecessorStatements is null)
				|| replays[identity.Syntax] is { } replay && !replay.SequenceEqual(identity.PredecessorStatements!, ReferenceEqualityComparer.Instance))
			{
				return null;
			}

			if (!alternatives.Add(identity.Arm))
				return null;

			sites.Add(exit);
		}

		if (terminals.Count != input.HeapReturnSites.Count || terminals.Count != input.Body.Operations.OfType<HirReturn>().Count())
			return null;

		var split = ImmutableHashSet.CreateBuilder<ReturnStatementSyntax>(ReferenceEqualityComparer.Instance);
		var predecessors = ImmutableDictionary.CreateBuilder<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>>(ReferenceEqualityComparer.Instance);
		foreach (var (syntax, alternatives) in arms)
		{
			var replay = replays[syntax];
			if (alternatives.Count == 1 && alternatives.Contains(ScalarHirBuilder.HeapReturnArm.Single) && replay is null)
				continue;

			if (alternatives.Count != 2 || !alternatives.Contains(ScalarHirBuilder.HeapReturnArm.Then)
				|| !alternatives.Contains(ScalarHirBuilder.HeapReturnArm.Else))
				return null;

			if (replay is not null && syntax.Expression is IdentifierExpressionSyntax)
				predecessors.Add(syntax, replay);
			else if (replay is null && syntax.Expression is TernaryExpressionSyntax)
				split.Add(syntax);
			else
				return null;
		}

		projectedExits.UnionWith(sites);
		return (returns.ToImmutable(), unresolved.ToImmutable(), split.ToImmutable(), predecessors.ToImmutable());
	}

	/// <summary>
	/// Every selected backing release or unresolved reservation needs a
	/// successfully mapped source exit. Ordinary value-only destruction
	/// travels with the checked graph and needs no backing projection.
	/// Empty administrative edges need no source cleanup operation.
	/// </summary>
	internal static bool CoversPrivateBackingExits(
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> releases,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions,
		IReadOnlySet<MirExitSite> projectedExits)
	{
		return releases.All(pair => !pair.Value.Any(owner => owner.ReleasesBacking) || projectedExits.Contains(pair.Key))
			&& dispositions.All(pair => pair.Value.IsEmpty || projectedExits.Contains(pair.Key));
	}

	/// <summary>
	/// Recovers source identities from the independently checked symbolic
	/// obligations. An absent edge is not evidence for an empty release.
	/// </summary>
	private static IReadOnlyList<VariableDeclarationSyntax>? ProjectPrivateEdgeReleases(ScalarHirBuilder.Publication publication,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> releases, MirExitSite site)
	{
		if (!releases.TryGetValue(site, out var owners))
			return null;

		var result = new List<VariableDeclarationSyntax>();
		foreach (var owner in owners)
		{
			if (!owner.DestroysValue)
				return null;

			// Ordinary value destruction accompanies the backing release
			// on routed boundaries but is not itself a heap selection.
			if (!owner.ReleasesBacking)
				continue;

			if (!publication.HeapOwners.TryGetValue(owner.Local, out var declaration)
				|| result.Contains(declaration, ReferenceEqualityComparer.Instance))
				return null;

			result.Add(declaration);
		}

		return result.AsReadOnly();
	}

	/// <summary>
	/// The final jump edge supplies its own releases, independently of
	/// any intermediate cleanup boundaries on the same source transfer.
	/// </summary>
	private (IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>> Releases, IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>> Unresolved)? ProjectVerifiedDirectJumps(
		ScalarHirBuilder.Publication publication, MirBody graph, IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>? privateReleases = null,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? privateDispositions = null,
		HashSet<MirExitSite>? projectedExits = null)
	{
		if (!ReferenceEquals(graph.SourceRevision, publication.Body.Revision)
			|| (privateReleases is null) != (privateDispositions is null))
			return null;

		var result = ImmutableDictionary.CreateBuilder<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>>(ReferenceEqualityComparer.Instance);
		var unresolved = ImmutableDictionary.CreateBuilder<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>>(ReferenceEqualityComparer.Instance);
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is not MirGoto jump || jump.SourceJump is null && jump.SourceError is null)
				continue;

			var released = privateReleases is null
				? ProjectBackingReleases(publication, graph, jump.Edge.CleanupOperations)
				: ProjectPrivateEdgeReleases(publication, privateReleases, new MirExitSite(block.Id, jump.Edge.Target));
			if (released is null)
				return null;

			SyntaxNode syntax;
			if (jump.SourceError is { } error)
			{
				if (jump.SourceJump is not null || !publication.HeapErrorSites.TryGetValue(error, out var identity)
					|| publication.Body.GetOperation(error) is not HirTryStep step || step.Origin != jump.Origin
					|| step.Selection.Disposition == HirResultDisposition.Raw)
					return null;

				if (GetSelectedResultErrorExit(identity.Attempt, identity.Call) is not { } selectedExit)
				{
					if (privateReleases is not null && released.Count != 0)
					{
						return null;
					}

					continue;
				}

				syntax = selectedExit;
			}
			else
			{
				var site = jump.SourceJump!.Value;
				if (!publication.HeapJumpSites.TryGetValue(site, out var sourceSyntax)
					|| publication.Body.GetOperation(site) is not HirJump source || source.Origin != jump.Origin
					|| source.IsContinue != (sourceSyntax is ContinueStatementSyntax)
					|| sourceSyntax is not (BreakStatementSyntax or ContinueStatementSyntax))
					return null;

				syntax = sourceSyntax;
			}

			if (!result.TryAdd(syntax, released))
				return null;

			if (privateDispositions is not null)
			{
				if (!privateDispositions.TryGetValue(new MirExitSite(block.Id, jump.Edge.Target), out var active))
					return null;

				var unknown = active.Where(owner => owner.Kind == MirBackingDispositionKind.Unresolved)
					.Select(owner => publication.HeapOwners[owner.Local]).ToImmutableArray();
				if (!unresolved.TryAdd(syntax, unknown))
					return null;
			}

			projectedExits?.Add(new MirExitSite(block.Id, jump.Edge.Target));
		}

		return (result.ToImmutable(), unresolved.ToImmutable());
	}

	/// <summary>
	/// Projects the ordered, verified obligations at explicit transfer
	/// boundaries before the next cleanup group. The source splice must
	/// retain the exact transfer and group identity. No terminal release
	/// is moved across an action, even when the action body is shared.
	/// </summary>
	private static IReadOnlyDictionary<CleanupExitSite, VerifiedHeapCleanupBoundary>? ProjectVerifiedCleanupBoundaries(
		ScalarHirBuilder.Publication publication, MirBody graph, FunctionDeclarationSyntax declaration,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>? privateReleases = null,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? privateDispositions = null,
		HashSet<MirExitSite>? projectedExits = null)
	{
		if (!ReferenceEquals(graph.SourceRevision, publication.Body.Revision) || declaration.Body is null
			|| (privateReleases is null) != (privateDispositions is null))
			return null;

		var copies = new HashSet<CleanupExitSite>();
		var pending = new Stack<SyntaxNode>();
		pending.Push(declaration.Body);
		while (pending.TryPop(out var node))
		{
			if (node is LambdaExpressionSyntax)
				continue;

			if (node is BlockStatementSyntax { CleanupExit: { } site })
				copies.Add(site);

			foreach (var child in node.GetChildren())
			{
				pending.Push(child);
			}
		}

		var result = ImmutableDictionary.CreateBuilder<CleanupExitSite, VerifiedHeapCleanupBoundary>();
		var empty = new HashSet<CleanupExitSite>();
		foreach (var block in graph.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (edge.CleanupBoundary is not { } boundary)
					continue;

				var exit = new MirExitSite(block.Id, edge.Target);
				var releases = privateReleases is null
					? ProjectBackingReleases(publication, graph, edge.CleanupOperations)
					: ProjectPrivateEdgeReleases(publication, privateReleases, exit);
				if (releases is null)
					return null;

				var returned = publication.HeapReturnSites.GetValueOrDefault(boundary.Transfer)?.Syntax;
				SyntaxNode? transfer = returned?.CleanupOrigin ?? returned;
				transfer ??= publication.HeapJumpSites.GetValueOrDefault(boundary.Transfer);
				if (transfer is null || publication.Body.GetOperation(boundary.Transfer).Origin != block.Terminator.Origin)
					return null;

				var site = new CleanupExitSite(transfer, boundary.Ordinal);
				var obligations = (privateReleases ?? graph.ExitCleanup).GetValueOrDefault(exit, []);
				IReadOnlyList<VariableDeclarationSyntax> unresolved = [];
				if (privateDispositions is not null)
				{
					if (!privateDispositions.TryGetValue(exit, out var active))
						return null;

					unresolved = active.Where(owner => owner.Kind == MirBackingDispositionKind.Unresolved)
						.Select(owner => publication.HeapOwners[owner.Local]).ToImmutableArray();
				}

				if (releases.Count == 0 && (privateReleases is null || obligations.IsEmpty) && unresolved.Count == 0)
				{
					if (result.ContainsKey(site))
						return null;

					empty.Add(site);
					continue;
				}

				if (empty.Contains(site) || !copies.Contains(site))
					return null;

				var owners = new List<VariableDeclarationSyntax>();
				var heapOwners = new List<VariableDeclarationSyntax>();
				foreach (var obligation in obligations)
				{
					if (!obligation.DestroysValue || !publication.CleanupDeclarations.TryGetValue(obligation.Local, out var owner))
						return null;

					owners.Add(owner);
					if (obligation.ReleasesBacking)
						heapOwners.Add(owner);
				}

				if (!heapOwners.SequenceEqual(releases, ReferenceEqualityComparer.Instance))
					return null;

				var projection = new VerifiedHeapCleanupBoundary(owners.AsReadOnly(), releases)
				{
					UnresolvedBackings = unresolved
				};
				if (result.TryGetValue(site, out var previous))
				{
					if (!previous.Owners.SequenceEqual(projection.Owners, ReferenceEqualityComparer.Instance)
						|| !previous.ReleasedBackings.SequenceEqual(projection.ReleasedBackings, ReferenceEqualityComparer.Instance)
						|| !previous.UnresolvedBackings.SequenceEqual(projection.UnresolvedBackings, ReferenceEqualityComparer.Instance))
						return null;
				}
				else
				{
					result.Add(site, projection);
				}

				projectedExits?.Add(exit);
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Projects normal single-scope edges using the actual verified cleanup
	/// programs. A source declaration survives container reconstruction;
	/// neither names nor source spans identify an activation.
	/// </summary>
	private static IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion>? ProjectVerifiedScopeCompletions(ScalarHirBuilder.Publication publication, MirBody graph,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>? privateReleases = null,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? privateDispositions = null,
		HashSet<MirExitSite>? projectedExits = null)
	{
		if (!ReferenceEquals(graph.SourceRevision, publication.Body.Revision)
			|| (privateReleases is null) != (privateDispositions is null))
			return null;

		var result = ImmutableDictionary.CreateBuilder<VariableDeclarationSyntax, VerifiedHeapScopeCompletion>(ReferenceEqualityComparer.Instance);
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var completions = graph.Blocks.SelectMany(block => MirControlFlow.Successors(block.Terminator).Select(edge => (Block: block.Id, Edge: edge)))
			.Where(pair => pair.Edge.CompletedScope.HasValue).GroupBy(pair => pair.Edge.CompletedScope!.Value);
		foreach (var completionEdges in completions)
		{
			var owners = new List<VariableDeclarationSyntax>();
			foreach (var local in scopes[completionEdges.Key].OwnedCleanup.Where(local => graph.Locals[local.Ordinal].IsHeapAllocated))
			{
				if (!publication.HeapOwners.TryGetValue(local, out var declaration))
					return null;

				owners.Add(declaration);
			}

			var complete = true;
			IReadOnlyList<VariableDeclarationSyntax>? verifiedReleases = null;
			IReadOnlyList<VariableDeclarationSyntax>? verifiedUnresolved = null;
			foreach (var (block, edge) in completionEdges)
			{
				var released = privateReleases is null
					? ProjectBackingReleases(publication, graph, edge.CleanupOperations)
					: ProjectPrivateEdgeReleases(publication, privateReleases, new MirExitSite(block, edge.Target));
				if (released is null || released.Any(owner => !owners.Contains(owner, ReferenceEqualityComparer.Instance)))
					return null;

				// All invocations of one shared action must agree. A dormant
				// or differently activated route cannot authorize its copies.
				if (privateReleases is null)
				{
					complete &= owners.SequenceEqual(released, ReferenceEqualityComparer.Instance);
				}
				else if (verifiedReleases is not null && !verifiedReleases.SequenceEqual(released, ReferenceEqualityComparer.Instance))
				{
					return null;
				}

				if (privateDispositions is not null)
				{
					if (!privateDispositions.TryGetValue(new MirExitSite(block, edge.Target), out var active)
						|| active.Any(owner => !publication.HeapOwners.TryGetValue(owner.Local, out var declaration)
							|| !owners.Contains(declaration, ReferenceEqualityComparer.Instance)))
						return null;

					var unresolved = active.Where(owner => owner.Kind == MirBackingDispositionKind.Unresolved)
						.Select(owner => publication.HeapOwners[owner.Local]).ToImmutableArray();
					if (verifiedUnresolved is not null && !verifiedUnresolved.SequenceEqual(unresolved, ReferenceEqualityComparer.Instance))
						return null;

					verifiedUnresolved ??= unresolved;
				}

				verifiedReleases ??= released;
			}

			// An explicitly checked empty partial release set is distinct
			// from a missing projection. Preserve the scope identity even
			// when none of its heap owners can be released by this proof.
			if (!complete || verifiedReleases is null)
				continue;

			var identities = owners.Select(owner => owner.CleanupOrigin ?? owner).ToImmutableArray();
			if (identities.Distinct(ReferenceEqualityComparer.Instance).Count() != owners.Count)
				return null;

			var releaseIdentities = verifiedReleases.Select(owner => owner.CleanupOrigin ?? owner).ToImmutableArray();
			var completion = new VerifiedHeapScopeCompletion(identities, releaseIdentities)
			{
				UnresolvedBackings = verifiedUnresolved is null ? [] : verifiedUnresolved.Select(owner => owner.CleanupOrigin ?? owner).ToImmutableArray()
			};
			foreach (var identity in identities)
			{
				if (!result.TryAdd(identity, completion))
					return null;
			}

			foreach (var (block, edge) in completionEdges)
			{
				projectedExits?.Add(new MirExitSite(block, edge.Target));
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Recovers exact declarations from the verified reservation operands.
	/// Both terminal and direct nonterminal edges use this same projection.
	/// </summary>
	private static IReadOnlyList<VariableDeclarationSyntax>? ProjectBackingReleases(ScalarHirBuilder.Publication publication, MirBody graph, ImmutableArray<MirBoundCleanupStep> operations)
	{
		var released = new List<VariableDeclarationSyntax>();
		foreach (var step in operations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking))
		{
			if (step.Reservation is not { } reservation
				|| graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal] is not MirHeapReserve owner
				|| step.Local != owner.Local || !publication.HeapOwners.TryGetValue(owner.Local, out var declaration)
				|| released.Contains(declaration, ReferenceEqualityComparer.Instance))
				return null;

			released.Add(declaration);
		}

		return released.AsReadOnly();
	}

	/// <summary>
	/// The fully verified graph supplies the selected reservations.
	/// Source maps only recover exact syntax identities; no name, span
	/// or return order is used to reconstruct a semantic disposition.
	/// </summary>
	private static IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? ProjectVerifiedHeapReturns(
		ScalarHirBuilder.Publication publication, MirBody graph, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? source = null,
		HashSet<MirExitSite>? projectedExits = null, bool requireExactSelection = true, MirBlockId? implicitTerminal = null)
	{
		// The existing source flag can express absent versus published.
		// Acquired but unpublished values still need a different physical
		// event mapping; accepting their logical graph is not sufficient.
		if (!ReferenceEquals(graph.SourceRevision, publication.Body.Revision)
			|| graph.ExitCleanup.Values.SelectMany(owners => owners).Any(owner => owner.ReleasesBacking && !CanProjectAtomicBackingRelease(owner)))
			return null;

		var arms = new Dictionary<ReturnStatementSyntax, Dictionary<ScalarHirBuilder.HeapReturnArm, (IReadOnlyList<VariableDeclarationSyntax> Transferred, IReadOnlyList<VariableDeclarationSyntax> Released)>>(ReferenceEqualityComparer.Instance);
		var replays = new Dictionary<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>?>(ReferenceEqualityComparer.Instance);
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is not MirReturn returned || block.Id == implicitTerminal)
				continue;

			if (returned.HasExactBackingSelection != requireExactSelection
				|| !requireExactSelection && !returned.TransferredBackings.IsEmpty
				|| returned.SourceReturn is not { } site
				|| !publication.HeapReturnSites.TryGetValue(site, out var identity))
				return null;

			if (replays.TryGetValue(identity.Syntax, out var replay))
			{
				if ((replay is null) != (identity.PredecessorStatements is null)
					|| replay is not null && !replay.SequenceEqual(identity.PredecessorStatements!, ReferenceEqualityComparer.Instance))
					return null;
			}
			else
			{
				replays.Add(identity.Syntax, identity.PredecessorStatements);
			}

			var owners = new List<VariableDeclarationSyntax>();
			foreach (var reservation in returned.TransferredBackings)
			{
				if (graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal] is not MirHeapReserve owner
					|| !publication.HeapOwners.TryGetValue(owner.Local, out var declaration))
					return null;

				owners.Add(declaration);
			}

			var released = ProjectBackingReleases(publication, graph, returned.CleanupOperations);
			if (released is null || released.Any(owner => owners.Contains(owner, ReferenceEqualityComparer.Instance)))
				return null;

			if (source is not null)
			{
				if (!source.TryGetValue(identity.Syntax, out var claim))
					return null;

				var expected = identity.Arm switch
				{
					ScalarHirBuilder.HeapReturnArm.Single when claim.ElseBackings is null => claim.Backings,
					ScalarHirBuilder.HeapReturnArm.Then when claim.ElseBackings is not null => claim.Backings,
					ScalarHirBuilder.HeapReturnArm.Else => claim.ElseBackings,
					_ => null
				};
				var expectedReleased = identity.Arm == ScalarHirBuilder.HeapReturnArm.Else ? claim.ElseReleasedBackings : claim.ReleasedBackings;
				if (expected is null || !owners.SequenceEqual(expected, ReferenceEqualityComparer.Instance)
					|| expectedReleased is null || !released.SequenceEqual(expectedReleased, ReferenceEqualityComparer.Instance)
					|| claim.SplitPredecessor != (identity.PredecessorStatements is not null)
					|| claim.SplitPredecessor && !claim.PredecessorStatements.SequenceEqual(identity.PredecessorStatements!, ReferenceEqualityComparer.Instance))
					return null;
			}

			if (!arms.TryGetValue(identity.Syntax, out var alternatives))
			{
				alternatives = [];
				arms.Add(identity.Syntax, alternatives);
			}

			if (!alternatives.TryAdd(identity.Arm, (owners.AsReadOnly(), released)))
				return null;
		}

		if (arms.Count == 0 && implicitTerminal is null || source is not null && arms.Count != source.Count
			|| arms.Values.Sum(alternatives => alternatives.Count) != publication.HeapReturnSites.Count)
			return null;

		var result = ImmutableDictionary.CreateBuilder<ReturnStatementSyntax, HeapReturnSelection>(ReferenceEqualityComparer.Instance);
		foreach (var (syntax, alternatives) in arms)
		{
			var claim = source?.GetValueOrDefault(syntax);
			var replay = replays[syntax];
			if (alternatives.Count == 1 && alternatives.TryGetValue(ScalarHirBuilder.HeapReturnArm.Single, out var single))
			{
				if (claim?.ElseBackings is not null || replay is not null)
					return null;

				result.Add(syntax, new HeapReturnSelection(single.Transferred) { ReleasedBackings = single.Released });
				continue;
			}

			if (alternatives.Count != 2 || !alternatives.TryGetValue(ScalarHirBuilder.HeapReturnArm.Then, out var then)
				|| !alternatives.TryGetValue(ScalarHirBuilder.HeapReturnArm.Else, out var otherwise)
				|| replay is null && syntax.Expression is not TernaryExpressionSyntax
				|| replay is not null && syntax.Expression is not IdentifierExpressionSyntax)
				return null;

			// The replay shape is carried by the HIR source identities.
			// Only the verified reservations determine either owner set.
			result.Add(syntax, new HeapReturnSelection(then.Transferred, otherwise.Transferred)
			{
				ReleasedBackings = then.Released,
				ElseReleasedBackings = otherwise.Released,
				SplitPredecessor = replay is not null,
				PredecessorStatements = replay ?? []
			});
		}

		foreach (var block in graph.Blocks.Where(block => block.Terminator is MirReturn && block.Id != implicitTerminal))
		{
			projectedExits?.Add(new MirExitSite(block.Id, null));
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Records actual source definitions, materialized specializations
	/// and nested closure occurrences. Missing publications are explicit.
	/// Unit membership follows the exact pre/post expansion pairing.
	/// This is a migration inventory, not the final executable demand closure.
	/// </summary>
	internal ImmutableArray<PreparedBodyEntry> InspectExecutableBodies(IReadOnlyList<CompilationUnitSyntax> sourceUnits,
		IReadOnlyList<CompilationUnitSyntax> executionUnits, PreparedMirInspection inspection)
	{
		var units = new Dictionary<CompilationUnitSyntax, CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		for (var index = 0; index < sourceUnits.Count; index++)
		{
			units.Add(sourceUnits[index], executionUnits[index]);
		}

		var result = ImmutableArray.CreateBuilder<PreparedBodyEntry>();
		var seen = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, source) in _sourceBodyUnits)
		{
			if (units.TryGetValue(source, out var execution))
				Add(declaration, PreparedBodyKind.Source, source, execution, null);
		}

		foreach (var (declaration, symbol) in _generatedFunctionSymbols)
		{
			var source = symbol.DeclaringUnit;
			var execution = source is null ? null : units.GetValueOrDefault(source, source);
			Add(declaration, PreparedBodyKind.Generated, source, execution, GetMonomorphizationState(symbol));
		}

		return result.ToImmutable();

		void Add(SyntaxNode declaration, PreparedBodyKind kind, CompilationUnitSyntax? source,
			CompilationUnitSyntax? execution, MonomorphizationState? specialization)
		{
			if (!seen.Add(declaration))
				return;

			var hir = GetHirBodyResult(declaration);
			var excluded = source is not null && ExternalPackageUnits.Contains(source)
				|| execution is not null && ExternalPackageUnits.Contains(execution);
			var selected = !excluded && (specialization is null or MonomorphizationState.Ready or MonomorphizationState.Absent)
				&& hir is not HirUnavailableBody { Kind: HirUnavailableBodyKind.Dependent or HirUnavailableBodyKind.RejectedSpecialization };
			var mir = selected && hir is HirConcreteBody concrete ? inspection.Lower(concrete.Body, HasPrivateReleaseInput(declaration)).Result : null;
			result.Add(new PreparedBodyEntry(declaration, kind, source, execution, specialization, selected, hir, mir));

			if (!selected)
				return;

			var pending = new Stack<SyntaxNode>(declaration.GetChildren());
			while (pending.TryPop(out var node))
			{
				if (node is LambdaExpressionSyntax lambda)
				{
					Add(lambda, PreparedBodyKind.Lambda, source, execution, specialization);
					continue;
				}

				foreach (var child in node.GetChildren())
				{
					pending.Push(child);
				}
			}
		}
	}

	/// <summary>
	/// Reads the completed binding product without changing its publication
	/// or invocation index. Non-executable results never contain typed operations.
	/// </summary>
	internal HirBodyResult? GetHirBodyResult(SyntaxNode declaration)
	{
		if (_hirPublications.TryGetValue(declaration, out var publication))
			return new HirConcreteBody(publication.Body);

		if (declaration is FunctionDeclarationSyntax function && _privateReleaseInputs.TryGetValue(function, out var privateRelease))
			return new HirConcreteBody(privateRelease.Body);

		return _unavailableHirBodies.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Enumerates current source publications for call-effect analysis.
	/// The consumer still checks exact registered callable identity and
	/// excludes dependent, foreign and unrepresented bodies.
	/// </summary>
	internal IEnumerable<FunctionDeclarationSyntax> GetPublishedFunctionDeclarations()
	{
		return _hirPublications.Declarations.OfType<FunctionDeclarationSyntax>();
	}

	/// <summary>
	/// Exposes only destructor declarations with current source
	/// publications. Generated lifecycle adapters are not substituted
	/// for their original declarations here.
	/// </summary>
	internal IEnumerable<DestructorDeclarationSyntax> GetPublishedDestructorDeclarations()
	{
		return _hirPublications.Declarations.OfType<DestructorDeclarationSyntax>();
	}

	internal HirBody? GetHirBody(SyntaxNode declaration)
	{
		return (GetHirBodyResult(declaration) as HirConcreteBody)?.Body;
	}

	/// <summary>
	/// Reports whether the declaration has an independently verified
	/// private backing-release plan stored for this preparation.
	/// </summary>
	internal bool HasPrivateReleaseInput(SyntaxNode declaration)
	{
		return declaration is FunctionDeclarationSyntax function && _privateReleaseInputs.ContainsKey(function);
	}

	internal HirCall? GetHirCall(CallExpressionSyntax call)
	{
		return _hirPublications.GetCall(call);
	}

	internal BodyBindingObservation? GetBodyBindingObservation(FunctionDeclarationSyntax declaration)
	{
		return _bodyBindingObservations.GetValueOrDefault(declaration);
	}

	internal IReadOnlyList<QueryDependency> GetBodyBindingReads(FunctionDeclarationSyntax declaration)
	{
		return GetBodyBindingObservation(declaration)?.Reads ?? Array.Empty<QueryDependency>();
	}

	internal HirBodyInstanceId? GetCurrentHirBodyInstance(SyntaxNode declaration)
	{
		return GetHirBody(declaration)?.BodyInstanceId;
	}

	/// <summary>
	/// Stores completed flow diagnostics under the declaration only when the result
	/// is bound to the currently published HIR body instance.
	/// </summary>
	internal void RecordBodyFlowAnalysis(FunctionDeclarationSyntax declaration, BodyFlowAnalysisResult result)
	{
		var current = GetCurrentHirBodyInstance(declaration);
		if (result.BodyInstance is null)
		{
			result = result with { BodyInstance = current };
		}

		if (current is not null && !result.MatchesBodyInstance(current))
		{
			_bodyFlowResults.Remove(declaration);
			return;
		}

		_bodyFlowResults[declaration] = result;
	}

	/// <summary>
	/// Returns the completed flow analysis for this binding revision. A body
	/// whose concrete HIR was withdrawn or never published because of
	/// diagnostics still exposes its completed flow diagnostics and reads.
	/// When a concrete body is currently published, the result must belong
	/// to that exact body instance rather than merely matching syntax identity.
	/// </summary>
	internal BodyFlowAnalysisResult? GetBodyFlowAnalysis(FunctionDeclarationSyntax declaration)
	{
		if (!_bodyFlowResults.TryGetValue(declaration, out var result))
		{
			return null;
		}

		var current = GetCurrentHirBodyInstance(declaration);
		if (current is null)
		{
			return result;
		}

		if (!result.MatchesBodyInstance(current))
		{
			return null;
		}

		return result;
	}
}
