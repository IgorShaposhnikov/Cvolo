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
	private const int MaxLoopIterations = 256;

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

	/// <summary>
	/// Returns the live binding context for binder-local execution and rejects
	/// closed execution attempts that try to read binder state.
	/// </summary>
	private BindingContext Context
	{
		get => context ?? throw new InvalidOperationException("Closed body analysis cannot read the binder.");
	}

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

	/// <summary>
	/// Runs the shared solver for a function body, preferring the closed-body
	/// query adapter when reuse is enabled and the body can be captured.
	/// </summary>
	private BodyFlowAnalysisResult Analyze(
		FunctionDeclarationSyntax func,
		bool allowReuse,
		IMirOwnershipFlowFacts? graphFacts)
	{
		if (!func.HasBody)
			return Stamp(new BodyFlowAnalysisResult([], []), func, graphFacts);

		_graphFacts = graphFacts;

		using var reads = Context.SemanticQueries.BeginReadCapture();

		if (allowReuse)
		{
			var hasClosedAnalysis = ClosedBodyFlowQueries.TryAnalyze(Context, func, out var closed);
			if (hasClosedAnalysis)
			{
				var closedResult = new BodyFlowAnalysisResult(closed.Diagnostics, reads.Complete());

				return Stamp(closedResult, func, graphFacts);
			}
		}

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
		{
			Context.PushGenericScope("Function", func.Name, func.GenericParameters);
		}

		try
		{
			// Parameters are initialized on function entry.
			foreach (var parameter in func.Parameters)
			{
				var type = Context.ResolveType(parameter.Type);
				if (type is not null)
				{
					scope.Declare(new VariableSymbol(parameter.Name, type, false)
					{
						IsInitialized = true,
						Origin = OriginKind.Parameter
					});
				}
			}

			AnalyzeBlock(func.Body, scope, new State());

			return Stamp(
				new BodyFlowAnalysisResult(Array.AsReadOnly(_diagnostics.ToArray()), reads.Complete()),
				func,
				graphFacts);
		}
		finally
		{
			if (func.GenericParameters.Count > 0)
			{
				Context.PopGenericScope();
			}

			_callPlans = new Dictionary<CallExpressionSyntax, CallFlowPlan>();
			_diagnostics.Clear();
		}
	}

	/// <summary>
	/// Binds completed flow facts to the exact HIR body instance, policy
	/// revision, and optional verified MIR graph revision that produced them.
	/// </summary>
	private BodyFlowAnalysisResult Stamp(BodyFlowAnalysisResult analysisResult, FunctionDeclarationSyntax function, IMirOwnershipFlowFacts? graphFacts)
	{
		if (context is null)
		{
			return analysisResult with { PolicyRevision = graphFacts?.PolicyRevision };
		}

		return analysisResult with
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
		{
			query.SetStatus(QueryResultStatus.SemanticError);
		}
	}

	// The statement analysis helpers follow.

	/// <summary>
	/// Analyzes the statements of a block sequentially. Returns the outgoing state, or <c>null</c>
	/// when the block cannot fall through (e.g. it ends in a return).
	/// </summary>
	private State? AnalyzeBlock(BlockStatementSyntax? block, SymbolTable scope, State state)
	{
		if (block is null)
			return state;

		State? current = state;

		foreach (var statement in block.Statements)
		{
			if (current is null)
				break;

			current = AnalyzeStatement(statement, scope, current);
		}

		return current;
	}

	/// <summary>
	/// Dispatches one statement shape to its flow handler and returns the state
	/// reaching the following statement, or <c>null</c> when control cannot continue.
	/// </summary>
	private State? AnalyzeStatement(SyntaxNode statement, SymbolTable scope, State state)
	{
		_closedQuery?.CheckCancellation();

		switch (statement)
		{
			case VariableDeclarationSyntax variableDeclaration:
				return AnalyzeDeclaration(variableDeclaration, scope, state);

			case ExpressionStatementSyntax expressionStatement:
				return AnalyzeExpression(expressionStatement.Expression, scope, state);

			case IfStatementSyntax ifStatement:
				return AnalyzeIf(ifStatement, scope, state);

			case WhileStatementSyntax whileStatement:
				return AnalyzeWhile(whileStatement, scope, state);

			case ForStatementSyntax forStatement:
				return AnalyzeFor(forStatement, scope, state);

			case ForEachStatementSyntax forEachStatement:
				return AnalyzeForEach(forEachStatement, scope, state);

			case SwitchStatementSyntax switchStatement:
				return AnalyzeSwitch(switchStatement, scope, state);

			case BlockStatementSyntax blockStatement:
				return AnalyzeBlock(blockStatement, new SymbolTable(scope), state);

			case TryStatementSyntax tryStatement:
				return AnalyzeTry(tryStatement, scope, state);

			case LabeledBlockStatementSyntax labeledBlock:
				return AnalyzeLabeledBlock(labeledBlock, scope, state);

			case UnsafeBlockStatementSyntax unsafeBlock:
				return AnalyzeBlock(unsafeBlock.Body, new SymbolTable(scope), state);

			case ReturnStatementSyntax returnStatement:
				if (returnStatement.Expression is not null)
				{
					AnalyzeExpression(returnStatement.Expression, scope, state);
				}

				return null;

			case BreakStatementSyntax breakStatement:
				RegisterBreak(state, breakStatement.TargetLabel);

				return null;

			case ContinueStatementSyntax continueStatement:
				RegisterContinue(state, continueStatement.Label);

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
		var catches = plan.Catches
			.Where(pattern => pattern.Error == alternative)
			.ToArray();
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

	/// <summary>
	/// Analyzes a variable declaration, propagates its initializer flow, and
	/// records either the local storage assignment or reference provenance.
	/// </summary>
	private State? AnalyzeDeclaration(VariableDeclarationSyntax declaration, SymbolTable scope, State state)
	{
		var variables = _closedVariables ?? Context.VariableSymbols;
		if (!variables.TryGetValue(declaration, out var symbol))
		{
			if (declaration.Initializer is not null)
			{
				state = AnalyzeExpression(declaration.Initializer, scope, state);
			}

			return state;
		}

		scope.Declare(symbol);

		if (_graphFacts is not null && _graphFacts.IsMovedAt(declaration.Span) && declaration.Initializer is not null)
		{
			// A verified MIR graph that observed a move leaves the empty local
			// storage available only for reinitialization; do not re-infer a
			// different move state from syntax alone.
			state = AnalyzeExpression(declaration.Initializer, scope, state);

			return state;
		}

		var isReferenceDeclaration = IsReferenceDeclaration(declaration.Type);

		if (declaration.Initializer is null)
			return state;

		state = AnalyzeExpression(declaration.Initializer, scope, state);

		if (isReferenceDeclaration)
		{
			// Acquiring a reference does not initialize the referent (§15.1); it only records
			// where later writes through the reference should project.
			if (ResolveMovePath(declaration.Initializer) is { } target)
			{
				_referenceProvenance[symbol.Name] = target;
			}

			return state;
		}

		var path = new MovePath(symbol.Name);
		state = AddAssigned(state, path);

		// A tagged union is initialized when one variant is written. Track that variant here;
		// DA intentionally treats the root as a single unit and does not imply any per-variant fact.
		return ApplyWholeUnionValue(state, path, declaration.Initializer, scope);
	}

	/// <summary>
	/// Reports whether a declaration spelling introduces a borrowed reference
	/// local, including the space-separated refvar and ref type prefixes.
	/// </summary>
	private static bool IsReferenceDeclaration(string? type)
	{
		if (type is "ref" or "refvar")
			return true;

		if (type is null)
			return false;

		if (type.StartsWith("refvar ", StringComparison.Ordinal))
			return true;

		return type.StartsWith("ref ", StringComparison.Ordinal);
	}

	/// <summary>
	/// Analyzes both branches of an if statement from the condition's true and
	/// false incoming states and joins their resulting flow states.
	/// </summary>
	private State? AnalyzeIf(IfStatementSyntax statement, SymbolTable scope, State state)
	{
		var (thenIn, elseIn) = AnalyzeCondition(statement.Condition, scope, state);

		State? thenOut = null;

		if (thenIn is not null)
		{
			thenOut = AnalyzeStatement(statement.ThenStatement, scope, thenIn);
		}

		State? elseOut;

		if (statement.ElseClause is not null)
		{
			if (elseIn is not null)
			{
				elseOut = AnalyzeStatement(statement.ElseClause.Body, scope, elseIn);
			}
			else
			{
				elseOut = null;
			}
		}
		else
		{
			elseOut = elseIn;
		}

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

	/// <summary>
	/// Iterates a while loop until the assignment and active-variant facts stop
	/// growing, then joins the condition exit with every break edge invalidated
	/// for loop-body writes.
	/// </summary>
	private State? AnalyzeWhile(WhileStatementSyntax whileStatement, SymbolTable scope, State state)
	{
		var current = state;
		var allBreaks = new List<State?>();
		State? exitIn = null;

		for (var iteration = 0; iteration < MaxLoopIterations; iteration++)
		{
			var (bodyIn, candidateExit) = AnalyzeCondition(whileStatement.Condition, scope, current);
			var frame = new LoopFrame(whileStatement.Label);
			_frames.Add(frame);
			State? bodyOut = null;

			if (bodyIn is not null)
			{
				bodyOut = AnalyzeStatement(whileStatement.Body, new SymbolTable(scope), bodyIn);
			}

			_frames.RemoveAt(_frames.Count - 1);
			allBreaks.AddRange(frame.Breaks);
			var backed = Join(bodyOut, JoinAll(frame.Continues));
			var expanded = Join(current, backed) ?? current;
			exitIn = candidateExit;

			if (IsLoopStateStable(expanded, current))
			{
				current = expanded;

				break;
			}

			current = expanded;
		}

		// Zero-iteration exit plus every 'break' edge. Active-variant
		// facts are invalidated because a backedge may change a tag.
		if (exitIn is not null)
		{
			exitIn = InvalidateFactsWrittenIn(whileStatement.Body, exitIn);
		}

		var breaks = allBreaks
			.Where(candidate => candidate is not null)
			.Select(candidate => InvalidateFactsWrittenIn(whileStatement.Body, candidate!));

		return Join(exitIn, JoinAll(breaks));
	}

	/// <summary>
	/// Iterates a for loop through its initializer, condition, body, and increment
	/// until the flow facts stabilize, then joins the condition exit with break edges.
	/// </summary>
	private State? AnalyzeFor(ForStatementSyntax forStatement, SymbolTable scope, State state)
	{
		var loopScope = new SymbolTable(scope);
		var afterInit = AnalyzeStatement(forStatement.Initializer, loopScope, state) ?? state;
		var current = afterInit;
		var allBreaks = new List<State?>();
		State? exitIn = null;

		for (var iteration = 0; iteration < MaxLoopIterations; iteration++)
		{
			var (bodyIn, candidateExit) = AnalyzeCondition(forStatement.Condition, loopScope, current);
			var frame = new LoopFrame(forStatement.Label);
			_frames.Add(frame);
			State? bodyOut = null;

			if (bodyIn is not null)
			{
				bodyOut = AnalyzeStatement(forStatement.Body, new SymbolTable(loopScope), bodyIn);
			}

			var contIn = Join(bodyOut, JoinAll(frame.Continues));
			_frames.RemoveAt(_frames.Count - 1);
			allBreaks.AddRange(frame.Breaks);
			var incrementOut = contIn is null
				? null
				: AnalyzeExpression(forStatement.Increment, loopScope, contIn);
			var expanded = Join(current, incrementOut) ?? current;
			exitIn = candidateExit;

			if (IsLoopStateStable(expanded, current))
			{
				current = expanded;

				break;
			}

			current = expanded;
		}

		if (exitIn is not null)
		{
			exitIn = InvalidateFactsWrittenIn(forStatement.Body, exitIn);
			exitIn = InvalidateFactsWrittenIn(forStatement.Increment, exitIn);
		}

		var breaks = allBreaks
			.Where(candidate => candidate is not null)
			.Select(candidate => InvalidateFactsWrittenIn(
				forStatement.Increment,
				InvalidateFactsWrittenIn(forStatement.Body, candidate!)));

		return Join(exitIn, JoinAll(breaks));
	}

	/// <summary>
	/// Analyzes a foreach loop as a repeated body over the iteration entry state,
	/// invalidating active-variant facts for writes in the body at every exit.
	/// </summary>
	private State? AnalyzeForEach(ForEachStatementSyntax forEachStatement, SymbolTable scope, State state)
	{
		var entry = AnalyzeExpression(forEachStatement.Collection, scope, state);
		var current = entry;
		var allBreaks = new List<State?>();
		var itemTypeName = forEachStatement.ItemBindingTypeName
			?? forEachStatement.ItemTypeName
			?? string.Empty;
		var itemType = ResolveNamedType(itemTypeName) ?? TypeSymbol.Int;

		for (var iteration = 0; iteration < MaxLoopIterations; iteration++)
		{
			var bodyScope = new SymbolTable(scope);
			bodyScope.Declare(new VariableSymbol(forEachStatement.ItemName, itemType, isMutable: false)
			{
				IsInitialized = true
			});
			var frame = new LoopFrame(forEachStatement.Label);
			_frames.Add(frame);
			var bodyOut = AnalyzeBlock(forEachStatement.Body, bodyScope, current);
			_frames.RemoveAt(_frames.Count - 1);
			allBreaks.AddRange(frame.Breaks);
			var backed = Join(bodyOut, JoinAll(frame.Continues));
			var expanded = Join(current, backed) ?? current;
			if (IsLoopStateStable(expanded, current))
			{
				current = expanded;

				break;
			}

			current = expanded;
		}

		var exit = InvalidateFactsWrittenIn(forEachStatement.Body, current);
		var breaks = allBreaks
			.Where(candidate => candidate is not null)
			.Select(candidate => InvalidateFactsWrittenIn(forEachStatement.Body, candidate!));

		return Join(exit, JoinAll(breaks));
	}

	/// <summary>
	/// Reports whether a loop iteration no longer changes either the assigned
	/// path set or the known active-variant map.
	/// </summary>
	private static bool IsLoopStateStable(State expanded, State current)
	{
		if (!expanded.Assigned.SetEquals(current.Assigned))
			return false;

		return HasSameVariants(expanded.ActiveVariants, current.ActiveVariants);
	}

	/// <summary>
	/// Reports whether two active-variant maps contain the same path-to-variant
	/// pairs regardless of their enumeration order.
	/// </summary>
	private static bool HasSameVariants(
		IReadOnlyDictionary<MovePath, string> left,
		IReadOnlyDictionary<MovePath, string> right)
	{
		if (left.Count != right.Count)
		{
			return false;
		}

		foreach (var variantPair in left)
		{
			if (!right.TryGetValue(variantPair.Key, out var rightVariant))
				return false;

			if (rightVariant != variantPair.Value)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Analyzes each switch case from the post-expression state, updates active
	/// variants from the matched case arm, and joins case exits with fallthrough.
	/// </summary>
	private State? AnalyzeSwitch(SwitchStatementSyntax switchStatement, SymbolTable scope, State state)
	{
		var afterExpr = AnalyzeExpression(switchStatement.Expression, scope, state);
		var switchUnion = GetTaggedUnionType(switchStatement.Expression, scope);
		var switchPath = switchUnion is not null ? ResolveMovePath(switchStatement.Expression) : null;

		var frame = new SwitchFrame();
		_frames.Add(frame);
		var exits = new List<State?>();

		foreach (var @case in switchStatement.Cases)
		{
			var caseScope = new SymbolTable(scope);

			if (@case.VariableName is not null)
			{
				var variantType = ResolveCaseVariableType(@case, switchStatement, scope) ?? TypeSymbol.Int;
				caseScope.Declare(new VariableSymbol(@case.VariableName, variantType, isMutable: false)
				{
					IsInitialized = true
				});
			}

			// Reuse the branch fact that pattern matching already establishes. A case that
			// contradicts an already-proven fact is unreachable, so it must not overwrite that
			// fact; this keeps a known variant stable across an exhaustive switch.
			var caseState = afterExpr;

			if (switchPath is not null)
			{
				var known = afterExpr.ActiveVariants.TryGetValue(switchPath, out var existing)
					? existing
					: null;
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

			var bodyOut = AnalyzeBlock(
				new BlockStatementSyntax(@case.Span, @case.Body),
				caseScope,
				caseState);
			if (bodyOut is not null)
			{
				exits.Add(bodyOut);
			}
		}

		_frames.RemoveAt(_frames.Count - 1);

		exits.AddRange(frame.Breaks);

		if (!IsExhaustive(switchStatement, scope))
		{
			exits.Add(afterExpr);
		}

		return JoinAll(exits);
	}

	// The expression analysis helpers follow.

	/// <summary>
	/// Analyzes one expression's reads, writes, and lazy evaluation paths and
	/// returns the flow state that reaches the next expression.
	/// </summary>
	private State AnalyzeExpression(ExpressionSyntax expression, SymbolTable scope, State state)
	{
		_closedQuery?.CheckCancellation();

		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				CheckIdentifierRead(identifier, scope, state);

				return state;

			case BinaryExpressionSyntax { Operator: "=" } assignment:
				return AnalyzeAssignment(assignment, scope, state);

			case BinaryExpressionSyntax { Operator: "&&" or "||" } lazy:
				{
					var (trueState, falseState) = AnalyzeCondition(lazy, scope, state);

					return Join(trueState, falseState) ?? state;
				}

			case BinaryExpressionSyntax binary:
				state = AnalyzeExpression(binary.Left, scope, state);

				return AnalyzeExpression(binary.Right, scope, state);

			case MemberAccessExpressionSyntax member:
				{
					// Every dotted projection is a potential payload read, including nested projections
					// (x.A.Field) and reads hidden in operands of other expressions. This check is kept
					// separate from DA's availability check so an uninitialized root keeps its own error.
					CheckUnionVariantReads(member, scope, state);

					return AnalyzeMemberRead(member, scope, state);
				}

			case IndexExpressionSyntax index:
				return AnalyzeIndexRead(index, scope, state);

			case CallExpressionSyntax call:
				return AnalyzeCall(call, scope, state);

			case UnaryExpressionSyntax unary:
				return AnalyzeUnary(unary, scope, state);

			case BorrowExpressionSyntax borrow:
				// A borrow of a union payload exposes its storage even when it does not load a
				// value, so it is guarded like a read.
				AnalyzeLValueAddress(borrow.Expression, scope, state, isVariantSelectionTarget: false);

				return state;

			case TernaryExpressionSyntax ternary:
				{
					var (trueState, falseState) = AnalyzeCondition(ternary.Condition, scope, state);
					var thenOut = trueState is not null
						? AnalyzeExpression(ternary.ThenExpression, scope, trueState)
						: null;
					var elseOut = falseState is not null
						? AnalyzeExpression(ternary.ElseExpression, scope, falseState)
						: null;
					return Join(thenOut, elseOut) ?? state;
				}

			case CoalesceExpressionSyntax coalesce:
				{
					var afterLeft = AnalyzeExpression(coalesce.Left, scope, state);
					var afterRight = AnalyzeExpression(coalesce.Right, scope, afterLeft);

					return Join(afterLeft, afterRight) ?? afterLeft;
				}

			case OptionalChainExpressionSyntax optionalChain:
				return AnalyzeOptionalChain(optionalChain, scope, state);

			case IsPatternExpressionSyntax isPattern:
				{
					var (trueState, falseState) = AnalyzeCondition(isPattern, scope, state);

					return Join(trueState, falseState) ?? state;
				}

			case StructInitializationExpressionSyntax structInitializer:
				foreach (var initializer in structInitializer.Initializers)
				{
					state = AnalyzeExpression(initializer.Expression, scope, state);
				}

				return state;

			case ParenthesizedStructInitializerExpressionSyntax parenthesizedInitializer:
				foreach (var initializer in parenthesizedInitializer.Initializers)
				{
					state = AnalyzeExpression(initializer.Expression, scope, state);
				}

				return state;

			case ArrayInitializationExpressionSyntax arrayInitialization:
				foreach (var element in arrayInitialization.Elements)
				{
					state = AnalyzeExpression(element, scope, state);
				}

				return state;

			case ArrayReplicationExpressionSyntax replication:
				state = AnalyzeExpression(replication.Value, scope, state);

				return AnalyzeExpression(replication.Count, scope, state);

			case HeapAllocationExpressionSyntax heapAllocation:
				return AnalyzeExpression(heapAllocation.Expression, scope, state);

			case HeapArrayAllocationExpressionSyntax heapArrayAllocation:
				return AnalyzeExpression(heapArrayAllocation.CountExpression, scope, state);

			case InterpolatedStringExpressionSyntax interpolation:
				foreach (var segment in interpolation.Segments)
				{
					if (segment.Expression is not null)
					{
						state = AnalyzeExpression(segment.Expression, scope, state);
					}
				}

				return state;

			case CatchExpressionSyntax catchExpression:
				state = AnalyzeExpression(catchExpression.Operand, scope, state);

				if (catchExpression.Fallback is not null)
				{
					state = AnalyzeExpression(catchExpression.Fallback, scope, state);
				}

				return state;

			case AsmExpressionSyntax asmExpression:
				foreach (var operand in asmExpression.Operands)
				{
					if (!operand.IsOutput)
					{
						state = AnalyzeExpression(operand.Expression, scope, state);
					}
				}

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
		DelegateTypeSymbol? delegateType = null;

		if (_closedLambdas is null)
		{
			if (Context.Facts.Lambdas.TryGetValue(lambda, out var binding))
			{
				delegateType = binding.Delegate;
			}
		}

		var closedParameters = _closedLambdas is { } lambdas ? lambdas[lambda] : null;

		for (var index = 0; index < lambda.Parameters.Count; index++)
		{
			var parameter = lambda.Parameters[index];
			var type = closedParameters is not null
				? closedParameters[index]
				: ResolveLambdaParameterType(delegateType, parameter, index);
			if (type is not null)
			{
				lambdaScope.Declare(new VariableSymbol(parameter.Name, type, false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter
				});
			}
		}

		// Copy the assigned set so lambda-local declarations do not flow back to the enclosing
		// function, and drop every active-variant fact that might be invalidated before invocation.
		var lambdaState = new State([.. state.Assigned], []);

		if (lambda.BodyKind == LambdaBodyKind.Expression && lambda.ExpressionBody is { } bodyExpression)
		{
			AnalyzeExpression(bodyExpression, lambdaScope, lambdaState);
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

		if (parameter.ExplicitType is not null)
			return Context.ResolveType(parameter.ExplicitType);

		return null;
	}

	/// <summary>
	/// Analyzes a unary operator's operand reads and any assignment performed by
	/// prefix or postfix increment and decrement forms.
	/// </summary>
	private State AnalyzeUnary(UnaryExpressionSyntax unary, SymbolTable scope, State state)
	{
		switch (unary.Operator)
		{
			// Read-modify-write: the operand's old value is read, then it is definitely assigned.
			case "++_prefix" or "--_prefix" or "++_postfix" or "--_postfix":
				state = AnalyzeExpression(unary.Operand, scope, state);

				return MarkAssigned(unary.Operand, scope, state) ?? state;

			case "!":
				{
					var (trueState, falseState) = AnalyzeCondition(unary, scope, state);

					return Join(trueState, falseState) ?? state;
				}

			case "&":
				// A reference to a union payload exposes its storage, so it is a read of that
				// variant even though no value is loaded here.
				AnalyzeLValueAddress(unary.Operand, scope, state, isVariantSelectionTarget: false);

				return state;

			case "*":
				// The pointer is read; the pointee is untracked storage.
				return AnalyzeExpression(unary.Operand, scope, state);

			default:
				// Cast "(T)" and arithmetic unary operators evaluate their operand.
				return AnalyzeExpression(unary.Operand, scope, state);
		}
	}

	/// <summary>
	/// Analyzes a member read as a direct tracked path when possible, otherwise
	/// falls back to analyzing the receiver expression reads.
	/// </summary>
	private State AnalyzeMemberRead(MemberAccessExpressionSyntax member, SymbolTable scope, State state)
	{
		var path = ResolveMovePath(member);
		var type = path is not null ? ResolvePathType(path, scope) : null;

		// A stable path projects directly onto a tracked storage location; its sub-expressions are
		// pure address arithmetic and carry no reads of their own.
		if (path is not null && type is not null)
		{
			if (!IsRootInitialized(path.Root, scope) && !IsDefinitelyAssigned(path, type, state))
			{
				ReportUninitialized(member.Span, path);
			}

			return state;
		}

		return AnalyzeExpression(member.Expression, scope, state);
	}

	/// <summary>
	/// Analyzes an index read as a constant tracked element path when the index is
	/// constant, otherwise evaluates the base address and the dynamic index.
	/// </summary>
	private State AnalyzeIndexRead(IndexExpressionSyntax index, SymbolTable scope, State state)
	{
		if (MovePathBuilder.TryGetConstantIndex(index.Index, out _))
		{
			var path = ResolveMovePath(index);
			var type = path is not null ? ResolvePathType(path, scope) : null;
			if (path is not null && type is not null)
			{
				if (!IsRootInitialized(path.Root, scope) && !IsDefinitelyAssigned(path, type, state))
				{
					ReportUninitialized(index.Span, path);
				}

				return state;
			}
		}

		// Dynamic index: the accessed element cannot be identified, so element-level definite
		// assignment is not enforced. The index expression is still read; the base of the access
		// only has its address computed.
		AnalyzeLValueAddress(index.Left, scope, state);

		return AnalyzeExpression(index.Index, scope, state);
	}

	/// <summary>
	/// Analyzes a call's receiver root, argument reads or mutable-reference addresses,
	/// and the global active-variant invalidation a callee may cause.
	/// </summary>
	private State AnalyzeCall(CallExpressionSyntax call, SymbolTable scope, State state)
	{
		// A dotted value receiver is an expression read before the call arguments. The syntax stores
		// the callee path in FunctionName, so inspect its root separately from the argument list.
		CheckDottedReceiverRead(call, scope, state);

		// A synthetic node not exposed by the syntax traversal still uses the
		// same flow-plan authority, never an independent classification rule.
		CallFlowPlan plan;

		if (_callPlans.TryGetValue(call, out var captured))
		{
			plan = captured;
		}
		else
		{
			plan = BodyFlowQueries.GetCallPlan(Context, call);
		}

		var arguments = context?.GetEffectiveCallArguments(call) ?? call.Arguments;

		for (var index = 0; index < arguments.Count; index++)
		{
			var argument = arguments[index];
			var mutableReference = plan.IsMutableReference(index);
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
		if (symbol is null)
			return;

		if (facts is null)
			return;

		if (facts.IsInitialized)
			return;

		if (facts.IsGlobal)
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

		if (context.Facts.FormattingOperations.ContainsKey(call))
			return true;

		return context.Facts.FormatterInterpolations.ContainsKey(call);
	}

	/// <summary>
	/// Analyzes an optional-chain invocation so arguments affect only the present
	/// receiver path while the skipped path preserves the receiver result.
	/// </summary>
	private State AnalyzeOptionalChain(OptionalChainExpressionSyntax optionalChain, SymbolTable scope, State state)
	{
		var afterReceiver = AnalyzeExpression(optionalChain.Receiver, scope, state);

		if (!optionalChain.IsInvocation)
			return afterReceiver;

		var afterArguments = afterReceiver;

		foreach (var argument in optionalChain.Arguments!)
		{
			afterArguments = AnalyzeExpression(argument, scope, afterArguments);
		}

		// The arguments only evaluate on the 'Some' path; the 'None' path skips them.
		return Join(afterReceiver, afterArguments) ?? afterReceiver;
	}

	/// <summary>
	/// Analyzes an assignment by evaluating the destination address first, then the
	/// source expression, and finally recording the assigned storage or variant state.
	/// </summary>
	private State AnalyzeAssignment(BinaryExpressionSyntax assignment, SymbolTable scope, State state)
	{
		// Evaluate the destination address (which may read index expressions), then the source,
		// then record the assignment. The destination's own value is not read by a plain '='.
		AnalyzeLValueAddress(assignment.Left, scope, state);
		state = AnalyzeExpression(assignment.Right, scope, state);

		return MarkAssigned(assignment.Left, scope, state, assignment.Right) ?? state;
	}

	// The lazy boolean condition helpers follow.

	/// <summary>
	/// Evaluates a condition, returning the states on the true and false branches (<c>null</c> when
	/// a branch is unreachable, e.g. a literal <c>true</c>). Short-circuit operators only evaluate
	/// their right operand on the path where it actually executes.
	/// </summary>
	private (State? True, State? False) AnalyzeCondition(ExpressionSyntax expression, SymbolTable scope, State state)
	{
		_closedQuery?.CheckCancellation();

		switch (expression)
		{
			case BooleanLiteralExpressionSyntax boolean:
				return boolean.Value ? (state, null) : (null, state);

			case UnaryExpressionSyntax { Operator: "!" } negation:
				{
					var (trueState, falseState) = AnalyzeCondition(negation.Operand, scope, state);

					return (falseState, trueState);
				}

			case BinaryExpressionSyntax { Operator: "&&" } andExpression:
				{
					var (leftTrue, leftFalse) = AnalyzeCondition(andExpression.Left, scope, state);
					State? rightTrue = null;
					State? rightFalse = null;

					if (leftTrue is not null)
					{
						(rightTrue, rightFalse) = AnalyzeCondition(andExpression.Right, scope, leftTrue);
					}

					return (rightTrue, Join(leftFalse, rightFalse));
				}

			case BinaryExpressionSyntax { Operator: "||" } orExpression:
				{
					var (leftTrue, leftFalse) = AnalyzeCondition(orExpression.Left, scope, state);
					State? rightTrue = null;
					State? rightFalse = null;

					if (leftFalse is not null)
					{
						(rightTrue, rightFalse) = AnalyzeCondition(orExpression.Right, scope, leftFalse);
					}

					return (Join(leftTrue, rightTrue), rightFalse);
				}

			case IsPatternExpressionSyntax isPattern:
				{
					var evaluated = AnalyzeExpression(isPattern.Operand, scope, state);
					var testedUnion = GetTaggedUnionType(isPattern.Operand, scope);
					var testedPath = testedUnion is not null ? ResolveMovePath(isPattern.Operand) : null;
					if (testedPath is not null && GetMemberType(testedUnion, isPattern.VariantName) is not null)
					{
						// The true edge proves the tested variant; the false edge only rules it out,
						// leaving an already-known different variant intact.
						var trueState = SetActiveVariant(evaluated, testedPath, isPattern.VariantName);
						var falseState = ExcludeActiveVariant(evaluated, testedPath, isPattern.VariantName);

						if (isPattern.BoundName is not null)
						{
							trueState = AddAssigned(trueState, new MovePath(isPattern.BoundName));
						}

						return (trueState, falseState);
					}

					if (isPattern.BoundName is not null)
						return (AddAssigned(evaluated, new MovePath(isPattern.BoundName)), evaluated);

					return (evaluated, evaluated);
				}

			default:
				{
					var evaluated = AnalyzeExpression(expression, scope, state);

					return (evaluated, evaluated);
				}
		}
	}

	// The read and assignment analysis helpers follow.

	/// <summary>
	/// Checks an identifier read against local scope and global lookup facts and
	/// reports an uninitialized read when no assignment fact covers its path.
	/// </summary>
	private void CheckIdentifierRead(IdentifierExpressionSyntax identifier, SymbolTable scope, State state)
	{
		var symbol = ReadScopeVariable(scope, identifier.Name, out var facts);
		if (symbol is null)
			return;

		if (facts!.IsInitialized || facts.IsGlobal)
			return;

		var path = ResolveMovePath(identifier) ?? new MovePath(identifier.Name);
		if (!IsDefinitelyAssigned(path, symbol.Type, state))
		{
			ReportUninitialized(identifier.Span, path);
		}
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

			case MemberAccessExpressionSyntax member:
				// `x.A = value` selects the variant and is not a read of the old payload. Any
				// projection inside its receiver (and every other l-value use) still is.
				if (!isVariantSelectionTarget)
				{
					CheckUnionVariantReads(member, scope, state);
				}
				else
				{
					CheckUnionVariantReads(member.Expression, scope, state);
				}

				AnalyzeLValueAddress(member.Expression, scope, state, isVariantSelectionTarget: false);

				return;

			case IndexExpressionSyntax index:
				AnalyzeLValueAddress(index.Left, scope, state);
				AnalyzeExpression(index.Index, scope, state);

				return;

			case UnaryExpressionSyntax { Operator: "*" } dereference:
				AnalyzeExpression(dereference.Operand, scope, state);

				return;

			case BorrowExpressionSyntax borrow:
				AnalyzeLValueAddress(borrow.Expression, scope, state, isVariantSelectionTarget);

				return;

			default:
				AnalyzeExpression(lvalue, scope, state);

				return;
		}
	}

	/// <summary>
	/// Records the assignment of an l-value path, including the stronger union-root
	/// update when writing a tagged union variant.
	/// </summary>
	private State? MarkAssigned(
		ExpressionSyntax lvalue,
		SymbolTable scope,
		State state,
		ExpressionSyntax? source = null)
	{
		// Writing a union variant initializes the whole union value; the discriminant makes any
		// per-variant tracking unsound, so the union root is the unit of assignment (§16).
		if (lvalue is MemberAccessExpressionSyntax member)
		{
			var memberUnion = GetTaggedUnionType(member.Expression, scope);
			if (memberUnion is not null)
			{
				var memberRoot = ResolveMovePath(member.Expression);
				if (memberRoot is not null)
				{
					if (GetMemberType(memberUnion, member.MemberName) is not null)
					{
						state = AddAssigned(state, memberRoot);

						return SetActiveVariant(state, memberRoot, member.MemberName);
					}
				}
			}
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

	/// <summary>
	/// Reports whether the assignment state proves the path initialized either by a
	/// canonical initialization fact, an exact or ancestor assignment, or an
	/// aggregate field-by-field coverage decision.
	/// </summary>
	private bool IsDefinitelyAssigned(MovePath path, TypeSymbol? type, State state)
	{
		if (state.Initialization.IsDefinitelyInitialized(path.Canonical))
			return true;

		if (state.Assigned.Contains(path))
			return true;

		foreach (var assigned in state.Assigned)
		{
			if (assigned.IsStrictAncestorOf(path))
				return true;
		}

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
				return BodyFlowTypeQueries.AreStructFieldsAssigned(
					Context.SemanticQueries,
					structType,
					(step, childType) => IsDefinitelyAssigned(path.Append(step), childType, state));

			case ArrayTypeSymbol arrayType:
				return BodyFlowTypeQueries.AreArrayElementsAssigned(
					arrayType,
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

	/// <summary>
	/// Reports whether the named lexical lookup resolves to a global variable.
	/// </summary>
	private bool IsScopeGlobal(SymbolTable scope, string name)
	{
		ReadScopeVariable(scope, name, out var facts);

		return facts is { IsGlobal: true };
	}

	/// <summary>
	/// Captures the type identity and initialization facts used to compare variable
	/// reads across revisions without retaining mutable symbols.
	/// </summary>
	private static VariableReadFact? CaptureVariable(VariableSymbol? symbol)
	{
		if (symbol is null)
			return null;

		return new VariableReadFact(
			symbol.Type.Identity,
			symbol.IsInitialized,
			symbol.Origin == OriginKind.Global);
	}

	private sealed record VariableReadFact(TypeIdentity Type, bool IsInitialized, bool IsGlobal);

	/// <summary>
	/// Reports whether a root name resolves to an initialized local or any global,
	/// preferring lexical lookup before falling back to global reference resolution.
	/// </summary>
	private bool IsRootInitialized(string root, SymbolTable scope)
	{
		if (ReadScopeVariable(scope, root, out var facts) is not null)
		{
			var readFacts = facts!;
			if (readFacts.IsInitialized)
				return true;

			return readFacts.IsGlobal;
		}

		return ReadGlobalVariable(root) is not null;
	}

	/// <summary>
	/// Reports whether a switch statement covers every variant of its enum or
	/// union type, using the shared exhaustiveness query for non-default cases.
	/// </summary>
	private bool IsExhaustive(SwitchStatementSyntax switchStatement, SymbolTable scope)
	{
		if (switchStatement.Cases.Any(switchCase => switchCase.IsDefault))
			return true;

		var type = ResolveType(switchStatement.Expression, scope);
		var cases = switchStatement.Cases.Select(switchCase => switchCase.VariantName);

		if (_closedQuery is { } query)
			return BodyFlowTypeQueries.IsExhaustive(query, type, cases);

		return BodyFlowTypeQueries.IsExhaustive(Context.SemanticQueries, type, cases);
	}

	/// <summary>
	/// Resolves the type bound by a switch case variable, selecting the union
	/// member type or the enum storage type according to the tested expression.
	/// </summary>
	private TypeSymbol? ResolveCaseVariableType(
		SwitchCaseSyntax @case,
		SwitchStatementSyntax switchStatement,
		SymbolTable scope)
	{
		return ResolveType(switchStatement.Expression, scope) switch
		{
			UnionTypeSymbol unionType => GetMemberType(unionType, @case.VariantName),
			EnumTypeSymbol enumType => enumType.StorageType,
			_ => null
		};
	}

	// Active-variant facts are tracked beside definite assignment because both are
	// flow-sensitive properties of a canonical storage path. They answer a different
	// question: DA says whether the root can be read at all, while these facts say
	// which tagged-union variant it holds.

	/// <summary>
	/// Returns the tagged union type of an expression, or null for values without a tag
	/// (including raw <c>unsafe union</c>, whose projection rules are unchanged).
	/// </summary>
	private UnionTypeSymbol? GetTaggedUnionType(ExpressionSyntax expression, SymbolTable scope)
	{
		var type = ResolveType(expression, scope);
		if (type is PointerTypeSymbol pointer)
		{
			type = pointer.ReferencedType;
		}

		return GetTaggedUnion(type);
	}

	/// <summary>
	/// Returns the variant a union value is known to hold, from either a flow fact or a visible
	/// aggregate initializer. Null means unknown and is never treated as proof of any variant.
	/// </summary>
	private string? TryGetKnownActiveVariant(ExpressionSyntax expression, SymbolTable scope, State state)
	{
		if (TryGetInitializerVariant(expression, out var initializerVariant))
			return initializerVariant;

		var path = ResolveMovePath(expression);
		if (path is null)
			return null;

		if (state.ActiveVariants.TryGetValue(path, out var active))
			return active;

		return null;
	}

	/// <summary>
	/// Reads the captured type spelling in closed execution and the current
	/// binder otherwise. An uncaptured closed lookup is a contract violation.
	/// </summary>
	private TypeSymbol? ResolveNamedType(string name)
	{
		if (_closedResolvedTypes is { } types)
			return types[name];

		return Context.ResolveType(name);
	}

	/// <summary>
	/// Extracts the single variant name from a union aggregate initializer when the
	/// expression has exactly one named member matching a tagged union variant.
	/// </summary>
	private bool TryGetInitializerVariant(ExpressionSyntax expression, out string? variant)
	{
		variant = null;
		IReadOnlyList<MemberInitializerSyntax>? initializers = expression switch
		{
			StructInitializationExpressionSyntax structInitialization => structInitialization.Initializers,
			ParenthesizedStructInitializerExpressionSyntax parenthesized => parenthesized.Initializers,
			_ => null
		};
		if (initializers is null || initializers.Count != 1)
			return false;

		var typeName = expression switch
		{
			StructInitializationExpressionSyntax structInitialization => structInitialization.StructTypeName,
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

		var initializers = value is StructInitializationExpressionSyntax structInitialization
			? structInitialization.Initializers
			: ((ParenthesizedStructInitializerExpressionSyntax)value).Initializers;

		foreach (var initializer in initializers)
		{
			var fieldPath = path.Append(ProjectionStep.Field(initializer.MemberName));
			state = ApplyWholeUnionValue(state, fieldPath, initializer.Expression, scope);
		}

		return state;
	}

	/// <summary>
	/// Resolves the tagged union for a storage path from its current scoped type.
	/// </summary>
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

		if (_closedQuery is { } query)
			return BodyFlowTypeQueries.GetTaggedUnion(query, type);

		return BodyFlowTypeQueries.GetTaggedUnion(Context.SemanticQueries, type);
	}

	/// <summary>
	/// Rejects every dotted projection of a tagged union whose variant is not proven active.
	/// The syntax walk is what makes <c>x.A.Field</c> report the <c>x.A</c> access itself rather
	/// than only the outer struct field.
	/// </summary>
	private void CheckUnionVariantReads(ExpressionSyntax expression, SymbolTable scope, State state)
	{
		if (expression is not MemberAccessExpressionSyntax member)
			return;

		CheckUnionVariantReads(member.Expression, scope, state);

		if (GetTaggedUnionType(member.Expression, scope) is not { } unionType)
			return;

		// The validator already reports unknown variants.
		if (GetMemberType(unionType, member.MemberName) is null)
			return;

		var unionPath = ResolveMovePath(member.Expression);
		// Root availability is DA's diagnostic, not an inactive-variant error.
		if (unionPath is not null)
		{
			var isRootInitialized = IsRootInitialized(unionPath.Root, scope);
			if (!isRootInitialized && !IsDefinitelyAssigned(unionPath, unionType, state))
				return;
		}

		var active = TryGetKnownActiveVariant(member.Expression, scope, state);
		if (string.Equals(active, member.MemberName, StringComparison.Ordinal))
			return;

		ReportInactiveVariantRead(member, unionType, active);
	}

	/// <summary>
	/// Records one inactive-variant diagnostic for a non-empty source projection,
	/// suppressing duplicates and compiler-internal zero-length spans.
	/// </summary>
	private void ReportInactiveVariantRead(MemberAccessExpressionSyntax member, UnionTypeSymbol unionType, string? active)
	{
		// Try/catch lowering creates payload projections with an empty synthetic span. They are
		// compiler-internal reads with no user source to point at and are already tag-checked by
		// the lowering; they must not produce editor diagnostics at file position 1:1.
		if (member.Span.Length == 0)
			return;

		var isFirstReport = _reportedVariantSpans.Add((member.Span.Start, member.Span.End));
		if (!isFirstReport)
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
		_diagnostics.Add(new QueryDiagnostic(
			filePath,
			member.Span,
			DiagnosticIds.InactiveUnionVariantRead,
			message,
			DiagnosticSeverity.Error));
	}

	/// <summary>
	/// Records that a path now holds a known active variant and drops tracked
	/// facts for storage nested inside the previous payload.
	/// </summary>
	private static State SetActiveVariant(State state, MovePath path, string variant)
	{
		// A tag change also invalidates any facts about storage nested inside the old payload.
		var variants = new Dictionary<MovePath, string>(state.ActiveVariants);
		var trackedPaths = variants.Keys
			.Where(path.IsPrefixOf)
			.ToList();

		foreach (var tracked in trackedPaths)
		{
			variants.Remove(tracked);
		}

		variants[path] = variant;

		return WithVariants(state, variants);
	}

	/// <summary>
	/// Clears the known variant fact for a path after its tag becomes unknown.
	/// </summary>
	private static State ClearActiveVariant(State state, MovePath path)
	{
		return InvalidateActiveFacts(state, path);
	}

	/// <summary>
	/// Removes a known active variant when it matches the excluded variant and
	/// preserves the state when the path has another or unknown variant.
	/// </summary>
	private static State ExcludeActiveVariant(State state, MovePath path, string variant)
	{
		if (!state.ActiveVariants.TryGetValue(path, out var active))
			return state;

		if (active == variant)
			return InvalidateActiveFacts(state, path);

		return state;
	}

	/// <summary>
	/// Invalidates facts for the written path and every path that contains it (in either
	/// direction), because a write to a payload can change the tag of its union ancestor.
	/// </summary>
	private static State InvalidateActiveFacts(State state, MovePath path)
	{
		var variants = new Dictionary<MovePath, string>(state.ActiveVariants);
		var trackedPaths = variants.Keys
			.Where(key => key.IsPrefixOf(path) || path.IsPrefixOf(key))
			.ToList();

		foreach (var tracked in trackedPaths)
		{
			variants.Remove(tracked);
		}

		return WithVariants(state, variants);
	}

	/// <summary>
	/// Removes active-variant facts rooted at globals after a call that may mutate
	/// any global union storage.
	/// </summary>
	private State InvalidateGlobalActiveFacts(State state, SymbolTable scope)
	{
		var globalPaths = state.ActiveVariants.Keys
			.Where(path => IsGlobalPath(path, scope))
			.ToList();
		if (globalPaths.Count == 0)
			return state;

		var variants = new Dictionary<MovePath, string>(state.ActiveVariants);

		foreach (var path in globalPaths)
		{
			variants.Remove(path);
		}

		return WithVariants(state, variants);
	}

	/// <summary>
	/// Reports whether a path root resolves to a global variable rather than a
	/// lexical local, checking both global resolution and scope lookup.
	/// </summary>
	private bool IsGlobalPath(MovePath path, SymbolTable scope)
	{
		if (ReadGlobalVariable(path.Root) is not null)
			return true;

		return IsScopeGlobal(scope, path.Root);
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
		{
			state = InvalidateActiveFacts(state, path);
		}

		return state;
	}

	/// <summary>
	/// Collects every assigned, incremented, or decremented move path in a syntax
	/// subtree so loop backedges can invalidate their active-variant facts.
	/// </summary>
	private void CollectAssignedPaths(SyntaxNode node, List<MovePath> paths)
	{
		_closedQuery?.CheckCancellation();

		switch (node)
		{
			case BinaryExpressionSyntax { Operator: "=" } assignment
				when ResolveMovePath(assignment.Left) is { } assigned:
				paths.Add(assigned);

				break;

			case UnaryExpressionSyntax unary when IsIncrementOrDecrement(unary):
				if (ResolveMovePath(unary.Operand) is { } incremented)
				{
					paths.Add(incremented);
				}

				break;
		}

		foreach (var child in node.GetChildren())
		{
			CollectAssignedPaths(child, paths);
		}
	}

	/// <summary>
	/// Reports whether a unary operator is a prefix or postfix increment or
	/// decrement encoded with the double-sign operator spelling.
	/// </summary>
	private static bool IsIncrementOrDecrement(UnaryExpressionSyntax unary)
	{
		if (unary.Operator.StartsWith("++", StringComparison.Ordinal))
			return true;

		return unary.Operator.StartsWith("--", StringComparison.Ordinal);
	}

	/// <summary>
	/// Builds the next flow state with the same assigned set and the supplied
	/// active-variant map.
	/// </summary>
	private static State WithVariants(State state, Dictionary<MovePath, string> variants)
	{
		return new([.. state.Assigned], variants);
	}

	// The move path and type helpers follow.

	/// <summary>
	/// Builds the move path for an expression, resolving the root of a borrowed 'ref'/'refvar'
	/// local to the storage it references so reads and writes project onto the owner.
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
	/// Both execution paths use the same member selection query. Closed bodies
	/// demand it through their active parent rather than starting another root.
	/// </summary>
	private TypeSymbol? GetMemberType(TypeSymbol? type, string? name)
	{
		if (_closedQuery is { } query)
			return BodyFlowTypeQueries.GetMemberType(query, type, name);

		return BodyFlowTypeQueries.GetMemberType(Context.SemanticQueries, type, name);
	}

	/// <summary>
	/// Resolves the static type of an identifier, member access, index, borrow, or
	/// pointer dereference using the current local scope and global lookup.
	/// </summary>
	private TypeSymbol? ResolveType(ExpressionSyntax expression, SymbolTable scope)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				if (ReadScopeVariable(scope, identifier.Name, out _) is { } variable)
					return variable.Type;

				return ReadGlobalVariable(identifier.Name)?.Type;

			case MemberAccessExpressionSyntax member:
				return ResolveType(member.Expression, scope) switch
				{
					StructTypeSymbol structure => GetMemberType(structure, member.MemberName),
					UnionTypeSymbol union => GetMemberType(union, member.MemberName),
					PointerTypeSymbol { ReferencedType: StructTypeSymbol structure } =>
						GetMemberType(structure, member.MemberName),
					_ => null
				};

			case IndexExpressionSyntax index:
				return ResolveType(index.Left, scope) switch
				{
					ArrayTypeSymbol array => array.ElementType,
					SliceTypeSymbol slice => slice.ElementType,
					_ => null
				};

			case BorrowExpressionSyntax borrow:
				return ResolveType(borrow.Expression, scope);

			case UnaryExpressionSyntax { Operator: "*" } unary:
				return ResolveType(unary.Operand, scope) switch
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
	/// Resolves the current type of a captured move path by stepping through its
	/// field and index projections from the owning local or global root.
	/// </summary>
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

	// The frame, join, and diagnostic helpers follow.

	/// <summary>
	/// Routes a named exit to its actual enclosing target. Unlabeled exits
	/// still select the innermost switch or loop, skipping labeled blocks.
	/// </summary>
	private void RegisterBreak(State state, string? label)
	{
		for (var index = _frames.Count - 1; index >= 0; index--)
		{
			var frame = _frames[index];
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
		for (var index = _frames.Count - 1; index >= 0; index--)
		{
			if (_frames[index] is not LoopFrame loop)
				continue;

			if (label is not null && loop.Label != label)
				continue;

			loop.Continues.Add(state);

			return;
		}
	}

	/// <summary>
	/// Adds one assigned path to the state while preserving the existing
	/// active-variant map as a separate snapshot.
	/// </summary>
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
	private static State? Join(State? left, State? right)
	{
		if (left is null)
			return right;

		if (right is null)
			return left;

		var assigned = new HashSet<MovePath>(left.Assigned);
		assigned.IntersectWith(right.Assigned);

		// Keep a variant fact only when every reachable predecessor agrees on it.
		var variants = new Dictionary<MovePath, string>(left.ActiveVariants);
		foreach (var (path, variant) in variants.ToList())
		{
			if (!right.ActiveVariants.TryGetValue(path, out var rightVariant))
			{
				variants.Remove(path);

				continue;
			}

			if (rightVariant != variant)
			{
				variants.Remove(path);
			}
		}

		return new State(assigned, variants, left.Initialization.Join(right.Initialization));
	}

	/// <summary>
	/// Joins a sequence of optional states from left to right, treating the first
	/// unreachable state as the identity for the merge.
	/// </summary>
	private static State? JoinAll(IEnumerable<State?> states)
	{
		State? accumulator = null;

		foreach (var state in states)
		{
			accumulator = Join(accumulator, state);
		}

		return accumulator;
	}

	/// <summary>
	/// Reports one uninitialized-read diagnostic for a non-duplicate source span,
	/// naming the root variable for shallow paths and the full path otherwise.
	/// </summary>
	private void ReportUninitialized(TextSpan span, MovePath path)
	{
		var isFirstReport = _reportedSpans.Add((span.Start, span.End));
		if (!isFirstReport)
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
		_diagnostics.Add(new QueryDiagnostic(
			filePath,
			span,
			DiagnosticIds.UseOfPossiblyUninitializedVariable,
			message,
			DiagnosticSeverity.Error));
	}

	// The support types follow.

	/// <summary>
	/// Stores a break target label and the break states routed to that target.
	/// </summary>
	private abstract class FlowFrameBase(string? label)
	{
		public string? Label { get; } = label;

		public List<State> Breaks { get; } = [];
	}

	/// <summary>
	/// Adds continue-edge states to the break target provided by the base frame.
	/// </summary>
	private sealed class LoopFrame(string? label) : FlowFrameBase(label)
	{
		public List<State> Continues { get; } = [];
	}

	/// <summary>
	/// Marks a labeled block as a break target that is not a continue target.
	/// </summary>
	private sealed class BlockFrame(string label) : FlowFrameBase(label)
	{
	}

	/// <summary>
	/// Marks a switch statement as a break target for its case exits.
	/// </summary>
	private sealed class SwitchFrame() : FlowFrameBase(null)
	{
	}

	/// <summary>
	/// Immutable flow state: definitely assigned projections plus the known active variant for
	/// each tagged-union storage location. Both are intersected at control-flow joins.
	/// </summary>
	private sealed class State(
		HashSet<MovePath> assigned,
		Dictionary<MovePath, string> activeVariants,
		InitializeDomainState? initialization = null)
	{
		/// <summary>
		/// Exact storage paths that are definitely assigned on every incoming path.
		/// </summary>
		public HashSet<MovePath> Assigned { get; } = assigned;

		/// <summary>
		/// Path to a tagged union mapped to the name of its definitely active variant.
		/// </summary>
		public IReadOnlyDictionary<MovePath, string> ActiveVariants { get; } = activeVariants;

		/// <summary>
		/// Canonical must-initialization projections consumed alongside the
		/// legacy path set. Each assigned path is an explicit exact place; no
		/// parent assignment fabricates child initialization.
		/// </summary>
		public InitializeDomainState Initialization { get; } = initialization ?? FromAssigned(assigned);

		/// <summary>
		/// Creates the empty flow state with no assigned paths or active variants.
		/// </summary>
		public State()
			: this([], [])
		{
		}

		/// <summary>
		/// Builds the canonical initialization domain by marking every assigned
		/// path's canonical projection initialized.
		/// </summary>
		private static InitializeDomainState FromAssigned(HashSet<MovePath> assigned)
		{
			var state = InitializeDomainState.Empty;

			foreach (var path in assigned)
			{
				state = state.MarkInitialized(path.Canonical);
			}

			return state;
		}
	}
}
