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
	/// <summary>
	/// Stack of active block-scope registries, innermost last (top of the "stack"). Loop
	/// bodies and labeled blocks carry their label here so label resolution is one lexical
	/// walk.
	/// </summary>
	private readonly List<ScopeRegistry> _registryStack = [];

	/// <summary>
	/// Enclosing loop contexts used for break and continue defer splicing.
	/// </summary>
	private readonly Stack<LoopContext> _loopStack = [];

	/// <summary>
	/// Enclosing switch splice bounds: each entry is the registry index the switch's case
	/// bodies occupy.
	/// </summary>
	/// <remarks>
	/// <c>break;</c> inside a switch case splices the case-local defers but leaves the
	/// switch's enclosing block (and any outer loop) untouched.
	/// </remarks>
	private readonly Stack<int> _switchFrames = [];

	/// <summary>
	/// The diagnostic bag that receives defer validation errors.
	/// </summary>
	private readonly DiagnosticBag _diagnostics = diagnostics;

	/// <summary>
	/// The compilation context used to report diagnostics.
	/// </summary>
	private readonly CompilationContext _fileContext = fileContext;

	/// <summary>
	/// Counter used to generate unique names for deferred captures, return temporaries,
	/// and catch values.
	/// </summary>
	private int _syntheticNameCounter;

	/// <summary>
	/// The declared return type of the function currently being rewritten, if any.
	/// </summary>
	private string? _returnType;

	/// <summary>
	/// Indicates whether the rewriter is currently lowering a lexical finally body.
	/// </summary>
	private bool _rewritingFinally;

	/// <summary>
	/// Names declared at global scope that must not be captured as local snapshots.
	/// </summary>
	private readonly HashSet<string> _globalNames = new(StringComparer.Ordinal);

	/// <summary>
	/// Tracks the deferred actions registered in one lexical block scope.
	/// </summary>
	private sealed class ScopeRegistry
	{
		/// <summary>
		/// Gets or sets the label that identifies this scope as a jump target, if any.
		/// </summary>
		public string? Label { get; set; }

		/// <summary>
		/// Gets or sets a value indicating whether this scope is the body of a loop.
		/// </summary>
		public bool IsLoopBody { get; set; }

		/// <summary>
		/// Gets a value indicating whether this scope represents a selected try's lexical
		/// finally.
		/// </summary>
		public bool IsSelectedFinally { get; init; }

		/// <summary>
		/// Gets the registered deferred actions in registration order.
		/// </summary>
		public List<SyntaxNode> Defers { get; } = [];

		/// <summary>
		/// Gets the precomputed dynamic registration sites keyed by their source defer
		/// statement.
		/// </summary>
		public Dictionary<DeferStatementSyntax, (DeferSite Site, IReadOnlyList<VariableDeclarationSyntax> Captures)> DynamicRegistrations { get; } = new(ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// Describes an enclosing loop for splicing defers on break and continue.
	/// </summary>
	private sealed class LoopContext(string? label, int bodyRegistryIndex)
	{
		/// <summary>
		/// Gets the loop label targeted by labeled jumps.
		/// </summary>
		public string? Label { get; } = label;

		/// <summary>
		/// Gets the registry index that forms this loop's body scope.
		/// </summary>
		/// <remarks>
		/// Break and continue splice registries from the jump site down through this scope.
		/// </remarks>
		public int BodyRegistryIndex { get; } = bodyRegistryIndex;
	}

	/// <summary>
	/// Rewrites a syntax node, lowering defer statements and splicing their actions at every
	/// control-flow exit.
	/// </summary>
	/// <param name="node">
	/// The node to rewrite.
	/// </param>
	/// <returns>
	/// The rewritten node with defer actions lowered into explicit splice sites.
	/// </returns>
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

		if (TryCatchRewriter.GetCatchSeam(node) is { Lambda: { } handler } selected)
		{
			if (handler.Body.Statements.Any(statement => statement is DeferStatementSyntax))
				return RewriteCatchWithLocalDefers(node, selected, handler);
		}

		// The selected arrow tail produces a handler value rather than
		// leaving the enclosing callable. Never splice outer exit actions.
		if (node is CatchExpressionSyntax catcher && catcher.Lambda is not null)
			return catcher;

		if (node is TryStatementSyntax attempt)
			return RewriteSelectedTry(attempt);

		if (node is LabeledBlockStatementSyntax labeledBlock)
		{
			return new LabeledBlockStatementSyntax(
				labeledBlock.Span,
				labeledBlock.Label,
				RewriteBlock(labeledBlock.Body, labeledBlock.Label));
		}

		if (node is BlockStatementSyntax block)
			return RewriteBlock(block);

		if (node is ForStatementSyntax forStmt)
		{
			var loopContext = new LoopContext(forStmt.Label, _registryStack.Count);
			_loopStack.Push(loopContext);
			var body = RewriteBranch(forStmt.Body, forStmt.Label, isLoopBody: true);
			_loopStack.Pop();
			var initializer = (VariableDeclarationSyntax)Rewrite(forStmt.Initializer);
			var condition = (ExpressionSyntax)Rewrite(forStmt.Condition);
			var increment = (ExpressionSyntax)Rewrite(forStmt.Increment);

			return new ForStatementSyntax(forStmt.Span, initializer, condition, increment, body, forStmt.Label);
		}

		if (node is WhileStatementSyntax whileStmt)
		{
			var loopContext = new LoopContext(whileStmt.Label, _registryStack.Count);
			_loopStack.Push(loopContext);
			var body = RewriteBranch(whileStmt.Body, whileStmt.Label, isLoopBody: true);
			_loopStack.Pop();
			var condition = (ExpressionSyntax)Rewrite(whileStmt.Condition);

			return new WhileStatementSyntax(whileStmt.Span, condition, body, whileStmt.Label);
		}

		if (node is ForEachStatementSyntax forEach)
		{
			var loopContext = new LoopContext(forEach.Label, _registryStack.Count);
			_loopStack.Push(loopContext);
			var body = RewriteBranch(forEach.Body, forEach.Label, isLoopBody: true);
			_loopStack.Pop();
			var collection = (ExpressionSyntax)Rewrite(forEach.Collection);

			return new ForEachStatementSyntax(
				forEach.Span,
				forEach.BindingKind,
				forEach.ExplicitItemType,
				forEach.ItemName,
				collection,
				(BlockStatementSyntax)body,
				forEach.Label)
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
			var condition = (ExpressionSyntax)Rewrite(ifStmt.Condition);
			var thenStatement = RewriteBranch(ifStmt.ThenStatement);
			var elseClause = ifStmt.ElseClause is { } sourceElseClause
				? new ElseClauseSyntax(
					sourceElseClause.Span,
					(BlockStatementSyntax)RewriteBranch(sourceElseClause.Body))
				: null;

			return new IfStatementSyntax(ifStmt.Span, condition, thenStatement, elseClause);
		}

		if (node is SwitchStatementSyntax switchStatement)
		{
			var expression = (ExpressionSyntax)Rewrite(switchStatement.Expression);

			// Case bodies form a distinct registry layer: their defers fire on natural
			// exit or on a case-local break, but a break never runs the defers of the
			// switch's enclosing block.
			_switchFrames.Push(_registryStack.Count);
			var cases = new List<SwitchCaseSyntax>();

			try
			{
				foreach (var sourceCase in switchStatement.Cases)
				{
					cases.Add(new SwitchCaseSyntax(
						sourceCase.Span,
						sourceCase.VariantName,
						sourceCase.VariableName,
						sourceCase.IsDefault,
						RewriteSwitchCaseBody(sourceCase.Body, sourceCase.Span)));
				}
			}
			finally
			{
				_switchFrames.Pop();
			}

			return new SwitchStatementSyntax(switchStatement.Span, expression, cases);
		}

		if (node is DeferStatementSyntax)
		{
			// A defer appearing where a single statement is expected (e.g. `if (x) defer f();`):
			// process it inside its own scope so capture bindings and splicing behave normally.
			var rewrittenBlock = RewriteBlock(new BlockStatementSyntax(node.Span, [node]));

			return rewrittenBlock.Statements.Count == 1 ? rewrittenBlock.Statements[0] : rewrittenBlock;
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
			var initializer = declaration.Initializer is { } expression
				? (ExpressionSyntax)Rewrite(expression)
				: null;

			return new VariableDeclarationSyntax(
				declaration.Span,
				declaration.IsMutable,
				declaration.Type,
				declaration.Name,
				initializer,
				declaration.IsExplicitVal)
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
	/// <param name="statement">
	/// The selected catch statement being rewritten.
	/// </param>
	/// <param name="catcher">
	/// The catch expression that owns the handler.
	/// </param>
	/// <param name="handler">
	/// The catch lambda whose prefix contains local defers.
	/// </param>
	/// <returns>
	/// The rewritten statement with local defers spliced at the handler boundary.
	/// </returns>
	private SyntaxNode RewriteCatchWithLocalDefers(SyntaxNode statement, CatchExpressionSyntax catcher, CatchLambdaExpressionSyntax handler)
	{
		var tail = (ReturnStatementSyntax)handler.Body.Statements[^1];
		var prefix = handler.Body.Statements
			.Take(handler.Body.Statements.Count - 1)
			.ToList();
		var exitStatement = tail;

		if (statement is VariableDeclarationSyntax declaration)
		{
			var catchValueName = $"__defer_catch_value_{_syntheticNameCounter++}";
			var expression = tail.Expression!;
			prefix.Add(new VariableDeclarationSyntax(expression.Span, false, declaration.Type, catchValueName, expression));
			exitStatement = new ReturnStatementSyntax(tail.Span, new IdentifierExpressionSyntax(expression.Span, catchValueName));
		}

		var rewritten = RewriteBlock(new BlockStatementSyntax(handler.Body.Span, prefix));
		var body = new BlockStatementSyntax(handler.Body.Span, [.. rewritten.Statements, exitStatement]);
		var lambda = new CatchLambdaExpressionSyntax(handler.Span, handler.ErrorName, body);
		var selected = new CatchExpressionSyntax(catcher.Span, catcher.Operand, null, lambda);

		return statement switch
		{
			VariableDeclarationSyntax variable => new VariableDeclarationSyntax(
				variable.Span,
				variable.IsMutable,
				variable.Type,
				variable.Name,
				selected,
				variable.IsExplicitVal)
			{
				IsBareTyped = variable.IsBareTyped
			},
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax assignment } expression => new ExpressionStatementSyntax(
				expression.Span,
				new BinaryExpressionSyntax(assignment.Span, assignment.Left, assignment.Operator, selected)),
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
	/// <param name="attempt">
	/// The selected try statement to rewrite.
	/// </param>
	/// <returns>
	/// The rewritten try statement with its cleanup registered for explicit exits.
	/// </returns>
	private TryStatementSyntax RewriteSelectedTry(TryStatementSyntax attempt)
	{
		var registry = new ScopeRegistry { IsSelectedFinally = attempt.FinallyBody is not null };

		if (attempt.FinallyBody is { } cleanup)
		{
			registry.Defers.Add(cleanup);
		}

		BlockStatementSyntax body;
		List<CatchClauseSyntax> catches;
		var errorExitCleanups = new Dictionary<int, BlockStatementSyntax>();
		_registryStack.Add(registry);

		try
		{
			body = RewriteBlock(attempt.Body, preserveTryStepBoundaries: true, errorExitCleanups: errorExitCleanups);
			catches = attempt.CatchClauses
				.Select(clause => new CatchClauseSyntax(
					clause.Span,
					clause.ErrorTypeName,
					clause.VariantName,
					clause.BindingName,
					clause.IsBare,
					RewriteBlock(clause.Body)))
				.ToList();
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
	/// <param name="span">
	/// The source span to attach to the wrapping block.
	/// </param>
	/// <param name="statements">
	/// The spliced statements to place in the block.
	/// </param>
	/// <returns>
	/// A block statement containing the spliced statements.
	/// </returns>
	private static SyntaxNode WrapSpliced(TextSpan span, List<SyntaxNode> statements)
	{
		return new BlockStatementSyntax(span, statements);
	}

	/// <summary>
	/// Rewrites a switch case body (a bare statement list) as a block scope so its defers
	/// are registered and spliced exactly like any other scope.
	/// </summary>
	/// <param name="body">
	/// The case body statements to rewrite, or <see langword="null"/> when empty.
	/// </param>
	/// <param name="span">
	/// The source span used for the synthetic block.
	/// </param>
	/// <returns>
	/// The rewritten case body statements.
	/// </returns>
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
	/// <param name="body">
	/// The branch body to rewrite.
	/// </param>
	/// <param name="label">
	/// The label attached to the branch scope, if any.
	/// </param>
	/// <param name="isLoopBody">
	/// Indicates whether the branch is a loop body scope.
	/// </param>
	/// <returns>
	/// The rewritten branch block.
	/// </returns>
	private BlockStatementSyntax RewriteBranch(SyntaxNode body, string? label = null, bool isLoopBody = false)
	{
		if (body is BlockStatementSyntax block)
			return RewriteBlock(block, label, isLoopBody);

		return RewriteBlock(new BlockStatementSyntax(body.Span, [body]), label, isLoopBody);
	}

	/// <summary>
	/// Rewrites a block scope, consuming defer statements into the active registry and
	/// splicing their actions at explicit exits and natural fall-through.
	/// </summary>
	/// <param name="block">
	/// The block to rewrite.
	/// </param>
	/// <param name="label">
	/// The label attached to the block scope, if any.
	/// </param>
	/// <param name="isLoopBody">
	/// Indicates whether the block is a loop body scope.
	/// </param>
	/// <param name="preserveTryStepBoundaries">
	/// Indicates whether multi-node splices must stay wrapped as one try step.
	/// </param>
	/// <param name="errorExitCleanups">
	/// The optional map that receives cleanup blocks for checked error exits.
	/// </param>
	/// <returns>
	/// The rewritten block with its defers lowered.
	/// </returns>
	private BlockStatementSyntax RewriteBlock(
		BlockStatementSyntax block,
		string? label = null,
		bool isLoopBody = false,
		bool preserveTryStepBoundaries = false,
		Dictionary<int, BlockStatementSyntax>? errorExitCleanups = null)
	{
		var registry = new ScopeRegistry
		{
			Label = label,
			IsLoopBody = isLoopBody,
		};
		_registryStack.Add(registry);
		PrepareDynamicRegistrations(block, registry);
		var rewrittenStatements = new List<SyntaxNode>();

		try
		{
			foreach (var rawStmt in block.Statements)
			{
				// Defer is consumed in-place: it registers the action into a scope and emits
				// its capture bindings into this block at the position where it appeared.
				if (rawStmt is DeferStatementSyntax defer)
				{
					ProcessDefer(defer, registry, rewrittenStatements);

					continue;
				}

				// Returns and control-exits that are direct statements are spliced flat into
				// this block (not wrapped), so terminal-position checks like `EndsWithReturn`
				// keep seeing the terminator as the block's last statement.
				if (rawStmt is ReturnStatementSyntax ret)
				{
					var spliced = SpliceReturn(ret);
					if (preserveTryStepBoundaries && spliced.Count > 1)
					{
						rewrittenStatements.Add(WrapSpliced(ret.Span, spliced));
					}
					else
					{
						rewrittenStatements.AddRange(spliced);
					}

					continue;
				}

				if (rawStmt is BreakStatementSyntax or ContinueStatementSyntax)
				{
					var spliced = SpliceControlExit(rawStmt);
					if (preserveTryStepBoundaries && spliced.Count > 1)
					{
						rewrittenStatements.Add(WrapSpliced(rawStmt.Span, spliced));
					}
					else
					{
						rewrittenStatements.AddRange(spliced);
					}

					continue;
				}

				// A checked Err exits this success region, not its enclosing
				// callable, catch dispatch or finally scope. Capture only actions
				// registered here before this possible step. The binder later
				// decides whether the call is checked, raw, or not a Result.
				if (errorExitCleanups is not null)
				{
					RecordErrorExitCleanup(errorExitCleanups, registry, rawStmt, rewrittenStatements);
				}

				var stmt = Rewrite(rawStmt);
				rewrittenStatements.Add(stmt);
			}
		}
		finally
		{
			_registryStack.RemoveAt(_registryStack.Count - 1);
		}

		// Natural fall-through: run this block's own defers in reverse order. Skipped when the
		// block definitively ends in a control transfer (its fall-through is unreachable).
		if (registry.Defers.Count > 0 && ShouldRunDeferredActions(rewrittenStatements))
		{
			var defers = registry.Defers.ToList();
			defers.Reverse();

			if (registry.DynamicRegistrations.Values.Any(registration => registration.Site.Stack is not null))
			{
				rewrittenStatements.Add(CloneNode(defers.Single()));
			}
			else
			{
				var clonedDefers = defers
					.Select(CloneNode)
					.ToList();
				rewrittenStatements.Add(new BlockStatementSyntax(block.Span, clonedDefers));
			}
		}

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
	/// Records a cleanup block for a checked error exit when the statement can leave the
	/// current try region and the scope has registered defers.
	/// </summary>
	/// <param name="errorExitCleanups">
	/// The map that receives cleanup blocks keyed by statement index.
	/// </param>
	/// <param name="registry">
	/// The current scope registry whose registered defers form the cleanup.
	/// </param>
	/// <param name="rawStmt">
	/// The raw statement that may contain a checked call.
	/// </param>
	/// <param name="rewrittenStatements">
	/// The statements already produced for the current block.
	/// </param>
	private void RecordErrorExitCleanup(
		Dictionary<int, BlockStatementSyntax> errorExitCleanups,
		ScopeRegistry registry,
		SyntaxNode rawStmt,
		List<SyntaxNode> rewrittenStatements)
	{
		if (registry.Defers.Count == 0)
		{
			return;
		}

		if (!TryCatchRewriter.TryGetStepCall(rawStmt, out _))
		{
			return;
		}

		var actions = registry.Defers
			.AsEnumerable()
			.Reverse()
			.Select(CloneNode)
			.ToArray();
		errorExitCleanups.Add(rewrittenStatements.Count, new BlockStatementSyntax(rawStmt.Span, actions));
	}

	/// <summary>
	/// Determines whether a block's deferred actions still need a fall-through splice site.
	/// </summary>
	/// <param name="rewrittenStatements">
	/// The rewritten statements of the block whose terminator status is checked.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the block is empty or does not end in a terminator;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool ShouldRunDeferredActions(List<SyntaxNode> rewrittenStatements)
	{
		if (rewrittenStatements.Count == 0)
		{
			return true;
		}

		return !EndsInTerminator(rewrittenStatements[^1]);
	}

	/// <summary>
	/// Prepares all sites belonging to one labeled owner before rewriting
	/// any exit. A sole capture-free repeating site needs only a count.
	/// A stack node otherwise carries the selected action and its snapshots.
	/// </summary>
	/// <param name="block">
	/// The labeled block whose candidates are collected.
	/// </param>
	/// <param name="registry">
	/// The scope registry that receives the prepared deferred action.
	/// </param>
	private void PrepareDynamicRegistrations(BlockStatementSyntax block, ScopeRegistry registry)
	{
		if (registry.Label is not { } label)
		{
			return;
		}

		var candidates = new List<(DeferStatementSyntax Source, bool IsVariableContext, bool IsDirect)>();

		foreach (var statement in block.Statements)
		{
			Visit(statement, false, true);
		}

		var hasDynamicCandidate = candidates.Any(candidate => candidate.IsVariableContext || !candidate.IsDirect);
		if (!hasDynamicCandidate)
		{
			return;
		}

		var hasLexicalCapture = candidates.Any(candidate => candidate.Source.IsLexicalCapture);
		if (hasLexicalCapture)
		{
			return;
		}

		var actions = new List<(DeferStatementSyntax Source, SyntaxNode Body, IReadOnlyList<VariableDeclarationSyntax> Captures)>();
		var needsStack = candidates.Count > 1;
		var needsDynamic = candidates.Any(candidate => candidate.IsVariableContext);

		foreach (var (source, _, isDirect) in candidates)
		{
			var captureRewriter = new CaptureRewriter(
				CollectDeclaredNames(source.Body),
				() => $"__defer_cap_{_syntheticNameCounter++}",
				[],
				_globalNames);
			var body = captureRewriter.Rewrite(source.Body);
			var declarations = captureRewriter.CaptureDeclarations;
			needsStack |= declarations.Count != 0;
			needsDynamic |= !isDirect && declarations.Count != 0;
			actions.Add((source, body, declarations));
		}

		if (!needsDynamic)
		{
			return;
		}

		var stack = needsStack ? new DeferStack() : null;
		var copies = new List<SyntaxNode>();

		foreach (var (source, body, captures) in actions)
		{
			var captureNames = captures
				.Select(capture => capture.Name)
				.ToArray();
			var site = new DeferSite(captureNames, source.TargetLabel)
			{
				IsCounted = stack is null,
				Stack = stack,
				StackIndex = copies.Count
			};
			registry.DynamicRegistrations.Add(source, (site, captures));
			// These are invocation-local snapshot slots. Binding selects their
			// type at registration; the native pop supplies their actual data.
			var statements = captures
				.Select(capture => (SyntaxNode)new VariableDeclarationSyntax(
					capture.Span,
					false,
					null,
					capture.Name,
					null))
				.ToList();
			statements.AddRange(body is BlockStatementSyntax action ? action.Statements : [body]);
			copies.Add(new BlockStatementSyntax(body.Span, statements) { DeferredAction = site });
		}

		registry.Defers.Add(stack is null ? copies.Single() : new BlockStatementSyntax(block.Span, copies));

		// <summary>
		// Collects candidate defers belonging to the labeled scope while skipping nested
		// lambdas, functions, and labeled scopes that own their own defers.
		// </summary>
		void Visit(SyntaxNode node, bool isVariableContext, bool isDirect = false)
		{
			if (node is LambdaExpressionSyntax or FunctionDeclarationSyntax)
			{
				return;
			}

			if (node is DeferStatementSyntax defer)
			{
				var targetsCurrentLabel = defer.TargetLabel == label;
				if (!targetsCurrentLabel)
				{
					targetsCurrentLabel = isDirect && defer.TargetLabel is null;
				}

				if (targetsCurrentLabel)
				{
					candidates.Add((defer, isVariableContext, isDirect));
				}

				return;
			}

			if (node is LabeledBlockStatementSyntax labeled && labeled.Label == label)
			{
				return;
			}

			if (node is WhileStatementSyntax whileLoop && whileLoop.Label == label)
			{
				return;
			}

			if (node is ForStatementSyntax forLoop && forLoop.Label == label)
			{
				return;
			}

			if (node is ForEachStatementSyntax foreachLoop && foreachLoop.Label == label)
			{
				return;
			}

			isVariableContext |= node is IfStatementSyntax
				or WhileStatementSyntax
				or ForStatementSyntax
				or ForEachStatementSyntax
				or SwitchStatementSyntax
				or TryStatementSyntax;

			foreach (var child in node.GetChildren())
			{
				Visit(child, isVariableContext);
			}
		}
	}

	/// <summary>
	/// Registers the body of a debugger <c>defer</c> statement: validates the allowed body
	/// forms, captures free variables by value, and anchors the result to the current block
	/// (unlabeled) or the nearest block/loop carrying the target label.
	/// </summary>
	/// <param name="defer">
	/// The defer statement being lowered.
	/// </param>
	/// <param name="currentRegistry">
	/// The registry of the block that contains the defer.
	/// </param>
	/// <param name="rewrittenStatements">
	/// The output statement list that receives capture bindings and registration sites.
	/// </param>
	private void ProcessDefer(DeferStatementSyntax defer, ScopeRegistry currentRegistry, List<SyntaxNode> rewrittenStatements)
	{
		var anchorIndex = _registryStack.Count - 1;

		if (defer.TargetLabel is { } label)
		{
			var resolved = ResolveLabelIndex(label);
			if (resolved is null)
			{
				var message = $"`defer {label} {{ ... }}` refers to a label `{label}` not in scope.";
				Report(defer.Span, message, DiagnosticIds.LabelNotFoundInScope);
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
		{
			ValidateDeferBody(defer.Body);
		}

		if (_registryStack[anchorIndex].DynamicRegistrations.TryGetValue(defer, out var dynamicSite))
		{
			rewrittenStatements.AddRange(dynamicSite.Captures);
			rewrittenStatements.Add(new BlockStatementSyntax(defer.Span, [])
			{
				DeferredAction = dynamicSite.Site,
				IsDeferRegistration = true
			});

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
			var captureRewriter = new CaptureRewriter(
				declaredNames: CollectDeclaredNames(defer.Body),
				nextCaptureName: () => $"__defer_cap_{_syntheticNameCounter++}",
				captureDecls: [],
				globalNames: _globalNames);
			substitutedBody = (SyntaxNode)captureRewriter.Rewrite(defer.Body);
			rewrittenStatements.AddRange(captureRewriter.CaptureDeclarations);

			// Keep the registration site even when there are no captures.
			// Legacy execution still uses the exit copies; HIR consumes one
			// selected bound action and discards those duplicated splice sites.
			var captureNames = captureRewriter.CaptureDeclarations
				.Select(declaration => declaration.Name)
				.ToArray();
			var site = new DeferSite(captureNames, defer.TargetLabel);
			rewrittenStatements.Add(new BlockStatementSyntax(defer.Span, [])
			{
				DeferredAction = site,
				IsDeferRegistration = true
			});

			if (substitutedBody is BlockStatementSyntax action)
			{
				substitutedBody = new BlockStatementSyntax(action.Span, action.Statements) { DeferredAction = site };
			}
			else
			{
				substitutedBody = new BlockStatementSyntax(substitutedBody.Span, [substitutedBody]) { DeferredAction = site };
			}
		}

		_registryStack[anchorIndex].Defers.Add(substitutedBody);
	}

	/// <summary>
	/// Validates that a defer body does not contain control-flow escapes or nested defers.
	/// </summary>
	/// <param name="body">
	/// The defer body node to validate.
	/// </param>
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
				{
					ValidateDeferBody(child);
				}

				break;
			case IfStatementSyntax ifStmt:
				ValidateDeferBody(ifStmt.ThenStatement);

				if (ifStmt.ElseClause is { } elseClause)
				{
					ValidateDeferBody(elseClause.Body);
				}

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
			case SwitchStatementSyntax switchStatement:
				foreach (var switchCase in switchStatement.Cases)
				{
					foreach (var child in switchCase.Body)
					{
						ValidateDeferBody(child);
					}
				}

				break;
			case LabeledBlockStatementSyntax labeled:
				ValidateDeferBody(labeled.Body);

				break;
		}
	}

	/// <summary>
	/// Collects top-level global variable names so defer capture skips references that are
	/// not local to the rewritten body.
	/// </summary>
	/// <param name="node">
	/// The compilation unit or subtree to scan.
	/// </param>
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

	/// <summary>
	/// Collects the names declared inside a defer body so they are not treated as captures.
	/// </summary>
	/// <param name="body">
	/// The body to scan for declarations.
	/// </param>
	/// <returns>
	/// The set of names declared within the body.
	/// </returns>
	private static HashSet<string> CollectDeclaredNames(SyntaxNode body)
	{
		var declared = new HashSet<string>();
		CollectDeclaredNames(body, declared);

		return declared;
	}

	/// <summary>
	/// Adds every name declared in a syntax subtree to the declaration set.
	/// </summary>
	/// <param name="node">
	/// The subtree to scan.
	/// </param>
	/// <param name="declared">
	/// The set that receives declared names.
	/// </param>
	private static void CollectDeclaredNames(SyntaxNode node, HashSet<string> declared)
	{
		switch (node)
		{
			case VariableDeclarationSyntax declaration:
				declared.Add(declaration.Name);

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
				{
					CollectDeclaredNames(child, declared);
				}

				break;
			case IfStatementSyntax ifStmt:
				CollectDeclaredNames(ifStmt.ThenStatement, declared);

				if (ifStmt.ElseClause is { } elseClause)
				{
					CollectDeclaredNames(elseClause.Body, declared);
				}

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
			case SwitchStatementSyntax switchStatement:
				foreach (var switchCase in switchStatement.Cases)
				{
					CollectDeclaredNames(switchCase, declared);

					foreach (var child in switchCase.Body)
					{
						CollectDeclaredNames(child, declared);
					}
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
				foreach (var argument in call.Arguments)
				{
					CollectDeclaredNames(argument, declared);
				}

				break;
			case BinaryExpressionSyntax binary:
				CollectDeclaredNames(binary.Left, declared);
				CollectDeclaredNames(binary.Right, declared);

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
				{
					foreach (var argument in optionalChain.Arguments)
					{
						CollectDeclaredNames(argument, declared);
					}
				}

				break;
			case StructInitializationExpressionSyntax structInitialization:
				foreach (var initializer in structInitialization.Initializers)
				{
					CollectDeclaredNames(initializer.Expression, declared);
				}

				break;
			case ParenthesizedStructInitializerExpressionSyntax parenthesizedInitializer:
				foreach (var initializer in parenthesizedInitializer.Initializers)
				{
					CollectDeclaredNames(initializer.Expression, declared);
				}

				break;
			case ArrayInitializationExpressionSyntax arrayInitialization:
				foreach (var element in arrayInitialization.Elements)
				{
					CollectDeclaredNames(element, declared);
				}

				break;
		}
	}

	/// <summary>
	/// Computes the defer splice and raw jump for a break or continue statement.
	/// </summary>
	/// <param name="stmt">
	/// The break or continue statement being lowered.
	/// </param>
	/// <returns>
	/// The spliced statements ending with the exit jump.
	/// </returns>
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
	/// <param name="ret">
	/// The return statement whose exit actions are spliced.
	/// </param>
	/// <returns>
	/// The spliced return statements in execution order.
	/// </returns>
	private List<SyntaxNode> SpliceReturn(ReturnStatementSyntax ret)
	{
		// Fast path: with no deferred actions registered anywhere in the ancestry the
		// return statement must survive byte-for-byte (no temp binding, no reordering),
		// so a source without `defer` is a strict syntactic no-op.
		var hasAnyDefers = _registryStack.Any(static registry => registry.Defers.Count > 0);
		var hasLocalCatchDefers = HasLocalCatchDefers(ret.Expression);
		if (!hasAnyDefers && !hasLocalCatchDefers)
			return [ret];

		var spliced = new List<SyntaxNode>();
		var preDeclarations = new List<SyntaxNode>();
		var exit = new ReturnStatementSyntax(ret.Span, ret.Expression) { CleanupOrigin = ret.CleanupOrigin ?? ret };

		var hasSelectedFinally = _registryStack.Any(registry => registry.IsSelectedFinally);

		if (ret.Expression is { } returnExpression)
		{
			if (RequiresReturnTemporary(returnExpression, hasSelectedFinally))
			{
				var exprSpan = returnExpression.Span;
				var stagedReturnName = $"__defer_ret_{_syntheticNameCounter++}";
				// A lexical finally may mutate the returned identifier. Capture its
				// value before cleanup and preserve the declared return type for
				// selected catch staging and contextual numeric conversions.
				var selectedCatch = returnExpression is CatchExpressionSyntax;
				var declaration = new VariableDeclarationSyntax(
					exprSpan,
					false,
					hasSelectedFinally || selectedCatch ? _returnType : null,
					stagedReturnName,
					returnExpression);

				// The staged declaration is itself a selected catch seam. Rewrite
				// its handler-local registrations without treating the arrow tail
				// as a callable exit, then splice the enclosing exit actions.
				preDeclarations.Add(selectedCatch ? Rewrite(declaration) : declaration);
				exit = new ReturnStatementSyntax(
					ret.Span,
					new IdentifierExpressionSyntax(exprSpan, stagedReturnName))
				{
					CleanupOrigin = ret.CleanupOrigin ?? ret
				};
			}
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
				spliced.Add(CloneExitAction(
					action,
					_registryStack[i].IsSelectedFinally,
					new CleanupExitSite(exit.CleanupOrigin!, spliced.Count)));
			}
		}

		spliced.Add(exit);

		if (preDeclarations.Count > 0)
		{
			preDeclarations.AddRange(spliced);

			return preDeclarations;
		}

		return spliced;
	}

	/// <summary>
	/// Determines whether a return expression contains a catch handler with local defers
	/// that must be rewritten even when no enclosing scope has deferred actions.
	/// </summary>
	/// <param name="expression">
	/// The return expression to inspect, if any.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the expression is a catch with local defers;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasLocalCatchDefers(ExpressionSyntax? expression)
	{
		if (expression is not CatchExpressionSyntax { Lambda: { } handler })
			return false;

		return handler.Body.Statements.Any(statement => statement is DeferStatementSyntax);
	}

	/// <summary>
	/// Determines whether a return expression must be staged in a temporary before
	/// cleanup runs.
	/// </summary>
	/// <param name="expression">
	/// The non-null return expression to inspect.
	/// </param>
	/// <param name="hasSelectedFinally">
	/// Indicates whether any enclosing scope carries a selected lexical finally.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the expression needs a temporary binding;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool RequiresReturnTemporary(ExpressionSyntax expression, bool hasSelectedFinally)
	{
		if (expression is NullLiteralExpressionSyntax or VoidLiteralExpressionSyntax)
			return false;

		if (expression is IdentifierExpressionSyntax)
			return hasSelectedFinally;

		return true;
	}

	/// <summary>
	/// Reports a defer-related diagnostic against the rewritten source context.
	/// </summary>
	/// <param name="span">
	/// The source span that triggered the diagnostic.
	/// </param>
	/// <param name="message">
	/// The diagnostic message to report.
	/// </param>
	/// <param name="diagnosticId">
	/// The stable diagnostic identifier.
	/// </param>
	private void Report(TextSpan span, string message, string diagnosticId)
	{
		_diagnostics.Report(_fileContext, span, message, diagnosticId);
	}

	/// <summary>
	/// Returns the registry index (innermost-first) whose label matches, or null. Blocks,
	/// labeled blocks, and loop bodies all contribute; the first hit walking the stack from
	/// the top is the lexically nearest scope.
	/// </summary>
	/// <param name="label">
	/// The label to resolve.
	/// </param>
	/// <returns>
	/// The matching registry index, or <see langword="null"/> when no scope has that label.
	/// </returns>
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
	/// <param name="label">
	/// The loop label to resolve.
	/// </param>
	/// <returns>
	/// The matching loop-body registry index, or <see langword="null"/> when no loop has
	/// that label.
	/// </returns>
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
	/// <param name="exitStmt">
	/// The terminal jump statement appended after the spliced defers.
	/// </param>
	/// <param name="minRegistryIndex">
	/// The outermost registry index included in the splice.
	/// </param>
	/// <returns>
	/// The cloned deferred actions followed by the exit statement.
	/// </returns>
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
				spliced.Add(CloneExitAction(
					action,
					_registryStack[i].IsSelectedFinally,
					new CleanupExitSite(exitStmt, spliced.Count)));
			}
		}

		spliced.Add(exitStmt);

		return spliced;
	}

	/// <summary>
	/// Determines whether a statement definitively ends in a control transfer.
	/// </summary>
	/// <param name="stmt">
	/// The statement to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the statement ends in a return, break, or continue;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool EndsInTerminator(SyntaxNode stmt)
	{
		return stmt switch
		{
			ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
			BlockStatementSyntax block when block.Statements.Count > 0 => EndsInTerminator(block.Statements[^1]),
			UnsafeBlockStatementSyntax unsafeBlock => EndsInTerminator(unsafeBlock.Body),
			LabeledBlockStatementSyntax labeledBlock when labeledBlock.Body.Statements.Count > 0 => EndsInTerminator(labeledBlock.Body.Statements[^1]),
			_ => false,
		};
	}

	/// <summary>
	/// Preserves the distinction between an ordinary defer exit copy and
	/// the lexical finally already represented by its selected try.
	/// </summary>
	/// <param name="action">
	/// The deferred action to clone.
	/// </param>
	/// <param name="isFinally">
	/// Indicates whether the clone is a lexical finally exit copy.
	/// </param>
	/// <param name="exit">
	/// The cleanup exit metadata attached to the clone.
	/// </param>
	/// <returns>
	/// The cloned exit action with its finally and cleanup metadata applied.
	/// </returns>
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

	/// <summary>
	/// Clones a deferred-action syntax node so each splice site owns an independent copy
	/// while retaining its defer metadata.
	/// </summary>
	/// <param name="node">
	/// The node to clone.
	/// </param>
	/// <returns>
	/// A cloned node, or the original node for kinds that are immutable in place.
	/// </returns>
	private SyntaxNode CloneNode(SyntaxNode node)
	{
		return node switch
		{
			ExpressionStatementSyntax exprStmt => new ExpressionStatementSyntax(
				exprStmt.Span,
				CloneExpression(exprStmt.Expression)),
			ReturnStatementSyntax ret => new ReturnStatementSyntax(
				ret.Span,
				ret.Expression != null ? CloneExpression(ret.Expression) : null)
			{
				CleanupOrigin = ret.CleanupOrigin
			},
			BlockStatementSyntax block => new BlockStatementSyntax(
				block.Span,
				block.Statements
					.Select(CloneNode)
					.ToList())
			{
				DeferredAction = block.DeferredAction,
				IsDeferRegistration = block.IsDeferRegistration,
				IsFinallyExitCopy = block.IsFinallyExitCopy,
				CleanupExit = block.CleanupExit,
				StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
			},
			IfStatementSyntax ifStmt => CloneIf(ifStmt),
			WhileStatementSyntax whileStmt => new WhileStatementSyntax(
				whileStmt.Span,
				CloneExpression(whileStmt.Condition),
				CloneNode(whileStmt.Body),
				whileStmt.Label),
			ForStatementSyntax forStmt => new ForStatementSyntax(
				forStmt.Span,
				CloneVarDecl(forStmt.Initializer),
				CloneExpression(forStmt.Condition),
				CloneExpression(forStmt.Increment),
				CloneNode(forStmt.Body),
				forStmt.Label),
			ForEachStatementSyntax forEach => new ForEachStatementSyntax(
				forEach.Span,
				forEach.BindingKind,
				forEach.ExplicitItemType,
				forEach.ItemName,
				CloneExpression(forEach.Collection),
				(BlockStatementSyntax)CloneNode(forEach.Body),
				forEach.Label)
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
			UnsafeBlockStatementSyntax unsafeBlock => new UnsafeBlockStatementSyntax(
				unsafeBlock.Span,
				(BlockStatementSyntax)CloneNode(unsafeBlock.Body)),
			SwitchStatementSyntax switchStatement => CloneSwitch(switchStatement),
			VariableDeclarationSyntax declaration => CloneVarDecl(declaration),
			BreakStatementSyntax breakStatement => new BreakStatementSyntax(
				breakStatement.Span,
				breakStatement.TargetLabel),
			ContinueStatementSyntax continueStatement => new ContinueStatementSyntax(
				continueStatement.Span,
				continueStatement.Label),
			LabeledBlockStatementSyntax labeledBlock => new LabeledBlockStatementSyntax(
				labeledBlock.Span,
				labeledBlock.Label,
				(BlockStatementSyntax)CloneNode(labeledBlock.Body)),
			_ => node,
		};
	}

	/// <summary>
	/// Clones an if statement along with its branches.
	/// </summary>
	/// <param name="ifStmt">
	/// The if statement to clone.
	/// </param>
	/// <returns>
	/// A cloned if statement with cloned condition and branches.
	/// </returns>
	private IfStatementSyntax CloneIf(IfStatementSyntax ifStmt)
	{
		var thenStatement = CloneNode(ifStmt.ThenStatement);
		var elseClause = ifStmt.ElseClause is { } sourceElseClause
			? new ElseClauseSyntax(
				sourceElseClause.Span,
				(BlockStatementSyntax)CloneNode(sourceElseClause.Body))
			: null;

		return new IfStatementSyntax(
			ifStmt.Span,
			CloneExpression(ifStmt.Condition),
			thenStatement,
			elseClause);
	}

	/// <summary>
	/// Clones a switch statement and all of its cases.
	/// </summary>
	/// <param name="switchStatement">
	/// The switch statement to clone.
	/// </param>
	/// <returns>
	/// A cloned switch statement with cloned cases.
	/// </returns>
	private SwitchStatementSyntax CloneSwitch(SwitchStatementSyntax switchStatement)
	{
		var cases = switchStatement.Cases
			.Select(CloneSwitchCase)
			.ToList();

		return new SwitchStatementSyntax(switchStatement.Span, switchStatement.Expression, cases);
	}

	/// <summary>
	/// Clones a switch case and each statement in its body.
	/// </summary>
	/// <param name="sourceCase">
	/// The switch case to clone.
	/// </param>
	/// <returns>
	/// A cloned switch case with cloned body statements.
	/// </returns>
	private SwitchCaseSyntax CloneSwitchCase(SwitchCaseSyntax sourceCase)
	{
		var statements = sourceCase.Body
			.Select(CloneNode)
			.ToList();

		return new SwitchCaseSyntax(
			sourceCase.Span,
			sourceCase.VariantName,
			sourceCase.VariableName,
			sourceCase.IsDefault,
			statements);
	}

	/// <summary>
	/// Clones a variable declaration and its initializer.
	/// </summary>
	/// <param name="declaration">
	/// The variable declaration to clone.
	/// </param>
	/// <returns>
	/// A cloned variable declaration retaining its cleanup origin.
	/// </returns>
	private VariableDeclarationSyntax CloneVarDecl(VariableDeclarationSyntax declaration)
	{
		return new VariableDeclarationSyntax(
			declaration.Span,
			declaration.IsMutable,
			declaration.Type,
			declaration.Name,
			declaration.Initializer != null ? CloneExpression(declaration.Initializer) : null,
			declaration.IsExplicitVal)
		{
			IsBareTyped = declaration.IsBareTyped,
			CleanupOrigin = declaration.CleanupOrigin ?? declaration
		};
	}

	/// <summary>
	/// Clones a member initializer and its value expression.
	/// </summary>
	/// <param name="initializer">
	/// The member initializer to clone.
	/// </param>
	/// <returns>
	/// A cloned member initializer.
	/// </returns>
	private MemberInitializerSyntax CloneMemberInit(MemberInitializerSyntax initializer)
	{
		return new MemberInitializerSyntax(
			initializer.Span,
			initializer.MemberName,
			CloneExpression(initializer.Expression));
	}

	/// <summary>
	/// Clones an expression node that can appear inside a deferred action.
	/// </summary>
	/// <param name="expression">
	/// The expression to clone.
	/// </param>
	/// <returns>
	/// A cloned expression, or the original expression for leaf kinds.
	/// </returns>
	private ExpressionSyntax CloneExpression(ExpressionSyntax expression)
	{
		return expression switch
		{
			CallExpressionSyntax call => new CallExpressionSyntax(
				call.Span,
				call.FunctionName,
				call.TypeArguments,
				call.Arguments
					.Select(CloneExpression)
					.Cast<ExpressionSyntax>()
					.ToList(),
				call.ArgumentListSpan,
				call.WrittenArgumentCount),
			BinaryExpressionSyntax binary => new BinaryExpressionSyntax(
				binary.Span,
				CloneExpression(binary.Left),
				binary.Operator,
				CloneExpression(binary.Right)),
			UnaryExpressionSyntax unary => new UnaryExpressionSyntax(
				unary.Span,
				unary.Operator,
				CloneExpression(unary.Operand)),
			IntegerLiteralExpressionSyntax integerLiteral => new IntegerLiteralExpressionSyntax(
				integerLiteral.Span,
				integerLiteral.Value,
				integerLiteral.LiteralType),
			DoubleLiteralExpressionSyntax doubleLiteral => new DoubleLiteralExpressionSyntax(
				doubleLiteral.Span,
				doubleLiteral.Value,
				doubleLiteral.IsFloat),
			BooleanLiteralExpressionSyntax booleanLiteral => new BooleanLiteralExpressionSyntax(
				booleanLiteral.Span,
				booleanLiteral.Value),
			StringLiteralExpressionSyntax stringLiteral => new StringLiteralExpressionSyntax(
				stringLiteral.Span,
				stringLiteral.Value),
			CharacterLiteralExpressionSyntax characterLiteral => new CharacterLiteralExpressionSyntax(
				characterLiteral.Span,
				characterLiteral.Value),
			NullLiteralExpressionSyntax nullLiteral => new NullLiteralExpressionSyntax(nullLiteral.Span),
			VoidLiteralExpressionSyntax voidLiteral => new VoidLiteralExpressionSyntax(voidLiteral.Span),
			IdentifierExpressionSyntax identifier => new IdentifierExpressionSyntax(identifier.Span, identifier.Name),
			MemberAccessExpressionSyntax memberAccess => new MemberAccessExpressionSyntax(
				memberAccess.Span,
				CloneExpression(memberAccess.Expression),
				memberAccess.MemberName),
			IndexExpressionSyntax index => new IndexExpressionSyntax(
				index.Span,
				CloneExpression(index.Left),
				CloneExpression(index.Index)),
			BorrowExpressionSyntax borrow => new BorrowExpressionSyntax(
				borrow.Span,
				CloneExpression(borrow.Expression),
				borrow.IsMutable),
			HeapAllocationExpressionSyntax heap => new HeapAllocationExpressionSyntax(
				heap.Span,
				CloneExpression(heap.Expression)),
			HeapArrayAllocationExpressionSyntax heapArray => new HeapArrayAllocationExpressionSyntax(
				heapArray.Span,
				heapArray.ElementTypeName,
				CloneExpression(heapArray.CountExpression)),
			ArrayInitializationExpressionSyntax arrayInitializer => new ArrayInitializationExpressionSyntax(
				arrayInitializer.Span,
				arrayInitializer.Elements
					.Select(CloneExpression)
					.Cast<ExpressionSyntax>()
					.ToList()),
			ArrayReplicationExpressionSyntax arrayReplication => new ArrayReplicationExpressionSyntax(
				arrayReplication.Span,
				CloneExpression(arrayReplication.Value),
				CloneExpression(arrayReplication.Count)),
			StructInitializationExpressionSyntax structInitializer => new StructInitializationExpressionSyntax(
				structInitializer.Span,
				structInitializer.StructTypeName,
				structInitializer.Initializers
					.Select(CloneMemberInit)
					.ToList()),
			ParenthesizedStructInitializerExpressionSyntax parenthesizedInitializer => new ParenthesizedStructInitializerExpressionSyntax(
				parenthesizedInitializer.Span,
				parenthesizedInitializer.Initializers
					.Select(CloneMemberInit)
					.ToList()),
			TernaryExpressionSyntax ternary => new TernaryExpressionSyntax(
				ternary.Span,
				CloneExpression(ternary.Condition),
				CloneExpression(ternary.ThenExpression),
				CloneExpression(ternary.ElseExpression)),
			CoalesceExpressionSyntax coalesce => new CoalesceExpressionSyntax(
				coalesce.Span,
				CloneExpression(coalesce.Left),
				CloneExpression(coalesce.Right)),
			OptionalChainExpressionSyntax optionalChain => new OptionalChainExpressionSyntax(
				optionalChain.Span,
				CloneExpression(optionalChain.Receiver),
				optionalChain.MemberName,
				CloneOptionalChainArguments(optionalChain.Arguments)),
			InterpolatedStringExpressionSyntax interpolatedString => new InterpolatedStringExpressionSyntax(
				interpolatedString.Span,
				interpolatedString.RawText),
			IsPatternExpressionSyntax isPattern => new IsPatternExpressionSyntax(
				isPattern.Span,
				CloneExpression(isPattern.Operand),
				isPattern.VariantName,
				isPattern.BoundName),
			DefaultExpressionSyntax defaultExpression => new DefaultExpressionSyntax(
				defaultExpression.Span,
				defaultExpression.TypeName),
			_ => expression,
		};
	}

	/// <summary>
	/// Clones optional-chain arguments when the source chain carries them.
	/// </summary>
	/// <param name="arguments">
	/// The optional argument list, or <see langword="null"/> for a field access.
	/// </param>
	/// <returns>
	/// The cloned argument list, or <see langword="null"/> when the chain is not an invocation.
	/// </returns>
	private List<ExpressionSyntax>? CloneOptionalChainArguments(IReadOnlyList<ExpressionSyntax>? arguments)
	{
		if (arguments is null)
			return null;

		return arguments
			.Select(CloneExpression)
			.ToList();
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
		/// <summary>
		/// Maps each captured variable name to its generated snapshot name.
		/// </summary>
		private readonly Dictionary<string, string> _substituted = [];

		/// <summary>
		/// Gets the capture snapshot declarations emitted for registered free variables.
		/// </summary>
		public IReadOnlyList<VariableDeclarationSyntax> CaptureDeclarations
		{
			get => captureDecls;
		}

		/// <summary>
		/// Rewrites a node inside a defer body, replacing free value identifiers with
		/// capture snapshot names and recording the needed declarations.
		/// </summary>
		/// <param name="node">
		/// The defer body node to rewrite.
		/// </param>
		/// <returns>
		/// The rewritten node with captured identifiers substituted.
		/// </returns>
		public override SyntaxNode Rewrite(SyntaxNode node)
		{
			switch (node)
			{
				case VariableDeclarationSyntax declaration:
					var rewritten = (VariableDeclarationSyntax)base.Rewrite(declaration);

					return new VariableDeclarationSyntax(
						rewritten.Span,
						rewritten.IsMutable,
						rewritten.Type,
						rewritten.Name,
						rewritten.Initializer,
						rewritten.IsExplicitVal)
					{
						IsBareTyped = rewritten.IsBareTyped,
						CleanupOrigin = declaration.CleanupOrigin ?? declaration
					};
				case IdentifierExpressionSyntax id when !declaredNames.Contains(id.Name) && !globalNames.Contains(id.Name):
					if (!_substituted.TryGetValue(id.Name, out var captureName))
					{
						captureName = nextCaptureName();
						_substituted[id.Name] = captureName;
						var captureDeclaration = new VariableDeclarationSyntax(
							id.Span,
							false,
							null,
							captureName,
							new IdentifierExpressionSyntax(id.Span, id.Name));
						captureDecls.Add(captureDeclaration);
					}

					return new IdentifierExpressionSyntax(id.Span, captureName);

				case MemberAccessExpressionSyntax member:
					return new MemberAccessExpressionSyntax(
						member.Span,
						(ExpressionSyntax)Rewrite(member.Expression),
						member.MemberName);
				case IndexExpressionSyntax index:
					return new IndexExpressionSyntax(
						index.Span,
						(ExpressionSyntax)Rewrite(index.Left),
						(ExpressionSyntax)Rewrite(index.Index));
				case BorrowExpressionSyntax borrow:
					return new BorrowExpressionSyntax(
						borrow.Span,
						(ExpressionSyntax)Rewrite(borrow.Expression),
						borrow.IsMutable);
				case HeapAllocationExpressionSyntax heap:
					return new HeapAllocationExpressionSyntax(
						heap.Span,
						(ExpressionSyntax)Rewrite(heap.Expression));
				case HeapArrayAllocationExpressionSyntax heapArray:
					return new HeapArrayAllocationExpressionSyntax(
						heapArray.Span,
						heapArray.ElementTypeName,
						(ExpressionSyntax)Rewrite(heapArray.CountExpression));
				case ArrayInitializationExpressionSyntax arrayInitializer:
					return new ArrayInitializationExpressionSyntax(
						arrayInitializer.Span,
						arrayInitializer.Elements
							.Select(element => (ExpressionSyntax)Rewrite(element))
							.Cast<ExpressionSyntax>()
							.ToList());
				case ArrayReplicationExpressionSyntax arrayReplication:
					return new ArrayReplicationExpressionSyntax(
						arrayReplication.Span,
						(ExpressionSyntax)Rewrite(arrayReplication.Value),
						(ExpressionSyntax)Rewrite(arrayReplication.Count));
				case StructInitializationExpressionSyntax structInitializer:
					return new StructInitializationExpressionSyntax(
						structInitializer.Span,
						structInitializer.StructTypeName,
						structInitializer.Initializers
							.Select(initializer => new MemberInitializerSyntax(
								initializer.Span,
								initializer.MemberName,
								(ExpressionSyntax)Rewrite(initializer.Expression)))
							.ToList());
				case ParenthesizedStructInitializerExpressionSyntax parenthesizedInitializer:
					return new ParenthesizedStructInitializerExpressionSyntax(
						parenthesizedInitializer.Span,
						parenthesizedInitializer.Initializers
							.Select(initializer => new MemberInitializerSyntax(
								initializer.Span,
								initializer.MemberName,
								(ExpressionSyntax)Rewrite(initializer.Expression)))
							.ToList());
				case AsmExpressionSyntax asmExpression:
					return new AsmExpressionSyntax(
						asmExpression.Span,
						asmExpression.Template,
						asmExpression.Operands
							.Select(operand => new AsmOperandSyntax(
								operand.Span,
								operand.Name,
								operand.Constraint,
								(ExpressionSyntax)Rewrite(operand.Expression)))
							.ToList(),
						asmExpression.Clobbers.ToList(),
						asmExpression.Options,
						asmExpression.ResultType);
				case LabeledBlockStatementSyntax labeledBlock:
					return new LabeledBlockStatementSyntax(
						labeledBlock.Span,
						labeledBlock.Label,
						(BlockStatementSyntax)Rewrite(labeledBlock.Body));
				case NameofExpressionSyntax or TypeofExpressionSyntax or DefaultExpressionSyntax or InterpolatedStringExpressionSyntax:
					return node;
			}

			return base.Rewrite(node);
		}
	}
}
