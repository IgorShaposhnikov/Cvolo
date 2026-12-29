using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Projects already selected try and catch plans into the compatibility syntax
/// consumed by the legacy source emitter.
/// </summary>
/// <param name="diagnostics">
/// The diagnostic bag receiving catch and lowering diagnostics.
/// </param>
/// <param name="fileContext">
/// The compilation context used to report diagnostics for the current file.
/// </param>
/// <remarks>
/// Semantic validation, overload selection, Result Ok/Err identity and catch
/// coverage are owned by the binder's plan. The syntax traversal is a no-op;
/// the selected projection helpers only materialize nodes from that plan and
/// never consult a declaration index or predict a callable from spelling.
/// </remarks>
public sealed class TryCatchRewriter(
	DiagnosticBag diagnostics,
	CompilationContext fileContext) : AstRewriterBase
{
	private readonly DiagnosticBag _diagnostics = diagnostics;
	private readonly CompilationContext _fileContext = fileContext;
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
	private const string FinallyControlFlowLeakMessage =
		"Control flow cannot leave a `finally` block.";
	private const string NestedFinallyDeferMessage =
		"`defer` cannot be nested inside a `finally` block.";

	/// <summary>
	/// Returns the syntax tree unchanged; try and catch lowering happens only
	/// through the explicit selected-plan entry points.
	/// </summary>
	/// <param name="node">
	/// The root node passed through the syntax rewriter pipeline.
	/// </param>
	/// <returns>
	/// The original <paramref name="node"/> without modification.
	/// </returns>
	public override SyntaxNode Rewrite(SyntaxNode node)
	{
		return node;
	}

	/// <summary>
	/// Admits concrete free bodies for the selected Result projection. The
	/// ordinary defer pass handles source exits before binding, leaving only
	/// the generated Result error edge to the selected lowering.
	/// </summary>
	/// <param name="function">
	/// The function declaration whose body is checked for eager binding.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the function can defer to binding; otherwise <see langword="false"/>.
	/// </returns>
	private static bool CanDeferToBinding(FunctionDeclarationSyntax function)
	{
		if (!function.HasBody)
		{
			return false;
		}

		if (function.GenericParameters.Count != 0)
		{
			return false;
		}

		if (function.Parameters.Any(parameter => !IsClosedScalar(parameter.Type)))
		{
			return false;
		}

		if (function.Body is not { } body)
			return false;

		var nodes = Descendants(body).ToArray();
		// Preserve the checked control-flow seam for unbound reference
		// factories as well. Binding and MIR must still establish the
		// concrete return type, call effects and exact backing selection.
		var isHeapReferenceReturn = false;

		if (function.Modifier == SafetyTier.Unbound)
		{
			var isReferenceReturnType = IsReferenceReturnType(function.ReturnType);
			if (isReferenceReturnType)
			{
				isHeapReferenceReturn = nodes.Any(node => node is HeapAllocationExpressionSyntax);
			}
		}

		if (!IsClosedScalar(function.ReturnType) && !isHeapReferenceReturn)
			return false;

		var attempts = nodes
			.OfType<TryStatementSyntax>()
			.ToArray();
		// Targeted defer registrations retain their lexical owner in the
		// shared registry. A checked error exits only the try body, not
		// an enclosing labeled activation with pending registrations.
		if (attempts.Length == 0)
		{
			return false;
		}

		if (nodes.Any(IsUnsupportedAttemptContainer))
		{
			return false;
		}

		// A selected try preserves its original child statements. Require
		// every explicit catch in the function to have an admitted seam
		// before selecting a try which contains one.
		var hasCatchClause = attempts.Any(attempt => HasCatchExpression(attempt));
		if (hasCatchClause && SelectLexicalCatchSeams(function).Count == 0)
		{
			return false;
		}

		// The legacy ownership traversal does not yet model switch or unsafe
		// bodies. Do not enlarge its unsupported execution surface here.
		if (nodes.Any(IsUnsupportedControlFlowContainer))
		{
			return false;
		}

		foreach (var attempt in attempts)
		{
			if (attempt.CatchClauses.Count == 0)
				return false;

			var bodyNodes = Descendants(attempt).ToArray();
			// Labeled exits still use the legacy flow solver. Ordinary
			// defers are captured by the shared registry at each potential step.
			if (bodyNodes.Any(IsLabeledJumpStatement))
			{
				return false;
			}

			// An explicit catch in a shared finally consumes its own Result.
			// Keep cloned finally occurrences on the legacy route until each
			// generated copy has its own selected execution identity.
			if (attempt.FinallyBody is { } finalBody)
			{
				var hasFinallyCatch = HasCatchExpression(finalBody);
				if (hasFinallyCatch && HasFinallyCatchConflict(bodyNodes, finalBody))
				{
					return false;
				}
			}

			if (function.ReturnType == "void" && bodyNodes.Any(IsCatchReturnStatement))
			{
				return false;
			}

			foreach (var seam in bodyNodes
				.OfType<BlockStatementSyntax>()
				.SelectMany(block => block.Statements))
			{
				if (GetCatchSeam(seam)?.Lambda is { } lambda && !HasIsolatedCatchTail(seam, lambda.Body))
					return false;
			}

			// A cleanup containing another selected try cannot yet be cloned
			// into multiple exit sites without a distinct generated origin.
			if (attempt.FinallyBody is { } cleanup)
			{
				if (HasTryStatement(cleanup) && bodyNodes.Any(IsExitStatement))
				{
					return false;
				}
			}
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
	/// <param name="function">
	/// The function declaration whose lexical catch seams are selected.
	/// </param>
	/// <returns>
	/// The selected seam statements, or an empty list when no seam is admitted.
	/// </returns>
	private static IReadOnlyList<SyntaxNode> SelectDeferredCatchSeams(FunctionDeclarationSyntax function)
	{
		if (function.Body is not { } body)
			return [];

		if (function.GenericParameters.Count != 0)
		{
			return [];
		}

		if (HasTryStatement(body) && !CanDeferToBinding(function))
		{
			return [];
		}

		return SelectLexicalCatchSeams(function);
	}

	/// <summary>
	/// Checks catch seam eligibility independently of try selection, so
	/// preserving a selected try cannot accidentally bypass a catch gate.
	/// </summary>
	/// <param name="function">
	/// The function declaration whose lexical catch seams are validated.
	/// </param>
	/// <returns>
	/// The admitted catch seam statements, or an empty list when a gate rejects them.
	/// </returns>
	private static IReadOnlyList<SyntaxNode> SelectLexicalCatchSeams(FunctionDeclarationSyntax function)
	{
		if (function.Body is not { } body)
			return [];

		var nodes = Descendants(body).ToArray();
		if (nodes.Any(node => node is LambdaExpressionSyntax))
			return [];

		var seams = nodes
			.OfType<BlockStatementSyntax>()
			.SelectMany(block => block.Statements)
			.Where(statement => GetCatchSeam(statement) is not null)
			.ToArray();
		if (seams.Length == 0)
			return [];

		var catchExpressionCount = nodes
			.OfType<CatchExpressionSyntax>()
			.Count();
		if (catchExpressionCount != seams.Length)
			return [];

		if (seams.Any(IsNonIdentifierCatchAssignment))
			return [];

		if (seams.Any(HasNestedCatchExpression))
			return [];

		var defers = nodes
			.OfType<DeferStatementSyntax>()
			.ToArray();
		if (defers.Length == 0)
			return seams;

		if (seams.Any(statement => IsInvalidDeferredSeam(statement, function.ReturnType)))
			return [];

		if (defers.Any(HasCatchExpression))
			return [];

		return seams;
	}

	/// <summary>
	/// A terminal arrow return is a value boundary, not a callable exit.
	/// Direct untargeted defers belong to the handler itself. Assignment
	/// staging receives the destination type during binding. Other control
	/// transfers retain the legacy route.
	/// </summary>
	/// <param name="statement">
	/// The source statement that owns the catch seam.
	/// </param>
	/// <param name="body">
	/// The lambda body whose trailing control flow is checked.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the catch tail is isolated; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasIsolatedCatchTail(SyntaxNode statement, BlockStatementSyntax body)
	{
		var nodes = Descendants(body).ToArray();

		if (body.Statements.LastOrDefault() is not ReturnStatementSyntax { Expression: not null })
		{
			return false;
		}

		var returnCount = nodes
			.OfType<ReturnStatementSyntax>()
			.Count();
		if (returnCount != 1)
		{
			return false;
		}

		if (nodes.Any(IsBreakOrContinueStatement))
		{
			return false;
		}

		var defers = nodes
			.OfType<DeferStatementSyntax>()
			.ToArray();
		if (defers.Length == 0)
		{
			return true;
		}

		var hasOnlyLocalDefers = defers.All(defer => defer.TargetLabel is null && body.Statements.Contains(defer));
		if (!hasOnlyLocalDefers)
		{
			return false;
		}

		return statement is VariableDeclarationSyntax { Type: not null }
			or ReturnStatementSyntax
			or ExpressionStatementSyntax { Expression: CatchExpressionSyntax }
			or ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax } };
	}

	/// <summary>
	/// Identifies the existing four statement seams without inspecting or
	/// predicting the operand's semantic return type.
	/// </summary>
	/// <param name="statement">
	/// The statement to inspect for a catch seam.
	/// </param>
	/// <returns>
	/// The catch expression carried by the seam, or <see langword="null"/> when the statement has no seam.
	/// </returns>
	public static CatchExpressionSyntax? GetCatchSeam(SyntaxNode statement)
	{
		return statement switch
		{
			VariableDeclarationSyntax { Initializer: CatchExpressionSyntax catcher } => catcher,
			ExpressionStatementSyntax { Expression: CatchExpressionSyntax catcher } => catcher,
			ExpressionStatementSyntax
			{
				Expression: BinaryExpressionSyntax { Operator: "=", Right: CatchExpressionSyntax catcher }
			} => catcher,
			ReturnStatementSyntax { Expression: CatchExpressionSyntax catcher } => catcher,
			_ => null
		};
	}

	/// <summary>
	/// Checks whether a type name denotes a closed scalar type.
	/// </summary>
	/// <param name="type">
	/// The source type name to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type is a closed scalar; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsClosedScalar(string type)
	{
		return type is "void"
			or "bool"
			or "byte"
			or "sbyte"
			or "short"
			or "ushort"
			or "int"
			or "uint"
			or "long"
			or "ulong"
			or "float"
			or "double"
			or "char";
	}

	/// <summary>
	/// Checks whether a return type is written with reference or reference-variable syntax.
	/// </summary>
	/// <param name="returnType">
	/// The declared return type text.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type starts with a reference return prefix; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsReferenceReturnType(string returnType)
	{
		if (returnType.StartsWith("ref ", StringComparison.Ordinal))
		{
			return true;
		}

		return returnType.StartsWith("refvar ", StringComparison.Ordinal);
	}

	/// <summary>
	/// Enumerates a syntax node followed by all of its descendants in depth-first order.
	/// </summary>
	/// <param name="node">
	/// The root node of the traversal.
	/// </param>
	/// <returns>
	/// The root node followed by its descendants in depth-first order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		yield return node;

		foreach (var child in node.GetChildren())
		{
			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}

	/// <summary>
	/// Checks whether the subtree contains a catch expression, including the node itself.
	/// </summary>
	/// <param name="node">
	/// The root node of the search.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the subtree contains a catch expression; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasCatchExpression(SyntaxNode node)
	{
		return Descendants(node)
			.OfType<CatchExpressionSyntax>()
			.Any();
	}

	/// <summary>
	/// Checks whether the subtree contains a try statement, including the node itself.
	/// </summary>
	/// <param name="node">
	/// The root node of the search.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the subtree contains a try statement; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasTryStatement(SyntaxNode node)
	{
		return Descendants(node)
			.OfType<TryStatementSyntax>()
			.Any();
	}

	/// <summary>
	/// Checks whether a node is a lambda or a defer/catch construct containing a nested try statement.
	/// </summary>
	/// <param name="node">
	/// The node to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node unsupportedly contains a nested try; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsUnsupportedAttemptContainer(SyntaxNode node)
	{
		if (node is LambdaExpressionSyntax)
		{
			return true;
		}

		if (node is not (DeferStatementSyntax or CatchExpressionSyntax))
		{
			return false;
		}

		return HasTryStatement(node);
	}

	/// <summary>
	/// Checks whether a switch or unsafe block contains a try statement that the legacy traversal cannot model.
	/// </summary>
	/// <param name="node">
	/// The node to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node is an unsupported try container; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsUnsupportedControlFlowContainer(SyntaxNode node)
	{
		if (node is not (SwitchStatementSyntax or UnsafeBlockStatementSyntax))
		{
			return false;
		}

		return HasTryStatement(node);
	}

	/// <summary>
	/// Checks whether a node transfers control using a labeled break or continue.
	/// </summary>
	/// <param name="node">
	/// The node to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node is a labeled jump; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsLabeledJumpStatement(SyntaxNode node)
	{
		if (node is BreakStatementSyntax { TargetLabel: not null })
		{
			return true;
		}

		return node is ContinueStatementSyntax { Label: not null };
	}

	/// <summary>
	/// Checks whether a node is a return, break, or continue statement.
	/// </summary>
	/// <param name="node">
	/// The node to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node exits a statement block; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsExitStatement(SyntaxNode node)
	{
		return node is ReturnStatementSyntax
			or BreakStatementSyntax
			or ContinueStatementSyntax;
	}

	/// <summary>
	/// Checks whether a node is a break or continue statement.
	/// </summary>
	/// <param name="node">
	/// The node to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node is a break or continue; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsBreakOrContinueStatement(SyntaxNode node)
	{
		return node is BreakStatementSyntax or ContinueStatementSyntax;
	}

	/// <summary>
	/// Checks whether a node is a return statement whose expression is a catch seam.
	/// </summary>
	/// <param name="node">
	/// The node to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node is a catch return; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsCatchReturnStatement(SyntaxNode node)
	{
		return node is ReturnStatementSyntax { Expression: CatchExpressionSyntax };
	}

	/// <summary>
	/// Checks whether a finally body with a catch expression conflicts with a try body exit or lambda catch.
	/// </summary>
	/// <param name="bodyNodes">
	/// The nodes collected from the try attempt.
	/// </param>
	/// <param name="finalBody">
	/// The finally body that contains the catch expression.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the finally catch conflicts with selected lowering; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasFinallyCatchConflict(IReadOnlyList<SyntaxNode> bodyNodes, SyntaxNode finalBody)
	{
		if (bodyNodes.Any(IsExitStatement))
		{
			return true;
		}

		return Descendants(finalBody)
			.OfType<CatchExpressionSyntax>()
			.Any(catcher => catcher.Lambda is not null);
	}

	/// <summary>
	/// Checks whether a catch seam assigns a catch expression to a non-identifier target.
	/// </summary>
	/// <param name="statement">
	/// The candidate seam statement.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the statement is a non-identifier catch assignment; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsNonIdentifierCatchAssignment(SyntaxNode statement)
	{
		return statement is ExpressionStatementSyntax
		{
			Expression: BinaryExpressionSyntax
			{
				Operator: "=",
				Right: CatchExpressionSyntax,
				Left: not IdentifierExpressionSyntax
			}
		};
	}

	/// <summary>
	/// Checks whether a catch seam carries a nested catch expression.
	/// </summary>
	/// <param name="statement">
	/// The candidate seam statement.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the seam contains more than one catch expression; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasNestedCatchExpression(SyntaxNode statement)
	{
		var seam = GetCatchSeam(statement);
		if (seam is null)
		{
			return false;
		}

		return Descendants(seam)
			.OfType<CatchExpressionSyntax>()
			.Skip(1)
			.Any();
	}

	/// <summary>
	/// Checks whether a seam is invalid because defers coexist with void returns or non-isolated catch tails.
	/// </summary>
	/// <param name="statement">
	/// The candidate seam statement.
	/// </param>
	/// <param name="returnType">
	/// The enclosing function's declared return type.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the seam conflicts with a defer; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInvalidDeferredSeam(SyntaxNode statement, string returnType)
	{
		if (statement is ReturnStatementSyntax && returnType == "void")
		{
			return true;
		}

		var seam = GetCatchSeam(statement);
		if (seam?.Lambda is not { } lambda)
		{
			return false;
		}

		return !HasIsolatedCatchTail(statement, lambda.Body);
	}

	/// <summary>
	/// Lowers a completed selected plan rather than consulting a declaration
	/// index. All source statements and call occurrences retain their identity.
	/// The returned private tree is bound only at its generated nodes.
	/// </summary>
	/// <param name="statement">
	/// The source try statement being lowered.
	/// </param>
	/// <param name="selected">
	/// The completed selected lowering plan for the try statement.
	/// </param>
	/// <returns>
	/// The execution view produced by the selected try lowering.
	/// </returns>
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

	/// <summary>
	/// Rewrites every statement in a block and preserves the original block metadata.
	/// </summary>
	/// <param name="block">
	/// The block whose statements are rewritten.
	/// </param>
	/// <returns>
	/// A new block containing the rewritten statements and copied block flags.
	/// </returns>
	private BlockStatementSyntax RewriteBlock(BlockStatementSyntax block)
	{
		var rewrittenStatements = new List<SyntaxNode>();

		foreach (var statement in block.Statements)
		{
			rewrittenStatements.AddRange(RewriteStatements(statement));
		}

		return new BlockStatementSyntax(
			block.Span,
			rewrittenStatements)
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
	/// <param name="statement">
	/// The statement to rewrite.
	/// </param>
	/// <returns>
	/// The statements produced by rewriting the source statement.
	/// </returns>
	private IEnumerable<SyntaxNode> RewriteStatements(SyntaxNode statement)
	{
		var result = Rewrite(statement);

		return result is SplicedStatementListSyntax list ? list.Statements : [result];
	}

	/// <summary>
	/// Marker node expanded by <see cref="RewriteStatements"/>; never reaches later passes.
	/// </summary>
	/// <param name="span">
	/// The span of the original source statement.
	/// </param>
	/// <param name="statements">
	/// The statements spliced in place of the source statement.
	/// </param>
	private sealed class SplicedStatementListSyntax(TextSpan span, IReadOnlyList<SyntaxNode> statements) : SyntaxNode(span)
	{
		/// <summary>
		/// Gets the syntax kind marker reported for the spliced statement list.
		/// </summary>
		public override SyntaxKind Kind => SyntaxKind.BlockStatement;

		/// <summary>
		/// Gets the statements spliced in place of the source statement.
		/// </summary>
		public IReadOnlyList<SyntaxNode> Statements { get; } = statements;

		/// <summary>
		/// Enumerates the spliced statements as child nodes.
		/// </summary>
		/// <returns>
		/// The spliced statements in source order.
		/// </returns>
		public override IEnumerable<SyntaxNode> GetChildren()
		{
			return Statements;
		}
	}

	/// <summary>
	/// Routes a statement whose expression contains a catch at a supported seam (the whole
	/// initializer, assignment right-hand side, return operand, or expression statement).
	/// </summary>
	/// <param name="node">
	/// The statement to route to a catch seam lowering.
	/// </param>
	/// <returns>
	/// The lowered seam node, or <see langword="null"/> when the node is not a supported seam.
	/// </returns>
	private SyntaxNode? TryBuildSeamRewriter(SyntaxNode node)
	{
		switch (node)
		{
			case VariableDeclarationSyntax variableDeclaration
				when variableDeclaration.Initializer is CatchExpressionSyntax:
				return LowerCatchVarDecl(variableDeclaration);
			case ExpressionStatementSyntax expressionStatement
				when expressionStatement.Expression is CatchExpressionSyntax:
				return LowerCatchWholeExprStatement(expressionStatement);
			case ExpressionStatementSyntax expressionStatement
				when expressionStatement.Expression is BinaryExpressionSyntax
				{
					Operator: "=",
					Right: CatchExpressionSyntax
				} binary:
				return LowerCatchAssign(binary);
			case ReturnStatementSyntax returnStatement
				when returnStatement.Expression is CatchExpressionSyntax:
				return LowerCatchReturn(returnStatement);
			default:
				return null;
		}
	}

	// Try statement lowering.

	/// <summary>
	/// Lowers a selected try statement into labeled blocks, state declarations, derived steps, and dispatch.
	/// </summary>
	/// <param name="tryStatement">
	/// The source try statement to lower.
	/// </param>
	/// <returns>
	/// The block containing the lowered try dispatch.
	/// </returns>
	private SyntaxNode LowerTryStatement(TryStatementSyntax tryStatement)
	{
		if (_selected is null)
			throw new InvalidOperationException("Try lowering requires a completed selected Result plan.");

		var selected = _selected;
		var span = tryStatement.Span;
		var failName = Fresh("__try_failed_");
		var tagName = Fresh("__try_tag_");
		var tryLabel = Fresh("__try_");
		var slotNames = new Dictionary<string, string>(StringComparer.Ordinal);
		var tagIndices = new Dictionary<string, int>(StringComparer.Ordinal);
		var slotDecls = new List<string>();

		var patterns = selected.Catches
			.Select(pattern => new ClausePattern(
				pattern.Clause,
				pattern.ErrorKey,
				pattern.Variant,
				pattern.Clause.BindingName,
				pattern.Clause.IsBare,
				true,
				pattern.CoversError))
			.ToList();
		if (patterns.Count == 0)
		{
			Report(span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);

			return new BlockStatementSyntax(span, [tryStatement.Body]);
		}

		// 2. One payload slot + one tag index per distinct error type.
		foreach (var pattern in patterns)
		{
			if (pattern.ErrorType is { } errorType)
			{
				EnsureTypeSlot(errorType, slotNames, tagIndices, slotDecls);
			}
		}

		foreach (var step in selected.Steps.Values)
		{
			if (!step.IsRaw)
			{
				EnsureTypeSlot(step.ErrorKey, slotNames, tagIndices, slotDecls);
			}
		}

		// 3. State scalars declared in front of the labeled block.
		var scalarDecls = new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, true, "bool", failName, new BooleanLiteralExpressionSyntax(span, false)),
			new VariableDeclarationSyntax(span, true, "int", tagName, new IntegerLiteralExpressionSyntax(span, 0, "int")),
		};

		foreach (var errorType in slotDecls)
		{
			var slotType = $"Option<{ErrorTypeName(errorType)}>";
			scalarDecls.Add(new VariableDeclarationSyntax(
				span,
				true,
				slotType,
				slotNames[errorType],
				new DefaultExpressionSyntax(span, slotType)));
		}

		// 4. The linear labeled-block body.
		var bodyStatements = new List<SyntaxNode>();

		foreach (var rawStatement in tryStatement.Body.Statements)
		{
			bodyStatements.AddRange(LowerBodyStatement(
				rawStatement,
				tryLabel,
				failName,
				tagName,
				slotNames,
				tagIndices,
				span));
		}

		var labeledBlock = new LabeledBlockStatementSyntax(span, tryLabel, new BlockStatementSyntax(span, bodyStatements));
		var cascade = BuildCascade(span, failName, tagName, slotNames, tagIndices, patterns);

		var dispatchStatements = new List<SyntaxNode>();
		dispatchStatements.AddRange(scalarDecls);
		dispatchStatements.Add(labeledBlock);
		dispatchStatements.Add(cascade);

		// The defer pass already spliced cleanup for explicit source exits.
		// The generated error break reaches dispatch, then this fallthrough
		// cleanup site. It does not exit the enclosing callable or loop.
		if (tryStatement.FinallyBody is { } cleanup)
		{
			dispatchStatements.Add(cleanup);
		}

		var executionBody = new BlockStatementSyntax(span, dispatchStatements);
		_execution = new SelectedTryExecution(
			executionBody,
			new Dictionary<IsPatternExpressionSyntax, string>(_selectedGuards, ReferenceEqualityComparer.Instance),
			scalarDecls.ToArray(),
			labeledBlock.Body,
			_selectedHandlers.ToArray(),
			tryStatement.FinallyBody)
		{
			ErrorExits = _selectedErrorExits.Values.ToArray(),
			ErrorExitsByCall = new Dictionary<CallExpressionSyntax, BreakStatementSyntax>(
				_selectedErrorExits,
				ReferenceEqualityComparer.Instance),
			ConsumedPayloads = new Dictionary<MemberAccessExpressionSyntax, string>(
				_selectedConsumedPayloads,
				ReferenceEqualityComparer.Instance)
		};

		return executionBody;
	}

	/// <summary>
	/// Wraps the lowered try/dispatch body in an outer labeled scope whose deferred cleanup is
	/// the <c>finally</c> block. The synthesized defer is compiler-internal: it opts out of
	/// value capture at registration (plain lexical references observe live state) and keeps
	/// <see cref="DeferStatementSyntax.IsBoundaryAware"/> set so inner scopes' cleanups always
	/// complete before it runs. The dispatch scope sits inside the finally scope, so the
	/// error <c>break</c> never triggers cleanup before catch dispatch.
	/// </summary>
	/// <param name="span">
	/// The source span used for generated wrapper nodes.
	/// </param>
	/// <param name="dispatchScopeBody">
	/// The lowered dispatch body placed inside the finally scope.
	/// </param>
	/// <param name="finallyBody">
	/// The source finally body converted into a deferred cleanup.
	/// </param>
	/// <returns>
	/// A labeled block containing the synthesized cleanup defer and dispatch scope.
	/// </returns>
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

		return new BlockStatementSyntax(
			span,
			[
				new LabeledBlockStatementSyntax(span, finallyLabel, finallyScopeBody),
			]);
	}

	/// <summary>
	/// Mirrors <see cref="DeferRewriter"/>'s body validation for the <c>finally</c> block,
	/// which is lowered into a defer body: control flow may not leave it and <c>defer</c>
	/// cannot be nested inside it (reusing CVL1063/CVL1064, the defer diagnostics family).
	/// </summary>
	/// <param name="body">
	/// The finally body node to validate recursively.
	/// </param>
	private void ValidateFinallyBody(SyntaxNode body)
	{
		switch (body)
		{
			case ReturnStatementSyntax returnStatement:
				Report(returnStatement.Span, FinallyControlFlowLeakMessage, DiagnosticIds.DeferControlFlowLeak);

				break;
			case BreakStatementSyntax:
			case ContinueStatementSyntax:
				Report(body.Span, FinallyControlFlowLeakMessage, DiagnosticIds.DeferControlFlowLeak);

				break;
			case DeferStatementSyntax nestedDefer:
				Report(body.Span, NestedFinallyDeferMessage, DiagnosticIds.NestedDefer);
				ValidateFinallyBody(nestedDefer.Body);

				break;
			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
				{
					ValidateFinallyBody(child);
				}

				break;
			case IfStatementSyntax ifStatement:
				ValidateFinallyBody(ifStatement.ThenStatement);

				if (ifStatement.ElseClause is { } elseClause)
				{
					ValidateFinallyBody(elseClause.Body);
				}

				break;
			case WhileStatementSyntax whileStatement:
				ValidateFinallyBody(whileStatement.Body);

				break;
			case ForStatementSyntax forStatement:
				ValidateFinallyBody(forStatement.Body);

				break;
			case ForEachStatementSyntax forEachStatement:
				ValidateFinallyBody(forEachStatement.Body);

				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				ValidateFinallyBody(unsafeBlock.Body);

				break;
			case SwitchStatementSyntax switchStatement:
				foreach (var caseClause in switchStatement.Cases)
				{
					foreach (var child in caseClause.Body)
					{
						ValidateFinallyBody(child);
					}
				}

				break;
			case LabeledBlockStatementSyntax labeledBlock:
				ValidateFinallyBody(labeledBlock.Body);

				break;
		}
	}

	/// <summary>
	/// Returns true when <paramref name="stmt"/> is shaped like a Result-producing step.
	/// </summary>
	/// <param name="stmt">
	/// The statement to inspect for a Result step shape.
	/// </param>
	/// <param name="stepCall">
	/// The call expression extracted when the statement matches a step shape.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the statement has a Result step shape; otherwise <see langword="false"/>.
	/// </returns>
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
			case ExpressionStatementSyntax
			{
				Expression: BinaryExpressionSyntax { Operator: "=", Right: CallExpressionSyntax call }
			}:
				stepCall = call;

				return true;
			default:
				return false;
		}
	}

	/// <summary>
	/// Reads the selected step for a call from the bound Result plan. The
	/// rewriter never predicts a callable or a Result payload from declaration
	/// names, arities or a declaration index.
	/// </summary>
	/// <param name="call">
	/// The call expression whose selected step types are resolved.
	/// </param>
	/// <returns>
	/// The selected Ok and error type pair, or <see langword="null"/> when the call is not a selected step.
	/// </returns>
	private (string OkType, string ErrorType)? ResolveStepResultTypes(CallExpressionSyntax call)
	{
		if (_selected is null)
			return null;

		if (!_selected.Steps.TryGetValue(call, out var step) || step.IsRaw)
			return null;

		return (step.OkType, step.ErrorKey);
	}

	/// <summary>
	/// Looks up the error type of a <c>Result&lt;T, E&gt;</c>-returning call in the bound plan.
	/// </summary>
	/// <param name="call">
	/// The call expression whose error type is looked up.
	/// </param>
	/// <returns>
	/// The selected error type key, or <see langword="null"/> when the call is not a selected step.
	/// </returns>
	private string? ResolveStepErrorType(CallExpressionSyntax call)
	{
		return ResolveStepResultTypes(call)?.ErrorType;
	}

	/// <summary>
	/// Registers a distinct payload slot for a selected error type if it has not been registered yet.
	/// </summary>
	/// <param name="errorType">
	/// The error type key that needs a payload slot.
	/// </param>
	/// <param name="slotNames">
	/// The map from error type keys to generated slot names.
	/// </param>
	/// <param name="tagIndices">
	/// The map from error type keys to generated tag indices.
	/// </param>
	/// <param name="slotDecls">
	/// The ordered list of error type keys that have slots.
	/// </param>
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
	/// <param name="rawStatement">
	/// The source statement inside the try body.
	/// </param>
	/// <param name="tryLabel">
	/// The generated label used by error exits.
	/// </param>
	/// <param name="failName">
	/// The generated boolean flag marking try failure.
	/// </param>
	/// <param name="tagName">
	/// The generated integer tag identifying the caught error type.
	/// </param>
	/// <param name="slotNames">
	/// The map from error type keys to payload slot names.
	/// </param>
	/// <param name="tagIndices">
	/// The map from error type keys to tag indices.
	/// </param>
	/// <param name="span">
	/// The source span used for generated statements.
	/// </param>
	/// <returns>
	/// The lowered statements for the source statement.
	/// </returns>
	private IEnumerable<SyntaxNode> LowerBodyStatement(
		SyntaxNode rawStatement,
		string tryLabel,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		TextSpan span)
	{
		switch (rawStatement)
		{
			case VariableDeclarationSyntax variableDeclaration
				when variableDeclaration.Initializer is CallExpressionSyntax call:
				{
					var resolved = ResolveStepResultTypes(call);
					if (resolved is not { } types)
						return [variableDeclaration];

					return ResultStep(
						span,
						tryLabel,
						failName,
						tagName,
						slotNames,
						tagIndices,
						call,
						types.ErrorType,
						null,
						variableDeclaration);
				}
			case ExpressionStatementSyntax expressionStatement
				when expressionStatement.Expression is CallExpressionSyntax stepCall:
				{
					var errorType = ResolveStepErrorType(stepCall);
					if (errorType is null)
						return [expressionStatement];

					return ResultStep(
						span,
						tryLabel,
						failName,
						tagName,
						slotNames,
						tagIndices,
						stepCall,
						errorType,
						null);
				}
			case ExpressionStatementSyntax expressionStatement
				when expressionStatement.Expression is BinaryExpressionSyntax
				{
					Operator: "=",
					Right: CallExpressionSyntax assignCall
				} assignmentExpression:
				{
					var errorType = ResolveStepErrorType(assignCall);
					if (errorType is null)
						return [expressionStatement];

					var destination = assignmentExpression.Left is IdentifierExpressionSyntax { Name: "_" }
						? null
						: assignmentExpression.Left;

					return ResultStep(
						span,
						tryLabel,
						failName,
						tagName,
						slotNames,
						tagIndices,
						assignCall,
						errorType,
						destination);
				}
			default:
				return [rawStatement];
		}
	}

	/// <summary>
	/// Emits <c>var __try_res_N = call; if (__try_res_N is Err) { slot = res.Err; tag = i;
	/// failed = true; break __try_N; } [dst = __try_res_N.Ok;]</c>. When <paramref name="destination"/>
	/// is null (a standalone call statement) the Ok branch is omitted.
	/// </summary>
	/// <param name="span">
	/// The source span used for generated statements.
	/// </param>
	/// <param name="tryLabel">
	/// The generated label used by the error exit.
	/// </param>
	/// <param name="failName">
	/// The generated boolean flag marking try failure.
	/// </param>
	/// <param name="tagName">
	/// The generated integer tag identifying the error type.
	/// </param>
	/// <param name="slotNames">
	/// The map from error type keys to payload slot names.
	/// </param>
	/// <param name="tagIndices">
	/// The map from error type keys to tag indices.
	/// </param>
	/// <param name="operand">
	/// The call operand producing the Result value.
	/// </param>
	/// <param name="errorType">
	/// The selected error type key for the call.
	/// </param>
	/// <param name="destination">
	/// The assignment destination for the Ok payload, or <see langword="null"/> when the payload is discarded.
	/// </param>
	/// <param name="declaration">
	/// The original declaration to re-emit with the Ok payload, when the step is a declaration.
	/// </param>
	/// <returns>
	/// The lowered statements for the Result step.
	/// </returns>
	private List<SyntaxNode> ResultStep(
		TextSpan span,
		string tryLabel,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		ExpressionSyntax operand,
		string errorType,
		ExpressionSyntax? destination,
		VariableDeclarationSyntax? declaration = null)
	{
		var selected = _selected ?? throw new InvalidOperationException("Selected Result step lowering requires a completed plan.");
		var resultName = Fresh("__try_res_");
		var slotName = slotNames[errorType];
		var tagIndex = tagIndices[errorType];

		var errorPayload = MemberField(resultName, "Err", operand.Span);

		if (operand is CallExpressionSyntax errorCall)
		{
			if (selected.Steps.TryGetValue(errorCall, out var errorStep) && errorStep.ConsumeOwnedError)
			{
				_selectedConsumedPayloads.Add(errorPayload, resultName);
			}
		}

		var errorStatements = new List<SyntaxNode>
		{
			new ExpressionStatementSyntax(
				span,
				new BinaryExpressionSyntax(
					span,
					MemberField(slotName, "Some", operand.Span),
					"=",
					errorPayload)),
			AssignStatement(span, tagName, new IntegerLiteralExpressionSyntax(span, (ulong)tagIndex, "int")),
			AssignStatement(span, failName, new BooleanLiteralExpressionSyntax(span, true))
		};

		if (operand is CallExpressionSyntax call)
		{
			if (selected.Steps.TryGetValue(call, out var step) && step.ErrorCleanup is { } cleanup)
			{
				errorStatements.Add(cleanup);
			}
		}

		var errorExit = new BreakStatementSyntax(span, tryLabel);
		errorStatements.Add(errorExit);

		if (operand is CallExpressionSyntax selectedCall)
		{
			_selectedErrorExits.Add(selectedCall, errorExit);
		}

		ElseClauseSyntax? elseClause = null;
		MemberAccessExpressionSyntax? successPayload = null;

		if (destination is not null)
		{
			successPayload = MemberField(resultName, "Ok", operand.Span);
			var successAssignment = new ExpressionStatementSyntax(
				span,
				new BinaryExpressionSyntax(span, destination, "=", successPayload));
			elseClause = new ElseClauseSyntax(
				span,
				new BlockStatementSyntax(span, [successAssignment]));
		}

		var guard = new IsPatternExpressionSyntax(span, Identifier(resultName), "Err", null);
		_selectedGuards.Add(guard, errorType);

		var statements = new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, false, null, resultName, operand),
			new IfStatementSyntax(
				span,
				guard,
				new BlockStatementSyntax(span, errorStatements),
				elseClause)
		};

		if (declaration is not null)
		{
			successPayload = MemberField(resultName, "Ok", operand.Span);
			var successDeclaration = new VariableDeclarationSyntax(
				declaration.Span,
				declaration.IsMutable,
				declaration.Type,
				declaration.Name,
				successPayload,
				declaration.IsExplicitVal)
			{
				IsBareTyped = declaration.IsBareTyped
			};
			statements.Add(successDeclaration);
		}

		if (successPayload is not null && operand is CallExpressionSyntax checkedCall)
		{
			if (selected.Steps.TryGetValue(checkedCall, out var checkedStep) && checkedStep.ConsumeOwnedSuccess)
			{
				_selectedConsumedPayloads.Add(successPayload, resultName);
			}
		}

		// Keep a discarded owning Result in its own full-expression
		// scope. On Ok it is destroyed before the next step; on Err the
		// existing labeled exit still reaches the selected dispatch.
		if (operand is CallExpressionSyntax discardedCall)
		{
			if (selected.Steps.TryGetValue(discardedCall, out var discardedStep) && discardedStep.DiscardOwnedResult)
			{
				return [new BlockStatementSyntax(span, statements)];
			}
		}

		return statements;
	}

	/// <summary>
	/// Builds the post-block dispatch <c>if (__try_failed_N) { ... }</c>. Clauses are evaluated
	/// in source order as an else-if chain; value patterns also compare the payload slot, type
	/// patterns only the tag, and the first bare catch becomes the trailing else.
	/// </summary>
	/// <param name="span">
	/// The source span used for generated dispatch nodes.
	/// </param>
	/// <param name="failName">
	/// The generated boolean flag marking try failure.
	/// </param>
	/// <param name="tagName">
	/// The generated integer tag identifying the caught error type.
	/// </param>
	/// <param name="slotNames">
	/// The map from error type keys to payload slot names.
	/// </param>
	/// <param name="tagIndices">
	/// The map from error type keys to tag indices.
	/// </param>
	/// <param name="patterns">
	/// The ordered catch clause patterns to dispatch.
	/// </param>
	/// <returns>
	/// The generated dispatch statement.
	/// </returns>
	private SyntaxNode BuildCascade(
		TextSpan span,
		string failName,
		string tagName,
		Dictionary<string, string> slotNames,
		Dictionary<string, int> tagIndices,
		List<ClausePattern> patterns)
	{
		var selected = _selected ?? throw new InvalidOperationException("Selected try cascade lowering requires a completed plan.");
		BlockStatementSyntax? bareBody = null;

		foreach (var pattern in patterns)
		{
			if (pattern.IsBare)
			{
				bareBody = pattern.Clause.Body;
				var consumingErrorKeys = selected.Steps.Values
					.Where(step => step.ConsumeOwnedError)
					.Select(step => step.ErrorKey)
					.Distinct();
				bareBody = DiscardUnboundErrors(bareBody, slotNames, consumingErrorKeys);

				break;
			}
		}

		SyntaxNode? chain = null;

		for (var i = patterns.Count - 1; i >= 0; i--)
		{
			var pattern = patterns[i];
			if (!pattern.Reachable || pattern.IsBare)
				continue;

			var clauseSpan = pattern.Clause.Span;
			var errorType = pattern.ErrorType!;
			var tagComparison = new BinaryExpressionSyntax(
				clauseSpan,
				Identifier(tagName),
				"==",
				new IntegerLiteralExpressionSyntax(clauseSpan, (ulong)tagIndices[errorType], "int"));
			ExpressionSyntax condition;

			if (pattern.Variant is not null)
			{
				var payloadComparison = new BinaryExpressionSyntax(
					clauseSpan,
					ErrorPayload(slotNames[errorType], clauseSpan),
					"==",
					VariantPathExpression(
						clauseSpan,
						$"{ErrorTypeName(errorType)}.{pattern.Variant}".Split('.')));
				condition = new BinaryExpressionSyntax(clauseSpan, tagComparison, "&&", payloadComparison);
			}
			else
			{
				condition = tagComparison;
			}

			var hasPayload = new IsPatternExpressionSyntax(
				clauseSpan,
				Identifier(slotNames[errorType]),
				"Some");
			condition = new BinaryExpressionSyntax(clauseSpan, hasPayload, "&&", condition);

			var body = BuildClauseBody(pattern, slotNames);
			_selectedHandlers.Insert(0, new SelectedTryHandler(pattern.ErrorType, pattern.CoversError, condition, body));

			ElseClauseSyntax? elseClause;

			if (chain is null)
			{
				elseClause = bareBody is null
					? null
					: new ElseClauseSyntax(clauseSpan, bareBody);
			}
			else
			{
				elseClause = new ElseClauseSyntax(
					clauseSpan,
					new BlockStatementSyntax(clauseSpan, [chain]));
			}

			chain = new IfStatementSyntax(clauseSpan, condition, body, elseClause);
		}

		if (bareBody is not null)
		{
			_selectedHandlers.Add(new SelectedTryHandler(null, true, null, bareBody));
		}

		if (chain is null)
		{
			chain = bareBody ?? new BlockStatementSyntax(span, []);
		}

		return new IfStatementSyntax(
			span,
			Identifier(failName),
			new BlockStatementSyntax(span, [chain]),
			null);
	}

	/// <summary>
	/// Builds the handler body for a selected catch clause, binding the payload when required.
	/// </summary>
	/// <param name="pattern">
	/// The catch clause pattern whose body is lowered.
	/// </param>
	/// <param name="slotNames">
	/// The map from error type keys to payload slot names.
	/// </param>
	/// <returns>
	/// The block statement for the catch clause handler.
	/// </returns>
	private BlockStatementSyntax BuildClauseBody(ClausePattern pattern, Dictionary<string, string> slotNames)
	{
		var selected = _selected ?? throw new InvalidOperationException("Selected try handler lowering requires a completed plan.");
		var body = pattern.Clause.Body;

		if (pattern.Binding is { } binding)
		{
			var slot = slotNames[pattern.ErrorType!];
			var payload = ErrorPayload(slot, pattern.Clause.Span);
			if (payload is MemberAccessExpressionSyntax member)
			{
				var consumesOwnedBinding = selected.Catches.Any(handler =>
					ReferenceEquals(handler.Clause, pattern.Clause) && handler.ConsumeOwnedBinding);
				if (consumesOwnedBinding)
				{
					_selectedConsumedPayloads.Add(member, slot);
				}
			}

			var statements = new List<SyntaxNode>
			{
				new VariableDeclarationSyntax(
					pattern.Clause.Span,
					false,
					ErrorTypeName(pattern.ErrorType!),
					binding,
					payload),
			};
			statements.AddRange(body.Statements);

			return new BlockStatementSyntax(pattern.Clause.Span, statements);
		}

		if (pattern.ErrorType is { } error)
		{
			var isConsumedError = selected.Steps.Values.Any(step =>
				step.ConsumeOwnedError && step.ErrorKey == error);
			if (isConsumedError)
			{
				return DiscardUnboundErrors(body, slotNames, [error]);
			}
		}

		return body;
	}

	/// <summary>
	/// A selected unbound error ends at dispatch, before handler work.
	/// Reset the compatibility Option slots using ordinary tag-aware
	/// replacement. Only the actual Some carries a destruction obligation;
	/// no inactive error payload is read or constructed.
	/// </summary>
	/// <param name="body">
	/// The handler body receiving the reset assignments.
	/// </param>
	/// <param name="slotNames">
	/// The map from error type keys to payload slot names.
	/// </param>
	/// <param name="errors">
	/// The error type keys whose slots are reset.
	/// </param>
	/// <returns>
	/// The handler body prefixed with slot reset assignments, or the original body when none are needed.
	/// </returns>
	private BlockStatementSyntax DiscardUnboundErrors(
		BlockStatementSyntax body,
		Dictionary<string, string> slotNames,
		IEnumerable<string> errors)
	{
		var statements = new List<SyntaxNode>();

		foreach (var error in errors)
		{
			var slotType = $"Option<{ErrorTypeName(error)}>";
			statements.Add(
				AssignStatement(
					body.Span,
					slotNames[error],
					new DefaultExpressionSyntax(body.Span, slotType)));
		}

		if (statements.Count == 0)
			return body;

		statements.AddRange(body.Statements);

		return new BlockStatementSyntax(body.Span, statements);
	}

	/// <summary>
	/// Creates the member access expression that reads the error payload from a slot.
	/// </summary>
	/// <param name="slot">
	/// The slot variable name.
	/// </param>
	/// <param name="span">
	/// The span applied to the member access.
	/// </param>
	/// <returns>
	/// The member access expression for the slot's Some payload.
	/// </returns>
	private ExpressionSyntax ErrorPayload(string slot, TextSpan span)
	{
		return MemberField(slot, "Some", span);
	}

	/// <summary>
	/// Resolves the source error type name for a selected error type key.
	/// </summary>
	/// <param name="key">
	/// The selected error type key.
	/// </param>
	/// <returns>
	/// The source-level error type name.
	/// </returns>
	private string ErrorTypeName(string key)
	{
		var selected = _selected ?? throw new InvalidOperationException("Selected try lowering requires a completed plan.");

		return selected.ErrorTypes[key];
	}

	/// <summary>
	/// Builds a nested member access path from path segments.
	/// </summary>
	/// <param name="span">
	/// The span applied to every generated segment.
	/// </param>
	/// <param name="segments">
	/// The identifier segments of the member path.
	/// </param>
	/// <returns>
	/// The member access expression for the path.
	/// </returns>
	private static ExpressionSyntax VariantPathExpression(TextSpan span, string[] segments)
	{
		ExpressionSyntax current = new IdentifierExpressionSyntax(span, segments[0]);

		for (var i = 1; i < segments.Length; i++)
		{
			current = new MemberAccessExpressionSyntax(span, current, segments[i]);
		}

		return current;
	}

	/// <summary>
	/// Projects a bound catch seam using its original operand once. The
	/// producer validates the Result shape on the generated temporary before
	/// validating the dispatch; no candidate lookup occurs here.
	/// </summary>
	/// <param name="statement">
	/// The source statement that owns the catch expression.
	/// </param>
	/// <param name="catcher">
	/// The catch expression being lowered.
	/// </param>
	/// <returns>
	/// The execution view containing the temporary, dispatch statements, and guard.
	/// </returns>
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
				List<SyntaxNode> errorStatements;

				if (catcher.Lambda is { } lambda)
				{
					errorStatements = LambdaBodyStatements(
						lambda.Body,
						span,
						tailExpression => new ReturnStatementSyntax(span, tailExpression),
						dropTail: false);
				}
				else
				{
					errorStatements = [new ReturnStatementSyntax(span, catcher.Fallback)];
				}

				dispatch = new IfStatementSyntax(
					span,
					new IsPatternExpressionSyntax(span, Identifier(span, resultName), "Err", catcher.Lambda?.ErrorName),
					new BlockStatementSyntax(span, errorStatements),
					null);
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
					{
						Report(span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);
					}
					else
					{
						statements.Add(new VariableDeclarationSyntax(span, true, variable.Type, variable.Name, null));
					}

					destination = variable.Name;
				}
				else if (statement is ExpressionStatementSyntax
				{
					Expression: BinaryExpressionSyntax
					{
						Left: IdentifierExpressionSyntax target
					}
				})
				{
					if (target.Name != "_")
					{
						destination = target.Name;
					}
				}

				if (destination is not null)
				{
					successPayload = MemberField(resultName, "Ok", catcher.Span);
				}

				dispatch = (IfStatementSyntax)BuildCatchDispatch(span, destination, catcher, resultName, successPayload);
				statements.Add(dispatch);
			}

			return new SelectedCatchExecution(
				temporary,
				statements.ToArray(),
				(IsPatternExpressionSyntax)dispatch.Condition)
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
	/// <param name="execution">
	/// The selected catch execution whose Err binding is replaced.
	/// </param>
	/// <returns>
	/// A new execution view whose Err handler declares the owned binding explicitly.
	/// </returns>
	public static SelectedCatchExecution BindSelectedCatchOwner(SelectedCatchExecution execution)
	{
		var previous = execution.Statements
			.OfType<IfStatementSyntax>()
			.Single();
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
			Statements = execution.Statements
				.Select(statement => ReferenceEquals(statement, previous) ? dispatch : statement)
				.ToArray(),
			OwnedErrorBinding = binding
		};
	}

	/// <summary>
	/// Stages an assignment handler's terminal value before its local defer
	/// copies, using the destination type selected by binding. The final
	/// assignment remains the handler's value boundary.
	/// </summary>
	/// <param name="execution">
	/// The selected catch execution whose handler tail is staged.
	/// </param>
	/// <param name="type">
	/// The destination type selected by binding for the staged value.
	/// </param>
	/// <returns>
	/// The updated execution view, or the original view when the handler tail does not match.
	/// </returns>
	public static SelectedCatchExecution StageSelectedCatchHandlerTail(SelectedCatchExecution execution, string type)
	{
		var dispatch = execution.Statements
			.OfType<IfStatementSyntax>()
			.Single();
		var handler = (BlockStatementSyntax)dispatch.ThenStatement;
		if (handler.Statements.Count < 2)
		{
			return execution;
		}

		if (handler.Statements[^2] is not BlockStatementSyntax { DeferredAction: null } cleanup)
		{
			return execution;
		}

		if (cleanup.Statements.Count == 0)
		{
			return execution;
		}

		if (!cleanup.Statements.All(statement =>
			statement is BlockStatementSyntax { DeferredAction: not null, IsDeferRegistration: false }))
		{
			return execution;
		}

		if (handler.Statements[^1] is not ExpressionStatementSyntax
			{
				Expression: BinaryExpressionSyntax
				{
					Operator: "=",
					Left: IdentifierExpressionSyntax destination
				} tail
			})
		{
			return execution;
		}

		var stage = execution.Temporary.Name + "_handler_value";
		var slot = new VariableDeclarationSyntax(tail.Right.Span, false, type, stage, tail.Right);
		var body = new BlockStatementSyntax(
			handler.Span,
			[
				.. handler.Statements.SkipLast(2),
				slot,
				cleanup,
				AssignStatement(tail.Span, destination.Name, Identifier(tail.Right.Span, stage))
			]);
		var branch = new IfStatementSyntax(dispatch.Span, dispatch.Condition, body, dispatch.ElseClause);

		return execution with
		{
			Statements = execution.Statements
				.Select(statement => ReferenceEquals(statement, dispatch) ? branch : statement)
				.ToArray()
		};
	}

	/// <summary>
	/// Stages the selected owning result in a private uninitialized slot.
	/// The handler finishes lexical cleanup before the written destination
	/// is replaced. Both arms retain their original selected operands.
	/// </summary>
	/// <param name="execution">
	/// The selected catch execution whose assignment arms are staged.
	/// </param>
	/// <param name="type">
	/// The destination type selected by binding for the staged value.
	/// </param>
	/// <param name="destination">
	/// The source destination identifier written after both arms complete.
	/// </param>
	/// <returns>
	/// The updated execution view with the staged assignment dispatch.
	/// </returns>
	public static SelectedCatchExecution StageSelectedCatchAssignment(SelectedCatchExecution execution, string type, string destination)
	{
		var dispatch = execution.Statements
			.OfType<IfStatementSyntax>()
			.Single();
		var handler = (BlockStatementSyntax)dispatch.ThenStatement;
		var failureStatement = (ExpressionStatementSyntax)handler.Statements.Last();
		var failure = (BinaryExpressionSyntax)failureStatement.Expression;
		var successStatement = (ExpressionStatementSyntax)dispatch.ElseClause!.Body.Statements.Single();
		var success = (BinaryExpressionSyntax)successStatement.Expression;
		var span = dispatch.Span;
		var stage = execution.Temporary.Name + "_value";
		var slot = new VariableDeclarationSyntax(span, true, type, stage, null);
		var errorBody = new BlockStatementSyntax(
			handler.Span,
			[
				.. handler.Statements.SkipLast(1),
				AssignStatement(failure.Span, stage, failure.Right)
			]);
		var okClause = new ElseClauseSyntax(
			span,
			new BlockStatementSyntax(span, [AssignStatement(success.Span, stage, success.Right)]));
		var branch = new IfStatementSyntax(span, dispatch.Condition, errorBody, okClause);

		return execution with
		{
			Statements =
			[
				execution.Temporary,
				slot,
				branch,
				AssignStatement(span, destination, Identifier(span, stage))
			]
		};
	}

	// Catch expression lowering.

	/// <summary>
	/// Lowers a variable declaration whose initializer is a catch expression, declaring the destination before dispatch.
	/// </summary>
	/// <param name="declaration">
	/// The variable declaration carrying the catch initializer.
	/// </param>
	/// <returns>
	/// A spliced statement list containing the destination declaration and catch dispatch.
	/// </returns>
	private SyntaxNode LowerCatchVarDecl(VariableDeclarationSyntax declaration)
	{
		var span = declaration.Span;
		var catcher = (CatchExpressionSyntax)declaration.Initializer!;
		var statements = new List<SyntaxNode>();

		var destinationName = declaration.Name;

		if (declaration.Type is not null)
		{
			statements.Add(new VariableDeclarationSyntax(span, true, declaration.Type, destinationName, null));
		}
		else
		{
			Report(span, CatchRequiresResultMessage, DiagnosticIds.CatchRequiresResult);
		}

		statements.Add(LowerCatchDispatchCore(span, destinationName, catcher));

		return new SplicedStatementListSyntax(span, statements);
	}

	/// <summary>
	/// Lowers a binary assignment whose right-hand side is a catch expression.
	/// </summary>
	/// <param name="assignment">
	/// The assignment expression carrying the catch expression.
	/// </param>
	/// <returns>
	/// The lowered catch dispatch node.
	/// </returns>
	private SyntaxNode LowerCatchAssign(BinaryExpressionSyntax assignment)
	{
		var span = assignment.Span;
		var catcher = (CatchExpressionSyntax)assignment.Right;

		return LowerCatchDispatchCore(span, ExpressionTargetName(assignment.Left), catcher);
	}

	/// <summary>
	/// Lowers an expression statement that consists solely of a catch expression.
	/// </summary>
	/// <param name="expressionStatement">
	/// The expression statement carrying the catch expression.
	/// </param>
	/// <returns>
	/// The lowered catch dispatch node for a side-effect-only catch.
	/// </returns>
	private SyntaxNode LowerCatchWholeExprStatement(ExpressionStatementSyntax expressionStatement)
	{
		var span = expressionStatement.Span;
		var catcher = (CatchExpressionSyntax)expressionStatement.Expression;

		return LowerCatchDispatchCore(span, null, catcher);
	}

	/// <summary>
	/// Declares the freshly-named result temp initialized from the operand and emits the dispatch.
	/// Shared by the declaration/assignment/whole-statement seams so each variant writes into an
	/// already-existing destination slot (or none) without re-declaring it.
	/// </summary>
	/// <param name="span">
	/// The source span used for generated statements.
	/// </param>
	/// <param name="destinationName">
	/// The destination identifier for the Ok payload, or <see langword="null"/> when the catch is a statement.
	/// </param>
	/// <param name="catcher">
	/// The catch expression being lowered.
	/// </param>
	/// <returns>
	/// A block containing the result temporary and catch dispatch.
	/// </returns>
	private SyntaxNode LowerCatchDispatchCore(TextSpan span, string? destinationName, CatchExpressionSyntax catcher)
	{
		var resultName = Fresh("__catch_res_");
		var statements = new List<SyntaxNode>
		{
			new VariableDeclarationSyntax(span, false, null, resultName, catcher.Operand),
			BuildCatchDispatch(span, destinationName, catcher, resultName),
		};

		return new BlockStatementSyntax(span, statements);
	}

	/// <summary>
	/// Lowers a return statement whose operand is a catch expression into a spliced return dispatch.
	/// </summary>
	/// <param name="returnStatement">
	/// The return statement carrying the catch expression.
	/// </param>
	/// <returns>
	/// A spliced statement list whose trailing return is the Ok payload.
	/// </returns>
	private SyntaxNode LowerCatchReturn(ReturnStatementSyntax returnStatement)
	{
		var span = returnStatement.Span;
		var catcher = (CatchExpressionSyntax)returnStatement.Expression!;
		var resultName = Fresh("__catch_res_");

		List<SyntaxNode> errorStatements;

		if (catcher.Lambda is { } lambda)
		{
			errorStatements = LambdaBodyStatements(
				lambda.Body,
				span,
				tailExpression => new ReturnStatementSyntax(span, tailExpression),
				dropTail: false);
		}
		else
		{
			errorStatements = [new ReturnStatementSyntax(span, catcher.Fallback)];
		}

		var errorBranch = new BlockStatementSyntax(span, errorStatements);
		var okPayload = MemberField(resultName, "Ok");

		// The seam must be spliced at block scope so the trailing `return` is the LAST
		// statement of the enclosing body and EndsWithReturn recognizes it.
		return new SplicedStatementListSyntax(
			span,
			[
				new VariableDeclarationSyntax(span, false, null, resultName, catcher.Operand),
				new IfStatementSyntax(
					span,
					new IsPatternExpressionSyntax(span, Identifier(resultName), "Err", catcher.Lambda?.ErrorName),
					errorBranch,
					null),
				new ReturnStatementSyntax(span, okPayload),
			]);
	}

	/// <summary>
	/// Builds the dispatch <c>if (res is Err [e]) { handler } else { dst = res.Ok; }</c>. With a
	/// null destination (a whole expression statement) the Ok branch is omitted and the handler
	/// runs purely for its side effects.
	/// </summary>
	/// <param name="span">
	/// The source span used for generated dispatch nodes.
	/// </param>
	/// <param name="destinationName">
	/// The destination identifier for the Ok payload, or <see langword="null"/> when the catch is a statement.
	/// </param>
	/// <param name="catcher">
	/// The catch expression being lowered.
	/// </param>
	/// <param name="resultName">
	/// The generated temporary holding the catch operand result.
	/// </param>
	/// <param name="successPayload">
	/// The prebuilt Ok payload expression when the caller already created it.
	/// </param>
	/// <returns>
	/// The generated catch dispatch statement.
	/// </returns>
	private SyntaxNode BuildCatchDispatch(
		TextSpan span,
		string? destinationName,
		CatchExpressionSyntax catcher,
		string resultName,
		MemberAccessExpressionSyntax? successPayload = null)
	{
		List<SyntaxNode> errorStatements;

		if (catcher.Lambda is { } lambda)
		{
			errorStatements = LambdaBodyStatements(
				lambda.Body,
				span,
				destinationName is not null
					? tailExpression => AssignStatement(span, destinationName, tailExpression)
					: tailExpression => new ExpressionStatementSyntax(span, tailExpression),
				dropTail: destinationName is null);
		}
		else if (destinationName is not null)
		{
			errorStatements = [AssignStatement(span, destinationName, catcher.Fallback!)];
		}
		else if (catcher.Fallback is not null)
		{
			errorStatements = [new ExpressionStatementSyntax(span, catcher.Fallback)];
		}
		else
		{
			errorStatements = [];
		}

		var errorBranch = new BlockStatementSyntax(span, errorStatements);

		ElseClauseSyntax? elseClause = null;

		if (destinationName is not null)
		{
			var successExpression = successPayload ?? MemberField(
				resultName,
				"Ok",
				_catchSourceStart is null ? null : catcher.Span);
			var successAssignment = AssignStatement(span, destinationName, successExpression);
			elseClause = new ElseClauseSyntax(
				span,
				new BlockStatementSyntax(span, [successAssignment]));
		}

		return new IfStatementSyntax(
			span,
			new IsPatternExpressionSyntax(span, Identifier(resultName), "Err", catcher.Lambda?.ErrorName),
			errorBranch,
			elseClause);
	}

	/// <summary>
	/// Rewrites a lambda body and projects its trailing <c>return</c> per the tail transformer.
	/// A body that is empty or does not end with a <c>return</c> statement is reported as CVL1058;
	/// when <paramref name="dropTail"/> is set (side-effect seam) the projected value statement is
	/// omitted and the body runs purely for its effects.
	/// </summary>
	/// <param name="body">
	/// The lambda body whose trailing return is projected.
	/// </param>
	/// <param name="span">
	/// The span used for diagnostics when the tail return is missing.
	/// </param>
	/// <param name="tailTransform">
	/// The projection applied to the trailing return expression.
	/// </param>
	/// <param name="dropTail">
	/// Whether the projected tail statement is omitted.
	/// </param>
	/// <returns>
	/// The body statements with the trailing return transformed or removed.
	/// </returns>
	private List<SyntaxNode> LambdaBodyStatements(
		BlockStatementSyntax body,
		TextSpan span,
		Func<ExpressionSyntax, SyntaxNode> tailTransform,
		bool dropTail)
	{
		var cloned = new List<SyntaxNode>(body.Statements);
		if (cloned.Count == 0 || cloned[^1] is not ReturnStatementSyntax { Expression: { } tailExpression })
		{
			Report(body.Span, CatchLambdaMissingReturnMessage, DiagnosticIds.CatchLambdaMissingReturn);

			return cloned
				.Where(statement => statement is not ReturnStatementSyntax)
				.ToList();
		}

		cloned.RemoveAt(cloned.Count - 1);

		if (!dropTail)
		{
			cloned.Add(tailTransform(tailExpression));
		}

		return cloned;
	}

	/// <summary>
	/// Resolves the identifier name when an assignment target is a plain identifier.
	/// </summary>
	/// <param name="expression">
	/// The assignment target expression to inspect.
	/// </param>
	/// <returns>
	/// The identifier name, or <see langword="null"/> when the target is not an identifier.
	/// </returns>
	private static string? ExpressionTargetName(ExpressionSyntax expression)
	{
		return expression is IdentifierExpressionSyntax identifier ? identifier.Name : null;
	}

	// Node factories.

	/// <summary>
	/// Creates an identifier expression without a source span.
	/// </summary>
	/// <param name="name">
	/// The identifier text.
	/// </param>
	/// <returns>
	/// A new identifier expression with an empty span.
	/// </returns>
	private static IdentifierExpressionSyntax Identifier(string name)
	{
		return new IdentifierExpressionSyntax(new TextSpan(), name);
	}

	/// <summary>
	/// Creates an identifier expression at a specific source span.
	/// </summary>
	/// <param name="span">
	/// The source span for the identifier.
	/// </param>
	/// <param name="name">
	/// The identifier text.
	/// </param>
	/// <returns>
	/// A new identifier expression at <paramref name="span"/>.
	/// </returns>
	private static IdentifierExpressionSyntax Identifier(TextSpan span, string name)
	{
		return new IdentifierExpressionSyntax(span, name);
	}

	/// <summary>
	/// Creates a member access expression for a field on a named base identifier.
	/// </summary>
	/// <param name="baseName">
	/// The base identifier name.
	/// </param>
	/// <param name="fieldName">
	/// The member field name.
	/// </param>
	/// <param name="origin">
	/// The optional origin span; an empty span is used when omitted.
	/// </param>
	/// <returns>
	/// The generated member access expression.
	/// </returns>
	private static MemberAccessExpressionSyntax MemberField(string baseName, string fieldName, TextSpan? origin = null)
	{
		var span = origin ?? new TextSpan();

		return new MemberAccessExpressionSyntax(span, new IdentifierExpressionSyntax(span, baseName), fieldName);
	}

	/// <summary>
	/// Creates an assignment expression statement for a generated target.
	/// </summary>
	/// <param name="span">
	/// The source span applied to the generated assignment.
	/// </param>
	/// <param name="target">
	/// The assignment target identifier name.
	/// </param>
	/// <param name="value">
	/// The expression assigned to the target.
	/// </param>
	/// <returns>
	/// The generated assignment statement.
	/// </returns>
	private static ExpressionStatementSyntax AssignStatement(TextSpan span, string target, ExpressionSyntax value)
	{
		return new ExpressionStatementSyntax(
			span,
			new BinaryExpressionSyntax(span, new IdentifierExpressionSyntax(span, target), "=", value));
	}

	/// <summary>
	/// Generates a unique temporary name, optionally anchored to the selected source start.
	/// </summary>
	/// <param name="prefix">
	/// The domain prefix for the generated name.
	/// </param>
	/// <returns>
	/// A fresh temporary identifier name.
	/// </returns>
	private string Fresh(string prefix)
	{
		var sourceStart = _selected?.SourceStart ?? _catchSourceStart;

		return sourceStart is null
			? $"{prefix}{_tempCounter++}"
			: $"{prefix}bound_{sourceStart}_{_tempCounter++}";
	}

	/// <summary>
	/// Reports a diagnostic against the current file context.
	/// </summary>
	/// <param name="span">
	/// The source span for the diagnostic.
	/// </param>
	/// <param name="message">
	/// The diagnostic message text.
	/// </param>
	/// <param name="diagnosticId">
	/// The diagnostic identifier to report.
	/// </param>
	private void Report(TextSpan span, string message, string diagnosticId)
	{
		_diagnostics.Report(_fileContext, span, message, diagnosticId);
	}

	/// <summary>
	/// Captures a selected catch clause together with its lowered dispatch metadata.
	/// </summary>
	/// <param name="Clause">
	/// The original catch clause syntax.
	/// </param>
	/// <param name="ErrorType">
	/// The selected error type key when the clause handles a typed error; otherwise null.
	/// </param>
	/// <param name="Variant">
	/// The optional variant path name used for value-pattern matching.
	/// </param>
	/// <param name="Binding">
	/// The optional binding name introduced by the catch clause.
	/// </param>
	/// <param name="IsBare">
	/// Whether the clause is a bare catch that becomes the trailing else branch.
	/// </param>
	/// <param name="Reachable">
	/// Whether the clause can still match a value in the lowered dispatch.
	/// </param>
	/// <param name="CoversError">
	/// Whether the clause covers the entire error type.
	/// </param>
	private sealed record ClausePattern(
		CatchClauseSyntax Clause,
		string? ErrorType,
		string? Variant,
		string? Binding,
		bool IsBare,
		bool Reachable, bool CoversError = false);
}
