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

	/// <summary>
	/// Evaluates expression facts used while tracking ownership state.
	/// </summary>
	private readonly SafetyExpressionFacts _facts = new(context);

	/// <summary>
	/// Callables that still need return transfer plans completed after ordinary analysis.
	/// </summary>
	private readonly HashSet<FunctionDeclarationSyntax> _heapReturnCandidates = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Current path-indexed ownership facts for the analyzed function.
	/// </summary>
	private readonly Dictionary<MovePath, OwnershipState> _state = new();

	/// <summary>
	/// Canonical ownership domain synchronized from the path-indexed state.
	/// </summary>
	private OwnershipDomainState _ownershipDomain = OwnershipDomainState.Empty;

	/// <summary>
	/// Nesting depth of repeated binding sites currently being analyzed.
	/// </summary>
	private int _repeatedDepth;

	/// <summary>
	/// Registered destructor receiver type while analyzing a destructor body.
	/// </summary>
	private StructTypeSymbol? _destructorReceiver;

	// Maps a live 'ref'/'refvar' local name to the move path of the storage it references, so
	// assignments through a borrowed reference update the underlying owner's ownership state exactly
	// as a direct assignment would (§17).
	private readonly Dictionary<string, MovePath> _referenceProvenance = new();

	/// <summary>
	/// Source spans of declarations keyed by local name for graph-fact exclusion.
	/// </summary>
	private readonly Dictionary<string, TextSpan> _declarationSpans = new(StringComparer.Ordinal);

	/// <summary>
	/// Names of parameters that are references and therefore not rebindable locals.
	/// </summary>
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

	/// <summary>
	/// A dominating true-edge proof for one bound IsLive query and its exact array slot.
	/// </summary>
	private sealed record IsLiveProof(CallExpressionSyntax Call, string ArrayName, string IndexKey, string IndexRoot,
		string IntrinsicIdentity);

	/// <summary>
	/// Builds the canonical key for one indexed array slot.
	/// </summary>
	private static string DynamicSlotKey(string arrayName, string indexKey)
	{
		return $"{arrayName}|{indexKey}";
	}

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
			context,
			func,
			"Ownership analysis",
			resolvedFacts);
		_destructorReceiver = null;

		if (destructor?.Parameters.FirstOrDefault()?.Type is PointerTypeSymbol { ReferencedType: StructTypeSymbol receiver })
		{
			_destructorReceiver = receiver;
		}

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

		foreach (var parameter in func.Parameters)
		{
			var type = context.ResolveType(parameter.Type);
			if (type is null)
				continue;

			_parameterReferenceNames.Add(parameter.Name);
			_declarationSpans[parameter.Name] = parameter.Span;
			scope.Declare(new VariableSymbol(parameter.Name, type, false) { IsInitialized = true, Origin = OriginKind.Parameter });

			if (OwnershipTypeFacts.NeedsDestruction(type, context))
			{
				_state[new MovePath(parameter.Name)] = OwnershipState.Live;

				if (type is ArrayTypeSymbol)
				{
					_arraysWithPotentiallyUnavailableElements.Add(parameter.Name);
				}
			}
		}

		AnalyzeBlock(func.Body, scope);
		var callable = context.DeclaredFunctionSymbols.GetValueOrDefault(func) ?? context.FindDeclaredExtensionSymbol(func);
		if (destructor is null && callable is not null && BindingContext.CanInferHeapReturn(callable))
		{
			_heapReturnCandidates.Add(func);
		}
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

	/// <summary>
	/// Analyzes a block's statements in order after initializing any synthetic deferred invocation slots.
	/// </summary>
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
					if (scope.Lookup(name) is not VariableSymbol symbol)
						continue;

					if (!OwnershipTypeFacts.NeedsDestruction(symbol.Type, context))
						continue;

					MarkMoved(new MovePath(name), scope);
				}

				return;
			}

			// These synthetic declarations receive the popped invocation
			// payload, rather than declaring uninitialized source storage.
			start = site.Captures.Count;
			var captureSlots = block.Statements
				.Take(start)
				.OfType<VariableDeclarationSyntax>();

			foreach (var slot in captureSlots)
			{
				if (!context.VariableSymbols.TryGetValue(slot, out var symbol))
					continue;

				scope.Declare(symbol);

				if (OwnershipTypeFacts.NeedsDestruction(symbol.Type, context))
				{
					var root = new MovePath(slot.Name);
					var prefixedPaths = _state.Keys
						.Where(root.IsPrefixOf)
						.ToArray();

					foreach (var path in prefixedPaths)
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

		var remainingStatements = block.Statements.Skip(start);

		foreach (var statement in remainingStatements)
		{
			AnalyzeStatement(statement, scope);
		}
	}

	/// <summary>
	/// Dispatches one statement form to its ownership analysis handler.
	/// </summary>
	private void AnalyzeStatement(SyntaxNode statement, SymbolTable scope)
	{
		switch (statement)
		{
			case VariableDeclarationSyntax declaration:
				AnalyzeDeclaration(declaration, scope);
				break;

			case IfStatementSyntax ifStatement:
				AnalyzeIfStatement(ifStatement, scope);
				break;

			case WhileStatementSyntax whileStatement:
				AnalyzeWhileStatement(whileStatement, scope);
				break;

			case ForStatementSyntax forStatement:
				AnalyzeForStatement(forStatement, scope);
				break;

			case ForEachStatementSyntax forEachStatement:
				AnalyzeForEachStatement(forEachStatement, scope);
				break;

			case ExpressionStatementSyntax expressionStatement:
				AnalyzeExpression(expressionStatement.Expression, scope);
				break;

			case ReturnStatementSyntax returnStatement:
				AnalyzeReturnStatement(returnStatement, scope);
				break;

			case BlockStatementSyntax block:
				AnalyzeBlock(block, new SymbolTable(scope));
				break;

			case LabeledBlockStatementSyntax labeledBlock:
				AnalyzeBlock(labeledBlock.Body, new SymbolTable(scope));
				break;

			case SwitchStatementSyntax switchStatement:
				AnalyzeSwitchStatement(switchStatement, scope);
				break;
		}
	}

	/// <summary>
	/// Analyzes a conditional statement, joining the branch struct states and adding false-edge proofs after an always-exiting then branch.
	/// </summary>
	private void AnalyzeIfStatement(IfStatementSyntax ifStatement, SymbolTable scope)
	{
		AnalyzeExpression(ifStatement.Condition, scope);
		var entry = CaptureStructStates(scope);
		var proof = AddTrueEdgeProof(ifStatement.Condition);
		AnalyzeStatement(ifStatement.ThenStatement, scope);
		RemoveProof(proof);

		var thenState = CaptureStructStates(scope, entry);
		RestoreStructStates(entry);

		if (ifStatement.ElseClause is not null)
		{
			AnalyzeStatement(ifStatement.ElseClause.Body, scope);
		}

		JoinStructStates(thenState, CaptureStructStates(scope, entry));

		if (ifStatement.ElseClause is null && AlwaysExits(ifStatement.ThenStatement))
		{
			AddFalseEdgeProofs(ifStatement.Condition);
		}
	}

	/// <summary>
	/// Analyzes a while loop through the repeated-binding scope over its condition and body.
	/// </summary>
	private void AnalyzeWhileStatement(WhileStatementSyntax whileStatement, SymbolTable scope)
	{
		InvalidateAllProofs();
		AnalyzeRepeated(scope, AnalyzeIteration);

		// <summary>
		// Evaluates one while iteration: condition, true-edge proof, body, and proof removal.
		// </summary>
		void AnalyzeIteration()
		{
			AnalyzeExpression(whileStatement.Condition, scope);
			var proof = AddTrueEdgeProof(whileStatement.Condition);
			AnalyzeStatement(whileStatement.Body, scope);
			RemoveProof(proof);
		}
	}

	/// <summary>
	/// Analyzes a for loop by initializing its declaration once and repeating its condition, body, and increment.
	/// </summary>
	private void AnalyzeForStatement(ForStatementSyntax forStatement, SymbolTable scope)
	{
		InvalidateAllProofs();
		AnalyzeDeclaration(forStatement.Initializer, scope);
		AnalyzeRepeated(scope, AnalyzeIteration);

		// <summary>
		// Evaluates one for iteration: condition, true-edge proof, body, increment, and proof removal.
		// </summary>
		void AnalyzeIteration()
		{
			AnalyzeExpression(forStatement.Condition, scope);
			var proof = AddTrueEdgeProof(forStatement.Condition);
			AnalyzeStatement(forStatement.Body, scope);
			AnalyzeExpression(forStatement.Increment, scope);
			RemoveProof(proof);
		}
	}

	/// <summary>
	/// Analyzes a foreach loop by invalidating proofs, analyzing its collection, and repeating its body.
	/// </summary>
	private void AnalyzeForEachStatement(ForEachStatementSyntax forEachStatement, SymbolTable scope)
	{
		InvalidateAllProofs();
		AnalyzeExpression(forEachStatement.Collection, scope);
		AnalyzeRepeated(scope, () => AnalyzeStatement(forEachStatement.Body, scope));
	}

	/// <summary>
	/// Analyzes a return expression for whole-array, projection, and dynamic-slot ownership transfers.
	/// </summary>
	private void AnalyzeReturnStatement(ReturnStatementSyntax returnStatement, SymbolTable scope)
	{
		var returnExpression = returnStatement.Expression;
		if (returnExpression is null)
			return;

		AnalyzeExpression(returnExpression, scope);

		if (ResolveType(returnExpression, scope) is ArrayTypeSymbol returnedArray)
		{
			if (OwnershipTypeFacts.NeedsDestruction(returnedArray, context))
			{
				AnalyzeReturnedArray(returnExpression, returnedArray, scope);

				return;
			}
		}

		var returnedPath = ResolveMovePath(returnExpression);
		if (returnedPath is not null && OwnsDestructibleValue(returnedPath, scope))
		{
			if (HasDestructorAncestor(returnExpression, scope))
			{
				ReportDestructorAggregateMove(returnExpression, returnedPath);
			}
			else
			{
				RecordWholeOwnerMove(returnExpression, returnedPath, scope);
				RecordOwnedProjectionMove(returnExpression, returnedPath, scope);
			}
		}

		if (returnExpression is not IndexExpressionSyntax returnedIndex)
		{
			return;
		}

		var returnedType = ResolveType(returnedIndex, scope);
		if (returnedType is null)
		{
			return;
		}

		if (!OwnershipTypeFacts.NeedsDestruction(returnedType, context))
		{
			return;
		}

		MarkDynamicSlotMoved(returnedIndex, scope);
	}

	/// <summary>
	/// Handles a destructible returned array by accepting a direct result or recording a move from a direct local owner.
	/// </summary>
	private void AnalyzeReturnedArray(ExpressionSyntax expression, ArrayTypeSymbol returnedArray, SymbolTable scope)
	{
		if (IsDirectArrayResult(expression, returnedArray))
		{
			return;
		}

		var owner = ResolveDirectArrayOwnerPath(expression, scope);
		if (owner is null)
		{
			var message = "Owning array return requires a direct available owner or direct callable result.";
			Report(expression, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

			return;
		}

		RecordWholeOwnerMove(expression, owner, scope);
		MarkMoved(owner, scope);
	}

	/// <summary>
	/// Analyzes a switch statement by walking each case body in its own scope with the bound case variable.
	/// </summary>
	private void AnalyzeSwitchStatement(SwitchStatementSyntax switchStatement, SymbolTable scope)
	{
		AnalyzeExpression(switchStatement.Expression, scope);

		foreach (var arm in switchStatement.Cases)
		{
			var caseScope = new SymbolTable(scope);
			DeclareSwitchCaseVariable(arm, caseScope);

			foreach (var statement in arm.Body)
			{
				AnalyzeStatement(statement, caseScope);
			}
		}
	}

	/// <summary>
	/// Declares the bound switch-case variable in the case scope when the case pattern and binding are available.
	/// </summary>
	private void DeclareSwitchCaseVariable(SwitchCaseSyntax arm, SymbolTable caseScope)
	{
		if (arm.VariableName is not { } name)
		{
			return;
		}

		if (!context.Facts.SwitchCases.TryGetValue(arm, out var selected))
		{
			return;
		}

		if (selected.Binding is not { } bindingType)
		{
			return;
		}

		caseScope.Declare(new VariableSymbol(name, bindingType, isMutable: false) { IsInitialized = true });
	}

	/// <summary>
	/// Selects the finite field-state transport already shared by HIR,
	/// MIR and the LLVM adapter. Other owner families retain their
	/// existing binding contracts.
	/// </summary>
	private bool HasTrackedStructState(MovePath path, SymbolTable scope)
	{
		if (!path.Steps.All(step => step.Kind == ProjectionStepKind.Field))
		{
			return false;
		}

		if (scope.Lookup(path.Root) is not VariableSymbol { IsGlobal: false, Type: StructTypeSymbol structure })
		{
			return false;
		}

		return OwnershipStructStatePlan.GetFieldStateCount(structure, context) > 0;
	}

	/// <summary>
	/// Captures every existing in-scope ownership root and its explicit
	/// descendant facts. Branch-local declarations do not enter the
	/// enclosing join, while whole owners and arrays retain both branch
	/// alternatives instead of leaking a one-sided move past the join.
	/// </summary>
	private Dictionary<MovePath, OwnershipState> CaptureStructStates(SymbolTable scope, Dictionary<MovePath, OwnershipState>? entry = null)
	{
		HashSet<string> roots;

		if (entry is null)
		{
			roots = _state.Keys
				.Where(path => path.Depth == 0 && scope.Lookup(path.Root) is VariableSymbol)
				.Select(path => path.Root)
				.ToHashSet(StringComparer.Ordinal);
		}
		else
		{
			roots = entry.Keys
				.Select(path => path.Root)
				.ToHashSet(StringComparer.Ordinal);
		}

		return _state
			.Where(pair => roots.Contains(pair.Key.Root))
			.ToDictionary(pair => pair.Key, pair => pair.Value);
	}

	/// <summary>
	/// Restores the selected roots before analyzing a mutually exclusive
	/// edge, without replacing state of unrelated owner families.
	/// </summary>
	private void RestoreStructStates(Dictionary<MovePath, OwnershipState> snapshot)
	{
		var roots = snapshot.Keys
			.Where(path => path.Depth == 0)
			.Select(path => path.Root)
			.ToHashSet(StringComparer.Ordinal);
		var removedPaths = _state.Keys
			.Where(path => roots.Contains(path.Root))
			.ToArray();

		foreach (var path in removedPaths)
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

		var nearest = states.Keys
			.Where(candidate => candidate.IsStrictAncestorOf(path))
			.OrderByDescending(candidate => candidate.Depth)
			.FirstOrDefault();
		if (nearest is null)
			return OwnershipState.Uninitialized;

		return states[nearest];
	}

	/// <summary>
	/// Retains distinct field alternatives at a control-flow join. A
	/// disagreement cannot justify either unconditional destruction or
	/// omission of a potentially live old owner.
	/// </summary>
	private void JoinStructStates(Dictionary<MovePath, OwnershipState> first, Dictionary<MovePath, OwnershipState> second)
	{
		var joined = new Dictionary<MovePath, OwnershipState>();
		var joinedPaths = first.Keys.Union(second.Keys);

		foreach (var path in joinedPaths)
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

	/// <summary>
	/// Checks whether a statement always exits its enclosing control flow on every path.
	/// </summary>
	private static bool AlwaysExits(SyntaxNode statement)
	{
		return statement switch
		{
			ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
			BlockStatementSyntax block => block.Statements.Any(AlwaysExits),
			IfStatementSyntax branch when branch.ElseClause is not null
				=> AlwaysExits(branch.ThenStatement)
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

	/// <summary>
	/// Records a true-edge IsLive proof and marks its exact dynamic slot live.
	/// </summary>
	private IsLiveProof? AddTrueEdgeProof(ExpressionSyntax condition)
	{
		if (condition is not CallExpressionSyntax call)
		{
			return null;
		}

		if (!context.Facts.IsLiveQueries.TryGetValue(call, out var query))
		{
			return null;
		}

		var indexPath = MovePathBuilder.TryBuild(query.Index);
		var indexKey = MovePathBuilder.GetStableIndexKey(query.Index);
		if (indexKey is null)
		{
			return null;
		}

		var currentSlot = new IndexedSlotIdentity(
			new MovePath(query.ArrayName).Canonical,
			indexPath?.Canonical ?? new MovePath(query.ArrayName).Canonical,
			indexKey,
			query.DependencyVersion,
			query.SlotIdentity.Extent);
		if (!IndexedAccessProofRules.TryAcceptTrueEdge(query, currentSlot, out var accepted))
		{
			return null;
		}

		if (accepted is null)
		{
			return null;
		}

		var proof = new IsLiveProof(
			call,
			query.ArrayName,
			indexKey,
			indexPath?.Root ?? string.Empty,
			accepted.IntrinsicIdentity);
		_liveProofs[call] = proof;
		// The true edge is positive evidence that the selected slot currently owns a value,
		// even if a previous guarded transfer left it unavailable. A later reinitialization
		// can therefore be observed by querying again.
		_dynamicSlotStates[DynamicSlotKey(query.ArrayName, indexKey)] = OwnershipState.Live;
		SyncOwnershipDomainFromState();

		return proof;
	}

	/// <summary>
	/// Removes the proof introduced by one exact query node without cancelling equal-looking outer proofs.
	/// </summary>
	private void RemoveProof(IsLiveProof? proof)
	{
		if (proof is null)
			return;

		// Remove only the proof introduced by this exact query node. Equal-looking nested
		// queries must not silently cancel an outer proof.
		_liveProofs.Remove(proof.Call);
	}

	/// <summary>
	/// Returns the stable index key for an index expression, or an empty key when it is not stable.
	/// </summary>
	private static string CanonicalIndex(ExpressionSyntax index)
	{
		return MovePathBuilder.GetStableIndexKey(index) ?? string.Empty;
	}

	/// <summary>
	/// Checks whether a dominating proof exists for the slot and its cached dynamic state has not moved.
	/// </summary>
	private bool HasLiveProof(string arrayName, string indexKey)
	{
		if (indexKey.Length == 0)
			return false;

		var hasMatchingProof = _liveProofs.Values.Any(
			proof => proof.ArrayName == arrayName && proof.IndexKey == indexKey);
		if (!hasMatchingProof)
			return false;

		if (!_dynamicSlotStates.TryGetValue(DynamicSlotKey(arrayName, indexKey), out var state))
			return true;

		return state != OwnershipState.Moved;
	}

	/// <summary>
	/// Removes all cached true-edge proofs for one exact array slot.
	/// </summary>
	private void InvalidateProofsForSlot(string arrayName, string indexKey)
	{
		var matchingPairs = _liveProofs
			.Where(proof => proof.Value.ArrayName == arrayName && proof.Value.IndexKey == indexKey)
			.ToList();

		foreach (var pair in matchingPairs)
		{
			_liveProofs.Remove(pair.Key);
		}
	}

	/// <summary>
	/// Removes all cached true-edge proofs for an array after a dynamic element transfer.
	/// </summary>
	private void InvalidateProofsForArray(string arrayName)
	{
		// Runtime indices are values, not identities: two different index expressions can select
		// the same slot. After a transfer from any dynamic element, every proof for that array
		// must be re-established from fresh runtime evidence.
		var matchingPairs = _liveProofs
			.Where(proof => proof.Value.ArrayName == arrayName)
			.ToList();

		foreach (var pair in matchingPairs)
		{
			_liveProofs.Remove(pair.Key);
		}
	}

	/// <summary>
	/// Invalidates proofs affected by a write target, resolving pointer and dynamic-index writes to their roots.
	/// </summary>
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

	/// <summary>
	/// Detects the parser-desugared form of a compound assignment to an owned value.
	/// </summary>
	private static bool IsDesugaredCompoundAssignment(BinaryExpressionSyntax assignment)
	{
		if (assignment.Right is not BinaryExpressionSyntax operation)
		{
			return false;
		}

		return ReferenceEquals(operation.Left, assignment.Left);
	}

	/// <summary>
	/// Invalidates proofs and dynamic slot facts that depend on a written root or reference target.
	/// </summary>
	private void InvalidateProofsFor(string name)
	{
		// A write through a reference alias invalidates the underlying place, not the alias
		// spelling used by an earlier IsLive proof.
		if (_referenceProvenance.TryGetValue(name, out var target))
		{
			name = target.Root;
		}

		var matchingProofs = _liveProofs
			.Where(proof => proof.Value.ArrayName == name || proof.Value.IndexRoot == name)
			.ToList();

		foreach (var pair in matchingProofs)
		{
			_liveProofs.Remove(pair.Key);
		}

		var slotPrefix = $"{name}|";
		var matchingSlotKeys = _dynamicSlotStates.Keys
			.Where(key => key == name || key.StartsWith(slotPrefix, StringComparison.Ordinal))
			.ToList();

		foreach (var key in matchingSlotKeys)
		{
			_dynamicSlotStates.Remove(key);
		}
	}

	/// <summary>
	/// Clears every cached proof and dynamic slot state conservatively.
	/// </summary>
	private void InvalidateAllProofs()
	{
		_liveProofs.Clear();
		_dynamicSlotStates.Clear();
	}

	/// <summary>
	/// Resolves an index expression over a tracked owning array into its path, array type, and stable index key.
	/// </summary>
	private bool TryGetIndexedArray(
		IndexExpressionSyntax indexExpression,
		SymbolTable scope,
		out MovePath? arrayPath,
		out ArrayTypeSymbol? array,
		out string indexKey)
	{
		arrayPath = null;
		array = null;
		indexKey = string.Empty;

		var path = MovePathBuilder.TryBuild(indexExpression.Left);
		if (path is null)
		{
			return false;
		}

		if (ResolveType(indexExpression.Left, scope) is not ArrayTypeSymbol candidate)
		{
			return false;
		}

		if (!OwnershipTypeFacts.NeedsDestruction(candidate.ElementType, context))
		{
			return false;
		}

		arrayPath = path;
		array = candidate;
		indexKey = CanonicalIndex(indexExpression.Index);

		return true;
	}

	/// <summary>
	/// Resolves a non-constant index into a tracked owning array as its array name and stable index key.
	/// </summary>
	private bool TryGetDynamicIndexedElement(
		IndexExpressionSyntax indexExpression,
		SymbolTable scope,
		out string arrayName,
		out string indexKey)
	{
		arrayName = string.Empty;
		indexKey = string.Empty;

		if (MovePathBuilder.TryGetConstantIndex(indexExpression.Index, out _))
			return false;

		if (!TryGetIndexedArray(indexExpression, scope, out var arrayPath, out _, out indexKey))
		{
			return false;
		}

		if (arrayPath is null)
		{
			return false;
		}

		arrayName = arrayPath.ToString();

		return true;
	}

	/// <summary>
	/// Checks whether the array has ever been observed with a potentially unavailable element.
	/// </summary>
	private bool MayContainUnavailableElements(string arrayName)
	{
		return _arraysWithPotentiallyUnavailableElements.Contains(arrayName);
	}

	/// <summary>
	/// Reports a constant-index access whose slot may have moved when no fresh IsLive proof covers it.
	/// </summary>
	private void RequireConstantIndexUnaffectedByDynamicMove(ExpressionSyntax target, SymbolTable scope)
	{
		if (target is not IndexExpressionSyntax indexExpression)
		{
			return;
		}

		if (!MovePathBuilder.TryGetConstantIndex(indexExpression.Index, out _))
		{
			return;
		}

		if (!TryGetIndexedArray(indexExpression, scope, out var arrayPath, out _, out var indexKey))
		{
			return;
		}

		if (arrayPath is null)
		{
			return;
		}

		var arrayName = arrayPath.ToString();
		if (!MayContainUnavailableElements(arrayName))
		{
			return;
		}

		if (!HasDynamicMovedSlots(arrayName))
		{
			return;
		}

		if (HasLiveProof(arrayName, indexKey))
		{
			return;
		}

		ReportUnprovenElementAccess(indexExpression, arrayName, indexKey);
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

		return _dynamicSlotStates.Any(
			slotState => slotState.Key.StartsWith(prefix, StringComparison.Ordinal)
				&& slotState.Value == OwnershipState.Moved);
	}

	/// <summary>
	/// Validates that an indexed read of a tracked owning array has a live slot or a dominating proof.
	/// </summary>
	private void RequireIndexedElementLive(IndexExpressionSyntax indexExpression, SymbolTable scope)
	{
		if (!TryGetIndexedArray(indexExpression, scope, out var arrayPath, out var array, out var indexKey))
		{
			return;
		}

		if (arrayPath is null || array is null)
		{
			return;
		}

		var arrayName = arrayPath.ToString();

		if (_state.TryGetValue(arrayPath, out var rootState) && rootState == OwnershipState.Conditional)
		{
			Report(indexExpression, $"Use of potentially moved array '{arrayName}'", DiagnosticIds.UseOfMovedVariable);

			return;
		}

		if (MayContainUnavailableElements(arrayName))
		{
			// Once a runtime-selected element has been moved, every later access is potentially
			// overlapping and must present fresh evidence for the exact index used by the access.
			if (!HasLiveProof(arrayName, indexKey))
			{
				ReportUnprovenElementAccess(indexExpression, arrayName, indexKey);
			}

			return;
		}

		// Constant indices and reads from statically uniform local arrays do not need a runtime
		// proof. Only nonuniform arrays still require an IsLive true branch.
		if (MovePathBuilder.TryGetConstantIndex(indexExpression.Index, out _))
		{
			return;
		}

		if (IsUniformLiveLocalArray(arrayPath, array, scope))
		{
			return;
		}

		if (HasLiveProof(arrayName, indexKey))
		{
			return;
		}

		ReportUnprovenElementAccess(indexExpression, arrayName, indexKey);
	}

	/// <summary>
	/// Records an ownership-consuming read of one runtime-selected element. Runtime index
	/// expressions are values, not identities: two different index variables can select the same
	/// slot. Every proof for that array is therefore invalidated after consumption, and every
	/// cached slot state for the array is marked Moved until fresh evidence is established.
	/// The emitter is told to clear the exact element's runtime live flag after loading the payload.
	/// </summary>
	private bool MarkDynamicSlotMoved(IndexExpressionSyntax indexExpression, SymbolTable scope)
	{
		if (!TryGetDynamicIndexedElement(indexExpression, scope, out var arrayName, out var indexKey))
		{
			return false;
		}

		if (ResolveType(indexExpression.Left, scope) is not ArrayTypeSymbol array)
		{
			return false;
		}

		var slotPrefix = $"{arrayName}|";
		var movedSlotKeys = _dynamicSlotStates.Keys
			.Where(key => key.StartsWith(slotPrefix, StringComparison.Ordinal))
			.ToList();

		foreach (var key in movedSlotKeys)
		{
			_dynamicSlotStates[key] = OwnershipState.Moved;
		}

		InvalidateProofsForArray(arrayName);
		_arraysWithPotentiallyUnavailableElements.Add(arrayName);
		var arrayPlace = new MovePath(arrayName).Canonical;
		var slotIdentity = new IndexedSlotIdentity(arrayPlace, arrayPlace, indexKey, 0, array.Size);
		context.FactsWriter.DynamicMoves[indexExpression] = new DynamicOwnershipMove(
			arrayName,
			indexExpression.Index,
			array.Size,
			indexExpression.Span)
		{
			IntrinsicIdentity = IsLiveIntrinsicContract.Identity,
			IndexKey = indexKey,
			DependencyVersion = 0,
			SlotIdentity = slotIdentity
		};
		SyncOwnershipDomainFromState();

		return true;
	}

	/// <summary>
	/// Checks whether an expression reads an indexed element of the named array root.
	/// </summary>
	private static bool ContainsDynamicReadFromArray(ExpressionSyntax expression, string arrayRoot)
	{
		if (expression is IndexExpressionSyntax { Left: IdentifierExpressionSyntax sourceIdentifier })
		{
			if (sourceIdentifier.Name == arrayRoot)
			{
				return true;
			}
		}

		var childExpressions = expression
			.GetChildren()
			.OfType<ExpressionSyntax>();

		foreach (var child in childExpressions)
		{
			if (ContainsDynamicReadFromArray(child, arrayRoot))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Marks the selected dynamic slot live after a write and clears its stale proof.
	/// </summary>
	private void MarkDynamicSlotLive(IndexExpressionSyntax indexExpression, SymbolTable scope)
	{
		if (!TryGetDynamicIndexedElement(indexExpression, scope, out var arrayName, out var indexKey))
			return;

		_dynamicSlotStates[DynamicSlotKey(arrayName, indexKey)] = OwnershipState.Live;
		InvalidateProofsForSlot(arrayName, indexKey);
		// A write restores only the selected element. It does not prove that all
		// previously moved elements are live again.
		context.FactsWriter.DynamicMoves.Remove(indexExpression);
		SyncOwnershipDomainFromState();
	}

	/// <summary>
	/// Analyzes one variable declaration, recording reference provenance and transferring ownership from the initializer.
	/// </summary>
	private void AnalyzeDeclaration(VariableDeclarationSyntax declaration, SymbolTable scope)
	{
		if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
			return;

		scope.Declare(symbol);
		_declarationSpans[symbol.Name] = declaration.Span;

		// A 'ref'/'refvar' local borrows storage; record its provenance so later writes through the
		// reference resolve back to the owner's move path. The initializer may be a borrow
		// ('refvar owner') or another reference local.
		var declaresReference = declaration.Type is "ref" or "refvar";
		if (!declaresReference && declaration.Type is { } typeName)
		{
			declaresReference = typeName.StartsWith("refvar ", StringComparison.Ordinal)
				|| typeName.StartsWith("ref ", StringComparison.Ordinal);
		}

		if (declaresReference && declaration.Initializer is not null)
		{
			var borrowTarget = ResolveMovePath(declaration.Initializer);
			if (borrowTarget is not null)
			{
				_referenceProvenance[symbol.Name] = borrowTarget;
			}
		}

		var destroys = OwnershipTypeFacts.NeedsDestruction(symbol.Type, context);
		var root = new MovePath(symbol.Name);
		var graphMoved = GraphFacts is not null && GraphFacts.IsMovedAt(declaration.Span);
		var initializer = declaration.Initializer;
		if (initializer is null)
		{
			if (destroys)
			{
				_state[root] = graphMoved ? OwnershipState.Moved : OwnershipState.Uninitialized;
			}

			return;
		}

		AnalyzeExpression(initializer, scope);

		if (!destroys)
			return;

		// Extracting an owned value through an untracked raw-pointer dereference cannot be
		// tracked, so it is rejected deterministically instead of guessing a tracked root (§16.2).
		if (initializer is UnaryExpressionSyntax { Operator: "*" })
		{
			var message = "Cannot move a resource out of an untracked raw-pointer dereference.";
			Report(declaration, message, DiagnosticIds.UnknownAliasedMoveAssignment);

			return;
		}

		if (RejectDestructorReceiverMove(initializer, scope))
			return;

		// Direct local arrays carry their actual slot state to the new owner.
		// Indirect storage still requires a separate verified transport.
		var wholeArraySource = ResolveDestructibleArrayType(ResolveType(initializer, scope));
		if (wholeArraySource is not null)
		{
			AnalyzeWholeArrayDeclaration(declaration, initializer, root, wholeArraySource, scope);

			return;
		}

		// Initializing an owned local from a runtime-selected array element transfers ownership
		// out of that element even though no static MovePath exists.
		var sourcePath = ResolveMovePath(initializer);
		MarkDynamicSourceInitializerIfNeeded(initializer, sourcePath, scope);

		// Initializing an owned local from an owned source path transfers ownership (a move).
		var transferredStructState = false;

		if (sourcePath is not null && OwnsDestructibleValue(sourcePath, scope))
		{
			if (HasDestructorAncestor(initializer, scope))
			{
				ReportDestructorAggregateMove(declaration, sourcePath);
			}
			else
			{
				if (CanTransferStructState(symbol.Type, sourcePath, initializer))
				{
					TransferStructFacts(sourcePath, root);
					transferredStructState = true;
				}

				MarkMoved(sourcePath, scope);
				InvalidateProofsFor(sourcePath.Root);
				RecordWholeOwnerMove(initializer, sourcePath, scope);
				RecordOwnedProjectionMove(initializer, sourcePath, scope);
				context.FactsWriter.DeclarationMoves[declaration] = sourcePath;
			}
		}

		if (!transferredStructState)
		{
			_state[root] = OwnershipState.Live;
		}
	}

	/// <summary>
	/// Handles a destructible whole-array initializer by transferring or rejecting ownership of the source array.
	/// </summary>
	private void AnalyzeWholeArrayDeclaration(
		VariableDeclarationSyntax declaration,
		ExpressionSyntax initializer,
		MovePath root,
		ArrayTypeSymbol wholeArraySource,
		SymbolTable scope)
	{
		if (IsDirectArrayResult(initializer, wholeArraySource))
		{
			_state[root] = OwnershipState.Live;
			_arraysWithPotentiallyUnavailableElements.Add(root.Root);

			return;
		}

		var wholeArrayPath = ResolveDirectArrayOwnerPath(initializer, scope);
		if (wholeArrayPath is null)
		{
			var message = "Whole-array ownership transfer requires an available directly owned local array.";
			Report(initializer, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

			return;
		}

		TransferArrayFacts(wholeArrayPath, root, wholeArraySource, scope);
		context.FactsWriter.DeclarationMoves[declaration] = wholeArrayPath;
		RecordWholeOwnerMove(initializer, wholeArrayPath, scope);
		MarkMoved(wholeArrayPath, scope);
		InvalidateProofsFor(wholeArrayPath.Root);
	}

	/// <summary>
	/// Records a dynamic element move when an owned local initializes from a runtime-indexed owning array element.
	/// </summary>
	private void MarkDynamicSourceInitializerIfNeeded(ExpressionSyntax initializer, MovePath? sourcePath, SymbolTable scope)
	{
		if (sourcePath is not null)
		{
			return;
		}

		if (initializer is not IndexExpressionSyntax sourceIndex)
		{
			return;
		}

		var sourceElementType = ResolveType(sourceIndex, scope);
		if (sourceElementType is null)
		{
			return;
		}

		if (!OwnershipTypeFacts.NeedsDestruction(sourceElementType, context))
		{
			return;
		}

		MarkDynamicSlotMoved(sourceIndex, scope);
	}

	/// <summary>
	/// Dispatches one expression form to its ownership analysis and walks nested expression children when no specialized handler applies.
	/// </summary>
	private void AnalyzeExpression(ExpressionSyntax expression, SymbolTable scope)
	{
		switch (expression)
		{
			case TernaryExpressionSyntax conditional when OwnershipTypeFacts.GetConditionalWholeOwners(conditional, scope, context) is { } owners:
				AnalyzeConditionalWholeMove(conditional, owners.Then, owners.Else, scope);
				break;

			case BinaryExpressionSyntax assignment when assignment.Operator == "=":
				AnalyzeAssignment(assignment, scope);
				break;

			case CallExpressionSyntax call:
				AnalyzeCall(call, scope);
				break;

			case BinaryExpressionSyntax binaryExpression:
				AnalyzeExpression(binaryExpression.Left, scope);
				AnalyzeExpression(binaryExpression.Right, scope);
				break;

			case MemberAccessExpressionSyntax memberAccess:
				AnalyzeExpression(memberAccess.Expression, scope);
				break;

			case IndexExpressionSyntax indexExpression:
				RequireIndexedElementLive(indexExpression, scope);
				AnalyzeExpression(indexExpression.Left, scope);
				AnalyzeExpression(indexExpression.Index, scope);
				break;

			case UnaryExpressionSyntax unaryExpression:
				if (unaryExpression.Operand is not null)
				{
					AnalyzeExpression(unaryExpression.Operand, scope);
				}

				var isIncrementOrDecrement = unaryExpression.Operator.StartsWith("++", StringComparison.Ordinal)
					|| unaryExpression.Operator.StartsWith("--", StringComparison.Ordinal);
				if (isIncrementOrDecrement && unaryExpression.Operand is not null)
				{
					InvalidateProofsForWrittenTarget(unaryExpression.Operand);
				}

				break;

			case BorrowExpressionSyntax borrowExpression:
				AnalyzeExpression(borrowExpression.Expression, scope);
				break;

			default:
				// Ternaries, coalesce, aggregate initializers, array literals, interpolation, and
				// patterns can all contain owned element reads. Walk their expression children so
				// those reads cannot bypass IsLive proof validation. Compound assignment is handled
				// in AnalyzeAssignment: the parser desugars it into an outer '=' node, so this branch
				// can never observe the original compound operator.
				var childExpressions = expression
					.GetChildren()
					.OfType<ExpressionSyntax>();

				foreach (var child in childExpressions)
				{
					AnalyzeExpression(child, scope);
				}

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
		var thenLive = array is not null
			? IsDirectArrayOwner(thenPath, scope)
			: ComputeWholeState(thenPath) == OwnershipState.Live;
		var elseLive = array is not null
			? IsDirectArrayOwner(elsePath, scope)
			: ComputeWholeState(elsePath) == OwnershipState.Live;

		if (!thenLive)
		{
			Report(conditional.ThenExpression, $"Use of moved or unavailable variable '{thenPath.Root}'", DiagnosticIds.UseOfMovedVariable);
		}

		if (!elseLive)
		{
			Report(conditional.ElseExpression, $"Use of moved or unavailable variable '{elsePath.Root}'", DiagnosticIds.UseOfMovedVariable);
		}

		if (!thenLive || !elseLive)
			return;

		RecordWholeOwnerMove(conditional.ThenExpression, thenPath, scope);
		RecordWholeOwnerMove(conditional.ElseExpression, elsePath, scope);

		if (array is not null)
		{
			context.FactsWriter.ConditionalArrayResults[conditional] = array;
		}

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

	/// <summary>
	/// Analyzes an assignment, resolving ownership destinations and sources, validating transfer rules, and recording the resolved operation.
	/// </summary>
	private void AnalyzeAssignment(BinaryExpressionSyntax assignment, SymbolTable scope)
	{
		AnalyzeExpression(assignment.Right, scope);
		// The checked receiver transaction already carries its selected
		// old-child disposition. Do not reinterpret it as a local name.
		if (IsCheckedReceiverAssignment(assignment))
			return;

		RequireConstantIndexUnaffectedByDynamicMove(assignment.Left, scope);

		// Any write can change the tracked array place or the index value used by an earlier
		// IsLive proof. Normalize through reference provenance and invalidate before early
		// returns so field writes, aliases, increments and dynamic element writes are covered.
		InvalidateProofsForWrittenTarget(assignment.Left);

		// Rebinding a borrowed 'ref'/'refvar' local to another reference is a pointer reassignment,
		// not an ownership transfer; it just retargets the provenance. Parameters are not
		// rebindable: assigning to a 'ref'/'refvar' parameter writes through it (value copy).
		if (TryHandleReferenceRebind(assignment, scope))
		{
			return;
		}

		var destinationPath = ResolveMovePath(assignment.Left);
		var destinationType = ResolveType(assignment.Left, scope);

		// A variant write replaces the complete tagged owner, even when the
		// selected payload itself is copyable. Preserve its root cleanup plan.
		if (TryGetUnionVariantReplacement(assignment, scope, out var replacementPath, out var replacementType))
		{
			destinationPath = replacementPath;
			destinationType = replacementType;
		}

		// Assignment through a borrowed 'ref'/'refvar' local targets the referenced storage, so the
		// effective destination type is the referent's type and the effective move path is the
		// borrowed owner's path (§17).
		if (assignment.Left is IdentifierExpressionSyntax borrowedIdentifier)
		{
			if (_referenceProvenance.TryGetValue(borrowedIdentifier.Name, out var borrowedTarget))
			{
				destinationType = ResolvePathType(borrowedTarget, scope) ?? destinationType;
			}
		}

		if (destinationType is null)
		{
			AnalyzeExpression(assignment.Left, scope);

			return;
		}

		var destroys = OwnershipTypeFacts.NeedsDestruction(destinationType, context);
		if (!destroys)
			return;

		if (RejectDestructorReceiverMove(assignment.Right, scope))
			return;

		// The parser desugars `target += rhs` to `target = (target + rhs)`. Detect that shape
		// structurally (shared left operand node) so the owned compound form is rejected instead
		// of being mistaken for an ordinary assignment. Scalar/index compounds are still legal;
		// their proof invalidation already happened above.
		if (IsDesugaredCompoundAssignment(assignment))
		{
			var message = "Compound assignment to an owned value is not supported.";
			Report(assignment.Left, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

			return;
		}

		// Untracked raw-pointer boundary: an ownership transfer through a dereference cannot be
		// tracked, so it is rejected deterministically instead of guessing a tracked root.
		if (assignment.Left is UnaryExpressionSyntax { Operator: "*" }
			|| assignment.Right is UnaryExpressionSyntax { Operator: "*" })
		{
			var message = "Cannot perform an ownership transfer through a raw pointer dereference.";
			Report(assignment, message, DiagnosticIds.UnknownAliasedMoveAssignment);

			return;
		}

		var wholeArrayAssignSource = ResolveDestructibleArrayType(ResolveType(assignment.Right, scope));
		if (wholeArrayAssignSource is not null)
		{
			var wholeArraySourcePath = MovePathBuilder.TryBuild(assignment.Right);
			var directResult = IsDirectArrayResult(assignment.Right, wholeArrayAssignSource);
			if (!IsValidWholeArrayAssignment(
				assignment,
				destinationPath,
				wholeArrayAssignSource,
				wholeArraySourcePath,
				directResult,
				scope))
			{
				var message = "Whole-array ownership transfer requires distinct directly owned local arrays.";
				Report(assignment.Right, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

				return;
			}
		}

		if (assignment.Right is TernaryExpressionSyntax conditional)
		{
			var conditionalOwners = OwnershipTypeFacts.GetConditionalWholeOwners(conditional, scope, context);
			if (conditionalOwners is { } owners && destinationPath is not null)
			{
				ReportOverlap(assignment, MovePath.Classify(destinationPath, new MovePath(owners.Then.Name)));

				if (!ReferenceEquals(owners.Then, owners.Else))
				{
					ReportOverlap(assignment, MovePath.Classify(destinationPath, new MovePath(owners.Else.Name)));
				}
			}
		}

		var sourcePath = ResolveMovePath(assignment.Right);
		var sourceIsMove = sourcePath is not null && OwnsDestructibleValue(sourcePath, scope);
		var sourceDynamicIndex = sourcePath is null ? assignment.Right as IndexExpressionSyntax : null;
		var sourceDynamicMove = IsDynamicElementMove(sourceDynamicIndex, scope);

		// Dynamic-index destination: a non-constant index into a local fixed array of owned
		// elements relies on the runtime per-element live flag. Any element is either Live or
		// Unavailable, so both initialization and replacement are legal; the emitter destroys the
		// old value only when that flag is set. Source/destination overlap remains forbidden.
		DynamicDestinationRegion? destinationRegion = null;

		if (destinationPath is null && assignment.Left is IndexExpressionSyntax dynamicIndex)
		{
			var dynamicDestination = ResolveDynamicArrayDestination(dynamicIndex, scope);
			if (dynamicDestination is { } destination)
			{
				var (dynamicArrayIdentifier, dynamicArray) = destination;
				// Runtime element flags are attached to local fixed-array roots only; a field
				// projection has no independent flag storage and remains outside this feature.
				var arrayPath = new MovePath(dynamicArrayIdentifier.Name);
				var sourceMayAliasCandidate = SourceMayAliasDynamicArray(
					assignment.Right,
					sourcePath,
					dynamicArrayIdentifier);
				var arraySymbol = scope.Lookup(dynamicArrayIdentifier.Name) as VariableSymbol;
				// Only a local `var Resource[N] values;` declaration allocates the storage that the
				// runtime element flags describe. A bare typed declaration is not an owning local.
				var isTrackedLocalArray = arraySymbol is
				{
					IsMutable: true,
					IsGlobal: false,
					IsMoved: false,
					Origin: OriginKind.Local
				};
				var arrayWasMoved = _state.TryGetValue(arrayPath, out var arrayState)
					&& arrayState is OwnershipState.Moved or OwnershipState.Disposed;
				if (!isTrackedLocalArray || sourceMayAliasCandidate || arrayWasMoved)
				{
					var message = "Dynamic-index ownership assignment is not supported: the target element is not statically identifiable.";
					Report(assignment, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

					return;
				}

				destinationRegion = new DynamicDestinationRegion(arrayPath, dynamicIndex.Index, dynamicArray.Size);

				if (ContainsDynamicReadFromArray(assignment.Right, arrayPath.Root))
				{
					var message = "A dynamic element write cannot overlap an owned element read from the same array.";
					Report(assignment, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

					return;
				}

				MarkDynamicSlotLive(dynamicIndex, scope);
			}
		}

		// Direct fixed-array elements already use frame-local liveness flags in the
		// backend. A sequential state cannot prove which incoming branch initialized
		// the slot, so preserve that conditional cleanup obligation in binding.
		var destinationState = ResolveDestinationState(
			assignment.Left,
			destinationPath,
			destinationType,
			destinationRegion,
			scope);
		var relation = MovePathRelation.None;

		if (sourceIsMove && destinationPath is not null && sourcePath is not null)
		{
			relation = MovePath.Classify(destinationPath, sourcePath);
			ReportOverlap(assignment, relation);
		}

		if (HasDestructorAncestor(assignment.Right, scope) && sourceIsMove)
		{
			ReportDestructorAggregateMove(assignment, sourcePath);

			return;
		}

		var isResourceUnion = IsResourceOwningUnion(destinationType);
		var plan = PlanCleanup(isResourceUnion, destinationState);

		context.FactsWriter.Assignments[assignment] = new ResolvedAssignmentOperation(
			assignment.Left,
			destinationType,
			destinationPath,
			destinationRegion,
			destinationState,
			plan,
			isResourceUnion ? ReplacementKind.TagAwareUnionReplace : ReplacementKind.Ordinary,
			sourceIsMove ? SourceOwnershipAction.Move : SourceOwnershipAction.Copy,
			sourcePath,
			relation);

		if (destinationPath is not null)
		{
			UpdateDestinationStateAfterAssignment(
				assignment,
				destinationPath,
				destinationType,
				sourcePath,
				sourceIsMove,
				relation,
				scope);
		}

		// A dynamic destination intentionally leaves static per-element state untouched: the
		// runtime flag is authoritative for that slot, and claiming all candidates Live would
		// permit reads of slots that were never initialized.

		if (sourceIsMove && sourcePath is not null)
		{
			RecordWholeOwnerMove(assignment.Right, sourcePath, scope);
			RecordOwnedProjectionMove(assignment.Right, sourcePath, scope);
			MarkMoved(sourcePath, scope);
			InvalidateProofsFor(sourcePath.Root);
		}
		else if (sourceDynamicMove && sourceDynamicIndex is not null)
		{
			MarkDynamicSlotMoved(sourceDynamicIndex, scope);
		}
	}

	/// <summary>
	/// Analyzes a call expression, validating each argument before consuming proofs and dropping proofs at mutation barriers.
	/// </summary>
	private void AnalyzeCall(CallExpressionSyntax call, SymbolTable scope)
	{
		context.Facts.Calls.TryGetValue(call, out var func);

		// Call arguments are checked while the caller's proof is still active. After the call,
		// any non-query call may have mutated tracked state through aliases, so all proofs are
		// conservatively dropped at the call edge.
		var arguments = context.GetEffectiveCallArguments(call);

		for (var argumentIndex = 0; argumentIndex < arguments.Count; argumentIndex++)
		{
			var argument = arguments[argumentIndex];

			// Delegate parameter by-ref information is not exposed through the direct-call binding.
			// A resource-owning dynamic element must not be assumed to transfer through a delegate
			// call, because a by-ref parameter would leave the source flag live.
			var delegateIndex = FindOwnedDelegateIndexArgument(call, argument, scope);
			if (delegateIndex is not null)
			{
				var message = "Owned dynamic elements cannot be passed to delegate calls.";
				Report(delegateIndex, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);
				AnalyzeExpression(argument, scope);

				continue;
			}

			// Validate the argument while the caller's proof is still active. Transfer bookkeeping
			// below consumes that proof, so it must run only after the read has been checked.
			AnalyzeExpression(argument, scope);

			if (func is not null && argumentIndex + func.DeclaredParameterStart < func.Parameters.Count)
			{
				AnalyzeCallArgument(argument, func, argumentIndex, scope);
			}
		}

		if (!context.Facts.IsLiveQueries.ContainsKey(call) && !IsKnownPureCall(call, func))
		{
			InvalidateAllProofs();
		}
	}

	/// <summary>
	/// Analyzes one call argument against the matched parameter ownership contract.
	/// </summary>
	private void AnalyzeCallArgument(ExpressionSyntax argument, FunctionSymbol func, int argumentIndex, SymbolTable scope)
	{
		var parameter = func.Parameters[argumentIndex + func.DeclaredParameterStart];
		if (parameter.Type.Equals(TypeSymbol.String))
			return;

		if (parameter.Type is not PointerTypeSymbol)
		{
			if (RejectDestructorReceiverMove(argument, scope))
				return;
		}

		var isInternalCallable = !func.IsExtern && !func.IsExported && !func.IsNativeAbi;
		if (isInternalCallable && parameter.Type is ArrayTypeSymbol array)
		{
			if (OwnershipTypeFacts.NeedsDestruction(array, context))
			{
				AnalyzeOwningArrayArgument(argument, array, scope);

				return;
			}
		}

		var byValue = parameter.Type is not PointerTypeSymbol;
		if (byValue && IsOwnedPointerDereference(argument, scope))
		{
			var message = "Cannot move a resource out of an untracked raw-pointer dereference.";
			Report(argument, message, DiagnosticIds.UnknownAliasedMoveAssignment);

			return;
		}

		var path = byValue ? ResolveMovePath(argument) : null;
		if (path is not null && OwnsDestructibleValue(path, scope))
		{
			if (HasDestructorAncestor(argument, scope))
			{
				ReportDestructorAggregateMove(argument, path);

				return;
			}

			RecordWholeOwnerMove(argument, path, scope);
			RecordOwnedProjectionMove(argument, path, scope);
			MarkMoved(path, scope);
			InvalidateProofsFor(path.Root);
		}
		else if (FindOwnedDynamicIndexArgument(argument, byValue, path, scope) is { } argumentIndexExpression)
		{
			MarkDynamicSlotMoved(argumentIndexExpression, scope);
		}
	}

	/// <summary>
	/// Transfers a direct local array argument to an internal callee or reports that the argument has no direct owner.
	/// </summary>
	private void AnalyzeOwningArrayArgument(ExpressionSyntax argument, ArrayTypeSymbol array, SymbolTable scope)
	{
		if (IsDirectArrayResult(argument, array))
		{
			return;
		}

		var owner = ResolveDirectArrayOwnerPath(argument, scope);
		if (owner is null)
		{
			var message = "Owning array argument requires a direct available owner or direct callable result.";
			Report(argument, message, DiagnosticIds.DynamicIndexOwnershipUnsupported);

			return;
		}

		RecordWholeOwnerMove(argument, owner, scope);
		MarkMoved(owner, scope);
		InvalidateProofsFor(owner.Root);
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
		if (context.Facts.DelegateCalls.ContainsKey(call))
			return false;

		if (func is null)
			return false;

		if (func.DeclaringUnit is null)
			return false;

		if (!context.FileContexts.TryGetValue(func.DeclaringUnit, out var fileContext))
			return false;

		var origin = fileContext.Origin;
		if (origin != SourceOrigin.BaseSdk && origin != SourceOrigin.SystemSdk)
			return false;

		var name = func.Name;
		if (!IsPureSdkNamespaceName(name))
			return false;

		// No parameter may expose a mutable alias, aggregate storage or owned value to the
		// callee. Scalars and immutable strings are the only verified non-mutating inputs.
		foreach (var parameter in func.Parameters)
		{
			if (!IsNonMutatingParameterType(parameter.Type))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Checks whether a resolved SDK callable name belongs to the trusted console, math, convert, or string families.
	/// </summary>
	private static bool IsPureSdkNamespaceName(string name)
	{
		if (name.StartsWith("System.Console.", StringComparison.Ordinal))
		{
			return true;
		}

		if (name.StartsWith("System.Math.", StringComparison.Ordinal))
		{
			return true;
		}

		if (name.StartsWith("System.Convert.", StringComparison.Ordinal))
		{
			return true;
		}

		return name.StartsWith("System.String.", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a parameter type exposes only non-mutating scalar or immutable string inputs.
	/// </summary>
	private bool IsNonMutatingParameterType(TypeSymbol type)
	{
		if (type is PointerTypeSymbol or RawPointerTypeSymbol or ArrayTypeSymbol or StructTypeSymbol)
		{
			return false;
		}

		if (OwnershipTypeFacts.NeedsDestruction(type, context) && !type.Equals(TypeSymbol.String))
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Builds the move path for an expression, resolving the root of a borrowed 'ref'/'refvar'
	/// local to the storage it references, so reads and writes through the reference project onto
	/// the underlying owner's move path (§17).
	/// </summary>
	private MovePath? ResolveMovePath(ExpressionSyntax expression)
	{
		var path = MovePathBuilder.TryBuild(expression);
		if (path is null)
			return null;

		if (_referenceProvenance.TryGetValue(path.Root, out var target))
		{
			var resolved = target;

			foreach (var step in path.Steps)
			{
				resolved = resolved.Append(step);
			}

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
		var descendants = _state
			.Where(pair => path.IsStrictAncestorOf(pair.Key))
			.Select(pair => pair.Value)
			.ToArray();
		if (direct == OwnershipState.Conditional || descendants.Contains(OwnershipState.Conditional))
			return DestinationOwnershipState.Conditional;

		if (direct == OwnershipState.Live)
		{
			if (descendants.All(state => state == OwnershipState.Live))
				return DestinationOwnershipState.WholeLive;
		}

		if (direct is OwnershipState.Live or OwnershipState.Partial)
			return DestinationOwnershipState.Partial;

		if (descendants.Any(state => state is OwnershipState.Live or OwnershipState.Partial))
			return DestinationOwnershipState.Partial;

		return DestinationOwnershipState.Unavailable;
	}

	/// <summary>
	/// Computes the bound destination state for a stable move path from explicit facts and inherited state.
	/// </summary>
	private DestinationOwnershipState ComputeDestinationState(MovePath? path)
	{
		if (path is null)
			return DestinationOwnershipState.Unavailable;

		// Fixed-index element projections carry their own ownership. They must not
		// inherit the aggregate's whole-value liveness, otherwise partial array
		// initialization would make an untracked element look Live (and get a
		// spurious pre-store destruction). An element with no direct entry is
		// Unavailable; runtime element live-flags govern replacement and cleanup.
		if (IsUntrackedFixedIndexPath(path))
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

	/// <summary>
	/// Computes the whole-state disposition of a path from direct, inherited, and descendant facts.
	/// </summary>
	private OwnershipState ComputeWholeState(MovePath path)
	{
		var hasDirect = _state.TryGetValue(path, out var direct);
		var descendants = new List<OwnershipState>();

		foreach (var entry in _state)
		{
			if (path.IsStrictAncestorOf(entry.Key))
			{
				descendants.Add(entry.Value);
			}
		}

		if (descendants.Count == 0)
			return hasDirect ? direct : InheritFromAncestor(path);

		if (hasDirect && direct is OwnershipState.Moved or OwnershipState.Disposed or OwnershipState.Conditional)
			return direct;

		// An inherited live parent still owns the unaffected siblings when
		// one deeper field has been moved. Inspect explicit ancestor facts
		// rather than recursively computing the enclosing aggregate.
		var inheritedLive = !hasDirect && InheritsLiveFromNearestAncestor(path);
		var isDirectlyLive = hasDirect && direct == OwnershipState.Live;
		var anyLive = inheritedLive || isDirectlyLive || descendants.Contains(OwnershipState.Live);
		var anyUnavailable = descendants.Exists(state => state != OwnershipState.Live);
		if (anyLive && anyUnavailable)
			return OwnershipState.Partial;

		if (anyLive)
			return OwnershipState.Live;

		return OwnershipState.Uninitialized;
	}

	/// <summary>
	/// Computes inherited availability from the nearest explicit ancestor path.
	/// </summary>
	private OwnershipState InheritFromAncestor(MovePath path)
	{
		var nearest = FindNearestAncestor(path);
		if (nearest is null)
			return OwnershipState.Uninitialized;

		return ComputeWholeState(nearest) switch
		{
			OwnershipState.Live or OwnershipState.Partial => OwnershipState.Live,
			var other => other
		};
	}

	/// <summary>
	/// Finds the deepest explicit ancestor path of the given path in the current state.
	/// </summary>
	private MovePath? FindNearestAncestor(MovePath path)
	{
		MovePath? nearest = null;

		foreach (var key in _state.Keys)
		{
			if (key.IsStrictAncestorOf(path) && (nearest is null || key.Depth > nearest.Depth))
			{
				nearest = key;
			}
		}

		return nearest;
	}

	/// <summary>
	/// Checks whether the nearest explicit ancestor path is live when the path itself has no explicit fact.
	/// </summary>
	private bool InheritsLiveFromNearestAncestor(MovePath path)
	{
		var nearest = FindNearestAncestor(path);
		if (nearest is null)
			return false;

		return _state[nearest] == OwnershipState.Live;
	}

	/// <summary>
	/// Checks whether a path is a fixed-index element projection without an explicit tracked state entry.
	/// </summary>
	private bool IsUntrackedFixedIndexPath(MovePath path)
	{
		if (path.Steps.Count == 0)
		{
			return false;
		}

		if (path.Steps[^1].Kind != ProjectionStepKind.FixedIndex)
		{
			return false;
		}

		return !_state.ContainsKey(path);
	}

	/// <summary>
	/// Selects the destination cleanup plan from the destination state and resource-owning union status.
	/// </summary>
	private static DestinationCleanupPlan PlanCleanup(bool isResourceUnion, DestinationOwnershipState destState)
	{
		if (isResourceUnion)
		{
			if (destState == DestinationOwnershipState.Unavailable)
				return DestinationCleanupPlan.None;

			return DestinationCleanupPlan.TagAwareUnionCleanup;
		}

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
		if (expression is not IdentifierExpressionSyntax identifier)
			return;

		if (path.Depth != 0)
			return;

		if (path.Root != identifier.Name)
			return;

		if (scope.Lookup(path.Root) is not VariableSymbol { IsGlobal: false } variable)
			return;

		if (variable.Type is PointerTypeSymbol or RawPointerTypeSymbol)
			return;

		if (!OwnershipTypeFacts.NeedsDestruction(variable.Type, context))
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
		if (path.Depth == 0)
			return;

		if (!OwnsDestructibleValue(path, scope))
			return;

		if (!path.Equals(MovePathBuilder.TryBuild(expression)))
			return;

		if (scope.Lookup(path.Root) is not VariableSymbol { IsGlobal: false } variable)
			return;

		switch (expression)
		{
			case MemberAccessExpressionSyntax:
				{
					var type = variable.Type;

					foreach (var step in path.Steps)
					{
						if (step.Kind != ProjectionStepKind.Field)
						{
							return;
						}

						if (type is not StructTypeSymbol owner)
						{
							return;
						}

						if (context.Destructors.ContainsKey(owner.Identity))
						{
							return;
						}

						if (owner.FindField(step.Name!) is not { } field)
						{
							return;
						}

						type = field.Type;
					}

					break;
				}

			case IndexExpressionSyntax { Left: IdentifierExpressionSyntax arrayRoot } index:
				if (path.Depth != 1)
				{
					return;
				}

				if (path.Root != arrayRoot.Name)
				{
					return;
				}

				if (path.Steps[0].Kind != ProjectionStepKind.FixedIndex)
				{
					return;
				}

				if (!MovePathBuilder.TryGetConstantIndex(index.Index, out var ordinal))
				{
					return;
				}

				if (path.Steps[0].Index != ordinal)
				{
					return;
				}

				if (scope.Lookup(arrayRoot.Name) is not VariableSymbol
					{
						IsGlobal: false,
						Type: ArrayTypeSymbol array
					})
				{
					return;
				}

				if (ordinal < 0 || ordinal >= array.Size)
				{
					return;
				}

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
		if (IsUnmovedGraphFactPath(path))
			return;

		if (HasTrackedStructState(path, scope))
		{
			var descendantPaths = _state.Keys
				.Where(path.IsStrictAncestorOf)
				.ToArray();

			foreach (var descendant in descendantPaths)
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

	/// <summary>
	/// Builds a world update that records the selected availability for one canonical place.
	/// </summary>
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
			var descendantPaths = _state.Keys
				.Where(path.IsStrictAncestorOf)
				.ToArray();

			foreach (var descendant in descendantPaths)
			{
				if (_state[descendant] is OwnershipState.Live or OwnershipState.Partial)
				{
					_state[descendant] = OwnershipState.Conditional;
				}
			}
		}

		_state[path] = OwnershipState.Conditional;
	}

	/// <summary>
	/// Checks whether a stable move path holds a value that must be destroyed when moved.
	/// </summary>
	private bool OwnsDestructibleValue(MovePath path, SymbolTable scope)
	{
		var type = ResolvePathType(path, scope);
		if (type is null)
			return false;

		if (!OwnershipTypeFacts.NeedsDestruction(type, context))
			return false;

		if (type.Equals(TypeSymbol.String))
		{
			if (path.Depth > 0)
				return false;

			if (scope.Lookup(path.Root) is VariableSymbol { Origin: OriginKind.Parameter })
				return false;
		}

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
		if (path.Depth != 0)
			return false;

		return scope.Lookup(path.Root) is VariableSymbol
		{
			IsGlobal: false,
			Origin: OriginKind.Local or OriginKind.Parameter,
			Type: ArrayTypeSymbol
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

			if (!IsDirectCall(conditional.ThenExpression, true))
			{
				return false;
			}

			if (!IsDirectCall(conditional.ElseExpression, true))
			{
				return false;
			}

			context.FactsWriter.ConditionalArrayResults[conditional] = array;

			return true;
		}

		return IsDirectCall(expression, false);

		// <summary>
		// Checks whether an expression is a direct call to a non-external producer whose return type matches the selected array.
		// </summary>
		bool IsDirectCall(ExpressionSyntax source, bool argumentFree)
		{
			if (source is not CallExpressionSyntax call)
			{
				return false;
			}

			if (!context.Facts.Calls.TryGetValue(call, out var target))
			{
				return false;
			}

			if (target.IsExtern || target.IsExported || target.IsNativeAbi)
			{
				return false;
			}

			if (!target.ReturnType.Equals(array))
			{
				return false;
			}

			if (!argumentFree)
			{
				return true;
			}

			return target.Parameters.Count == 0 && call.WrittenArgumentCount == 0;
		}
	}

	/// <summary>
	/// A partial or empty array still owns its backing and logical state.
	/// A moved root does not, regardless of the old slot flags.
	/// </summary>
	private bool IsDirectArrayOwner(MovePath path, SymbolTable scope)
	{
		if (!IsDirectArrayStorage(path, scope))
			return false;

		if (!_state.TryGetValue(path, out var state))
			return true;

		return state is not (OwnershipState.Moved or OwnershipState.Disposed or OwnershipState.Conditional);
	}

	/// <summary>
	/// Retains definite slot facts on the new root and conservatively
	/// requires fresh liveness evidence when the source was nonuniform.
	/// Runtime flags, not this sequential analysis, govern actual cleanup.
	/// </summary>
	private void TransferArrayFacts(MovePath source, MovePath destination, ArrayTypeSymbol type, SymbolTable scope)
	{
		var uniform = IsUniformLiveLocalArray(source, type, scope);
		var descendants = _state
			.Where(pair => source.IsStrictAncestorOf(pair.Key))
			.ToArray();
		var destinationPaths = _state.Keys
			.Where(destination.IsPrefixOf)
			.ToArray();

		foreach (var path in destinationPaths)
		{
			_state.Remove(path);
		}

		_state[destination] = OwnershipState.Live;

		foreach (var (path, state) in descendants)
		{
			_state[new MovePath(destination.Root, path.Steps.ToArray())] = state;
		}

		if (!uniform)
		{
			_arraysWithPotentiallyUnavailableElements.Add(destination.Root);
		}
	}

	/// <summary>
	/// Preserves the inherited and explicit descendant facts when a
	/// supported struct subtree changes owner. The runtime mask and MIR
	/// flow remain authoritative for path-dependent availability.
	/// </summary>
	private void TransferStructFacts(MovePath source, MovePath destination)
	{
		var sourceState = EffectiveStructState(_state, source);
		var descendants = _state
			.Where(pair => source.IsStrictAncestorOf(pair.Key))
			.ToArray();
		var destinationPaths = _state.Keys
			.Where(destination.IsPrefixOf)
			.ToArray();

		foreach (var path in destinationPaths)
		{
			_state.Remove(path);
		}

		_state[destination] = sourceState;

		foreach (var (path, state) in descendants)
		{
			var targetSteps = destination.Steps
				.Concat(path.Steps.Skip(source.Depth))
				.ToArray();
			var target = new MovePath(destination.Root, targetSteps);
			_state[target] = state;
		}
	}

	/// <summary>
	/// Checks whether a local fixed array has no moved or disposed elements, no outstanding dynamic move,
	/// and either a live root state or every fixed element live.
	/// </summary>
	private bool IsUniformLiveLocalArray(MovePath path, ArrayTypeSymbol arrayType, SymbolTable scope)
	{
		if (path.Depth != 0)
			return false;

		if (scope.Lookup(path.Root) is not VariableSymbol
			{
				IsGlobal: false,
				IsMutable: true,
				IsMoved: false,
				Origin: OriginKind.Local
			})
		{
			return false;
		}

		if (_state.TryGetValue(path, out var rootState)
			&& rootState is OwnershipState.Moved or OwnershipState.Disposed)
		{
			return false;
		}

		var slotPrefix = $"{path.Root}|";

		foreach (var entry in _dynamicSlotStates)
		{
			var isMatchingKey = entry.Key == path.Root
				|| entry.Key.StartsWith(slotPrefix, StringComparison.Ordinal);
			if (!isMatchingKey)
			{
				continue;
			}

			if (entry.Value is OwnershipState.Moved or OwnershipState.Disposed)
			{
				return false;
			}
		}

		if (MayContainUnavailableElements(path.Root))
			return false;

		foreach (var entry in _state)
		{
			if (path.IsStrictAncestorOf(entry.Key) && entry.Value is OwnershipState.Moved or OwnershipState.Disposed)
			{
				return false;
			}
		}

		if (rootState == OwnershipState.Live)
			return true;

		for (var slotIndex = 0; slotIndex < arrayType.Size; slotIndex++)
		{
			var elementPath = path.Append(ProjectionStep.FixedIndex(slotIndex));
			if (!_state.TryGetValue(elementPath, out var elementState) || elementState != OwnershipState.Live)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Resolves the semantic type of a move path by walking the expression form it was built from.
	/// Only the stable forms participate; anything else yields <c>null</c> (untracked).
	/// </summary>
	private TypeSymbol? ResolveType(ExpressionSyntax expression, SymbolTable scope)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				if (scope.Lookup(identifier.Name) is VariableSymbol variable)
					return variable.Type;

				return context.ResolveGlobalReference(identifier.Name, out _)?.Type;

			case MemberAccessExpressionSyntax memberAccess:
				var baseType = ResolveType(memberAccess.Expression, scope);

				return baseType switch
				{
					StructTypeSymbol structure => structure.FindField(memberAccess.MemberName)?.Type,
					UnionTypeSymbol union => union.Fields
						.FirstOrDefault(field => field.Name == memberAccess.MemberName)?.Type,
					PointerTypeSymbol pointer when pointer.ReferencedType is StructTypeSymbol structure
						=> structure.FindField(memberAccess.MemberName)?.Type,
					_ => null
				};

			case IndexExpressionSyntax indexExpression:
				var container = ResolveType(indexExpression.Left, scope);

				return container switch
				{
					ArrayTypeSymbol array => array.ElementType,
					SliceTypeSymbol slice => slice.ElementType,
					_ => null
				};

			case CallExpressionSyntax call:
				return ResolveArrayReturnType(call);

			case TernaryExpressionSyntax conditional:
				return ResolveConditionalArrayType(conditional, scope);

			case BorrowExpressionSyntax borrowExpression:
				return ResolveType(borrowExpression.Expression, scope);

			case UnaryExpressionSyntax unaryExpression when unaryExpression.Operator == "*":
				return ResolveType(unaryExpression.Operand, scope) switch
				{
					PointerTypeSymbol pointer => pointer.ReferencedType,
					RawPointerTypeSymbol rawPointer => rawPointer.ElementType,
					_ => null
				};

			default:
				return null;
		}
	}

	/// <summary>
	/// Resolves the array return type recorded for a call, or <see langword="null"/> for unknown or non-array results.
	/// </summary>
	private ArrayTypeSymbol? ResolveArrayReturnType(CallExpressionSyntax call)
	{
		if (!context.Facts.Calls.TryGetValue(call, out var target))
		{
			return null;
		}

		return target.ReturnType as ArrayTypeSymbol;
	}

	/// <summary>
	/// Resolves a conditional array expression when both arms have the same array type.
	/// </summary>
	private ArrayTypeSymbol? ResolveConditionalArrayType(TernaryExpressionSyntax conditional, SymbolTable scope)
	{
		if (ResolveType(conditional.ThenExpression, scope) is not ArrayTypeSymbol array)
		{
			return null;
		}

		return array.Equals(ResolveType(conditional.ElseExpression, scope)) ? array : null;
	}

	/// <summary>
	/// Resolves the type of a move path by applying its recorded projections to the root type.
	/// </summary>
	private TypeSymbol? ResolvePathType(MovePath path, SymbolTable scope, TypeSymbol? selectedRoot = null)
	{
		// Re-resolve via a synthetic expression walk is unnecessary: the state does not store types,
		// so resolve the root and project through the recorded steps.
		var type = selectedRoot ?? ResolveRootType(path.Root, scope);
		if (type is null)
			return null;

		foreach (var step in path.Steps)
		{
			type = ResolveProjectedType(type, step);

			if (type is null)
				return null;
		}

		return type;
	}

	/// <summary>
	/// Resolves the type of a move path root from local scope or a global reference.
	/// </summary>
	private TypeSymbol? ResolveRootType(string root, SymbolTable scope)
	{
		if (scope.Lookup(root) is VariableSymbol variable)
		{
			return variable.Type;
		}

		return context.ResolveGlobalReference(root, out _)?.Type;
	}

	/// <summary>
	/// Projects a containing type through one field or fixed-index step.
	/// </summary>
	private static TypeSymbol? ResolveProjectedType(TypeSymbol type, ProjectionStep step)
	{
		if (step.Kind == ProjectionStepKind.Field)
		{
			return type switch
			{
				StructTypeSymbol structure => structure.FindField(step.Name!)?.Type,
				UnionTypeSymbol union => union.Fields.FirstOrDefault(field => field.Name == step.Name)?.Type,
				_ => null
			};
		}

		return type switch
		{
			ArrayTypeSymbol array => array.ElementType,
			SliceTypeSymbol slice => slice.ElementType,
			_ => null
		};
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

		if (context.Facts.ReceiverFields.TryGetValue(expression, out var selected))
		{
			if (IsSelectedDestructorReceiverField(expression, receiver, selected))
			{
				return new MovePath("this").Append(ProjectionStep.Field(receiver.Fields[selected.Ordinal].Name));
			}
		}

		return expression switch
		{
			MemberAccessExpressionSyntax member => ResolveDestructorReceiverSource(member.Expression)
				?.Append(ProjectionStep.Field(member.MemberName)),
			IndexExpressionSyntax index when MovePathBuilder.TryGetConstantIndex(index.Index, out var ordinal)
				=> ResolveDestructorReceiverSource(index.Left)?.Append(ProjectionStep.FixedIndex(ordinal)),
			_ => null
		};
	}

	/// <summary>
	/// Checks that a bound receiver field selection identifies a valid destructor receiver field on the expected expression form.
	/// </summary>
	private static bool IsSelectedDestructorReceiverField(
		ExpressionSyntax expression,
		StructTypeSymbol receiver,
		(TypeIdentity Owner, TypeIdentity Type, int Ordinal) selected)
	{
		if (!selected.Owner.Equals(receiver.Identity))
		{
			return false;
		}

		if (selected.Ordinal < 0)
		{
			return false;
		}

		if (selected.Ordinal >= receiver.Fields.Count)
		{
			return false;
		}

		if (!receiver.Fields[selected.Ordinal].Type.Identity.Equals(selected.Type))
		{
			return false;
		}

		return expression is IdentifierExpressionSyntax
			or MemberAccessExpressionSyntax { Expression: IdentifierExpressionSyntax { Name: "this" } };
	}

	/// <summary>
	/// Applies the existing destructor-ancestor rule to a consuming
	/// receiver projection. Borrow expressions and scalar observations
	/// do not consume a child. Replacement of the receiver's children
	/// requires a separate selected transaction and is not inferred here.
	/// </summary>
	private bool RejectDestructorReceiverMove(ExpressionSyntax expression, SymbolTable scope)
	{
		if (_destructorReceiver is not { } receiver)
			return false;

		if (ResolveDestructorReceiverSource(expression) is not { } path)
			return false;

		if (ResolvePathType(path, scope, receiver) is not { } type)
			return false;

		if (!OwnershipTypeFacts.NeedsDestruction(type, context))
			return false;

		ReportDestructorAggregateMove(expression, path);

		return true;
	}

	/// <summary>
	/// True when a strict ancestor of the underlying owner has a user-defined
	/// destructor. Borrowed projections must retain the enclosing ownership
	/// boundary even when the written expression starts at a child reference.
	/// Whole-owner transfer does not cross that owner's own boundary.
	/// </summary>
	private bool HasDestructorAncestor(ExpressionSyntax expression, SymbolTable scope)
	{
		if (ResolveMovePath(expression) is { } path)
		{
			var ancestor = new MovePath(path.Root);

			foreach (var step in path.Steps)
			{
				var ancestorType = ResolvePathType(ancestor, scope);
				if (ancestorType is not null && OwnershipTypeFacts.HasUserDestructor(ancestorType, context))
					return true;

				ancestor = ancestor.Append(step);
			}
		}

		switch (expression)
		{
			case MemberAccessExpressionSyntax memberAccess:
				var baseType = ResolveType(memberAccess.Expression, scope);
				if (baseType is StructTypeSymbol structure)
				{
					if (OwnershipTypeFacts.HasUserDestructor(structure, context))
					{
						return true;
					}
				}

				return HasDestructorAncestor(memberAccess.Expression, scope);

			case IndexExpressionSyntax indexExpression:
				return HasDestructorAncestor(indexExpression.Left, scope);

			default:
				return false;
		}
	}

	/// <summary>
	/// Resolves an owning array destination local path when the expression is a direct tracked array owner.
	/// </summary>
	private MovePath? ResolveDirectArrayOwnerPath(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is not IdentifierExpressionSyntax)
		{
			return null;
		}

		var path = MovePathBuilder.TryBuild(expression);
		if (path is null)
		{
			return null;
		}

		if (!IsDirectArrayOwner(path, scope))
		{
			return null;
		}

		return path;
	}

	/// <summary>
	/// Returns the array type when its elements carry a destruction obligation; otherwise <see langword="null"/>.
	/// </summary>
	private ArrayTypeSymbol? ResolveDestructibleArrayType(TypeSymbol? type)
	{
		if (type is not ArrayTypeSymbol array)
		{
			return null;
		}

		return OwnershipTypeFacts.NeedsDestruction(array.ElementType, context) ? array : null;
	}

	/// <summary>
	/// Checks whether an assignment targets the already-bound destructor receiver transaction.
	/// </summary>
	private bool IsCheckedReceiverAssignment(BinaryExpressionSyntax assignment)
	{
		if (!context.Facts.Assignments.TryGetValue(assignment, out var receiverPlan))
		{
			return false;
		}

		if (ResolveDestructorReceiverSource(assignment.Left) is not { } receiverPath)
		{
			return false;
		}

		return receiverPath.Equals(receiverPlan.DestinationMovePath);
	}

	/// <summary>
	/// Handles reassignment of a tracked or global pointer reference as provenance retargeting instead of an ownership move.
	/// </summary>
	private bool TryHandleReferenceRebind(BinaryExpressionSyntax assignment, SymbolTable scope)
	{
		if (assignment.Left is not IdentifierExpressionSyntax rebindIdentifier)
		{
			return false;
		}

		if (_parameterReferenceNames.Contains(rebindIdentifier.Name))
		{
			return false;
		}

		if (!IsTrackedOrGlobalReference(rebindIdentifier.Name, scope))
		{
			return false;
		}

		if (!IsPointerRebindValue(assignment, scope))
		{
			return false;
		}

		if (_referenceProvenance.ContainsKey(rebindIdentifier.Name)
			&& ResolveMovePath(assignment.Right) is { } reboundTarget)
		{
			_referenceProvenance[rebindIdentifier.Name] = reboundTarget;
		}

		context.FactsWriter.ReferenceRebinds.Add(assignment);

		return true;
	}

	/// <summary>
	/// Checks whether a name is a tracked reference local or a global pointer variable.
	/// </summary>
	private bool IsTrackedOrGlobalReference(string name, SymbolTable scope)
	{
		if (_referenceProvenance.ContainsKey(name))
		{
			return true;
		}

		var symbol = scope.Lookup(name) ?? context.ResolveGlobalReference(name, out _);

		return symbol is VariableSymbol { IsGlobal: true, Type: PointerTypeSymbol };
	}

	/// <summary>
	/// Checks whether an assignment source binds a pointer value for a reference rebind.
	/// </summary>
	private bool IsPointerRebindValue(BinaryExpressionSyntax assignment, SymbolTable scope)
	{
		if (context.Facts.BinaryExpressions.TryGetValue(assignment, out var binding) && binding.IsSuccess)
		{
			return binding.RightType is PointerTypeSymbol;
		}

		if (assignment.Right is BorrowExpressionSyntax)
		{
			return true;
		}

		return ResolveType(assignment.Right, scope) is PointerTypeSymbol;
	}

	/// <summary>
	/// Resolves a destination replacement that promotes a union variant write to the whole owning union root.
	/// </summary>
	private bool TryGetUnionVariantReplacement(
		BinaryExpressionSyntax assignment,
		SymbolTable scope,
		out MovePath? replacementPath,
		out TypeSymbol? replacementType)
	{
		replacementPath = null;
		replacementType = null;

		if (assignment.Left is not MemberAccessExpressionSyntax { Expression: IdentifierExpressionSyntax receiver } member)
		{
			return false;
		}

		if (scope.Lookup(receiver.Name) is not VariableSymbol { IsGlobal: false, Type: UnionTypeSymbol { IsUnsafe: false } union })
		{
			return false;
		}

		if (!OwnershipTypeFacts.IsResourceOwningUnion(union, context))
		{
			return false;
		}

		if (union.FindField(member.MemberName) is not { } unionField)
		{
			return false;
		}

		if (IsDesugaredCompoundAssignment(assignment) && !OwnershipTypeFacts.NeedsDestruction(unionField.Type, context))
		{
			return false;
		}

		replacementPath = new MovePath(receiver.Name);
		replacementType = union;

		return true;
	}

	/// <summary>
	/// Checks that a whole-array assignment copies between distinct directly owned local arrays or a direct result.
	/// </summary>
	private bool IsValidWholeArrayAssignment(
		BinaryExpressionSyntax assignment,
		MovePath? destinationPath,
		ArrayTypeSymbol sourceArray,
		MovePath? sourcePath,
		bool directResult,
		SymbolTable scope)
	{
		if (destinationPath is null)
		{
			return false;
		}

		if (assignment.Left is not IdentifierExpressionSyntax)
		{
			return false;
		}

		if (ResolveType(assignment.Left, scope) is not ArrayTypeSymbol destinationArray)
		{
			return false;
		}

		if (!IsDirectArrayStorage(destinationPath, scope))
		{
			return false;
		}

		if (!sourceArray.Equals(destinationArray))
		{
			return false;
		}

		if (directResult)
		{
			return true;
		}

		if (assignment.Right is not IdentifierExpressionSyntax)
		{
			return false;
		}

		if (sourcePath is null)
		{
			return false;
		}

		if (!IsDirectArrayOwner(sourcePath, scope))
		{
			return false;
		}

		return sourcePath.Root != destinationPath.Root;
	}

	/// <summary>
	/// Checks whether an index expression selects a resource element that moves during a dynamic transfer.
	/// </summary>
	private bool IsDynamicElementMove(IndexExpressionSyntax? indexExpression, SymbolTable scope)
	{
		if (indexExpression is null)
		{
			return false;
		}

		var elementType = ResolveType(indexExpression, scope);
		if (elementType is null)
		{
			return false;
		}

		return OwnershipTypeFacts.NeedsDestruction(elementType, context);
	}

	/// <summary>
	/// Resolves the identifier and array type of a non-constant dynamic array index destination.
	/// </summary>
	private (IdentifierExpressionSyntax ArrayIdentifier, ArrayTypeSymbol ArrayType)? ResolveDynamicArrayDestination(
		IndexExpressionSyntax indexExpression,
		SymbolTable scope)
	{
		if (indexExpression.Left is not IdentifierExpressionSyntax arrayIdentifier)
		{
			return null;
		}

		if (ResolveType(indexExpression.Left, scope) is not ArrayTypeSymbol array)
		{
			return null;
		}

		if (MovePathBuilder.TryGetConstantIndex(indexExpression.Index, out _))
		{
			return null;
		}

		return (arrayIdentifier, array);
	}

	/// <summary>
	/// Checks whether an assignment source reads from the same array root or an indexed element of it.
	/// </summary>
	private static bool SourceMayAliasDynamicArray(
		ExpressionSyntax source,
		MovePath? sourcePath,
		IdentifierExpressionSyntax arrayIdentifier)
	{
		if (sourcePath is not null && sourcePath.Root == arrayIdentifier.Name)
		{
			return true;
		}

		if (source is not IndexExpressionSyntax sourceIndex)
		{
			return false;
		}

		if (sourceIndex.Left is not IdentifierExpressionSyntax sourceArrayIdentifier)
		{
			return false;
		}

		return sourceArrayIdentifier.Name == arrayIdentifier.Name;
	}

	/// <summary>
	/// Checks whether a destination is a fixed-index element of a local fixed array whose slot state is tracked.
	/// </summary>
	private static bool IsTrackedFixedArrayElement(ExpressionSyntax destination, MovePath? destinationPath, SymbolTable scope)
	{
		if (destination is not IndexExpressionSyntax { Left: IdentifierExpressionSyntax arrayIdentifier })
		{
			return false;
		}

		if (destinationPath is not { Depth: 1 } path)
		{
			return false;
		}

		if (path.Root != arrayIdentifier.Name)
		{
			return false;
		}

		if (path.Steps[0].Kind != ProjectionStepKind.FixedIndex)
		{
			return false;
		}

		return scope.Lookup(arrayIdentifier.Name) is VariableSymbol
		{
			IsGlobal: false,
			Origin: OriginKind.Local,
			Type: ArrayTypeSymbol
		};
	}

	/// <summary>
	/// Selects the destination ownership state from the dynamic region, fixed-array flags, struct state, or path facts.
	/// </summary>
	private DestinationOwnershipState ResolveDestinationState(
		ExpressionSyntax destination,
		MovePath? destinationPath,
		TypeSymbol destinationType,
		DynamicDestinationRegion? destinationRegion,
		SymbolTable scope)
	{
		if (IsTrackedFixedArrayElement(destination, destinationPath, scope))
			return DestinationOwnershipState.Conditional;

		if (destinationRegion is not null)
			return DestinationOwnershipState.Conditional;

		if (destinationType is ArrayTypeSymbol && destinationPath is { Depth: 0 })
			return DestinationOwnershipState.Conditional;

		if (destinationPath is not null && HasTrackedStructState(destinationPath, scope))
			return ComputeTrackedStructDestinationState(destinationPath);

		return ComputeDestinationState(destinationPath);
	}

	/// <summary>
	/// Checks whether the destination type is a resource-owning union.
	/// </summary>
	private bool IsResourceOwningUnion(TypeSymbol type)
	{
		return type is UnionTypeSymbol union && OwnershipTypeFacts.IsResourceOwningUnion(union, context);
	}

	/// <summary>
	/// Updates state facts after recording an assignment, choosing array transfer, struct transfer, or complete replacement.
	/// </summary>
	private void UpdateDestinationStateAfterAssignment(
		BinaryExpressionSyntax assignment,
		MovePath destinationPath,
		TypeSymbol destinationType,
		MovePath? sourcePath,
		bool sourceIsMove,
		MovePathRelation relation,
		SymbolTable scope)
	{
		if (destinationType is ArrayTypeSymbol array && sourcePath is { Depth: 0 } && sourceIsMove)
		{
			TransferArrayFacts(sourcePath, destinationPath, array, scope);

			return;
		}

		if (sourcePath is not null)
		{
			if (CanTransferStructAssignment(assignment, sourcePath, destinationPath, destinationType, sourceIsMove, relation))
			{
				TransferStructFacts(sourcePath, destinationPath);

				return;
			}
		}

		UpdateInstalledDestinationState(assignment.Right, destinationPath, destinationType);
	}

	/// <summary>
	/// Checks whether an assignment between disjoint struct paths can transport logical field-state facts.
	/// </summary>
	private bool CanTransferStructAssignment(
		BinaryExpressionSyntax assignment,
		MovePath sourcePath,
		MovePath destinationPath,
		TypeSymbol destinationType,
		bool sourceIsMove,
		MovePathRelation relation)
	{
		if (!sourceIsMove)
		{
			return false;
		}

		if (relation != MovePathRelation.Disjoint)
		{
			return false;
		}

		if (destinationType is not StructTypeSymbol structType)
		{
			return false;
		}

		if (OwnershipStructStatePlan.GetFieldStateCount(structType, context) == 0)
		{
			return false;
		}

		if (sourcePath.ToFieldPathString() is null)
		{
			return false;
		}

		if (destinationPath.ToFieldPathString() is null)
		{
			return false;
		}

		if (!sourcePath.Equals(MovePathBuilder.TryBuild(assignment.Right)))
		{
			return false;
		}

		return destinationPath.Equals(MovePathBuilder.TryBuild(assignment.Left));
	}

	/// <summary>
	/// Installs a live whole destination value and clears stale descendant facts after a replacing assignment.
	/// </summary>
	private void UpdateInstalledDestinationState(
		ExpressionSyntax sourceExpression,
		MovePath destinationPath,
		TypeSymbol destinationType)
	{
		// Installing a complete value restores all of its owned descendants.
		var descendantPaths = _state.Keys
			.Where(destinationPath.IsStrictAncestorOf)
			.ToArray();

		foreach (var descendant in descendantPaths)
		{
			_state.Remove(descendant);
		}

		_state[destinationPath] = OwnershipState.Live;

		if (destinationType is ArrayTypeSymbol returnedArray)
		{
			if (IsDirectArrayResult(sourceExpression, returnedArray))
			{
				_arraysWithPotentiallyUnavailableElements.Add(destinationPath.Root);
			}
		}
	}

	/// <summary>
	/// Checks whether a struct move preserves the exact field path and can transport field-state facts.
	/// </summary>
	private bool CanTransferStructState(TypeSymbol destinationType, MovePath sourcePath, ExpressionSyntax initializer)
	{
		if (destinationType is not StructTypeSymbol structType)
		{
			return false;
		}

		if (OwnershipStructStatePlan.GetFieldStateCount(structType, context) == 0)
		{
			return false;
		}

		if (!sourcePath.Equals(MovePathBuilder.TryBuild(initializer)))
		{
			return false;
		}

		return sourcePath.ToFieldPathString() is not null;
	}

	/// <summary>
	/// Returns the owned dynamic index argument when a delegate call would receive it, so the unsupported transfer can be reported.
	/// </summary>
	private IndexExpressionSyntax? FindOwnedDelegateIndexArgument(
		CallExpressionSyntax call,
		ExpressionSyntax argument,
		SymbolTable scope)
	{
		if (!context.Facts.DelegateCalls.ContainsKey(call))
		{
			return null;
		}

		if (argument is not IndexExpressionSyntax delegateIndex)
		{
			return null;
		}

		var elementType = ResolveType(delegateIndex, scope);
		if (elementType is null)
		{
			return null;
		}

		return OwnershipTypeFacts.NeedsDestruction(elementType, context) ? delegateIndex : null;
	}

	/// <summary>
	/// Checks whether an argument dereferences a pointer whose pointee owns resources.
	/// </summary>
	private bool IsOwnedPointerDereference(ExpressionSyntax argument, SymbolTable scope)
	{
		if (argument is not UnaryExpressionSyntax { Operator: "*" })
		{
			return false;
		}

		var pointeeType = ResolveType(argument, scope);
		if (pointeeType is null)
		{
			return false;
		}

		return OwnershipTypeFacts.NeedsDestruction(pointeeType, context);
	}

	/// <summary>
	/// Returns the dynamic index argument when a by-value call passes an owned array element whose transfer must be recorded.
	/// </summary>
	private IndexExpressionSyntax? FindOwnedDynamicIndexArgument(
		ExpressionSyntax argument,
		bool isByValue,
		MovePath? path,
		SymbolTable scope)
	{
		if (!isByValue || path is not null)
		{
			return null;
		}

		if (argument is not IndexExpressionSyntax indexExpression)
		{
			return null;
		}

		var elementType = ResolveType(indexExpression, scope);
		if (elementType is null)
		{
			return null;
		}

		return OwnershipTypeFacts.NeedsDestruction(elementType, context) ? indexExpression : null;
	}

	/// <summary>
	/// Checks whether an immutable field path has a graph fact that does not record the declaration as moved.
	/// </summary>
	private bool IsUnmovedGraphFactPath(MovePath path)
	{
		if (GraphFacts is null)
		{
			return false;
		}

		if (path.ToFieldPathString() is not null)
		{
			return false;
		}

		if (!_declarationSpans.TryGetValue(path.Root, out var declarationSpan))
		{
			return false;
		}

		return !GraphFacts.IsMovedAt(declarationSpan);
	}

	/// <summary>
	/// Reports that an indexed array element access lacks a dominating IsLive proof for its runtime slot.
	/// </summary>
	private void ReportUnprovenElementAccess(
		IndexExpressionSyntax indexExpression,
		string arrayName,
		string indexKey)
	{
		var message = $"Cannot access element '{arrayName}[{indexKey}]': its liveness is not proven by an IsLive true branch.";
		Report(indexExpression, message, DiagnosticIds.InactiveArrayElementAccess);
	}

	/// <summary>
	/// Reports that a consume would move a value out of an aggregate whose destructor owns its children.
	/// </summary>
	private void ReportDestructorAggregateMove(SyntaxNode node, MovePath? path)
	{
		var message = $"Cannot move '{path}' out of an aggregate with a user-defined destructor.";
		Report(node, message, DiagnosticIds.PartialMoveFromDestructorAggregate);
	}

	/// <summary>
	/// Reports an overlap diagnostic for a self-move or ancestor-descendant move.
	/// </summary>
	private void ReportOverlap(BinaryExpressionSyntax assignment, MovePathRelation relation)
	{
		if (relation == MovePathRelation.Identical)
		{
			var message = "A resource value cannot be moved into itself.";
			Report(assignment, message, DiagnosticIds.SelfMoveAssignment);
		}
		else if (relation == MovePathRelation.AncestorDescendantOverlap)
		{
			var message = "A resource value cannot be moved into an overlapping part of itself.";
			Report(assignment, message, DiagnosticIds.OverlappingMoveAssignment);
		}
	}

	/// <summary>
	/// Reports a diagnostic at the span of a syntax node for the current compilation unit.
	/// </summary>
	private void Report(SyntaxNode node, string message, string diagnosticId)
	{
		var unit = context.CurrentUnit;
		if (unit is null)
			return;

		context.Diagnostics.Report(context.FileContexts[unit], node.Span, message, diagnosticId);
	}
}
