using System.Runtime.CompilerServices;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Flow-sensitive definite-assignment analysis. It walks each function body as a control-flow
/// graph, joining the "definitely assigned" projection set at merge points (if/else, switch,
/// ternary, lazy operators and loop backedges) so that a read is only accepted when every path
/// reaching it has initialized the accessed storage. Projections (struct fields and constant array
/// elements) are tracked with <see cref="MovePath"/> identities shared with the ownership pass.
/// </summary>
internal sealed class DefiniteAssignmentAnalyzer(BindingContext? context)
{
	/// <summary>
	/// Declares the must-assignment domain and its revision binding.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"definite-assignment",
		"Assigned MovePath and graph-fact predicates",
		"Must-intersection over definitely assigned facts",
		"No definitely assigned paths",
		"All tracked storage assumed assigned by conservative invalidation",
		"Intersection of facts valid on every reachable predecessor",
		"Verified MIR ownership-flow graph facts",
		"Drop assignment facts on unknown writes, moves and policy revisions",
		"FlowAnalysisPass and ownership consumers",
		"definite-assignment.v1");

	private BindingContext Context => context ?? throw new InvalidOperationException("Closed body analysis cannot read the binder.");
	private IReadOnlyDictionary<VariableDeclarationSyntax, VariableSymbol>? _closedVariables;
	private string? _closedFile;
	private IReadOnlyDictionary<string, TypeSymbol>? _closedResolvedTypes;
	private IReadOnlyDictionary<string, VariableSymbol?>? _closedGlobals;
	private QueryContext? _closedQuery;
	private IMirOwnershipFlowFacts? _graphFacts;
	private IReadOnlyDictionary<LambdaExpressionSyntax, IReadOnlyList<TypeSymbol>>? _closedLambdas;

	// Maps a live 'ref'/'refvar' local name to the move path of the storage it references, so
	// assignments to the reference project onto the underlying owner's path.
	private readonly Dictionary<string, MovePath> _referenceProvenance = [];

	// Guards against reporting the same source location twice when a desugared compound
	// assignment re-walks a shared l-value node.
	private readonly HashSet<(int Start, int End)> _reportedSpans = [];

	// Separate from the DA guard: an inactive-variant read is a different diagnostic and must
	// not be suppressed just because DA already reported an availability problem at that span.
	private readonly HashSet<(int Start, int End)> _reportedVariantSpans = [];

	// Innermost breakable/continuable constructs, used to route break/continue edge states.
	private readonly List<FlowFrameBase> _frames = [];
	private readonly List<QueryDiagnostic> _diagnostics = [];
	private readonly ConditionalWeakTable<SymbolTable, object> _scopeIdentities = new();
	private IReadOnlyDictionary<CallExpressionSyntax, CallFlowPlan> _callPlans = new Dictionary<CallExpressionSyntax, CallFlowPlan>();

	/// <summary>
	/// Analyzes a concrete function body, seeding its local scope with initialized parameters.
	/// </summary>
	public BodyFlowAnalysisResult Analyze(FunctionDeclarationSyntax func, IMirOwnershipFlowFacts? graphFacts)
	{
		if (context is not null && func.HasBody)
		{
			graphFacts = BindingOwnershipFlowFactsSource.RequireVerifiedFacts(
				context, func, "Definite assignment analysis", graphFacts);
		}

		return Analyze(func, allowReuse: true, graphFacts);
	}

	/// <summary>
	/// Runs the original binder-local adapter for a differential check against
	/// the immutable body adapter. Both paths share the same flow solver.
	/// </summary>
	internal BodyFlowAnalysisResult AnalyzeRevisionLocal(FunctionDeclarationSyntax func)
	{
		return Analyze(func, allowReuse: false, graphFacts: null);
	}

	private BodyFlowAnalysisResult Analyze(FunctionDeclarationSyntax func, bool allowReuse, IMirOwnershipFlowFacts? graphFacts)
	{
		if (!func.HasBody)
			return Stamp(new BodyFlowAnalysisResult([], []), func, graphFacts);

		_graphFacts = graphFacts;

		using var reads = Context.SemanticQueries.BeginReadCapture();
		if (allowReuse && ClosedBodyFlowQueries.TryAnalyze(Context, func, out var closed))
			return Stamp(new BodyFlowAnalysisResult(closed.Diagnostics, reads.Complete()), func, graphFacts);

		_diagnostics.Clear();
		_referenceProvenance.Clear();
		_reportedSpans.Clear();
		_reportedVariantSpans.Clear();
		_frames.Clear();
		_callPlans = BodyFlowQueries.Prepare(Context, func.Body!);

		var scope = new SymbolTable(Context.Globals);

		// Template bodies reference their own type parameters; resolve them as placeholders so
		// flow analysis can inspect concrete union operations without reporting bogus unknown types.
		if (func.GenericParameters.Count > 0)
			Context.PushGenericScope("Function", func.Name, func.GenericParameters);

		try
		{
			// Parameters are initialized on function entry.
			foreach (var param in func.Parameters)
			{
				var type = Context.ResolveType(param.Type);
				if (type != null)
					scope.Declare(new VariableSymbol(param.Name, type, false) { IsInitialized = true, Origin = OriginKind.Parameter });
			}

			AnalyzeBlock(func.Body, scope, new State());
			return Stamp(new BodyFlowAnalysisResult(Array.AsReadOnly(_diagnostics.ToArray()), reads.Complete()), func, graphFacts);
		}
		finally
		{
			if (func.GenericParameters.Count > 0)
				Context.PopGenericScope();

			_callPlans = new Dictionary<CallExpressionSyntax, CallFlowPlan>();
			_diagnostics.Clear();
		}
	}

	/// <summary>
	/// Binds completed flow facts to the exact HIR body instance, policy
	/// revision, and optional verified MIR graph revision that produced them.
	/// </summary>
	private BodyFlowAnalysisResult Stamp(BodyFlowAnalysisResult result, FunctionDeclarationSyntax function, IMirOwnershipFlowFacts? graphFacts)
	{
		if (context is null)
		{
			return result with { PolicyRevision = graphFacts?.PolicyRevision };
		}

		return result with
		{
			BodyInstance = context.GetCurrentHirBodyInstance(function),
			PolicyRevision = graphFacts?.PolicyRevision,
			GraphRevision = graphFacts?.Revision
		};
	}

	/// <summary>
	/// Runs the same solver on a reconstructed body with captured bindings. Every
	/// symbol belongs to this computation and no binder is available.
	/// </summary>
	internal static void AnalyzeClosed(QueryContext query, BlockStatementSyntax body, SymbolTable scope,
		IReadOnlyDictionary<VariableDeclarationSyntax, VariableSymbol> variables, IReadOnlyDictionary<CallExpressionSyntax, CallFlowPlan> calls,
		IReadOnlyDictionary<string, TypeSymbol> resolvedTypes, IReadOnlyDictionary<string, VariableSymbol?> globals,
		IReadOnlyDictionary<LambdaExpressionSyntax, IReadOnlyList<TypeSymbol>> lambdas, string filePath)
	{
		var analyzer = new DefiniteAssignmentAnalyzer(null)
		{
			_closedVariables = variables,
			_callPlans = calls,
			_closedResolvedTypes = resolvedTypes,
			_closedGlobals = globals,
			_closedLambdas = lambdas,
			_closedFile = filePath,
			_closedQuery = query
		};
		analyzer.AnalyzeBlock(body, scope, new State());
		foreach (var diagnostic in analyzer._diagnostics)
		{
			query.Report(diagnostic);
		}

		if (analyzer._diagnostics.Count != 0)
			query.SetStatus(QueryResultStatus.SemanticError);
	}

	// Statement flow

	/// <summary>
	/// Analyzes the statements of a block sequentially. Returns the outgoing state, or <c>null</c>
	/// when the block cannot fall through (e.g. it ends in a return).
	/// </summary>
	private State? AnalyzeBlock(BlockStatementSyntax? block, SymbolTable scope, State state)
	{
		if (block is null)
			return state;

		State? current = state;
		foreach (var stmt in block.Statements)
		{
			if (current is null)
				break;
			current = AnalyzeStatement(stmt, scope, current);
		}

		return current;
	}

	private State? AnalyzeStatement(SyntaxNode stmt, SymbolTable scope, State state)
	{
		_closedQuery?.CheckCancellation();
		switch (stmt)
		{
			case VariableDeclarationSyntax v:
				return AnalyzeDeclaration(v, scope, state);

			case ExpressionStatementSyntax e:
				return AnalyzeExpression(e.Expression, scope, state);

			case IfStatementSyntax i:
				return AnalyzeIf(i, scope, state);

			case WhileStatementSyntax w:
				return AnalyzeWhile(w, scope, state);

			case ForStatementSyntax f:
				return AnalyzeFor(f, scope, state);

			case ForEachStatementSyntax fe:
				return AnalyzeForEach(fe, scope, state);

			case SwitchStatementSyntax s:
				return AnalyzeSwitch(s, scope, state);

			case BlockStatementSyntax b:
				return AnalyzeBlock(b, new SymbolTable(scope), state);

			case TryStatementSyntax attempt:
				return AnalyzeTry(attempt, scope, state);

			case LabeledBlockStatementSyntax lb:
				return AnalyzeLabeledBlock(lb, scope, state);

			case UnsafeBlockStatementSyntax ub:
				return AnalyzeBlock(ub.Body, new SymbolTable(scope), state);

			case ReturnStatementSyntax r:
				if (r.Expression != null)
					AnalyzeExpression(r.Expression, scope, state);
				return null;

			case BreakStatementSyntax jump:
				RegisterBreak(state, jump.TargetLabel);
				return null;

			case ContinueStatementSyntax jump:
				RegisterContinue(state, jump.Label);
				return null;

			// Deferred and try/catch bodies run on edges that this pass does not model; their
			// effects are conservatively ignored so they neither hide nor invent assignments.
			case DeferStatementSyntax:
				return state;

			default:
				return state;
		}
	}

	/// <summary>
	/// Analyzes the source try, catches, and finally conservatively. Error
	/// edges may enter any catch from the entry state, while the normal exit
	/// joins the success region with every handler's completion.
	/// </summary>
	private State? AnalyzeTry(TryStatementSyntax attempt, SymbolTable scope, State entry)
	{
		var body = AnalyzeBlock(attempt.Body, new SymbolTable(scope), entry);
		State? outgoing = body;
		foreach (var clause in attempt.CatchClauses)
		{
			var handler = AnalyzeBlock(clause.Body, new SymbolTable(scope), entry);
			outgoing = Join(outgoing, handler);
		}

		var plan = Context?.GetTryPlan(attempt);
		if (plan is not null && HasUnmatchedSelectedError(plan))
		{
			outgoing = Join(outgoing, entry);
		}

		if (outgoing is not null && attempt.FinallyBody is { } finallyBody)
		{
			outgoing = AnalyzeBlock(finallyBody, new SymbolTable(scope), outgoing);
		}

		return outgoing;
	}

	/// <summary>
	/// Reports whether a checked try can leave through an error alternative
	/// that no catch clause fully covers.
	/// </summary>
	private bool HasUnmatchedSelectedError(HirTryPlan plan)
	{
		if (plan.Catches.Any(pattern => pattern.Error is null))
		{
			return false;
		}

		foreach (var alternative in plan.ErrorAlternatives)
		{
			if (!IsErrorFullyCovered(plan, alternative))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// A typed catch covers every alternative variant of one error type, while
	/// variant picks cover only the variants they name.
	/// </summary>
	private bool IsErrorFullyCovered(HirTryPlan plan, TypeIdentity alternative)
	{
		var catches = plan.Catches.Where(pattern => pattern.Error == alternative).ToArray();
		if (catches.Any(pattern => pattern.VariantOrdinal is null))
		{
			return true;
		}

		if (Context?.ResolveTypeIdentity(alternative) is not EnumTypeSymbol enumType)
		{
			return false;
		}

		for (var ordinal = 0; ordinal < enumType.Variants.Count; ordinal++)
		{
			if (!catches.Any(pattern => pattern.VariantOrdinal == ordinal))
			{
				return false;
			}
		}

		return true;
	}

	private State? AnalyzeDeclaration(VariableDeclarationSyntax v, SymbolTable scope, State state)
	{
		var variables = _closedVariables ?? Context.VariableSymbols;
		if (!variables.TryGetValue(v, out var symbol))
		{
			if (v.Initializer != null)
				state = AnalyzeExpression(v.Initializer, scope, state);
			return state;
		}

		scope.Declare(symbol);

		if (_graphFacts is not null && _graphFacts.IsMovedAt(v.Span) && v.Initializer is not null)
		{
			// A verified MIR graph that observed a move leaves the empty local
			// storage available only for reinitialization; do not re-infer a
			// different move state from syntax alone.
			state = AnalyzeExpression(v.Initializer, scope, state);
			return state;
		}

		var declaresReference = v.Type is "ref" or "refvar"
			|| (v.Type is { } typeName
				&& (typeName.StartsWith("refvar ", StringComparison.Ordinal)
					|| typeName.StartsWith("ref ", StringComparison.Ordinal)));

		if (v.Initializer is null)
			return state;

		state = AnalyzeExpression(v.Initializer, scope, state);

		if (declaresReference)
		{
			// Acquiring a reference does not initialize the referent (§15.1); it only records
			// where later writes through the reference should project.
			if (ResolveMovePath(v.Initializer) is { } target)
				_referenceProvenance[symbol.Name] = target;
			return state;
		}

		var path = new MovePath(symbol.Name);
		state = AddAssigned(state, path);

		// A tagged union is initialized when one variant is written. Track that variant here;
		// DA intentionally treats the root as a single unit and does not imply any per-variant fact.
		return ApplyWholeUnionValue(state, path, v.Initializer, scope);
	}

	private State? AnalyzeIf(IfStatementSyntax i, SymbolTable scope, State state)
	{
		var (thenIn, elseIn) = AnalyzeCondition(i.Condition, scope, state);

		var thenOut = thenIn != null ? AnalyzeStatement(i.ThenStatement, scope, thenIn) : null;
		var elseOut = i.ElseClause != null
			? (elseIn != null ? AnalyzeStatement(i.ElseClause.Body, scope, elseIn) : null)
			: elseIn;

		return Join(thenOut, elseOut);
	}

	/// <summary>
	/// A labeled block is a break target, but not an unlabeled break or
	/// continue target. Its normal completion and explicit exits meet here.
	/// </summary>
	private State? AnalyzeLabeledBlock(LabeledBlockStatementSyntax block, SymbolTable scope, State state)
	{
		var frame = new BlockFrame(block.Label);
		_frames.Add(frame);
		var fallthrough = AnalyzeBlock(block.Body, new SymbolTable(scope), state);
		_frames.RemoveAt(_frames.Count - 1);
		return Join(fallthrough, JoinAll(frame.Breaks));
	}

	private State? AnalyzeWhile(WhileStatementSyntax w, SymbolTable scope, State state)
	{
		var current = state;
		var allBreaks = new List<State?>();
		State? exitIn = null;
		for (var iteration = 0; iteration < 256; iteration++)
		{
			var (bodyIn, candidateExit) = AnalyzeCondition(w.Condition, scope, current);
			var frame = new LoopFrame(w.Label);
			_frames.Add(frame);
			State? bodyOut = null;
			if (bodyIn != null)
				bodyOut = AnalyzeStatement(w.Body, new SymbolTable(scope), bodyIn);
			_frames.RemoveAt(_frames.Count - 1);
			allBreaks.AddRange(frame.Breaks);
			var backed = Join(bodyOut, JoinAll(frame.Continues));
			var expanded = Join(current, backed) ?? current;
			exitIn = candidateExit;
			if (expanded.Assigned.SetEquals(current.Assigned)
				&& SameVariants(expanded.ActiveVariants, current.ActiveVariants))
			{
				current = expanded;
				break;
			}

			current = expanded;
		}

		// Zero-iteration exit plus every 'break' edge. Active-variant
		// facts are invalidated because a backedge may change a tag.
		if (exitIn != null)
			exitIn = InvalidateFactsWrittenIn(w.Body, exitIn);
		var breaks = allBreaks.Where(candidate => candidate != null)
			.Select(candidate => InvalidateFactsWrittenIn(w.Body, candidate!));
		return Join(exitIn, JoinAll(breaks));
	}

	private State? AnalyzeFor(ForStatementSyntax f, SymbolTable scope, State state)
	{
		var loopScope = new SymbolTable(scope);
		var afterInit = AnalyzeStatement(f.Initializer, loopScope, state) ?? state;
		var current = afterInit;
		var allBreaks = new List<State?>();
		State? exitIn = null;
		for (var iteration = 0; iteration < 256; iteration++)
		{
			var (bodyIn, candidateExit) = AnalyzeCondition(f.Condition, loopScope, current);
			var frame = new LoopFrame(f.Label);
			_frames.Add(frame);
			State? bodyOut = null;
			if (bodyIn != null)
				bodyOut = AnalyzeStatement(f.Body, new SymbolTable(loopScope), bodyIn);
			var contIn = Join(bodyOut, JoinAll(frame.Continues));
			_frames.RemoveAt(_frames.Count - 1);
			allBreaks.AddRange(frame.Breaks);
			var incrementOut = contIn is null ? null : AnalyzeExpression(f.Increment, loopScope, contIn);
			var expanded = Join(current, incrementOut) ?? current;
			exitIn = candidateExit;
			if (expanded.Assigned.SetEquals(current.Assigned)
				&& SameVariants(expanded.ActiveVariants, current.ActiveVariants))
			{
				current = expanded;
				break;
			}

			current = expanded;
		}

		if (exitIn != null)
		{
			exitIn = InvalidateFactsWrittenIn(f.Body, exitIn);
			exitIn = InvalidateFactsWrittenIn(f.Increment, exitIn);
		}

		var breaks = allBreaks.Where(candidate => candidate != null)
			.Select(candidate => InvalidateFactsWrittenIn(f.Increment,
				InvalidateFactsWrittenIn(f.Body, candidate!)));
		return Join(exitIn, JoinAll(breaks));
	}

	private State? AnalyzeForEach(ForEachStatementSyntax fe, SymbolTable scope, State state)
	{
		var entry = AnalyzeExpression(fe.Collection, scope, state);
		var current = entry;
		var allBreaks = new List<State?>();
		var itemTypeName = fe.ItemBindingTypeName ?? fe.ItemTypeName ?? string.Empty;
		var itemType = ResolveNamedType(itemTypeName) ?? TypeSymbol.Int;
		for (var iteration = 0; iteration < 256; iteration++)
		{
			var bodyScope = new SymbolTable(scope);
			bodyScope.Declare(new VariableSymbol(fe.ItemName, itemType, isMutable: false) { IsInitialized = true });
			var frame = new LoopFrame(fe.Label);
			_frames.Add(frame);
			var bodyOut = AnalyzeBlock(fe.Body, bodyScope, current);
			_frames.RemoveAt(_frames.Count - 1);
			allBreaks.AddRange(frame.Breaks);
			var backed = Join(bodyOut, JoinAll(frame.Continues));
			var expanded = Join(current, backed) ?? current;
			if (expanded.Assigned.SetEquals(current.Assigned)
				&& SameVariants(expanded.ActiveVariants, current.ActiveVariants))
			{
				current = expanded;
				break;
			}

			current = expanded;
		}

		var exit = InvalidateFactsWrittenIn(fe.Body, current);
		var breaks = allBreaks.Where(candidate => candidate != null)
			.Select(candidate => InvalidateFactsWrittenIn(fe.Body, candidate!));
		return Join(exit, JoinAll(breaks));
	}

	private static bool SameVariants(IReadOnlyDictionary<MovePath, string> left,
		IReadOnlyDictionary<MovePath, string> right)
	{
		if (left.Count != right.Count)
		{
			return false;
		}

		foreach (var pair in left)
		{
			if (!right.TryGetValue(pair.Key, out var value) || value != pair.Value)
			{
				return false;
			}
		}

		return true;
	}

	private State? AnalyzeSwitch(SwitchStatementSyntax s, SymbolTable scope, State state)
	{
		var afterExpr = AnalyzeExpression(s.Expression, scope, state);
		var switchUnion = GetTaggedUnionType(s.Expression, scope);
		var switchPath = switchUnion is not null ? ResolveMovePath(s.Expression) : null;

		var frame = new SwitchFrame();
		_frames.Add(frame);
		var exits = new List<State?>();
		foreach (var @case in s.Cases)
		{
			var caseScope = new SymbolTable(scope);
			if (@case.VariableName != null)
			{
				var variantType = ResolveCaseVariableType(@case, s, scope) ?? TypeSymbol.Int;
				caseScope.Declare(new VariableSymbol(@case.VariableName, variantType, isMutable: false) { IsInitialized = true });
			}

			// Reuse the branch fact that pattern matching already establishes. A case that
			// contradicts an already-proven fact is unreachable, so it must not overwrite that
			// fact; this keeps a known variant stable across an exhaustive switch.
			var caseState = afterExpr;
			if (switchPath is not null)
			{
				var known = afterExpr.ActiveVariants.TryGetValue(switchPath, out var existing) ? existing : null;
				if (known is not null && known != @case.VariantName)
				{
					caseState = afterExpr;
				}
				else if (GetMemberType(switchUnion, @case.VariantName) is not null)
				{
					caseState = SetActiveVariant(afterExpr, switchPath, @case.VariantName);
				}
				else
				{
					caseState = ClearActiveVariant(afterExpr, switchPath);
				}
			}

			var bodyOut = AnalyzeBlock(new BlockStatementSyntax(@case.Span, @case.Body), caseScope, caseState);
			if (bodyOut != null)
				exits.Add(bodyOut);
		}

		_frames.RemoveAt(_frames.Count - 1);

		exits.AddRange(frame.Breaks);
		if (!IsExhaustive(s, scope))
			exits.Add(afterExpr);

		return JoinAll(exits);
	}

	// Expressions

	private State AnalyzeExpression(ExpressionSyntax expr, SymbolTable scope, State state)
	{
		_closedQuery?.CheckCancellation();
		switch (expr)
		{
			case IdentifierExpressionSyntax id:
				CheckIdentifierRead(id, scope, state);
				return state;

			case BinaryExpressionSyntax { Operator: "=" } assign:
				return AnalyzeAssignment(assign, scope, state);

			case BinaryExpressionSyntax { Operator: "&&" or "||" } lazy:
				{
					var (t, f) = AnalyzeCondition(lazy, scope, state);
					return Join(t, f) ?? state;
				}

			case BinaryExpressionSyntax bin:
				state = AnalyzeExpression(bin.Left, scope, state);
				return AnalyzeExpression(bin.Right, scope, state);

			case MemberAccessExpressionSyntax m:
				{
					// Every dotted projection is a potential payload read, including nested projections
					// (x.A.Field) and reads hidden in operands of other expressions. This check is kept
					// separate from DA's availability check so an uninitialized root keeps its own error.
					CheckUnionVariantReads(m, scope, state);
					return AnalyzeMemberRead(m, scope, state);
				}

			case IndexExpressionSyntax idx:
				return AnalyzeIndexRead(idx, scope, state);

			case CallExpressionSyntax call:
				return AnalyzeCall(call, scope, state);

			case UnaryExpressionSyntax u:
				return AnalyzeUnary(u, scope, state);

			case BorrowExpressionSyntax b:
				// A borrow of a union payload exposes its storage even when it does not load a
				// value, so it is guarded like a read.
				AnalyzeLValueAddress(b.Expression, scope, state, isVariantSelectionTarget: false);
				return state;

			case TernaryExpressionSyntax tern:
				{
					var (t, f) = AnalyzeCondition(tern.Condition, scope, state);
					var thenOut = t != null ? AnalyzeExpression(tern.ThenExpression, scope, t) : null;
					var elseOut = f != null ? AnalyzeExpression(tern.ElseExpression, scope, f) : null;
					return Join(thenOut, elseOut) ?? state;
				}

			case CoalesceExpressionSyntax co:
				{
					var afterLeft = AnalyzeExpression(co.Left, scope, state);
					var afterRight = AnalyzeExpression(co.Right, scope, afterLeft);
					return Join(afterLeft, afterRight) ?? afterLeft;
				}

			case OptionalChainExpressionSyntax oc:
				return AnalyzeOptionalChain(oc, scope, state);

			case IsPatternExpressionSyntax ip:
				{
					var (t, f) = AnalyzeCondition(ip, scope, state);
					return Join(t, f) ?? state;
				}

			case StructInitializationExpressionSyntax si:
				foreach (var init in si.Initializers)
					state = AnalyzeExpression(init.Expression, scope, state);
				return state;

			case ParenthesizedStructInitializerExpressionSyntax psi:
				foreach (var init in psi.Initializers)
					state = AnalyzeExpression(init.Expression, scope, state);
				return state;

			case ArrayInitializationExpressionSyntax ai:
				foreach (var element in ai.Elements)
					state = AnalyzeExpression(element, scope, state);
				return state;

			case ArrayReplicationExpressionSyntax ar:
				state = AnalyzeExpression(ar.Value, scope, state);
				return AnalyzeExpression(ar.Count, scope, state);

			case HeapAllocationExpressionSyntax ha:
				return AnalyzeExpression(ha.Expression, scope, state);

			case HeapArrayAllocationExpressionSyntax haa:
				return AnalyzeExpression(haa.CountExpression, scope, state);

			case InterpolatedStringExpressionSyntax it:
				foreach (var segment in it.Segments)
					if (segment.Expression != null)
						state = AnalyzeExpression(segment.Expression, scope, state);
				return state;

			case CatchExpressionSyntax ce:
				state = AnalyzeExpression(ce.Operand, scope, state);
				if (ce.Fallback != null)
					state = AnalyzeExpression(ce.Fallback, scope, state);
				return state;

			case AsmExpressionSyntax asm:
				foreach (var operand in asm.Operands)
					if (!operand.IsOutput)
						state = AnalyzeExpression(operand.Expression, scope, state);
				return state;

			case LambdaExpressionSyntax lambda:
				AnalyzeLambda(lambda, scope, state);
				return state;

			// nameof/typeof/sizeof/alignof/offsetof name symbols rather than values.
			default:
				return state;
		}
	}

	/// <summary>
	/// Analyzes a lambda body on its own flow edge. Captured storage keeps its definite
	/// assignment but no active-variant facts proved at the definition site: the body can run
	/// later, after a tag-changing write through an alias.
	/// </summary>
	private void AnalyzeLambda(LambdaExpressionSyntax lambda, SymbolTable scope, State state)
	{
		var lambdaScope = new SymbolTable(scope);
		var delegateType = _closedLambdas is null && Context.Facts.Lambdas.TryGetValue(lambda, out var binding) ? binding.Delegate : null;
		var closedParameters = _closedLambdas is { } lambdas ? lambdas[lambda] : null;

		for (var i = 0; i < lambda.Parameters.Count; i++)
		{
			var param = lambda.Parameters[i];
			var type = closedParameters is not null
				? closedParameters[i]
				: ResolveLambdaParameterType(delegateType, param, i);

			if (type is not null)
			{
				lambdaScope.Declare(new VariableSymbol(param.Name, type, false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter
				});
			}
		}

		// Copy the assigned set so lambda-local declarations do not flow back to the enclosing
		// function, and drop every active-variant fact that might be invalidated before invocation.
		var lambdaState = new State([.. state.Assigned], []);
		if (lambda.BodyKind == LambdaBodyKind.Expression && lambda.ExpressionBody is { } bodyExpr)
		{
			AnalyzeExpression(bodyExpr, lambdaScope, lambdaState);
		}
		else if (lambda.BlockBody is { } bodyBlock)
		{
			AnalyzeBlock(bodyBlock, lambdaScope, lambdaState);
		}
	}

	/// <summary>
	/// Resolves the parameter of a binder-local lambda when no captured signature
	/// is available. Closed execution supplies the already bound parameter types.
	/// </summary>
	private TypeSymbol? ResolveLambdaParameterType(DelegateTypeSymbol? delegateType, LambdaParameterSyntax parameter, int index)
	{
		if (delegateType is not null && index < delegateType.Parameters.Count)
			return delegateType.Parameters[index].Type;

		return parameter.ExplicitType is not null ? Context.ResolveType(parameter.ExplicitType) : null;
	}

	private State AnalyzeUnary(UnaryExpressionSyntax u, SymbolTable scope, State state)
	{
		switch (u.Operator)
		{
			// Read-modify-write: the operand's old value is read, then it is definitely assigned.
			case "++_prefix" or "--_prefix" or "++_postfix" or "--_postfix":
				state = AnalyzeExpression(u.Operand, scope, state);
				return MarkAssigned(u.Operand, scope, state) ?? state;

			case "!":
				{
					var (t, f) = AnalyzeCondition(u, scope, state);
					return Join(t, f) ?? state;
				}

			case "&":
				// A reference to a union payload exposes its storage, so it is a read of that
				// variant even though no value is loaded here.
				AnalyzeLValueAddress(u.Operand, scope, state, isVariantSelectionTarget: false);
				return state;

			case "*":
				// The pointer is read; the pointee is untracked storage.
				return AnalyzeExpression(u.Operand, scope, state);

			default:
				// Cast "(T)" and arithmetic unary operators evaluate their operand.
				return AnalyzeExpression(u.Operand, scope, state);
		}
	}

	private State AnalyzeMemberRead(MemberAccessExpressionSyntax m, SymbolTable scope, State state)
	{
		var path = ResolveMovePath(m);
		var type = path != null ? ResolvePathType(path, scope) : null;

		// A stable path projects directly onto a tracked storage location; its sub-expressions are
		// pure address arithmetic and carry no reads of their own.
		if (path != null && type != null)
		{
			if (!IsRootInitialized(path.Root, scope) && !IsDefinitelyAssigned(path, type, state))
				ReportUninitialized(m.Span, path);
			return state;
		}

		return AnalyzeExpression(m.Expression, scope, state);
	}

	private State AnalyzeIndexRead(IndexExpressionSyntax idx, SymbolTable scope, State state)
	{
		if (MovePathBuilder.TryGetConstantIndex(idx.Index, out _))
		{
			var path = ResolveMovePath(idx);
			var type = path != null ? ResolvePathType(path, scope) : null;
			if (path != null && type != null)
			{
				if (!IsRootInitialized(path.Root, scope) && !IsDefinitelyAssigned(path, type, state))
					ReportUninitialized(idx.Span, path);
				return state;
			}
		}

		// Dynamic index: the accessed element cannot be identified, so element-level definite
		// assignment is not enforced. The index expression is still read; the base of the access
		// only has its address computed.
		AnalyzeLValueAddress(idx.Left, scope, state);
		return AnalyzeExpression(idx.Index, scope, state);
	}

	private State AnalyzeCall(CallExpressionSyntax call, SymbolTable scope, State state)
	{
		// A dotted value receiver is an expression read before the call arguments. The syntax stores
		// the callee path in FunctionName, so inspect its root separately from the argument list.
		CheckDottedReceiverRead(call, scope, state);

		// A synthetic node not exposed by the syntax traversal still uses the
		// same flow-plan authority, never an independent classification rule.
		var plan = _callPlans.TryGetValue(call, out var captured)
			? captured
			: BodyFlowQueries.GetCallPlan(Context, call);

		var arguments = context?.GetEffectiveCallArguments(call) ?? call.Arguments;
		for (var i = 0; i < arguments.Count; i++)
		{
			var argument = arguments[i];
			var mutableReference = plan.IsMutableReference(i);

			if (mutableReference)
			{
				// A mutable reference argument is an address, not a value read. It is also not
				// treated as initializing the source: callees never make a local definite.
				AnalyzeLValueAddress(argument, scope, state, isVariantSelectionTarget: false);
				if (ResolveMovePath(argument) is { } mutablePath)
				{
					state = InvalidateActiveFacts(state, mutablePath);
				}
			}
			else
			{
				state = AnalyzeExpression(argument, scope, state);
			}
		}

		// A callee may also mutate any global union storage; locals passed by value cannot be
		// changed by the call and keep their proven facts.
		return InvalidateGlobalActiveFacts(state, scope);
	}

	/// <summary>
	/// Checks the root of a dotted call receiver for an uninitialized local read. Type-qualified
	/// and synthetic callee paths have no lexical variable root and are left untouched.
	/// </summary>
	private void CheckDottedReceiverRead(CallExpressionSyntax call, SymbolTable scope, State state)
	{
		var separator = call.FunctionName.LastIndexOf('.');
		if (separator <= 0)
			return;

		var receiver = call.FunctionName[..separator];
		var rootSeparator = receiver.IndexOf('.');
		var root = rootSeparator < 0 ? receiver : receiver[..rootSeparator];
		var symbol = ReadScopeVariable(scope, root, out var facts);
		if (symbol is null || facts is null || facts.IsInitialized || facts.IsGlobal)
			return;

		// The canonical Formatter sink writes through the receiver instead of reading its stored
		// state, so an uninitialized Formatter value remains a valid destination.
		if (IsFormatterWrite(call, separator, symbol))
			return;

		// Fixed-size array declarations allocate their storage without an initializer; individual
		// element availability is tracked separately from the array variable itself.
		if (symbol.Type is ArrayTypeSymbol)
			return;

		var path = new MovePath(root);
		if (IsDefinitelyAssigned(path, symbol.Type, state))
			return;

		var length = Math.Min(root.Length, call.Span.Length);
		ReportUninitialized(new TextSpan(call.Span.Start, length), path);
	}

	/// <summary>
	/// Returns whether a dotted call is a canonical Formatter.Write or Formatter.WriteLine sink
	/// operation that writes through an uninitialized Formatter receiver instead of reading it.
	/// </summary>
	private bool IsFormatterWrite(CallExpressionSyntax call, int separator, VariableSymbol symbol)
	{
		if (symbol.Type is not StructTypeSymbol { IsCanonicalFormatter: true })
			return false;

		var memberName = call.FunctionName[(separator + 1)..];
		if (memberName is not ("Write" or "WriteLine"))
			return false;

		if (context is null)
			return true;

		return context.Facts.FormattingOperations.ContainsKey(call)
			|| context.Facts.FormatterInterpolations.ContainsKey(call);
	}

	private State AnalyzeOptionalChain(OptionalChainExpressionSyntax oc, SymbolTable scope, State state)
	{
		var afterReceiver = AnalyzeExpression(oc.Receiver, scope, state);

		if (!oc.IsInvocation)
			return afterReceiver;

		var afterArgs = afterReceiver;
		foreach (var argument in oc.Arguments!)
			afterArgs = AnalyzeExpression(argument, scope, afterArgs);

		// The arguments only evaluate on the 'Some' path; the 'None' path skips them.
		return Join(afterReceiver, afterArgs) ?? afterReceiver;
	}

	private State AnalyzeAssignment(BinaryExpressionSyntax bin, SymbolTable scope, State state)
	{
		// Evaluate the destination address (which may read index expressions), then the source,
		// then record the assignment. The destination's own value is not read by a plain '='.
		AnalyzeLValueAddress(bin.Left, scope, state);
		state = AnalyzeExpression(bin.Right, scope, state);
		return MarkAssigned(bin.Left, scope, state, bin.Right) ?? state;
	}

	// Lazy boolean conditions

	/// <summary>
	/// Evaluates a condition, returning the states on the true and false branches (<c>null</c> when
	/// a branch is unreachable, e.g. a literal <c>true</c>). Short-circuit operators only evaluate
	/// their right operand on the path where it actually executes.
	/// </summary>
	private (State? True, State? False) AnalyzeCondition(ExpressionSyntax expr, SymbolTable scope, State state)
	{
		_closedQuery?.CheckCancellation();
		switch (expr)
		{
			case BooleanLiteralExpressionSyntax b:
				return b.Value ? (state, null) : (null, state);

			case UnaryExpressionSyntax { Operator: "!" } not:
				{
					var (t, f) = AnalyzeCondition(not.Operand, scope, state);
					return (f, t);
				}

			case BinaryExpressionSyntax { Operator: "&&" } and:
				{
					var (leftTrue, leftFalse) = AnalyzeCondition(and.Left, scope, state);
					State? rightTrue = null;
					State? rightFalse = null;
					if (leftTrue != null)
						(rightTrue, rightFalse) = AnalyzeCondition(and.Right, scope, leftTrue);
					return (rightTrue, Join(leftFalse, rightFalse));
				}

			case BinaryExpressionSyntax { Operator: "||" } or:
				{
					var (leftTrue, leftFalse) = AnalyzeCondition(or.Left, scope, state);
					State? rightTrue = null;
					State? rightFalse = null;
					if (leftFalse != null)
						(rightTrue, rightFalse) = AnalyzeCondition(or.Right, scope, leftFalse);
					return (Join(leftTrue, rightTrue), rightFalse);
				}

			case IsPatternExpressionSyntax ip:
				{
					var evaluated = AnalyzeExpression(ip.Operand, scope, state);
					var testedUnion = GetTaggedUnionType(ip.Operand, scope);
					var testedPath = testedUnion is not null ? ResolveMovePath(ip.Operand) : null;
					if (testedPath is not null && GetMemberType(testedUnion, ip.VariantName) is not null)
					{
						// The true edge proves the tested variant; the false edge only rules it out,
						// leaving an already-known different variant intact.
						var trueState = SetActiveVariant(evaluated, testedPath, ip.VariantName);
						var falseState = ExcludeActiveVariant(evaluated, testedPath, ip.VariantName);
						if (ip.BoundName != null)
							trueState = AddAssigned(trueState, new MovePath(ip.BoundName));
						return (trueState, falseState);
					}

					if (ip.BoundName != null)
						return (AddAssigned(evaluated, new MovePath(ip.BoundName)), evaluated);
					return (evaluated, evaluated);
				}

			default:
				{
					var evaluated = AnalyzeExpression(expr, scope, state);
					return (evaluated, evaluated);
				}
		}
	}

	// Reads and assignments
	private void CheckIdentifierRead(IdentifierExpressionSyntax id, SymbolTable scope, State state)
	{
		var symbol = ReadScopeVariable(scope, id.Name, out var facts);
		if (symbol is null)
			return;
		if (facts!.IsInitialized || facts.IsGlobal)
			return;

		var path = ResolveMovePath(id) ?? new MovePath(id.Name);
		if (!IsDefinitelyAssigned(path, symbol.Type, state))
			ReportUninitialized(id.Span, path);
	}

	/// <summary>
	/// Walks the address computation of an assignment target. Identifiers contribute no read;
	/// index expressions are evaluated (their index is a real read) and a raw-pointer dereference
	/// reads the pointer.
	/// </summary>
	private void AnalyzeLValueAddress(ExpressionSyntax lvalue, SymbolTable scope, State state, bool isVariantSelectionTarget = true)
	{
		switch (lvalue)
		{
			case IdentifierExpressionSyntax:
				return;

			case MemberAccessExpressionSyntax m:
				// `x.A = value` selects the variant and is not a read of the old payload. Any
				// projection inside its receiver (and every other l-value use) still is.
				if (!isVariantSelectionTarget)
				{
					CheckUnionVariantReads(m, scope, state);
				}
				else
				{
					CheckUnionVariantReads(m.Expression, scope, state);
				}
				AnalyzeLValueAddress(m.Expression, scope, state, isVariantSelectionTarget: false);
				return;

			case IndexExpressionSyntax idx:
				AnalyzeLValueAddress(idx.Left, scope, state);
				AnalyzeExpression(idx.Index, scope, state);
				return;

			case UnaryExpressionSyntax { Operator: "*" } deref:
				AnalyzeExpression(deref.Operand, scope, state);
				return;

			case BorrowExpressionSyntax b:
				AnalyzeLValueAddress(b.Expression, scope, state, isVariantSelectionTarget);
				return;

			default:
				AnalyzeExpression(lvalue, scope, state);
				return;
		}
	}

	private State? MarkAssigned(ExpressionSyntax lvalue, SymbolTable scope, State state, ExpressionSyntax? source = null)
	{
		// Writing a union variant initializes the whole union value; the discriminant makes any
		// per-variant tracking unsound, so the union root is the unit of assignment (§16).
		if (lvalue is MemberAccessExpressionSyntax member
			&& GetTaggedUnionType(member.Expression, scope) is { } union
			&& ResolveMovePath(member.Expression) is { } unionRoot
			&& GetMemberType(union, member.MemberName) is not null)
		{
			state = AddAssigned(state, unionRoot);
			return SetActiveVariant(state, unionRoot, member.MemberName);
		}

		var path = ResolveMovePath(lvalue);
		if (path is null)
			return null;

		state = AddAssigned(state, path);

		// A whole-union store carries the source's active variant when we can see it, and makes
		// the destination unknown otherwise. Payload writes leave the tag unchanged.
		return GetTaggedUnionType(lvalue, scope) is null
			? state
			: ApplyWholeUnionValue(state, path, source, scope);
	}

	private bool IsDefinitelyAssigned(MovePath path, TypeSymbol? type, State state)
	{
		if (state.Initialization.IsDefinitelyInitialized(path.Canonical))
			return true;

		if (state.Assigned.Contains(path))
			return true;

		foreach (var assigned in state.Assigned)
			if (assigned.IsStrictAncestorOf(path))
				return true;

		return IsAggregateFullyAssigned(path, type, state);
	}

	/// <summary>
	/// True when an aggregate is initialized field-by-field (or element-by-element) even though the
	/// whole value was never assigned in one step.
	/// </summary>
	private bool IsAggregateFullyAssigned(MovePath path, TypeSymbol? type, State state)
	{
		if (type is not (StructTypeSymbol or ArrayTypeSymbol))
			return false;

		if (_closedQuery is { } query)
		{
			if (AggregateAssignmentQueries.TryEvaluate(query, path, type, state.Assigned, out var covered))
				return covered;

			throw new InvalidOperationException("Closed aggregate shape was not captured.");
		}

		if (AggregateAssignmentQueries.TryEvaluate(Context.SemanticQueries, path, type, state.Assigned, out var assigned))
			return assigned;

		switch (type)
		{
			case StructTypeSymbol structType:
				return BodyFlowTypeQueries.AreStructFieldsAssigned(Context.SemanticQueries, structType,
					(step, childType) => IsDefinitelyAssigned(path.Append(step), childType, state));

			case ArrayTypeSymbol arrayType:
				return BodyFlowTypeQueries.AreArrayElementsAssigned(arrayType,
					(step, childType) => IsDefinitelyAssigned(path.Append(step), childType, state));

			default:
				return false;
		}
	}

	/// <summary>
	/// Captures the exact lexical lookup result, including absence and entry
	/// availability. Scope tokens and type identities remain revision-local.
	/// The symbol itself is used only by the current solver.
	/// </summary>
	private VariableSymbol? ReadScopeVariable(SymbolTable scope, string name, out VariableReadFact? facts)
	{
		var symbol = scope.Lookup(name) as VariableSymbol;
		if (_closedVariables is not null)
		{
			facts = CaptureVariable(symbol);
			return symbol;
		}

		var scopeIdentity = _scopeIdentities.GetValue(scope, static _ => new object());
		var key = new QueryInput<VariableReadFact?>("body.flow.scope-variable", (scopeIdentity, name));
		facts = Context.SemanticQueries.ObserveBindingInput(key, CaptureVariable(symbol));
		return symbol;
	}

	/// <summary>
	/// Separates selected global type and availability from spelling selection.
	/// A replacement of the selected declaration's type is a distinct read
	/// even when the name lookup result can be reused.
	/// </summary>
	private VariableSymbol? ReadGlobalVariable(string name)
	{
		if (_closedGlobals is { } globals)
			return globals[name];

		var symbol = Context.ResolveGlobalReference(name, out _);
		if (symbol is not null)
		{
			var key = new QueryInput<VariableReadFact?>("body.flow.global-variable", symbol.QualifiedGlobalName);
			Context.SemanticQueries.ObserveBindingInput(key, CaptureVariable(symbol));
		}

		return symbol;
	}

	private bool IsScopeGlobal(SymbolTable scope, string name)
	{
		ReadScopeVariable(scope, name, out var facts);
		return facts is { IsGlobal: true };
	}

	private static VariableReadFact? CaptureVariable(VariableSymbol? symbol)
	{
		return symbol is null ? null : new VariableReadFact(symbol.Type.Identity, symbol.IsInitialized, symbol.Origin == OriginKind.Global);
	}

	private sealed record VariableReadFact(TypeIdentity Type, bool IsInitialized, bool IsGlobal);

	private bool IsRootInitialized(string root, SymbolTable scope)
	{
		if (ReadScopeVariable(scope, root, out var facts) is not null)
			return facts!.IsInitialized || facts.IsGlobal;

		return ReadGlobalVariable(root) is not null;
	}

	private bool IsExhaustive(SwitchStatementSyntax s, SymbolTable scope)
	{
		if (s.Cases.Any(c => c.IsDefault))
			return true;

		var type = ResolveType(s.Expression, scope);
		var cases = s.Cases.Select(c => c.VariantName);
		return _closedQuery is { } query
			? BodyFlowTypeQueries.IsExhaustive(query, type, cases)
			: BodyFlowTypeQueries.IsExhaustive(Context.SemanticQueries, type, cases);
	}

	private TypeSymbol? ResolveCaseVariableType(SwitchCaseSyntax @case, SwitchStatementSyntax s, SymbolTable scope)
		=> ResolveType(s.Expression, scope) switch
		{
			UnionTypeSymbol unionType => GetMemberType(unionType, @case.VariantName),
			EnumTypeSymbol enumType => enumType.StorageType,
			_ => null
		};

	// Active variant facts
	//
	// These facts intentionally live beside definite assignment: both are flow-sensitive
	// properties of a canonical storage path. They answer a different question, though — DA says
	// whether the root can be read at all; these facts say which tagged-union variant it holds.

	/// <summary>
	/// Returns the tagged union type of an expression, or null for values without a tag
	/// (including raw <c>unsafe union</c>, whose projection rules are unchanged).
	/// </summary>
	private UnionTypeSymbol? GetTaggedUnionType(ExpressionSyntax expr, SymbolTable scope)
	{
		var type = ResolveType(expr, scope);
		if (type is PointerTypeSymbol pointer)
			type = pointer.ReferencedType;
		return GetTaggedUnion(type);
	}

	/// <summary>
	/// Returns the variant a union value is known to hold, from either a flow fact or a visible
	/// aggregate initializer. Null means unknown and is never treated as proof of any variant.
	/// </summary>
	private string? TryGetKnownActiveVariant(ExpressionSyntax expr, SymbolTable scope, State state)
	{
		if (TryGetInitializerVariant(expr, out var initializerVariant))
			return initializerVariant;

		var path = ResolveMovePath(expr);
		return path is not null && state.ActiveVariants.TryGetValue(path, out var active)
			? active
			: null;
	}

	/// <summary>
	/// Reads the captured type spelling in closed execution and the current
	/// binder otherwise. An uncaptured closed lookup is a contract violation.
	/// </summary>
	private TypeSymbol? ResolveNamedType(string name)
	{
		return _closedResolvedTypes is { } types ? types[name] : Context.ResolveType(name);
	}

	private bool TryGetInitializerVariant(ExpressionSyntax expr, out string? variant)
	{
		variant = null;
		IReadOnlyList<MemberInitializerSyntax>? initializers = expr switch
		{
			StructInitializationExpressionSyntax si => si.Initializers,
			ParenthesizedStructInitializerExpressionSyntax paren => paren.Initializers,
			_ => null
		};

		if (initializers is null || initializers.Count != 1)
			return false;

		var typeName = expr switch
		{
			StructInitializationExpressionSyntax si => si.StructTypeName,
			ParenthesizedStructInitializerExpressionSyntax { ResolvedStructTypeName: { } name } => name,
			_ => null
		};

		if (typeName is null)
			return false;

		var type = ResolveNamedType(typeName);
		if (GetTaggedUnion(type) is not { } union)
			return false;

		if (GetMemberType(union, initializers[0].MemberName) is null)
			return false;

		variant = initializers[0].MemberName;
		return true;
	}

	/// <summary>
	/// Applies the active-variant effects of a value assigned to a union storage path. Nested
	/// aggregate literals are walked as well, so <c>Holder { Root: Option { Some: ... } }</c>
	/// establishes the fact for <c>holder.Root</c>.
	/// </summary>
	private State ApplyWholeUnionValue(State state, MovePath path, ExpressionSyntax? value, SymbolTable scope)
	{
		if (GetTaggedUnionTypeForPath(path, scope) is not null)
		{
			var known = value is not null ? TryGetKnownActiveVariant(value, scope, state) : null;
			return known is not null
				? SetActiveVariant(state, path, known)
				: ClearActiveVariant(state, path);
		}

		if (value is not (StructInitializationExpressionSyntax or ParenthesizedStructInitializerExpressionSyntax))
			return state;

		var initializers = value is StructInitializationExpressionSyntax si
			? si.Initializers
			: ((ParenthesizedStructInitializerExpressionSyntax)value).Initializers;
		foreach (var initializer in initializers)
		{
			var fieldPath = path.Append(ProjectionStep.Field(initializer.MemberName));
			state = ApplyWholeUnionValue(state, fieldPath, initializer.Expression, scope);
		}

		return state;
	}

	private UnionTypeSymbol? GetTaggedUnionTypeForPath(MovePath path, SymbolTable scope)
	{
		return GetTaggedUnion(ResolvePathType(path, scope));
	}

	/// <summary>
	/// Uses the same tag-policy query in local and closed execution.
	/// </summary>
	private UnionTypeSymbol? GetTaggedUnion(TypeSymbol? type)
	{
		if (type is not UnionTypeSymbol)
			return null;

		return _closedQuery is { } query
			? BodyFlowTypeQueries.GetTaggedUnion(query, type)
			: BodyFlowTypeQueries.GetTaggedUnion(Context.SemanticQueries, type);
	}

	/// <summary>
	/// Rejects every dotted projection of a tagged union whose variant is not proven active.
	/// The syntax walk is what makes <c>x.A.Field</c> report the <c>x.A</c> access itself rather
	/// than only the outer struct field.
	/// </summary>
	private void CheckUnionVariantReads(ExpressionSyntax expr, SymbolTable scope, State state)
	{
		if (expr is not MemberAccessExpressionSyntax member)
			return;

		CheckUnionVariantReads(member.Expression, scope, state);

		if (GetTaggedUnionType(member.Expression, scope) is not { } unionType)
			return;
		if (GetMemberType(unionType, member.MemberName) is null)
			return; // The validator already reports unknown variants.

		var unionPath = ResolveMovePath(member.Expression);
		if (unionPath is not null
			&& !IsRootInitialized(unionPath.Root, scope)
			&& !IsDefinitelyAssigned(unionPath, unionType, state))
			return; // Root availability is DA's diagnostic, not an inactive-variant error.

		var active = TryGetKnownActiveVariant(member.Expression, scope, state);
		if (string.Equals(active, member.MemberName, StringComparison.Ordinal))
			return;

		ReportInactiveVariantRead(member, unionType, active);
	}

	private void ReportInactiveVariantRead(MemberAccessExpressionSyntax member, UnionTypeSymbol unionType, string? active)
	{
		// Try/catch lowering creates payload projections with an empty synthetic span. They are
		// compiler-internal reads with no user source to point at and are already tag-checked by
		// the lowering; they must not produce editor diagnostics at file position 1:1.
		if (member.Span.Length == 0)
			return;
		if (!_reportedVariantSpans.Add((member.Span.Start, member.Span.End)))
			return;
		var filePath = _closedFile;
		if (filePath is null)
		{
			if (Context.CurrentUnit is not { } unit)
				return;

			filePath = Context.FileContexts[unit].FilePath;
		}

		var message = active is null
			? $"Cannot read variant '{member.MemberName}' of union '{unionType.Name}': the active variant is not known at this point. Use 'is' or 'switch'."
			: $"Cannot read variant '{member.MemberName}' of union '{unionType.Name}': its active variant is '{active}'. Use 'is' or 'switch' to check the variant.";
		_diagnostics.Add(new QueryDiagnostic(filePath, member.Span, DiagnosticIds.InactiveUnionVariantRead, message, DiagnosticSeverity.Error));
	}

	private static State SetActiveVariant(State state, MovePath path, string variant)
	{
		// A tag change also invalidates any facts about storage nested inside the old payload.
		var variants = new Dictionary<MovePath, string>(state.ActiveVariants);
		foreach (var tracked in variants.Keys.Where(path.IsPrefixOf).ToList())
			variants.Remove(tracked);
		variants[path] = variant;
		return WithVariants(state, variants);
	}

	private static State ClearActiveVariant(State state, MovePath path)
	{
		return InvalidateActiveFacts(state, path);
	}

	private static State ExcludeActiveVariant(State state, MovePath path, string variant)
	{
		return state.ActiveVariants.TryGetValue(path, out var active) && active == variant
				? InvalidateActiveFacts(state, path)
				: state;
	}

	/// <summary>
	/// Invalidates facts for the written path and every path that contains it (in either
	/// direction), because a write to a payload can change the tag of its union ancestor.
	/// </summary>
	private static State InvalidateActiveFacts(State state, MovePath path)
	{
		var variants = new Dictionary<MovePath, string>(state.ActiveVariants);
		foreach (var tracked in variants.Keys
			.Where(key => key.IsPrefixOf(path) || path.IsPrefixOf(key))
			.ToList())
			variants.Remove(tracked);
		return WithVariants(state, variants);
	}

	private State InvalidateGlobalActiveFacts(State state, SymbolTable scope)
	{
		var globals = state.ActiveVariants.Keys
			.Where(path => ReadGlobalVariable(path.Root) is not null
				|| IsScopeGlobal(scope, path.Root))
			.ToList();
		if (globals.Count == 0)
			return state;

		var variants = new Dictionary<MovePath, string>(state.ActiveVariants);
		foreach (var path in globals)
			variants.Remove(path);
		return WithVariants(state, variants);
	}

	/// <summary>
	/// Loop backedges may change tags, so no fact about storage written in the loop body may
	/// survive to the loop exit. Assignment state is deliberately not iterated; only the facts
	/// need this invalidation.
	/// </summary>
	private State InvalidateFactsWrittenIn(SyntaxNode body, State state)
	{
		var paths = new List<MovePath>();
		CollectAssignedPaths(body, paths);
		foreach (var path in paths)
			state = InvalidateActiveFacts(state, path);
		return state;
	}

	private void CollectAssignedPaths(SyntaxNode node, List<MovePath> paths)
	{
		_closedQuery?.CheckCancellation();
		switch (node)
		{
			case BinaryExpressionSyntax { Operator: "=" } assign
				when ResolveMovePath(assign.Left) is { } assigned:
				paths.Add(assigned);
				break;
			case UnaryExpressionSyntax u when u.Operator.StartsWith("++", StringComparison.Ordinal)
				|| u.Operator.StartsWith("--", StringComparison.Ordinal):
				if (ResolveMovePath(u.Operand) is { } incremented)
					paths.Add(incremented);
				break;
		}

		foreach (var child in node.GetChildren())
			CollectAssignedPaths(child, paths);
	}

	private static State WithVariants(State state, Dictionary<MovePath, string> variants)
	{
		return new([.. state.Assigned], variants);
	}

	// Move paths and types

	/// <summary>
	/// Builds the move path for an expression, resolving the root of a borrowed 'ref'/'refvar'
	/// local to the storage it references so reads and writes project onto the owner.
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
	/// Both execution paths use the same member selection query. Closed bodies
	/// demand it through their active parent rather than starting another root.
	/// </summary>
	private TypeSymbol? GetMemberType(TypeSymbol? type, string? name)
	{
		return _closedQuery is { } query
			? BodyFlowTypeQueries.GetMemberType(query, type, name)
			: BodyFlowTypeQueries.GetMemberType(Context.SemanticQueries, type, name);
	}

	private TypeSymbol? ResolveType(ExpressionSyntax expr, SymbolTable scope)
	{
		switch (expr)
		{
			case IdentifierExpressionSyntax id:
				if (ReadScopeVariable(scope, id.Name, out _) is { } variable)
					return variable.Type;
				return ReadGlobalVariable(id.Name)?.Type;

			case MemberAccessExpressionSyntax m:
				return ResolveType(m.Expression, scope) switch
				{
					StructTypeSymbol structure => GetMemberType(structure, m.MemberName),
					UnionTypeSymbol union => GetMemberType(union, m.MemberName),
					PointerTypeSymbol p when p.ReferencedType is StructTypeSymbol ps => GetMemberType(ps, m.MemberName),
					_ => null
				};

			case IndexExpressionSyntax idx:
				return ResolveType(idx.Left, scope) switch
				{
					ArrayTypeSymbol array => array.ElementType,
					SliceTypeSymbol slice => slice.ElementType,
					_ => null
				};

			case BorrowExpressionSyntax b:
				return ResolveType(b.Expression, scope);

			case UnaryExpressionSyntax { Operator: "*" } u:
				return ResolveType(u.Operand, scope) switch
				{
					PointerTypeSymbol pointer => pointer.ReferencedType,
					RawPointerTypeSymbol raw => raw.ElementType,
					_ => null
				};

			default:
				return null;
		}
	}

	private TypeSymbol? ResolvePathType(MovePath path, SymbolTable scope)
	{
		var type = (ReadScopeVariable(scope, path.Root, out _) ?? ReadGlobalVariable(path.Root))?.Type;

		if (type is null)
			return null;

		foreach (var step in path.Steps)
		{
			type = step.Kind == ProjectionStepKind.Field
				? type switch
				{
					StructTypeSymbol or UnionTypeSymbol => GetMemberType(type, step.Name),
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

	// Frames, joins, diagnostics

	/// <summary>
	/// Routes a named exit to its actual enclosing target. Unlabeled exits
	/// still select the innermost switch or loop, skipping labeled blocks.
	/// </summary>
	private void RegisterBreak(State state, string? label)
	{
		for (var i = _frames.Count - 1; i >= 0; i--)
		{
			var frame = _frames[i];
			if (label is null ? frame is BlockFrame : frame.Label != label)
				continue;

			frame.Breaks.Add(state);
			return;
		}
	}

	/// <summary>
	/// Continue reaches the selected loop's next-iteration edge. For loops
	/// must merge this state into their increment, including named exits
	/// from nested constructs. Break and return never reach the increment.
	/// </summary>
	private void RegisterContinue(State state, string? label)
	{
		for (var i = _frames.Count - 1; i >= 0; i--)
		{
			if (_frames[i] is not LoopFrame loop || (label is not null && loop.Label != label))
				continue;

			loop.Continues.Add(state);
			return;
		}
	}

	private static State AddAssigned(State state, MovePath path)
	{
		var assigned = new HashSet<MovePath>(state.Assigned) { path };
		return new State(assigned, new Dictionary<MovePath, string>(state.ActiveVariants));
	}

	/// <summary>
	/// Merges two outgoing states. <c>null</c> denotes an unreachable predecessor, which does not
	/// constrain the merge; when both are reachable the result keeps only the projections that are
	/// definitely assigned on every incoming path.
	/// </summary>
	private static State? Join(State? a, State? b)
	{
		if (a is null)
			return b;
		if (b is null)
			return a;

		var assigned = new HashSet<MovePath>(a.Assigned);
		assigned.IntersectWith(b.Assigned);

		// Keep a variant fact only when every reachable predecessor agrees on it.
		var variants = new Dictionary<MovePath, string>(a.ActiveVariants);
		foreach (var (path, variant) in variants.ToList())
		{
			if (!b.ActiveVariants.TryGetValue(path, out var other) || other != variant)
			{
				variants.Remove(path);
			}
		}

		return new State(assigned, variants, a.Initialization.Join(b.Initialization));
	}

	private static State? JoinAll(IEnumerable<State?> states)
	{
		State? accumulator = null;
		foreach (var state in states)
			accumulator = Join(accumulator, state);
		return accumulator;
	}

	private void ReportUninitialized(TextSpan span, MovePath path)
	{
		if (!_reportedSpans.Add((span.Start, span.End)))
			return;

		var filePath = _closedFile;
		if (filePath is null)
		{
			if (Context.CurrentUnit is not { } unit)
				return;

			filePath = Context.FileContexts[unit].FilePath;
		}

		var message = path.Depth == 0
			? $"Variable '{path.Root}' may be uninitialized on this path."
			: $"'{path}' may be uninitialized on this path.";
		_diagnostics.Add(new QueryDiagnostic(filePath, span, DiagnosticIds.UseOfPossiblyUninitializedVariable, message, DiagnosticSeverity.Error));
	}

	// Support types

	private abstract class FlowFrameBase(string? label)
	{
		public string? Label { get; } = label;
		public List<State> Breaks { get; } = [];
	}

	private sealed class LoopFrame(string? label) : FlowFrameBase(label)
	{
		public List<State> Continues { get; } = [];
	}

	private sealed class BlockFrame(string label) : FlowFrameBase(label)
	{
	}

	private sealed class SwitchFrame() : FlowFrameBase(null)
	{
	}

	/// <summary>
	/// Immutable flow state: definitely assigned projections plus the known active variant for
	/// each tagged-union storage location. Both are intersected at control-flow joins.
	/// </summary>
	private sealed class State(HashSet<MovePath> assigned, Dictionary<MovePath, string> activeVariants,
		InitializeDomainState? initialization = null)
	{
		public HashSet<MovePath> Assigned { get; } = assigned;

		/// <summary>Path to a tagged union -> name of its definitely active variant.</summary>
		public IReadOnlyDictionary<MovePath, string> ActiveVariants { get; } = activeVariants;

		/// <summary>
		/// Canonical must-initialization projections consumed alongside the
		/// legacy path set. Each assigned path is an explicit exact place; no
		/// parent assignment fabricates child initialization.
		/// </summary>
		public InitializeDomainState Initialization { get; } = initialization ?? FromAssigned(assigned);

		public State() : this([], []) { }

		private static InitializeDomainState FromAssigned(HashSet<MovePath> assigned)
		{
			var state = InitializeDomainState.Empty;
			foreach (var path in assigned)
				state = state.MarkInitialized(path.Canonical);

			return state;
		}
	}
}
