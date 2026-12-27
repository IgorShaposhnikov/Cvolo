using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Safety;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Flow-sensitive ownership analysis. It tracks the availability of owned projections as it walks
/// a function body and binds one <see cref="ResolvedAssignmentOperation"/> per assignment whose
/// destination may contain an owned resource-move value. Code generation consumes those decisions
/// and must never rediscover ownership legality, cleanup plans, or overlap.
/// </summary>
internal sealed class OwnershipAnalyzer(BindingContext context, IMirOwnershipFlowFactsSource graphFactsSource)
{
	/// <summary>
	/// Declares the finite ownership fact domain consumed by the ownership pass.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"ownership.facts",
		"Per-root and per-Place availability, move and backing facts",
		"Product must/may order with conservative unknown as top",
		"Uninitialized or not-yet-moved facts",
		"Unknown availability and ownership facts",
		"Must-intersection of valid predicates with may-union of alternatives",
		"Assignment, call, replacement and cleanup transfer",
		"Invalidate moved and live-proof facts on opaque writes and moves",
		"OwnershipPass and resolved assignment consumers",
		"ownership.facts.v1");

	/// <summary>
	/// Verified graph facts resolved for the function currently being projected.
	/// </summary>
	internal IMirOwnershipFlowFacts? GraphFacts { get; private set; }

	private readonly SafetyExpressionFacts _facts = new(context);
	private readonly HashSet<FunctionDeclarationSyntax> _heapReturnCandidates = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<MovePath, OwnershipState> _state = new();
	private OwnershipDomainState _ownershipDomain = OwnershipDomainState.Empty;
	private int _repeatedDepth;
	private StructTypeSymbol? _destructorReceiver;

	// Maps a live 'ref'/'refvar' local name to the move path of the storage it references, so
	// assignments through a borrowed reference update the underlying owner's ownership state exactly
	// as a direct assignment would (§17).
	private readonly Dictionary<string, MovePath> _referenceProvenance = new();
	private readonly Dictionary<string, TextSpan> _declarationSpans = new(StringComparer.Ordinal);
	private readonly HashSet<string> _parameterReferenceNames = new();

	// True-edge proofs produced by compiler-owned `array.IsLive(index)` queries. A proof is
	// keyed by the bound query AST node and is only valid for the exact canonical array place
	// and index path used by that query. Every operation that can change either one, or that
	// can mutate the array through an alias, removes the affected proofs conservatively.
	private readonly Dictionary<CallExpressionSyntax, IsLiveProof> _liveProofs = new();

	// Dynamic-indexed elements have no statically stable MovePath. This is the analysis-side
	// counterpart of the runtime element flag, keyed by the same canonical place/index used by
	// an IsLive proof, so a successful move can invalidate later proofs for that exact slot.
	private readonly Dictionary<string, OwnershipState> _dynamicSlotStates = new();

	// A dynamic move may leave an element unavailable. A later write might target
	// a different element or execute on only one branch. Keep this fact until the
	// end of function analysis; fresh IsLive checks can still prove individual slots.
	private readonly HashSet<string> _arraysWithPotentiallyUnavailableElements = new(StringComparer.Ordinal);

	private sealed record IsLiveProof(CallExpressionSyntax Call, string ArrayName, string IndexKey, string IndexRoot,
		string IntrinsicIdentity);

	private static string DynamicSlotKey(string arrayName, string indexKey) => $"{arrayName}|{indexKey}";

	/// <summary>
	/// Analyzes the checked body. A destructor's registered lifecycle
	/// symbol identifies its borrowed, whole-live receiver for the
	/// existing destructor-ancestor restriction.
	/// </summary>
	public void Analyze(FunctionDeclarationSyntax func, FunctionSymbol? destructor = null)
	{
		if (!func.HasBody)
			return;

		var resolvedFacts = graphFactsSource.Resolve(func);
		GraphFacts = BindingOwnershipFlowFactsSource.RequireVerifiedFacts(
			context, func, "Ownership analysis", resolvedFacts);
		_destructorReceiver = destructor?.Parameters.FirstOrDefault()?.Type is PointerTypeSymbol { ReferencedType: StructTypeSymbol receiver }
			? receiver : null;
		_state.Clear();
		_ownershipDomain = OwnershipDomainState.Empty;
		_repeatedDepth = 0;
		_referenceProvenance.Clear();
		_parameterReferenceNames.Clear();
		_declarationSpans.Clear();
		_dynamicSlotStates.Clear();
		_arraysWithPotentiallyUnavailableElements.Clear();
		_liveProofs.Clear();
		var scope = new SymbolTable(context.Globals);

		foreach (var param in func.Parameters)
		{
			var type = context.ResolveType(param.Type);
			if (type is null)
				continue;

			_parameterReferenceNames.Add(param.Name);
			_declarationSpans[param.Name] = param.Span;
			scope.Declare(new VariableSymbol(param.Name, type, false) { IsInitialized = true, Origin = OriginKind.Parameter });
			if (OwnershipTypeFacts.NeedsDestruction(type, context))
			{
				_state[new MovePath(param.Name)] = OwnershipState.Live;
				if (type is ArrayTypeSymbol)
					_arraysWithPotentiallyUnavailableElements.Add(param.Name);
			}
		}

		AnalyzeBlock(func.Body, scope);
		var callable = context.DeclaredFunctionSymbols.GetValueOrDefault(func) ?? context.FindDeclaredExtensionSymbol(func);
		if (destructor is null && callable is not null && BindingContext.CanInferHeapReturn(callable))
			_heapReturnCandidates.Add(func);
	}

	/// <summary>
	/// Completes return transfer selection only after every callable has
	/// received its ordinary ownership facts. The source adapter is a
	/// fallback of the binding publication, not a second ownership pass.
	/// </summary>
	internal void CompleteHeapReturnPlans()
	{
		context.CompleteHeapReturnPlans(_heapReturnCandidates);
		_heapReturnCandidates.Clear();
	}

	private void AnalyzeBlock(BlockStatementSyntax? block, SymbolTable scope)
	{
		if (block is null)
			return;

		var start = 0;
		if (block.DeferredAction is { Stack: not null } site)
		{
			if (block.IsDeferRegistration)
			{
				foreach (var name in site.Captures)
				{
					if (scope.Lookup(name) is VariableSymbol symbol && OwnershipTypeFacts.NeedsDestruction(symbol.Type, context))
						MarkMoved(new MovePath(name), scope);
				}

				return;
			}

			// These synthetic declarations receive the popped invocation
			// payload, rather than declaring uninitialized source storage.
			start = site.Captures.Count;
			foreach (var slot in block.Statements.Take(start).OfType<VariableDeclarationSyntax>())
			{
				if (!context.VariableSymbols.TryGetValue(slot, out var symbol))
					continue;

				scope.Declare(symbol);
				if (OwnershipTypeFacts.NeedsDestruction(symbol.Type, context))
				{
					var root = new MovePath(slot.Name);
					foreach (var path in _state.Keys.Where(root.IsPrefixOf).ToArray())
					{
						_state.Remove(path);
					}

					_state[root] = OwnershipState.Live;
					if (symbol.Type is ArrayTypeSymbol)
					{
						// Invocation slots can contain different holes on
						// each pop. Never infer a uniformly live array.
						_arraysWithPotentiallyUnavailableElements.Add(slot.Name);
						InvalidateProofsFor(slot.Name);
					}
				}
			}
		}

		foreach (var stmt in block.Statements.Skip(start))
			AnalyzeStatement(stmt, scope);
	}

	private void AnalyzeStatement(SyntaxNode stmt, SymbolTable scope)
	{
		switch (stmt)
		{
			case VariableDeclarationSyntax v:
				AnalyzeDeclaration(v, scope);
				break;

			case IfStatementSyntax i:
				{
					AnalyzeExpression(i.Condition, scope);
					var entry = CaptureStructStates(scope);
					var proof = AddTrueEdgeProof(i.Condition);
					AnalyzeStatement(i.ThenStatement, scope);
					RemoveProof(proof);

					var thenState = CaptureStructStates(scope, entry);
					RestoreStructStates(entry);
					if (i.ElseClause is not null)
						AnalyzeStatement(i.ElseClause.Body, scope);

					JoinStructStates(thenState, CaptureStructStates(scope, entry));
					if (i.ElseClause is null && AlwaysExits(i.ThenStatement))
						AddFalseEdgeProofs(i.Condition);
					break;
				}

			case WhileStatementSyntax w:
				{
					InvalidateAllProofs();
					AnalyzeRepeated(scope, () =>
					{
						AnalyzeExpression(w.Condition, scope);
						var proof = AddTrueEdgeProof(w.Condition);
						AnalyzeStatement(w.Body, scope);
						RemoveProof(proof);
					});
					break;
				}

			case ForStatementSyntax f:
				{
					InvalidateAllProofs();
					AnalyzeDeclaration(f.Initializer, scope);
					AnalyzeRepeated(scope, () =>
					{
						AnalyzeExpression(f.Condition, scope);
						var proof = AddTrueEdgeProof(f.Condition);
						AnalyzeStatement(f.Body, scope);
						AnalyzeExpression(f.Increment, scope);
						RemoveProof(proof);
					});
					break;
				}

			case ForEachStatementSyntax fe:
				InvalidateAllProofs();
				AnalyzeExpression(fe.Collection, scope);
				AnalyzeRepeated(scope, () => AnalyzeStatement(fe.Body, scope));
				break;

			case ExpressionStatementSyntax e:
				AnalyzeExpression(e.Expression, scope);
				break;

			case ReturnStatementSyntax r:
				if (r.Expression is not null)
				{
					AnalyzeExpression(r.Expression, scope);
					if (ResolveType(r.Expression, scope) is ArrayTypeSymbol returnedArray && OwnershipTypeFacts.NeedsDestruction(returnedArray, context))
					{
						if (IsDirectArrayResult(r.Expression, returnedArray))
							break;

						if (r.Expression is not IdentifierExpressionSyntax || MovePathBuilder.TryBuild(r.Expression) is not { } owner || !IsDirectArrayOwner(owner, scope))
						{
							Report(r.Expression, "Owning array return requires a direct available owner or direct callable result.", DiagnosticIds.DynamicIndexOwnershipUnsupported);
							break;
						}

						RecordWholeOwnerMove(r.Expression, owner, scope);
						MarkMoved(owner, scope);
						break;
					}

					if (ResolveMovePath(r.Expression) is { } returnedPath && OwnsDestructibleValue(returnedPath, scope))
					{
						if (HasDestructorAncestor(r.Expression, scope))
						{
							Report(r.Expression, $"Cannot move '{returnedPath}' out of an aggregate with a user-defined destructor.",
								DiagnosticIds.PartialMoveFromDestructorAggregate);
						}
						else
						{
							RecordWholeOwnerMove(r.Expression, returnedPath, scope);
							RecordOwnedProjectionMove(r.Expression, returnedPath, scope);
						}
					}

					if (r.Expression is IndexExpressionSyntax returnedIndex
						&& ResolveType(returnedIndex, scope) is { } returnedType
						&& OwnershipTypeFacts.NeedsDestruction(returnedType, context))
						MarkDynamicSlotMoved(returnedIndex, scope);
				}
				break;

			case BlockStatementSyntax b:
				AnalyzeBlock(b, new SymbolTable(scope));
				break;

			case LabeledBlockStatementSyntax lb:
				AnalyzeBlock(lb.Body, new SymbolTable(scope));
				break;

			case SwitchStatementSyntax switches:
				AnalyzeExpression(switches.Expression, scope);
				foreach (var arm in switches.Cases)
				{
					var caseScope = new SymbolTable(scope);
					if (arm.VariableName is { } name
						&& context.Facts.SwitchCases.TryGetValue(arm, out var selected)
						&& selected.Binding is { } bindingType)
					{
						caseScope.Declare(new VariableSymbol(name, bindingType, isMutable: false) { IsInitialized = true });
					}

					foreach (var statement in arm.Body)
						AnalyzeStatement(statement, caseScope);
				}
				break;
		}
	}

	/// <summary>
	/// Selects the finite field-state transport already shared by HIR,
	/// MIR and the LLVM adapter. Other owner families retain their
	/// existing binding contracts.
	/// </summary>
	private bool HasTrackedStructState(MovePath path, SymbolTable scope)
	{
		return path.Steps.All(step => step.Kind == ProjectionStepKind.Field)
			&& scope.Lookup(path.Root) is VariableSymbol { IsGlobal: false, Type: StructTypeSymbol structure }
			&& OwnershipStructStatePlan.GetFieldStateCount(structure, context) > 0;
	}

	/// <summary>
	/// Captures every existing in-scope ownership root and its explicit
	/// descendant facts. Branch-local declarations do not enter the
	/// enclosing join, while whole owners and arrays retain both branch
	/// alternatives instead of leaking a one-sided move past the join.
	/// </summary>
	private Dictionary<MovePath, OwnershipState> CaptureStructStates(SymbolTable scope, Dictionary<MovePath, OwnershipState>? entry = null)
	{
		var roots = entry is null
			? _state.Keys.Where(path => path.Depth == 0 && scope.Lookup(path.Root) is VariableSymbol)
				.Select(path => path.Root).ToHashSet(StringComparer.Ordinal)
			: entry.Keys.Select(path => path.Root).ToHashSet(StringComparer.Ordinal);
		return _state.Where(pair => roots.Contains(pair.Key.Root)).ToDictionary(pair => pair.Key, pair => pair.Value);
	}

	/// <summary>
	/// Restores the selected roots before analyzing a mutually exclusive
	/// edge, without replacing state of unrelated owner families.
	/// </summary>
	private void RestoreStructStates(Dictionary<MovePath, OwnershipState> snapshot)
	{
		var roots = snapshot.Keys.Where(path => path.Depth == 0).Select(path => path.Root).ToHashSet(StringComparer.Ordinal);
		foreach (var path in _state.Keys.Where(path => roots.Contains(path.Root)).ToArray())
		{
			_state.Remove(path);
		}

		foreach (var (path, state) in snapshot)
		{
			_state[path] = state;
		}
	}

	/// <summary>
	/// A missing explicit field fact inherits the closest stored ancestor,
	/// not completeness inferred from another initialized sibling.
	/// </summary>
	private static OwnershipState EffectiveStructState(IReadOnlyDictionary<MovePath, OwnershipState> states, MovePath path)
	{
		if (states.TryGetValue(path, out var direct))
			return direct;

		var nearest = states.Keys.Where(candidate => candidate.IsStrictAncestorOf(path))
			.OrderByDescending(candidate => candidate.Depth).FirstOrDefault();
		return nearest is null ? OwnershipState.Uninitialized : states[nearest];
	}

	/// <summary>
	/// Retains distinct field alternatives at a control-flow join. A
	/// disagreement cannot justify either unconditional destruction or
	/// omission of a potentially live old owner.
	/// </summary>
	private void JoinStructStates(Dictionary<MovePath, OwnershipState> first, Dictionary<MovePath, OwnershipState> second)
	{
		var joined = new Dictionary<MovePath, OwnershipState>();
		foreach (var path in first.Keys.Union(second.Keys))
		{
			var left = EffectiveStructState(first, path);
			var right = EffectiveStructState(second, path);
			joined[path] = left == right ? left : OwnershipState.Conditional;
		}

		RestoreStructStates(joined);
	}

	/// <summary>
	/// A repeated binding site must allow cleanup of an old owner from
	/// a previous iteration. The actual loop fixed point and runtime
	/// masks remain downstream responsibilities.
	/// </summary>
	private void AnalyzeRepeated(SymbolTable scope, Action analyze)
	{
		var entry = CaptureStructStates(scope);
		_repeatedDepth++;
		try
		{
			analyze();
		}
		finally
		{
			_repeatedDepth--;
		}

		JoinStructStates(entry, CaptureStructStates(scope, entry));
	}

	private static bool AlwaysExits(SyntaxNode statement)
	{
		return statement switch
		{
			ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
			BlockStatementSyntax block => block.Statements.Any(AlwaysExits),
			IfStatementSyntax branch when branch.ElseClause is not null => AlwaysExits(branch.ThenStatement)
				&& AlwaysExits(branch.ElseClause.Body),
			_ => false
		};
	}

	/// <summary>
	/// A false short-circuit disjunction proves each negated IsLive guard
	/// false, hence the underlying query true. Keep those dominating
	/// proofs after an exiting then branch; false positives need the
	/// caller to have established negation of the query.
	/// </summary>
	private void AddFalseEdgeProofs(ExpressionSyntax condition)
	{
		switch (condition)
		{
			case UnaryExpressionSyntax { Operator: "!", Operand: CallExpressionSyntax call }:
				AddTrueEdgeProof(call);
				break;

			case BinaryExpressionSyntax { Operator: "||" } disjunction:
				AddFalseEdgeProofs(disjunction.Left);
				AddFalseEdgeProofs(disjunction.Right);
				break;
		}
	}

	private IsLiveProof? AddTrueEdgeProof(ExpressionSyntax condition)
	{
		if (condition is not CallExpressionSyntax call
			|| !context.Facts.IsLiveQueries.TryGetValue(call, out var query))
			return null;

		var indexPath = MovePathBuilder.TryBuild(query.Index);
		var indexKey = MovePathBuilder.GetStableIndexKey(query.Index);
		if (indexKey is null)
			return null;

		var currentSlot = new IndexedSlotIdentity(
			new MovePath(query.ArrayName).Canonical,
			indexPath?.Canonical ?? new MovePath(query.ArrayName).Canonical,
			indexKey,
			query.DependencyVersion,
			query.SlotIdentity.Extent);
		if (!IndexedAccessProofRules.TryAcceptTrueEdge(query, currentSlot, out var accepted)
			|| accepted is null)
			return null;

		var proof = new IsLiveProof(call, query.ArrayName, indexKey, indexPath?.Root ?? string.Empty,
			accepted.IntrinsicIdentity);
		_liveProofs[call] = proof;
		// The true edge is positive evidence that the selected slot currently owns a value,
		// even if a previous guarded transfer left it unavailable. A later reinitialization
		// can therefore be observed by querying again.
		_dynamicSlotStates[DynamicSlotKey(query.ArrayName, indexKey)] = OwnershipState.Live;
		SyncOwnershipDomainFromState();
		return proof;
	}

	private void RemoveProof(IsLiveProof? proof)
	{
		if (proof is null)
			return;

		// Remove only the proof introduced by this exact query node. Equal-looking nested
		// queries must not silently cancel an outer proof.
		_liveProofs.Remove(proof.Call);
	}

	private static string CanonicalIndex(ExpressionSyntax index)
	{
		return MovePathBuilder.GetStableIndexKey(index) ?? string.Empty;
	}

	private bool HasLiveProof(string arrayName, string indexKey)
	{
		if (indexKey.Length == 0 || !_liveProofs.Values.Any(p => p.ArrayName == arrayName && p.IndexKey == indexKey))
			return false;

		return !_dynamicSlotStates.TryGetValue(DynamicSlotKey(arrayName, indexKey), out var state)
			|| state != OwnershipState.Moved;
	}

	private void InvalidateProofsForSlot(string arrayName, string indexKey)
	{
		foreach (var pair in _liveProofs.Where(p => p.Value.ArrayName == arrayName && p.Value.IndexKey == indexKey).ToList())
			_liveProofs.Remove(pair.Key);
	}

	private void InvalidateProofsForArray(string arrayName)
	{
		// Runtime indices are values, not identities: two different index expressions can select
		// the same slot. After a transfer from any dynamic element, every proof for that array
		// must be re-established from fresh runtime evidence.
		foreach (var pair in _liveProofs.Where(p => p.Value.ArrayName == arrayName).ToList())
			_liveProofs.Remove(pair.Key);
	}

	private void InvalidateProofsForWrittenTarget(ExpressionSyntax target)
	{
		if (target is UnaryExpressionSyntax { Operator: "*" })
		{
			InvalidateAllProofs();
			return;
		}

		var path = ResolveMovePath(target);
		if (path is not null)
		{
			InvalidateProofsFor(path.Root);
			return;
		}

		// A dynamic array-element write can change any slot's liveness and can also change the
		// value of an index expression that an earlier proof depended on.
		if (target is IndexExpressionSyntax index)
		{
			var arrayRoot = ResolveMovePath(index.Left)?.Root;
			if (arrayRoot is not null)
			{
				InvalidateProofsFor(arrayRoot);
				return;
			}
		}

		InvalidateAllProofs();
	}

	private static bool IsDesugaredCompoundAssignment(BinaryExpressionSyntax assignment)
		=> assignment.Right is BinaryExpressionSyntax operation
			&& ReferenceEquals(operation.Left, assignment.Left);

	private void InvalidateProofsFor(string name)
	{
		// A write through a reference alias invalidates the underlying place, not the alias
		// spelling used by an earlier IsLive proof.
		if (_referenceProvenance.TryGetValue(name, out var target))
			name = target.Root;

		foreach (var pair in _liveProofs.Where(p => p.Value.ArrayName == name || p.Value.IndexRoot == name).ToList())
			_liveProofs.Remove(pair.Key);

		foreach (var key in _dynamicSlotStates.Keys.Where(k => k == name || k.StartsWith($"{name}|", StringComparison.Ordinal)).ToList())
			_dynamicSlotStates.Remove(key);
	}

	private void InvalidateAllProofs()
	{
		_liveProofs.Clear();
		_dynamicSlotStates.Clear();
	}

	private bool TryGetIndexedArray(
		IndexExpressionSyntax idx,
		SymbolTable scope,
		out MovePath? arrayPath,
		out ArrayTypeSymbol? array,
		out string indexKey)
	{
		arrayPath = null;
		array = null;
		indexKey = string.Empty;

		var path = MovePathBuilder.TryBuild(idx.Left);
		if (path is null
			|| ResolveType(idx.Left, scope) is not ArrayTypeSymbol candidate
			|| !OwnershipTypeFacts.NeedsDestruction(candidate.ElementType, context))
			return false;

		arrayPath = path;
		array = candidate;
		indexKey = CanonicalIndex(idx.Index);
		return true;
	}

	private bool TryGetDynamicIndexedElement(IndexExpressionSyntax idx, SymbolTable scope, out string arrayName, out string indexKey)
	{
		arrayName = string.Empty;
		indexKey = string.Empty;
		if (MovePathBuilder.TryGetConstantIndex(idx.Index, out _))
			return false;

		if (!TryGetIndexedArray(idx, scope, out var arrayPath, out _, out indexKey)
			|| arrayPath is null)
			return false;

		arrayName = arrayPath.ToString();
		return true;
	}

	private bool MayContainUnavailableElements(string arrayName)
	{
		return _arraysWithPotentiallyUnavailableElements.Contains(arrayName);
	}

	private void RequireConstantIndexUnaffectedByDynamicMove(ExpressionSyntax target, SymbolTable scope)
	{
		if (target is not IndexExpressionSyntax idx
			|| !MovePathBuilder.TryGetConstantIndex(idx.Index, out _)
			|| !TryGetIndexedArray(idx, scope, out var arrayPath, out _, out var indexKey)
			|| arrayPath is null)
			return;

		var arrayName = arrayPath.ToString();
		if (!MayContainUnavailableElements(arrayName) || !HasDynamicMovedSlots(arrayName) || HasLiveProof(arrayName, indexKey))
			return;

		Report(idx, $"Cannot access element '{arrayName}[{indexKey}]': its liveness is not proven by an IsLive true branch.",
			DiagnosticIds.InactiveArrayElementAccess);
	}

	/// <summary>
	/// A constant-index replacement of a local fixed array whose slots are
	/// tracked by runtime state can conditionally drop the selected old slot.
	/// Direct incoming array results carry that state without a local dynamic
	/// move having invalidated a constant destination's known disposition.
	/// </summary>
	private bool HasDynamicMovedSlots(string arrayName)
	{
		var prefix = $"{arrayName}|";
		return _dynamicSlotStates.Any(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal) && pair.Value == OwnershipState.Moved);
	}

	private void RequireIndexedElementLive(IndexExpressionSyntax idx, SymbolTable scope)
	{
		if (!TryGetIndexedArray(idx, scope, out var arrayPath, out var array, out var indexKey)
			|| arrayPath is null || array is null)
			return;

		var arrayName = arrayPath.ToString();
		if (_state.TryGetValue(arrayPath, out var rootState) && rootState == OwnershipState.Conditional)
		{
			Report(idx, $"Use of potentially moved array '{arrayName}'", DiagnosticIds.UseOfMovedVariable);
			return;
		}

		if (MayContainUnavailableElements(arrayName))
		{
			// Once a runtime-selected element has been moved, every later access is potentially
			// overlapping and must present fresh evidence for the exact index used by the access.
			if (!HasLiveProof(arrayName, indexKey))
				Report(idx, $"Cannot access element '{arrayName}[{indexKey}]': its liveness is not proven by an IsLive true branch.",
					DiagnosticIds.InactiveArrayElementAccess);
			return;
		}

		// Pre-INC behavior: constant indices and reads from statically uniform local arrays do
		// not need a runtime proof. Only nonuniform arrays still require an IsLive true branch.
		if (MovePathBuilder.TryGetConstantIndex(idx.Index, out _)
			|| IsUniformLiveLocalArray(arrayPath, array, scope)
			|| HasLiveProof(arrayName, indexKey))
			return;

		Report(idx, $"Cannot access element '{arrayName}[{indexKey}]': its liveness is not proven by an IsLive true branch.",
			DiagnosticIds.InactiveArrayElementAccess);
	}

	/// <summary>
	/// Records an ownership-consuming read of one runtime-selected element. Runtime index
	/// expressions are values, not identities: two different index variables can select the same
	/// slot. Every proof for that array is therefore invalidated after consumption, and every
	/// cached slot state for the array is marked Moved until fresh evidence is established.
	/// The emitter is told to clear the exact element's runtime live flag after loading the payload.
	/// </summary>
	private bool MarkDynamicSlotMoved(IndexExpressionSyntax idx, SymbolTable scope)
	{
		if (!TryGetDynamicIndexedElement(idx, scope, out var arrayName, out var indexKey)
			|| ResolveType(idx.Left, scope) is not ArrayTypeSymbol array)
			return false;

		var slotPrefix = $"{arrayName}|";
		foreach (var key in _dynamicSlotStates.Keys.Where(k => k.StartsWith(slotPrefix, StringComparison.Ordinal)).ToList())
			_dynamicSlotStates[key] = OwnershipState.Moved;

		InvalidateProofsForArray(arrayName);
		_arraysWithPotentiallyUnavailableElements.Add(arrayName);
		var arrayPlace = new MovePath(arrayName).Canonical;
		var slotIdentity = new IndexedSlotIdentity(arrayPlace, arrayPlace, indexKey, 0, array.Size);
		context.FactsWriter.DynamicMoves[idx] = new DynamicOwnershipMove(arrayName, idx.Index, array.Size, idx.Span)
		{
			IntrinsicIdentity = IsLiveIntrinsicContract.Identity,
			IndexKey = indexKey,
			DependencyVersion = 0,
			SlotIdentity = slotIdentity
		};
		SyncOwnershipDomainFromState();
		return true;
	}

	private static bool ContainsDynamicReadFromArray(ExpressionSyntax expression, string arrayRoot)
	{
		if (expression is IndexExpressionSyntax { Left: IdentifierExpressionSyntax sourceId }
			&& sourceId.Name == arrayRoot)
			return true;

		foreach (var child in expression.GetChildren().OfType<ExpressionSyntax>())
		{
			if (ContainsDynamicReadFromArray(child, arrayRoot))
				return true;
		}

		return false;
	}

	private void MarkDynamicSlotLive(IndexExpressionSyntax idx, SymbolTable scope)
	{
		if (!TryGetDynamicIndexedElement(idx, scope, out var arrayName, out var indexKey))
			return;

		_dynamicSlotStates[DynamicSlotKey(arrayName, indexKey)] = OwnershipState.Live;
		InvalidateProofsForSlot(arrayName, indexKey);
		// A write restores only the selected element. It does not prove that all
		// previously moved elements are live again.
		context.FactsWriter.DynamicMoves.Remove(idx);
		SyncOwnershipDomainFromState();
	}

	private void AnalyzeDeclaration(VariableDeclarationSyntax v, SymbolTable scope)
	{
		if (!context.VariableSymbols.TryGetValue(v, out var symbol))
			return;

		scope.Declare(symbol);
		_declarationSpans[symbol.Name] = v.Span;

		// A 'ref'/'refvar' local borrows storage; record its provenance so later writes through the
		// reference resolve back to the owner's move path. The initializer may be a borrow
		// ('refvar owner') or another reference local.
		var declaresReference = v.Type is "ref" or "refvar"
			|| (v.Type is { } typeName
				&& (typeName.StartsWith("refvar ", StringComparison.Ordinal)
					|| typeName.StartsWith("ref ", StringComparison.Ordinal)));
		if (declaresReference
			&& v.Initializer is not null
			&& ResolveMovePath(v.Initializer) is { } borrowTarget)
			_referenceProvenance[symbol.Name] = borrowTarget;

		var destroys = OwnershipTypeFacts.NeedsDestruction(symbol.Type, context);
		var root = new MovePath(symbol.Name);
		var graphMoved = GraphFacts is not null && GraphFacts.IsMovedAt(v.Span);

		if (v.Initializer is null)
		{
			if (destroys)
				_state[root] = graphMoved ? OwnershipState.Moved : OwnershipState.Uninitialized;
			return;
		}

		AnalyzeExpression(v.Initializer, scope);

		if (!destroys)
			return;

		// Extracting an owned value through an untracked raw-pointer dereference cannot be
		// tracked, so it is rejected deterministically instead of guessing a tracked root (§16.2).
		if (v.Initializer is UnaryExpressionSyntax { Operator: "*" })
		{
			Report(v, "Cannot move a resource out of an untracked raw-pointer dereference.",
				DiagnosticIds.UnknownAliasedMoveAssignment);
			return;
		}

		if (RejectDestructorReceiverMove(v.Initializer, scope))
			return;

		// Direct local arrays carry their actual slot state to the new owner.
		// Indirect storage still requires a separate verified transport.
		if (ResolveType(v.Initializer, scope) is ArrayTypeSymbol { } wholeArraySource
			&& OwnershipTypeFacts.NeedsDestruction(wholeArraySource.ElementType, context))
		{
			if (IsDirectArrayResult(v.Initializer, wholeArraySource))
			{
				_state[root] = OwnershipState.Live;
				_arraysWithPotentiallyUnavailableElements.Add(root.Root);
				return;
			}

			var wholeArrayPath = MovePathBuilder.TryBuild(v.Initializer);
			if (v.Initializer is not IdentifierExpressionSyntax || wholeArrayPath is null
				|| !IsDirectArrayOwner(wholeArrayPath, scope))
			{
				Report(v.Initializer, "Whole-array ownership transfer requires an available directly owned local array.",
					DiagnosticIds.DynamicIndexOwnershipUnsupported);
				return;
			}

			TransferArrayFacts(wholeArrayPath, root, wholeArraySource, scope);
			context.FactsWriter.DeclarationMoves[v] = wholeArrayPath;
			RecordWholeOwnerMove(v.Initializer, wholeArrayPath, scope);
			MarkMoved(wholeArrayPath, scope);
			InvalidateProofsFor(wholeArrayPath.Root);
			return;
		}

		// Initializing an owned local from a runtime-selected array element transfers ownership
		// out of that element even though no static MovePath exists.
		var sourcePath = ResolveMovePath(v.Initializer);
		if (sourcePath is null
			&& v.Initializer is IndexExpressionSyntax sourceIndex
			&& ResolveType(sourceIndex, scope) is { } sourceElementType
			&& OwnershipTypeFacts.NeedsDestruction(sourceElementType, context))
		{
			MarkDynamicSlotMoved(sourceIndex, scope);
		}

		// Initializing an owned local from an owned source path transfers ownership (a move).
		var transferredStructState = false;
		if (sourcePath is not null && OwnsDestructibleValue(sourcePath, scope))
		{
			if (HasDestructorAncestor(v.Initializer, scope))
			{
				Report(v, $"Cannot move '{sourcePath}' out of an aggregate with a user-defined destructor.",
					DiagnosticIds.PartialMoveFromDestructorAggregate);
			}
			else
			{
				if (symbol.Type is StructTypeSymbol && OwnershipStructStatePlan.GetFieldStateCount(symbol.Type, context) > 0
					&& sourcePath.Equals(MovePathBuilder.TryBuild(v.Initializer)) && sourcePath.ToFieldPathString() is not null)
				{
					TransferStructFacts(sourcePath, root);
					transferredStructState = true;
				}

				MarkMoved(sourcePath, scope);
				InvalidateProofsFor(sourcePath.Root);
				RecordWholeOwnerMove(v.Initializer, sourcePath, scope);
				RecordOwnedProjectionMove(v.Initializer, sourcePath, scope);
				context.FactsWriter.DeclarationMoves[v] = sourcePath;
			}
		}

		if (!transferredStructState)
			_state[root] = OwnershipState.Live;
	}

	private void AnalyzeExpression(ExpressionSyntax expr, SymbolTable scope)
	{
		switch (expr)
		{
			case TernaryExpressionSyntax conditional when OwnershipTypeFacts.GetConditionalWholeOwners(conditional, scope, context) is { } owners:
				AnalyzeConditionalWholeMove(conditional, owners.Then, owners.Else, scope);
				break;

			case BinaryExpressionSyntax bin when bin.Operator == "=":
				AnalyzeAssignment(bin, scope);
				break;

			case CallExpressionSyntax call:
				AnalyzeCall(call, scope);
				break;

			case BinaryExpressionSyntax bin:
				AnalyzeExpression(bin.Left, scope);
				AnalyzeExpression(bin.Right, scope);
				break;

			case MemberAccessExpressionSyntax m:
				AnalyzeExpression(m.Expression, scope);
				break;

			case IndexExpressionSyntax idx:
				RequireIndexedElementLive(idx, scope);
				AnalyzeExpression(idx.Left, scope);
				AnalyzeExpression(idx.Index, scope);
				break;

			case UnaryExpressionSyntax u:
				if (u.Operand is not null)
					AnalyzeExpression(u.Operand, scope);
				if ((u.Operator.StartsWith("++", StringComparison.Ordinal)
						|| u.Operator.StartsWith("--", StringComparison.Ordinal))
					&& u.Operand is not null)
					InvalidateProofsForWrittenTarget(u.Operand);
				break;

			case BorrowExpressionSyntax b:
				AnalyzeExpression(b.Expression, scope);
				break;

			default:
				// Ternaries, coalesce, aggregate initializers, array literals, interpolation, and
				// patterns can all contain owned element reads. Walk their expression children so
				// those reads cannot bypass IsLive proof validation. Compound assignment is handled
				// in AnalyzeAssignment: the parser desugars it into an outer '=' node, so this branch
				// can never observe the original compound operator.
				foreach (var child in expr.GetChildren().OfType<ExpressionSyntax>())
					AnalyzeExpression(child, scope);
				break;
		}
	}

	/// <summary>
	/// Both direct arms start from the state after the predicate. Record
	/// each consuming source, then join their availability rather than
	/// interpreting the second move as following the first.
	/// </summary>
	private void AnalyzeConditionalWholeMove(TernaryExpressionSyntax conditional, VariableSymbol thenOwner, VariableSymbol elseOwner, SymbolTable scope)
	{
		AnalyzeExpression(conditional.Condition, scope);
		var thenPath = new MovePath(thenOwner.Name);
		var elsePath = new MovePath(elseOwner.Name);
		var array = thenOwner.Type as ArrayTypeSymbol;
		var thenLive = array is not null ? IsDirectArrayOwner(thenPath, scope) : ComputeWholeState(thenPath) == OwnershipState.Live;
		var elseLive = array is not null ? IsDirectArrayOwner(elsePath, scope) : ComputeWholeState(elsePath) == OwnershipState.Live;
		if (!thenLive)
			Report(conditional.ThenExpression, $"Use of moved or unavailable variable '{thenPath.Root}'", DiagnosticIds.UseOfMovedVariable);

		if (!elseLive)
			Report(conditional.ElseExpression, $"Use of moved or unavailable variable '{elsePath.Root}'", DiagnosticIds.UseOfMovedVariable);

		if (!thenLive || !elseLive)
			return;

		RecordWholeOwnerMove(conditional.ThenExpression, thenPath, scope);
		RecordWholeOwnerMove(conditional.ElseExpression, elsePath, scope);
		if (array is not null)
			context.FactsWriter.ConditionalArrayResults[conditional] = array;

		if (thenPath.Equals(elsePath))
		{
			MarkMoved(thenPath, scope);
		}
		else
		{
			MarkConditionalMove(thenPath, scope);
			MarkConditionalMove(elsePath, scope);
		}

		InvalidateProofsFor(thenPath.Root);
		InvalidateProofsFor(elsePath.Root);
	}

	private void AnalyzeAssignment(BinaryExpressionSyntax bin, SymbolTable scope)
	{
		AnalyzeExpression(bin.Right, scope);
		// The checked receiver transaction already carries its selected
		// old-child disposition. Do not reinterpret it as a local name.
		if (context.Facts.Assignments.TryGetValue(bin, out var receiverPlan)
			&& ResolveDestructorReceiverSource(bin.Left) is { } receiverPath
			&& receiverPath.Equals(receiverPlan.DestinationMovePath))
			return;

		RequireConstantIndexUnaffectedByDynamicMove(bin.Left, scope);

		// Any write can change the tracked array place or the index value used by an earlier
		// IsLive proof. Normalize through reference provenance and invalidate before early
		// returns so field writes, aliases, increments and dynamic element writes are covered.
		InvalidateProofsForWrittenTarget(bin.Left);

		// Rebinding a borrowed 'ref'/'refvar' local to another reference is a pointer reassignment,
		// not an ownership transfer; it just retargets the provenance. Parameters are not
		// rebindable: assigning to a 'ref'/'refvar' parameter writes through it (value copy).
		if (bin.Left is IdentifierExpressionSyntax rebindId
			&& !_parameterReferenceNames.Contains(rebindId.Name)
			&& (_referenceProvenance.ContainsKey(rebindId.Name)
				|| (scope.Lookup(rebindId.Name) ?? context.ResolveGlobalReference(rebindId.Name, out _)) is VariableSymbol { IsGlobal: true, Type: PointerTypeSymbol })
			&& (context.Facts.BinaryExpressions.TryGetValue(bin, out var binding) && binding.IsSuccess
				? binding.RightType is PointerTypeSymbol
				: bin.Right is BorrowExpressionSyntax || ResolveType(bin.Right, scope) is PointerTypeSymbol))
		{
			if (_referenceProvenance.ContainsKey(rebindId.Name) && ResolveMovePath(bin.Right) is { } reboundTarget)
				_referenceProvenance[rebindId.Name] = reboundTarget;
			context.FactsWriter.ReferenceRebinds.Add(bin);
			return;
		}

		var destPath = ResolveMovePath(bin.Left);
		var destType = ResolveType(bin.Left, scope);

		// A variant write replaces the complete tagged owner, even when the
		// selected payload itself is copyable. Preserve its root cleanup plan.
		if (bin.Left is MemberAccessExpressionSyntax { Expression: IdentifierExpressionSyntax receiver } member
			&& scope.Lookup(receiver.Name) is VariableSymbol { IsGlobal: false, Type: UnionTypeSymbol { IsUnsafe: false } union }
			&& OwnershipTypeFacts.IsResourceOwningUnion(union, context)
			&& union.FindField(member.MemberName) is { } unionField
			&& !(IsDesugaredCompoundAssignment(bin) && !OwnershipTypeFacts.NeedsDestruction(unionField.Type, context)))
		{
			destPath = new MovePath(receiver.Name);
			destType = union;
		}

		// Assignment through a borrowed 'ref'/'refvar' local targets the referenced storage, so the
		// effective destination type is the referent's type and the effective move path is the
		// borrowed owner's path (§17).
		if (bin.Left is IdentifierExpressionSyntax borrowedId
			&& _referenceProvenance.TryGetValue(borrowedId.Name, out var borrowedTarget))
			destType = ResolvePathType(borrowedTarget, scope) ?? destType;

		if (destType is null)
		{
			AnalyzeExpression(bin.Left, scope);
			return;
		}

		var destroys = OwnershipTypeFacts.NeedsDestruction(destType, context);
		if (!destroys)
			return;

		if (RejectDestructorReceiverMove(bin.Right, scope))
			return;

		// The parser desugars `target += rhs` to `target = (target + rhs)`. Detect that shape
		// structurally (shared left operand node) so the owned compound form is rejected instead
		// of being mistaken for an ordinary assignment. Scalar/index compounds are still legal;
		// their proof invalidation already happened above.
		if (IsDesugaredCompoundAssignment(bin))
		{
			Report(bin.Left, "Compound assignment to an owned value is not supported.",
				DiagnosticIds.DynamicIndexOwnershipUnsupported);
			return;
		}

		// Untracked raw-pointer boundary: an ownership transfer through a dereference cannot be
		// tracked, so it is rejected deterministically instead of guessing a tracked root.
		if (bin.Left is UnaryExpressionSyntax { Operator: "*" } || bin.Right is UnaryExpressionSyntax { Operator: "*" })
		{
			Report(bin, "Cannot perform an ownership transfer through a raw pointer dereference.",
				DiagnosticIds.UnknownAliasedMoveAssignment);
			return;
		}

		if (ResolveType(bin.Right, scope) is ArrayTypeSymbol { } wholeArrayAssignSource
			&& OwnershipTypeFacts.NeedsDestruction(wholeArrayAssignSource.ElementType, context))
		{
			var wholeArraySourcePath = MovePathBuilder.TryBuild(bin.Right);
			var directResult = IsDirectArrayResult(bin.Right, wholeArrayAssignSource);
			if (destPath is null || bin.Left is not IdentifierExpressionSyntax
				|| ResolveType(bin.Left, scope) is not ArrayTypeSymbol { } wholeArrayAssignDest
				|| !IsDirectArrayStorage(destPath, scope)
				|| !wholeArrayAssignSource.Equals(wholeArrayAssignDest)
				|| !directResult && (bin.Right is not IdentifierExpressionSyntax || wholeArraySourcePath is null
					|| !IsDirectArrayOwner(wholeArraySourcePath, scope) || wholeArraySourcePath.Root == destPath.Root))
			{
				Report(bin.Right, "Whole-array ownership transfer requires distinct directly owned local arrays.",
					DiagnosticIds.DynamicIndexOwnershipUnsupported);
				return;
			}
		}

		if (bin.Right is TernaryExpressionSyntax conditional
			&& OwnershipTypeFacts.GetConditionalWholeOwners(conditional, scope, context) is { } conditionalOwners
			&& destPath is not null)
		{
			ReportOverlap(bin, MovePath.Classify(destPath, new MovePath(conditionalOwners.Then.Name)));
			if (!ReferenceEquals(conditionalOwners.Then, conditionalOwners.Else))
				ReportOverlap(bin, MovePath.Classify(destPath, new MovePath(conditionalOwners.Else.Name)));
		}

		var sourcePath = ResolveMovePath(bin.Right);
		var sourceIsMove = sourcePath is not null && OwnsDestructibleValue(sourcePath, scope);
		var sourceDynamicIndex = sourcePath is null ? bin.Right as IndexExpressionSyntax : null;
		var sourceDynamicMove = sourceDynamicIndex is not null
			&& ResolveType(sourceDynamicIndex, scope) is { } sourceElementType
			&& OwnershipTypeFacts.NeedsDestruction(sourceElementType, context);

		// Dynamic-index destination: a non-constant index into a local fixed array of owned
		// elements relies on the runtime per-element live flag. Any element is either Live or
		// Unavailable, so both initialization and replacement are legal; the emitter destroys the
		// old value only when that flag is set. Source/destination overlap remains forbidden.
		DynamicDestinationRegion? destinationRegion = null;
		if (destPath is null && bin.Left is IndexExpressionSyntax dynamicIndex
			&& dynamicIndex.Left is IdentifierExpressionSyntax dynamicArrayId
			&& ResolveType(dynamicIndex.Left, scope) is ArrayTypeSymbol dynamicArray
			&& !MovePathBuilder.TryGetConstantIndex(dynamicIndex.Index, out _))
		{
			// Runtime element flags are attached to local fixed-array roots only; a field
			// projection has no independent flag storage and remains outside this feature.
			var arrayPath = new MovePath(dynamicArrayId.Name);
			var sourceMayAliasCandidate = sourcePath is not null && sourcePath.Root == arrayPath.Root
				|| bin.Right is IndexExpressionSyntax sourceIndex
					&& sourceIndex.Left is IdentifierExpressionSyntax sourceArrayId
					&& sourceArrayId.Name == dynamicArrayId.Name;
			var arraySymbol = scope.Lookup(dynamicArrayId.Name) as VariableSymbol;
			// Only a local `var Resource[N] values;` declaration allocates the storage that the
			// runtime element flags describe. A bare typed declaration is not an owning local.
			var isTrackedLocalArray = arraySymbol is { IsMutable: true, IsGlobal: false, IsMoved: false, Origin: OriginKind.Local };
			var arrayWasMoved = _state.TryGetValue(arrayPath, out var arrayState)
				&& arrayState is OwnershipState.Moved or OwnershipState.Disposed;
			if (!isTrackedLocalArray || sourceMayAliasCandidate || arrayWasMoved)
			{
				Report(bin, "Dynamic-index ownership assignment is not supported: the target element is not statically identifiable.",
					DiagnosticIds.DynamicIndexOwnershipUnsupported);
				return;
			}

			destinationRegion = new DynamicDestinationRegion(arrayPath, dynamicIndex.Index, dynamicArray.Size);
			if (ContainsDynamicReadFromArray(bin.Right, arrayPath.Root))
			{
				Report(bin, "A dynamic element write cannot overlap an owned element read from the same array.",
					DiagnosticIds.DynamicIndexOwnershipUnsupported);
				return;
			}

			MarkDynamicSlotLive(dynamicIndex, scope);
		}

		// Direct fixed-array elements already use frame-local liveness flags in the
		// backend. A sequential state cannot prove which incoming branch initialized
		// the slot, so preserve that conditional cleanup obligation in binding.
		var trackedFixedElement = bin.Left is IndexExpressionSyntax { Left: IdentifierExpressionSyntax arrayRoot }
			&& destPath is { Depth: 1 } && destPath.Root == arrayRoot.Name
			&& destPath.Steps[0].Kind == ProjectionStepKind.FixedIndex
			&& scope.Lookup(arrayRoot.Name) is VariableSymbol { IsGlobal: false, Origin: OriginKind.Local, Type: ArrayTypeSymbol };
		var destState = trackedFixedElement || destinationRegion is not null || destType is ArrayTypeSymbol && destPath is { Depth: 0 }
			? DestinationOwnershipState.Conditional
			: destPath is not null && HasTrackedStructState(destPath, scope)
				? ComputeTrackedStructDestinationState(destPath)
				: ComputeDestinationState(destPath);
		var relation = MovePathRelation.None;

		if (sourceIsMove && destPath is not null && sourcePath is not null)
		{
			relation = MovePath.Classify(destPath, sourcePath);
			ReportOverlap(bin, relation);
		}

		if (HasDestructorAncestor(bin.Right, scope) && sourceIsMove)
		{
			Report(bin, $"Cannot move '{sourcePath}' out of an aggregate with a user-defined destructor.",
				DiagnosticIds.PartialMoveFromDestructorAggregate);
			return;
		}

		var isResourceUnion = destType is UnionTypeSymbol unionType && OwnershipTypeFacts.IsResourceOwningUnion(unionType, context);
		var plan = PlanCleanup(isResourceUnion, destState);

		context.FactsWriter.Assignments[bin] = new ResolvedAssignmentOperation(
			bin.Left,
			destType,
			destPath,
			destinationRegion,
			destState,
			plan,
			isResourceUnion ? ReplacementKind.TagAwareUnionReplace : ReplacementKind.Ordinary,
			sourceIsMove ? SourceOwnershipAction.Move : SourceOwnershipAction.Copy,
			sourcePath,
			relation);

		if (destPath is not null)
		{
			if (destType is ArrayTypeSymbol array && sourcePath is { Depth: 0 } && sourceIsMove)
			{
				TransferArrayFacts(sourcePath, destPath, array, scope);
			}
			else if (sourceIsMove && sourcePath is not null && relation == MovePathRelation.Disjoint
				&& destType is StructTypeSymbol && OwnershipStructStatePlan.GetFieldStateCount(destType, context) > 0
				&& sourcePath.ToFieldPathString() is not null && destPath.ToFieldPathString() is not null
				&& sourcePath.Equals(MovePathBuilder.TryBuild(bin.Right)) && destPath.Equals(MovePathBuilder.TryBuild(bin.Left)))
			{
				TransferStructFacts(sourcePath, destPath);
			}
			else
			{
				// Installing a complete value restores all of its owned descendants.
				foreach (var descendant in _state.Keys.Where(destPath.IsStrictAncestorOf).ToArray())
					_state.Remove(descendant);

				_state[destPath] = OwnershipState.Live;
				if (destType is ArrayTypeSymbol returnedArray && IsDirectArrayResult(bin.Right, returnedArray))
					_arraysWithPotentiallyUnavailableElements.Add(destPath.Root);
			}
		}
		// A dynamic destination intentionally leaves static per-element state untouched: the
		// runtime flag is authoritative for that slot, and claiming all candidates Live would
		// permit reads of slots that were never initialized.

		if (sourceIsMove && sourcePath is not null)
		{
			RecordWholeOwnerMove(bin.Right, sourcePath, scope);
			RecordOwnedProjectionMove(bin.Right, sourcePath, scope);
			MarkMoved(sourcePath, scope);
			InvalidateProofsFor(sourcePath.Root);
		}
		else if (sourceDynamicMove && sourceDynamicIndex is not null)
			MarkDynamicSlotMoved(sourceDynamicIndex, scope);
	}

	private void AnalyzeCall(CallExpressionSyntax call, SymbolTable scope)
	{
		context.Facts.Calls.TryGetValue(call, out var func);

		// Call arguments are checked while the caller's proof is still active. After the call,
		// any non-query call may have mutated tracked state through aliases, so all proofs are
		// conservatively dropped at the call edge.
		var arguments = context.GetEffectiveCallArguments(call);
		for (var i = 0; i < arguments.Count; i++)
		{
			var argument = arguments[i];

			// Delegate parameter by-ref information is not exposed through the direct-call binding.
			// A resource-owning dynamic element must not be assumed to transfer through a delegate
			// call, because a by-ref parameter would leave the source flag live.
			if (context.Facts.DelegateCalls.ContainsKey(call)
				&& argument is IndexExpressionSyntax delegateIndex
				&& ResolveType(delegateIndex, scope) is { } delegateElementType
				&& OwnershipTypeFacts.NeedsDestruction(delegateElementType, context))
			{
				Report(delegateIndex, "Owned dynamic elements cannot be passed to delegate calls.",
					DiagnosticIds.DynamicIndexOwnershipUnsupported);
				AnalyzeExpression(argument, scope);
				continue;
			}

			// Validate the argument while the caller's proof is still active. Transfer bookkeeping
			// below consumes that proof, so it must run only after the read has been checked.
			AnalyzeExpression(argument, scope);

			if (func is not null && i + func.DeclaredParameterStart < func.Parameters.Count)
			{
				var parameter = func.Parameters[i + func.DeclaredParameterStart];
				if (parameter.Type.Equals(TypeSymbol.String))
					continue;

				if (parameter.Type is not PointerTypeSymbol && RejectDestructorReceiverMove(argument, scope))
					continue;

				if (!func.IsExtern && !func.IsExported && !func.IsNativeAbi
					&& parameter.Type is ArrayTypeSymbol array && OwnershipTypeFacts.NeedsDestruction(array, context))
				{
					if (IsDirectArrayResult(argument, array))
						continue;

					if (argument is not IdentifierExpressionSyntax || MovePathBuilder.TryBuild(argument) is not { } owner || !IsDirectArrayOwner(owner, scope))
					{
						Report(argument, "Owning array argument requires a direct available owner or direct callable result.", DiagnosticIds.DynamicIndexOwnershipUnsupported);
						continue;
					}

					RecordWholeOwnerMove(argument, owner, scope);
					MarkMoved(owner, scope);
					InvalidateProofsFor(owner.Root);
					continue;
				}

				var byValue = parameter.Type is not PointerTypeSymbol;
				if (byValue
					&& argument is UnaryExpressionSyntax { Operator: "*" }
					&& ResolveType(argument, scope) is { } pointeeType
					&& OwnershipTypeFacts.NeedsDestruction(pointeeType, context))
				{
					Report(argument, "Cannot move a resource out of an untracked raw-pointer dereference.",
						DiagnosticIds.UnknownAliasedMoveAssignment);
					continue;
				}

				var path = byValue ? ResolveMovePath(argument) : null;
				if (path is not null && OwnsDestructibleValue(path, scope))
				{
					if (HasDestructorAncestor(argument, scope))
					{
						Report(argument, $"Cannot move '{path}' out of an aggregate with a user-defined destructor.",
							DiagnosticIds.PartialMoveFromDestructorAggregate);
						continue;
					}

					RecordWholeOwnerMove(argument, path, scope);
					RecordOwnedProjectionMove(argument, path, scope);
					MarkMoved(path, scope);
					InvalidateProofsFor(path.Root);
				}
				else if (byValue && path is null && argument is IndexExpressionSyntax argumentIndex
					&& ResolveType(argumentIndex, scope) is { } argumentElementType
					&& OwnershipTypeFacts.NeedsDestruction(argumentElementType, context))
					MarkDynamicSlotMoved(argumentIndex, scope);
			}
		}

		if (!context.Facts.IsLiveQueries.ContainsKey(call) && !IsKnownPureCall(call, func))
			InvalidateAllProofs();
	}

	/// <summary>
	/// A call may preserve IsLive proofs only when the resolved callable is a trusted SDK symbol
	/// and its signature cannot carry a mutable alias to tracked state. The written callee name
	/// is never evidence: a project or package declaration with the same spelling must act as a
	/// mutation barrier. Delegate invocations have no resolved function identity and always fail
	/// closed.
	/// </summary>
	private bool IsKnownPureCall(CallExpressionSyntax call, FunctionSymbol? func)
	{
		if (context.Facts.DelegateCalls.ContainsKey(call)
			|| func is null
			|| func.DeclaringUnit is null
			|| !context.FileContexts.TryGetValue(func.DeclaringUnit, out var fileContext))
			return false;

		var origin = fileContext.Origin;
		if (origin != SourceOrigin.BaseSdk && origin != SourceOrigin.SystemSdk)
			return false;

		var name = func.Name;
		var trustedFamily = name.StartsWith("System.Console.", StringComparison.Ordinal)
			|| name.StartsWith("System.Math.", StringComparison.Ordinal)
			|| name.StartsWith("System.Convert.", StringComparison.Ordinal)
			|| name.StartsWith("System.String.", StringComparison.Ordinal);
		if (!trustedFamily)
			return false;

		// No parameter may expose a mutable alias, aggregate storage or owned value to the
		// callee. Scalars and immutable strings are the only verified non-mutating inputs.
		foreach (var parameter in func.Parameters)
		{
			var type = parameter.Type;
			if (type is PointerTypeSymbol or RawPointerTypeSymbol or ArrayTypeSymbol or StructTypeSymbol
				|| OwnershipTypeFacts.NeedsDestruction(type, context) && !type.Equals(TypeSymbol.String))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Builds the move path for an expression, resolving the root of a borrowed 'ref'/'refvar'
	/// local to the storage it references, so reads and writes through the reference project onto
	/// the underlying owner's move path (§17).
	/// </summary>
	private MovePath? ResolveMovePath(ExpressionSyntax expr)
	{
		var path = MovePathBuilder.TryBuild(expr);
		if (path is null)
			return null;

		if (_referenceProvenance.TryGetValue(path.Root, out var target))
		{
			var resolved = target;
			foreach (var step in path.Steps)
				resolved = resolved.Append(step);
			return resolved;
		}

		return path;
	}

	/// <summary>
	/// Computes the disposition of the selected subtree without promoting
	/// a partially initialized ancestor or sibling to a complete value.
	/// Repeated sites use the existing runtime field-state plan.
	/// </summary>
	private DestinationOwnershipState ComputeTrackedStructDestinationState(MovePath path)
	{
		if (_repeatedDepth > 0)
			return DestinationOwnershipState.Conditional;

		var direct = EffectiveStructState(_state, path);
		var descendants = _state.Where(pair => path.IsStrictAncestorOf(pair.Key)).Select(pair => pair.Value).ToArray();
		if (direct == OwnershipState.Conditional || descendants.Contains(OwnershipState.Conditional))
			return DestinationOwnershipState.Conditional;

		if (direct == OwnershipState.Live && descendants.All(state => state == OwnershipState.Live))
			return DestinationOwnershipState.WholeLive;

		if (direct is OwnershipState.Live or OwnershipState.Partial
			|| descendants.Any(state => state is OwnershipState.Live or OwnershipState.Partial))
			return DestinationOwnershipState.Partial;

		return DestinationOwnershipState.Unavailable;
	}

	private DestinationOwnershipState ComputeDestinationState(MovePath? path)
	{
		if (path is null)
			return DestinationOwnershipState.Unavailable;

		// Fixed-index element projections carry their own ownership. They must not
		// inherit the aggregate's whole-value liveness, otherwise partial array
		// initialization would make an untracked element look Live (and get a
		// spurious pre-store destruction). An element with no direct entry is
		// Unavailable; runtime element live-flags govern replacement and cleanup.
		if (path.Steps.Count > 0
			&& path.Steps[^1].Kind == ProjectionStepKind.FixedIndex
			&& !_state.ContainsKey(path))
		{
			return DestinationOwnershipState.Unavailable;
		}

		return ComputeWholeState(path) switch
		{
			OwnershipState.Live => DestinationOwnershipState.WholeLive,
			OwnershipState.Partial => DestinationOwnershipState.Partial,
			OwnershipState.Conditional => DestinationOwnershipState.Conditional,
			_ => DestinationOwnershipState.Unavailable
		};
	}

	private OwnershipState ComputeWholeState(MovePath path)
	{
		var hasDirect = _state.TryGetValue(path, out var direct);
		var descendants = new List<OwnershipState>();
		foreach (var entry in _state)
			if (path.IsStrictAncestorOf(entry.Key))
				descendants.Add(entry.Value);

		if (descendants.Count == 0)
			return hasDirect ? direct : InheritFromAncestor(path);

		if (hasDirect && direct is OwnershipState.Moved or OwnershipState.Disposed or OwnershipState.Conditional)
			return direct;

		// An inherited live parent still owns the unaffected siblings when
		// one deeper field has been moved. Inspect explicit ancestor facts
		// rather than recursively computing the enclosing aggregate.
		var inheritedLive = !hasDirect && _state.Where(pair => pair.Key.IsStrictAncestorOf(path))
			.OrderByDescending(pair => pair.Key.Depth).FirstOrDefault().Value == OwnershipState.Live;
		var anyLive = inheritedLive || (hasDirect && direct == OwnershipState.Live) || descendants.Contains(OwnershipState.Live);
		var anyUnavailable = descendants.Exists(state => state != OwnershipState.Live);

		if (anyLive && anyUnavailable)
			return OwnershipState.Partial;
		if (anyLive)
			return OwnershipState.Live;
		return OwnershipState.Uninitialized;
	}

	private OwnershipState InheritFromAncestor(MovePath path)
	{
		MovePath? nearest = null;
		foreach (var key in _state.Keys)
			if (key.IsStrictAncestorOf(path) && (nearest is null || key.Depth > nearest.Depth))
				nearest = key;

		if (nearest is null)
			return OwnershipState.Uninitialized;

		return ComputeWholeState(nearest) switch
		{
			OwnershipState.Live or OwnershipState.Partial => OwnershipState.Live,
			var other => other
		};
	}

	private static DestinationCleanupPlan PlanCleanup(bool isResourceUnion, DestinationOwnershipState destState)
	{
		if (isResourceUnion)
			return destState == DestinationOwnershipState.Unavailable
				? DestinationCleanupPlan.None
				: DestinationCleanupPlan.TagAwareUnionCleanup;

		return destState switch
		{
			DestinationOwnershipState.WholeLive => DestinationCleanupPlan.WholeLive,
			DestinationOwnershipState.Partial => DestinationCleanupPlan.ProjectionAware,
			DestinationOwnershipState.Conditional => DestinationCleanupPlan.ConditionalProjectionAware,
			_ => DestinationCleanupPlan.None
		};
	}

	/// <summary>
	/// Records an existing consuming read of a whole local or by-value
	/// parameter. A reference alias is not a movable owner.
	/// </summary>
	private void RecordWholeOwnerMove(ExpressionSyntax expression, MovePath path, SymbolTable scope)
	{
		if (expression is not IdentifierExpressionSyntax identifier || path.Depth != 0 || path.Root != identifier.Name
			|| scope.Lookup(path.Root) is not VariableSymbol { IsGlobal: false } variable
			|| variable.Type is PointerTypeSymbol or RawPointerTypeSymbol
			|| !OwnershipTypeFacts.NeedsDestruction(variable.Type, context))
			return;

		context.FactsWriter.WholeOwnerMoves[expression] = path;
	}

	/// <summary>
	/// Records a stable consuming projection through local struct storage
	/// or a direct fixed-array slot. No reference alias, union payload or
	/// ancestor with a user destructor is admitted by this transport.
	/// </summary>
	private void RecordOwnedProjectionMove(ExpressionSyntax expression, MovePath path, SymbolTable scope)
	{
		if (path.Depth == 0 || !OwnsDestructibleValue(path, scope)
			|| !path.Equals(MovePathBuilder.TryBuild(expression))
			|| scope.Lookup(path.Root) is not VariableSymbol { IsGlobal: false } variable)
			return;

		switch (expression)
		{
			case MemberAccessExpressionSyntax:
				{
					var type = variable.Type;
					foreach (var step in path.Steps)
					{
						if (step.Kind != ProjectionStepKind.Field || type is not StructTypeSymbol owner
							|| context.Destructors.ContainsKey(owner.Identity) || owner.FindField(step.Name!) is not { } field)
							return;

						type = field.Type;
					}

					break;
				}

			case IndexExpressionSyntax { Left: IdentifierExpressionSyntax arrayRoot } index:
				if (path.Depth != 1 || path.Root != arrayRoot.Name || path.Steps[0].Kind != ProjectionStepKind.FixedIndex
					|| !MovePathBuilder.TryGetConstantIndex(index.Index, out var ordinal)
					|| path.Steps[0].Index != ordinal
					|| scope.Lookup(arrayRoot.Name) is not VariableSymbol { IsGlobal: false, Type: ArrayTypeSymbol array }
					|| ordinal < 0 || ordinal >= array.Size)
					return;

				break;

			default:
				return;
		}

		context.FactsWriter.OwnedProjectionMoves[expression] = path;
	}

	/// <summary>
	/// Transfers the selected subtree out of its old storage. Its
	/// descendant facts must not survive as independent live owners.
	/// </summary>
	private void MarkMoved(MovePath path, SymbolTable scope)
	{
		if (GraphFacts is not null
			&& path.ToFieldPathString() is null
			&& _declarationSpans.TryGetValue(path.Root, out var declarationSpan)
			&& !GraphFacts.IsMovedAt(declarationSpan))
		{
			return;
		}

		if (HasTrackedStructState(path, scope))
		{
			foreach (var descendant in _state.Keys.Where(path.IsStrictAncestorOf).ToArray())
			{
				_state.Remove(descendant);
			}
		}

		_state[path] = OwnershipState.Moved;
		SyncOwnershipDomainFromState();
	}

	/// <summary>
	/// Maps the legacy path facts into correlated canonical domain worlds so
	/// ownership operations and joins consume the same representation. A
	/// conditional path contributes both live and moved alternatives.
	/// </summary>
	private void SyncOwnershipDomainFromState()
	{
		var worlds = new List<OwnershipWorld> { OwnershipWorld.Empty };
		foreach (var pair in _state)
		{
			var place = pair.Key.Canonical;
			var next = new List<OwnershipWorld>();
			foreach (var world in worlds)
			{
				switch (pair.Value)
				{
					case OwnershipState.Live:
					case OwnershipState.Partial:
						next.Add(world.Set(place, OwnershipCell.Live(place, place.ResourceId)));
						break;

					case OwnershipState.Moved:
					case OwnershipState.Disposed:
						next.Add(SetAvailability(world, place, Availability.Moved));
						break;

					case OwnershipState.Conditional:
						next.Add(world.Set(place, OwnershipCell.Live(place, place.ResourceId)));
						next.Add(SetAvailability(world, place, Availability.Moved));
						break;
				}
			}

			worlds = next.Count == 0 ? worlds : next;
		}

		_ownershipDomain = OwnershipDomainState.FromWorlds(worlds);
	}

	private static OwnershipWorld SetAvailability(OwnershipWorld world, PlaceKey place, Availability value)
	{
		var cell = OwnershipCell.Initial(place).WithAvailability(value);
		return world.Set(place, cell);
	}

	/// <summary>
	/// Canonical domain snapshot consumed by destination and cleanup checks.
	/// </summary>
	internal OwnershipDomainState CurrentOwnershipDomain
	{
		get
		{
			SyncOwnershipDomainFromState();
			return _ownershipDomain;
		}
	}

	/// <summary>
	/// A whole-owner move on only one alternative makes existing live
	/// descendants conditional too; already unavailable fields remain so.
	/// </summary>
	private void MarkConditionalMove(MovePath path, SymbolTable scope)
	{
		if (HasTrackedStructState(path, scope))
		{
			foreach (var descendant in _state.Keys.Where(path.IsStrictAncestorOf).ToArray())
			{
				if (_state[descendant] is OwnershipState.Live or OwnershipState.Partial)
					_state[descendant] = OwnershipState.Conditional;
			}
		}

		_state[path] = OwnershipState.Conditional;
	}

	private bool OwnsDestructibleValue(MovePath path, SymbolTable scope)
	{
		var type = ResolvePathType(path, scope);
		if (type is null || !OwnershipTypeFacts.NeedsDestruction(type, context))
			return false;

		if (type.Equals(TypeSymbol.String) && (path.Depth > 0
			|| scope.Lookup(path.Root) is VariableSymbol { Origin: OriginKind.Parameter }))
			return false;

		return true;
	}

	/// <summary>
	/// True only when the whole local array is provably live: no moved/disposed element, no
	/// outstanding dynamic move, and either a Live root state or every fixed element Live.
	/// Whole-array transfers are permitted only under this proof so the destination's element
	/// flags can be inherited without losing metadata.
	/// </summary>
	private static bool IsDirectArrayStorage(MovePath path, SymbolTable scope)
	{
		return path.Depth == 0 && scope.Lookup(path.Root) is VariableSymbol
		{
			IsGlobal: false, Origin: OriginKind.Local or OriginKind.Parameter, Type: ArrayTypeSymbol
		};
	}

	/// <summary>
	/// Selects the existing direct callable-result transport. The finite
	/// conditional form permits two argument-free internal producers, so
	/// alternative calls cannot consume caller-owned argument storage.
	/// </summary>
	private bool IsDirectArrayResult(ExpressionSyntax expression, ArrayTypeSymbol array)
	{
		if (expression is TernaryExpressionSyntax conditional)
		{
			if (context.GetResolvedConditionalArrayResult(conditional)?.Equals(array) == true)
				return true;

			if (!IsDirectCall(conditional.ThenExpression, true) || !IsDirectCall(conditional.ElseExpression, true))
				return false;

			context.FactsWriter.ConditionalArrayResults[conditional] = array;
			return true;
		}

		return IsDirectCall(expression, false);

		bool IsDirectCall(ExpressionSyntax source, bool argumentFree)
		{
			return source is CallExpressionSyntax call && context.Facts.Calls.TryGetValue(call, out var target)
				&& !target.IsExtern && !target.IsExported && !target.IsNativeAbi && target.ReturnType.Equals(array)
				&& (!argumentFree || target.Parameters.Count == 0 && call.WrittenArgumentCount == 0);
		}
	}

	/// <summary>
	/// A partial or empty array still owns its backing and logical state.
	/// A moved root does not, regardless of the old slot flags.
	/// </summary>

	private bool IsDirectArrayOwner(MovePath path, SymbolTable scope)
	{
		return IsDirectArrayStorage(path, scope)
			&& (!_state.TryGetValue(path, out var state) || state is not (OwnershipState.Moved or OwnershipState.Disposed or OwnershipState.Conditional));
	}

	/// <summary>
	/// Retains definite slot facts on the new root and conservatively
	/// requires fresh liveness evidence when the source was nonuniform.
	/// Runtime flags, not this sequential analysis, govern actual cleanup.
	/// </summary>
	private void TransferArrayFacts(MovePath source, MovePath destination, ArrayTypeSymbol type, SymbolTable scope)
	{
		var uniform = IsUniformLiveLocalArray(source, type, scope);
		var descendants = _state.Where(pair => source.IsStrictAncestorOf(pair.Key)).ToArray();
		foreach (var path in _state.Keys.Where(destination.IsPrefixOf).ToArray())
		{
			_state.Remove(path);
		}

		_state[destination] = OwnershipState.Live;
		foreach (var (path, state) in descendants)
		{
			_state[new MovePath(destination.Root, path.Steps.ToArray())] = state;
		}

		if (!uniform)
			_arraysWithPotentiallyUnavailableElements.Add(destination.Root);
	}

	/// <summary>
	/// Preserves the inherited and explicit descendant facts when a
	/// supported struct subtree changes owner. The runtime mask and MIR
	/// flow remain authoritative for path-dependent availability.
	/// </summary>
	private void TransferStructFacts(MovePath source, MovePath destination)
	{
		var sourceState = EffectiveStructState(_state, source);
		var descendants = _state.Where(pair => source.IsStrictAncestorOf(pair.Key)).ToArray();
		foreach (var path in _state.Keys.Where(destination.IsPrefixOf).ToArray())
		{
			_state.Remove(path);
		}

		_state[destination] = sourceState;
		foreach (var (path, state) in descendants)
		{
			var target = new MovePath(destination.Root, destination.Steps.Concat(path.Steps.Skip(source.Depth)).ToArray());
			_state[target] = state;
		}
	}

	private bool IsUniformLiveLocalArray(MovePath path, ArrayTypeSymbol arrayType, SymbolTable scope)
	{
		if (path.Depth != 0
			|| scope.Lookup(path.Root) is not VariableSymbol
			{
				IsGlobal: false, IsMutable: true, IsMoved: false, Origin: OriginKind.Local
			})
			return false;

		if (_state.TryGetValue(path, out var rootState) && rootState is OwnershipState.Moved or OwnershipState.Disposed)
			return false;

		var slotPrefix = $"{path.Root}|";
		foreach (var entry in _dynamicSlotStates)
			if ((entry.Key == path.Root || entry.Key.StartsWith(slotPrefix, StringComparison.Ordinal))
				&& entry.Value is OwnershipState.Moved or OwnershipState.Disposed)
				return false;

		if (MayContainUnavailableElements(path.Root))
			return false;

		foreach (var entry in _state)
			if (path.IsStrictAncestorOf(entry.Key) && entry.Value is OwnershipState.Moved or OwnershipState.Disposed)
				return false;

		if (rootState == OwnershipState.Live)
			return true;

		for (var i = 0; i < arrayType.Size; i++)
		{
			var elementPath = path.Append(ProjectionStep.FixedIndex(i));
			if (!_state.TryGetValue(elementPath, out var elementState) || elementState != OwnershipState.Live)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Resolves the semantic type of a move path by walking the expression form it was built from.
	/// Only the stable forms participate; anything else yields <c>null</c> (untracked).
	/// </summary>
	private TypeSymbol? ResolveType(ExpressionSyntax expr, SymbolTable scope)
	{
		switch (expr)
		{
			case IdentifierExpressionSyntax id:
				if (scope.Lookup(id.Name) is VariableSymbol variable)
					return variable.Type;
				return context.ResolveGlobalReference(id.Name, out _)?.Type;

			case MemberAccessExpressionSyntax m:
				var baseType = ResolveType(m.Expression, scope);
				return baseType switch
				{
					StructTypeSymbol s => s.FindField(m.MemberName)?.Type,
					UnionTypeSymbol u => u.Fields.FirstOrDefault(f => f.Name == m.MemberName)?.Type,
					PointerTypeSymbol p when p.ReferencedType is StructTypeSymbol ps => ps.FindField(m.MemberName)?.Type,
					_ => null
				};

			case IndexExpressionSyntax idx:
				var container = ResolveType(idx.Left, scope);
				return container switch
				{
					ArrayTypeSymbol array => array.ElementType,
					SliceTypeSymbol slice => slice.ElementType,
					_ => null
				};

			case CallExpressionSyntax call when context.Facts.Calls.TryGetValue(call, out var target) && target.ReturnType is ArrayTypeSymbol:
				return target.ReturnType;

			case TernaryExpressionSyntax conditional when ResolveType(conditional.ThenExpression, scope) is ArrayTypeSymbol array
				&& array.Equals(ResolveType(conditional.ElseExpression, scope)):
				return array;

			case BorrowExpressionSyntax b:
				return ResolveType(b.Expression, scope);

			case UnaryExpressionSyntax u when u.Operator == "*":
				return ResolveType(u.Operand, scope) switch
				{
					PointerTypeSymbol pointer => pointer.ReferencedType,
					RawPointerTypeSymbol rawPointer => rawPointer.ElementType,
					_ => null
				};

			default:
				return null;
		}
	}

	private TypeSymbol? ResolvePathType(MovePath path, SymbolTable scope, TypeSymbol? selectedRoot = null)
	{
		// Re-resolve via a synthetic expression walk is unnecessary: the state does not store types,
		// so resolve the root and project through the recorded steps.
		var type = selectedRoot ?? (scope.Lookup(path.Root) is VariableSymbol variable
			? variable.Type
			: context.ResolveGlobalReference(path.Root, out _)?.Type);

		if (type is null)
			return null;

		foreach (var step in path.Steps)
		{
			type = step.Kind == ProjectionStepKind.Field
				? type switch
				{
					StructTypeSymbol s => s.FindField(step.Name!)?.Type,
					UnionTypeSymbol u => u.Fields.FirstOrDefault(f => f.Name == step.Name)?.Type,
					_ => null
				}
				: type switch
				{
					ArrayTypeSymbol array => array.ElementType,
					SliceTypeSymbol slice => slice.ElementType,
					_ => null
				};

			if (type is null)
				return null;
		}

		return type;
	}

	/// <summary>
	/// Canonicalizes a checked lifted field and an explicit this.Field
	/// to the same receiver-rooted path. Only the actual selected field
	/// of the registered destructor receiver can establish this root.
	/// This path is used for consuming-source legality, not local
	/// liveness flags or a receiver replacement permission.
	/// </summary>
	private MovePath? ResolveDestructorReceiverSource(ExpressionSyntax expression)
	{
		if (_destructorReceiver is not { } receiver)
			return null;

		if (context.Facts.ReceiverFields.TryGetValue(expression, out var selected)
			&& selected.Owner.Equals(receiver.Identity) && selected.Ordinal >= 0 && selected.Ordinal < receiver.Fields.Count
			&& receiver.Fields[selected.Ordinal].Type.Identity.Equals(selected.Type)
			&& expression is IdentifierExpressionSyntax or MemberAccessExpressionSyntax { Expression: IdentifierExpressionSyntax { Name: "this" } })
			return new MovePath("this").Append(ProjectionStep.Field(receiver.Fields[selected.Ordinal].Name));

		return expression switch
		{
			MemberAccessExpressionSyntax member => ResolveDestructorReceiverSource(member.Expression)?.Append(ProjectionStep.Field(member.MemberName)),
			IndexExpressionSyntax index when MovePathBuilder.TryGetConstantIndex(index.Index, out var ordinal)
				=> ResolveDestructorReceiverSource(index.Left)?.Append(ProjectionStep.FixedIndex(ordinal)),
			_ => null
		};
	}

	/// <summary>
	/// Applies the existing destructor-ancestor rule to a consuming
	/// receiver projection. Borrow expressions and scalar observations
	/// do not consume a child. Replacement of the receiver's children
	/// requires a separate selected transaction and is not inferred here.
	/// </summary>
	private bool RejectDestructorReceiverMove(ExpressionSyntax expression, SymbolTable scope)
	{
		if (_destructorReceiver is not { } receiver
			|| ResolveDestructorReceiverSource(expression) is not { } path
			|| ResolvePathType(path, scope, receiver) is not { } type
			|| !OwnershipTypeFacts.NeedsDestruction(type, context))
			return false;

		Report(expression, $"Cannot move '{path}' out of an aggregate with a user-defined destructor.",
			DiagnosticIds.PartialMoveFromDestructorAggregate);
		return true;
	}

	/// <summary>
	/// True when a strict ancestor of the underlying owner has a user-defined
	/// destructor. Borrowed projections must retain the enclosing ownership
	/// boundary even when the written expression starts at a child reference.
	/// Whole-owner transfer does not cross that owner's own boundary.
	/// </summary>
	private bool HasDestructorAncestor(ExpressionSyntax expr, SymbolTable scope)
	{
		if (ResolveMovePath(expr) is { } path)
		{
			var ancestor = new MovePath(path.Root);
			foreach (var step in path.Steps)
			{
				if (ResolvePathType(ancestor, scope) is { } type && OwnershipTypeFacts.HasUserDestructor(type, context))
					return true;

				ancestor = ancestor.Append(step);
			}
		}

		switch (expr)
		{
			case MemberAccessExpressionSyntax m:
				var baseType = ResolveType(m.Expression, scope);
				if (baseType is StructTypeSymbol s && OwnershipTypeFacts.HasUserDestructor(s, context))
					return true;
				return HasDestructorAncestor(m.Expression, scope);

			case IndexExpressionSyntax idx:
				return HasDestructorAncestor(idx.Left, scope);

			default:
				return false;
		}
	}

	private void ReportOverlap(BinaryExpressionSyntax bin, MovePathRelation relation)
	{
		if (relation == MovePathRelation.Identical)
		{
			Report(bin, "A resource value cannot be moved into itself.", DiagnosticIds.SelfMoveAssignment);
		}
		else if (relation == MovePathRelation.AncestorDescendantOverlap)
		{
			Report(bin, "A resource value cannot be moved into an overlapping part of itself.",
				DiagnosticIds.OverlappingMoveAssignment);
		}
	}

	private void Report(SyntaxNode node, string message, string diagnosticId)
	{
		var unit = context.CurrentUnit;
		if (unit is null)
			return;

		context.Diagnostics.Report(context.FileContexts[unit], node.Span, message, diagnosticId);
	}
}
