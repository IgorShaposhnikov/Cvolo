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
	private ValidationContext _validation => validation;
	private ClassificationAnalyzer Classification => classification;
	private OverloadResolver Overloads => overloads;
	private CallResolver Calls => calls;
	private SwitchValidator Switches => getSwitchValidator();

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

	/// <summary>Delegates expression validation to the shared expression validator.</summary>
	private void CheckExpression(ExpressionSyntax expression, SymbolTable scope, TypeSymbol? expectedType = null)
		=> validateExpression(expression, scope, expectedType);

	/// <summary>Delegates semantic expression typing to the shared expression validator.</summary>
	private TypeSymbol? GetExpressionType(ExpressionSyntax expression, SymbolTable scope, TypeSymbol? expectedType = null)
		=> getExpressionType(expression, scope, expectedType);

	// A condition that gates execution (if/while/for) must be a boolean. An assignment
	// expression, for example, is not a value a condition may consume, so it is reported
	// with a stable id rather than silently accepted.
	private void CheckConditionType(ExpressionSyntax condition, SymbolTable scope)
	{
		// An assignment is not a value a condition may consume, and it has no value type
		// to test, so it is reported before the type check.
		if (condition is BinaryExpressionSyntax { Operator: "=" })
		{
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				condition.Span,
				"Condition must be 'bool'; an assignment is not a value a condition may use.",
				DiagnosticIds.ConditionMustBeBoolFound);
			return;
		}

		var conditionType = GetExpressionType(condition, scope);
		if (conditionType is not null && conditionType.Name != "bool")
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				condition.Span,
				$"Condition must be 'bool', found '{conditionType.Name}'.",
				DiagnosticIds.ConditionMustBeBoolFound);
	}

	/// <summary>Delegates target-typed lambda validation to the shared expression validator.</summary>
	private void CheckTargetTypedLambda(LambdaExpressionSyntax lambda, DelegateTypeSymbol delegateType, SymbolTable scope)
		=> validateTargetTypedLambda(lambda, delegateType, scope);

	/// <summary>Delegates function-group conversion validation to the shared expression validator.</summary>
	private void CheckFunctionGroupConversion(ExpressionSyntax expression, DelegateTypeSymbol delegateType, SymbolTable scope)
		=> validateFunctionGroupConversion(expression, delegateType, scope);

	/// <summary>Returns whether a member access is a bound method group rather than data access.</summary>
	private bool IsMethodGroupReference(MemberAccessExpressionSyntax memberAccess, SymbolTable scope)
		=> isMethodGroupReference(memberAccess, scope);

	/// <summary>Delegates must-use discard validation to the shared expression validator.</summary>
	private void CheckMustUseDiscard(ExpressionSyntax expression, SymbolTable scope)
		=> validateMustUseDiscard(expression, scope);

	/// <summary>Delegates contextual delegate-value validation to the shared expression validator.</summary>
	private void CheckDelegateValue(ExpressionSyntax expression, DelegateTypeSymbol delegateType, SymbolTable scope)
		=> validateDelegateValue(expression, delegateType, scope);

	/// <summary>
	/// Validates a lexical statement block while maintaining its label scope.
	/// </summary>
	public void CheckBlock(BlockStatementSyntax? block, SymbolTable scope, FunctionDeclarationSyntax currentFunc)
	{
		CheckBlock(block, scope, currentFunc, null);
	}

	private void CheckBlock(BlockStatementSyntax? block, SymbolTable scope, FunctionDeclarationSyntax currentFunc, ResultTryBinder? tryBinding, int skip = 0)
	{
		if (block is null)
			return;

		// Only the root block owns a binding observation scope. Nested lexical
		// blocks contribute to it; recursively demanded specializations have
		// independent scopes and also contribute their actual reads to the caller.
		using var reads = ReferenceEquals(block, currentFunc.Body) ? context.SemanticQueries.BeginReadCapture() : null;
		if (reads is not null)
		{
			foreach (var key in _stackedDeferBindings.Keys.Where(key => ReferenceEquals(key.Function, currentFunc)).ToArray())
			{
				_stackedDeferBindings.Remove(key);
			}
		}
		var errorsBefore = reads is null ? 0 : context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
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
				var hasNewErrors = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error) > errorsBefore;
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
			case ReturnStatementSyntax ret:
				CheckReturnStatement(ret, scope, currentFunc);
				break;
			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call } when tryBinding is not null:
				{
					CheckExpression(call, scope);
					tryBinding.Project(call, GetExpressionType(call, scope), null, discard: true, out var checkedCall);
					if (!checkedCall)
						CheckMustUseDiscard(call, scope);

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
			case ExpressionStatementSyntax exprStmt:
				CheckExpression(exprStmt.Expression, scope);
				CheckMustUseDiscard(exprStmt.Expression, scope);
				break;
			case VariableDeclarationSyntax varDecl:
				CheckVariableDeclaration(varDecl, scope, currentFunc, tryBinding);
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
						context.Diagnostics.Report(currentFileContext, labeledBlock.Span,
							$"Label '{labeledBlock.Label}' redeclared in the same enclosing scope.",
							DiagnosticIds.DuplicateLabel);
					}

					_validation.BlockLabels.Push(labeledBlock.Label);
					CheckBlock(labeledBlock.Body, new SymbolTable(scope), currentFunc);
					_validation.BlockLabels.Pop();
					break;
				}
			case IfStatementSyntax ifStmt:
				CheckExpression(ifStmt.Condition, scope);
				CheckConditionType(ifStmt.Condition, scope);
				CheckStatement(ifStmt.ThenStatement, scope, currentFunc);
				if (ifStmt.ElseClause is not null)
					CheckStatement(ifStmt.ElseClause.Body, scope, currentFunc);
				break;
			case WhileStatementSyntax whileStmt:
				EnterLoop(whileStmt.Label, whileStmt.Span);
				CheckExpression(whileStmt.Condition, scope);
				CheckConditionType(whileStmt.Condition, scope);
				CheckStatement(whileStmt.Body, scope, currentFunc);
				ExitLoop();
				break;
			case ForStatementSyntax forStmt:
				{
					var forScope = new SymbolTable(scope);
					EnterLoop(forStmt.Label, forStmt.Span);
					CheckVariableDeclaration(forStmt.Initializer, forScope, currentFunc);
					CheckExpression(forStmt.Condition, forScope);
					CheckConditionType(forStmt.Condition, forScope);
					CheckExpression(forStmt.Increment, forScope);
					CheckStatement(forStmt.Body, forScope, currentFunc);
					ExitLoop();
					break;
				}
			case ForEachStatementSyntax forEach:
				{
					var forEachScope = new SymbolTable(scope);
					EnterLoop(forEach.Label, forEach.Span);
					CheckForEachStatement(forEach, forEachScope, currentFunc);
					ExitLoop();
					break;
				}
			case UnsafeBlockStatementSyntax unsafeBlock:
				_validation.UnsafeDepth++;
				CheckBlock(unsafeBlock.Body, new SymbolTable(scope), currentFunc);
				_validation.UnsafeDepth--;
				break;
			case SwitchStatementSyntax sw:
				Switches.Validate(sw, scope, currentFunc);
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
								Origin = OriginKind.Local,
							});
						}

						CheckBlock(clause.Body, clauseScope, currentFunc);
					}

					if (tryStmt.FinallyBody is not null)
						CheckBlock(tryStmt.FinallyBody, new SymbolTable(scope), currentFunc);

					binding.Complete();
					break;
				}
			case BreakStatementSyntax brk:
				CheckControlExit(brk.TargetLabel, brk.Span, isBreak: true);
				break;
			case ContinueStatementSyntax cont:
				CheckControlExit(cont.Label, cont.Span, isBreak: false);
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
			context.Diagnostics.Report(file, defer.Span, "`defer` cannot be nested inside another `defer`.", DiagnosticIds.NestedDefer);
		}

		ValidateDeferBodyControlFlow(defer.Body);
		if (defer.TargetLabel is { } label
			&& !_validation.BlockLabels.Contains(label)
			&& !_validation.LoopLabels.Contains(label))
		{
			var file = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(file, defer.Span,
				$"`defer {label} {{ ... }}` refers to a label `{label}` not in scope.",
				DiagnosticIds.LabelNotFoundInScope);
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
		switch (body)
		{
			case ReturnStatementSyntax returned:
				context.Diagnostics.Report(file, returned.Span, "Control flow cannot leave a `defer` body.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case BreakStatementSyntax broken:
				context.Diagnostics.Report(file, broken.Span, "Control flow cannot leave a `defer` body.", DiagnosticIds.DeferControlFlowLeak);
				break;
			case ContinueStatementSyntax continued:
				context.Diagnostics.Report(file, continued.Span, "Control flow cannot leave a `defer` body.", DiagnosticIds.DeferControlFlowLeak);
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
			case ForStatementSyntax forLoop:
				ValidateDeferBodyControlFlow(forLoop.Body);
				break;
			case ForEachStatementSyntax forEach:
				ValidateDeferBodyControlFlow(forEach.Body);
				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				ValidateDeferBodyControlFlow(unsafeBlock.Body);
				break;
			case SwitchStatementSyntax dispatch:
				foreach (var arm in dispatch.Cases)
				{
					foreach (var child in arm.Body)
					{
						ValidateDeferBodyControlFlow(child);
					}
				}

				break;
			case LabeledBlockStatementSyntax labeled:
				ValidateDeferBodyControlFlow(labeled.Body);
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
				context.Diagnostics.Report(currentFileContext, span,
					$"Label '{label}' redeclared in the same enclosing scope.",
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
			_validation.LoopLabels.Pop();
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
		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		CheckExpression(forEach.Collection, scope);
		var collectionType = GetExpressionType(forEach.Collection, scope);

		if (collectionType is null)
			return;

		var underlyingType = collectionType;
		if (underlyingType is PointerTypeSymbol ptr)
			underlyingType = ptr.ReferencedType;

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
			var getEnumeratorFunc = ResolveForEachGetEnumerator(typeName, underlyingType, scope, forEach.Collection.Span);

			if (getEnumeratorFunc is null)
				return;

			var enumeratorType = getEnumeratorFunc.ReturnType;
			var enumeratorName = enumeratorType.Name;

			var moveNextName = $"{enumeratorName}.MoveNext";
			var moveNextFunc = Overloads.Resolve(moveNextName, [new PointerTypeSymbol(enumeratorType, isMutable: true)], scope,
				call: null, out _, out _, allowTypeReceiverInstanceFallback: true);

			var currentName = $"{enumeratorName}.Current";
			var currentFunc2 = Overloads.Resolve(currentName, [new PointerTypeSymbol(enumeratorType, isMutable: true)], scope,
				call: null, out _, out _, allowTypeReceiverInstanceFallback: true);

			if (moveNextFunc is null)
			{
				ReportDiagnostics(forEach.Collection.Span, $"Iterator type '{enumeratorName}' returned by '{typeName}.GetEnumerator()' is invalid: missing a 'bool MoveNext()' method signature.", DiagnosticIds.ForeachMissingMoveNext);
				return;
			}

			if (!moveNextFunc.ReturnType.Equals(TypeSymbol.Bool))
			{
				ReportDiagnostics(forEach.Collection.Span, $"Iterator type '{enumeratorName}' returned by '{typeName}.GetEnumerator()' is invalid: 'MoveNext()' must return a logical 'bool' type scalar.", DiagnosticIds.ForeachMoveNextNotBool);
				return;
			}

			if (currentFunc2 is null)
			{
				ReportDiagnostics(forEach.Collection.Span, $"Iterator type '{enumeratorName}' returned by '{typeName}.GetEnumerator()' is invalid: missing a 'Current' property or method getter.", DiagnosticIds.ForeachMissingCurrent);
				return;
			}

			itemType = currentFunc2.ReturnType;
			forEach.ItemTypeName = itemType is PointerTypeSymbol currentPtr ? currentPtr.ReferencedType.Name : itemType.Name;
			forEach.CurrentReturnsReference = itemType is PointerTypeSymbol;
			currentReturnsRef = itemType is PointerTypeSymbol;
			forEach.GetEnumeratorFunctionName = getEnumeratorFunc.Name;
			forEach.MoveNextFunctionName = moveNextFunc.Name;
			forEach.CurrentFunctionName = currentFunc2.Name;
			forEach.EnumeratorTypeName = enumeratorName;
			enumerator = new HirEnumeratorSelection(IterationSignature(getEnumeratorFunc), IterationSignature(moveNextFunc), IterationSignature(currentFunc2));
		}

		if (itemType is null)
			return;

		if (forEach.BindingKind == ForEachVariableKind.RefVar && !(underlyingType is ArrayTypeSymbol || underlyingType is SliceTypeSymbol))
		{
			var resolvedCurrentType = itemType is PointerTypeSymbol p ? p.ReferencedType.Name : itemType.Name;
			if (itemType is PointerTypeSymbol { IsMutable: false })
				ReportDiagnostics(forEach.Collection.Span, $"Cannot bind mutable reference 'refvar {resolvedCurrentType}': the iterator's 'Current' property returns a read-only 'ref T'.", DiagnosticIds.ForeachRefVarReadOnlyRef);
			else if (itemType is not PointerTypeSymbol)
				ReportDiagnostics(forEach.Collection.Span, $"Cannot bind mutable reference 'refvar {resolvedCurrentType}': the iterator's 'Current' property returns by value, yielding no reference address.", DiagnosticIds.ForeachRefVarByValue);
			else
				currentReturnsRef = true;
		}

		if (forEach.ExplicitItemType is not null)
		{
			var declaredType = context.ResolveType(forEach.ExplicitItemType);
			if (declaredType is not null)
			{
				var actualItemType = itemType is PointerTypeSymbol pt ? pt.ReferencedType : itemType;
				if (!declaredType.Equals(actualItemType))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					context.Diagnostics.Report(currentFileContext, forEach.Collection.Span, $"Explicit loop item type '{declaredType.Name}' does not match the iterator's underlying 'Current' yield type '{actualItemType.Name}'.", DiagnosticIds.ForeachItemTypeMismatch);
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
				symbolType = currentReturnsRef ? (itemType is PointerTypeSymbol p ? p.ReferencedType : itemType) : itemType;
				forEach.IsReferenceBinding = false;
				forEach.ItemBindingTypeName = symbolType.Name;
			}
			else if (isRefVar)
			{
				isRefBinding = true;
				symbolType = context.GetReferenceType(itemType is PointerTypeSymbol p ? p.ReferencedType : itemType, true);
				forEach.IsReferenceBinding = true;
				var bindingName = symbolType is PointerTypeSymbol sp2 ? sp2.ReferencedType.Name : symbolType.Name;
				forEach.ItemBindingTypeName = $"refvar {bindingName}";
			}
			else if (currentReturnsRef)
			{
				isRefBinding = true;
				symbolType = context.GetReferenceType(itemType is PointerTypeSymbol p ? p.ReferencedType : itemType, false);
				forEach.IsReferenceBinding = true;
				var bindingName = symbolType is PointerTypeSymbol sp3 ? sp3.ReferencedType.Name : symbolType.Name;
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
			context.Diagnostics.Report(currentFileContext, forEach.Collection.Span, $"Variable '{forEach.ItemName}' is already declared in this scope", DiagnosticIds.VariableIsAlreadyDeclaredInThisScope);
		}

		bool isMutable = forEach.BindingKind == ForEachVariableKind.Var || forEach.BindingKind == ForEachVariableKind.RefVar;
		var itemSymbol = new VariableSymbol(forEach.ItemName, symbolType, isMutable);
		scope.Declare(itemSymbol);
		context.VariableSymbols[new VariableDeclarationSyntax(forEach.Span, isMutable, forEach.ItemBindingTypeName, forEach.ItemName, null)] = itemSymbol;

		_validation.ReadOnlyForeachItems.Push(forEach.BindingKind == ForEachVariableKind.Var ? [] : new HashSet<string> { forEach.ItemName });
		try
		{
			CheckStatement(forEach.Body, scope, currentFunc);
		}
		finally
		{
			_validation.ReadOnlyForeachItems.Pop();
		}

		if (context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) == errorsBefore)
		{
			var element = enumerator is not null && itemType is PointerTypeSymbol reference ? reference.ReferencedType : itemType;
			var file = context.FileContexts[context.CurrentUnit!];
			var origin = HirOrigin.Generated(context.WrittenOrigin(file.FilePath, forEach.Span),
				HirGeneratedPurpose.ForeachLowering, HirGeneratedRole.LoopControl);
			context.FactsWriter.ForeachPlans[forEach] = new HirForeachPlan(origin, collectionType.Identity, element.Identity,
				symbolType.Identity, forEach.BindingKind, isRefBinding, currentReturnsRef,
				underlyingType is ArrayTypeSymbol fixedArray ? fixedArray.Size : null, enumerator);
		}
	}

	/// <summary>
	/// Captures the exact selected structural member with its full receiver
	/// signature, without synthesizing or binding a second invocation.
	/// </summary>
	private HirSignature IterationSignature(FunctionSymbol function)
	{
		return new HirSignature(context.GetSelectedCallableIdentity(function), function.Name, function.ReturnType.Identity,
			[.. function.Parameters.Select(parameter => new HirParameter(parameter.Type.Identity, parameter.DefaultArgument, BindingContext.PassingMode(parameter.Type)))]);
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
		candidates = candidates.Distinct().ToList();

		if (candidates.Count == 0)
		{
			ReportDiagnostics(span, $"Type '{typeName}' cannot be traversed via foreach: 'GetEnumerator()' method is missing.", DiagnosticIds.ForeachNoGetEnumerator);
			return null;
		}

		// §4.B Visibility matrix: a present-but-inaccessible structural method is a distinct failure
		// (CVL1090) reported instead of the terminal CVL1080. Internal methods are always reachable
		// inside a single module; private methods require the identical source file (unit).
		if (!context.LegacyVisibility)
		{
			var visible = candidates
				.Where(c => c.DeclaringUnit is null || c.DeclaringUnit == context.CurrentUnit ||
							VisibilityChecker.IsAccessible(c.Visibility, context.CurrentUnit, c.DeclaringUnit))
				.ToList();
			if (visible.Count == 0)
			{
				ReportDiagnostics(span, $"Type '{typeName}' cannot be traversed via foreach: 'GetEnumerator()' method is inaccessible due to its protection level.", DiagnosticIds.ForeachInaccessibleGetEnumerator);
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
			var paramTypes = candidate.Parameters.Select(p => p.Type).ToList();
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
			ReportDiagnostics(span, $"Type '{typeName}' cannot be traversed via foreach: 'GetEnumerator()' method is missing.", DiagnosticIds.ForeachNoGetEnumerator);
			return null;
		}

		if (tieCount > 1)
		{
			ReportDiagnostics(span, $"Ambiguous iteration routing: type '{typeName}' exposes multiple conflicting overloads for 'GetEnumerator()'.", DiagnosticIds.ForeachAmbiguousGetEnumerator);
			return null;
		}

		return best;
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
			if (!inLoop && !(isBreak && inSwitch))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, span,
					isBreak
						? "`break` requires a label in this version."
						: "The unstructured iteration statement 'break' or 'continue' can only be executed inside an active loop or switch-case body context.",
					isBreak ? DiagnosticIds.BreakRequiresLabel : DiagnosticIds.LoopControlOutsideLoop);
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
			context.Diagnostics.Report(reportContext, span,
				$"`break {label};` refers to a label `{label}` not in scope.",
				DiagnosticIds.LabelNotFoundInScope);
		}
		else
		{
			context.Diagnostics.Report(reportContext, span,
				$"`continue {label};` refers to a label `{label}` that is not an enclosing loop.",
				DiagnosticIds.LabelNotFoundInScope);
		}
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
		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		CheckExpression(catcher.Operand, scope);
		var operandType = GetExpressionType(catcher.Operand, scope);
		var resultSymbol = operandType as UnionTypeSymbol;
		var shape = resultSymbol is not null ? HirResultShape.Capture(resultSymbol) : null;
		var selection = catcher.Operand is CallExpressionSyntax call ? context.GetCallSelection(call) : null;
		if (shape is null || catcher.Operand is CallExpressionSyntax
			&& (selection is null || !selection.Signature.ReturnType.Equals(shape.Type)))
		{
			ReportDiagnostics(catcher.Span, "The `catch` operator requires a valid left-hand expression yielding a Result shape.",
				DiagnosticIds.CatchRequiresResult);
			return;
		}

		var seam = statement switch
		{
			VariableDeclarationSyntax => HirCatchSeam.Declaration,
			ReturnStatementSyntax => HirCatchSeam.Return,
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax { Name: not "_" } } } => HirCatchSeam.Assignment,
			_ => HirCatchSeam.Discard
		};

		var destination = BindCatchSeamDestination(statement, catcher, seam, shape, scope, function);
		if (context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore)
		{
			return;
		}

		if (!ValidateCatchSeamBody(statement, catcher, seam, resultSymbol!, destination, scope, function))
		{
			return;
		}

		if (context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore)
		{
			return;
		}

		var file = context.FileContexts[context.CurrentUnit!];
		var plan = new HirCatchExpressionPlan(context.WrittenOrigin(file.FilePath, catcher.Span), shape, selection, seam, catcher.Lambda is not null);
		context.PublishCatchExpression(statement, catcher, plan);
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
		{
			return null;
		}

		if (seam == HirCatchSeam.Declaration)
		{
			var variable = (VariableDeclarationSyntax)statement;
			if (variable.Type is null)
			{
				ReportDiagnostics(statement.Span, "The `catch` operator requires a valid left-hand expression or a `try` block yielding a `Result` shape.",
					DiagnosticIds.CatchRequiresResult);
				return null;
			}

			var declared = context.ResolveType(variable.Type);
			if (declared is null)
			{
				ReportDiagnostics(variable.Span, $"Cannot resolve type '{variable.Type}'.", DiagnosticIds.CannotResolveType);
				return null;
			}

			if (scope.Lookup(variable.Name) is not null)
			{
				ReportDiagnostics(variable.Span, $"Variable '{variable.Name}' is already declared in this scope",
					DiagnosticIds.VariableIsAlreadyDeclaredInThisScope);
				return declared;
			}

			if (!declared.Identity.Equals(shape.Ok.Payload))
			{
				ReportDiagnostics(variable.Span, $"Cannot initialize variable of type '{declared.Name}' with value of type '{OkPayloadName(shape)}'",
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
			{
				return null;
			}

			CheckExpression(target, scope);
			var destination = GetExpressionType(target, scope);
			if (destination is not null && !destination.Identity.Equals(shape.Ok.Payload))
			{
				ReportDiagnostics(target.Span, $"Cannot assign Result payload of type '{OkPayloadName(shape)}' to '{destination.Name}'.",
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
			{
				return seam == HirCatchSeam.Discard;
			}

			if (seam == HirCatchSeam.Discard)
			{
				CheckExpression(catcher.Fallback, scope);
				validateMustUseDiscard(catcher.Fallback, scope);
				return true;
			}

			CheckExpression(catcher.Fallback, scope, destination);
			var fallback = GetExpressionType(catcher.Fallback, scope, destination);
			if (fallback is null || destination is null)
			{
				return fallback is not null || destination is null;
			}

			if (!fallback.Identity.Equals(destination.Identity) && !IsImplicitOptionValue(destination, fallback))
			{
				if (seam == HirCatchSeam.Return)
				{
					ReportDiagnostics(catcher.Fallback.Span, $"Function '{function.Name}' expects return type '{destination.Name}' but found '{fallback.Name}'",
						DiagnosticIds.FunctionExpectsReturnTypeButFound);
				}
				else if (seam == HirCatchSeam.Declaration)
				{
					ReportDiagnostics(statement.Span, $"Cannot initialize variable of type '{destination.Name}' with value of type '{fallback.Name}'",
						DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
				}
				else
				{
					ReportDiagnostics(catcher.Fallback.Span, $"Cannot assign Result payload of type '{fallback.Name}' to '{destination.Name}'.",
						DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
				}
			}

			return true;
		}

		var lambda = catcher.Lambda;
		if (lambda.Body.Statements.Count == 0
			|| lambda.Body.Statements[^1] is not ReturnStatementSyntax { Expression: not null })
		{
			ReportDiagnostics(lambda.Body.Span, "Lambda catch body must end with a `return` statement.", DiagnosticIds.CatchLambdaMissingReturn);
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
		{
			return true;
		}

		var tail = (ReturnStatementSyntax)lambda.Body.Statements[^1];
		CheckExpression(tail.Expression, handlerScope, destination);
		var tailType = GetExpressionType(tail.Expression, handlerScope, destination);
		if (tailType is not null && destination is not null
			&& !tailType.Identity.Equals(destination.Identity) && !IsImplicitOptionValue(destination, tailType))
		{
			if (seam == HirCatchSeam.Return)
			{
				ReportDiagnostics(tail.Expression.Span, $"Function '{function.Name}' expects return type '{destination.Name}' but found '{tailType.Name}'",
					DiagnosticIds.FunctionExpectsReturnTypeButFound);
			}
			else
			{
				ReportDiagnostics(statement.Span, $"Cannot initialize variable of type '{destination.Name}' with value of type '{tailType.Name}'",
					DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
			}
		}

		return true;
	}

	/// <summary>
	/// Supplies the declared payload name for a diagnostic when the bound
	/// Result shape does not carry a source type symbol directly.
	/// </summary>
	private static string OkPayloadName(HirResultShape shape)
	{
		return shape.Ok.Payload.ToString();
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
				binding.Pending.Add(block);
			else
				CheckStackedDeferExit(block, site, binding, function);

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

			if (!ScalarPrimitiveFacts.IsScalar(symbol.Type.Identity) && !SupportsStackedOwnerCapture(symbol.Type))
			{
				context.Diagnostics.Report(context.FileContexts[context.CurrentUnit!], block.Span,
					$"Dynamic defer capture transport for '{symbol.Type.Name}' is not implemented.", DiagnosticIds.DynamicDeferCaptureUnsupported);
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
	/// Selects the currently supported owner transport in the syntax
	/// adapter. The frozen HIR verifies the corresponding storage shapes.
	/// Nested projection state is not reconstructed from payload bytes.
	/// </summary>
	private bool SupportsStackedOwnerCapture(TypeSymbol type)
	{
		if (IsWholeResource(type) || OwnershipStructStatePlan.GetFieldStateCount(type, context) > 0)
			return true;

		if (type is ArrayTypeSymbol { Size: > 0 } array)
			return IsWholeResource(array.ElementType);

		return type is UnionTypeSymbol { IsUnsafe: false, IsNpoEligible: false } union
			&& union.Fields.All(field => field.IsVoidVariant || ScalarPrimitiveFacts.IsScalar(field.Type.Identity)
				|| field.Type is EnumTypeSymbol || IsWholeResource(field.Type))
			&& union.Fields.Any(field => !field.IsVoidVariant && IsWholeResource(field.Type));

		bool IsWholeResource(TypeSymbol candidate)
		{
			return candidate is StructTypeSymbol structure && OwnershipTypeFacts.HasUserDestructor(structure, context)
				&& structure.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type.Identity));
		}
	}

	private void CheckStackedDeferExit(BlockStatementSyntax block, DeferSite site, StackedDeferBinding binding, FunctionDeclarationSyntax function)
	{
		if (!binding.Bound.Add(block))
			return;

		var scope = new SymbolTable(binding.RegistrationScope);
		for (var index = 0; index < site.Captures.Count; index++)
		{
			if (block.Statements[index] is not VariableDeclarationSyntax slot || slot.Name != site.Captures[index] || slot.Initializer is not null)
				throw new InvalidOperationException("Invalid defer invocation slot.");

			var symbol = new VariableSymbol(slot.Name, binding.Types![index], false) { IsInitialized = true };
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
	/// Validates a local declaration and records its semantic variable symbol.
	/// </summary>
	private void CheckVariableDeclaration(VariableDeclarationSyntax varDecl, SymbolTable scope, FunctionDeclarationSyntax currentFunc, ResultTryBinder? tryBinding = null)
	{
		context.FactsWriter.ValueConversions.Remove(varDecl);
		var existing = scope.Lookup(varDecl.Name);
		if (existing is not null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, varDecl.Span, $"Variable '{varDecl.Name}' is already declared in this scope", DiagnosticIds.VariableIsAlreadyDeclaredInThisScope);
		}

		TypeSymbol? resolvedType = null;

		// The declared type is resolved up front so it can act as the target type for the
		// initializer. Context-typed forms — `Option.None` and friends — have no type of their own,
		// so the declaration is the only thing that can supply one. This mirrors the return
		// statement, which resolves its expected type before checking the expression too.
		var isReferenceDeclaration = varDecl.Type is "ref" or "refvar";
		var declaredType = isReferenceDeclaration || varDecl.Type is null
			? null
			: context.ResolveType(varDecl.Type);
		// 'void' is a return type only. A local variable cannot store it.
		// A pointer to void remains a valid, distinct type.
		if (varDecl.Type == "void")
		{
			var file = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(file, varDecl.Span,
				"A variable cannot have type 'void'.", DiagnosticIds.VoidVariableType);
			return;
		}

		// A missing explicit type is never inferred as 'int'. Do not invent a
		// local symbol for a type name which could not be resolved.
		if (varDecl.Type is { } explicitType && !isReferenceDeclaration && declaredType is null)
		{
			var file = context.FileContexts[context.CurrentUnit!];
			var start = Math.Clamp(varDecl.Span.Start, 0, file.Source.Length);
			var end = Math.Clamp(varDecl.Span.End, start, file.Source.Length);
			var typeStart = file.Source.IndexOf(explicitType, start, end - start, StringComparison.Ordinal);
			var typeSpan = typeStart >= 0
				? new TextSpan(typeStart, explicitType.Length)
				: varDecl.Span;
			context.Diagnostics.Report(file, typeSpan,
				$"Cannot resolve type '{explicitType}'.", DiagnosticIds.CannotResolveType);
			return;
		}

		// Delegate-typed declarations: a lambda or function/method-group initializer is
		// target-typed against the declared delegate (§4.2 / §22). Without an expected
		// delegate type a lambda has no standalone type and is rejected.
		var declaredDelegateType = declaredType as DelegateTypeSymbol;

		var isTryCall = tryBinding is not null && varDecl.Initializer is CallExpressionSyntax;
		TypeSymbol? projectedInitializerType = null;
		if (isTryCall)
		{
			var call = (CallExpressionSyntax)varDecl.Initializer!;
			CheckExpression(call, scope);
			projectedInitializerType = tryBinding!.Project(call, GetExpressionType(call, scope), declaredType, discard: false, out _);
			if (projectedInitializerType is null)
				return;

			resolvedType = projectedInitializerType;
		}
		else if (declaredDelegateType is not null)
		{
			if (varDecl.Initializer is null)
			{
				// Safe delegates are non-null values. Native delegates are scalar-like nullable
				// function pointers and follow the ordinary local definite-assignment rules.
				if (!declaredDelegateType.IsNative)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					context.Diagnostics.Report(currentFileContext, varDecl.Span,
						$"Delegate '{declaredDelegateType.Name}' requires an initializer.",
						DiagnosticIds.DelegateNotDefaultInitializable);
				}
			}
			else
			{
				CheckDelegateValue(varDecl.Initializer, declaredDelegateType, scope);
			}

			resolvedType = declaredDelegateType;
		}
		else if (varDecl.Initializer is not null)
		{
			if (varDecl.Initializer is LambdaExpressionSyntax bareLambda)
			{
				// A lambda in a non-delegate context has no expected delegate type (spec §4.2).
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, bareLambda.Span,
					"Lambda requires an expected delegate type. Declare the variable with an explicit delegate type.",
					DiagnosticIds.LambdaRequiresExpectedDelegateType);
			}
			else
			{
				CheckExpression(varDecl.Initializer, scope, declaredType);
				resolvedType = GetExpressionType(varDecl.Initializer, scope, declaredType);
			}
		}

		if (varDecl.Type == "refvar" || varDecl.Type == "ref")
		{
			if (resolvedType is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, varDecl.Span, "Reference type inference requires an initializer", DiagnosticIds.ReferenceTypeInferenceRequiresAnInitializer);
				return;
			}

			var isMutable = varDecl.Type == "refvar";
			resolvedType = resolvedType is PointerTypeSymbol ptr
				? context.GetReferenceType(ptr.ReferencedType, isMutable)
				: context.GetReferenceType(resolvedType, isMutable);
		}
		else if (varDecl.Type is not null)
		{
			resolvedType = declaredType;

			// Array types with computed sizes (e.g. int[Color.Max + 1]) must fully resolve;
			// a failure means the size expression referenced an unknown/invalid constant.
			if (resolvedType is null && varDecl.Type.Contains('[') && !varDecl.Type.Contains("[]"))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, varDecl.Span, $"Cannot resolve type '{varDecl.Type}'.", DiagnosticIds.CannotResolveType);
			}

			var initializerType = isTryCall ? projectedInitializerType
				: declaredDelegateType is null && varDecl.Initializer != null ? GetExpressionType(varDecl.Initializer, scope, declaredType) : null;

			var originalInitializerType = initializerType;
			// Implicit Dereference: If target is value but initializer is a pointer, unwrap it
			if (initializerType is PointerTypeSymbol ptr && resolvedType is not PointerTypeSymbol)
			{
				initializerType = ptr.ReferencedType;
			}

			// Publish the selected scalar reference read at the typed local
			// boundary, including when no numeric conversion is required.
			var readsReference = !isTryCall && originalInitializerType is PointerTypeSymbol
				&& resolvedType is not null && resolvedType is not PointerTypeSymbol
				&& initializerType is not null && ScalarPrimitiveFacts.IsScalar(initializerType.Identity)
				&& ScalarPrimitiveFacts.IsScalar(resolvedType.Identity);
			if (readsReference && resolvedType!.Equals(initializerType))
			{
				context.FactsWriter.ValueConversions[varDecl] = new BinaryOperandConversion(originalInitializerType!, initializerType!, resolvedType,
					Dereference: true, BinaryNumericConversionKind.None);
			}

			if (resolvedType != null && initializerType != null && !resolvedType.Equals(initializerType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];

				var isValidNull = initializerType.Equals(TypeSymbol.Null) &&
								  (resolvedType is RawPointerTypeSymbol ||
								  (resolvedType is UnionTypeSymbol union && union.IsOption));

				var isImplicitConversion = NumericConversionSemantics.IsImplicitConversionAllowed(
					resolvedType,
					initializerType,
					varDecl.Initializer,
					context);
				var isImplicitOptionValue = IsImplicitOptionValue(resolvedType, initializerType);

				if (!isTryCall && isImplicitConversion && NumericConversionSemantics.DescribeAcceptedConversion(initializerType, resolvedType) is { } conversion)
				{
					if (readsReference)
					{
						context.FactsWriter.ValueConversions[varDecl] = new BinaryOperandConversion(originalInitializerType!, initializerType, resolvedType,
							Dereference: true, conversion.NumericKind);
					}
					else if (ReferenceEquals(originalInitializerType, initializerType))
					{
						context.FactsWriter.ValueConversions[varDecl] = conversion;
					}
				}

				if (initializerType.Equals(TypeSymbol.Null) && _validation.UnsafeDepth > 0)
				{
					// In safe/unbound code the blanket 'null is not allowed' (CVL1104)
					// from SafetyPass applies; these pointer-shape rules only matter
					// inside unsafe contexts where null is a real value.
					if (resolvedType is PointerTypeSymbol)
					{
						context.Diagnostics.Report(currentFileContext, varDecl.Span, "Cannot assign `null` to a safe reference (`ref` / `refvar`).", DiagnosticIds.NullToSafeReference);
					}
					else if (!isValidNull)
					{
						context.Diagnostics.Report(currentFileContext, varDecl.Span, "The 'null' literal requires a pointer type (Option or raw pointer).", DiagnosticIds.NullOutsideUnsafeContext);
					}
				}
				else if (!isImplicitConversion && !isImplicitOptionValue)
				{
					if (resolvedType.Equals(TypeSymbol.Float) && varDecl.Initializer is DoubleLiteralExpressionSyntax)
					{
						context.Diagnostics.Report(currentFileContext, varDecl.Initializer.Span, "Cannot implicitly convert `double` literal to `float`. Use `f` suffix.", DiagnosticIds.DoubleLiteralToFloatAssignment);
					}
					else
					{
						context.Diagnostics.Report(currentFileContext, varDecl.Span, $"Cannot initialize variable of type '{resolvedType.Name}' with value of type '{initializerType.Name}'", DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
					}
				}
			}

			// CVL1902: an integer literal must fit the declared numeric integer type. Magnitudes above
			// long.MaxValue are owned by the parser (signed-minimum handling), so they are excluded here.
			if (varDecl.Initializer is IntegerLiteralExpressionSyntax intLiteral
				&& intLiteral.Value <= long.MaxValue
				&& resolvedType is not null
				&& TypeSymbol.IsNumericIntegerType(resolvedType))
			{
				var width = context.Target.GetIntegerBitWidth(resolvedType);
				var maxValue = TypeSymbol.IsSignedIntegerType(resolvedType)
					? (1UL << (width - 1)) - 1
					: width == 64 ? ulong.MaxValue : (1UL << width) - 1;

				if (intLiteral.Value > maxValue)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var literalText = currentFileContext.Source.Substring(intLiteral.Span.Start, intLiteral.Span.Length);
					context.Diagnostics.Report(currentFileContext, varDecl.Span,
						$"Integer literal `{literalText}` is too large for type `{resolvedType.Name}`.", DiagnosticIds.IntegerLiteralTooLarge);
				}
			}
		}

		// A failed aggregate bind has no inferred primitive type. Earlier code
		// defaulted null to int, fabricating a usable local after an error.
		if (resolvedType is null && varDecl.Initializer is StructInitializationExpressionSyntax aggregateInitializer)
		{
			// A real, declared aggregate with an unresolved member remains a nominal
			// type for editor symbol lookup, but it still has an invalid declaration
			// and cannot be emitted. This avoids a fake int or undefined-local cascade.
			var owner = context.ResolveType(aggregateInitializer.StructTypeName);
			if (owner is StructTypeSymbol invalidStruct && context.HasInvalidAggregateMembers(invalidStruct.Name, isUnion: false))
				resolvedType = invalidStruct;
			else if (owner is UnionTypeSymbol invalidUnion && context.HasInvalidAggregateMembers(invalidUnion.Name, isUnion: true))
				resolvedType = invalidUnion;
			else
				return; // No successful inferred type, so do not invent one.
		}

		resolvedType ??= TypeSymbol.Int;

		// Stack Allocation Guard: block any single local array whose authoritative physical
		// size would exceed the 1 MB safety threshold (spec §5.C.2).
		if (resolvedType is ArrayTypeSymbol stackArray
			&& context.LayoutService.TryGetLayout(stackArray, out var stackLayout)
			&& stackLayout.Size > 1_048_576)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, varDecl.Span, "Array size exceeds stack allocation safety threshold", DiagnosticIds.ArraySizeExceedsStackAllocationSafetyThreshold);
		}

		scope.Declare(PublishLocal(context, varDecl, resolvedType, scope));
	}

	/// <summary>
	/// Publishes the current local symbol for an already validated declaration.
	/// Cached binding results use the same publication path as ordinary binding.
	/// A direct immutable value copy retains its source binding's selected evidence.
	/// Mutable slots and reference rebinding require separate flow-sensitive tracking.
	/// </summary>
	internal static VariableSymbol PublishLocal(BindingContext context, VariableDeclarationSyntax declaration, TypeSymbol type, SymbolTable? scope = null)
	{
		VariableSymbol? evidenceSource = null;
		if (declaration.IsExplicitVal && !declaration.IsMutable && type is not PointerTypeSymbol
			&& declaration.Initializer is IdentifierExpressionSyntax identifier
			&& scope?.Lookup(identifier.Name) is VariableSymbol source && source.Type.Identity.Equals(type.Identity))
		{
			evidenceSource = source;
		}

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
	/// Validates a return expression against the current function or lambda return type.
	/// </summary>
	/// <summary>
	/// True when a plain value matches the payload of an Option target and can
	/// be lifted into its Some variant without any user-visible conversion.
	/// </summary>
	private static bool IsImplicitOptionValue(TypeSymbol? target, TypeSymbol? value)
	{
		if (target is not UnionTypeSymbol { IsOption: true } option
			|| option.PayloadVariant is not { } payload
			|| value is null)
		{
			return false;
		}

		var payloadType = payload.Type is PointerTypeSymbol pointer ? pointer.ReferencedType : payload.Type;
		return payloadType.Identity.Equals(value.Identity);
	}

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
			var isTargetTypedDelegateValue = ret.Expression is LambdaExpressionSyntax
				|| (ret.Expression is IdentifierExpressionSyntax retId && !Calls.IsKnownVariable(retId, scope) && Overloads.HasCandidates(retId.Name))
				|| (ret.Expression is MemberAccessExpressionSyntax retMa && IsMethodGroupReference(retMa, scope))
				|| ret.Expression is UnaryExpressionSyntax { Operator: "&" }
				|| ret.Expression is NullLiteralExpressionSyntax;
			if (isTargetTypedDelegateValue)
			{
				CheckDelegateValue(ret.Expression, expectedDelegate, scope);
				return;
			}
		}

		CheckExpression(ret.Expression, scope, expectedType);

		var actualType = GetExpressionType(ret.Expression, scope, expectedType);

		if (actualType != null && expectedType != null)
		{
			// An explicit reborrow of a reference binding selects the existing
			// referent at a reference return boundary, not the descriptor slot.
			// Dropping mutability is permitted; acquiring it is not.
			if (ret.Expression is BorrowExpressionSyntax borrow && expectedType is PointerTypeSymbol expectedReference
				&& actualType is PointerTypeSymbol { ReferencedType: PointerTypeSymbol sourceReference }
				&& expectedReference.ReferencedType.Equals(sourceReference.ReferencedType)
				&& expectedReference.IsMutable == borrow.IsMutable
				&& (!expectedReference.IsMutable || sourceReference.IsMutable))
				actualType = expectedType;

			var originalActualType = actualType;
			// Implicit Dereference: If expected is value but actual returned is a pointer, unwrap it
			if (actualType is PointerTypeSymbol ptr && expectedType is not PointerTypeSymbol)
			{
				actualType = ptr.ReferencedType;
			}

			// >16B union value-passing restriction (Memory spec §6 Rule 5)
			if (expectedType is UnionTypeSymbol retUnion && !retUnion.IsNpoEligible &&
				Classification.CalculateValuePassingSize(retUnion) > 16)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, ret.Expression.Span,
					$"Union '{retUnion.Name}' is {Classification.CalculateValuePassingSize(retUnion)} bytes. Returning by value is forbidden for unions larger than 16 bytes; return a 'ref'/'refvar' instead.", DiagnosticIds.UnionIsBytesReturningByValueIsForbiddenForUnionsLargerThan16);
				return;
			}

			// The selected reference read is part of the return conversion
			// even when the referent needs no numeric adjustment.
			var readsReference = originalActualType is PointerTypeSymbol && expectedType is not PointerTypeSymbol
				&& ScalarPrimitiveFacts.IsScalar(actualType.Identity) && ScalarPrimitiveFacts.IsScalar(expectedType.Identity);
			if (readsReference && actualType.Equals(expectedType))
			{
				context.FactsWriter.ValueConversions[ret] = new BinaryOperandConversion(originalActualType, actualType, expectedType,
					Dereference: true, BinaryNumericConversionKind.None);
			}

			if (!actualType.Equals(expectedType))
			{
				var isValidNull = actualType.Equals(TypeSymbol.Null) &&
								  (expectedType is RawPointerTypeSymbol ||
								  (expectedType is UnionTypeSymbol union && union.IsOption));

				var isImplicitConversion = NumericConversionSemantics.IsImplicitConversionAllowed(
					expectedType,
					actualType,
					ret.Expression,
					context);
				var isImplicitOptionValue = IsImplicitOptionValue(expectedType, actualType);

				if (isImplicitConversion && NumericConversionSemantics.DescribeAcceptedConversion(actualType, expectedType) is { } conversion)
				{
					if (readsReference)
					{
						context.FactsWriter.ValueConversions[ret] = new BinaryOperandConversion(originalActualType, actualType, expectedType,
							Dereference: true, conversion.NumericKind);
					}
					else if (ReferenceEquals(originalActualType, actualType))
					{
						context.FactsWriter.ValueConversions[ret] = conversion;
					}
				}

				if (!isValidNull && !isImplicitConversion && !isImplicitOptionValue)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					if (_validation.UnsafeDepth > 0 && actualType.Equals(TypeSymbol.Null))
					{
						context.Diagnostics.Report(currentFileContext, ret.Expression.Span, "The 'null' literal requires a pointer type (Option or raw pointer).", DiagnosticIds.TheNullLiteralRequiresAPointerTypeOptionOrRawPointer);
					}
					else
					{
						context.Diagnostics.Report(currentFileContext, ret.Expression.Span, $"Function '{currentFunc.Name}' expects return type '{expectedType.Name}' but found '{actualType.Name}'", DiagnosticIds.FunctionExpectsReturnTypeButFound);
					}
				}
			}
		}
	}
}
