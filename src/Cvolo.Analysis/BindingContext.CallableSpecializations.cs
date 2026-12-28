using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionDeclarationSyntax, CompilationUnitSyntax> _functionTemplateUnits = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<TypeIdentity, FunctionSymbol> _functionSpecializations = [];
	private readonly Dictionary<SyntaxNode, FunctionSymbol> _generatedFunctionSymbols = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionDeclarationSyntax, FunctionSymbol> _declaredExtensionSymbols = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionSymbol, MonomorphizationState> _monomorphizationStates = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<SyntaxNode, TypeSymbol> _generatedExtensionOwners = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<SyntaxNode, DeferredDemand> _deferredExtensionDemands = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionSymbol, HirOrigin> _specializationDemandOrigins = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Retains the first written call origin that demanded a concrete
	/// specialization. A later call reuses the instance without replacing the
	/// primary source demand already recorded for its generated body.
	/// </summary>
	internal void RecordSpecializationDemand(FunctionSymbol symbol, CallExpressionSyntax? call)
	{
		if (call is null)
			return;

		if (_specializationDemandOrigins.ContainsKey(symbol))
			return;

		if (CurrentUnit is not { } unit)
			return;

		if (!FileContexts.TryGetValue(unit, out var file))
			return;

		_specializationDemandOrigins.Add(symbol, WrittenOrigin(file.FilePath, call.Span));
	}

	/// <summary>
	/// Returns the written call origin that first demanded the specialization, when one was recorded.
	/// </summary>
	internal HirOrigin? GetSpecializationDemandOrigin(FunctionSymbol symbol)
	{
		return _specializationDemandOrigins.GetValueOrDefault(symbol);
	}

	/// <summary>
	/// Test seam invoked immediately before a generated body is validated. Production code leaves
	/// it null; failure-isolation tests use it to simulate cancellation or a transient fault.
	/// </summary>
	internal Action<FunctionSymbol>? SpecializationBodyValidationObserver { get; set; }

	/// <summary>
	/// Captures the demand depth and originating root recorded for a deferred body.
	/// </summary>
	private sealed record DeferredDemand(int Depth, string? Root);

	/// <summary>
	/// Records the lexical context of the selected declaration, independently of the shared
	/// name index which may also contain ordinary overloads.
	/// </summary>
	internal void RegisterFunctionTemplateUnit(FunctionDeclarationSyntax declaration, CompilationUnitSyntax unit)
	{
		_functionTemplateUnits.Add(declaration, unit);
	}

	/// <summary>
	/// Gets the recorded declaration origin without repeating source lookup.
	/// </summary>
	internal CompilationUnitSyntax RequireFunctionTemplateUnit(FunctionDeclarationSyntax declaration)
	{
		return _functionTemplateUnits[declaration];
	}

	/// <summary>
	/// Identifies which callable template table participates in name resolution.
	/// </summary>
	internal enum CallableTemplateKind
	{
		/// <summary>
		/// Maps to generic free-function templates.
		/// </summary>
		Generic,

		/// <summary>
		/// Maps to interface member templates.
		/// </summary>
		Interface,

		/// <summary>
		/// Maps to protocol member templates.
		/// </summary>
		Protocol
	}

	/// <summary>
	/// Resolves a template in the current lexical environment using the actual
	/// ordered candidate buckets. Empty buckets and replaced declaration identities
	/// participate in invalidation. The result is interpreted in the current table.
	/// </summary>
	internal string? ResolveCallableTemplate(string name, CallableTemplateKind kind)
	{
		var templates = kind switch
		{
			CallableTemplateKind.Generic => GenericFunctionTemplates,
			CallableTemplateKind.Interface => InterfaceFunctionTemplates,
			CallableTemplateKind.Protocol => ProtocolFunctionTemplates,
			_ => throw new ArgumentOutOfRangeException(nameof(kind))
		};

		var names = new List<string> { GetMangledName(name, CurrentNamespace) };

		if (CurrentUnit is not null)
		{
			foreach (var import in GetActiveUsings(CurrentUnit))
			{
				names.Add(GetMangledName(name, import));
			}
		}

		names.Add(name);
		var key = new TemplateLookupKey(kind, new OrderedLookupNames(names.Distinct(StringComparer.Ordinal)), CurrentResolution.Key);

		foreach (var candidate in key.Candidates.Names)
		{
			var identity = templates.TryGetValue(candidate, out var declaration) ? GetGenericOwner(declaration) : null;
			SemanticQueries.SetBindingInput(TemplateBucket(kind, candidate), identity);

			if (identity is not null)
				break;
		}

		return SemanticQueries.Get(_templateLookup, key);
	}

	/// <summary>
	/// Identifies a callable template lookup by kind, ordered candidates, and resolution environment.
	/// </summary>
	private sealed record TemplateLookupKey(CallableTemplateKind Kind, OrderedLookupNames Candidates, string EnvironmentKey);

	/// <summary>
	/// Creates the query input that identifies one callable template candidate bucket.
	/// </summary>
	private static QueryInput<TypeIdentity?> TemplateBucket(CallableTemplateKind kind, string name)
	{
		return new QueryInput<TypeIdentity?>($"lookup.callable.template:{kind}", name);
	}

	/// <summary>
	/// Caches the first bound callable template candidate for a stable lookup key.
	/// </summary>
	private static readonly QueryDefinition<TemplateLookupKey, string?> _templateLookup = new(
		"lookup.callable.template",
		EvaluateTemplateLookup,
		revisionIndependent: true);

	/// <summary>
	/// Returns the first candidate bucket with a recorded binding identity, or null when none exists.
	/// </summary>
	private static string? EvaluateTemplateLookup(QueryContext query, TemplateLookupKey key)
	{
		foreach (var name in key.Candidates.Names)
		{
			if (query.Read(TemplateBucket(key.Kind, name)) is not null)
				return name;
		}

		return null;
	}

	/// <summary>
	/// The specialization belongs to the exact defining declaration and ordered semantic
	/// arguments in this universe. Neither its display name nor its signature is its identity.
	/// Reuse the owner handle already allocated for the declaration's generic parameters.
	/// </summary>
	internal TypeIdentity GetFunctionSpecializationKey(FunctionDeclarationSyntax declaration, IReadOnlyList<TypeSymbol> arguments, IReadOnlyList<ConstraintEvidence>? evidence = null)
	{
		var instance = TypeIdentity.Constructed(GetGenericOwner(declaration), arguments);

		if (evidence is null || evidence.Count == 0)
			return instance;

		var proofs = new List<TypeIdentity>();

		foreach (var proof in evidence)
		{
			if (proof.Protocol is { IsAmbiguous: true } || proof.Interface is { IsAmbiguous: true })
				throw new InvalidOperationException("Ambiguous evidence cannot identify a specialization.");

			var tokens = new List<TypeIdentity>
			{
				GetEvidenceKeyToken("requirement:" + proof.CanonicalRequirementId),
				GetEvidenceKeyToken("signature:" + proof.ExactConstructedSignature),
				GetEvidenceKeyToken("origin:" + proof.ProofOrigin),
			};

			if (proof.Requirement is { } requirement)
			{
				tokens.Add(requirement);
			}

			if (proof.Subject is { } subject)
			{
				tokens.Add(subject);
			}

			if (proof.Protocol is { } protocol)
			{
				foreach (var witness in protocol.Members)
				{
					var selected = witness.Default is { } fallback
						? GetGenericOwner(fallback)
						: GetSelectedCallableIdentity(witness.Implementation!);
					tokens.Add(TypeIdentity.WithEvidence(GetGenericOwner(witness.Requirement), [selected]));
					tokens.Add(GetEvidenceKeyToken("member:" + witness.Requirement.Name + ":" + witness.Requirement.ReturnType + "("
						+ string.Join(",", witness.Requirement.Parameters.Select(parameter => parameter.Type)) + ")"));
				}
			}

			if (proof.Interface is { } interfaceProof)
			{
				foreach (var member in interfaceProof.Members)
				{
					tokens.Add(TypeIdentity.WithEvidence(GetGenericOwner(member.Implementation), [member.ImplementationIdentity]));
					tokens.Add(GetEvidenceKeyToken("member:" + member.ExactSignature));
				}
			}

			proofs.Add(TypeIdentity.WithEvidence(proof.Subject ?? instance, tokens));
		}

		return TypeIdentity.WithEvidence(instance, proofs);
	}

	private readonly Dictionary<string, TypeIdentity> _evidenceKeyTokens = new(StringComparer.Ordinal);

	/// <summary>
	/// Interns stable textual evidence components as detached token identities so they can
	/// participate in semantic specialization keys without using arena ordinals as text.
	/// </summary>
	private TypeIdentity GetEvidenceKeyToken(string key)
	{
		if (!_evidenceKeyTokens.TryGetValue(key, out var token))
		{
			token = TypeIdentity.ForStableToken(key);
			_evidenceKeyTokens.Add(key, token);
		}

		return token;
	}

	/// <summary>
	/// Queries the semantic cache first. The existing name index is used only to detect
	/// collisions in the currently supported linkage/lookup spelling, never as an equality oracle.
	/// True with a null symbol means the collision was diagnosed and must not be materialized.
	/// </summary>
	internal bool TryGetFunctionSpecialization(TypeIdentity key, string name, FunctionDeclarationSyntax declaration, out FunctionSymbol? symbol)
	{
		if (_functionSpecializations.TryGetValue(key, out symbol))
		{
			var lifecycle = GetSpecializationLifecycle(symbol);
			if (lifecycle == MonomorphizationState.Cancelled)
			{
				DiscardFunctionSpecialization(key, name, symbol);
				symbol = null;

				return false;
			}

			// A recursive hit can be provisional. Record the exact current
			// readiness in the caller's ledger without changing recursion or
			// promoting the specialization to a completed body.
			_ = lifecycle;

			return true;
		}

		if (!MonomorphizedFunctions.TryGetValue(name, out var conflictingSymbol))
		{
			if (Globals.Lookup(name) is not FunctionSymbol)
			{
				return false;
			}
		}

		var unit = RequireFunctionTemplateUnit(declaration);
		var conflict = DescribeProducerConflict(conflictingSymbol?.DeclaringUnit, unit);
		var message = $"Specialization '{name}' has a conflicting semantic identity; current linkage cannot distinguish the declarations.";

		if (conflict is not null)
		{
			message += $" Conflicting declarations originate from {conflict}.";
		}

		Diagnostics.Report(FileContexts[unit], declaration.NameSpan, message, DiagnosticIds.DuplicateDefinitionOf);

		return true;
	}

	/// <summary>
	/// Publishes a generated specialization before recursive body validation. The semantic
	/// cache owns reuse; the existing name index serves consumers of the emitted symbol.
	/// </summary>
	internal void RegisterFunctionSpecialization(TypeIdentity key, FunctionSymbol symbol)
	{
		if (_functionSpecializations.TryGetValue(key, out var existing))
		{
			if (ReferenceEquals(existing, symbol))
				return;

			throw new InvalidOperationException($"Specialization key for '{symbol.Name}' is already bound to a different symbol.");
		}

		if (MonomorphizedFunctions.TryGetValue(symbol.Name, out var named) && !ReferenceEquals(named, symbol))
		{
			throw new InvalidOperationException($"Specialization linkage '{symbol.Name}' is already bound to a different symbol.");
		}

		_functionSpecializations.Add(key, symbol);

		if (!MonomorphizedFunctions.ContainsKey(symbol.Name))
		{
			MonomorphizedFunctions.Add(symbol.Name, symbol);
		}
	}

	/// <summary>
	/// Removes only the exact provisional publication of a cancelled or faulted instance
	/// so a later demand can retry without poisoning the semantic or name caches.
	/// </summary>
	internal void DiscardFunctionSpecialization(TypeIdentity key, string? name, FunctionSymbol symbol)
	{
		if (_functionSpecializations.TryGetValue(key, out var keyed) && ReferenceEquals(keyed, symbol))
		{
			_functionSpecializations.Remove(key);
		}

		if (name is not null)
		{
			if (MonomorphizedFunctions.TryGetValue(name, out var named) && ReferenceEquals(named, symbol))
			{
				MonomorphizedFunctions.Remove(name);
			}
		}

		foreach (var (declaration, generated) in _generatedFunctionSymbols.ToArray())
		{
			if (!ReferenceEquals(generated, symbol))
				continue;

			_generatedFunctionSymbols.Remove(declaration);

			if (declaration is FunctionDeclarationSyntax function)
			{
				MonomorphizedFunctionDecls.Remove(function);
			}

			MonomorphizedExtensionDecls.Remove(declaration);
		}
	}

	/// <summary>
	/// Exposes the canonical semantic key and stable external encoding for an already
	/// registered specialization. This is the export boundary used by packages and tooling.
	/// </summary>
	public bool TryGetSpecializationExternalKey(FunctionSymbol symbol, out string key)
	{
		foreach (var (candidate, registered) in _functionSpecializations)
		{
			if (!ReferenceEquals(registered, symbol))
				continue;

			return candidate.TryGetExternalKey(out key);
		}

		key = string.Empty;

		return false;
	}

	/// <summary>
	/// Captures stable external identities for evidence-specialized instances for package
	/// export. Unstable local declarations are omitted rather than serialized with ordinals.
	/// </summary>
	public IReadOnlyList<(string SymbolKey, string ExternalKey)> GetSpecializationEvidenceKeys()
	{
		var result = new List<(string SymbolKey, string ExternalKey)>();
		var seen = new HashSet<string>(StringComparer.Ordinal);

		foreach (var (key, symbol) in _functionSpecializations)
		{
			if (!key.IsEvidenceKey || !key.TryGetExternalKey(out var external))
				continue;

			var identity = symbol.Name + "\0" + external;
			if (seen.Add(identity))
			{
				result.Add((symbol.Name, external));
			}
		}

		result.Sort(CompareEvidenceKeyEntries);

		return result;
	}

	/// <summary>
	/// Orders evidence entries by symbol key and then by external key using ordinal comparison.
	/// </summary>
	private static int CompareEvidenceKeyEntries((string SymbolKey, string ExternalKey) left, (string SymbolKey, string ExternalKey) right)
	{
		var symbolOrder = StringComparer.Ordinal.Compare(left.SymbolKey, right.SymbolKey);

		return symbolOrder != 0 ? symbolOrder : StringComparer.Ordinal.Compare(left.ExternalKey, right.ExternalKey);
	}

	/// <summary>
	/// Projects the stable evidence components selected for a concrete specialization so tooling
	/// can display the chosen witnesses without reconstructing identities from linkage names.
	/// </summary>
	public string? GetSpecializationEvidenceDisplay(FunctionSymbol symbol)
	{
		foreach (var (candidate, registered) in _functionSpecializations)
		{
			if (!ReferenceEquals(registered, symbol) || !candidate.IsEvidenceKey)
				continue;

			var terms = candidate.GetEvidenceDisplayTerms();

			return terms.Count == 0 ? null : string.Join(", ", terms);
		}

		return null;
	}

	/// <summary>
	/// Retains the concrete source extension declaration's own symbol, independent
	/// of any other overloads or later generic instances under the same member name.
	/// </summary>
	internal void RegisterDeclaredExtensionSymbol(FunctionDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_declaredExtensionSymbols.Add(declaration, symbol);
	}

	/// <summary>
	/// Gets the exact ordinary extension binding for validation and emission.
	/// Open generic declarations have no concrete binding until materialization.
	/// </summary>
	public FunctionSymbol? FindDeclaredExtensionSymbol(FunctionDeclarationSyntax declaration)
	{
		return _declaredExtensionSymbols.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Preserves declaration binding and exact backing transfers when post-binding
	/// lowering rebuilds a callable container. The foreach adapter retains the
	/// original allocation declarations and return statements in an admitted
	/// heap-return body, so the checked plan is shared without rebinding.
	/// Ordinary cleanup retains the original HIR identity and checks the
	/// actual executable returns and cleanup boundaries at emission.
	/// </summary>
	public void TransferLoweredCallableBinding(FunctionDeclarationSyntax original, FunctionDeclarationSyntax lowered)
	{
		if (_declaredExtensionSymbols.TryGetValue(original, out var extension))
		{
			_declaredExtensionSymbols.Add(lowered, extension);
		}

		if (_generatedGenericSubstitutions.TryGetValue(original, out var generatedSubstitution))
		{
			_generatedGenericSubstitutions.Add(lowered, generatedSubstitution);
		}

		if (DirectHeapReturnPlans.TryGetValue(original, out var backings))
		{
			DirectHeapReturnPlans.Add(lowered, backings);
		}

		if (_privateReleaseInputs.TryGetValue(original, out var privateReleases))
		{
			_privateReleaseInputs.Add(lowered, privateReleases);
		}

		var source = _loweredOrdinaryCleanupSources.GetValueOrDefault(original, original);
		if (RetainsLoweredCleanupSource(source))
		{
			_loweredOrdinaryCleanupSources.Add(lowered, source);
		}
	}

	/// <summary>
	/// Determines whether a lowered callable keeps its ordinary cleanup source because the
	/// original publication owns heap return storage without a direct heap-return plan.
	/// </summary>
	private bool RetainsLoweredCleanupSource(FunctionDeclarationSyntax source)
	{
		if (!_hirPublications.TryGetValue(source, out var publication))
		{
			return false;
		}

		if (publication.HeapOwners.IsEmpty)
		{
			return false;
		}

		if (GetDirectHeapReturnPlan(source) is not null)
		{
			return false;
		}

		return !_privateReleaseInputs.ContainsKey(source);
	}

	/// <summary>
	/// Records the exact symbol of every generated free-function body, including
	/// inherited protocol defaults that are ordinary overloads rather than generic
	/// specializations. Emission must consume this binding instead of inferring
	/// provenance from a name or assuming all generated bodies share one cache.
	/// </summary>
	internal void RegisterGeneratedFunction(FunctionDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		if (_generatedFunctionSymbols.TryGetValue(declaration, out var existing))
		{
			if (ReferenceEquals(existing, symbol))
				return;

			throw new InvalidOperationException($"Generated declaration '{declaration.Name}' is already bound to a different symbol.");
		}

		_generatedFunctionSymbols.Add(declaration, symbol);

		if (!MonomorphizedFunctionDecls.Contains(declaration))
		{
			MonomorphizedFunctionDecls.Add(declaration);
		}
	}

	/// <summary>
	/// Gets the symbol recorded when this generated declaration was registered.
	/// Missing bindings are compiler invariant violations, not name lookup requests.
	/// </summary>
	public FunctionSymbol GetGeneratedFunctionSymbol(SyntaxNode declaration)
	{
		return _generatedFunctionSymbols[declaration];
	}

	/// <summary>
	/// Resolves an exact generated declaration without reconstructing its linkage name.
	/// </summary>
	internal FunctionSymbol? FindGeneratedFunctionSymbol(SyntaxNode declaration)
	{
		return _generatedFunctionSymbols.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Registers a materialized extension member, constructor or promoted embedded method.
	/// The exact generated symbol is retained even when multiple declarations share a
	/// linkage spelling. Existing owner and linkage indexes serve name-based consumers.
	/// </summary>
	internal void RegisterGeneratedExtension(SyntaxNode declaration, FunctionSymbol symbol, TypeSymbol ownerType)
	{
		if (_generatedFunctionSymbols.TryGetValue(declaration, out var existing))
		{
			if (ReferenceEquals(existing, symbol))
				return;

			throw new InvalidOperationException($"Generated extension '{symbol.Name}' is already bound to a different symbol.");
		}

		_generatedFunctionSymbols.Add(declaration, symbol);

		if (!MonomorphizedExtensionDecls.Contains(declaration))
		{
			MonomorphizedExtensionDecls.Add(declaration);
		}

		MonomorphizedExtensionNames[declaration] = symbol.Name;
		MonomorphizedExtensionExtendedTypes[symbol.Name] = ownerType.Name;
		_generatedExtensionOwners.Add(declaration, ownerType);
		_deferredExtensionDemands.Add(declaration, new DeferredDemand(_genericDemandDepth, _genericDemandRoot));
		SetMonomorphizationState(symbol, MonomorphizationState.SignatureReady);
	}

	/// <summary>
	/// Gets the bound owner of a generated extension without reinterpreting its display name.
	/// </summary>
	internal TypeSymbol? FindGeneratedExtensionOwner(SyntaxNode declaration)
	{
		return _generatedExtensionOwners.GetValueOrDefault(declaration);
	}

	/// <summary>
	/// Resumes the demand chain that queued a generated body. Without this ancestry,
	/// expanding generic extension calls can reset the depth budget on every queue iteration.
	/// Called only from the outer validation drain, never inside another active demand.
	/// </summary>
	internal bool TryEnterDeferredExtensionBody(SyntaxNode declaration)
	{
		if (_genericDemandDepth != 0)
		{
			throw new InvalidOperationException("Cannot drain a deferred extension during an active generic demand.");
		}

		var demand = _deferredExtensionDemands[declaration];
		_genericDemandDepth = demand.Depth;
		_genericDemandRoot = demand.Root;
		_genericDemandRootRejected = demand.Root is not null && _rejectedGenericDemandRoots.Contains(demand.Root);

		if (TryEnterGenericBodyInstantiation(GetGeneratedFunctionSymbol(declaration).Name, declaration.Span))
		{
			return true;
		}

		ExitDeferredExtensionBody();

		return false;
	}

	/// <summary>
	/// Restores the outer drain environment, including after cancellation or rejection.
	/// </summary>
	internal void ExitDeferredExtensionBody()
	{
		_genericDemandDepth = 0;
		_genericDemandRoot = null;
		_genericDemandRootRejected = false;
	}

	/// <summary>
	/// Retrieves body validation state for the bound specialization symbol. The canonical
	/// specialization cache returns the same symbol for equivalent semantic demands.
	/// Absence remains distinct from a pending, rejected or validated body.
	/// </summary>
	public MonomorphizationState GetMonomorphizationState(FunctionSymbol symbol)
	{
		return MonomorphizationStateProjection.ToCompatibility(GetSpecializationLifecycle(symbol));
	}

	/// <summary>
	/// Returns the detailed per-fact lifecycle state for the bound specialization symbol.
	/// </summary>
	internal MonomorphizationState GetSpecializationLifecycle(FunctionSymbol symbol)
	{
		var key = new SpecializationStateKey(_specializationQueryScope, symbol);
		var input = SpecializationStateInput(key);

		if (!_monomorphizationStates.ContainsKey(symbol))
		{
			SemanticQueries.SetBindingInput(input, MonomorphizationState.Absent);
		}

		return SemanticQueries.Get(_specializationStateQuery, key);
	}

	/// <summary>
	/// Updates the detailed lifecycle state of the exact specialization, not any other callable
	/// with the same emitted name. Compatibility probes project the published value.
	/// </summary>
	internal void SetMonomorphizationState(FunctionSymbol symbol, MonomorphizationState state)
	{
		_monomorphizationStates[symbol] = state;
		SemanticQueries.SetBindingInput(SpecializationStateInput(new SpecializationStateKey(_specializationQueryScope, symbol)), state);
	}

	/// <summary>
	/// Closes the direct-call dependency set after deferred bodies have been bound.
	/// A provisional signature can be used by a recursive caller, but rejection of
	/// its body must also reject the callers that require it. Finite cycles without
	/// a rejected member remain ready. Only exact bound call targets form edges.
	/// </summary>
	internal void RejectSpecializationsWithFailedDependencies()
	{
		var callers = new Dictionary<FunctionSymbol, HashSet<FunctionSymbol>>(ReferenceEqualityComparer.Instance);

		foreach (var (declaration, caller) in _generatedFunctionSymbols)
		{
			var nodes = new Stack<SyntaxNode>();
			nodes.Push(declaration);

			while (nodes.TryPop(out var node))
			{
				RecordCallerDependency(node, caller, callers);

				foreach (var child in node.GetChildren())
				{
					nodes.Push(child);
				}
			}
		}

		var failedSymbols = _monomorphizationStates
			.Where(entry => MonomorphizationStateProjection.IsFailed(entry.Value))
			.Select(entry => entry.Key);
		var failed = new Queue<FunctionSymbol>(failedSymbols);

		while (failed.TryDequeue(out var target))
		{
			if (!callers.TryGetValue(target, out var dependents))
				continue;

			foreach (var caller in dependents)
			{
				var callerState = _monomorphizationStates.GetValueOrDefault(caller, MonomorphizationState.Absent);
				if (!IsDependentCallerState(callerState))
					continue;

				SetMonomorphizationState(caller, MonomorphizationState.Failed);
				failed.Enqueue(caller);
			}
		}
	}

	/// <summary>
	/// Records the generated caller as a dependent of the exact call target found on one syntax node.
	/// </summary>
	private void RecordCallerDependency(SyntaxNode node, FunctionSymbol caller, Dictionary<FunctionSymbol, HashSet<FunctionSymbol>> callers)
	{
		if (node is not CallExpressionSyntax call)
		{
			return;
		}

		if (!Facts.Calls.TryGetValue(call, out var target))
		{
			return;
		}

		if (!_monomorphizationStates.ContainsKey(target))
		{
			return;
		}

		if (!callers.TryGetValue(target, out var dependents))
		{
			dependents = new HashSet<FunctionSymbol>(ReferenceEqualityComparer.Instance);
			callers.Add(target, dependents);
		}

		dependents.Add(caller);
	}

	/// <summary>
	/// Determines whether a lifecycle state still permits failure propagation to dependent callers.
	/// </summary>
	private static bool IsDependentCallerState(MonomorphizationState state)
	{
		if (state is MonomorphizationState.Ready or MonomorphizationState.Verified)
		{
			return true;
		}

		if (state is MonomorphizationState.BodyBound or MonomorphizationState.Pending)
		{
			return true;
		}

		if (state is MonomorphizationState.BodyComputing or MonomorphizationState.SignatureReady)
		{
			return true;
		}

		return state is MonomorphizationState.SignatureComputing or MonomorphizationState.DefinitionRegistered;
	}

	/// <summary>
	/// Promotes validated generated bodies to the verified publication state after dependency
	/// closure and before HIR/emission publication.
	/// </summary>
	internal void PromoteValidatedSpecializations()
	{
		foreach (var (symbol, state) in _monomorphizationStates.ToArray())
		{
			if (state == MonomorphizationState.BodyBound)
			{
				SetMonomorphizationState(symbol, MonomorphizationState.Verified);
			}
		}
	}

	private readonly object _specializationQueryScope = new();

	/// <summary>
	/// A readiness key is scoped to the exact callable in its owning binding context.
	/// Reference equality prevents a linkage name from serving as semantic identity.
	/// </summary>
	private sealed class SpecializationStateKey(object scope, FunctionSymbol symbol) : IEquatable<SpecializationStateKey>
	{
		public object Scope { get; } = scope;
		public FunctionSymbol Symbol { get; } = symbol;

		/// <summary>
		/// Compares the state key by scoped owner and exact callable identity.
		/// </summary>
		public bool Equals(SpecializationStateKey? other)
		{
			if (other is null)
			{
				return false;
			}

			if (!ReferenceEquals(Scope, other.Scope))
			{
				return false;
			}

			return ReferenceEquals(Symbol, other.Symbol);
		}

		/// <summary>
		/// Compares the state key with another object by its typed key representation.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not SpecializationStateKey other)
			{
				return false;
			}

			return Equals(other);
		}

		/// <summary>
		/// Combines the owner scope hash with the exact symbol identity hash.
		/// </summary>
		public override int GetHashCode()
		{
			return HashCode.Combine(Scope, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Symbol));
		}
	}

	/// <summary>
	/// Creates the query input that identifies the current lifecycle state of one scoped specialization.
	/// </summary>
	private static QueryInput<MonomorphizationState> SpecializationStateInput(SpecializationStateKey key)
	{
		return new QueryInput<MonomorphizationState>("specialization.state", key);
	}

	/// <summary>
	/// Reads the current state of a registered specialization. Pending is explicit
	/// provisional evidence and never implies a completed body. State publications
	/// invalidate earlier readers, and the callable identity cannot cross revisions.
	/// </summary>
	private static readonly QueryDefinition<SpecializationStateKey, MonomorphizationState> _specializationStateQuery = new(
		"specialization.state",
		EvaluateSpecializationState);

	/// <summary>
	/// Returns the captured specialization lifecycle state from the query snapshot.
	/// </summary>
	private static MonomorphizationState EvaluateSpecializationState(QueryContext query, SpecializationStateKey key)
	{
		return query.Read(SpecializationStateInput(key));
	}

	/// <summary>
	/// Read-only diagnostic and compatibility snapshot indexed by existing linkage names.
	/// Ambiguous names are omitted rather than selecting one symbol's state arbitrarily.
	/// Semantic consumers query the bound symbol instead of this projection.
	/// </summary>
	public IReadOnlyDictionary<string, MonomorphizationState> MonomorphizationStates
	{
		get
		{
			return _monomorphizationStates
				.GroupBy(entry => entry.Key.Name, StringComparer.Ordinal)
				.Where(group => group.Count() == 1)
				.ToDictionary(
					group => group.Key,
					group => MonomorphizationStateProjection.ToCompatibility(group.Single().Value),
					StringComparer.Ordinal);
		}
	}

	/// <summary>
	/// Compatibility lookup for clients that only have the emitted name. Internal
	/// consumers of a specialization use its bound symbol directly.
	/// </summary>
	public bool IsMonomorphizationReady(string instName)
	{
		if (!MonomorphizationStates.TryGetValue(instName, out var state))
		{
			return false;
		}

		return state == MonomorphizationState.Ready;
	}
}
