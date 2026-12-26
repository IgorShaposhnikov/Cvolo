using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Lowers every <c>defer</c> statement into explicit LIFO splice sites. The rewriter walks
/// function bodies top-down with a live scope registry stack, so any control transfer
/// (return, break, continue, labeled multi-level jumps) splices exactly the defers of the
/// scopes it actually leaves — nothing more, nothing less.
/// </summary>
/// <remarks>
/// Semantics:
/// — A block's own defers fire in reverse registration order when the block exits naturally
///   or via any terminator inside it. A loop body is one such block, so its defers fire at
///   the end of every iteration.
/// — <c>defer label { ... }</c> anchors the action to the nearest enclosing block labeled
///   <c>label</c> (blocks and labeled loops alike); it fires when that scope exits.
/// — Free variables referenced by a defer body are captured by value at registration time:
///   a <c>val __defer_cap_N = x;</c> binding is emitted at the defer's original position and
///   the body reads the snapshot.
/// — <c>return</c> fires every registry from the jump site up to the function-body root. A
///   non-trivial return expression is materialized into a <c>val __defer_ret_N</c> temp so
///   the defers cannot observe it mid-evaluation.
/// — An unlabeled <c>break</c> inside a switch case fires every registry from the jump site
///   up to the switch's case scope (C-style: it exits the switch, not a surrounding loop).
/// — An unlabeled <c>break</c>/<c>continue</c> inside a loop body fires every registry from
///   the jump site up to and including the nearest enclosing loop's body scope.
/// — <c>break label;</c> fires every registry from the jump site up to and including the
///   targeted block/loop's body scope (LIFO), then transfers past the label.
/// Registered actions are cloned into the splice sites; the natural fall-through path of a
/// crossed scope never runs after a jump, so nothing can fire twice. The pass is idempotent.
/// </remarks>
public sealed class DeferRewriter(DiagnosticBag diagnostics, CompilationContext fileContext) : AstRewriterBase
{
	// Active block-scope registries, innermost last (top of the "stack"). Loop bodies and
	// labeled blocks carry their label here so label resolution is one lexical walk.
	private readonly List<ScopeRegistry> _registryStack = [];

	// Enclosing loop contexts used for break/continue defer splicing.
	private readonly Stack<LoopContext> _loopStack = [];

	// Enclosing switch splice bounds: each entry is the registry index the switch's case
	// bodies occupy. `break;` inside a switch case splices the case-local defers but leaves
	// the switch's enclosing block (and any outer loop) untouched.
	private readonly Stack<int> _switchFrames = [];

	private readonly DiagnosticBag _diagnostics = diagnostics;
	private readonly CompilationContext _fileContext = fileContext;

	private int _tempCounter;
	private string? _returnType;
	private bool _rewritingFinally;
	private readonly HashSet<string> _globalNames = new(StringComparer.Ordinal);

	private sealed class ScopeRegistry
	{
		public string? Label { get; set; }

		public bool IsLoopBody { get; set; }
		public bool IsSelectedFinally { get; init; }

		public List<SyntaxNode> Defers { get; } = [];
		public Dictionary<DeferStatementSyntax, (DeferSite Site, IReadOnlyList<VariableDeclarationSyntax> Captures)> DynamicRegistrations { get; } = new(ReferenceEqualityComparer.Instance);
	}

	private sealed class LoopContext(string? label, int bodyRegistryIndex)
	{
		public string? Label { get; } = label;

		// Index into (_registryStack) of the registry that forms this loop's body;
		// break/continue splice registries from the jump site down through this scope.
		public int BodyRegistryIndex { get; } = bodyRegistryIndex;
	}

	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		if (node is CompilationUnitSyntax unit)
		{
			CollectGlobalNames(unit);
			return base.Rewrite(unit);
		}

		if (node is FunctionDeclarationSyntax function)
		{
			var previous = _returnType;
			_returnType = function.ReturnType;
			try
			{
				return base.Rewrite(function);
			}
			finally
			{
				_returnType = previous;
			}
		}

		if (TryCatchRewriter.GetCatchSeam(node) is { Lambda: { } handler } selected
			&& handler.Body.Statements.Any(statement => statement is DeferStatementSyntax))
			return RewriteCatchWithLocalDefers(node, selected, handler);

		// The selected arrow tail produces a handler value rather than
		// leaving the enclosing callable. Never splice outer exit actions.
		if (node is CatchExpressionSyntax catcher && catcher.Lambda is not null)
			return catcher;

		if (node is TryStatementSyntax attempt)
			return RewriteSelectedTry(attempt);

		if (node is LabeledBlockStatementSyntax labeledBlock)
			return new LabeledBlockStatementSyntax(labeledBlock.Span, labeledBlock.Label, RewriteBlock(labeledBlock.Body, labeledBlock.Label));

		if (node is BlockStatementSyntax block)
			return RewriteBlock(block);

		if (node is ForStatementSyntax forStmt)
		{
			var ctx = new LoopContext(forStmt.Label, _registryStack.Count);
			_loopStack.Push(ctx);
			var body = RewriteBranch(forStmt.Body, forStmt.Label, isLoopBody: true);
			_loopStack.Pop();
			var init = (VariableDeclarationSyntax)Rewrite(forStmt.Initializer);
			var cond = (ExpressionSyntax)Rewrite(forStmt.Condition);
			var inc = (ExpressionSyntax)Rewrite(forStmt.Increment);
			return new ForStatementSyntax(forStmt.Span, init, cond, inc, body, forStmt.Label);
		}

		if (node is WhileStatementSyntax whileStmt)
		{
			var ctx = new LoopContext(whileStmt.Label, _registryStack.Count);
			_loopStack.Push(ctx);
			var body = RewriteBranch(whileStmt.Body, whileStmt.Label, isLoopBody: true);
			_loopStack.Pop();
			var cond = (ExpressionSyntax)Rewrite(whileStmt.Condition);
			return new WhileStatementSyntax(whileStmt.Span, cond, body, whileStmt.Label);
		}

		if (node is ForEachStatementSyntax forEach)
		{
			var ctx = new LoopContext(forEach.Label, _registryStack.Count);
			_loopStack.Push(ctx);
			var body = RewriteBranch(forEach.Body, forEach.Label, isLoopBody: true);
			_loopStack.Pop();
			var collection = (ExpressionSyntax)Rewrite(forEach.Collection);
			return new ForEachStatementSyntax(forEach.Span, forEach.BindingKind,
				forEach.ExplicitItemType, forEach.ItemName, collection,
				(BlockStatementSyntax)body, forEach.Label)
			{
				ItemTypeName = forEach.ItemTypeName,
				ItemBindingTypeName = forEach.ItemBindingTypeName,
				IsReferenceBinding = forEach.IsReferenceBinding,
				CurrentReturnsReference = forEach.CurrentReturnsReference,
				GetEnumeratorFunctionName = forEach.GetEnumeratorFunctionName,
				MoveNextFunctionName = forEach.MoveNextFunctionName,
				CurrentFunctionName = forEach.CurrentFunctionName,
				EnumeratorTypeName = forEach.EnumeratorTypeName,
				ArraySize = forEach.ArraySize,
				ExecutionOrigin = forEach.ExecutionOrigin
			};
		}

