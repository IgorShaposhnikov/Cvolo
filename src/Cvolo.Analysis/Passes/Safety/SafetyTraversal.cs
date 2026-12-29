using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Coordinates the single recursive syntax traversal for safety analysis and dispatches each
/// structural check to the analyzer that owns its state and diagnostics.
/// </summary>
internal sealed class SafetyTraversal(
	BindingContext context,
	BorrowTracker borrows,
	UnsafeContextValidator unsafeContext,
	ReferenceLifetimeAnalyzer referenceLifetimes,
	MoveAnalyzer moves,
	UnboundValidator unbound,
	ForEachSafetyValidator forEachSafety,
	SafeDelegateAnalyzer safeDelegates,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> resolveExpressionType,
	Func<ExpressionSyntax, string?> getBaseIdentifierName)
{
	/// <summary>
	/// Binds the verified ownership-flow facts for the current function into
	/// the shared traversal and its move-state analyzer.
	/// </summary>
	internal void SetGraphFacts(Cvolo.Analysis.MIR.IMirOwnershipFlowFacts? graphFacts)
	{
		moves.SetGraphFacts(graphFacts);
	}

	/// <summary>
	/// Walks one block in source order, preserving non-lexical borrow release and block-exit
	/// lifetime cleanup around the existing statement traversal.
	/// </summary>
	public void CheckBlockSafety(BlockStatementSyntax block, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		if (block is null)
			return;

		var borrowState = borrows.CaptureBlockState(block);
		var statements = block.Statements;

		for (var i = 0; i < statements.Count; i++)
		{
			var statement = statements[i];
			borrows.ReleaseExpiredBorrows(statement.Span.Start, block, i);
			CheckStatementSafety(statement, scope, function);
		}

		// Release all borrows and refs taken in this block at block exit.
		foreach (var name in borrows.ExitBlock(borrowState))
		{
			referenceLifetimes.RemoveVariable(name);
		}
	}

	/// <summary>
	/// Dispatches one statement to the existing safety checks without introducing an additional
	/// syntax walk or changing their source-order execution.
	/// </summary>
	private void CheckStatementSafety(SyntaxNode statement, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		if (statement is null)
			return;

		switch (statement)
		{
			case VariableDeclarationSyntax declaration:
				if (context.VariableSymbols.TryGetValue(declaration, out var symbol))
				{
					scope.Declare(symbol);
					moves.TrackDeclaration(declaration, symbol);

					if (declaration.Initializer is not null)
					{
						CheckExpressionSafety(declaration.Initializer, scope);
						moves.EmitLargeCopyWarningIfNeeded(declaration.Initializer, scope);

						referenceLifetimes.TrackDeclaration(declaration, symbol, scope);

						unbound.TrackLocalReferenceDeclaration(declaration);

						safeDelegates.TrackDeclaration(declaration, symbol, scope);
					}

					// CVL1005: Raw pointer variables cannot be declared outside unsafe.
					unsafeContext.ValidateRawPointerDeclaration(symbol, declaration.Span);

					borrows.VerifyDeclarationBorrow(declaration, scope, function);
				}

				break;

			case SwitchStatementSyntax switchStatement:
				CheckSwitchStatementSafety(switchStatement, scope, function);

				break;

			case ReturnStatementSyntax returnStatement:
				if (returnStatement.Expression is not null)
				{
					CheckExpressionSafety(returnStatement.Expression, scope);
					safeDelegates.ValidateReturn(returnStatement.Expression, scope);
				}

				referenceLifetimes.VerifyReturnLifetime(returnStatement, function, scope);

				break;

			case ExpressionStatementSyntax expressionStatement:
				CheckExpressionSafety(expressionStatement.Expression, scope);

				break;

			case IfStatementSyntax ifStatement:
				CheckExpressionSafety(ifStatement.Condition, scope);
				CheckStatementSafety(ifStatement.ThenStatement, scope, function);

				if (ifStatement.ElseClause is not null)
				{
					CheckStatementSafety(ifStatement.ElseClause.Body, scope, function);
				}

				break;

			case BlockStatementSyntax block:
				CheckBlockSafety(block, new SymbolTable(scope), function);

				break;

			case LabeledBlockStatementSyntax labeledBlock:
				CheckBlockSafety(labeledBlock.Body, new SymbolTable(scope), function);

				break;

			case WhileStatementSyntax whileStatement:
				CheckExpressionSafety(whileStatement.Condition, scope);

				if (whileStatement.Body is BlockStatementSyntax whileBlock)
				{
					CheckBlockSafety(whileBlock, new SymbolTable(scope), function);
				}
				else
				{
					CheckStatementSafety(whileStatement.Body, scope, function);
				}

				break;

			case ForStatementSyntax forStatement:
				if (forStatement.Initializer is not null)
				{
					CheckStatementSafety(forStatement.Initializer, scope, function);
				}

				CheckExpressionSafety(forStatement.Condition, scope);
				CheckExpressionSafety(forStatement.Increment, scope);

				if (forStatement.Body is BlockStatementSyntax forBlock)
				{
					CheckBlockSafety(forBlock, new SymbolTable(scope), function);
				}
				else
				{
					CheckStatementSafety(forStatement.Body, scope, function);
				}

				break;

			case ForEachStatementSyntax forEachStatement:
				CheckExpressionSafety(forEachStatement.Collection, scope);

				if (forEachStatement.Body is BlockStatementSyntax forEachBlock)
				{
					forEachSafety.Validate(forEachStatement, forEachBlock);
					CheckBlockSafety(forEachBlock, new SymbolTable(scope), function);
				}
				else
				{
					CheckStatementSafety(forEachStatement.Body, scope, function);
				}

				break;

			case UnsafeBlockStatementSyntax unsafeBlock:
				unsafeContext.Push(SafetyTier.Unsafe);
				CheckBlockSafety(unsafeBlock.Body, new SymbolTable(scope), function);
				unsafeContext.Pop();

				break;

			case BreakStatementSyntax:
			case ContinueStatementSyntax:
				break;
		}
	}

	/// <summary>
	/// Walks one expression using the original recursive order and delegates stateful checks to the
	/// existing move, unbound, lifetime, borrow, unsafe-context, and safe-delegate analyzers.
	/// </summary>
	public void CheckExpressionSafety(ExpressionSyntax expression, SymbolTable scope)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				moves.VerifyReadable(identifier, scope);

				break;

			case NullLiteralExpressionSyntax:
				unsafeContext.ValidateNullLiteral(expression.Span);

				break;

			case MemberAccessExpressionSyntax memberAccess:
				CheckExpressionSafety(memberAccess.Expression, scope);
				unbound.ValidateMemberAccess(memberAccess, scope);

				break;

			case IndexExpressionSyntax indexExpression:
				CheckExpressionSafety(indexExpression.Left, scope);
				CheckExpressionSafety(indexExpression.Index, scope);

				break;

			case BorrowExpressionSyntax borrowExpression:
				CheckExpressionSafety(borrowExpression.Expression, scope);

				break;

			case UnaryExpressionSyntax unaryExpression:
				CheckExpressionSafety(unaryExpression.Operand, scope);

				// Target-typed native function addresses carry their own contextual unsafe
				// diagnostic from ValidationPass; do not add the generic data-address error.
				if (!context.Facts.NativeFunctionAddresses.ContainsKey(unaryExpression))
				{
					unsafeContext.ValidateUnaryOperation(unaryExpression);
				}

				break;

			case StructInitializationExpressionSyntax structInitialization:
				foreach (var initializer in structInitialization.Initializers)
				{
					CheckExpressionSafety(initializer.Expression, scope);
				}

				break;

			case AsmExpressionSyntax asmExpression:
				foreach (var operand in asmExpression.Operands)
				{
					CheckExpressionSafety(operand.Expression, scope);
				}

				break;

			case CallExpressionSyntax callExpression:
				// Qualified receiver calls store their target as a string, not an
				// IdentifierExpressionSyntax child. Verify the root object has not
				// been moved, just as we verify a receiver mentioned in an argument.
				var receiverDot = callExpression.FunctionName.IndexOf('.');
				if (receiverDot > 0)
				{
					var receiverName = callExpression.FunctionName[..receiverDot];
					if (IsKnownReceiverName(receiverName, scope))
					{
						moves.VerifyReadable(
							new IdentifierExpressionSyntax(callExpression.Span, receiverName),
							scope);
					}
				}

				foreach (var argument in context.GetEffectiveCallArguments(callExpression))
				{
					CheckExpressionSafety(argument, scope);
					moves.HandleByValueArgument(argument, scope);
				}

				break;

			case TernaryExpressionSyntax conditional when OwnershipTypeFacts.GetConditionalWholeOwners(conditional, scope, context) is { } owners:
				CheckExpressionSafety(conditional.Condition, scope);
				CheckExpressionSafety(conditional.ThenExpression, scope);
				CheckExpressionSafety(conditional.ElseExpression, scope);
				borrows.VerifyUnlocked(conditional.ThenExpression, "move");

				if (!ReferenceEquals(owners.Then, owners.Else))
				{
					borrows.VerifyUnlocked(conditional.ElseExpression, "move");
				}

				// A subsequent unconditional read cannot assume which source
				// survived. Runtime flags retain the actual destruction state.
				moves.MarkMoved(owners.Then);
				moves.MarkMoved(owners.Else);

				break;

			case LambdaExpressionSyntax lambda:
				safeDelegates.ValidateLambda(lambda, scope);

				break;

			case BinaryExpressionSyntax binary:
				CheckExpressionSafety(binary.Right, scope);

				if (binary.Operator == "=")
				{
					safeDelegates.ValidateAssignment(binary, scope);
				}

				if (binary.Operator == "=" && binary.Left is IdentifierExpressionSyntax leftIdentifier)
				{
					var leftSymbol = scope.Lookup(leftIdentifier.Name) as VariableSymbol
						?? context.ResolveGlobalReference(leftIdentifier.Name, out _);
					if (leftSymbol is not null)
					{
						borrows.VerifyUnlocked(binary.Left, "reassign");
						moves.ResetMoved(leftSymbol);
						moves.HandleCopyAssignment(binary.Right, scope);

						unbound.ValidateGlobalAssignmentEscape(binary, leftSymbol, scope);
						referenceLifetimes.TrackAssignment(leftIdentifier, leftSymbol, binary.Right, binary.Span, scope);
					}
				}
				else
				{
					CheckExpressionSafety(binary.Left, scope);

					unbound.ValidateReferenceFieldAssignment(binary, scope);
				}

				break;
		}
	}

	/// <summary>
	/// Returns whether a qualified call receiver name resolves to a local or global symbol whose
	/// readability must be verified before the call.
	/// </summary>
	private bool IsKnownReceiverName(string receiverName, SymbolTable scope)
	{
		if (scope.Lookup(receiverName) is VariableSymbol)
			return true;

		return context.ResolveGlobalReference(receiverName, out _) is not null;
	}

	/// <summary>
	/// Checks each switch arm in the original sequence and brackets reference-pattern promotions
	/// with the same synthetic borrow registration and cleanup used by the inline traversal.
	/// </summary>
	private void CheckSwitchStatementSafety(SwitchStatementSyntax switchStatement, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		CheckExpressionSafety(switchStatement.Expression, scope);
		var parentName = getBaseIdentifierName(switchStatement.Expression);

		foreach (var switchCase in switchStatement.Cases)
		{
			var targetType = resolveExpressionType(switchStatement.Expression, scope);
			var hasRefPromotion = switchCase.VariableName is not null && targetType is PointerTypeSymbol;
			if (hasRefPromotion && parentName is not null)
			{
				var isMutable = targetType is PointerTypeSymbol { IsMutable: true };
				borrows.RegisterBorrow(switchCase.VariableName!, parentName, isMutable, switchCase.Span);
			}

			CheckBlockSafety(
				new BlockStatementSyntax(switchCase.Span, switchCase.Body),
				new SymbolTable(scope),
				function);

			if (hasRefPromotion && parentName is not null)
			{
				borrows.RemoveBorrower(switchCase.VariableName!);
			}
		}
	}
}
