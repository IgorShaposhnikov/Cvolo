using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.VisibilityChecks;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Validates statement-level semantics during the single validation traversal.
/// </summary>
/// <remarks>
/// This validator owns lexical blocks, local declarations, returns, loops, foreach validation,
/// unsafe-block state, and control-exit checks. Expression semantics and switch-specific semantics
/// are delegated to their dedicated validators so validation still performs one AST walk.
/// </remarks>
internal sealed class StatementValidator(
	BindingContext context,
	ValidationContext validation,
	ClassificationAnalyzer classification,
	OverloadResolver overloads,
	CallResolver calls,
	Action<ExpressionSyntax, SymbolTable, TypeSymbol?> validateExpression,
	Action<BinaryExpressionSyntax, SymbolTable, TypeSymbol?> validatePreboundAssignment,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?, TypeSymbol?> getExpressionType,
	Action<LambdaExpressionSyntax, DelegateTypeSymbol, SymbolTable> validateTargetTypedLambda,
	Action<ExpressionSyntax, DelegateTypeSymbol, SymbolTable> validateFunctionGroupConversion,
	Action<ExpressionSyntax, DelegateTypeSymbol, SymbolTable> validateDelegateValue,
	Func<MemberAccessExpressionSyntax, SymbolTable, bool> isMethodGroupReference,
	Action<ExpressionSyntax, SymbolTable> validateMustUseDiscard,
	Func<SwitchValidator> getSwitchValidator)
{
	private const int MaxValuePassedUnionBytes = 16;
	private const int MaxStackAllocationBytes = 1_048_576;

	private ValidationContext _validation
	{
		get => validation;
	}

	private ClassificationAnalyzer Classification
	{
		get => classification;
	}

	private OverloadResolver Overloads
	{
		get => overloads;
	}

	private CallResolver Calls
	{
		get => calls;
	}

	private SwitchValidator Switches
	{
		get => getSwitchValidator();
	}

	/// <summary>
	/// Tracks deferred stacked capture bindings for one function and defer site.
	/// </summary>
	private sealed class StackedDeferBinding
	{
		internal TypeSymbol[]? Types { get; set; }
		internal bool Failed { get; set; }
		internal SymbolTable? RegistrationScope { get; set; }
		internal int UnsafeDepth { get; set; }
		internal List<BlockStatementSyntax> Pending { get; } = [];
		internal HashSet<BlockStatementSyntax> Bound { get; } = new(ReferenceEqualityComparer.Instance);
	}

	private readonly Dictionary<(FunctionDeclarationSyntax Function, DeferSite Site), StackedDeferBinding> _stackedDeferBindings = [];
	private int _deferBodyDepth;

	/// <summary>
	/// Delegates expression validation to the shared expression validator.
	/// </summary>
	private void CheckExpression(ExpressionSyntax expression, SymbolTable scope, TypeSymbol? expectedType = null)
	{
		validateExpression(expression, scope, expectedType);
	}

	/// <summary>
	/// Delegates semantic expression typing to the shared expression validator.
	/// </summary>
	private TypeSymbol? GetExpressionType(ExpressionSyntax expression, SymbolTable scope, TypeSymbol? expectedType = null)
	{
		return getExpressionType(expression, scope, expectedType);
	}

	/// <summary>
	/// Checks that a condition expression has the boolean type required by control flow.
	/// </summary>
	private void CheckConditionType(ExpressionSyntax condition, SymbolTable scope)
	{
		// An assignment is not a value a condition may consume, and it has no value type
		// to test, so it is reported before the type check.
		if (condition is BinaryExpressionSyntax { Operator: "=" })
		{
			var message = "Condition must be 'bool'; an assignment is not a value a condition may use.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				condition.Span,
				message,
				DiagnosticIds.ConditionMustBeBoolFound);

			return;
		}

		var conditionType = GetExpressionType(condition, scope);
		if (conditionType is not null && conditionType.Name != "bool")
		{
			var message = $"Condition must be 'bool', found '{conditionType.Name}'.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				condition.Span,
				message,
				DiagnosticIds.ConditionMustBeBoolFound);
		}
	}

	/// <summary>
	/// Delegates target-typed lambda validation to the shared expression validator.
	/// </summary>
	private void CheckTargetTypedLambda(LambdaExpressionSyntax lambda, DelegateTypeSymbol delegateType, SymbolTable scope)
	{
		validateTargetTypedLambda(lambda, delegateType, scope);
	}

	/// <summary>
	/// Delegates function-group conversion validation to the shared expression validator.
	/// </summary>
	private void CheckFunctionGroupConversion(ExpressionSyntax expression, DelegateTypeSymbol delegateType, SymbolTable scope)
	{
		validateFunctionGroupConversion(expression, delegateType, scope);
	}

	/// <summary>
	/// Returns whether a member access is a bound method group rather than data access.
	/// </summary>
	private bool IsMethodGroupReference(MemberAccessExpressionSyntax memberAccess, SymbolTable scope)
	{
		return isMethodGroupReference(memberAccess, scope);
	}

	/// <summary>
	/// Delegates must-use discard validation to the shared expression validator.
	/// </summary>
	private void CheckMustUseDiscard(ExpressionSyntax expression, SymbolTable scope)
	{
		validateMustUseDiscard(expression, scope);
	}

	/// <summary>
	/// Delegates contextual delegate-value validation to the shared expression validator.
	/// </summary>
	private void CheckDelegateValue(ExpressionSyntax expression, DelegateTypeSymbol delegateType, SymbolTable scope)
	{
		validateDelegateValue(expression, delegateType, scope);
	}

	/// <summary>
	/// Validates a lexical statement block while maintaining its label scope.
	/// </summary>
	public void CheckBlock(BlockStatementSyntax? block, SymbolTable scope, FunctionDeclarationSyntax currentFunc)
	{
		CheckBlock(block, scope, currentFunc, null);
	}

	/// <summary>
	/// Validates a lexical statement block, optionally resuming at a deferred invocation slot.
	/// </summary>
	private void CheckBlock(
		BlockStatementSyntax? block,
		SymbolTable scope,
		FunctionDeclarationSyntax currentFunc,
		ResultTryBinder? tryBinding,
		int skip = 0)
	{
		if (block is null)
			return;

		// Only the root block owns a binding observation scope. Nested lexical
		// blocks contribute to it; recursively demanded specializations have
		// independent scopes and also contribute their actual reads to the caller.
		using var reads = ReferenceEquals(block, currentFunc.Body) ? context.SemanticQueries.BeginReadCapture() : null;
		if (reads is not null)
		{
			foreach (var key in _stackedDeferBindings.Keys
				.Where(key => ReferenceEquals(key.Function, currentFunc))
				.ToArray())
			{
				_stackedDeferBindings.Remove(key);
			}
		}

		var errorsBefore = reads is null ? 0 : CountErrors();
		_validation.LabelScopes.Push([]);

		try
		{
			for (var index = skip; index < block.Statements.Count; index++)
			{
				tryBinding?.BeginStatement();
				CheckStatement(block.Statements[index], scope, currentFunc, tryBinding);
			}

			if (reads is not null)
			{
				var hasNewErrors = CountErrors() > errorsBefore;
				context.RecordBodyBinding(currentFunc, BodyBindingMode.Ordinary, hasNewErrors, reads.Complete());
			}
		}
		finally
		{
			_validation.LabelScopes.Pop();
		}
	}

	/// <summary>
	/// Dispatches validation for one statement without starting a second AST traversal.
	/// </summary>
	private void CheckStatement(SyntaxNode stmt, SymbolTable scope, FunctionDeclarationSyntax currentFunc, ResultTryBinder? tryBinding = null)
	{
		if (FindCatchSeam(stmt) is { } catcher)
		{
			BindCatchExpression(stmt, catcher, scope, currentFunc);

			return;
		}

		switch (stmt)
		{
			case ReturnStatementSyntax returnStatement:
				CheckReturnStatement(returnStatement, scope, currentFunc);

				break;

			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call } when tryBinding is not null:
				{
					CheckExpression(call, scope);
					tryBinding.Project(call, GetExpressionType(call, scope), null, discard: true, out var checkedCall);

					if (!checkedCall)
					{
						CheckMustUseDiscard(call, scope);
					}

					break;
				}

			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Right: CallExpressionSyntax call } assignment } when tryBinding is not null:
				{
					CheckExpression(call, scope);
					var discard = assignment.Left is IdentifierExpressionSyntax { Name: "_" };
					var destination = discard ? null : GetExpressionType(assignment.Left, scope);
					var projected = tryBinding.Project(call, GetExpressionType(call, scope), destination, discard, out _);
					validatePreboundAssignment(assignment, scope, projected);

					break;
				}

			case ExpressionStatementSyntax expressionStatement:
				CheckExpression(expressionStatement.Expression, scope);
				CheckMustUseDiscard(expressionStatement.Expression, scope);

				break;

			case VariableDeclarationSyntax variableDeclaration:
				CheckVariableDeclaration(variableDeclaration, scope, currentFunc, tryBinding);

				break;

			case BlockStatementSyntax block:
				CheckBlock(block, new SymbolTable(scope), currentFunc);

				break;

			case LabeledBlockStatementSyntax labeledBlock:
				{
					var currentScope = _validation.LabelScopes.Count > 0 ? _validation.LabelScopes.Peek() : null;
					if (currentScope is not null && !currentScope.Add(labeledBlock.Label))
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						var message = $"Label '{labeledBlock.Label}' redeclared in the same enclosing scope.";
						context.Diagnostics.Report(
							currentFileContext,
							labeledBlock.Span,
							message,
							DiagnosticIds.DuplicateLabel);
					}

					_validation.BlockLabels.Push(labeledBlock.Label);
					CheckBlock(labeledBlock.Body, new SymbolTable(scope), currentFunc);
					_validation.BlockLabels.Pop();

					break;
				}

			case IfStatementSyntax ifStatement:
				CheckExpression(ifStatement.Condition, scope);
				CheckConditionType(ifStatement.Condition, scope);
				CheckStatement(ifStatement.ThenStatement, scope, currentFunc);

				if (ifStatement.ElseClause is not null)
				{
					CheckStatement(ifStatement.ElseClause.Body, scope, currentFunc);
				}

				break;

			case WhileStatementSyntax whileStatement:
				EnterLoop(whileStatement.Label, whileStatement.Span);
				CheckExpression(whileStatement.Condition, scope);
				CheckConditionType(whileStatement.Condition, scope);
				CheckStatement(whileStatement.Body, scope, currentFunc);
				ExitLoop();

				break;

			case ForStatementSyntax forStatement:
				{
					var forScope = new SymbolTable(scope);
					EnterLoop(forStatement.Label, forStatement.Span);
					CheckVariableDeclaration(forStatement.Initializer, forScope, currentFunc);
					CheckExpression(forStatement.Condition, forScope);
					CheckConditionType(forStatement.Condition, forScope);
					CheckExpression(forStatement.Increment, forScope);
					CheckStatement(forStatement.Body, forScope, currentFunc);
					ExitLoop();

					break;
				}

			case ForEachStatementSyntax forEachStatement:
				{
					var forEachScope = new SymbolTable(scope);
					EnterLoop(forEachStatement.Label, forEachStatement.Span);
					CheckForEachStatement(forEachStatement, forEachScope, currentFunc);
					ExitLoop();

					break;
				}

			case UnsafeBlockStatementSyntax unsafeBlock:
				_validation.UnsafeDepth++;
				CheckBlock(unsafeBlock.Body, new SymbolTable(scope), currentFunc);
				_validation.UnsafeDepth--;

				break;

			case SwitchStatementSyntax switchStatement:
				Switches.Validate(switchStatement, scope, currentFunc);

				break;

			case TryStatementSyntax tryStmt:
				{
					context.PublishTryPlan(tryStmt, null);
					var binding = new ResultTryBinder(context, tryStmt);
					CheckBlock(tryStmt.Body, new SymbolTable(scope), currentFunc, binding);

					foreach (var clause in tryStmt.CatchClauses)
					{
						var clauseScope = new SymbolTable(scope);
						var bindingType = binding.BindCatch(clause);
						if (clause.BindingName is not null && bindingType is not null)
						{
							clauseScope.Declare(new VariableSymbol(clause.BindingName, bindingType, isMutable: false)
							{
								IsInitialized = true,
								Origin = OriginKind.Local
							});
						}

						CheckBlock(clause.Body, clauseScope, currentFunc);
					}

					if (tryStmt.FinallyBody is not null)
					{
						CheckBlock(tryStmt.FinallyBody, new SymbolTable(scope), currentFunc);
					}

					binding.Complete();

					break;
				}

			case BreakStatementSyntax breakStatement:
				CheckControlExit(breakStatement.TargetLabel, breakStatement.Span, isBreak: true);

				break;

			case ContinueStatementSyntax continueStatement:
				CheckControlExit(continueStatement.Label, continueStatement.Span, isBreak: false);

				break;

			case DeferStatementSyntax defer:
				CheckDeferStatement(defer, scope, currentFunc);

				break;
		}
	}

	/// <summary>
	/// Validates a source defer without expanding it into synthetic syntax.
	/// The body is checked in its own scope and the target label must be an
	/// enclosing block or loop label.
	/// </summary>
	private void CheckDeferStatement(DeferStatementSyntax defer, SymbolTable scope, FunctionDeclarationSyntax currentFunc)
	{
		if (_deferBodyDepth > 0)
		{
			var file = context.FileContexts[context.CurrentUnit!];
			var message = "`defer` cannot be nested inside another `defer`.";
			context.Diagnostics.Report(file, defer.Span, message, DiagnosticIds.NestedDefer);
		}

		ValidateDeferBodyControlFlow(defer.Body);

		if (defer.TargetLabel is { } label)
		{
			if (!_validation.BlockLabels.Contains(label) && !_validation.LoopLabels.Contains(label))
			{
				var file = context.FileContexts[context.CurrentUnit!];
				var message = $"`defer {label} {{ ... }}` refers to a label `{label}` not in scope.";
				context.Diagnostics.Report(
					file,
					defer.Span,
					message,
					DiagnosticIds.LabelNotFoundInScope);
			}
		}

		_deferBodyDepth++;

		try
		{
			CheckStatement(defer.Body, new SymbolTable(scope), currentFunc);
		}
		finally
		{
			_deferBodyDepth--;
		}
	}

	/// <summary>
	/// Reports transfers that would escape a defer action. Nested defer
	/// statements are validated by their own statement visit.
	/// </summary>
	private void ValidateDeferBodyControlFlow(SyntaxNode body)
	{
		var file = context.FileContexts[context.CurrentUnit!];
		var message = "Control flow cannot leave a `defer` body.";

		switch (body)
		{
			case ReturnStatementSyntax returnStatement:
				context.Diagnostics.Report(file, returnStatement.Span, message, DiagnosticIds.DeferControlFlowLeak);

				break;

			case BreakStatementSyntax breakStatement:
				context.Diagnostics.Report(file, breakStatement.Span, message, DiagnosticIds.DeferControlFlowLeak);

				break;

			case ContinueStatementSyntax continueStatement:
				context.Diagnostics.Report(file, continueStatement.Span, message, DiagnosticIds.DeferControlFlowLeak);

				break;

			case DeferStatementSyntax:
				break;

			case BlockStatementSyntax block:
				foreach (var child in block.Statements)
				{
					ValidateDeferBodyControlFlow(child);
				}

				break;

			case IfStatementSyntax branch:
				ValidateDeferBodyControlFlow(branch.ThenStatement);

				if (branch.ElseClause is { } alternative)
				{
					ValidateDeferBodyControlFlow(alternative.Body);
				}

				break;

			case WhileStatementSyntax loop:
				ValidateDeferBodyControlFlow(loop.Body);

				break;

			case ForStatementSyntax forStatement:
				ValidateDeferBodyControlFlow(forStatement.Body);

				break;

			case ForEachStatementSyntax forEachStatement:
				ValidateDeferBodyControlFlow(forEachStatement.Body);

				break;

			case UnsafeBlockStatementSyntax unsafeBlock:
				ValidateDeferBodyControlFlow(unsafeBlock.Body);

				break;

			case SwitchStatementSyntax switchStatement:
				foreach (var arm in switchStatement.Cases)
				{
					foreach (var child in arm.Body)
					{
						ValidateDeferBodyControlFlow(child);
					}
				}

				break;

			case LabeledBlockStatementSyntax labeledBlock:
				ValidateDeferBodyControlFlow(labeledBlock.Body);

				break;
		}
	}

	/// <summary>
	/// Enters a loop validation frame and registers its optional label.
	/// </summary>
	private void EnterLoop(string? label, TextSpan span)
	{
		if (label is not null)
		{
			var currentScope = _validation.LabelScopes.Count > 0 ? _validation.LabelScopes.Peek() : null;
			if (currentScope is not null && !currentScope.Add(label))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Label '{label}' redeclared in the same enclosing scope.";
				context.Diagnostics.Report(
					currentFileContext,
					span,
					message,
					DiagnosticIds.DuplicateLabel);
			}
		}

		_validation.LoopLabels.Push(label);
	}

	/// <summary>
	/// Leaves the innermost loop validation frame.
	/// </summary>
	private void ExitLoop()
	{
		if (_validation.LoopLabels.Count > 0)
		{
			_validation.LoopLabels.Pop();
		}
	}

	/// <summary>
	/// Reports a statement-level diagnostic against the current compilation unit.
	/// </summary>
	private void ReportDiagnostics(TextSpan span, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, span, message, diagnosticId);
	}

	/// <summary>
	/// Validates foreach routing, iterator contracts, item binding shape, and item mutability.
	/// </summary>
	private void CheckForEachStatement(ForEachStatementSyntax forEach, SymbolTable scope, FunctionDeclarationSyntax currentFunc)
	{
		context.FactsWriter.ForeachPlans.Remove(forEach);
		var errorsBefore = CountErrors();
		CheckExpression(forEach.Collection, scope);
		var collectionType = GetExpressionType(forEach.Collection, scope);
		if (collectionType is null)
			return;

		var underlyingType = collectionType;
		if (underlyingType is PointerTypeSymbol pointer)
		{
			underlyingType = pointer.ReferencedType;
		}

		TypeSymbol? itemType;
		var currentReturnsRef = false;
		HirEnumeratorSelection? enumerator = null;

		if (underlyingType is ArrayTypeSymbol arrayType)
		{
			itemType = arrayType.ElementType;
			forEach.ItemTypeName = itemType.Name;
			forEach.ArraySize = arrayType.Size;
		}
		else if (underlyingType is SliceTypeSymbol sliceType)
		{
			itemType = sliceType.ElementType;
			forEach.ItemTypeName = itemType.Name;
		}
		else
		{
			var typeName = underlyingType.Name;
			var getEnumeratorFunction = ResolveForEachGetEnumerator(typeName, underlyingType, scope, forEach.Collection.Span);
			if (getEnumeratorFunction is null)
				return;

			var enumeratorType = getEnumeratorFunction.ReturnType;
			var enumeratorName = enumeratorType.Name;

			var moveNextName = $"{enumeratorName}.MoveNext";
			var moveNextFunction = Overloads.Resolve(
				moveNextName,
				[new PointerTypeSymbol(enumeratorType, isMutable: true)],
				scope,
				call: null,
				out _,
				out _,
				allowTypeReceiverInstanceFallback: true);

			var currentName = $"{enumeratorName}.Current";
			var currentGetterFunction = Overloads.Resolve(
				currentName,
				[new PointerTypeSymbol(enumeratorType, isMutable: true)],
				scope,
				call: null,
				out _,
				out _,
				allowTypeReceiverInstanceFallback: true);

			if (moveNextFunction is null)
			{
				var message = $"Iterator type '{enumeratorName}' returned by '{typeName}.GetEnumerator()' is invalid: missing a 'bool MoveNext()' method signature.";
				ReportDiagnostics(forEach.Collection.Span, message, DiagnosticIds.ForeachMissingMoveNext);

				return;
			}

			if (!moveNextFunction.ReturnType.Equals(TypeSymbol.Bool))
			{
				var message = $"Iterator type '{enumeratorName}' returned by '{typeName}.GetEnumerator()' is invalid: 'MoveNext()' must return a logical 'bool' type scalar.";
				ReportDiagnostics(forEach.Collection.Span, message, DiagnosticIds.ForeachMoveNextNotBool);

				return;
			}

			if (currentGetterFunction is null)
			{
				var message = $"Iterator type '{enumeratorName}' returned by '{typeName}.GetEnumerator()' is invalid: missing a 'Current' property or method getter.";
				ReportDiagnostics(forEach.Collection.Span, message, DiagnosticIds.ForeachMissingCurrent);

				return;
			}

			itemType = currentGetterFunction.ReturnType;
			forEach.ItemTypeName = itemType is PointerTypeSymbol currentPointer
				? currentPointer.ReferencedType.Name
				: itemType.Name;
			forEach.CurrentReturnsReference = itemType is PointerTypeSymbol;
			currentReturnsRef = itemType is PointerTypeSymbol;
			forEach.GetEnumeratorFunctionName = getEnumeratorFunction.Name;
			forEach.MoveNextFunctionName = moveNextFunction.Name;
			forEach.CurrentFunctionName = currentGetterFunction.Name;
			forEach.EnumeratorTypeName = enumeratorName;
			enumerator = new HirEnumeratorSelection(
				IterationSignature(getEnumeratorFunction),
				IterationSignature(moveNextFunction),
				IterationSignature(currentGetterFunction));
		}

		if (itemType is null)
			return;

		if (IsRefVarOverIterator(forEach, underlyingType))
		{
			var resolvedCurrentType = itemType is PointerTypeSymbol resolvedPointer
				? resolvedPointer.ReferencedType.Name
				: itemType.Name;

			if (itemType is PointerTypeSymbol { IsMutable: false })
			{
				var message = $"Cannot bind mutable reference 'refvar {resolvedCurrentType}': the iterator's 'Current' property returns a read-only 'ref T'.";
				ReportDiagnostics(forEach.Collection.Span, message, DiagnosticIds.ForeachRefVarReadOnlyRef);
			}
			else if (itemType is not PointerTypeSymbol)
			{
				var message = $"Cannot bind mutable reference 'refvar {resolvedCurrentType}': the iterator's 'Current' property returns by value, yielding no reference address.";
				ReportDiagnostics(forEach.Collection.Span, message, DiagnosticIds.ForeachRefVarByValue);
			}
			else
			{
				currentReturnsRef = true;
			}
		}

		if (forEach.ExplicitItemType is not null)
		{
			var declaredType = context.ResolveType(forEach.ExplicitItemType);
			if (declaredType is not null)
			{
				var actualItemType = UnwrapPointer(itemType);
				if (!declaredType.Equals(actualItemType))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Explicit loop item type '{declaredType.Name}' does not match the iterator's underlying 'Current' yield type '{actualItemType.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						forEach.Collection.Span,
						message,
						DiagnosticIds.ForeachItemTypeMismatch);
				}
			}
		}

		bool isRefBinding;
		TypeSymbol symbolType;

		if (underlyingType is ArrayTypeSymbol || underlyingType is SliceTypeSymbol)
		{
			isRefBinding = forEach.BindingKind == ForEachVariableKind.RefVar;
			symbolType = isRefBinding ? context.GetReferenceType(itemType, true) : itemType;
			forEach.IsReferenceBinding = isRefBinding;
			forEach.ItemBindingTypeName = isRefBinding ? $"refvar {itemType.Name}" : itemType.Name;
		}
		else
		{
			var isVar = forEach.BindingKind == ForEachVariableKind.Var;
			var isRefVar = forEach.BindingKind == ForEachVariableKind.RefVar;

			if (isVar)
			{
				isRefBinding = false;
				symbolType = currentReturnsRef ? UnwrapPointer(itemType) : itemType;
				forEach.IsReferenceBinding = false;
				forEach.ItemBindingTypeName = symbolType.Name;
			}
			else if (isRefVar)
			{
				isRefBinding = true;
				symbolType = context.GetReferenceType(UnwrapPointer(itemType), true);
				forEach.IsReferenceBinding = true;
				var bindingName = symbolType is PointerTypeSymbol referencePointer
					? referencePointer.ReferencedType.Name
					: symbolType.Name;
				forEach.ItemBindingTypeName = $"refvar {bindingName}";
			}
			else if (currentReturnsRef)
			{
				isRefBinding = true;
				symbolType = context.GetReferenceType(UnwrapPointer(itemType), false);
				forEach.IsReferenceBinding = true;
				var bindingName = symbolType is PointerTypeSymbol referencePointer
					? referencePointer.ReferencedType.Name
					: symbolType.Name;
				forEach.ItemBindingTypeName = $"refvar {bindingName}";
			}
			else
			{
				isRefBinding = false;
				symbolType = itemType;
				forEach.IsReferenceBinding = false;
				forEach.ItemBindingTypeName = itemType.Name;
			}
		}

		var existing = scope.Lookup(forEach.ItemName);
		if (existing is not null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Variable '{forEach.ItemName}' is already declared in this scope";
			context.Diagnostics.Report(
				currentFileContext,
				forEach.Collection.Span,
				message,
				DiagnosticIds.VariableIsAlreadyDeclaredInThisScope);
		}

		var isMutable = forEach.BindingKind == ForEachVariableKind.Var || forEach.BindingKind == ForEachVariableKind.RefVar;
		var itemSymbol = new VariableSymbol(forEach.ItemName, symbolType, isMutable);
		scope.Declare(itemSymbol);
		var declaration = new VariableDeclarationSyntax(
			forEach.Span,
			isMutable,
			forEach.ItemBindingTypeName,
			forEach.ItemName,
			null);
		context.VariableSymbols[declaration] = itemSymbol;

		_validation.ReadOnlyForeachItems.Push(
			forEach.BindingKind == ForEachVariableKind.Var
				? []
				: new HashSet<string> { forEach.ItemName });

		try
		{
			CheckStatement(forEach.Body, scope, currentFunc);
		}
		finally
		{
			_validation.ReadOnlyForeachItems.Pop();
		}

		if (CountErrors() == errorsBefore)
		{
			var element = enumerator is not null && itemType is PointerTypeSymbol reference
				? reference.ReferencedType
				: itemType;
			var file = context.FileContexts[context.CurrentUnit!];
			var origin = HirOrigin.Generated(
				context.WrittenOrigin(file.FilePath, forEach.Span),
				HirGeneratedPurpose.ForeachLowering,
				HirGeneratedRole.LoopControl);
			context.FactsWriter.ForeachPlans[forEach] = new HirForeachPlan(
				origin,
				collectionType.Identity,
				element.Identity,
				symbolType.Identity,
				forEach.BindingKind,
				isRefBinding,
				currentReturnsRef,
				underlyingType is ArrayTypeSymbol fixedArray ? fixedArray.Size : null,
				enumerator);
		}
	}

	/// <summary>
	/// Returns whether a foreach binding is a mutable reference over a non-array, non-slice iterator.
	/// </summary>
	private static bool IsRefVarOverIterator(ForEachStatementSyntax forEach, TypeSymbol underlyingType)
	{
		if (forEach.BindingKind != ForEachVariableKind.RefVar)
			return false;

		return underlyingType is not (ArrayTypeSymbol or SliceTypeSymbol);
	}

	/// <summary>
	/// Returns the referenced type when the item type is a pointer and the item type itself otherwise.
	/// </summary>
	private static TypeSymbol UnwrapPointer(TypeSymbol type)
	{
		if (type is PointerTypeSymbol pointer)
			return pointer.ReferencedType;

		return type;
	}

	/// <summary>
	/// Captures the exact selected structural member with its full receiver
	/// signature, without synthesizing or binding a second invocation.
	/// </summary>
	private HirSignature IterationSignature(FunctionSymbol function)
	{
		var parameters = function.Parameters.Select(parameter => new HirParameter(
			parameter.Type.Identity,
			parameter.DefaultArgument,
			BindingContext.PassingMode(parameter.Type)));

		return new HirSignature(
			context.GetSelectedCallableIdentity(function),
			function.Name,
			function.ReturnType.Identity,
			[.. parameters]);
	}

	/// <summary>
	/// Resolves the visible structural <c>GetEnumerator</c> overload used by foreach validation.
	/// </summary>
	private FunctionSymbol? ResolveForEachGetEnumerator(string typeName, TypeSymbol collectionType, SymbolTable scope, TextSpan span)
	{
		var name = $"{typeName}.GetEnumerator";
		var receiverTypes = new[] { new PointerTypeSymbol(collectionType, isMutable: true) };

		var candidates = new List<FunctionSymbol>();
		Overloads.GatherCandidates(name, candidates);

		// Overload candidate discovery can surface the same physical symbol more than once
		// (exact-name, current-namespace, and active-using lookups may all hit the same
		// entry). Deduplicate by identity so a single candidate is never scored as a tie.
		candidates = candidates
			.Distinct()
			.ToList();

		if (candidates.Count == 0)
		{
			var message = $"Type '{typeName}' cannot be traversed via foreach: 'GetEnumerator()' method is missing.";
			ReportDiagnostics(span, message, DiagnosticIds.ForeachNoGetEnumerator);

			return null;
		}

		// §4.B Visibility matrix: a present-but-inaccessible structural method is a distinct failure
		// (CVL1090) reported instead of the terminal CVL1080. Internal methods are always reachable
		// inside a single module; private methods require the identical source file (unit).
		if (!context.LegacyVisibility)
		{
			var visible = candidates
				.Where(IsAccessibleGetEnumeratorCandidate)
				.ToList();
			if (visible.Count == 0)
			{
				var message = $"Type '{typeName}' cannot be traversed via foreach: 'GetEnumerator()' method is inaccessible due to its protection level.";
				ReportDiagnostics(span, message, DiagnosticIds.ForeachInaccessibleGetEnumerator);

				return null;
			}

			candidates = visible;
		}

		// Score every overload against the structural no-arg receiver shape. A tie between distinct
		// candidates is the ambiguous-routing failure (CVL1089).
		FunctionSymbol? best = null;
		var bestScore = -1;
		var tieCount = 0;

		foreach (var candidate in candidates)
		{
			var paramTypes = candidate.Parameters
				.Select(parameter => parameter.Type)
				.ToList();
			var score = Overloads.CompareSignature(paramTypes, receiverTypes, candidate.IsVariadic);
			if (score > bestScore)
			{
				bestScore = score;
				best = candidate;
				tieCount = 1;
			}
			else if (score == bestScore && score >= 0)
			{
				tieCount++;
			}
		}

		if (bestScore < 0 || best is null)
		{
			var message = $"Type '{typeName}' cannot be traversed via foreach: 'GetEnumerator()' method is missing.";
			ReportDiagnostics(span, message, DiagnosticIds.ForeachNoGetEnumerator);

			return null;
		}

		if (tieCount > 1)
		{
			var message = $"Ambiguous iteration routing: type '{typeName}' exposes multiple conflicting overloads for 'GetEnumerator()'.";
			ReportDiagnostics(span, message, DiagnosticIds.ForeachAmbiguousGetEnumerator);

			return null;
		}

		return best;
	}

	/// <summary>
	/// Returns whether a structural GetEnumerator candidate is visible from the current compilation unit.
	/// </summary>
	private bool IsAccessibleGetEnumeratorCandidate(FunctionSymbol candidate)
	{
		if (candidate.DeclaringUnit is null || candidate.DeclaringUnit == context.CurrentUnit)
			return true;

		return VisibilityChecker.IsAccessible(candidate.Visibility, context.CurrentUnit, candidate.DeclaringUnit);
	}

	/// <summary>
	/// Validates break/continue targets against the active loop, block, and switch frames.
	/// </summary>
	private void CheckControlExit(string? label, TextSpan span, bool isBreak)
	{
		if (label is null)
		{
			var inLoop = _validation.LoopLabels.Count > 0;
			var inSwitch = _validation.SwitchDepth > 0;

			// An unlabeled break is legal inside a switch case (C-style switch exit) even with
			// no enclosing loop; continue is strictly a loop construct. This version requires a
			// label for any other break target, so a bare break outside a loop/switch is CVL1066.
			if (!IsUnlabeledControlExitAllowed(isBreak, inLoop, inSwitch))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = isBreak
					? "`break` requires a label in this version."
					: "The unstructured iteration statement 'break' or 'continue' can only be executed inside an active loop or switch-case body context.";
				var diagnosticId = isBreak ? DiagnosticIds.BreakRequiresLabel : DiagnosticIds.LoopControlOutsideLoop;
				context.Diagnostics.Report(currentFileContext, span, message, diagnosticId);
			}

			return;
		}

		var foundLoop = _validation.LoopLabels.Contains(label);
		if (foundLoop)
			return;

		if (isBreak && _validation.BlockLabels.Contains(label))
			return;

		var reportContext = context.FileContexts[context.CurrentUnit!];

		if (isBreak)
		{
			var message = $"`break {label};` refers to a label `{label}` not in scope.";
			context.Diagnostics.Report(
				reportContext,
				span,
				message,
				DiagnosticIds.LabelNotFoundInScope);
		}
		else
		{
			var message = $"`continue {label};` refers to a label `{label}` that is not an enclosing loop.";
			context.Diagnostics.Report(
				reportContext,
				span,
				message,
				DiagnosticIds.LabelNotFoundInScope);
		}
	}

	/// <summary>
	/// Returns whether an unlabeled break or continue is allowed by the current loop and switch frames.
	/// </summary>
	private static bool IsUnlabeledControlExitAllowed(bool isBreak, bool inLoop, bool inSwitch)
	{
		if (inLoop)
			return true;

		return isBreak && inSwitch;
	}

	/// <summary>
	/// Identifies the direct source statement seams through which a catch
	/// expression may be bound without expanding into synthetic syntax.
	/// </summary>
	private static CatchExpressionSyntax? FindCatchSeam(SyntaxNode statement)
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

	/// <summary>
	/// Binds a catch expression directly at its source seam: validates the
	/// operand and its selected Result shape, checks the destination or
	/// handler body in its lexical scope, and publishes only the typed plan.
	/// </summary>
	private void BindCatchExpression(SyntaxNode statement, CatchExpressionSyntax catcher, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		context.PublishCatchExpression(statement, catcher, null);
		var errorsBefore = CountErrors();
		CheckExpression(catcher.Operand, scope);
		var operandType = GetExpressionType(catcher.Operand, scope);
		var resultSymbol = operandType as UnionTypeSymbol;
		var shape = resultSymbol is not null ? HirResultShape.Capture(resultSymbol) : null;
		var selection = catcher.Operand is CallExpressionSyntax call
			? context.GetCallSelection(call)
			: null;

		if (shape is null)
		{
			ReportInvalidCatchOperandShape(catcher);

			return;
		}

		if (catcher.Operand is CallExpressionSyntax)
		{
			if (selection is null || !selection.Signature.ReturnType.Equals(shape.Type))
			{
				ReportInvalidCatchOperandShape(catcher);

				return;
			}
		}

		var seam = statement switch
		{
			VariableDeclarationSyntax => HirCatchSeam.Declaration,
			ReturnStatementSyntax => HirCatchSeam.Return,
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax { Name: not "_" } } } => HirCatchSeam.Assignment,
			_ => HirCatchSeam.Discard
		};

		var destination = BindCatchSeamDestination(statement, catcher, seam, shape, scope, function);

		if (CountErrors() > errorsBefore)
		{
			return;
		}

		if (!ValidateCatchSeamBody(statement, catcher, seam, resultSymbol!, destination, scope, function))
		{
			return;
		}

		if (CountErrors() > errorsBefore)
		{
			return;
		}

		var file = context.FileContexts[context.CurrentUnit!];
		var plan = new HirCatchExpressionPlan(
			context.WrittenOrigin(file.FilePath, catcher.Span),
			shape,
			selection,
			seam,
			catcher.Lambda is not null);
		context.PublishCatchExpression(statement, catcher, plan);
	}

	/// <summary>
	/// Reports the shared diagnostic for a catch operand that does not produce a usable Result shape.
	/// </summary>
	private void ReportInvalidCatchOperandShape(CatchExpressionSyntax catcher)
	{
		var message = "The `catch` operator requires a valid left-hand expression yielding a Result shape.";
		ReportDiagnostics(catcher.Span, message, DiagnosticIds.CatchRequiresResult);
	}

	/// <summary>
	/// Validates and publishes the destination binding for a catch seam.
	/// A declaration introduces the original local symbol in the surrounding
	/// scope; assignment and return expose their expected target type.
	/// </summary>
	private TypeSymbol? BindCatchSeamDestination(SyntaxNode statement, CatchExpressionSyntax catcher, HirCatchSeam seam,
		HirResultShape shape, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		if (seam == HirCatchSeam.Discard)
			return null;

		if (seam == HirCatchSeam.Declaration)
		{
			var variable = (VariableDeclarationSyntax)statement;
			if (variable.Type is null)
			{
				var message = "The `catch` operator requires a valid left-hand expression or a `try` block yielding a `Result` shape.";
				ReportDiagnostics(statement.Span, message, DiagnosticIds.CatchRequiresResult);

				return null;
			}

			var declared = context.ResolveType(variable.Type);
			if (declared is null)
			{
				var message = $"Cannot resolve type '{variable.Type}'.";
				ReportDiagnostics(variable.Span, message, DiagnosticIds.CannotResolveType);

				return null;
			}

			if (scope.Lookup(variable.Name) is not null)
			{
				var message = $"Variable '{variable.Name}' is already declared in this scope";
				ReportDiagnostics(
					variable.Span,
					message,
					DiagnosticIds.VariableIsAlreadyDeclaredInThisScope);

				return declared;
			}

			if (!declared.Identity.Equals(shape.Ok.Payload))
			{
				var message = $"Cannot initialize variable of type '{declared.Name}' with value of type '{OkPayloadName(shape)}'";
				ReportDiagnostics(
					variable.Span,
					message,
					DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
			}

			scope.Declare(PublishLocal(context, variable, declared, scope));

			return declared;
		}

		if (seam == HirCatchSeam.Assignment)
		{
			var assignment = ((ExpressionStatementSyntax)statement).Expression as BinaryExpressionSyntax;
			var target = assignment?.Left as IdentifierExpressionSyntax;
			if (target is null)
				return null;

			CheckExpression(target, scope);
			var destination = GetExpressionType(target, scope);
			if (destination is not null && !destination.Identity.Equals(shape.Ok.Payload))
			{
				var message = $"Cannot assign Result payload of type '{OkPayloadName(shape)}' to '{destination.Name}'.";
				ReportDiagnostics(
					target.Span,
					message,
					DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
			}

			return destination;
		}

		return _validation.LambdaReturnType ?? context.ResolveType(function.ReturnType);
	}

	/// <summary>
	/// Validates literal fallbacks and arrow handlers directly in source
	/// form. Prefix statements are checked in a child scope, while the
	/// terminal return expression is validated against the seam's destination
	/// type except for a discarded handler where it has no value boundary.
	/// </summary>
	private bool ValidateCatchSeamBody(SyntaxNode statement, CatchExpressionSyntax catcher, HirCatchSeam seam,
		UnionTypeSymbol result, TypeSymbol? destination, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		var errorField = result.FindField("Err") ?? throw new InvalidOperationException("A Result shape requires an Err field.");

		if (catcher.Lambda is null)
		{
			if (catcher.Fallback is null)
				return seam == HirCatchSeam.Discard;

			if (seam == HirCatchSeam.Discard)
			{
				CheckExpression(catcher.Fallback, scope);
				validateMustUseDiscard(catcher.Fallback, scope);

				return true;
			}

			CheckExpression(catcher.Fallback, scope, destination);
			var fallback = GetExpressionType(catcher.Fallback, scope, destination);
			if (fallback is null || destination is null)
				return fallback is not null || destination is null;

			if (!IsCompatibleValue(destination, fallback))
			{
				if (seam == HirCatchSeam.Return)
				{
					var message = $"Function '{function.Name}' expects return type '{destination.Name}' but found '{fallback.Name}'";
					ReportDiagnostics(
						catcher.Fallback.Span,
						message,
						DiagnosticIds.FunctionExpectsReturnTypeButFound);
				}
				else if (seam == HirCatchSeam.Declaration)
				{
					var message = $"Cannot initialize variable of type '{destination.Name}' with value of type '{fallback.Name}'";
					ReportDiagnostics(
						statement.Span,
						message,
						DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
				}
				else
				{
					var message = $"Cannot assign Result payload of type '{fallback.Name}' to '{destination.Name}'.";
					ReportDiagnostics(
						catcher.Fallback.Span,
						message,
						DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
				}
			}

			return true;
		}

		var lambda = catcher.Lambda;
		if (HasInvalidCatchLambdaBody(lambda))
		{
			var message = "Lambda catch body must end with a `return` statement.";
			ReportDiagnostics(lambda.Body.Span, message, DiagnosticIds.CatchLambdaMissingReturn);

			return false;
		}

		var handlerScope = new SymbolTable(scope);
		handlerScope.Declare(new VariableSymbol(lambda.ErrorName, errorField.Type, isMutable: false)
		{
			IsInitialized = true,
			Origin = OriginKind.Local
		});

		for (var index = 0; index < lambda.Body.Statements.Count - 1; index++)
		{
			CheckStatement(lambda.Body.Statements[index], handlerScope, function);
		}

		if (seam == HirCatchSeam.Discard)
			return true;

		var tail = (ReturnStatementSyntax)lambda.Body.Statements[^1];
		if (tail.Expression is not { } tailExpression)
			return false;

		CheckExpression(tailExpression, handlerScope, destination);
		var tailType = GetExpressionType(tailExpression, handlerScope, destination);
		if (tailType is not null && destination is not null)
		{
			if (!IsCompatibleValue(destination, tailType))
			{
				if (seam == HirCatchSeam.Return)
				{
					var message = $"Function '{function.Name}' expects return type '{destination.Name}' but found '{tailType.Name}'";
					ReportDiagnostics(
						tailExpression.Span,
						message,
						DiagnosticIds.FunctionExpectsReturnTypeButFound);
				}
				else
				{
					var message = $"Cannot initialize variable of type '{destination.Name}' with value of type '{tailType.Name}'";
					ReportDiagnostics(
						statement.Span,
						message,
						DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Returns whether a catch lambda body is empty or does not end with a value-returning return.
	/// </summary>
	private static bool HasInvalidCatchLambdaBody(CatchLambdaExpressionSyntax lambda)
	{
		if (lambda.Body.Statements.Count == 0)
			return true;

		return lambda.Body.Statements[^1] is not ReturnStatementSyntax { Expression: not null };
	}

	/// <summary>
	/// Returns whether a value type can be assigned to a destination by identity or implicit Option lifting.
	/// </summary>
	private static bool IsCompatibleValue(TypeSymbol destination, TypeSymbol value)
	{
		if (value.Identity.Equals(destination.Identity))
			return true;

		return IsImplicitOptionValue(destination, value);
	}

	/// <summary>
	/// Supplies the declared payload name for a diagnostic when the bound
	/// Result shape does not carry a source type symbol directly.
	/// </summary>
	private static string OkPayloadName(HirResultShape shape)
	{
		return shape.Ok.Payload.ToString() ?? string.Empty;
	}

	/// <summary>
	/// Binds the generated exit slots from the registration's actual types.
	/// Earlier exit copies may precede the registering declaration in the
	/// tree; their bodies are checked once that site's binding is available.
	/// No source name lookup or type inference is deferred to LLVM.
	/// </summary>
	private void CheckStackedDefer(BlockStatementSyntax block, DeferSite site, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		var key = (function, site);
		if (!_stackedDeferBindings.TryGetValue(key, out var binding))
		{
			binding = new StackedDeferBinding();
			_stackedDeferBindings.Add(key, binding);
		}

		if (binding.Failed)
			return;

		if (!block.IsDeferRegistration)
		{
			if (binding.Types is null)
			{
				binding.Pending.Add(block);
			}
			else
			{
				CheckStackedDeferExit(block, site, binding, function);
			}

			return;
		}

		var types = new List<TypeSymbol>();

		foreach (var name in site.Captures)
		{
			if (scope.Lookup(name) is not VariableSymbol symbol)
			{
				// The ordinary capture declaration already diagnosed the missing binding.
				binding.Failed = true;

				return;
			}

			if (IsUnsupportedDynamicDeferCapture(symbol.Type))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Dynamic defer capture transport for '{symbol.Type.Name}' is not implemented.";
				context.Diagnostics.Report(
					currentFileContext,
					block.Span,
					message,
					DiagnosticIds.DynamicDeferCaptureUnsupported);
				binding.Failed = true;

				return;
			}

			types.Add(symbol.Type);
		}

		binding.Types = types.ToArray();
		binding.RegistrationScope = scope;
		binding.UnsafeDepth = _validation.UnsafeDepth;

		foreach (var pending in binding.Pending)
		{
			CheckStackedDeferExit(pending, site, binding, function);
		}

		binding.Pending.Clear();
	}

	/// <summary>
	/// Returns whether a dynamic defer capture type lacks a supported scalar or owner transport.
	/// </summary>
	private bool IsUnsupportedDynamicDeferCapture(TypeSymbol type)
	{
		if (ScalarPrimitiveFacts.IsScalar(type.Identity))
			return false;

		return !SupportsStackedOwnerCapture(type);
	}

	/// <summary>
	/// Selects the currently supported owner transport in the syntax
	/// adapter. The frozen HIR verifies the corresponding storage shapes.
	/// Nested projection state is not reconstructed from payload bytes.
	/// </summary>
	private bool SupportsStackedOwnerCapture(TypeSymbol type)
	{
		if (IsWholeStackedResource(type) || OwnershipStructStatePlan.GetFieldStateCount(type, context) > 0)
			return true;

		if (type is ArrayTypeSymbol { Size: > 0 } array)
			return IsWholeStackedResource(array.ElementType);

		if (type is not UnionTypeSymbol { IsUnsafe: false, IsNpoEligible: false } union)
			return false;

		if (!union.Fields.All(IsStackedOwnerVariant))
			return false;

		return union.Fields.Any(field => !field.IsVoidVariant && IsWholeStackedResource(field.Type));
	}

	/// <summary>
	/// Returns whether a union variant can be transported as a stacked defer capture owner.
	/// </summary>
	private bool IsStackedOwnerVariant(UnionFieldSymbol field)
	{
		if (field.IsVoidVariant)
			return true;

		if (ScalarPrimitiveFacts.IsScalar(field.Type.Identity))
			return true;

		if (field.Type is EnumTypeSymbol)
			return true;

		return IsWholeStackedResource(field.Type);
	}

	/// <summary>
	/// Returns whether a type is a user-destructor resource whose fields are all scalar values.
	/// </summary>
	private bool IsWholeStackedResource(TypeSymbol candidate)
	{
		if (candidate is not StructTypeSymbol structure)
			return false;

		if (!OwnershipTypeFacts.HasUserDestructor(structure, context))
			return false;

		return structure.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type.Identity));
	}

	/// <summary>
	/// Binds and validates one generated stacked-defer exit block at its registration site.
	/// </summary>
	private void CheckStackedDeferExit(BlockStatementSyntax block, DeferSite site, StackedDeferBinding binding, FunctionDeclarationSyntax function)
	{
		if (!binding.Bound.Add(block))
			return;

		var scope = new SymbolTable(binding.RegistrationScope);

		for (var index = 0; index < site.Captures.Count; index++)
		{
			var slot = GetValidDeferInvocationSlot(block.Statements[index], site.Captures[index]);
			if (slot is null)
				throw new InvalidOperationException("Invalid defer invocation slot.");

			var symbol = new VariableSymbol(slot.Name, binding.Types![index], isMutable: false) { IsInitialized = true };
			context.VariableSymbols[slot] = symbol;
			scope.Declare(symbol);
		}

		var previousUnsafeDepth = _validation.UnsafeDepth;
		_validation.UnsafeDepth = binding.UnsafeDepth;

		try
		{
			CheckBlock(block, scope, function, null, site.Captures.Count);
		}
		finally
		{
			_validation.UnsafeDepth = previousUnsafeDepth;
		}
	}

	/// <summary>
	/// Returns the generated defer invocation local when its shape matches the expected capture name.
	/// </summary>
	private static VariableDeclarationSyntax? GetValidDeferInvocationSlot(SyntaxNode statement, string captureName)
	{
		if (statement is not VariableDeclarationSyntax slot)
			return null;

		if (slot.Name != captureName)
			return null;

		if (slot.Initializer is not null)
			return null;

		return slot;
	}

	/// <summary>
	/// Validates a local declaration and records its semantic variable symbol.
	/// </summary>
	private void CheckVariableDeclaration(VariableDeclarationSyntax declaration, SymbolTable scope, FunctionDeclarationSyntax currentFunc, ResultTryBinder? tryBinding = null)
	{
		context.FactsWriter.ValueConversions.Remove(declaration);
		var existing = scope.Lookup(declaration.Name);
		if (existing is not null)
		{
			var message = $"Variable '{declaration.Name}' is already declared in this scope";
			ReportDiagnostics(declaration.Span, message, DiagnosticIds.VariableIsAlreadyDeclaredInThisScope);
		}

		TypeSymbol? resolvedType = null;

		// The declared type is resolved up front so it can act as the target type for the
		// initializer. Context-typed forms — `Option.None` and friends — have no type of their own,
		// so the declaration is the only thing that can supply one. This mirrors the return
		// statement, which resolves its expected type before checking the expression too.
		var isReferenceDeclaration = declaration.Type is "ref" or "refvar";
		var declaredType = isReferenceDeclaration || declaration.Type is null
			? null
			: context.ResolveType(declaration.Type);

		// 'void' is a return type only. A local variable cannot store it.
		// A pointer to void remains a valid, distinct type.
		if (declaration.Type == "void")
		{
			var message = "A variable cannot have type 'void'.";
			ReportDiagnostics(declaration.Span, message, DiagnosticIds.VoidVariableType);

			return;
		}

		// A missing explicit type is never inferred as 'int'. Do not invent a
		// local symbol for a type name which could not be resolved.
		if (declaration.Type is { } explicitType && !isReferenceDeclaration && declaredType is null)
		{
			var file = context.FileContexts[context.CurrentUnit!];
			var start = Math.Clamp(declaration.Span.Start, 0, file.Source.Length);
			var end = Math.Clamp(declaration.Span.End, start, file.Source.Length);
			var typeStart = file.Source.IndexOf(explicitType, start, end - start, StringComparison.Ordinal);
			var typeSpan = typeStart >= 0
				? new TextSpan(typeStart, explicitType.Length)
				: declaration.Span;
			var message = $"Cannot resolve type '{explicitType}'.";
			ReportDiagnostics(typeSpan, message, DiagnosticIds.CannotResolveType);

			return;
		}

		// Delegate-typed declarations: a lambda or function/method-group initializer is
		// target-typed against the declared delegate (§4.2 / §22). Without an expected
		// delegate type a lambda has no standalone type and is rejected.
		var declaredDelegateType = declaredType as DelegateTypeSymbol;

		var isTryCall = tryBinding is not null && declaration.Initializer is CallExpressionSyntax;
		TypeSymbol? projectedInitializerType = null;

		if (isTryCall)
		{
			var call = (CallExpressionSyntax)declaration.Initializer!;
			CheckExpression(call, scope);
			projectedInitializerType = tryBinding!.Project(call, GetExpressionType(call, scope), declaredType, discard: false, out _);

			if (projectedInitializerType is null)
				return;

			resolvedType = projectedInitializerType;
		}
		else if (declaredDelegateType is not null)
		{
			if (declaration.Initializer is null)
			{
				// Safe delegates are non-null values. Native delegates are scalar-like nullable
				// function pointers and follow the ordinary local definite-assignment rules.
				if (!declaredDelegateType.IsNative)
				{
					var message = $"Delegate '{declaredDelegateType.Name}' requires an initializer.";
					ReportDiagnostics(
						declaration.Span,
						message,
						DiagnosticIds.DelegateNotDefaultInitializable);
				}
			}
			else
			{
				CheckDelegateValue(declaration.Initializer, declaredDelegateType, scope);
			}

			resolvedType = declaredDelegateType;
		}
		else if (declaration.Initializer is not null)
		{
			if (declaration.Initializer is LambdaExpressionSyntax bareLambda)
			{
				// A lambda in a non-delegate context has no expected delegate type (spec §4.2).
				var message = "Lambda requires an expected delegate type. Declare the variable with an explicit delegate type.";
				ReportDiagnostics(
					bareLambda.Span,
					message,
					DiagnosticIds.LambdaRequiresExpectedDelegateType);
			}
			else
			{
				CheckExpression(declaration.Initializer, scope, declaredType);
				resolvedType = GetExpressionType(declaration.Initializer, scope, declaredType);
			}
		}

		if (declaration.Type == "refvar" || declaration.Type == "ref")
		{
			if (resolvedType is null)
			{
				var message = "Reference type inference requires an initializer";
				ReportDiagnostics(
					declaration.Span,
					message,
					DiagnosticIds.ReferenceTypeInferenceRequiresAnInitializer);

				return;
			}

			var isMutable = declaration.Type == "refvar";
			resolvedType = resolvedType is PointerTypeSymbol pointer
				? context.GetReferenceType(pointer.ReferencedType, isMutable)
				: context.GetReferenceType(resolvedType, isMutable);
		}
		else if (declaration.Type is not null)
		{
			resolvedType = declaredType;

			// Array types with computed sizes (e.g. int[Color.Max + 1]) must fully resolve;
			// a failure means the size expression referenced an unknown/invalid constant.
			if (resolvedType is null && declaration.Type.Contains('[') && !declaration.Type.Contains("[]"))
			{
				var message = $"Cannot resolve type '{declaration.Type}'.";
				ReportDiagnostics(declaration.Span, message, DiagnosticIds.CannotResolveType);
			}

			TypeSymbol? initializerType;

			if (isTryCall)
			{
				initializerType = projectedInitializerType;
			}
			else if (declaredDelegateType is null && declaration.Initializer is not null)
			{
				initializerType = GetExpressionType(declaration.Initializer, scope, declaredType);
			}
			else
			{
				initializerType = null;
			}

			var originalInitializerType = initializerType;

			// If the target is a value type but the initializer is a pointer, unwrap it.
			if (initializerType is PointerTypeSymbol pointer && resolvedType is not PointerTypeSymbol)
			{
				initializerType = pointer.ReferencedType;
			}

			// Publish the selected scalar reference read at the typed local
			// boundary, including when no numeric conversion is required.
			var readsReference = ReadsReferenceAtValueBoundary(
				isTryCall,
				originalInitializerType,
				resolvedType,
				initializerType);
			if (readsReference && resolvedType!.Equals(initializerType))
			{
				context.FactsWriter.ValueConversions[declaration] = new BinaryOperandConversion(
					originalInitializerType!,
					initializerType!,
					resolvedType,
					Dereference: true,
					BinaryNumericConversionKind.None);
			}

			if (resolvedType is not null && initializerType is not null && !resolvedType.Equals(initializerType))
			{
				var isValidNull = IsValidNullInitialization(initializerType, resolvedType);
				var isImplicitConversion = NumericConversionSemantics.IsImplicitConversionAllowed(
					resolvedType,
					initializerType,
					declaration.Initializer,
					context);
				var isImplicitOptionValue = IsImplicitOptionValue(resolvedType, initializerType);

				if (!isTryCall && isImplicitConversion)
				{
					if (NumericConversionSemantics.DescribeAcceptedConversion(initializerType, resolvedType) is { } conversion)
					{
						if (readsReference)
						{
							context.FactsWriter.ValueConversions[declaration] = new BinaryOperandConversion(
								originalInitializerType!,
								initializerType,
								resolvedType,
								Dereference: true,
								conversion.NumericKind);
						}
						else if (ReferenceEquals(originalInitializerType, initializerType))
						{
							context.FactsWriter.ValueConversions[declaration] = conversion;
						}
					}
				}

				if (initializerType.Equals(TypeSymbol.Null) && _validation.UnsafeDepth > 0)
				{
					// In safe/unbound code the blanket 'null is not allowed' (CVL1104)
					// from SafetyPass applies; these pointer-shape rules only matter
					// inside unsafe contexts where null is a real value.
					if (resolvedType is PointerTypeSymbol)
					{
						var message = "Cannot assign `null` to a safe reference (`ref` / `refvar`).";
						ReportDiagnostics(declaration.Span, message, DiagnosticIds.NullToSafeReference);
					}
					else if (!isValidNull)
					{
						var message = "The 'null' literal requires a pointer type (Option or raw pointer).";
						ReportDiagnostics(declaration.Span, message, DiagnosticIds.NullOutsideUnsafeContext);
					}
				}
				else if (!isImplicitConversion && !isImplicitOptionValue)
				{
					if (resolvedType.Equals(TypeSymbol.Float) && declaration.Initializer is DoubleLiteralExpressionSyntax)
					{
						var message = "Cannot implicitly convert `double` literal to `float`. Use `f` suffix.";
						ReportDiagnostics(
							declaration.Initializer.Span,
							message,
							DiagnosticIds.DoubleLiteralToFloatAssignment);
					}
					else
					{
						var message = $"Cannot initialize variable of type '{resolvedType.Name}' with value of type '{initializerType.Name}'";
						ReportDiagnostics(
							declaration.Span,
							message,
							DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
					}
				}
			}

			// CVL1902: an integer literal must fit the declared numeric integer type. Magnitudes above
			// long.MaxValue are owned by the parser (signed-minimum handling), so they are excluded here.
			if (declaration.Initializer is IntegerLiteralExpressionSyntax integerLiteral)
			{
				ValidateIntegerLiteralRange(integerLiteral, resolvedType, declaration.Span);
			}
		}

		// A failed aggregate bind has no inferred primitive type. Earlier code
		// defaulted null to int, fabricating a usable local after an error.
		if (resolvedType is null)
		{
			if (declaration.Initializer is StructInitializationExpressionSyntax aggregateInitializer)
			{
				// A real, declared aggregate with an unresolved member remains a nominal
				// type for editor symbol lookup, but it still has an invalid declaration
				// and cannot be emitted. This avoids a fake int or undefined-local cascade.
				var owner = context.ResolveType(aggregateInitializer.StructTypeName);
				if (owner is StructTypeSymbol invalidStruct && context.HasInvalidAggregateMembers(invalidStruct.Name, isUnion: false))
				{
					resolvedType = invalidStruct;
				}
				else if (owner is UnionTypeSymbol invalidUnion && context.HasInvalidAggregateMembers(invalidUnion.Name, isUnion: true))
				{
					resolvedType = invalidUnion;
				}
				else
				{
					// No successful inferred type is available, so do not invent one.
					return;
				}
			}
		}

		resolvedType ??= TypeSymbol.Int;

		// Stack Allocation Guard: block any single local array whose authoritative physical
		// size would exceed the 1 MB safety threshold (spec §5.C.2).
		if (IsStackAllocationTooLarge(resolvedType))
		{
			var message = "Array size exceeds stack allocation safety threshold";
			ReportDiagnostics(declaration.Span, message, DiagnosticIds.ArraySizeExceedsStackAllocationSafetyThreshold);
		}

		scope.Declare(PublishLocal(context, declaration, resolvedType, scope));
	}

	/// <summary>
	/// Returns whether an initializer reads a scalar reference through a pointer at a value boundary.
	/// </summary>
	private static bool ReadsReferenceAtValueBoundary(
		bool isTryCall,
		TypeSymbol? originalInitializerType,
		TypeSymbol? resolvedType,
		TypeSymbol? initializerType)
	{
		if (isTryCall)
			return false;

		if (originalInitializerType is not PointerTypeSymbol)
			return false;

		if (resolvedType is null || resolvedType is PointerTypeSymbol)
			return false;

		if (initializerType is null)
			return false;

		if (!ScalarPrimitiveFacts.IsScalar(initializerType.Identity))
			return false;

		return ScalarPrimitiveFacts.IsScalar(resolvedType.Identity);
	}

	/// <summary>
	/// Returns whether a null initializer is accepted for a raw pointer or Option target.
	/// </summary>
	private static bool IsValidNullInitialization(TypeSymbol initializerType, TypeSymbol resolvedType)
	{
		if (!initializerType.Equals(TypeSymbol.Null))
			return false;

		if (resolvedType is RawPointerTypeSymbol)
			return true;

		if (resolvedType is not UnionTypeSymbol union)
			return false;

		return union.IsOption;
	}

	/// <summary>
	/// Reports when an integer literal exceeds the range of its resolved numeric integer type.
	/// </summary>
	private void ValidateIntegerLiteralRange(
		IntegerLiteralExpressionSyntax literal,
		TypeSymbol? resolvedType,
		TextSpan declarationSpan)
	{
		if (literal.Value > long.MaxValue)
			return;

		if (resolvedType is null || !TypeSymbol.IsNumericIntegerType(resolvedType))
			return;

		var width = context.Target.GetIntegerBitWidth(resolvedType);
		ulong maxValue;

		if (TypeSymbol.IsSignedIntegerType(resolvedType))
		{
			maxValue = (1UL << (width - 1)) - 1;
		}
		else if (width == 64)
		{
			maxValue = ulong.MaxValue;
		}
		else
		{
			maxValue = (1UL << width) - 1;
		}

		if (literal.Value > maxValue)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var literalText = currentFileContext.Source.Substring(literal.Span.Start, literal.Span.Length);
			var message = $"Integer literal `{literalText}` is too large for type `{resolvedType.Name}`.";
			context.Diagnostics.Report(
				currentFileContext,
				declarationSpan,
				message,
				DiagnosticIds.IntegerLiteralTooLarge);
		}
	}

	/// <summary>
	/// Returns whether a resolved local array exceeds the stack allocation safety threshold.
	/// </summary>
	private bool IsStackAllocationTooLarge(TypeSymbol type)
	{
		if (type is not ArrayTypeSymbol stackArray)
			return false;

		if (!context.LayoutService.TryGetLayout(stackArray, out var stackLayout))
			return false;

		return stackLayout.Size > MaxStackAllocationBytes;
	}

	/// <summary>
	/// Publishes the current local symbol for an already validated declaration.
	/// Cached binding results use the same publication path as ordinary binding.
	/// A direct immutable value copy retains its source binding's selected evidence.
	/// Mutable slots and reference rebinding require separate flow-sensitive tracking.
	/// </summary>
	internal static VariableSymbol PublishLocal(BindingContext context, VariableDeclarationSyntax declaration, TypeSymbol type, SymbolTable? scope = null)
	{
		var evidenceSource = ResolveEvidenceSource(declaration, type, scope);

		var symbol = new VariableSymbol(declaration.Name, type, declaration.IsMutable)
		{
			ProtocolWitnesses = evidenceSource?.ProtocolWitnesses ?? [],
			ProtocolProofs = evidenceSource?.ProtocolProofs ?? [],
			IsInitialized = declaration.Initializer is not null,
			IsExplicitVal = declaration.IsExplicitVal,
			IsHeapAllocated = declaration.Initializer is HeapAllocationExpressionSyntax or HeapArrayAllocationExpressionSyntax
		};

		context.VariableSymbols[declaration] = symbol;

		return symbol;
	}

	/// <summary>
	/// Returns the source symbol whose protocol evidence a direct immutable value copy retains.
	/// </summary>
	private static VariableSymbol? ResolveEvidenceSource(
		VariableDeclarationSyntax declaration,
		TypeSymbol type,
		SymbolTable? scope)
	{
		if (!declaration.IsExplicitVal)
			return null;

		if (declaration.IsMutable)
			return null;

		if (type is PointerTypeSymbol)
			return null;

		if (declaration.Initializer is not IdentifierExpressionSyntax identifier)
			return null;

		if (scope?.Lookup(identifier.Name) is not VariableSymbol source)
			return null;

		if (!source.Type.Identity.Equals(type.Identity))
			return null;

		return source;
	}

	/// <summary>
	/// True when a plain value matches the payload of an Option target and can
	/// be lifted into its Some variant without any user-visible conversion.
	/// </summary>
	private static bool IsImplicitOptionValue(TypeSymbol? target, TypeSymbol? value)
	{
		if (target is not UnionTypeSymbol { IsOption: true } option)
			return false;

		if (option.PayloadVariant is not { } payload)
			return false;

		if (value is null)
			return false;

		var payloadType = payload.Type is PointerTypeSymbol pointer ? pointer.ReferencedType : payload.Type;

		return payloadType.Identity.Equals(value.Identity);
	}

	/// <summary>
	/// Validates a return expression against the current function or lambda return type.
	/// </summary>
	private void CheckReturnStatement(ReturnStatementSyntax ret, SymbolTable scope, FunctionDeclarationSyntax currentFunc)
	{
		context.FactsWriter.ValueConversions.Remove(ret);

		if (ret.Expression is null)
			return;

		var expectedType = _validation.LambdaReturnType ?? context.ResolveType(currentFunc.ReturnType);

		// A lambda (or function group) returned from a delegate-typed function is
		// target-typed against the expected delegate; skip the generic expression check.
		if (expectedType is DelegateTypeSymbol expectedDelegate)
		{
			var isTargetTypedDelegateValue = IsTargetTypedDelegateValue(ret.Expression, scope);
			if (isTargetTypedDelegateValue)
			{
				CheckDelegateValue(ret.Expression, expectedDelegate, scope);

				return;
			}
		}

		CheckExpression(ret.Expression, scope, expectedType);

		var actualType = GetExpressionType(ret.Expression, scope, expectedType);
		if (actualType is not null && expectedType is not null)
		{
			// An explicit reborrow of a reference binding selects the existing
			// referent at a reference return boundary, not the descriptor slot.
			// Dropping mutability is permitted; acquiring it is not.
			if (IsValidReferenceReborrow(ret.Expression, actualType, expectedType))
			{
				actualType = expectedType;
			}

			var originalActualType = actualType;

			// If the expected type is a value type but the returned expression is a pointer, unwrap it.
			if (actualType is PointerTypeSymbol pointer && expectedType is not PointerTypeSymbol)
			{
				actualType = pointer.ReferencedType;
			}

			// >16B union value-passing restriction (Memory spec §6 Rule 5).
			if (expectedType is UnionTypeSymbol returnUnion)
			{
				if (!returnUnion.IsNpoEligible && Classification.CalculateValuePassingSize(returnUnion) > MaxValuePassedUnionBytes)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var size = Classification.CalculateValuePassingSize(returnUnion);
					var message = $"Union '{returnUnion.Name}' is {size} bytes. Returning by value is forbidden for unions larger than 16 bytes; return a 'ref'/'refvar' instead.";
					context.Diagnostics.Report(
						currentFileContext,
						ret.Expression.Span,
						message,
						DiagnosticIds.UnionIsBytesReturningByValueIsForbiddenForUnionsLargerThan16);

					return;
				}
			}

			// The selected reference read is part of the return conversion
			// even when the referent needs no numeric adjustment.
			var readsReference = ReadsReferenceAtReturnBoundary(originalActualType, expectedType, actualType);
			if (readsReference && actualType.Equals(expectedType))
			{
				context.FactsWriter.ValueConversions[ret] = new BinaryOperandConversion(
					originalActualType,
					actualType,
					expectedType,
					Dereference: true,
					BinaryNumericConversionKind.None);
			}

			if (!actualType.Equals(expectedType))
			{
				var isValidNull = IsValidNullInitialization(actualType, expectedType);
				var isImplicitConversion = NumericConversionSemantics.IsImplicitConversionAllowed(
					expectedType,
					actualType,
					ret.Expression,
					context);
				var isImplicitOptionValue = IsImplicitOptionValue(expectedType, actualType);

				if (isImplicitConversion)
				{
					if (NumericConversionSemantics.DescribeAcceptedConversion(actualType, expectedType) is { } conversion)
					{
						if (readsReference)
						{
							context.FactsWriter.ValueConversions[ret] = new BinaryOperandConversion(
								originalActualType,
								actualType,
								expectedType,
								Dereference: true,
								conversion.NumericKind);
						}
						else if (ReferenceEquals(originalActualType, actualType))
						{
							context.FactsWriter.ValueConversions[ret] = conversion;
						}
					}
				}

				if (!isValidNull && !isImplicitConversion && !isImplicitOptionValue)
				{
					if (_validation.UnsafeDepth > 0 && actualType.Equals(TypeSymbol.Null))
					{
						var message = "The 'null' literal requires a pointer type (Option or raw pointer).";
						ReportDiagnostics(ret.Expression.Span, message, DiagnosticIds.TheNullLiteralRequiresAPointerTypeOptionOrRawPointer);
					}
					else
					{
						var message = $"Function '{currentFunc.Name}' expects return type '{expectedType.Name}' but found '{actualType.Name}'";
						ReportDiagnostics(ret.Expression.Span, message, DiagnosticIds.FunctionExpectsReturnTypeButFound);
					}
				}
			}
		}
	}

	/// <summary>
	/// Returns whether a return value reads a scalar reference through a pointer at a value boundary.
	/// </summary>
	private static bool ReadsReferenceAtReturnBoundary(
		TypeSymbol originalActualType,
		TypeSymbol expectedType,
		TypeSymbol actualType)
	{
		if (originalActualType is not PointerTypeSymbol)
			return false;

		if (expectedType is PointerTypeSymbol)
			return false;

		if (!ScalarPrimitiveFacts.IsScalar(actualType.Identity))
			return false;

		return ScalarPrimitiveFacts.IsScalar(expectedType.Identity);
	}

	/// <summary>
	/// Returns whether a return expression is target-typed to the expected delegate type.
	/// </summary>
	private bool IsTargetTypedDelegateValue(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is LambdaExpressionSyntax)
			return true;

		if (expression is IdentifierExpressionSyntax identifier)
		{
			if (!Calls.IsKnownVariable(identifier, scope) && Overloads.HasCandidates(identifier.Name))
				return true;
		}

		if (expression is MemberAccessExpressionSyntax memberAccess && IsMethodGroupReference(memberAccess, scope))
			return true;

		if (expression is UnaryExpressionSyntax { Operator: "&" })
			return true;

		return expression is NullLiteralExpressionSyntax;
	}

	/// <summary>
	/// Returns whether a return boundary should rebind a reference reborrow to its expected reference type.
	/// </summary>
	private static bool IsValidReferenceReborrow(
		ExpressionSyntax expression,
		TypeSymbol actualType,
		TypeSymbol expectedType)
	{
		if (expression is not BorrowExpressionSyntax borrow)
			return false;

		if (expectedType is not PointerTypeSymbol expectedReference)
			return false;

		if (actualType is not PointerTypeSymbol { ReferencedType: PointerTypeSymbol sourceReference })
			return false;

		if (!expectedReference.ReferencedType.Equals(sourceReference.ReferencedType))
			return false;

		if (expectedReference.IsMutable != borrow.IsMutable)
			return false;

		return !expectedReference.IsMutable || sourceReference.IsMutable;
	}

	/// <summary>
	/// Returns the number of error-severity diagnostics currently recorded for the compilation.
	/// </summary>
	private int CountErrors()
	{
		return context.Diagnostics.Diagnostics.Count(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
	}
}