		if (node is IfStatementSyntax ifStmt)
		{
			var cond = (ExpressionSyntax)Rewrite(ifStmt.Condition);
			var then = RewriteBranch(ifStmt.ThenStatement);
			var elseClause = ifStmt.ElseClause != null
				? new ElseClauseSyntax(ifStmt.ElseClause.Span, (BlockStatementSyntax)RewriteBranch(ifStmt.ElseClause.Body))
				: null;
			return new IfStatementSyntax(ifStmt.Span, cond, then, elseClause);
		}

		if (node is SwitchStatementSyntax sw)
		{
			var expr = (ExpressionSyntax)Rewrite(sw.Expression);

			// Case bodies form a distinct registry layer: their defers fire on natural
			// exit or on a case-local break, but a break never runs the defers of the
			// switch's enclosing block.
			_switchFrames.Push(_registryStack.Count);
			var cases = new List<SwitchCaseSyntax>();
			try
			{
				foreach (var c in sw.Cases)
				{
					cases.Add(new SwitchCaseSyntax(c.Span, c.VariantName, c.VariableName, c.IsDefault,
						RewriteSwitchCaseBody(c.Body, c.Span)));
				}
			}
			finally
			{
				_switchFrames.Pop();
			}

			return new SwitchStatementSyntax(sw.Span, expr, cases);
		}

		if (node is DeferStatementSyntax)
		{
			// A defer appearing where a single statement is expected (e.g. `if (x) defer f();`):
			// process it inside its own scope so capture bindings and splicing behave normally.
			var blk = RewriteBlock(new BlockStatementSyntax(node.Span, [node]));
			return blk.Statements.Count == 1 ? blk.Statements[0] : blk;
		}

		if (node is ReturnStatementSyntax ret)
		{
			var spliced = SpliceReturn(ret);
			return spliced.Count == 1 ? spliced[0] : WrapSpliced(ret.Span, spliced);
		}

		if (node is BreakStatementSyntax or ContinueStatementSyntax)
		{
			var spliced = SpliceControlExit(node);
			return spliced.Count == 1 ? spliced[0] : WrapSpliced(node.Span, spliced);
		}

		if (node is VariableDeclarationSyntax declaration)
		{
			var initializer = declaration.Initializer is { } expression ? (ExpressionSyntax)Rewrite(expression) : null;
			return new VariableDeclarationSyntax(declaration.Span, declaration.IsMutable, declaration.Type,
				declaration.Name, initializer, declaration.IsExplicitVal)
			{
				IsBareTyped = declaration.IsBareTyped,
				CleanupOrigin = declaration.CleanupOrigin ?? declaration
			};
		}

