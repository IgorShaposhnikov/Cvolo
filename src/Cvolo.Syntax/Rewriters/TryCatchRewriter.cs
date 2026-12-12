using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Lowers every <c>try</c> statement and <c>catch</c> expression into the state-flag framework
/// described in <c>problems/Inc - Non-Allocating State-Flag Try-Catch and Catch-Expressions
/// Framework.md</c>. Runs BEFORE the defer rewriter so defers written inside try/catch bodies are
/// expanded on their final, post-lowering positions.
/// </summary>
/// <remarks>
/// Try lowering (per <c>try { ... } catch (E.V) {...}</c>):
/// — A <c>try</c> block becomes a labeled block with a compiler-generated label
///   (<c>__try_N: { ... }</c>). An error exit is a <c>break __try_N;</c> carrying the payload
///   through three kinds of state declared in front of the block: a fail flag
///   (<c>bool __try_failed_N</c>), a small integer discriminator (<c>int __try_tag_N</c>), and
///   one payload slot (<c>var E __try_err_N = default(E);</c>) per distinct error type.
/// — Every <c>Result</c>-producing step is lowered linearly inside the labeled block; no
///   if-gate cascade is emitted because a failing step <c>break</c>s out of the block.
///   <c>int x = F();</c> becomes <c>int x = default(int); var __try_res_N = F(); if
///   (__try_res_N is Err) { __try_err_E = __try_res_N.Err; __try_tag_N = i; __try_failed_N =
///   true; break __try_N; } x = __try_res_N.Ok;</c>.
/// — After the block, <c>if (__try_failed_N) { ... }</c> dispatches on <c>__try_tag_N</c> against
///   the clauses in source order; value patterns additionally compare the payload slot.
///   A type pattern with a binding reads the slot into the bound name. A bare <c>catch</c>
///   becomes the trailing else.
/// — Clauses must cover every error type the block can emit (CVL1057); no implicit bubbling is
///   performed. Duplicate clauses are CVL1053, subsumed clauses CVL1054, non-<c>[Error]</c>
///   pattern types CVL1059, and value patterns over non-<c>enum</c> types CVL1067.
/// — <c>defer</c> declared inside the <c>try</c> binds to the labeled block and runs exactly once
///   on its single exit (fallthrough, error break, user break/continue, or return) via the
///   existing defer machinery.
/// Catch-expression lowering (only at statement seams — a whole initializer, a whole assignment
/// right-hand side, a whole return operand, or a whole expression statement):
///   <c>var __catch_res_N = X; if (__catch_res_N is Err e) { handler } else { dst = __catch_res_N.Ok; }</c>
/// where the handler either evaluates the literal fallback or runs the arrow lambda. A lambda
/// body must end with an explicit <c>return</c> (CVL1058); that return yields the recovered value.
/// Nested catch expressions anywhere else are rejected with CVL1051. The pass is idempotent
/// (its output contains no try/catch nodes).
/// </remarks>
public sealed class TryCatchRewriter(
	DiagnosticBag diagnostics,
	CompilationContext fileContext,
	DeclarationIndex? declarationIndex, bool preserveBoundTry = false) : AstRewriterBase
{
	private readonly DiagnosticBag _diagnostics = diagnostics;
	private readonly CompilationContext _fileContext = fileContext;
	private readonly DeclarationIndex? _declarationIndex = declarationIndex;
	private readonly HashSet<TryStatementSyntax> _deferredTries = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<SyntaxNode> _deferredCatchSeams = new(ReferenceEqualityComparer.Instance);
	private int? _catchSourceStart;
	private SelectedTryLowering? _selected;
	private readonly Dictionary<IsPatternExpressionSyntax, string> _selectedGuards = new(ReferenceEqualityComparer.Instance);
	private readonly List<SelectedTryHandler> _selectedHandlers = [];
	private readonly Dictionary<CallExpressionSyntax, BreakStatementSyntax> _selectedErrorExits = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<MemberAccessExpressionSyntax, string> _selectedConsumedPayloads = new(ReferenceEqualityComparer.Instance);
	private SelectedTryExecution? _execution;

	private int _tempCounter;

	private const string CatchRequiresResultMessage =
		"The `catch` operator requires a valid left-hand expression or a `try` block yielding a `Result` shape.";
	private const string CatchLambdaMissingReturnMessage =
		"Lambda catch body must end with a `return` statement.";

	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is CompilationUnitSyntax unit && preserveBoundTry)
		{
			foreach (var function in (unit.NamespaceDeclaration?.Members ?? unit.Members).OfType<FunctionDeclarationSyntax>())
			{
				if (CanDeferToBinding(function))
					_deferredTries.UnionWith(Descendants(function.Body).OfType<TryStatementSyntax>());

				_deferredCatchSeams.UnionWith(SelectDeferredCatchSeams(function));
			}
		}

		if (node is BlockStatementSyntax block)
			return RewriteBlock(block);

		if (node is TryStatementSyntax tryStmt)
		{
			if (!_deferredTries.Contains(tryStmt))
				return LowerTryStatement(tryStmt);

			foreach (var attempt in Descendants(tryStmt).OfType<TryStatementSyntax>())
			{
				if (attempt.FinallyBody is { } cleanup)
					ValidateFinallyBody(cleanup);
			}

			return tryStmt;
		}

		if (_deferredCatchSeams.Contains(node))
			return node;

		// Statement-seam catch expressions are consumed here; a catch reaching the generic
		// rewrite path below is nested inside a larger expression and is not supported.
		if (TryBuildSeamRewriter(node) is { } seam)
			return seam;

		if (node is CatchExpressionSyntax nestedCatcher)
		{
			Report(nestedCatcher.Span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);
			return node;
		}

		return base.Rewrite(node);
	}

	/// <summary>
	/// Admits concrete free bodies for the selected Result projection. The
	/// ordinary defer pass handles source exits before binding, leaving only
	/// the generated Result error edge to the selected lowering.
	/// </summary>
	private static bool CanDeferToBinding(FunctionDeclarationSyntax function)
	{
		if (!function.HasBody || function.GenericParameters.Count != 0
			|| function.Parameters.Any(parameter => !IsClosedScalar(parameter.Type)))
			return false;

		var nodes = Descendants(function.Body).ToArray();
		// Preserve the checked control-flow seam for unbound reference
		// factories as well. Binding and MIR must still establish the
		// concrete return type, call effects and exact backing selection.
		var heapReferenceReturn = function.Modifier == SafetyTier.Unbound
			&& (function.ReturnType.StartsWith("ref ", StringComparison.Ordinal)
				|| function.ReturnType.StartsWith("refvar ", StringComparison.Ordinal))
			&& nodes.Any(node => node is HeapAllocationExpressionSyntax);
		if (!IsClosedScalar(function.ReturnType) && !heapReferenceReturn)
			return false;

		var attempts = nodes.OfType<TryStatementSyntax>().ToArray();
		// Targeted defer registrations retain their lexical owner in the
		// shared registry. A checked error exits only the try body, not
		// an enclosing labeled activation with pending registrations.
		if (attempts.Length == 0 || nodes.Any(node => node is LambdaExpressionSyntax
			|| node is DeferStatementSyntax or CatchExpressionSyntax && Descendants(node).OfType<TryStatementSyntax>().Any()))
			return false;

		// A selected try preserves its original child statements. Require
		// every explicit catch in the function to have an admitted seam
		// before selecting a try which contains one.
		if (attempts.Any(attempt => Descendants(attempt).OfType<CatchExpressionSyntax>().Any())
			&& SelectLexicalCatchSeams(function).Count == 0)
			return false;

		// The legacy ownership traversal does not yet model switch or unsafe
		// bodies. Do not enlarge its unsupported execution surface here.
		if (nodes.Any(node => node is SwitchStatementSyntax or UnsafeBlockStatementSyntax
			&& Descendants(node).OfType<TryStatementSyntax>().Any()))
			return false;

		foreach (var attempt in attempts)
		{
			if (attempt.CatchClauses.Count == 0)
				return false;

			var bodyNodes = Descendants(attempt).ToArray();
			// Labeled exits still use the legacy flow solver. Ordinary
			// defers are captured by the shared registry at each potential step.
			if (bodyNodes.Any(node => node is BreakStatementSyntax { TargetLabel: not null }
				|| node is ContinueStatementSyntax { Label: not null }))
				return false;

			// An explicit catch in a shared finally consumes its own Result.
			// Keep cloned finally occurrences on the legacy route until each
			// generated copy has its own selected execution identity.
			if (attempt.FinallyBody is { } finalBody
				&& Descendants(finalBody).OfType<CatchExpressionSyntax>().Any()
				&& (bodyNodes.Any(node => node is ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax)
					|| Descendants(finalBody).OfType<CatchExpressionSyntax>().Any(catcher => catcher.Lambda is not null)))
				return false;

			if (function.ReturnType == "void" && bodyNodes.Any(node => node is ReturnStatementSyntax { Expression: CatchExpressionSyntax }))
				return false;

			foreach (var seam in bodyNodes.OfType<BlockStatementSyntax>().SelectMany(block => block.Statements))
			{
				if (GetCatchSeam(seam)?.Lambda is { } lambda && !HasIsolatedCatchTail(seam, lambda.Body))
					return false;
			}

			// A cleanup containing another selected try cannot yet be cloned
			// into multiple exit sites without a distinct generated origin.
			if (attempt.FinallyBody is { } cleanup
				&& Descendants(cleanup).OfType<TryStatementSyntax>().Any()
				&& bodyNodes.Any(node => node is ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Retains complete statement seams in concrete lexical blocks, including
	/// branches and loop bodies. Disjoint selected try regions may coexist.
	/// Seams can coexist with enclosing defers. Handler-local registrations
	/// are admitted when the value can be staged with its written destination
	/// type, the callable's declared return type, or when the tail is discarded.
	/// Literal and isolated arrow seams inside admitted try bodies retain their own selection.
	/// Catch occurrences in cloned cleanup still use the legacy route.
	/// </summary>
	private static IReadOnlyList<SyntaxNode> SelectDeferredCatchSeams(FunctionDeclarationSyntax function)
	{
		if (!function.HasBody || function.GenericParameters.Count != 0
			|| Descendants(function.Body).OfType<TryStatementSyntax>().Any() && !CanDeferToBinding(function))
			return [];

		return SelectLexicalCatchSeams(function);
	}

	/// <summary>
	/// Checks catch seam eligibility independently of try selection, so
	/// preserving a selected try cannot accidentally bypass a catch gate.
	/// </summary>
	private static IReadOnlyList<SyntaxNode> SelectLexicalCatchSeams(FunctionDeclarationSyntax function)
	{
		var nodes = Descendants(function.Body).ToArray();
		if (nodes.Any(node => node is LambdaExpressionSyntax))
			return [];

		var seams = nodes.OfType<BlockStatementSyntax>().SelectMany(block => block.Statements)
			.Where(statement => GetCatchSeam(statement) is not null).ToArray();
		if (seams.Length == 0 || nodes.OfType<CatchExpressionSyntax>().Count() != seams.Length
			|| seams.Any(statement => statement is ExpressionStatementSyntax
				{ Expression: BinaryExpressionSyntax { Operator: "=", Right: CatchExpressionSyntax, Left: not IdentifierExpressionSyntax } })
			|| seams.Any(statement => Descendants(GetCatchSeam(statement)!).OfType<CatchExpressionSyntax>().Skip(1).Any()))
			return [];

		var defers = nodes.OfType<DeferStatementSyntax>().ToArray();
		if (defers.Length > 0 && (seams.Any(statement => statement is ReturnStatementSyntax
				&& function.ReturnType == "void"
			|| GetCatchSeam(statement)!.Lambda is { } lambda && !HasIsolatedCatchTail(statement, lambda.Body))
			|| defers.Any(defer => Descendants(defer).OfType<CatchExpressionSyntax>().Any())))
			return [];

		return seams;
	}

	/// <summary>
	/// A terminal arrow return is a value boundary, not a callable exit.
	/// Direct untargeted defers belong to the handler itself. Assignment
	/// staging receives the destination type during binding. Other control
	/// transfers retain the legacy route.
	/// </summary>
	private static bool HasIsolatedCatchTail(SyntaxNode statement, BlockStatementSyntax body)
	{
		var nodes = Descendants(body).ToArray();
		if (body.Statements.LastOrDefault() is not ReturnStatementSyntax { Expression: not null }
			|| nodes.OfType<ReturnStatementSyntax>().Count() != 1
			|| nodes.Any(node => node is BreakStatementSyntax or ContinueStatementSyntax))
			return false;

		var defers = nodes.OfType<DeferStatementSyntax>().ToArray();
		if (defers.Length == 0)
			return true;

		return defers.All(defer => defer.TargetLabel is null && body.Statements.Contains(defer))
			&& statement is VariableDeclarationSyntax { Type: not null }
				or ReturnStatementSyntax
				or ExpressionStatementSyntax { Expression: CatchExpressionSyntax }
				or ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax } };
	}

	/// <summary>
	/// Identifies the existing four statement seams without inspecting or
	/// predicting the operand's semantic return type.
	/// </summary>
	public static CatchExpressionSyntax? GetCatchSeam(SyntaxNode statement)
	{
		return statement switch
		{
			VariableDeclarationSyntax { Initializer: CatchExpressionSyntax catcher } => catcher,
			ExpressionStatementSyntax { Expression: CatchExpressionSyntax catcher } => catcher,
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Right: CatchExpressionSyntax catcher } } => catcher,
			ReturnStatementSyntax { Expression: CatchExpressionSyntax catcher } => catcher,
			_ => null
		};
	}

	private static bool IsClosedScalar(string type)
	{
		return type is "void" or "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or "float" or "double" or "char";
	}

	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		yield return node;
		foreach (var child in node.GetChildren())
		{
			foreach (var descendant in Descendants(child))
				yield return descendant;
		}
	}

	/// <summary>
	/// Lowers a completed selected plan rather than consulting a declaration
	/// index. All source statements and call occurrences retain their identity.
	/// The returned private tree is bound only at its generated nodes.
	/// </summary>
	public SelectedTryExecution LowerSelectedTry(TryStatementSyntax statement, SelectedTryLowering selected)
	{
		if (_selected is not null)
			throw new InvalidOperationException("Selected try lowering requires a fresh site.");

		_selected = selected;
		_selectedGuards.Clear();
		_selectedHandlers.Clear();
		_selectedErrorExits.Clear();
		_selectedConsumedPayloads.Clear();
		_execution = null;
		try
		{
			LowerTryStatement(statement);
			return _execution ?? throw new InvalidOperationException("Selected try did not produce an execution view.");
		}
		finally
		{
			_selected = null;
		}
	}

	private BlockStatementSyntax RewriteBlock(BlockStatementSyntax block)
	{
		var rewrittenStatements = new List<SyntaxNode>();
		foreach (var stmt in block.Statements)
			rewrittenStatements.AddRange(RewriteStatements(stmt));
		return new BlockStatementSyntax(block.Span, rewrittenStatements)
		{
			DeferredAction = block.DeferredAction,
			IsDeferRegistration = block.IsDeferRegistration,
			IsFinallyExitCopy = block.IsFinallyExitCopy,
			CleanupExit = block.CleanupExit,
			StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
		};
	}

	/// <summary>
	/// Rewrites a single statement and splices any <see cref="SplicedStatementListSyntax"/>
	/// result (used by the declaration seam so the hoisted target variable is emitted at
	/// block scope, not nested inside the dispatch block).
	/// </summary>
	private IEnumerable<SyntaxNode> RewriteStatements(SyntaxNode stmt)
	{
		var result = Rewrite(stmt);
		return result is SplicedStatementListSyntax list ? list.Statements : [result];
	}

	/// <summary>Marker node expanded by <see cref="RewriteStatements"/>; never reaches later passes.</summary>
	private sealed class SplicedStatementListSyntax(TextSpan span, IReadOnlyList<SyntaxNode> statements) : SyntaxNode(span)
	{
		public override SyntaxKind Kind => SyntaxKind.BlockStatement;
		public IReadOnlyList<SyntaxNode> Statements { get; } = statements;
		public override IEnumerable<SyntaxNode> GetChildren() => Statements;
	}

	/// <summary>
	/// Routes a statement whose expression contains a catch at a supported seam (the whole
	/// initializer, assignment right-hand side, return operand, or expression statement).
	/// </summary>
	private SyntaxNode? TryBuildSeamRewriter(SyntaxNode node)
	{
		switch (node)
		{
			case VariableDeclarationSyntax vd when vd.Initializer is CatchExpressionSyntax:
				return LowerCatchVarDecl(vd);
			case ExpressionStatementSyntax es when es.Expression is CatchExpressionSyntax:
				return LowerCatchWholeExprStatement(es);
			case ExpressionStatementSyntax es when es.Expression is BinaryExpressionSyntax { Operator: "=" } bin && bin.Right is CatchExpressionSyntax:
				return LowerCatchAssign(bin);
			case ReturnStatementSyntax rt when rt.Expression is CatchExpressionSyntax:
				return LowerCatchReturn(rt);
			default:
				return null;
		}
	}

	// ── try statement lowering

	private SyntaxNode LowerTryStatement(TryStatementSyntax tryStmt)
	{
		var span = tryStmt.Span;
		var failName = Fresh("__try_failed_");
		var tagName = Fresh("__try_tag_");
		var tryLabel = Fresh("__try_");
		var slotNames = new Dictionary<string, string>(StringComparer.Ordinal);
		var tagIndices = new Dictionary<string, int>(StringComparer.Ordinal);
		var slotDecls = new List<string>();

		var patterns = _selected is null ? AnalyzePatterns(tryStmt, span)
			: _selected.Catches.Select(pattern => new ClausePattern(pattern.Clause, pattern.ErrorKey, pattern.Variant,
				pattern.Clause.BindingName, pattern.Clause.IsBare, true, pattern.CoversError)).ToList();
		if (patterns.Count == 0)
		{
			// No usable clause; report. A `finally` (grammar currently allows it without a
			// catch) still lowers to a cleanup scope so its semantics are not silently dropped.
			Report(span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);
			var bodyOnly = new BlockStatementSyntax(span, [RewriteBlock(tryStmt.Body)]);
			return tryStmt.FinallyBody is { } finallyOnlyBody
				? WrapInFinallyScope(span, bodyOnly, finallyOnlyBody)
				: bodyOnly;
		}

		// 1. Coverage: every error type the steps can emit must appear in a clause (CVL1057).
		var emitted = new HashSet<string>(StringComparer.Ordinal);
		var emittedSpans = new Dictionary<string, TextSpan>(StringComparer.Ordinal);
		foreach (var rawStmt in tryStmt.Body.Statements)
		{
			if (TryGetStepCall(rawStmt, out var stepCall) && ResolveStepErrorType(stepCall) is { } err)
			{
				emitted.Add(err);
				emittedSpans.TryAdd(err, rawStmt.Span);
			}
		}

		var coveredTypes = new HashSet<string>(StringComparer.Ordinal);
		foreach (var pattern in patterns)
		{
			if (pattern.ErrorType is { } pt)
				coveredTypes.Add(pt);
		}

		var reported = new HashSet<string>(StringComparer.Ordinal);
		foreach (var err in emitted)
		{
			if (_selected is null && reported.Add(err) && !patterns.Any(p => p.IsBare) && !coveredTypes.Contains(err))
			{
				Report(emittedSpans[err],
					$"Error type `{err}` emitted inside this `try` block has no matching `catch` clause.",
					DiagnosticIds.CatchUnhandledErrorType);
			}
		}

		// 2. One payload slot + one tag index per distinct error type.
		foreach (var pattern in patterns)
		{
			if (pattern.ErrorType is { } t)
				EnsureTypeSlot(t, slotNames, tagIndices, slotDecls);
		}
		foreach (var err in emitted)
			EnsureTypeSlot(err, slotNames, tagIndices, slotDecls);

		// 3. State scalars declared in front of the labeled block.
		var scalarDecls = new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, true, "bool", failName, new BooleanLiteralExpressionSyntax(span, false)),
			new VariableDeclarationSyntax(span, true, "int", tagName, new IntegerLiteralExpressionSyntax(span, 0, "int")),
		};
		foreach (var errType in slotDecls)
		{
			var slotType = _selected is null ? errType : $"Option<{ErrorTypeName(errType)}>";
			scalarDecls.Add(new VariableDeclarationSyntax(span, true, slotType, slotNames[errType], new DefaultExpressionSyntax(span, slotType)));
		}

		// 4. The linear labeled-block body.
		var bodyStatements = new List<SyntaxNode>();
		foreach (var rawStmt in tryStmt.Body.Statements)
			bodyStatements.AddRange(LowerBodyStatement(rawStmt, tryLabel, failName, tagName, slotNames, tagIndices, span));

		var labeledBlock = new LabeledBlockStatementSyntax(span, tryLabel, new BlockStatementSyntax(span, bodyStatements));
		var cascade = BuildCascade(span, failName, tagName, slotNames, tagIndices, patterns);

		var dispatchStatements = new List<SyntaxNode>();
		dispatchStatements.AddRange(scalarDecls);
		dispatchStatements.Add(labeledBlock);
		dispatchStatements.Add(cascade);

		if (_selected is not null)
		{
			// The defer pass already spliced cleanup for explicit source exits.
			// The generated error break reaches dispatch, then this fallthrough
			// cleanup site. It does not exit the enclosing callable or loop.
			if (tryStmt.FinallyBody is { } cleanup)
				dispatchStatements.Add(cleanup);

			var executionBody = new BlockStatementSyntax(span, dispatchStatements);
			_execution = new SelectedTryExecution(executionBody,
				new Dictionary<IsPatternExpressionSyntax, string>(_selectedGuards, ReferenceEqualityComparer.Instance),
				scalarDecls.ToArray(), labeledBlock.Body, _selectedHandlers.ToArray(), tryStmt.FinallyBody)
			{
				ErrorExits = _selectedErrorExits.Values.ToArray(),
				ErrorExitsByCall = new Dictionary<CallExpressionSyntax, BreakStatementSyntax>(_selectedErrorExits, ReferenceEqualityComparer.Instance),
				ConsumedPayloads = new Dictionary<MemberAccessExpressionSyntax, string>(_selectedConsumedPayloads, ReferenceEqualityComparer.Instance)
			};
			return executionBody;
		}

		// Lower a finally block as a compiler-internal defer anchored to an outer scope that
		// encloses the whole dispatch site (spec §4.1). Error `break __try_N;` exits only the
		// inner labeled block, so the cleanup runs after catch dispatch has completed; returns
		// crossing the outer scope splice it through the defer rewriter's LIFO registry.
		return tryStmt.FinallyBody is { } finallyBody
			? WrapInFinallyScope(span, new BlockStatementSyntax(span, dispatchStatements), finallyBody)
			: new BlockStatementSyntax(span, dispatchStatements);
	}

	/// <summary>
	/// Wraps the lowered try/dispatch body in an outer labeled scope whose deferred cleanup is
	/// the <c>finally</c> block. The synthesized defer is compiler-internal: it opts out of
	/// value capture at registration (plain lexical references observe live state) and keeps
	/// <see cref="DeferStatementSyntax.IsBoundaryAware"/> set so inner scopes' cleanups always
	/// complete before it runs. The dispatch scope sits inside the finally scope, so the
	/// error <c>break</c> never triggers cleanup before catch dispatch.
	/// </summary>
	private SyntaxNode WrapInFinallyScope(TextSpan span, BlockStatementSyntax dispatchScopeBody, BlockStatementSyntax finallyBody)
	{
		// The finally body becomes a defer body, so it must obey the same control-flow
		// restrictions; enforcement happens on the raw source form before lowering (the
		// rewriter's own output is full of internal `break __try_N;` / nested defers that a
		// later walk would misreport).
		ValidateFinallyBody(finallyBody);

		var finallyLabel = Fresh("__try_finally_scope_");
		var dispatchLabel = Fresh("__try_dispatch_scope_");

		var dispatchScope = new LabeledBlockStatementSyntax(span, dispatchLabel, dispatchScopeBody);
		var finallyDefer = new DeferStatementSyntax(span, RewriteBlock(finallyBody), null, lexicalCapture: true, boundaryAware: true);
		var finallyScopeBody = new BlockStatementSyntax(span, [finallyDefer, dispatchScope]);

		return new BlockStatementSyntax(span,
		[
			new LabeledBlockStatementSyntax(span, finallyLabel, finallyScopeBody),
		]);
	}

	/// <summary>
	/// Mirrors <see cref="DeferRewriter"/>'s body validation for the <c>finally</c> block,
	/// which is lowered into a defer body: control flow may not leave it and <c>defer</c>
	/// cannot be nested inside it (reusing CVL1063/CVL1064, the defer diagnostics family).
	/// </summary>
	private void ValidateFinallyBody(SyntaxNode body)
	{
		switch (body)
		{
			case ReturnStatementSyntax ret:
				Report(ret.Span, "Control flow cannot leave a `finally` block.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case BreakStatementSyntax brk:
			case ContinueStatementSyntax cont:
				Report(body.Span, "Control flow cannot leave a `finally` block.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case DeferStatementSyntax nestedDefer:
				Report(body.Span, "`defer` cannot be nested inside a `finally` block.", DiagnosticIds.NestedDefer);
				ValidateFinallyBody(nestedDefer.Body);
				break;
			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
					ValidateFinallyBody(child);
				break;
			case IfStatementSyntax ifStmt:
				ValidateFinallyBody(ifStmt.ThenStatement);
				if (ifStmt.ElseClause is { } elseClause)
					ValidateFinallyBody(elseClause.Body);
				break;
			case WhileStatementSyntax whileStmt:
				ValidateFinallyBody(whileStmt.Body);
				break;
			case ForStatementSyntax forStmt:
				ValidateFinallyBody(forStmt.Body);
				break;
			case ForEachStatementSyntax forEach:
				ValidateFinallyBody(forEach.Body);
				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				ValidateFinallyBody(unsafeBlock.Body);
				break;
			case SwitchStatementSyntax sw:
				foreach (var c in sw.Cases)
				{
					foreach (var child in c.Body)
						ValidateFinallyBody(child);
				}
				break;
			case LabeledBlockStatementSyntax labeled:
				ValidateFinallyBody(labeled.Body);
				break;
		}
	}

	/// <summary>
	/// Analyzes the clause patterns: classification, CVL1053/1054/1059/1067 checks.
	/// </summary>
	private List<ClausePattern> AnalyzePatterns(TryStatementSyntax tryStmt, TextSpan span)
	{
		var patterns = new List<ClausePattern>();
		var seenKeys = new HashSet<string>(StringComparer.Ordinal);
		var coveredTypes = new HashSet<string>(StringComparer.Ordinal);
		var bareSeen = false;

		foreach (var clause in tryStmt.CatchClauses)
		{
			string? errorType = null;
			string? variant = null;

			if (!clause.IsBare)
			{
				var text = clause.ErrorTypeName!;
				var segments = text.Split('.');
				if (clause.BindingName is null && segments.Length >= 2
					&& _declarationIndex!.TryGetTypeKind(string.Join('.', segments[..^1]), out var kind))
				{
					var receiver = string.Join('.', segments[..^1]);
					errorType = receiver;
					variant = segments[^1];
					if (kind != "enum")
					{
						Report(clause.Span,
							$"Value-pattern `catch ({receiver}.{segments[^1]})` requires `{receiver}` to be an `enum`; `{receiver}` is a `{kind}`.",
							DiagnosticIds.CatchValuePatternOnNonEnum);
					}
					else if (!_declarationIndex!.HasErrorAttribute(receiver))
					{
						Report(clause.Span,
							$"`catch` pattern references type `{receiver}` which is not marked `[Error]`.",
							DiagnosticIds.CatchPatternNotErrorAttribute);
					}
				}
				else
				{
					errorType = text;
					if (_declarationIndex!.TryGetTypeKind(text, out _) && !_declarationIndex!.HasErrorAttribute(text))
					{
						Report(clause.Span,
							$"`catch` pattern references type `{text}` which is not marked `[Error]`.",
							DiagnosticIds.CatchPatternNotErrorAttribute);
					}
				}
			}

			// Duplicate pattern check (CVL1053).
			var key = clause.IsBare ? "__bare__"
				: variant is not null ? $"V:{errorType}.{variant}"
				: $"T:{errorType}";
			if (!seenKeys.Add(key))
			{
				Report(clause.Span,
					$"Duplicate `catch` block clause detected for pattern `{FormatPattern(clause, errorType, variant)}` within this try statement scope.",
					DiagnosticIds.DuplicateCatchClause);
			}

			// Unreachable clause check (CVL1054): a new clause covered by an earlier one.
			var unreachable = bareSeen || (!clause.IsBare && errorType is { } et && coveredTypes.Contains(et));
			if (unreachable)
			{
				Report(clause.Span,
					$"`catch` clause `{FormatPattern(clause, errorType, variant)}` is unreachable: an earlier clause already covers it.",
					DiagnosticIds.CatchUnreachableClause);
			}

			if (clause.IsBare)
				bareSeen = true;
			else if (variant is null && errorType is { } coveredType)
				coveredTypes.Add(coveredType);

			patterns.Add(new ClausePattern(clause, errorType, variant, clause.BindingName, clause.IsBare, !unreachable));
		}

		return patterns;
	}

	private static string FormatPattern(CatchClauseSyntax clause, string? errorType, string? variant) =>
		clause.IsBare ? "{ }"
		: clause.BindingName is not null ? $"{errorType} {clause.BindingName}"
		: variant is not null ? $"{errorType}.{variant}"
		: $"{errorType}";

	/// <summary>
	/// Returns true when <paramref name="stmt"/> is shaped like a Result-producing step.
	/// </summary>
	internal static bool TryGetStepCall(SyntaxNode stmt, out CallExpressionSyntax? stepCall)
	{
		stepCall = null;
		switch (stmt)
		{
			case VariableDeclarationSyntax { Initializer: CallExpressionSyntax call }:
				stepCall = call;
				return true;
			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call }:
				stepCall = call;
				return true;
			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Right: CallExpressionSyntax call } }:
				stepCall = call;
				return true;
			default:
				return false;
		}
	}

	/// <summary>
	/// Looks up the Result type arguments of a call in the index.
	/// </summary>
	private (string OkType, string ErrorType)? ResolveStepResultTypes(CallExpressionSyntax call)
	{
		if (_selected is not null)
		{
			return _selected.Steps.TryGetValue(call, out var step) && !step.IsRaw
				? (step.OkType, step.ErrorKey) : null;
		}

		var name = call.FunctionName;
		var writtenArguments = call.WrittenArgumentCount;
		return _declarationIndex!.ResultTypes(name, writtenArguments, call.TypeArguments)
			?? _declarationIndex!.ResultTypes(name.Split('.').Last(), writtenArguments, call.TypeArguments);
	}

	/// <summary>
	/// Looks up the error type of a <c>Result&lt;T, E&gt;</c>-returning call in the index.
	/// </summary>
	private string? ResolveStepErrorType(CallExpressionSyntax call) =>
		ResolveStepResultTypes(call)?.ErrorType;

	private void EnsureTypeSlot(
		string errorType,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		List<string> slotDecls)
	{
		if (slotNames.ContainsKey(errorType))
			return;
		slotNames[errorType] = Fresh("__try_err_");
		tagIndices[errorType] = slotDecls.Count;
		slotDecls.Add(errorType);
	}

	/// <summary>
	/// Lowers a single statement inside the labeled try block. Typed Result-call declarations
	/// and expression statements that call (or assign the result of) a Result function become
	/// checked steps; everything else is rewritten linearly without gates.
	/// </summary>
	private IEnumerable<SyntaxNode> LowerBodyStatement(
		SyntaxNode rawStmt,
		string tryLabel,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		TextSpan span)
	{
		switch (rawStmt)
		{
			case VariableDeclarationSyntax vd when vd.Initializer is CallExpressionSyntax call:
				{
					var resolved = ResolveStepResultTypes(call);
					if (resolved is not { } types)
						return [_selected is null ? Rewrite(vd) : vd];

					if (_selected is not null)
						return ResultStep(span, tryLabel, failName, tagName, slotNames, tagIndices, call, types.ErrorType, null, vd);

					var dstType = vd.Type;
					if (dstType is null)
					{
						// "var x = F();" infers the Ok type from the indexed Result signature.
						dstType = types.OkType;
						if (string.IsNullOrEmpty(dstType))
						{
							// Result step without a usable Ok type: dispatch-only, skip the binding.
							return ResultStep(span, tryLabel, failName, tagName, slotNames, tagIndices, call, types.ErrorType, null);
						}
					}

					return ResultStepTargetedDecl(span, tryLabel, failName, tagName, slotNames, tagIndices, dstType, vd.Name, call, types.ErrorType);
				}
			case ExpressionStatementSyntax es when es.Expression is CallExpressionSyntax stepCall:
				{
					var exprErr = ResolveStepErrorType(stepCall);
					return exprErr is { }
						? ResultStep(span, tryLabel, failName, tagName, slotNames, tagIndices, stepCall, exprErr, null)
						: [_selected is null ? Rewrite(es) : es];
				}
			case ExpressionStatementSyntax es when es.Expression is BinaryExpressionSyntax { Operator: "=", Right: CallExpressionSyntax assignCall } bin:
				{
					var assignErr = ResolveStepErrorType(assignCall);
					return assignErr is { }
						? ResultStep(span, tryLabel, failName, tagName, slotNames, tagIndices, assignCall, assignErr, _selected is not null && bin.Left is IdentifierExpressionSyntax { Name: "_" } ? null : bin.Left)
						: [_selected is null ? Rewrite(es) : es];
				}
			default:
				return [_selected is null ? Rewrite(rawStmt) : rawStmt];
		}
	}

	private List<SyntaxNode> ResultStepTargetedDecl(
		TextSpan span,
		string tryLabel,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		string dstType,
		string dstName,
		ExpressionSyntax operand,
		string errType)
	{
		var statements = new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, true, dstType, dstName, new DefaultExpressionSyntax(span, dstType)),
		};
		statements.AddRange(ResultStep(span, tryLabel, failName, tagName, slotNames, tagIndices, operand, errType, Identifier(span, dstName)));
		return statements;
	}

	/// <summary>
	/// Emits <c>var __try_res_N = call; if (__try_res_N is Err) { slot = res.Err; tag = i;
	/// failed = true; break __try_N; } [dst = __try_res_N.Ok;]</c>. When <paramref name="dst"/>
	/// is null (a standalone call statement) the Ok branch is omitted.
	/// </summary>
	private List<SyntaxNode> ResultStep(
		TextSpan span,
		string tryLabel,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		ExpressionSyntax operand,
		string errType,
		ExpressionSyntax? dst, VariableDeclarationSyntax? declaration = null)
	{
		var resName = Fresh("__try_res_");
		var slotName = slotNames[errType];
		var tagIndex = tagIndices[errType];

		var errorPayload = MemberField(resName, "Err", _selected is null ? null : operand.Span);
		if (_selected is not null && operand is CallExpressionSyntax errorCall
			&& _selected.Steps.TryGetValue(errorCall, out var errorStep) && errorStep.ConsumeOwnedError)
			_selectedConsumedPayloads.Add(errorPayload, resName);

		var errorStatements = new List<SyntaxNode>
		{
			_selected is null ? AssignStatement(span, slotName, errorPayload)
				: new ExpressionStatementSyntax(span, new BinaryExpressionSyntax(span, MemberField(slotName, "Some", operand.Span), "=", errorPayload)),
			AssignStatement(span, tagName, new IntegerLiteralExpressionSyntax(span, (ulong)tagIndex, "int")),
			AssignStatement(span, failName, new BooleanLiteralExpressionSyntax(span, true)),
		};

		if (_selected is not null && operand is CallExpressionSyntax call
			&& _selected.Steps.TryGetValue(call, out var step) && step.ErrorCleanup is { } cleanup)
			errorStatements.Add(cleanup);

		var errorExit = new BreakStatementSyntax(span, tryLabel);
		errorStatements.Add(errorExit);
		if (_selected is not null && operand is CallExpressionSyntax selectedCall)
			_selectedErrorExits.Add(selectedCall, errorExit);

		ElseClauseSyntax? elseClause = null;
		MemberAccessExpressionSyntax? successPayload = null;
		if (dst is not null)
		{
			successPayload = MemberField(resName, "Ok", _selected is null ? null : operand.Span);
			var okAssign = new ExpressionStatementSyntax(span, new BinaryExpressionSyntax(span, dst, "=", successPayload));
			elseClause = new ElseClauseSyntax(span, new BlockStatementSyntax(span, [okAssign]));
		}

		var guard = new IsPatternExpressionSyntax(span, Identifier(resName), "Err", null);
		if (_selected is not null)
			_selectedGuards.Add(guard, errType);

		var statements = new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, false, null, resName, operand),
			new IfStatementSyntax(span,
				guard,
				new BlockStatementSyntax(span, errorStatements),
				elseClause),
		};
		if (declaration is not null)
		{
			successPayload = MemberField(resName, "Ok", operand.Span);
			statements.Add(new VariableDeclarationSyntax(declaration.Span, declaration.IsMutable, declaration.Type, declaration.Name,
				successPayload, declaration.IsExplicitVal));
		}

		if (successPayload is not null && operand is CallExpressionSyntax checkedCall && _selected is not null
			&& _selected.Steps.TryGetValue(checkedCall, out var checkedStep) && checkedStep.ConsumeOwnedSuccess)
			_selectedConsumedPayloads.Add(successPayload, resName);

		// Keep a discarded owning Result in its own full-expression
		// scope. On Ok it is destroyed before the next step; on Err the
		// existing labeled exit still reaches the selected dispatch.
		if (operand is CallExpressionSyntax discardedCall && _selected is not null
			&& _selected.Steps.TryGetValue(discardedCall, out var discardedStep) && discardedStep.DiscardOwnedResult)
			return [new BlockStatementSyntax(span, statements)];

		return statements;
	}

	/// <summary>
	/// Builds the post-block dispatch <c>if (__try_failed_N) { ... }</c>. Clauses are evaluated
	/// in source order as an else-if chain; value patterns also compare the payload slot, type
	/// patterns only the tag, and the first bare catch becomes the trailing else.
	/// </summary>
	private SyntaxNode BuildCascade(
		TextSpan span,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		List<ClausePattern> patterns)
	{
		BlockStatementSyntax? bareBody = null;
		foreach (var pattern in patterns)
		{
			if (pattern.IsBare)
			{
				bareBody = _selected is null ? RewriteBlock(pattern.Clause.Body) : pattern.Clause.Body;
				if (_selected is not null)
					bareBody = DiscardUnboundErrors(bareBody, slotNames, _selected.Steps.Values.Where(step => step.ConsumeOwnedError).Select(step => step.ErrorKey).Distinct());

				break;
			}
		}

		SyntaxNode? chain = null;
		for (var i = patterns.Count - 1; i >= 0; i--)
		{
			var pattern = patterns[i];
			if (!pattern.Reachable || pattern.IsBare)
				continue;

			ExpressionSyntax cond = pattern.Variant is not null
				? new BinaryExpressionSyntax(pattern.Clause.Span,
					new BinaryExpressionSyntax(pattern.Clause.Span, Identifier(tagName), "==",
						new IntegerLiteralExpressionSyntax(pattern.Clause.Span, (ulong)tagIndices[pattern.ErrorType!], "int")),
					"&&",
					new BinaryExpressionSyntax(pattern.Clause.Span, ErrorPayload(slotNames[pattern.ErrorType!], pattern.Clause.Span), "==",
						VariantPathExpression(pattern.Clause.Span, $"{ErrorTypeName(pattern.ErrorType!)}.{pattern.Variant}".Split('.'))))
				: new BinaryExpressionSyntax(pattern.Clause.Span, Identifier(tagName), "==",
					new IntegerLiteralExpressionSyntax(pattern.Clause.Span, (ulong)tagIndices[pattern.ErrorType!], "int"));

			if (_selected is not null)
			{
				var hasPayload = new IsPatternExpressionSyntax(pattern.Clause.Span, Identifier(slotNames[pattern.ErrorType!]), "Some");
				cond = new BinaryExpressionSyntax(pattern.Clause.Span, hasPayload, "&&", cond);
			}

			var body = BuildClauseBody(pattern, slotNames);
			if (_selected is not null)
				_selectedHandlers.Insert(0, new SelectedTryHandler(pattern.ErrorType, pattern.CoversError, cond, body));

			chain = new IfStatementSyntax(pattern.Clause.Span, cond, body,
				chain is null
					? (bareBody is null ? null : new ElseClauseSyntax(pattern.Clause.Span, bareBody))
					: new ElseClauseSyntax(pattern.Clause.Span, new BlockStatementSyntax(pattern.Clause.Span, [chain])));
		}

		if (_selected is not null && bareBody is not null)
			_selectedHandlers.Add(new SelectedTryHandler(null, true, null, bareBody));

		if (chain is null)
			chain = bareBody ?? new BlockStatementSyntax(span, []);

		return new IfStatementSyntax(span, Identifier(failName), new BlockStatementSyntax(span, [chain]), null);
	}

	private BlockStatementSyntax BuildClauseBody(ClausePattern pattern, Dictionary<string, string> slotNames)
	{
		var body = _selected is null ? RewriteBlock(pattern.Clause.Body) : pattern.Clause.Body;
		if (pattern.Binding is { } binding)
		{
			var slot = slotNames[pattern.ErrorType!];
			var payload = ErrorPayload(slot, pattern.Clause.Span);
			if (payload is MemberAccessExpressionSyntax member && _selected is not null
				&& _selected.Catches.Any(handler => ReferenceEquals(handler.Clause, pattern.Clause) && handler.ConsumeOwnedBinding))
				_selectedConsumedPayloads.Add(member, slot);

			var statements = new List<SyntaxNode>
			{
				new VariableDeclarationSyntax(pattern.Clause.Span, false, ErrorTypeName(pattern.ErrorType!), binding, payload),
			};
			statements.AddRange(body.Statements);
			return new BlockStatementSyntax(pattern.Clause.Span, statements);
		}

		if (_selected is not null && pattern.ErrorType is { } error && _selected.Steps.Values.Any(step => step.ConsumeOwnedError && step.ErrorKey == error))
			return DiscardUnboundErrors(body, slotNames, [error]);

		return body;
	}

	/// <summary>
	/// A selected unbound error ends at dispatch, before handler work.
	/// Reset the compatibility Option slots using ordinary tag-aware
	/// replacement. Only the actual Some carries a destruction obligation;
	/// no inactive error payload is read or constructed.
	/// </summary>
	private BlockStatementSyntax DiscardUnboundErrors(BlockStatementSyntax body, Dictionary<string, string> slotNames, IEnumerable<string> errors)
	{
		var statements = new List<SyntaxNode>();
		foreach (var error in errors)
		{
			var type = $"Option<{ErrorTypeName(error)}>";
			statements.Add(AssignStatement(body.Span, slotNames[error], new DefaultExpressionSyntax(body.Span, type)));
		}

		if (statements.Count == 0)
			return body;

		statements.AddRange(body.Statements);
		return new BlockStatementSyntax(body.Span, statements);
	}

	private ExpressionSyntax ErrorPayload(string slot, TextSpan span)
	{
		return _selected is null ? Identifier(slot) : MemberField(slot, "Some", span);
	}

	private string ErrorTypeName(string key)
	{
		return _selected is null ? key : _selected.ErrorTypes[key];
	}

	private static ExpressionSyntax VariantPathExpression(TextSpan span, string[] segments)
	{
		ExpressionSyntax current = new IdentifierExpressionSyntax(span, segments[0]);
		for (var i = 1; i < segments.Length; i++)
			current = new MemberAccessExpressionSyntax(span, current, segments[i]);
		return current;
	}

	/// <summary>
	/// Projects a bound catch seam using its original operand once. The
	/// producer validates the Result shape on the generated temporary before
	/// validating the dispatch; no candidate lookup occurs here.
	/// </summary>
	public SelectedCatchExecution LowerSelectedCatch(SyntaxNode statement, CatchExpressionSyntax catcher)
	{
		_catchSourceStart = statement.Span.Start;
		try
		{
			var span = statement.Span;
			var resultName = Fresh("__catch_res_");
			var temporary = new VariableDeclarationSyntax(span, false, null, resultName, catcher.Operand);
			var statements = new List<SyntaxNode> { temporary };
			IfStatementSyntax dispatch;
			MemberAccessExpressionSyntax? successPayload = null;
			if (statement is ReturnStatementSyntax)
			{
				var errStatements = catcher.Lambda is { } lambda
					? LambdaBodyStatements(lambda.Body, span, tail => new ReturnStatementSyntax(span, tail), dropTail: false)
					: [new ReturnStatementSyntax(span, catcher.Fallback)];
				dispatch = new IfStatementSyntax(span,
					new IsPatternExpressionSyntax(span, Identifier(span, resultName), "Err", catcher.Lambda?.ErrorName),
					new BlockStatementSyntax(span, errStatements), null);
				statements.Add(dispatch);
				successPayload = MemberField(resultName, "Ok", catcher.Span);
				statements.Add(new ReturnStatementSyntax(span, successPayload));
			}
			else
			{
				string? destination = null;
				if (statement is VariableDeclarationSyntax variable)
				{
					if (variable.Type is null)
						Report(span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);
					else
						statements.Add(new VariableDeclarationSyntax(span, true, variable.Type, variable.Name, null));

					destination = variable.Name;
				}
				else if (statement is ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax target } }
					&& target.Name != "_")
				{
					destination = target.Name;
				}

				if (destination is not null)
					successPayload = MemberField(resultName, "Ok", catcher.Span);

				dispatch = (IfStatementSyntax)BuildCatchDispatch(span, destination, catcher, resultName, successPayload);
				statements.Add(dispatch);
			}

			return new SelectedCatchExecution(temporary, statements.ToArray(), (IsPatternExpressionSyntax)dispatch.Condition)
			{
				SuccessPayload = successPayload
			};
		}
		finally
		{
			_catchSourceStart = null;
		}
	}

	/// <summary>
	/// Replaces the copying pattern binding with an explicit consuming
	/// declaration on the selected Err edge. The already bound temporary
	/// and all original handler operations keep their source identities.
	/// </summary>
	public static SelectedCatchExecution BindSelectedCatchOwner(SelectedCatchExecution execution)
	{
		var previous = execution.Statements.OfType<IfStatementSyntax>().Single();
		var name = execution.Guard.BoundName ?? throw new InvalidOperationException("Expected an arrow catch binding.");
		var guard = new IsPatternExpressionSyntax(execution.Guard.Span, execution.Guard.Operand, "Err", null);
		var handler = (BlockStatementSyntax)previous.ThenStatement;
		var payload = MemberField(execution.Temporary.Name, "Err", guard.Span);
		var binding = new VariableDeclarationSyntax(guard.Span, true, null, name, payload);
		var body = new BlockStatementSyntax(handler.Span, [binding, .. handler.Statements]);
		var dispatch = new IfStatementSyntax(previous.Span, guard, body, previous.ElseClause);

		return execution with
		{
			Guard = guard,
			Statements = execution.Statements.Select(statement => ReferenceEquals(statement, previous) ? dispatch : statement).ToArray(),
			OwnedErrorBinding = binding
		};
	}

	/// <summary>
	/// Stages an assignment handler's terminal value before its local defer
	/// copies, using the destination type selected by binding. The final
	/// assignment remains the handler's value boundary.
	/// </summary>
	public static SelectedCatchExecution StageSelectedCatchHandlerTail(SelectedCatchExecution execution, string type)
	{
		var dispatch = execution.Statements.OfType<IfStatementSyntax>().Single();
		var handler = (BlockStatementSyntax)dispatch.ThenStatement;
		if (handler.Statements.Count < 2
			|| handler.Statements[^2] is not BlockStatementSyntax { DeferredAction: null } cleanup
			|| cleanup.Statements.Count == 0
			|| !cleanup.Statements.All(statement => statement is BlockStatementSyntax { DeferredAction: not null, IsDeferRegistration: false })
			|| handler.Statements[^1] is not ExpressionStatementSyntax
				{ Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax destination } tail })
			return execution;

		var stage = execution.Temporary.Name + "_handler_value";
		var slot = new VariableDeclarationSyntax(tail.Right.Span, false, type, stage, tail.Right);
		var body = new BlockStatementSyntax(handler.Span,
			[.. handler.Statements.SkipLast(2), slot, cleanup, AssignStatement(tail.Span, destination.Name, Identifier(tail.Right.Span, stage))]);
		var branch = new IfStatementSyntax(dispatch.Span, dispatch.Condition, body, dispatch.ElseClause);

		return execution with
		{
			Statements = execution.Statements.Select(statement => ReferenceEquals(statement, dispatch) ? branch : statement).ToArray()
		};
	}

	/// <summary>
	/// Stages the selected owning result in a private uninitialized slot.
	/// The handler finishes lexical cleanup before the written destination
	/// is replaced. Both arms retain their original selected operands.
	/// </summary>
	public static SelectedCatchExecution StageSelectedCatchAssignment(SelectedCatchExecution execution, string type, string destination)
	{
		var dispatch = execution.Statements.OfType<IfStatementSyntax>().Single();
		var handler = (BlockStatementSyntax)dispatch.ThenStatement;
		var failure = (BinaryExpressionSyntax)((ExpressionStatementSyntax)handler.Statements.Last()).Expression;
		var success = (BinaryExpressionSyntax)((ExpressionStatementSyntax)dispatch.ElseClause!.Body.Statements.Single()).Expression;
		var span = dispatch.Span;
		var stage = execution.Temporary.Name + "_value";
		var slot = new VariableDeclarationSyntax(span, true, type, stage, null);
		var err = new BlockStatementSyntax(handler.Span, [.. handler.Statements.SkipLast(1), AssignStatement(failure.Span, stage, failure.Right)]);
		var ok = new ElseClauseSyntax(span, new BlockStatementSyntax(span, [AssignStatement(success.Span, stage, success.Right)]));
		var branch = new IfStatementSyntax(span, dispatch.Condition, err, ok);
		return execution with
		{
			Statements = [execution.Temporary, slot, branch, AssignStatement(span, destination, Identifier(span, stage))]
		};
	}

	// ── catch expression lowering
	private SyntaxNode LowerCatchVarDecl(VariableDeclarationSyntax vd)
	{
		var span = vd.Span;
		var catcher = (CatchExpressionSyntax)vd.Initializer!;
		var statements = new List<SyntaxNode>();

		var dstName = vd.Name;
		if (vd.Type is not null)
			statements.Add(new VariableDeclarationSyntax(span, true, vd.Type, dstName, null));
		else
			Report(span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);

		statements.Add(LowerCatchDispatchCore(span, dstName, catcher));
		return new SplicedStatementListSyntax(span, statements);
	}

	private SyntaxNode LowerCatchAssign(BinaryExpressionSyntax assignment)
	{
		var span = assignment.Span;
		var catcher = (CatchExpressionSyntax)assignment.Right;
		return LowerCatchDispatchCore(span, ExpressionTargetName(assignment.Left), catcher);
	}

	private SyntaxNode LowerCatchWholeExprStatement(ExpressionStatementSyntax es)
	{
		var span = es.Span;
		var catcher = (CatchExpressionSyntax)es.Expression;
		return LowerCatchDispatchCore(span, null, catcher);
	}

	/// <summary>
	/// Declares the freshly-named result temp initialized from the operand and emits the dispatch.
	/// Shared by the declaration/assignment/whole-statement seams so each variant writes into an
	/// already-existing destination slot (or none) without re-declaring it.
	/// </summary>
	private SyntaxNode LowerCatchDispatchCore(TextSpan span, string? dstName, CatchExpressionSyntax catcher)
	{
		var resName = Fresh("__catch_res_");
		return new BlockStatementSyntax(span, new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, false, null, resName, catcher.Operand),
			BuildCatchDispatch(span, dstName, catcher, resName),
		});
	}

	private SyntaxNode LowerCatchReturn(ReturnStatementSyntax rt)
	{
		var span = rt.Span;
		var catcher = (CatchExpressionSyntax)rt.Expression!;
		var resName = Fresh("__catch_res_");

		var errStatements = catcher.Lambda is { } lambda
			? LambdaBodyStatements(lambda.Body, span, tailExpr => new ReturnStatementSyntax(span, tailExpr), dropTail: false)
			: [new ReturnStatementSyntax(span, catcher.Fallback)];

		var errBranch = new BlockStatementSyntax(span, errStatements);
		var okValue = MemberField(resName, "Ok");

		// The seam must be spliced at block scope so the trailing `return` is the LAST
		// statement of the enclosing body and EndsWithReturn recognizes it.
		return new SplicedStatementListSyntax(span,
		[
			new VariableDeclarationSyntax(span, false, null, resName, catcher.Operand),
			new IfStatementSyntax(span,
				new IsPatternExpressionSyntax(span, Identifier(resName), "Err", catcher.Lambda?.ErrorName),
				errBranch,
				null),
			new ReturnStatementSyntax(span, okValue),
		]);
	}

	/// <summary>
	/// Builds the dispatch <c>if (res is Err [e]) { handler } else { dst = res.Ok; }</c>. With a
	/// null destination (a whole expression statement) the Ok branch is omitted and the handler
	/// runs purely for its side effects.
	/// </summary>
	private SyntaxNode BuildCatchDispatch(TextSpan span, string? dstName, CatchExpressionSyntax catcher, string resName, MemberAccessExpressionSyntax? successPayload = null)
	{
		var errStatements = catcher.Lambda is { } lambda
			? LambdaBodyStatements(lambda.Body, span,
				dstName is not null
					? tailExpr => AssignStatement(span, dstName, tailExpr)
					: tailExpr => new ExpressionStatementSyntax(span, tailExpr),
				dropTail: dstName is null)
			: dstName is not null
				? [AssignStatement(span, dstName, catcher.Fallback!)]
				: catcher.Fallback is not null ? [new ExpressionStatementSyntax(span, catcher.Fallback)] : [];

		var errBranch = new BlockStatementSyntax(span, errStatements);
		var elseClause = dstName is null
			? null
			: new ElseClauseSyntax(span,
				new BlockStatementSyntax(span, [AssignStatement(span, dstName, successPayload ?? MemberField(resName, "Ok", _catchSourceStart is null ? null : catcher.Span))]));

		return new IfStatementSyntax(span,
			new IsPatternExpressionSyntax(span, Identifier(resName), "Err", catcher.Lambda?.ErrorName),
			errBranch,
			elseClause);
	}

	/// <summary>
	/// Rewrites a lambda body and projects its trailing <c>return</c> per the tail transformer.
	/// A body that is empty or does not end with a <c>return</c> statement is reported as CVL1058;
	/// when <paramref name="dropTail"/> is set (side-effect seam) the projected value statement is
	/// omitted and the body runs purely for its effects.
	/// </summary>
	private List<SyntaxNode> LambdaBodyStatements(
		BlockStatementSyntax body,
		TextSpan span,
		Func<ExpressionSyntax, SyntaxNode> tailTransform,
		bool dropTail)
	{
		var cloned = new List<SyntaxNode>(_catchSourceStart is null ? body.Statements.Select(Rewrite) : body.Statements);
		if (cloned.Count == 0 || cloned[^1] is not ReturnStatementSyntax { Expression: { } tailExpr })
		{
			Report(body.Span, CatchLambdaMissingReturnMessage, DiagnosticIds.CatchLambdaMissingReturn);
			return cloned.Where(s => s is not ReturnStatementSyntax).ToList();
		}

		cloned.RemoveAt(cloned.Count - 1);
		if (!dropTail)
			cloned.Add(tailTransform(tailExpr));
		return cloned;
	}

	private static string? ExpressionTargetName(ExpressionSyntax expr) =>
		expr is IdentifierExpressionSyntax id ? id.Name : null;

	// node factories
	private static IdentifierExpressionSyntax Identifier(string name) => new(new TextSpan(), name);

	private static IdentifierExpressionSyntax Identifier(TextSpan span, string name) => new(span, name);

	private static MemberAccessExpressionSyntax MemberField(string baseName, string fieldName, TextSpan? origin = null)
	{
		var span = origin ?? new TextSpan();
		return new MemberAccessExpressionSyntax(span, new IdentifierExpressionSyntax(span, baseName), fieldName);
	}

	private static ExpressionStatementSyntax AssignStatement(TextSpan span, string target, ExpressionSyntax value) =>
		new(span, new BinaryExpressionSyntax(span, new IdentifierExpressionSyntax(span, target), "=", value));

	private string Fresh(string prefix)
	{
		var sourceStart = _selected?.SourceStart ?? _catchSourceStart;
		return sourceStart is null ? $"{prefix}{_tempCounter++}" : $"{prefix}bound_{sourceStart}_{_tempCounter++}";
	}

	private void Report(TextSpan span, string message, string diagnosticId)
	{
		_diagnostics.Report(_fileContext, span, message, diagnosticId);
	}

	private sealed record ClausePattern(
		CatchClauseSyntax Clause,
		string? ErrorType,
		string? Variant,
		string? Binding,
		bool IsBare,
		bool Reachable, bool CoversError = false);
}
