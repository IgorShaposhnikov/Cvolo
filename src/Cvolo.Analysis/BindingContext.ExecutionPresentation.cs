using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<TryStatementSyntax, BlockStatementSyntax> _presentedTries = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<TryStatementSyntax, Dictionary<CallExpressionSyntax, BreakStatementSyntax>> _presentedTryExits = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<BreakStatementSyntax> _selectedResultErrorExits = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Materializes the presentation block for one already bound try
	/// statement from its selected typed plan and verified graph facts.
	/// </summary>
	internal BlockStatementSyntax? PresentTry(TryStatementSyntax statement)
	{
		if (_presentedTries.TryGetValue(statement, out var cached))
		{
			return cached;
		}

		var original = statement;

		if (!_boundTryPlans.TryGetValue(statement, out var plan))
		{
			foreach (var pair in _boundTryPlans)
			{
				if (SameSpan(pair.Key.Span, statement.Span))
				{
					original = pair.Key;
					plan = pair.Value;

					break;
				}
			}

			if (plan is null)
			{
				return null;
			}
		}

		if (_presentedTries.TryGetValue(original, out cached))
		{
			_presentedTries.TryAdd(statement, cached);

			return cached;
		}

		var publication = FindTryPublication(original, plan);
		var errorSites = publication?.HeapErrorSites
			.Where(pair => SameAttempt(pair.Value.Attempt, original))
			.Select(pair => (pair.Value.Call, Syntax: (SyntaxNode)new BreakStatementSyntax(pair.Value.Call.Span)))
			.OrderBy(pair => pair.Call.Span.Start)
			.ToArray()
			?? [];
		var byCall = new Dictionary<CallExpressionSyntax, BreakStatementSyntax>(ReferenceEqualityComparer.Instance);
		var breaks = new List<SyntaxNode>();

		foreach (var (call, syntax) in errorSites)
		{
			if (syntax is not BreakStatementSyntax exit || byCall.ContainsKey(call))
			{
				continue;
			}

			byCall.Add(call, exit);
			_selectedResultErrorExits.Add(exit);
			breaks.Add(exit);
		}

		var body = TransformBlock(statement.Body);
		var catches = statement.CatchClauses
			.Select(clause => TransformBlock(clause.Body))
			.ToList();
		var finallyBody = statement.FinallyBody is { } finallyBlock ? TransformBlock(finallyBlock) : null;
		if (finallyBody is not null)
		{
			body = AddFinallyMarkers(body);
			catches = catches
				.Select(AddFinallyMarkers)
				.ToList();
		}

		var statements = new List<SyntaxNode> { body };

		if (breaks.Count != 0)
		{
			statements.Add(new BlockStatementSyntax(statement.Span, breaks));
		}

		statements.AddRange(catches);

		if (finallyBody is not null)
		{
			statements.Add(finallyBody);
		}

		var result = new BlockStatementSyntax(statement.Span, statements);
		_presentedTries.Add(original, result);
		_presentedTries.TryAdd(statement, result);
		_presentedTryExits[original] = byCall;

		return result;
	}

	/// <summary>
	/// Returns the synthetic checked-error exit generated for one selected
	/// direct call occurrence of a bound try statement.
	/// </summary>
	internal BreakStatementSyntax? GetSelectedResultErrorExit(TryStatementSyntax attempt, CallExpressionSyntax call)
	{
		if (!_presentedTryExits.TryGetValue(attempt, out var byCall))
		{
			foreach (var pair in _presentedTryExits)
			{
				if (SameSpan(pair.Key.Span, attempt.Span))
				{
					byCall = pair.Value;

					break;
				}
			}
		}

		return byCall?.GetValueOrDefault(call);
	}

	/// <summary>
	/// Finds the published body whose heap error sites or operations belong to the selected try attempt.
	/// </summary>
	private ScalarHirBuilder.Publication? FindTryPublication(TryStatementSyntax attempt, HirTryPlan? plan)
	{
		foreach (var body in _hirPublications.PublishedBodies)
		{
			var publication = body.Publication;
			if (MatchesTryPublication(publication, attempt, plan))
			{
				return publication;
			}
		}

		foreach (var publication in _privateReleaseInputs.Values)
		{
			if (MatchesTryPublication(publication, attempt, plan))
			{
				return publication;
			}
		}

		return null;
	}

	/// <summary>
	/// Determines whether a publication records error sites or operations for the selected try attempt.
	/// </summary>
	private static bool MatchesTryPublication(ScalarHirBuilder.Publication publication, TryStatementSyntax attempt, HirTryPlan? plan)
	{
		if (publication.HeapErrorSites.Values.Any(pair => SameAttempt(pair.Attempt, attempt)))
		{
			return true;
		}

		if (plan is null)
		{
			return false;
		}

		return publication.Body.Operations
			.OfType<HirTry>()
			.Any(item => item.Origin == plan.Origin);
	}

	/// <summary>
	/// Determines whether two try attempts refer to the same syntax node or source span.
	/// </summary>
	private static bool SameAttempt(TryStatementSyntax left, TryStatementSyntax right)
	{
		if (ReferenceEquals(left, right))
		{
			return true;
		}

		return SameSpan(left.Span, right.Span);
	}

	/// <summary>
	/// Determines whether two source spans have the same start offset and length.
	/// </summary>
	private static bool SameSpan(Cvolo.Core.Diagnostics.TextSpan left, Cvolo.Core.Diagnostics.TextSpan right)
	{
		if (left.Start != right.Start)
		{
			return false;
		}

		return left.Length == right.Length;
	}

	/// <summary>
	/// Rebuilds a block while transforming each statement through the presentation pass.
	/// </summary>
	private BlockStatementSyntax TransformBlock(BlockStatementSyntax block)
	{
		var statements = block.Statements
			.Select(TransformStatement)
			.ToList();

		return new BlockStatementSyntax(block.Span, statements)
		{
			DeferredAction = block.DeferredAction,
			IsDeferRegistration = block.IsDeferRegistration,
			IsFinallyExitCopy = block.IsFinallyExitCopy,
			CleanupExit = block.CleanupExit,
			StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
		};
	}

	/// <summary>
	/// Rebuilds a statement so nested try blocks receive their presentation markers.
	/// </summary>
	private SyntaxNode TransformStatement(SyntaxNode statement)
	{
		switch (statement)
		{
			case TryStatementSyntax attempt:
				return PresentTry(attempt) ?? TransformBlock(attempt.Body);

			case BlockStatementSyntax block:
				return TransformBlock(block);

			case LabeledBlockStatementSyntax labeled:
				return new LabeledBlockStatementSyntax(labeled.Span, labeled.Label, TransformBlock(labeled.Body));

			case IfStatementSyntax branch:
				{
					var thenStatement = TransformBranch(branch.ThenStatement);
					var elseClause = branch.ElseClause is { } other
						? new ElseClauseSyntax(other.Span, TransformBlock(other.Body))
						: null;

					return new IfStatementSyntax(branch.Span, branch.Condition, thenStatement, elseClause);
				}

			case WhileStatementSyntax loop:
				return new WhileStatementSyntax(loop.Span, loop.Condition, TransformBranch(loop.Body), loop.Label);

			case ForStatementSyntax loop:
				return new ForStatementSyntax(
					loop.Span,
					loop.Initializer,
					loop.Condition,
					loop.Increment,
					TransformBranch(loop.Body),
					loop.Label);

			case ForEachStatementSyntax loop:
				return new ForEachStatementSyntax(
					loop.Span,
					loop.BindingKind,
					loop.ExplicitItemType,
					loop.ItemName,
					loop.Collection,
					TransformBlock(loop.Body),
					loop.Label)
				{
					ItemTypeName = loop.ItemTypeName,
					ItemBindingTypeName = loop.ItemBindingTypeName,
					IsReferenceBinding = loop.IsReferenceBinding,
					CurrentReturnsReference = loop.CurrentReturnsReference,
					GetEnumeratorFunctionName = loop.GetEnumeratorFunctionName,
					MoveNextFunctionName = loop.MoveNextFunctionName,
					CurrentFunctionName = loop.CurrentFunctionName,
					EnumeratorTypeName = loop.EnumeratorTypeName,
					ArraySize = loop.ArraySize,
					ExecutionOrigin = loop.ExecutionOrigin
				};

			case SwitchStatementSyntax dispatch:
				{
					var cases = dispatch.Cases
						.Select(TransformSwitchCase)
						.ToList();

					return new SwitchStatementSyntax(dispatch.Span, dispatch.Expression, cases);
				}

			case UnsafeBlockStatementSyntax unsafeBlock:
				return new UnsafeBlockStatementSyntax(unsafeBlock.Span, TransformBlock(unsafeBlock.Body));

			default:
				return statement;
		}

		// <summary>
		// Rebuilds a switch case while transforming each nested statement through the presentation pass.
		// </summary>
		SwitchCaseSyntax TransformSwitchCase(SwitchCaseSyntax item)
		{
			var body = item.Body
				.Select(TransformStatement)
				.ToList();

			return new SwitchCaseSyntax(item.Span, item.VariantName, item.VariableName, item.IsDefault, body);
		}
	}

	/// <summary>
	/// Transforms a block statement directly or delegates a single-statement branch to statement transformation.
	/// </summary>
	private SyntaxNode TransformBranch(SyntaxNode statement)
	{
		if (statement is BlockStatementSyntax block)
		{
			return TransformBlock(block);
		}

		return TransformStatement(statement);
	}

	/// <summary>
	/// Inserts cleanup-exit marker blocks before transformed statements and rebuilds the containing block.
	/// </summary>
	private BlockStatementSyntax AddFinallyMarkers(BlockStatementSyntax block)
	{
		var statements = new List<SyntaxNode>();

		foreach (var statement in block.Statements)
		{
			if (statement is ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax)
			{
				var identity = statement is ReturnStatementSyntax returned
					? returned.CleanupOrigin ?? returned
					: statement;

				for (var ordinal = 0; ordinal < 4; ordinal++)
				{
					statements.Add(new BlockStatementSyntax(statement.Span, new List<SyntaxNode>())
					{
						CleanupExit = new CleanupExitSite(identity, ordinal)
					});
				}
			}

			statements.Add(TransformFinallyMarkers(statement));
		}

		return new BlockStatementSyntax(block.Span, statements)
		{
			DeferredAction = block.DeferredAction,
			IsDeferRegistration = block.IsDeferRegistration,
			IsFinallyExitCopy = block.IsFinallyExitCopy,
			CleanupExit = block.CleanupExit,
			StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
		};
	}

	/// <summary>
	/// Inserts finally-exit markers into nested blocks and loop branches of a statement.
	/// </summary>
	private SyntaxNode TransformFinallyMarkers(SyntaxNode statement)
	{
		switch (statement)
		{
			case BlockStatementSyntax block:
				return AddFinallyMarkers(block);

			case LabeledBlockStatementSyntax labeled:
				return new LabeledBlockStatementSyntax(labeled.Span, labeled.Label, AddFinallyMarkers(labeled.Body));

			case IfStatementSyntax branch:
				{
					var thenStatement = TransformFinallyBranch(branch.ThenStatement);
					var elseClause = branch.ElseClause is { } other
						? new ElseClauseSyntax(other.Span, AddFinallyMarkers(other.Body))
						: null;

					return new IfStatementSyntax(branch.Span, branch.Condition, thenStatement, elseClause);
				}

			case WhileStatementSyntax loop:
				return new WhileStatementSyntax(loop.Span, loop.Condition, TransformFinallyBranch(loop.Body), loop.Label);

			case ForStatementSyntax loop:
				return new ForStatementSyntax(
					loop.Span,
					loop.Initializer,
					loop.Condition,
					loop.Increment,
					TransformFinallyBranch(loop.Body),
					loop.Label);

			case ForEachStatementSyntax loop:
				return new ForEachStatementSyntax(
					loop.Span,
					loop.BindingKind,
					loop.ExplicitItemType,
					loop.ItemName,
					loop.Collection,
					AddFinallyMarkers(loop.Body),
					loop.Label)
				{
					ItemTypeName = loop.ItemTypeName,
					ItemBindingTypeName = loop.ItemBindingTypeName,
					IsReferenceBinding = loop.IsReferenceBinding,
					CurrentReturnsReference = loop.CurrentReturnsReference,
					GetEnumeratorFunctionName = loop.GetEnumeratorFunctionName,
					MoveNextFunctionName = loop.MoveNextFunctionName,
					CurrentFunctionName = loop.CurrentFunctionName,
					EnumeratorTypeName = loop.EnumeratorTypeName,
					ArraySize = loop.ArraySize,
					ExecutionOrigin = loop.ExecutionOrigin
				};

			case SwitchStatementSyntax dispatch:
				{
					var cases = dispatch.Cases
						.Select(TransformFinallySwitchCase)
						.ToList();

					return new SwitchStatementSyntax(dispatch.Span, dispatch.Expression, cases);
				}

			case UnsafeBlockStatementSyntax unsafeBlock:
				return new UnsafeBlockStatementSyntax(unsafeBlock.Span, AddFinallyMarkers(unsafeBlock.Body));

			default:
				return statement;
		}

		// <summary>
		// Rebuilds a nested switch case while inserting finally-exit markers into each statement.
		// </summary>
		SwitchCaseSyntax TransformFinallySwitchCase(SwitchCaseSyntax item)
		{
			var body = item.Body
				.Select(TransformFinallyMarkers)
				.ToList();

			return new SwitchCaseSyntax(item.Span, item.VariantName, item.VariableName, item.IsDefault, body);
		}

		// <summary>
		// Applies finally-exit marker insertion directly to a block branch or recurses through a single statement.
		// </summary>
		SyntaxNode TransformFinallyBranch(SyntaxNode body)
		{
			if (body is BlockStatementSyntax block)
			{
				return AddFinallyMarkers(block);
			}

			return TransformFinallyMarkers(body);
		}
	}
}