		return base.Rewrite(node);
	}

	/// <summary>
	/// Rewrites only the handler prefix as a lexical block. A value seam
	/// stages its terminal expression in the written destination type before
	/// local cleanup; assignment staging is completed after binding selects
	/// the destination type. Discard never evaluates the terminal expression.
	/// The synthetic return remains the selected catch value boundary.
	/// </summary>
	private SyntaxNode RewriteCatchWithLocalDefers(SyntaxNode statement, CatchExpressionSyntax catcher, CatchLambdaExpressionSyntax handler)
	{
		var tail = (ReturnStatementSyntax)handler.Body.Statements[^1];
		var prefix = handler.Body.Statements.Take(handler.Body.Statements.Count - 1).ToList();
		var result = tail;
		if (statement is VariableDeclarationSyntax declaration)
		{
			var name = $"__defer_catch_value_{_tempCounter++}";
			var expression = tail.Expression!;
			prefix.Add(new VariableDeclarationSyntax(expression.Span, false, declaration.Type, name, expression));
			result = new ReturnStatementSyntax(tail.Span, new IdentifierExpressionSyntax(expression.Span, name));
		}

		var rewritten = RewriteBlock(new BlockStatementSyntax(handler.Body.Span, prefix));
		var body = new BlockStatementSyntax(handler.Body.Span, [.. rewritten.Statements, result]);
		var lambda = new CatchLambdaExpressionSyntax(handler.Span, handler.ErrorName, body);
		var selected = new CatchExpressionSyntax(catcher.Span, catcher.Operand, null, lambda);

		return statement switch
		{
			VariableDeclarationSyntax variable => new VariableDeclarationSyntax(variable.Span, variable.IsMutable, variable.Type,
				variable.Name, selected, variable.IsExplicitVal)
			{
				IsBareTyped = variable.IsBareTyped
			},
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax assignment } expression => new ExpressionStatementSyntax(
				expression.Span, new BinaryExpressionSyntax(assignment.Span, assignment.Left, assignment.Operator, selected)),
			ExpressionStatementSyntax expression => new ExpressionStatementSyntax(expression.Span, selected),
			_ => throw new InvalidOperationException("Unexpected selected catch seam with local defers.")
		};
	}

	/// <summary>
	/// A source try surviving the first rewriter is awaiting semantic Result
	/// selection. Register its lexical finally only while rewriting explicit
	/// exits from the body and handlers. The original cleanup remains the
	/// single fallthrough site; checked steps themselves are not transformed.
	/// </summary>
	private TryStatementSyntax RewriteSelectedTry(TryStatementSyntax attempt)
	{
		var registry = new ScopeRegistry { IsSelectedFinally = attempt.FinallyBody is not null };
		if (attempt.FinallyBody is { } cleanup)
			registry.Defers.Add(cleanup);

		BlockStatementSyntax body;
		List<CatchClauseSyntax> catches;
		var errorExitCleanups = new Dictionary<int, BlockStatementSyntax>();
		_registryStack.Add(registry);
		try
		{
			body = RewriteBlock(attempt.Body, preserveTryStepBoundaries: true, errorExitCleanups: errorExitCleanups);
			catches = attempt.CatchClauses.Select(clause => new CatchClauseSyntax(clause.Span,
				clause.ErrorTypeName, clause.VariantName, clause.BindingName, clause.IsBare, RewriteBlock(clause.Body))).ToList();
		}
		finally
		{
			_registryStack.RemoveAt(_registryStack.Count - 1);
		}

		var previousFinally = _rewritingFinally;
		_rewritingFinally = true;
		try
		{
			var finallyBody = attempt.FinallyBody is { } original ? RewriteBlock(original) : null;
			return new TryStatementSyntax(attempt.Span, body, catches, finallyBody, errorExitCleanups);
		}
		finally
		{
			_rewritingFinally = previousFinally;
		}
	}

	/// <summary>
	/// Produces a block statement carrying a multi-node splice (e.g. capture bindings or
	/// deferred clones followed by a terminator) so a single-statement position can hold it.
	/// </summary>
	private static SyntaxNode WrapSpliced(TextSpan span, List<SyntaxNode> statements) =>
		new BlockStatementSyntax(span, statements);

	/// <summary>
	/// Rewrites a switch case body (a bare statement list) as a block scope so its defers
	/// are registered and spliced exactly like any other scope.
	/// </summary>
	private IReadOnlyList<SyntaxNode> RewriteSwitchCaseBody(IReadOnlyList<SyntaxNode>? body, TextSpan span)
	{
		if (body is null || body.Count == 0)
			return [];

		return RewriteBlock(new BlockStatementSyntax(span, body.ToList())).Statements;
	}

	/// <summary>
	/// Rewrites a loop body or if-branch, normalizing non-block single statements into a
	/// block so terminators nested inside them still get defer splicing.
	/// </summary>
	private BlockStatementSyntax RewriteBranch(SyntaxNode body, string? label = null, bool isLoopBody = false)
	{
		if (body is BlockStatementSyntax block)
			return RewriteBlock(block, label, isLoopBody);

		return RewriteBlock(new BlockStatementSyntax(body.Span, [body]), label, isLoopBody);
	}

	private BlockStatementSyntax RewriteBlock(BlockStatementSyntax block, string? label = null, bool isLoopBody = false, bool preserveTryStepBoundaries = false,
		Dictionary<int, BlockStatementSyntax>? errorExitCleanups = null)
	{
		var registry = new ScopeRegistry
		{
			Label = label,
			IsLoopBody = isLoopBody,
		};
		_registryStack.Add(registry);
		PrepareDynamicRegistrations(block, registry);
		var result = new List<SyntaxNode>();

		try
		{
			foreach (var rawStmt in block.Statements)
			{
				// Defer is consumed in-place: it registers the action into a scope and emits
				// its capture bindings into this block at the position where it appeared.
				if (rawStmt is DeferStatementSyntax defer)
				{
					ProcessDefer(defer, registry, result);
					continue;
				}

				// Returns and control-exits that are direct statements are spliced flat into
				// this block (not wrapped), so terminal-position checks like `EndsWithReturn`
				// keep seeing the terminator as the block's last statement.
				if (rawStmt is ReturnStatementSyntax ret)
				{
					var spliced = SpliceReturn(ret);
					if (preserveTryStepBoundaries && spliced.Count > 1)
						result.Add(WrapSpliced(ret.Span, spliced));
					else
						result.AddRange(spliced);

					continue;
				}

				if (rawStmt is BreakStatementSyntax or ContinueStatementSyntax)
				{
					var spliced = SpliceControlExit(rawStmt);
					if (preserveTryStepBoundaries && spliced.Count > 1)
						result.Add(WrapSpliced(rawStmt.Span, spliced));
					else
						result.AddRange(spliced);

					continue;
				}

				// A checked Err exits this success region, not its enclosing
				// callable, catch dispatch or finally scope. Capture only actions
				// registered here before this possible step. The binder later
				// decides whether the call is checked, raw, or not a Result.
				if (errorExitCleanups is not null && registry.Defers.Count > 0
					&& TryCatchRewriter.TryGetStepCall(rawStmt, out _))
				{
					var actions = registry.Defers.AsEnumerable().Reverse().Select(CloneNode).ToArray();
					errorExitCleanups.Add(result.Count, new BlockStatementSyntax(rawStmt.Span, actions));
				}

				var stmt = Rewrite(rawStmt);
				result.Add(stmt);
			}
		}
		finally
		{
			_registryStack.RemoveAt(_registryStack.Count - 1);
		}

		// Natural fall-through: run this block's own defers in reverse order. Skipped when the
		// block definitively ends in a control transfer (its fall-through is unreachable).
		if (registry.Defers.Count > 0 && (result.Count == 0 || !EndsInTerminator(result[^1])))
		{
			var defers = registry.Defers.ToList();
			defers.Reverse();
			if (registry.DynamicRegistrations.Values.Any(registration => registration.Site.Stack is not null))
				result.Add(CloneNode(defers.Single()));
			else
				result.Add(new BlockStatementSyntax(block.Span, defers.Select(CloneNode).ToList()));
		}

		return new BlockStatementSyntax(block.Span, result)
		{
			DeferredAction = block.DeferredAction,
			IsDeferRegistration = block.IsDeferRegistration,
			IsFinallyExitCopy = block.IsFinallyExitCopy,
			CleanupExit = block.CleanupExit,
			StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
		};
	}

	/// <summary>
	/// Prepares all sites belonging to one labeled owner before rewriting
	/// any exit. A sole capture-free repeating site needs only a count.
	/// A stack node otherwise carries the selected action and its snapshots.
	/// </summary>
	private void PrepareDynamicRegistrations(BlockStatementSyntax block, ScopeRegistry registry)
	{
		if (registry.Label is not { } label)
			return;

		var candidates = new List<(DeferStatementSyntax Source, bool Variable, bool Direct)>();
		foreach (var statement in block.Statements)
		{
			Visit(statement, false, true);
		}

		if (!candidates.Any(candidate => candidate.Variable || !candidate.Direct) || candidates.Any(candidate => candidate.Source.IsLexicalCapture))
			return;

		var actions = new List<(DeferStatementSyntax Source, SyntaxNode Body, IReadOnlyList<VariableDeclarationSyntax> Captures)>();
		var needsStack = candidates.Count > 1;
		var needsDynamic = candidates.Any(candidate => candidate.Variable);
		foreach (var (source, _, direct) in candidates)
		{
			var capture = new CaptureRewriter(CollectDeclaredNames(source.Body), () => $"__defer_cap_{_tempCounter++}", [], _globalNames);
			var body = capture.Rewrite(source.Body);
			var declarations = capture.CaptureDeclarations;
			needsStack |= declarations.Count != 0;
			needsDynamic |= !direct && declarations.Count != 0;
			actions.Add((source, body, declarations));
		}

		if (!needsDynamic)
			return;

		var stack = needsStack ? new DeferStack() : null;
		var copies = new List<SyntaxNode>();
		foreach (var (source, body, captures) in actions)
		{
			var site = new DeferSite(captures.Select(capture => capture.Name).ToArray(), source.TargetLabel)
			{
				IsCounted = stack is null,
				Stack = stack,
				StackIndex = copies.Count
			};
			registry.DynamicRegistrations.Add(source, (site, captures));
			// These are invocation-local snapshot slots. Binding selects their
			// type at registration; the native pop supplies their actual data.
			var statements = captures.Select(capture => (SyntaxNode)new VariableDeclarationSyntax(
				capture.Span, false, null, capture.Name, null)).ToList();
			statements.AddRange(body is BlockStatementSyntax action ? action.Statements : [body]);
			copies.Add(new BlockStatementSyntax(body.Span, statements) { DeferredAction = site });
		}

		registry.Defers.Add(stack is null ? copies.Single() : new BlockStatementSyntax(block.Span, copies));

		void Visit(SyntaxNode node, bool variable, bool direct = false)
		{
			if (node is LambdaExpressionSyntax or FunctionDeclarationSyntax)
				return;

			if (node is DeferStatementSyntax defer)
			{
				if (defer.TargetLabel == label || direct && defer.TargetLabel is null)
					candidates.Add((defer, variable, direct));

				return;
			}

			if (node is LabeledBlockStatementSyntax labeled && labeled.Label == label
				|| node is WhileStatementSyntax whileLoop && whileLoop.Label == label
				|| node is ForStatementSyntax forLoop && forLoop.Label == label
				|| node is ForEachStatementSyntax foreachLoop && foreachLoop.Label == label)
				return;

			variable |= node is IfStatementSyntax or WhileStatementSyntax or ForStatementSyntax
				or ForEachStatementSyntax or SwitchStatementSyntax or TryStatementSyntax;
			foreach (var child in node.GetChildren())
			{
				Visit(child, variable);
			}
		}
	}

	/// <summary>
	/// Registers the body of a debugger <c>defer</c> statement: validates the allowed body
	/// forms, captures free variables by value, and anchors the result to the current block
	/// (unlabeled) or the nearest block/loop carrying the target label.
	/// </summary>
	private void ProcessDefer(DeferStatementSyntax defer, ScopeRegistry currentRegistry, List<SyntaxNode> result)
	{
		var anchorIndex = _registryStack.Count - 1;
		if (defer.TargetLabel is { } label)
		{
			var resolved = ResolveLabelIndex(label);
			if (resolved is null)
			{
				Report(defer.Span,
					$"`defer {label} {{ ... }}` refers to a label `{label}` not in scope.",
					DiagnosticIds.LabelNotFoundInScope);
			}
			else
			{
				anchorIndex = resolved.Value;
			}
		}

		// The synthesized `finally` defer is compiler-internal: its body is the already-lowered
		// finally block (nested try/catch/finally carry internal `break __try_N;` jumps and
		// nested cleanup defers that a source-body walk would misreport). Control-flow
		// restrictions were already validated against the raw source body by TryCatchRewriter.
		if (!defer.IsLexicalCapture)
			ValidateDeferBody(defer.Body);

		if (_registryStack[anchorIndex].DynamicRegistrations.TryGetValue(defer, out var dynamicSite))
		{
			result.AddRange(dynamicSite.Captures);
			result.Add(new BlockStatementSyntax(defer.Span, []) { DeferredAction = dynamicSite.Site, IsDeferRegistration = true });
			return;
		}

		// Capture free variables by value. The `val __defer_cap_N = x;` bindings are emitted
		// at the defer's original position (they run at registration time); the body reads
		// the snapshots, so later mutations of the originals are invisible to the action.
		// The synthesized `finally` defer opts out (spec §4.4): it keeps plain lexical
		// references and observes the bindings' live state when the cleanup actually runs.
		SyntaxNode substitutedBody;
		if (defer.IsLexicalCapture)
		{
			substitutedBody = defer.Body;
		}
		else
		{
			var captureRewriter = new CaptureRewriter(declaredNames: CollectDeclaredNames(defer.Body),
				nextCaptureName: () => $"__defer_cap_{_tempCounter++}", captureDecls: [], globalNames: _globalNames);
			substitutedBody = (SyntaxNode)captureRewriter.Rewrite(defer.Body);
			result.AddRange(captureRewriter.CaptureDeclarations);

			// Keep the registration site even when there are no captures.
			// Legacy execution still uses the exit copies; HIR consumes one
			// selected bound action and discards those duplicated splice sites.
			var site = new DeferSite(captureRewriter.CaptureDeclarations.Select(declaration => declaration.Name).ToArray(), defer.TargetLabel);
			result.Add(new BlockStatementSyntax(defer.Span, []) { DeferredAction = site, IsDeferRegistration = true });
			substitutedBody = substitutedBody is BlockStatementSyntax action
				? new BlockStatementSyntax(action.Span, action.Statements) { DeferredAction = site }
				: new BlockStatementSyntax(substitutedBody.Span, [substitutedBody]) { DeferredAction = site };
		}

		_registryStack[anchorIndex].Defers.Add(substitutedBody);
	}

	private void ValidateDeferBody(SyntaxNode body)
	{
		switch (body)
		{
			case ReturnStatementSyntax ret:
				Report(ret.Span, "Control flow cannot leave a `defer` body.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case BreakStatementSyntax brk:
			case ContinueStatementSyntax cont:
				Report(body.Span, "Control flow cannot leave a `defer` body.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case DeferStatementSyntax nestedDefer:
				Report(body.Span, "`defer` cannot be nested inside another `defer`.", DiagnosticIds.NestedDefer);
				ValidateDeferBody(nestedDefer.Body);
				break;
			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
					ValidateDeferBody(child);
				break;
			case IfStatementSyntax ifStmt:
				ValidateDeferBody(ifStmt.ThenStatement);
				if (ifStmt.ElseClause is { } elseClause)
					ValidateDeferBody(elseClause.Body);
				break;
			case WhileStatementSyntax whileStmt:
				ValidateDeferBody(whileStmt.Body);
				break;
			case ForStatementSyntax forStmt:
				ValidateDeferBody(forStmt.Body);
				break;
			case ForEachStatementSyntax forEach:
				ValidateDeferBody(forEach.Body);
				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				ValidateDeferBody(unsafeBlock.Body);
				break;
			case SwitchStatementSyntax sw:
				foreach (var c in sw.Cases)
				{
					foreach (var child in c.Body)
						ValidateDeferBody(child);
				}
				break;
			case LabeledBlockStatementSyntax labeled:
				ValidateDeferBody(labeled.Body);
				break;
		}
	}

	private void CollectGlobalNames(SyntaxNode node)
	{
		switch (node)
		{
			case GlobalVariableDeclarationSyntax global:
				_globalNames.Add(global.Name);
				break;
			case ExternBlockSyntax externBlock:
				foreach (var global in externBlock.Globals)
				{
					_globalNames.Add(global.Name);
				}

				break;
		}

		foreach (var child in node.GetChildren())
		{
			if (child is FunctionDeclarationSyntax or LambdaExpressionSyntax)
				continue;
			CollectGlobalNames(child);
		}
	}

	private static HashSet<string> CollectDeclaredNames(SyntaxNode body)
	{
		var declared = new HashSet<string>();
		CollectDeclaredNames(body, declared);
		return declared;
	}

	private static void CollectDeclaredNames(SyntaxNode node, HashSet<string> declared)
	{
		switch (node)
		{
			case VariableDeclarationSyntax varDecl:
				declared.Add(varDecl.Name);
				break;
			case ForEachStatementSyntax forEach when forEach.ItemName is { } itemName:
				declared.Add(itemName);
				break;
			case IsPatternExpressionSyntax isPattern when isPattern.BoundName is { } boundName:
				declared.Add(boundName);
				break;
			case SwitchCaseSyntax switchCase when switchCase.VariableName is { } caseVar:
				declared.Add(caseVar);
				break;
			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
					CollectDeclaredNames(child, declared);
				break;
			case IfStatementSyntax ifStmt:
				CollectDeclaredNames(ifStmt.ThenStatement, declared);
				if (ifStmt.ElseClause is { } elseClause)
					CollectDeclaredNames(elseClause.Body, declared);
				break;
			case WhileStatementSyntax whileStmt:
				CollectDeclaredNames(whileStmt.Body, declared);
				break;
			case ForStatementSyntax forStmt:
				// The initializer belongs to the deferred action, not to
				// the enclosing registration scope.
				CollectDeclaredNames(forStmt.Initializer, declared);
				CollectDeclaredNames(forStmt.Body, declared);
				break;
			case ForEachStatementSyntax forEach:
				CollectDeclaredNames(forEach.Body, declared);
				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				CollectDeclaredNames(unsafeBlock.Body, declared);
				break;
			case SwitchStatementSyntax sw:
				foreach (var c in sw.Cases)
				{
					CollectDeclaredNames(c, declared);
					foreach (var child in c.Body)
						CollectDeclaredNames(child, declared);
				}
				break;
			case LabeledBlockStatementSyntax labeled:
				CollectDeclaredNames(labeled.Body, declared);
				break;
			case ReturnStatementSyntax ret when ret.Expression != null:
				CollectDeclaredNames(ret.Expression, declared);
				break;
			case ExpressionStatementSyntax exprStmt:
				CollectDeclaredNames(exprStmt.Expression, declared);
				break;
			case CallExpressionSyntax call:
				foreach (var arg in call.Arguments)
					CollectDeclaredNames(arg, declared);
				break;
			case BinaryExpressionSyntax bin:
				CollectDeclaredNames(bin.Left, declared);
				CollectDeclaredNames(bin.Right, declared);
				break;
			case TernaryExpressionSyntax ternary:
				CollectDeclaredNames(ternary.Condition, declared);
				CollectDeclaredNames(ternary.ThenExpression, declared);
				CollectDeclaredNames(ternary.ElseExpression, declared);
				break;
			case CoalesceExpressionSyntax coalesce:
				CollectDeclaredNames(coalesce.Left, declared);
				CollectDeclaredNames(coalesce.Right, declared);
				break;
			case OptionalChainExpressionSyntax optionalChain:
				CollectDeclaredNames(optionalChain.Receiver, declared);
				if (optionalChain.Arguments is not null)
					foreach (var optionalChainArgument in optionalChain.Arguments)
						CollectDeclaredNames(optionalChainArgument, declared);
				break;
			case StructInitializationExpressionSyntax structInit:
				foreach (var init in structInit.Initializers)
					CollectDeclaredNames(init.Expression, declared);
				break;
			case ParenthesizedStructInitializerExpressionSyntax parenInit:
				foreach (var init in parenInit.Initializers)
					CollectDeclaredNames(init.Expression, declared);
				break;
			case ArrayInitializationExpressionSyntax arrInit:
				foreach (var element in arrInit.Elements)
					CollectDeclaredNames(element, declared);
				break;
		}
	}

	private List<SyntaxNode> SpliceControlExit(SyntaxNode stmt)
	{
		// An unlabeled break exits the innermost switch case (C-style); a continue always
		// targets a loop. Labeled jumps target the matching scope in the ancestor chain. If
		// no target exists (a binder error — CVL1061/CVL1070) emit the raw jump so the
		// pipeline still completes for analysis.
		if (stmt is BreakStatementSyntax { TargetLabel: null })
		{
			if (_switchFrames.Count > 0)
				return SpliceDefersForExit(stmt, _switchFrames.Peek());

			return _loopStack.Count > 0 ? SpliceDefersForExit(stmt, _loopStack.Peek().BodyRegistryIndex) : [stmt];
		}

		if (stmt is ContinueStatementSyntax { Label: null })
			return _loopStack.Count > 0 ? SpliceDefersForExit(stmt, _loopStack.Peek().BodyRegistryIndex) : [stmt];

		if (stmt is BreakStatementSyntax { TargetLabel: { } breakLabel })
		{
			var target = ResolveLabelIndex(breakLabel);
			return target is not null ? SpliceDefersForExit(stmt, target.Value) : [stmt];
		}

		if (stmt is ContinueStatementSyntax { Label: { } continueLabel })
		{
			// `continue` may only target a loop body; a labeled block is not iterable.
			var target = ResolveLoopLabelIndex(continueLabel);
			return target is not null ? SpliceDefersForExit(stmt, target.Value) : [stmt];
		}

		return [stmt];
	}

	/// <summary>
	/// Binds a non-trivial return expression into a temp so deferred actions run strictly
	/// after the value is produced, then builds [temp decl, defers (LIFO), return temp].
	/// Void, identifier, and literal-null returns need no temp.
	/// </summary>
	private List<SyntaxNode> SpliceReturn(ReturnStatementSyntax ret)
	{
		// Fast path: with no deferred actions registered anywhere in the ancestry the
		// return statement must survive byte-for-byte (no temp binding, no reordering),
		// so a source without `defer` is a strict syntactic no-op.
		var anyDefers = _registryStack.Any(static s => s.Defers.Count > 0);
		var localCatchDefers = ret.Expression is CatchExpressionSyntax { Lambda: { } handler }
			&& handler.Body.Statements.Any(statement => statement is DeferStatementSyntax);
		if (!anyDefers && !localCatchDefers)
			return [ret];

		var spliced = new List<SyntaxNode>();
		var preDecls = new List<SyntaxNode>();
		var exit = new ReturnStatementSyntax(ret.Span, ret.Expression) { CleanupOrigin = ret.CleanupOrigin ?? ret };

		var hasSelectedFinally = _registryStack.Any(registry => registry.IsSelectedFinally);
		if (ret.Expression is not null
			&& (hasSelectedFinally || ret.Expression is not IdentifierExpressionSyntax)
			&& ret.Expression is not NullLiteralExpressionSyntax
			&& ret.Expression is not VoidLiteralExpressionSyntax)
		{
			var exprSpan = ret.Expression.Span;
			var tempName = $"__defer_ret_{_tempCounter++}";
			// A lexical finally may mutate the returned identifier. Capture its
			// value before cleanup and preserve the declared return type for
			// selected catch staging and contextual numeric conversions.
			var selectedCatch = ret.Expression is CatchExpressionSyntax;
			var declaration = new VariableDeclarationSyntax(exprSpan, false,
				hasSelectedFinally || selectedCatch ? _returnType : null, tempName, ret.Expression);

			// The staged declaration is itself a selected catch seam. Rewrite
			// its handler-local registrations without treating the arrow tail
			// as a callable exit, then splice the enclosing exit actions.
			preDecls.Add(selectedCatch ? Rewrite(declaration) : declaration);
			exit = new ReturnStatementSyntax(ret.Span, new IdentifierExpressionSyntax(exprSpan, tempName)) { CleanupOrigin = ret.CleanupOrigin ?? ret };
		}

		// LIFO: innermost scope first, down to the function-body root (index 0).
		for (var i = _registryStack.Count - 1; i >= 0; i--)
		{
			var defers = _registryStack[i].Defers;
			if (defers.Count == 0)
				continue;

			var reversed = defers.ToList();
			reversed.Reverse();
			foreach (var action in reversed)
			{
				spliced.Add(CloneExitAction(action, _registryStack[i].IsSelectedFinally, new CleanupExitSite(exit.CleanupOrigin!, spliced.Count)));
			}
		}

		spliced.Add(exit);

		if (preDecls.Count > 0)
		{
			preDecls.AddRange(spliced);
			return preDecls;
		}

		return spliced;
	}

	private void Report(TextSpan span, string message, string diagnosticId)
	{
		_diagnostics.Report(_fileContext, span, message, diagnosticId);
	}

	/// <summary>
	/// Returns the registry index (innermost-first) whose label matches, or null. Blocks,
	/// labeled blocks, and loop bodies all contribute; the first hit walking the stack from
	/// the top is the lexically nearest scope.
	/// </summary>
	private int? ResolveLabelIndex(string label)
	{
		for (var i = _registryStack.Count - 1; i >= 0; i--)
		{
			if (_registryStack[i].Label == label)
				return i;
		}

		return null;
	}

	/// <summary>
	/// Like <see cref="ResolveLabelIndex"/> but only matches loop-body registries, for
	/// <c>continue label;</c> which can never target a labeled block.
	/// </summary>
	private int? ResolveLoopLabelIndex(string label)
	{
		for (var i = _registryStack.Count - 1; i >= 0; i--)
		{
			if (_registryStack[i] is { Label: var registryLabel, IsLoopBody: true } && registryLabel == label)
				return i;
		}

		return null;
	}

	/// <summary>
	/// Collects, in LIFO order, the defers of every active registry from the innermost scope
	/// down through <paramref name="minRegistryIndex"/>, and returns them as clones followed by
	/// <paramref name="exitStmt"/> (flat — the terminator stays a direct statement so flow
	/// analysis and the emitter can still see the transfer).
	/// </summary>
	private List<SyntaxNode> SpliceDefersForExit(SyntaxNode exitStmt, int minRegistryIndex)
	{
		var spliced = new List<SyntaxNode>();
		for (var i = _registryStack.Count - 1; i >= minRegistryIndex; i--)
		{
			var defers = _registryStack[i].Defers;
			if (defers.Count == 0)
				continue;

			var reversed = defers.ToList();
			reversed.Reverse();
			foreach (var action in reversed)
			{
				spliced.Add(CloneExitAction(action, _registryStack[i].IsSelectedFinally, new CleanupExitSite(exitStmt, spliced.Count)));
			}
		}

		spliced.Add(exitStmt);
		return spliced;
	}

	private static bool EndsInTerminator(SyntaxNode stmt)
	{
		return stmt switch
		{
			ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
			BlockStatementSyntax b when b.Statements.Count > 0 => EndsInTerminator(b.Statements[^1]),
			UnsafeBlockStatementSyntax ub => EndsInTerminator(ub.Body),
			LabeledBlockStatementSyntax lb when lb.Body.Statements.Count > 0 => EndsInTerminator(lb.Body.Statements[^1]),
			_ => false,
		};
	}

	/// <summary>
	/// Preserves the distinction between an ordinary defer exit copy and
	/// the lexical finally already represented by its selected try.
	/// </summary>
	private SyntaxNode CloneExitAction(SyntaxNode action, bool isFinally, CleanupExitSite exit)
	{
		var clone = CloneNode(action);
		if (clone is not BlockStatementSyntax block)
			return clone;

		return new BlockStatementSyntax(block.Span, block.Statements)
		{
			DeferredAction = isFinally ? null : block.DeferredAction,
			IsDeferRegistration = block.IsDeferRegistration,
			IsFinallyExitCopy = isFinally || block.IsFinallyExitCopy,
			CleanupExit = exit,
			StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
		};
	}

	private SyntaxNode CloneNode(SyntaxNode node)
	{
		return node switch
		{
			ExpressionStatementSyntax exprStmt => new ExpressionStatementSyntax(exprStmt.Span, CloneExpression(exprStmt.Expression)),
			ReturnStatementSyntax ret => new ReturnStatementSyntax(ret.Span, ret.Expression != null ? CloneExpression(ret.Expression) : null) { CleanupOrigin = ret.CleanupOrigin },
			BlockStatementSyntax block => new BlockStatementSyntax(block.Span, block.Statements.Select(CloneNode).ToList())
			{
				DeferredAction = block.DeferredAction,
				IsDeferRegistration = block.IsDeferRegistration,
				IsFinallyExitCopy = block.IsFinallyExitCopy,
				CleanupExit = block.CleanupExit,
				StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
			},
			IfStatementSyntax ifStmt => CloneIf(ifStmt),
			WhileStatementSyntax whileStmt => new WhileStatementSyntax(whileStmt.Span, CloneExpression(whileStmt.Condition), CloneNode(whileStmt.Body), whileStmt.Label),
			ForStatementSyntax forStmt => new ForStatementSyntax(forStmt.Span, CloneVarDecl(forStmt.Initializer), CloneExpression(forStmt.Condition), CloneExpression(forStmt.Increment), CloneNode(forStmt.Body), forStmt.Label),
			ForEachStatementSyntax forEach => new ForEachStatementSyntax(forEach.Span, forEach.BindingKind, forEach.ExplicitItemType, forEach.ItemName, CloneExpression(forEach.Collection), (BlockStatementSyntax)CloneNode(forEach.Body), forEach.Label)
			{
				ItemTypeName = forEach.ItemTypeName,
				ItemBindingTypeName = forEach.ItemBindingTypeName,
				IsReferenceBinding = forEach.IsReferenceBinding,
				CurrentReturnsReference = forEach.CurrentReturnsReference,
				GetEnumeratorFunctionName = forEach.GetEnumeratorFunctionName,
				MoveNextFunctionName = forEach.MoveNextFunctionName,
				CurrentFunctionName = forEach.CurrentFunctionName,
				EnumeratorTypeName = forEach.EnumeratorTypeName,
				ArraySize = forEach.ArraySize,
				ExecutionOrigin = forEach.ExecutionOrigin
			},
			UnsafeBlockStatementSyntax unsafeBlock => new UnsafeBlockStatementSyntax(unsafeBlock.Span, (BlockStatementSyntax)CloneNode(unsafeBlock.Body)),
			SwitchStatementSyntax sw => CloneSwitch(sw),
			VariableDeclarationSyntax varDecl => CloneVarDecl(varDecl),
			BreakStatementSyntax brk => new BreakStatementSyntax(brk.Span, brk.TargetLabel),
			ContinueStatementSyntax cont => new ContinueStatementSyntax(cont.Span, cont.Label),
			LabeledBlockStatementSyntax labeledBlock => new LabeledBlockStatementSyntax(labeledBlock.Span, labeledBlock.Label, (BlockStatementSyntax)CloneNode(labeledBlock.Body)),
			_ => node,
		};
	}

	private IfStatementSyntax CloneIf(IfStatementSyntax ifStmt)
	{
		var then = CloneNode(ifStmt.ThenStatement);
		var elseClause = ifStmt.ElseClause != null
			? new ElseClauseSyntax(ifStmt.ElseClause.Span, (BlockStatementSyntax)CloneNode(ifStmt.ElseClause.Body))
			: null;
		return new IfStatementSyntax(ifStmt.Span, CloneExpression(ifStmt.Condition), then, elseClause);
	}

	private SwitchStatementSyntax CloneSwitch(SwitchStatementSyntax sw)
	{
		var cases = sw.Cases.Select(c =>
		{
			var stmts = c.Body.Select(CloneNode).ToList();
			return new SwitchCaseSyntax(c.Span, c.VariantName, c.VariableName, c.IsDefault, stmts);
		}).ToList();
		return new SwitchStatementSyntax(sw.Span, sw.Expression, cases);
	}

	private VariableDeclarationSyntax CloneVarDecl(VariableDeclarationSyntax varDecl)
	{
		return new VariableDeclarationSyntax(varDecl.Span, varDecl.IsMutable, varDecl.Type, varDecl.Name,
			varDecl.Initializer != null ? CloneExpression(varDecl.Initializer) : null, varDecl.IsExplicitVal)
		{
			IsBareTyped = varDecl.IsBareTyped,
			CleanupOrigin = varDecl.CleanupOrigin ?? varDecl
		};
	}

	private MemberInitializerSyntax CloneMemberInit(MemberInitializerSyntax init)
	{
		return new MemberInitializerSyntax(init.Span, init.MemberName, CloneExpression(init.Expression));
	}

	private ExpressionSyntax CloneExpression(ExpressionSyntax expr)
	{
		return expr switch
		{
			CallExpressionSyntax call => new CallExpressionSyntax(
				call.Span,
				call.FunctionName,
				call.TypeArguments,
				call.Arguments.Select(CloneExpression).Cast<ExpressionSyntax>().ToList(),
				call.ArgumentListSpan,
				call.WrittenArgumentCount),
			BinaryExpressionSyntax bin => new BinaryExpressionSyntax(bin.Span, CloneExpression(bin.Left), bin.Operator, CloneExpression(bin.Right)),
			UnaryExpressionSyntax unary => new UnaryExpressionSyntax(unary.Span, unary.Operator, CloneExpression(unary.Operand)),
			IntegerLiteralExpressionSyntax lit => new IntegerLiteralExpressionSyntax(lit.Span, lit.Value, lit.LiteralType),
			DoubleLiteralExpressionSyntax lit => new DoubleLiteralExpressionSyntax(lit.Span, lit.Value, lit.IsFloat),
			BooleanLiteralExpressionSyntax lit => new BooleanLiteralExpressionSyntax(lit.Span, lit.Value),
			StringLiteralExpressionSyntax lit => new StringLiteralExpressionSyntax(lit.Span, lit.Value),
			CharacterLiteralExpressionSyntax lit => new CharacterLiteralExpressionSyntax(lit.Span, lit.Value),
			NullLiteralExpressionSyntax lit => new NullLiteralExpressionSyntax(lit.Span),
			VoidLiteralExpressionSyntax lit => new VoidLiteralExpressionSyntax(lit.Span),
			IdentifierExpressionSyntax id => new IdentifierExpressionSyntax(id.Span, id.Name),
			MemberAccessExpressionSyntax member => new MemberAccessExpressionSyntax(member.Span, CloneExpression(member.Expression), member.MemberName),
			IndexExpressionSyntax index => new IndexExpressionSyntax(index.Span, CloneExpression(index.Left), CloneExpression(index.Index)),
			BorrowExpressionSyntax borrow => new BorrowExpressionSyntax(borrow.Span, CloneExpression(borrow.Expression), borrow.IsMutable),
			HeapAllocationExpressionSyntax heap => new HeapAllocationExpressionSyntax(heap.Span, CloneExpression(heap.Expression)),
			HeapArrayAllocationExpressionSyntax heapArr => new HeapArrayAllocationExpressionSyntax(heapArr.Span, heapArr.ElementTypeName, CloneExpression(heapArr.CountExpression)),
			ArrayInitializationExpressionSyntax arrInit => new ArrayInitializationExpressionSyntax(arrInit.Span, arrInit.Elements.Select(CloneExpression).Cast<ExpressionSyntax>().ToList()),
			ArrayReplicationExpressionSyntax arrRep => new ArrayReplicationExpressionSyntax(arrRep.Span, CloneExpression(arrRep.Value), CloneExpression(arrRep.Count)),
			StructInitializationExpressionSyntax structInit => new StructInitializationExpressionSyntax(structInit.Span, structInit.StructTypeName, structInit.Initializers.Select(CloneMemberInit).ToList()),
			ParenthesizedStructInitializerExpressionSyntax parenInit => new ParenthesizedStructInitializerExpressionSyntax(parenInit.Span, parenInit.Initializers.Select(CloneMemberInit).ToList()),
			TernaryExpressionSyntax ternary => new TernaryExpressionSyntax(ternary.Span, CloneExpression(ternary.Condition), CloneExpression(ternary.ThenExpression), CloneExpression(ternary.ElseExpression)),
			CoalesceExpressionSyntax coalesce => new CoalesceExpressionSyntax(coalesce.Span, CloneExpression(coalesce.Left), CloneExpression(coalesce.Right)),
			OptionalChainExpressionSyntax optionalChain => new OptionalChainExpressionSyntax(optionalChain.Span, CloneExpression(optionalChain.Receiver), optionalChain.MemberName, optionalChain.Arguments?.Select(CloneExpression).ToList()),
			InterpolatedStringExpressionSyntax interp => new InterpolatedStringExpressionSyntax(interp.Span, interp.RawText),
			IsPatternExpressionSyntax isPat => new IsPatternExpressionSyntax(isPat.Span, CloneExpression(isPat.Operand), isPat.VariantName, isPat.BoundName),
			DefaultExpressionSyntax def => new DefaultExpressionSyntax(def.Span, def.TypeName),
			_ => expr,
		};
	}

	/// <summary>
	/// Walks a defer body substituting value-position identifiers with capture snapshots.
	/// Identifiers declared inside the body are left alone; identifiers in type/symbol
	/// positions (call callee names, member names, struct/type names, nameof/typeof/default,
	/// interpolation holes) are not captured. Recomposes the expression nodes that
	/// <see cref="AstRewriterBase"/> does not itself walk.
	/// </summary>
	private sealed class CaptureRewriter(
		HashSet<string> declaredNames,
		Func<string> nextCaptureName,
		List<VariableDeclarationSyntax> captureDecls,
		IReadOnlySet<string> globalNames) : AstRewriterBase
	{
		private readonly Dictionary<string, string> _substituted = [];

		public IReadOnlyList<VariableDeclarationSyntax> CaptureDeclarations => captureDecls;

		public override SyntaxNode Rewrite(SyntaxNode node)
		{
			switch (node)
			{
				case VariableDeclarationSyntax declaration:
					{
						var rewritten = (VariableDeclarationSyntax)base.Rewrite(declaration);
						return new VariableDeclarationSyntax(rewritten.Span, rewritten.IsMutable, rewritten.Type,
							rewritten.Name, rewritten.Initializer, rewritten.IsExplicitVal)
						{
							IsBareTyped = rewritten.IsBareTyped,
							CleanupOrigin = declaration.CleanupOrigin ?? declaration
						};
					}
				case IdentifierExpressionSyntax id when !declaredNames.Contains(id.Name) && !globalNames.Contains(id.Name):
					if (!_substituted.TryGetValue(id.Name, out var temp))
					{
						temp = nextCaptureName();
						_substituted[id.Name] = temp;
						captureDecls.Add(new VariableDeclarationSyntax(id.Span, false, null, temp,
							new IdentifierExpressionSyntax(id.Span, id.Name)));
					}

					return new IdentifierExpressionSyntax(id.Span, temp);

				case MemberAccessExpressionSyntax member:
					return new MemberAccessExpressionSyntax(member.Span, (ExpressionSyntax)Rewrite(member.Expression), member.MemberName);
				case IndexExpressionSyntax index:
					return new IndexExpressionSyntax(index.Span, (ExpressionSyntax)Rewrite(index.Left), (ExpressionSyntax)Rewrite(index.Index));
				case BorrowExpressionSyntax borrow:
					return new BorrowExpressionSyntax(borrow.Span, (ExpressionSyntax)Rewrite(borrow.Expression), borrow.IsMutable);
				case HeapAllocationExpressionSyntax heap:
					return new HeapAllocationExpressionSyntax(heap.Span, (ExpressionSyntax)Rewrite(heap.Expression));
				case HeapArrayAllocationExpressionSyntax heapArr:
					return new HeapArrayAllocationExpressionSyntax(heapArr.Span, heapArr.ElementTypeName, (ExpressionSyntax)Rewrite(heapArr.CountExpression));
				case ArrayInitializationExpressionSyntax arrInit:
					return new ArrayInitializationExpressionSyntax(arrInit.Span, arrInit.Elements.Select(e => (ExpressionSyntax)Rewrite(e)).Cast<ExpressionSyntax>().ToList());
				case ArrayReplicationExpressionSyntax arrRep:
					return new ArrayReplicationExpressionSyntax(arrRep.Span, (ExpressionSyntax)Rewrite(arrRep.Value), (ExpressionSyntax)Rewrite(arrRep.Count));
				case StructInitializationExpressionSyntax structInit:
					return new StructInitializationExpressionSyntax(structInit.Span, structInit.StructTypeName,
						structInit.Initializers.Select(i => new MemberInitializerSyntax(i.Span, i.MemberName, (ExpressionSyntax)Rewrite(i.Expression))).ToList());
				case ParenthesizedStructInitializerExpressionSyntax parenInit:
					return new ParenthesizedStructInitializerExpressionSyntax(parenInit.Span,
						parenInit.Initializers.Select(i => new MemberInitializerSyntax(i.Span, i.MemberName, (ExpressionSyntax)Rewrite(i.Expression))).ToList());
				case AsmExpressionSyntax asm:
					return new AsmExpressionSyntax(asm.Span, asm.Template,
						asm.Operands.Select(o => new AsmOperandSyntax(o.Span, o.Name, o.Constraint, (ExpressionSyntax)Rewrite(o.Expression))).ToList(),
						asm.Clobbers.ToList(), asm.Options, asm.ResultType);
				case LabeledBlockStatementSyntax labeledBlock:
					return new LabeledBlockStatementSyntax(labeledBlock.Span, labeledBlock.Label, (BlockStatementSyntax)Rewrite(labeledBlock.Body));
				case NameofExpressionSyntax or TypeofExpressionSyntax or DefaultExpressionSyntax or InterpolatedStringExpressionSyntax:
					return node;
			}

			return base.Rewrite(node);
		}
	}
}
