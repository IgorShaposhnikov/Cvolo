using System.Collections.Immutable;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Formatting;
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
/// Validates expression-level semantics during the single validation traversal.
/// </summary>
/// <remarks>
/// The validator owns expression dispatch, expression typing, aggregate and borrow checks, target-typed
/// delegate values, casts, and expression-specific diagnostics. Inline assembly and compiler intrinsics are
/// delegated to dedicated validators. Explicit generic and interface/protocol monomorphization are delegated
/// to <see cref="GenericFunctionInstantiator"/>, while block validation returns to the single shared traversal.
/// This service does not create a second AST pass or depend on <see cref="ValidationPass"/>.
/// </remarks>
internal sealed class ExpressionValidator(
	BindingContext context,
	ValidationContext validation,
	ClassificationAnalyzer classification,
	OverloadResolver overloads,
	CallResolver calls,
	InlineAsmValidator inlineAsm,
	IntrinsicValidator intrinsics,
	Action<BlockStatementSyntax?, SymbolTable, FunctionDeclarationSyntax> validateBlock,
	GenericFunctionInstantiator generics,
	Func<SyntaxNode, bool> endsWithReturn)
{
	private const string OptionalChainWritebackUnsupportedMessage = "An optional-chained member is not an assignment target; conditional writeback is not supported.";
	private const string NullLiteralRequiresPointerTypeMessage = "The 'null' literal requires a pointer type (Option or raw pointer).";
	private const int MaxUnionByValueSizeBytes = 16;

	private readonly ValidationContext _validation = validation;
	private readonly Stack<LambdaCaptureFrame> _lambdaCaptures = new();
	private readonly Dictionary<(StructInitializationExpressionSyntax Syntax, SymbolTable Scope, CompilationUnitSyntax? Unit, string ConstructedName), TypeSymbol?> _resolvedInitializers = [];
	private FormattingResolver? _formattingInstance;

	private FormattingResolver Formatting
	{
		get
		{
			return _formattingInstance ??= new(
				context,
				overloads,
				NamesNamespace,
				(expr, scope) => Check(expr, scope),
				(expr, scope) => GetType(expr, scope));
		}
	}

	private DefaultabilityAnalyzer Defaultability
	{
		get => context.Defaultability;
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

	private InlineAsmValidator InlineAsm
	{
		get => inlineAsm;
	}

	private IntrinsicValidator Intrinsics
	{
		get => intrinsics;
	}

	private GenericFunctionInstantiator Generics
	{
		get => generics;
	}

	/// <summary>
	/// A capture is a reference to the actual selected outer binding, not
	/// merely a matching spelling. Lambda parameters and shadowed locals
	/// therefore cannot accidentally claim an outer environment field.
	/// </summary>
	/// <remarks>
	/// Receiver fields captured from a read-only ref receiver are recorded as
	/// a receiver-relative readonly capture; refvar receiver captures are
	/// rejected before publication.
	/// </remarks>
	private void RecordLambdaCapture(IdentifierExpressionSyntax syntax, VariableSymbol? variable, SymbolTable scope)
	{
		if (_lambdaCaptures.Count == 0 || variable is null || variable.IsGlobal)
			return;

		if (variable.ReceiverField is not null)
		{
			if (scope.Lookup("this") is not VariableSymbol receiver)
			{
				return;
			}

			if (receiver.Type is not PointerTypeSymbol receiverPointer)
			{
				return;
			}

			if (receiverPointer.IsMutable)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Cannot capture receiver field '{syntax.Name}': a lambda may not capture receiver state from a 'refvar this' method.";
				context.Diagnostics.Report(currentFileContext, syntax.Span, message, DiagnosticIds.RefvarThisFieldCapture);

				return;
			}

			var receiverSource = new LambdaCaptureSource(
				new IdentifierExpressionSyntax(syntax.Span, "this"),
				receiverPointer);

			foreach (var frame in _lambdaCaptures)
			{
				if (ReferenceEquals(frame.Outer.Lookup("this"), receiver))
				{
					frame.Captures.TryAdd("this", receiverSource);
				}
			}

			return;
		}

		foreach (var frame in _lambdaCaptures)
		{
			if (ReferenceEquals(frame.Outer.Lookup(syntax.Name), variable))
			{
				frame.Captures.TryAdd(syntax.Name, new LambdaCaptureSource(syntax, variable.Type));
			}
		}
	}

	/// <summary>
	/// Delegates lambda block validation back to the single validation traversal.
	/// </summary>
	private void CheckBlock(BlockStatementSyntax? block, SymbolTable scope, FunctionDeclarationSyntax currentFunction)
	{
		validateBlock(block, scope, currentFunction);
	}

	/// <summary>
	/// Uses the validation pass's existing terminal-return classification for lambda block bodies.
	/// </summary>
	private bool EndsWithReturn(SyntaxNode node)
	{
		return endsWithReturn(node);
	}

	/// <summary>
	/// Validates one expression and records any semantic bindings required by later compiler phases.
	/// </summary>
	/// <param name="expr">
	/// The expression to validate.
	/// </param>
	/// <param name="scope">
	/// The scope the expression is evaluated in.
	/// </param>
	/// <param name="expectedType">
	/// The surrounding target type, when the expression appears in a position that has one (a
	/// declared variable's initializer, a return expression, or the left operand of a fallback).
	/// Only context-typed forms consume it today; most expressions are typed on their own. Passing it
	/// does not relax any check, so a position that omits it simply rejects context-typed forms.
	/// </param>
	public void Check(ExpressionSyntax expr, SymbolTable scope, TypeSymbol? expectedType = null)
	{
		CheckCore(expr, scope, expectedType, null);
	}

	/// <summary>
	/// Reuses the normal assignment checks after a try seam has selected its
	/// invocation and classified its consumed value. The original invocation
	/// retains its actual Result type; it must not be checked or selected again.
	/// </summary>
	internal void CheckPreboundAssignment(BinaryExpressionSyntax assignment, SymbolTable scope, TypeSymbol? rightType)
	{
		CheckCore(assignment, scope, null, new PreboundAssignmentRight(rightType));
	}

	/// <summary>
	/// Dispatches one expression to the validator for its syntax family.
	/// </summary>
	/// <remarks>
	/// Case-specific helpers preserve the original validation and
	/// short-circuit order while keeping this dispatcher readable.
	/// </remarks>
	private void CheckCore(ExpressionSyntax expr, SymbolTable scope, TypeSymbol? expectedType, PreboundAssignmentRight? preboundRight)
	{
		switch (expr)
		{
			case CatchExpressionSyntax catcher:
				ReportCatchRequiresResult(catcher);
				break;
			case IdentifierExpressionSyntax id:
				CheckIdentifierExpression(id, scope);
				break;
			case MemberAccessExpressionSyntax memberAccess:
				CheckMemberAccessExpression(memberAccess, scope, expectedType);
				break;
			case BorrowExpressionSyntax borrow:
				CheckBorrowExpression(borrow, scope);
				break;
			case StructInitializationExpressionSyntax structInit:
				GetOrBindStructInitializer(structInit, scope);
				break;
			case CharacterLiteralExpressionSyntax:
				break;
			case InterpolatedStringExpressionSyntax interpolation:
				CheckStringInterpolation(interpolation, scope);
				break;
			case NullLiteralExpressionSyntax:
				// The null literal is unsafe-only; record it as the canonical unsafe usage so a
				// [UnsafeBody] whose only operation is `null` is still recognized as effective.
				_validation.RecordUnsafeUsage(UnsafeUsageKind.NullUnsafeLiteral);
				break;
			case HeapAllocationExpressionSyntax heap:
				Check(heap.Expression, scope);
				_validation.RecordUnsafeUsage(UnsafeUsageKind.HeapAllocation);
				break;
			case HeapArrayAllocationExpressionSyntax heapArr:
				CheckHeapArrayAllocationExpression(heapArr, scope);
				break;
			case IndexExpressionSyntax index:
				CheckIndexExpression(index, scope);
				break;
			case ArrayInitializationExpressionSyntax arrInit:
				CheckArrayInitializerExpression(arrInit, scope, expectedType);
				break;
			case ArrayReplicationExpressionSyntax arrRepl:
				CheckArrayReplicationExpression(arrRepl, scope);
				break;
			case ParenthesizedStructInitializerExpressionSyntax parenStruct:
				CheckParenthesizedStructInitializerExpression(parenStruct, scope, expectedType);
				break;
			case TernaryExpressionSyntax ternary:
				CheckTernaryExpression(ternary, scope);
				break;
			case CoalesceExpressionSyntax coalesce:
				GetOrBindCoalesceExpression(coalesce, scope, expectedType);
				break;
			case OptionalChainExpressionSyntax optionalChain:
				GetOrBindOptionalChain(optionalChain, scope);
				break;
			case CallExpressionSyntax call:
				CheckCallExpression(call, scope);
				break;
			case BinaryExpressionSyntax bin:
				CheckBinaryExpression(bin, scope, preboundRight);
				break;
			case AsmExpressionSyntax asmExpr:
				InlineAsm.Validate(asmExpr, scope);
				break;
			case NameofExpressionSyntax nameofExpr:
				Intrinsics.ValidateNameof(nameofExpr, scope);
				break;
			case TypeofExpressionSyntax typeofExpr:
				Intrinsics.ValidateTypeof(typeofExpr);
				break;
			case SizeofExpressionSyntax sizeofExpr:
				ValidateLayoutQuery(sizeofExpr, sizeofExpr.TypeName, wantAlignment: false);
				break;
			case AlignofExpressionSyntax alignofExpr:
				ValidateLayoutQuery(alignofExpr, alignofExpr.TypeName, wantAlignment: true);
				break;
			case OffsetofExpressionSyntax offsetofExpr:
				ValidateOffsetof(offsetofExpr);
				break;
			case UnaryExpressionSyntax unary:
				CheckUnaryExpression(unary, scope);
				break;
			case IsPatternExpressionSyntax isPat:
				CheckIsPatternExpression(isPat, scope);
				break;
			case VoidLiteralExpressionSyntax:
				break;
			case LambdaExpressionSyntax strayLambda:
				// A lambda has no standalone type; if it reaches this point without being
				// target-typed by a caller (declaration, assignment, return, or argument),
				// there is no expected DelegateTypeSymbol to bind against (§4.2).
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = "Lambda requires an expected delegate type.";
				context.Diagnostics.Report(currentFileContext, strayLambda.Span, message, DiagnosticIds.LambdaRequiresExpectedDelegateType);

				break;
			case DefaultExpressionSyntax defaultExpr:
				CheckDefaultExpression(defaultExpr, scope, expectedType);
				break;
		}
	}

	/// <summary>
	/// Validates a default expression and records its resolved defaultability plan.
	/// </summary>
	private void CheckDefaultExpression(DefaultExpressionSyntax defaultExpr, SymbolTable scope, TypeSymbol? expectedType)
	{
		context.FactsWriter.DefaultPlans.Remove(defaultExpr);
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		TypeSymbol? defaultTy;

		if (defaultExpr.TypeName is null)
		{
			// Bare 'default' is target-typed by a typed declaration or a bound
			// struct-field slot. Anywhere else there is no type to infer.
			if (expectedType is null || expectedType == TypeSymbol.Void)
			{
				var bareDefaultMessage = "Cannot infer the type of a bare 'default' expression. Use default(T) or declare the variable with an explicit type.";
				context.Diagnostics.Report(
					currentFileContext,
					defaultExpr.Span,
					bareDefaultMessage,
					DiagnosticIds.CannotInferTheTypeOfABareDefaultExpressionUseDefaultTOrDecla);

				return;
			}

			context.ContextualDefaultTypes[defaultExpr] = expectedType;
			defaultTy = expectedType;
		}
		else
		{
			defaultTy = context.ResolveType(defaultExpr.TypeName);

			if (defaultTy is null)
			{
				var unknownTypeMessage = $"Unknown type '{defaultExpr.TypeName}' in default expression";
				context.Diagnostics.Report(
					currentFileContext,
					defaultExpr.Span,
					unknownTypeMessage,
					DiagnosticIds.UnknownTypeInDefaultExpression);

				return;
			}
		}

		if (defaultTy is TypeParameterSymbol)
		{
			// Generic type parameters (e.g., default(A) where A is a generic parameter) are
			// deferred obligations: the specialization gate re-validates the concrete
			// default at instantiation time.
			return;
		}

		if (defaultTy == TypeSymbol.Void)
		{
			// 'void' has no zero representation; reject before any emitter sees it.
			// In a typed initializer, report the target-type incompatibility.
			if (expectedType is not null && expectedType != TypeSymbol.Void)
			{
				var voidFieldMessage = $"Cannot initialize field of type '{expectedType.Name}' with value of type 'void'";
				context.Diagnostics.Report(
					currentFileContext,
					defaultExpr.Span,
					voidFieldMessage,
					DiagnosticIds.CannotInitializeFieldOfTypeWithValueOfType);
			}
			else
			{
				var voidDefaultMessage = "'void' has no default value; default(void) is not allowed.";
				context.Diagnostics.Report(
					currentFileContext,
					defaultExpr.Span,
					voidDefaultMessage,
					DiagnosticIds.DefaultCannotBeFormedForVoid);
			}

			return;
		}

		var defaultName = defaultExpr.TypeName ?? defaultTy.Name;

		if (defaultTy is PointerTypeSymbol)
		{
			// ref/refvar nonnullable references have no default in any safety mode.
			var referenceDefaultMessage = $"default({defaultName}) is not allowed; nonnullable references have no default value.";
			context.Diagnostics.Report(
				currentFileContext,
				defaultExpr.Span,
				referenceDefaultMessage,
				DiagnosticIds.DefaultCannotBeFormedForReference);

			return;
		}

		if (defaultTy is DelegateTypeSymbol { IsNative: true })
		{
			var nativeDelegateMessage = $"default({defaultName}) creates a null native function pointer and requires unsafe.";
			_validation.RequireUnsafe(
				context,
				defaultExpr,
				UnsafeUsageKind.NullUnsafeLiteral,
				nativeDelegateMessage,
				DiagnosticIds.NullForNativeDelegate);
			ValidateDefaultPlan(defaultExpr, defaultTy, GeneralFormationContext.Instance, Defaultability);

			return;
		}

		if (defaultTy is DelegateTypeSymbol { IsNative: false })
		{
			// Safe delegates are non-null / non-default-initializable (§16).
			var safeDelegateMessage = $"Type '{defaultName}' is a delegate and cannot be default-initialized; delegates are non-null values and require an initializer (function, lambda, or method group).";
			context.Diagnostics.Report(
				currentFileContext,
				defaultExpr.Span,
				safeDelegateMessage,
				DiagnosticIds.DelegateNotDefaultInitializable);

			return;
		}

		// Everything else goes through the recursive defaultability plan in a General
		// formation context: struct fields are checked under an Embedded path, raw
		// pointer defaults are unsafe-only, imported types without producer proof fail
		// closed as Unverified.
		ValidateDefaultPlan(defaultExpr, defaultTy, GeneralFormationContext.Instance, Defaultability);
	}

	/// <summary>
	/// Validates a unary expression and records its selected operator or cast binding.
	/// </summary>
	private void CheckUnaryExpression(UnaryExpressionSyntax unary, SymbolTable scope)
	{
		context.FactsWriter.ScalarUnaryExpressions.Remove(unary);
		context.FactsWriter.RawUnaryExpressions.Remove(unary);
		context.FactsWriter.UserUnaryExpressions.Remove(unary);
		context.FactsWriter.EnumUnaryExpressions.Remove(unary);

		// Conditional writeback through an increment/decrement is deferred, exactly as the
		// assignment form is (see the binary `=` case).
		if (unary.Operator is "++_postfix" or "--_postfix" or "++_prefix" or "--_prefix")
		{
			if (unary.Operand is OptionalChainExpressionSyntax mutationTarget)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(
					currentFileContext,
					mutationTarget.Span,
					OptionalChainWritebackUnsupportedMessage,
					DiagnosticIds.OptionalChainIsNotAssignable);
				Check(unary.Operand, scope);

				return;
			}
		}

		if (unary.Operator == "&" && IsFunctionAddressOperand(unary.Operand, scope))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Function address requires an expected native delegate type.";
			context.Diagnostics.Report(
				currentFileContext,
				unary.Span,
				message,
				DiagnosticIds.FunctionAddressRequiresContext);

			return;
		}

		Check(unary.Operand, scope);

		// Raw dereference and address-of are unsafe-only operations. Record the canonical
		// usage; the safety validator owns the operation-specific diagnostic so recording
		// here never double-reports.
		if (unary.Operator == "*")
		{
			_validation.RecordUnsafeUsage(UnsafeUsageKind.PointerDereference);
		}
		else if (unary.Operator == "&")
		{
			_validation.RecordUnsafeUsage(UnsafeUsageKind.AddressOf);
		}

		// OPERATOR OVERLOAD (§14): a declared unary operator answers before the builtin
		// cast and [Flags] meanings of '-', '!' and '~'.
		var unaryOperandType = GetType(unary.Operand, scope);
		if (context.FindOperatorOverload(unary.Operator, unaryOperandType) is { } overload)
		{
			if (unaryOperandType is null)
			{
				return;
			}

			if (overload.Parameters.Count != 1)
			{
				return;
			}

			var operandConversion = BinaryExpressionBinder.ClassifyOperatorArgumentConversion(
				unaryOperandType,
				overload.Parameters[0].Type);
			if (operandConversion is { } conversion)
			{
				context.FactsWriter.UserUnaryExpressions[unary] = (overload, conversion);
			}

			return;
		}

		CheckUnaryCast(unary, scope);
		CheckUnaryEnumTilde(unary, scope);
		ReportMissingOperatorOverload(unary.Operator, unaryOperandType, null, unary: true, unary.Span);
		CaptureScalarUnary(unary, unaryOperandType, scope);
		CaptureRawUnary(unary, unaryOperandType);
		CaptureEnumUnary(unary, unaryOperandType);

		if (IsCastOperatorSpelling(unary.Operator))
		{
			var castType = GetUnaryExpressionType(unary, scope);
			if (castType is not null)
			{
				context.BoundExplicitCastTypes[unary] = castType;
			}
		}
	}

	/// <summary>
	/// Validates a binary expression, including assignment-specific checks, and records its canonical binding.
	/// </summary>
	private void CheckBinaryExpression(BinaryExpressionSyntax bin, SymbolTable scope, PreboundAssignmentRight? preboundRight)
	{
		// <summary>
		// Returns the right operand type from the prebound seam or by querying the expression.
		// </summary>
		TypeSymbol? RightType()
		{
			return preboundRight is null ? GetType(bin.Right, scope) : preboundRight.Type;
		}

		// <summary>
		// Validates the right operand unless a prebound seam already classified it.
		// </summary>
		void CheckRight(TypeSymbol? expectedType = null)
		{
			if (preboundRight is null)
			{
				Check(bin.Right, scope, expectedType);
			}
		}

		if (bin.Operator == "=")
		{
			// Conditional writeback (`user?.name = ...`) is deferred. The desugared compound
			// form (`state?.counter += 1`) also has an outer `=` whose left is the optional
			// chain, so both are caught here.
			if (bin.Left is OptionalChainExpressionSyntax writebackTarget)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(
					currentFileContext,
					writebackTarget.Span,
					OptionalChainWritebackUnsupportedMessage,
					DiagnosticIds.OptionalChainIsNotAssignable);
				CheckRight();
				Check(bin.Left, scope);

				return;
			}

			// Handle discard assignment: _ = Func().
			if (bin.Left is IdentifierExpressionSyntax discardId && discardId.Name == "_")
			{
				CheckRight();
				_ = GetOrBindBinaryExpression(bin, scope, final: true, preboundRight);

				return;
			}

			// Delegate-typed assignment targets: a lambda / function-group RHS is
			// target-typed against the assigned variable's delegate type (§4.2 / §22).
			// Any delegate-valued l-value (local/global/member path) supplies the expected
			// type for lambdas, function groups, native &Function, and contextual null.
			// This is intentionally not restricted to simple identifiers: native callback
			// slots are commonly stored in globals and dispatch-table struct fields.
			if (GetType(bin.Left, scope) is DelegateTypeSymbol assigneeDelegate)
			{
				if (IsTargetTypedDelegateValue(bin.Right, scope))
				{
					CheckDelegateValue(bin.Right, assigneeDelegate, scope);
					_ = GetOrBindBinaryExpression(bin, scope, final: true, preboundRight);

					return;
				}
			}

			// 1. Evaluate the right-hand side first (reads and moves happen here)
			var contextualTarget = bin.Right is DefaultExpressionSyntax { TypeName: null } or MemberAccessExpressionSyntax
				? GetType(bin.Left, scope)
				: null;
			CheckRight(contextualTarget);

			// Plain delegate-value assignment still has nominal/category compatibility rules
			// even when no contextual conversion is involved. Native delegates are nominal,
			// and safe/native representations never convert implicitly.
			if (GetType(bin.Left, scope) is DelegateTypeSymbol assignmentDelegate)
			{
				if (RightType() is DelegateTypeSymbol assignedDelegate)
				{
					ReportDelegateConversionMismatch(bin.Right.Span, assignmentDelegate, assignedDelegate);
				}
			}

			// 2. Evaluate the left-hand side second (re-initialization happens here)
			if (bin.Left is IdentifierExpressionSyntax id)
			{
				var varSymbol = scope.Lookup(id.Name) as VariableSymbol
					?? context.ResolveGlobalReference(id.Name, out _);
				CaptureReceiverField(id, varSymbol);
				RecordGlobalPlace(id, varSymbol);

				if (varSymbol is not null)
				{
					// A reference's write capability comes from ref/refvar, not the
					// mutability of the local slot which stores its pointer.
					// Reference *rebinding* writes the pointer slot; assigning an
					// ordinary value through the reference writes the referent.
					// A writable `var ref T` or `global ref T` may rebind even
					// though it cannot mutate the referenced T.
					var rebindsReference = false;

					if (varSymbol.Type is PointerTypeSymbol)
					{
						rebindsReference = RightType() is PointerTypeSymbol
							|| bin.Right is BorrowExpressionSyntax;
					}

					// A local `refvar T` binding remains writable even when the
					// source declaration did not use the separate `var` keyword.
					// For `ref T`, only an explicitly mutable pointer slot (`var ref T`)
					// can be rebound; writes through `ref T` remain forbidden.
					bool isMutable;

					if (varSymbol.Type is PointerTypeSymbol pointerType)
					{
						isMutable = pointerType.IsMutable;

						if (!isMutable)
						{
							isMutable = rebindsReference && varSymbol.IsMutable;
						}
					}
					else
					{
						isMutable = varSymbol.IsMutable;
					}

					if (!isMutable)
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];

						if (IsReadOnlyForeachItem(id.Name))
						{
							var foreachMessage = $"The loop variable '{id.Name}' is read-only and cannot be reassigned inside the execution block.";
							context.Diagnostics.Report(
								currentFileContext,
								id.Span,
								foreachMessage,
								DiagnosticIds.ForeachReadOnlyAssignment);
						}
						else
						{
							var immutableMessage = $"Cannot assign to immutable variable '{id.Name}'";
							context.Diagnostics.Report(
								currentFileContext,
								id.Span,
								immutableMessage,
								DiagnosticIds.CannotAssignToImmutableVariable);
						}
					}

					CheckEnumIntMismatch(varSymbol.Type, RightType(), bin.Span);
				}
				else
				{
					ReportUndefinedIdentifier(id);
				}
			}
			else
			{
				Check(bin.Left, scope);

				// Reject writes only through an explicitly read-only access path.
				// A bare typed local (e.g. `Player p`) is not an explicit `val`:
				// its fields remain mutable under the existing v0.0.21 contract.
				// Copied slice capabilities remain out of scope for this check.
				if (IsReadOnlyAssignmentTarget(bin.Left, scope))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = "Cannot assign through a read-only reference or immutable access path.";
					context.Diagnostics.Report(
						currentFileContext,
						bin.Left.Span,
						message,
						DiagnosticIds.CannotAssignToImmutableVariable);
				}
			}
		}
		else
		{
			Check(bin.Left, scope);
			CheckRight();

			// Binary operator semantics are selected exactly once after both operands have
			// themselves been validated. The final descriptor is then reused by overload
			// resolution, tooling, and code generation.
			_ = GetOrBindBinaryExpression(bin, scope, final: true, preboundRight);

			// Statically-known invalid integer edges (zero divisor, signed MIN / -1,
			// out-of-domain shift count) are rejected before code generation by the shared
			// integer-edge classifier over that same canonical descriptor.
			ReportIntegerEdgeConstantFailure(bin, scope);
		}

		// Assignment is compiler-owned rather than overloadable, but it is still a
		// BinaryExpressionSyntax and therefore receives a canonical descriptor too.
		if (bin.Operator == "=")
		{
			var store = GetOrBindBinaryExpression(bin, scope, final: true, preboundRight);
			context.FactsWriter.ValueConversions.Remove(bin);

			if (preboundRight is null)
			{
				RecordAssignmentValueConversion(bin, store);
			}
		}
	}

	/// <summary>
	/// Validates a call expression, resolves its callee, and records the selected call for later passes.
	/// </summary>
	/// <remarks>
	/// Early exits preserve the original binding order once a stage fully handles or rejects the call.
	/// </remarks>
	private void CheckCallExpression(CallExpressionSyntax call, SymbolTable scope)
	{
		if (TryBindStringCall(call, scope))
			return;

		// §7.1 formatter-directed interpolation binds BEFORE ordinary overload resolution.
		// A formatter.Write with a single interpolated string argument is a sequence of
		// sink writes, never a materialized string passed to Write(string).
		if (TryBindFormatterInterpolation(call, scope))
			return;

		// First evaluate argument types at the call site. Lambda expressions and
		// function/method-group references have no type of their own: they are
		// deferred and target-typed once the callee is resolved.
		var argTypes = new List<TypeSymbol>();
		var deferredGroupArgs = new List<(ExpressionSyntax Arg, int Index)>();

		for (var argIndex = 0; argIndex < call.Arguments.Count; argIndex++)
		{
			var arg = call.Arguments[argIndex];
			if (arg is LambdaExpressionSyntax)
			{
				deferredGroupArgs.Add((arg, argIndex));
				argTypes.Add(OverloadResolver.DeferredCallableArgument);
				continue;
			}

			var isDeferredGroup = arg switch
			{
				IdentifierExpressionSyntax idArg =>
					!Calls.IsKnownVariable(idArg, scope) && Overloads.HasCandidates(idArg.Name),
				MemberAccessExpressionSyntax maArg => IsMethodGroupReference(maArg, scope),
				UnaryExpressionSyntax { Operator: "&" } addressArg => IsFunctionAddressOperand(addressArg.Operand, scope),
				_ => false,
			};
			if (isDeferredGroup)
			{
				deferredGroupArgs.Add((arg, argIndex));
				argTypes.Add(OverloadResolver.DeferredCallableArgument);
				continue;
			}

			Check(arg, scope);
			var argType = GetType(arg, scope);
			if (IsUnresolvedArgument(arg, argType))
			{
				argTypes.Add(OverloadResolver.UnresolvedArgument);
			}
			else
			{
				// Preserve legacy fallback behavior for non-binary expression families; only
				// canonical BinaryExpression binding uses the unresolved sentinel.
				argTypes.Add(argType ?? TypeSymbol.Int);
			}
		}

		// An argument with a final semantic error must not be disguised as a primitive just so
		// overload resolution can continue. Its own diagnostic is authoritative; suppress the
		// secondary "no overload" cascade for this call shape.
		if (argTypes.Any(type => ReferenceEquals(type, OverloadResolver.UnresolvedArgument)))
			return;

		// Canonical Base Formatter.Write participates in ordinary overload resolution so a
		// user-defined extension overload with the same name can win. Only a selected
		// signature-keyed builtin catalog entry binds the formatting pipeline below.

		// Synthesized compiler-owned ownership query: it has no user-declared overload.
		if (TryBindIsLiveQuery(call, scope, argTypes))
			return;

		FunctionSymbol? func = null;
		GenericFunctionInstantiator.GenericCandidate? inferredCandidate = null;
		var mismatch = DottedCallMismatch.None;
		string? mismatchOwnerName = null;

		// Callable value paths take precedence over direct function/function-group lookup.
		// This is required for both safe and native delegate variables that collide with
		// a function of the same source name.
		if (TryBindDelegateInvocation(call, scope, argTypes, deferredGroupArgs))
			return;

		if (call.TypeArguments.Count > 0)
		{
			if (!ResolveExplicitGenericCall(call, argTypes, scope, out func))
			{
				return;
			}
		}
		else
		{
			if (!ResolveInferredGenericCall(
				call,
				argTypes,
				scope,
				out inferredCandidate,
				out func,
				out mismatch,
				out mismatchOwnerName))
			{
				return;
			}
		}

		if (func is not null)
		{
			if (Formatting.TryBindFormatterCatalogCall(call, scope, func, argTypes, out var catalogOperation))
			{
				if (catalogOperation is not null)
				{
					context.FactsWriter.FormattingOperations[call] = catalogOperation;

					// Keep the resolved callable identity visible to editor tooling even though
					// the body is lowered as a formatting operation instead of a callable body.
					var catalogDefaults = CallDefaultQueries.Get(context.SemanticQueries, func, call.WrittenArgumentCount);
					var catalogArguments = catalogDefaults
						.Select(argument => argument.CreateExpression(call.ArgumentListSpan))
						.ToArray();
					context.PublishSelectedCall(call, func, catalogDefaults, catalogArguments, argTypes);
				}

				return;
			}
		}

		if (func is null)
		{
			ReportUnresolvedCall(
				call,
				scope,
				argTypes,
				mismatch,
				mismatchOwnerName,
				inferredCandidate);

			return;
		}

		ValidateSelectedCall(call, scope, func, argTypes, deferredGroupArgs);
	}

	/// <summary>
	/// Resolves a call with explicit type arguments through extension binding or template instantiation.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when validation should continue; <see langword="false"/> when the call was already handled or rejected.
	/// </returns>
	private bool ResolveExplicitGenericCall(
		CallExpressionSyntax call,
		IReadOnlyList<TypeSymbol> argTypes,
		SymbolTable scope,
		out FunctionSymbol? func)
	{
		func = null;

		// Explicit extension candidates are ranked before committing any specialization.
		if (TryResolveGenericExtensionMember(call, argTypes, scope, out func))
		{
			if (func is null)
			{
				return false;
			}
		}
		else
		{
			// A generic function template may declare trailing defaults (`where default A : ...`).
			// Fill them at the call site before monomorphizing; otherwise the instantiation indexes
			// past the supplied arguments and crashes instead of resolving the concrete signature.
			var writtenTypeArgs = call.TypeArguments.ToList();
			var templateName = Generics.ResolveFunctionTemplateName(call.FunctionName, scope);
			FunctionDeclarationSyntax? declaringTemplate = null;

			if (templateName is not null)
			{
				if (context.GenericFunctionTemplates.TryGetValue(templateName, out var genericTemplateDecl))
				{
					declaringTemplate = genericTemplateDecl;
				}
				else if (context.InterfaceFunctionTemplates.TryGetValue(templateName, out var interfaceTemplateDecl))
				{
					declaringTemplate = interfaceTemplateDecl;
				}
				else if (context.ProtocolFunctionTemplates.TryGetValue(templateName, out var protocolTemplateDecl))
				{
					declaringTemplate = protocolTemplateDecl;
				}
			}

			var resolvedWrittenTypeArgs = writtenTypeArgs
				.Select(context.ResolveType)
				.ToList();
			if (declaringTemplate is not null && resolvedWrittenTypeArgs.Count < declaringTemplate.GenericParameters.Count)
			{
				var definingUnit = context.RequireFunctionTemplateUnit(declaringTemplate);

				for (var i = resolvedWrittenTypeArgs.Count; i < declaringTemplate.GenericParameters.Count; i++)
				{
					var paramName = declaringTemplate.GenericParameters[i];
					if (declaringTemplate.GenericParameterDefaults.TryGetValue(paramName, out var defaultTypeName))
					{
						var resolvedPrefix = resolvedWrittenTypeArgs
							.OfType<TypeSymbol>()
							.ToArray();
						var defaultType = context.ResolveGenericDefaultType(
							declaringTemplate,
							declaringTemplate.GenericParameters,
							resolvedPrefix,
							defaultTypeName,
							definingUnit);
						if (defaultType is null)
							return false;

						resolvedWrittenTypeArgs.Add(defaultType);
					}
					else
					{
						var message = $"Generic parameter '{paramName}' does not have a default value and must be specified";
						context.Diagnostics.Report(
							context.FileContexts[context.CurrentUnit!],
							call.Span,
							message,
							DiagnosticIds.GenericParameterDoesNotHaveADefaultValueAndMustBeSpecified);

						return false;
					}
				}
			}

			// Open generic template binding must not materialize a concrete owner specialization.
			// `Result<T, E>(value)` inside `extension Result<T, E>` is valid template syntax, but
			// constructing a synthetic `Result<T,E>` runtime type here would enqueue bodies whose T/E
			// cease to exist after the template scope is popped. Defer the constructor target until the
			// enclosing owner is monomorphized with concrete arguments.
			var hasOpenTypeArgument = resolvedWrittenTypeArgs.Any(typeArgument =>
				typeArgument is not null && ContainsTypeParameter(typeArgument));
			var openOwner = hasOpenTypeArgument ? context.ResolveType(call.FunctionName) : null;
			if (IsOpenGenericConstructorOwner(openOwner))
				return false;

			// Reconstruct and resolve the struct/union instantiation name to check whether this is a generic constructor call.
			var structNameWithArgs = $"{call.FunctionName}<{string.Join(", ", writtenTypeArgs)}>";
			var resolvedType = context.ResolveType(structNameWithArgs);
			if (resolvedType is StructTypeSymbol or UnionTypeSymbol)
			{
				// This is a generic constructor call; use the fully qualified resolved type name for overload resolution.
				func = Overloads.Resolve(resolvedType.Name, argTypes, scope, call);
			}
			else if (templateName is not null)
			{
				if (context.GenericFunctionTemplates.TryGetValue(templateName, out var templateDecl))
				{
					// Fallback to standard generic function monomorphization. An open T/E/... argument is
					// deferred for the same reason as an open generic constructor above.
					var typeArgs = resolvedWrittenTypeArgs;
					if (typeArgs.Any(typeArgument => typeArgument is not null && ContainsTypeParameter(typeArgument)))
						return false;

					if (typeArgs.Count != templateDecl.GenericParameters.Count)
					{
						var message = $"Function '{call.FunctionName}' expects {templateDecl.GenericParameters.Count} type argument(s) but received {typeArgs.Count}";
						context.Diagnostics.Report(
							context.FileContexts[context.CurrentUnit!],
							call.Span,
							message,
							DiagnosticIds.FunctionExpectsArgumentSButReceived);

						return false;
					}

					if (typeArgs.All(static typeArgument => typeArgument is not null))
					{
						var concreteTypeArgs = typeArgs
							.Select(static typeArgument => typeArgument!)
							.ToList();

						if (context.InterfaceFunctionTemplates.ContainsKey(templateName))
						{
							func = Generics.InstantiateGenericInterfaceFunction(
								templateDecl,
								concreteTypeArgs,
								argTypes,
								templateName,
								call,
								scope);
						}
						else
						{
							func = ResolveExplicitGenericCandidate(
								call,
								templateDecl,
								concreteTypeArgs,
								templateName,
								argTypes,
								scope);
						}

						if (func is null)
							return false;
					}
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Resolves a call with omitted type arguments through ordinary, template, or extension dispatch.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when validation should continue; <see langword="false"/> when the call was already handled or rejected.
	/// </returns>
	private bool ResolveInferredGenericCall(
		CallExpressionSyntax call,
		IReadOnlyList<TypeSymbol> argTypes,
		SymbolTable scope,
		out GenericFunctionInstantiator.GenericCandidate? inferredCandidate,
		out FunctionSymbol? func,
		out DottedCallMismatch mismatch,
		out string? mismatchOwnerName)
	{
		inferredCandidate = null;
		func = null;
		mismatch = DottedCallMismatch.None;
		mismatchOwnerName = null;
		// A free generic candidate competes using its concrete defaults and conversion
		// ranks, without demanding its body until the common resolver selects it.
		inferredCandidate = TryInferTopLevelGenericFunction(call, argTypes, scope);
		func = Calls.ResolveOrdinaryCall(
			call,
			argTypes,
			scope,
			out mismatch,
			out mismatchOwnerName,
			out var ambiguousOverload,
			inferredCandidate?.Symbol);

		if (func is not null && ReferenceEquals(func, inferredCandidate?.Symbol))
		{
			context.Diagnostics.AddDiagnostics(inferredCandidate!.Diagnostics);
			func = Generics.CommitGenericFunction(inferredCandidate);

			if (func is null)
				return false;
		}

		// Two or more distinct applicable candidates were equally best: this is
		// ambiguity, not a missing overload. Reporting it before the generic/template
		// fallbacks keeps the defect precise and prevents a guessed binding.
		if (func is null && ambiguousOverload)
		{
			var message = $"Call to '{call.FunctionName}' is ambiguous between multiple overloads.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				call.ArgumentListSpan,
				message,
				DiagnosticIds.AmbiguousFunctionConversion);

			return false;
		}

		// No concrete overload matched: fall back to interface-parameterized dispatch
		// (implicit generic templates monomorphized with the concrete conforming arg types).
		if (func is null && Generics.ResolveInterfaceFunctionTemplateName(call.FunctionName, scope) is not null)
		{
			// The callee is an interface template: specific conformance/arg-count
			// diagnostics are reported inside. Return early so the generic
			// "no overload" message is not also emitted.
			func = Generics.TryResolveInterfaceCall(call, argTypes, scope);

			if (func is null)
				return false;
		}

		// No concrete overload matched: fall back to protocol-parameterized
		// dispatch (structural duck typing against the protocol's canonical
		// member tokens; monomorphized with the structurally conforming arg types).
		if (func is null && Generics.ResolveProtocolFunctionTemplateName(call.FunctionName, scope) is not null)
		{
			// The callee is a protocol template: specific structural-conformance/
			// arg-count diagnostics are reported inside. Return early so the
			// generic "no overload" message is not also emitted.
			func = Generics.TryResolveProtocolCall(call, argTypes, scope);

			if (func is null)
				return false;
		}

		// No concrete overload matched: the callee may name a generic extension
		// member whose type arguments were omitted. Resolving it here keeps the
		// arity/inference finding specific ("expects a type argument") instead of
		// the generic "no overload matches" mismatch. A template that reported an
		// arity/inference problem returns false, so the call is resolved as
		// unresolved and the generic overload message is suppressed.
		if (func is null)
		{
			if (TryResolveGenericExtensionMember(call, argTypes, scope, out func))
			{
				if (func is null)
				{
					return false;
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Reports why a call remained unresolved after ordinary and fallback binding.
	/// </summary>
	private void ReportUnresolvedCall(
		CallExpressionSyntax call,
		SymbolTable scope,
		IReadOnlyList<TypeSymbol> argTypes,
		DottedCallMismatch mismatch,
		string? mismatchOwnerName,
		GenericFunctionInstantiator.GenericCandidate? inferredCandidate)
	{
		// §11: omitted type arguments on a top-level generic function are inferred from the
		// argument types (spec: Generic Constraint Semantic Parity §10/§11). Substituted
		// constraints participate in applicability: a failing bound makes this candidate
		// non-applicable without poisoning a viable competing overload, and it becomes the
		// primary diagnostic only when nothing else resolves (§11.1).
		var inferredConstraintFailure = inferredCandidate?.Failure;

		// §7.2 Canonical formatting fallback: Console.Write/WriteLine(value) and
		// formatter.Write(value) with no applicable ordinary overload bind a
		// formatting operation (or the dedicated 'not formattable' diagnostic).
		// Formatting contexts take priority over the generic receiver/member
		// diagnostics below so Console.Write(someStruct) reports the formatting
		// finding, not CVL4084.
		if (TryBindFormattingFallback(call, scope, argTypes))
			return;

		// A dotted call that picked the wrong receiver form gets a dedicated
		// diagnostic so the fix ('call it through the type' / 'call it on a value')
		// is explicit instead of hidden behind a generic arity/type mismatch.
		if (mismatch != DottedCallMismatch.None)
		{
			if (ReportDottedCallMismatch(call, mismatch, mismatchOwnerName))
			{
				return;
			}
		}

		// A receiver the compiler cannot name at all is the finding, not its arguments.
		// Nothing behind the dot was ever a candidate, so an argument-mismatch report
		// here would read as a second independent defect and point the reader at the
		// wrong line. Reporting the receiver instead keeps the cascade out of the list.
		if (ReportUnresolvedCallReceiver(scope, call))
			return;

		// A receiver that names a real aggregate type but has no such member is a
		// member finding: the call site exists, the member does not. Continuing into
		// overload resolution would fabricate candidates and report an argument
		// mismatch against a member that was never declared.
		if (ReportMissingMemberOnKnownReceiver(call))
			return;

		// A bare callee that names a type is not a call: a Cvolo type is not
		// callable (construction is written as a struct initializer). Report the
		// type rather than fabricating a function overload mismatch.
		var isUnqualifiedName = !call.FunctionName.Contains('.', StringComparison.Ordinal);
		if (isUnqualifiedName)
		{
			var mangledName = context.GetMangledName(call.FunctionName, context.CurrentUnit?.NamespaceDeclaration?.Name);
			var resolvedCalleeType = context.ResolveType(mangledName) ?? context.ResolveType(call.FunctionName);
			if (resolvedCalleeType is StructTypeSymbol)
			{
				if (context.GenericParameterScopes.Count > 0)
					return;

				var message = $"Type '{call.FunctionName}' is not callable; construct it with a struct initializer.";
				context.Diagnostics.Report(
					context.FileContexts[context.CurrentUnit!],
					call.ArgumentListSpan,
					message,
					DiagnosticIds.TypeIsNotCallable);

				return;
			}
		}

		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		// §11.1: when the only reason no candidate resolved is a failed generic
		// constraint, that failure is the primary diagnostic — not a generic
		// "no overload" mismatch that hides the real defect.
		if (inferredConstraintFailure is { } constraintFailure)
		{
			if (constraintFailure.UnknownContract)
			{
				var message = $"Unknown contract '{constraintFailure.SubstitutedText}' in constraint for parameter '{constraintFailure.ParamName}'.";
				context.Diagnostics.Report(
					currentFileContext,
					call.ArgumentListSpan,
					message,
					DiagnosticIds.UnknownContractInConstraintForParameter);
			}
			else
			{
				var message = $"Type '{constraintFailure.TypeName}' does not satisfy required constraint '{constraintFailure.SubstitutedText}' for type parameter '{constraintFailure.ParamName}'.";
				context.Diagnostics.Report(
					currentFileContext,
					call.ArgumentListSpan,
					message,
					DiagnosticIds.TypeDoesNotSatisfyConstraintOfGenericParameter);
			}

			return;
		}

		if (inferredCandidate is { Diagnostics.Count: > 0 })
		{
			context.Diagnostics.AddDiagnostics(inferredCandidate.Diagnostics);

			return;
		}

		var argumentTypeNames = string.Join(", ", argTypes.Select(type => type.Name));

		if (context.GenericParameterScopes.Count > 0)
			return;

		var diagnosticId = call.FunctionName.Contains('.', StringComparison.Ordinal)
			? DiagnosticIds.NoOverloadOfFunctionMatchesArgumentTypes
			: DiagnosticIds.UnresolvedFunctionCall;
		var overloadMessage = $"No overload of function '{call.FunctionName}' matches argument types ({argumentTypeNames})";
		context.Diagnostics.Report(
			currentFileContext,
			call.ArgumentListSpan,
			overloadMessage,
			diagnosticId);

		return;
	}

	/// <summary>
	/// Binds omitted defaults and validates the selected call arguments, arity, and unsafe preconditions.
	/// </summary>
	private void ValidateSelectedCall(
		CallExpressionSyntax call,
		SymbolTable scope,
		FunctionSymbol func,
		IReadOnlyList<TypeSymbol> argTypes,
		IReadOnlyList<(ExpressionSyntax Arg, int Index)> deferredGroupArgs)
	{
		// Bind omitted values from the selected declaration, without modifying the
		// source occurrence. The generated expressions are a compatibility view for
		// existing validation and emission, not additional written operands.
		var omittedDefaults = CallDefaultQueries.Get(
			context.SemanticQueries,
			func,
			call.WrittenArgumentCount);
		var insertedArguments = omittedDefaults
			.Select(argument => argument.CreateExpression(call.ArgumentListSpan))
			.ToArray();
		IDisposable? defaultResolution = null;
		var defaultScope = scope;

		if (func.DeclaringUnit is { } declaringUnit)
		{
			defaultResolution = context.EnterResolutionEnvironment(declaringUnit);
			defaultScope = new SymbolTable(context.Globals);
		}

		try
		{
			foreach (var insertedArgument in insertedArguments)
			{
				Check(insertedArgument, defaultScope);
			}
		}
		finally
		{
			defaultResolution?.Dispose();
		}

		context.PublishSelectedCall(call, func, omittedDefaults, insertedArguments, argTypes);
		var effectiveArguments = context.GetEffectiveCallArguments(call);

		// Target-type any deferred lambda/group arguments against the callee's
		// parameter declarations (§4.2 contextual lambda typing, §22 group conversion).
		if (deferredGroupArgs.Count > 0)
		{
			var isExtensionForDeferred = IsExtensionForDeferredArgument(func);

			foreach (var (arg, argIndex) in deferredGroupArgs)
			{
				var paramIndex = isExtensionForDeferred ? argIndex + 1 : argIndex;
				if (paramIndex >= func.Parameters.Count)
					continue;

				var paramType = func.Parameters[paramIndex].Type;
				if (paramType is DelegateTypeSymbol delegateParamType)
				{
					CheckDelegateValue(arg, delegateParamType, scope);
				}
				else
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = "Lambda requires an expected delegate type; the corresponding parameter is not a delegate.";
					context.Diagnostics.Report(
						currentFileContext,
						arg.Span,
						message,
						DiagnosticIds.LambdaRequiresExpectedDelegateType);
				}
			}
		}

		// Caller-side unsafe invocation check (Memory & Safety spec §6.A): a raw 'unsafe fn'
		// (form A) must be invoked from an unsafe context. '[UnsafeBody]' functions expose a safe
		// API (form B) and are exempt, as are calls already inside an unsafe context.
		// Enforce CVL1009: Calling a raw 'unsafe function' from code that is not in an unsafe context
		// Note: [UnsafeBody] functions are encapsulated and exempt from this call-site restriction.
		if (RequiresNoAliasCallerContract(func))
		{
			// LLVM 'noalias' is a semantic promise, including possible accesses through
			// globals or escaped aliases. Merely comparing argument expressions does
			// not prove that promise. A caller must explicitly assume it in unsafe code.
			var message = $"Calling '{call.FunctionName}' with [NoAlias] reference parameters requires an unsafe context; the caller must guarantee LLVM noalias preconditions.";
			_validation.RequireUnsafe(
				context,
				call,
				UnsafeUsageKind.NoAliasContractCall,
				message,
				DiagnosticIds.NoAliasCallRequiresUnsafe);
		}

		if (func.SafetyTier == SafetyTier.Unsafe && !func.IsUnsafeBody)
		{
			var isNativeAbiCall = func.IsNativeAbi;
			var usageKind = isNativeAbiCall ? UnsafeUsageKind.NativeAbiCall : UnsafeUsageKind.RawUnsafeCall;
			var message = isNativeAbiCall
				? $"Calling native-ABI function '{call.FunctionName}' requires an unsafe context."
				: $"Calling a raw 'unsafe function' '{call.FunctionName}' from code that is not in an unsafe context.";
			var diagnosticId = isNativeAbiCall ? DiagnosticIds.NativeAbiFunctionCallRequiresUnsafe : DiagnosticIds.CallUnsafeFromSafe;
			_validation.RequireUnsafe(context, call, usageKind, message, diagnosticId);
		}

		var argCount = effectiveArguments.Count;
		var paramCount = func.Parameters.Count;
		var isVariadic = func.IsVariadic;

		// An associated function is receiverless, so argument positions map 1:1 onto the
		// declared parameters; only receiver-backed callables shift by the synthetic `this`.
		var isExtensionCall = !func.IsAssociated && HasImplicitThisParameter(func);
		var expectedParamCount = isExtensionCall ? paramCount - 1 : paramCount;
		var requiredParamCount = func.RequiredParameterCount;

		if (!isVariadic)
		{
			if (argCount < requiredParamCount || argCount > expectedParamCount)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var expectation = requiredParamCount == expectedParamCount
					? $"expects {expectedParamCount}"
					: $"expects between {requiredParamCount} and {expectedParamCount}";
				var message = $"Function '{call.FunctionName}' {expectation} arguments but received {argCount}";
				context.Diagnostics.Report(
					currentFileContext,
					call.ArgumentListSpan,
					message,
					DiagnosticIds.FunctionExpectsArgumentsButReceived);

				return;
			}
		}

		if (isVariadic && argCount < requiredParamCount)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Function '{call.FunctionName}' expects at least {requiredParamCount} arguments but received {argCount}";
			context.Diagnostics.Report(
				currentFileContext,
				call.ArgumentListSpan,
				message,
				DiagnosticIds.FunctionExpectsAtLeastArgumentsButReceived);

			return;
		}

		if (ShouldRecordNoAliasCall(func, isExtensionCall, isVariadic))
		{
			_validation.NoAlias.RecordCall(context, call, func, scope, _validation.EnclosingFunction);
		}

		if (!isVariadic)
		{
			for (var i = 0; i < effectiveArguments.Count; i++)
			{
				var paramIndex = isExtensionCall ? i + 1 : i;
				if (paramIndex >= func.Parameters.Count)
					break;

				CheckLargeUnionByValueArgument(effectiveArguments[i], func.Parameters[paramIndex].Type, scope);
			}
		}
	}

	/// <summary>
	/// Reports the diagnostic for a catch expression that has no valid try result shape.
	/// </summary>
	private void ReportCatchRequiresResult(CatchExpressionSyntax catcher)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = "The `catch` operator requires a valid left-hand expression or a `try` block yielding a `Result` shape.";
		context.Diagnostics.Report(currentFileContext, catcher.Span, message, DiagnosticIds.CatchRequiresResult);
	}

	/// <summary>
	/// Binds an identifier through lexical or global lookup and records its selected place.
	/// </summary>
	private void CheckIdentifierExpression(IdentifierExpressionSyntax id, SymbolTable scope)
	{
		var symbol = scope.Lookup(id.Name);
		RecordGlobalPlace(id, symbol as VariableSymbol);
		CaptureReceiverField(id, symbol as VariableSymbol);
		RecordLambdaCapture(id, symbol as VariableSymbol, scope);

		if (symbol is VariableSymbol { EnumVariant: { } lifted, Type: EnumTypeSymbol liftedEnum })
		{
			context.FactsWriter.EnumVariantIdentifiers[id] = (liftedEnum, lifted.Ordinal);
		}

		if (symbol is not null)
		{
			return;
		}

		var resolvedGlobal = context.ResolveGlobalReference(id.Name, out var ambiguousCandidates);
		RecordGlobalPlace(id, resolvedGlobal);

		if (ambiguousCandidates is not null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Reference to '{id.Name}' is ambiguous between '{string.Join("' and '", ambiguousCandidates)}'.";
			context.Diagnostics.Report(currentFileContext, id.Span, message, DiagnosticIds.AmbiguousGlobalReference);

			return;
		}

		if (resolvedGlobal is not null)
		{
			return;
		}

		ReportUndefinedIdentifier(id);
	}

	/// <summary>
	/// Reports an unresolved identifier, preferring the associated-function field diagnostic when it applies.
	/// </summary>
	private void ReportUndefinedIdentifier(IdentifierExpressionSyntax id)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (_validation.AssociatedInstanceFields?.Contains(id.Name) == true)
		{
			var message = $"Instance field '{id.Name}' cannot be accessed because the associated function has no receiver.";
			context.Diagnostics.Report(currentFileContext, id.Span, message, DiagnosticIds.InstanceFieldAccessedFromAssociatedFunction);
		}
		else
		{
			var message = $"Undefined variable '{id.Name}'";
			context.Diagnostics.Report(currentFileContext, id.Span, message, DiagnosticIds.UndefinedVariable);
		}
	}

	/// <summary>
	/// Determines whether an argument type must be treated as unresolved for overload suppression.
	/// </summary>
	private bool IsUnresolvedArgument(ExpressionSyntax argument, TypeSymbol? argumentType)
	{
		if (argumentType is not null)
		{
			return false;
		}

		if (argument is StructInitializationExpressionSyntax)
		{
			return true;
		}

		if (argument is BinaryExpressionSyntax binaryArgument)
		{
			if (!context.Facts.BinaryExpressions.TryGetValue(binaryArgument, out var binaryBinding))
			{
				return false;
			}

			return binaryBinding.State == BinaryBindingState.Error;
		}

		return false;
	}

	/// <summary>
	/// Determines whether the right operand is contextually typed by the delegate type of the assignment target.
	/// </summary>
	private bool IsTargetTypedDelegateValue(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is LambdaExpressionSyntax)
		{
			return true;
		}

		if (expression is IdentifierExpressionSyntax assignGroupId)
		{
			if (Calls.IsKnownVariable(assignGroupId, scope))
			{
				return false;
			}

			return Overloads.HasCandidates(assignGroupId.Name);
		}

		if (expression is MemberAccessExpressionSyntax assignGroupMa)
		{
			return IsMethodGroupReference(assignGroupMa, scope);
		}

		if (expression is UnaryExpressionSyntax { Operator: "&" } assignAddress)
		{
			return IsFunctionAddressOperand(assignAddress.Operand, scope);
		}

		return expression is NullLiteralExpressionSyntax;
	}

	/// <summary>
	/// Reports a safe/native delegate category mismatch or a distinct nominal delegate conversion.
	/// </summary>
	private void ReportDelegateConversionMismatch(
		TextSpan span,
		DelegateTypeSymbol assignmentDelegate,
		DelegateTypeSymbol assignedDelegate)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (assignmentDelegate.IsNative != assignedDelegate.IsNative)
		{
			var message = "Conversion between safe delegates and native delegates is not defined.";
			context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.SafeNativeDelegateConversion);
		}
		else if (assignmentDelegate.IsNative && !assignmentDelegate.Equals(assignedDelegate))
		{
			var message = $"Implicit conversion between distinct native delegate types '{assignedDelegate.Name}' and '{assignmentDelegate.Name}' is not allowed.";
			context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.InvalidFunctionConversion);
		}
		else if (!assignmentDelegate.IsNative && !assignmentDelegate.Equals(assignedDelegate))
		{
			var message = $"Implicit conversion between distinct safe delegate types '{assignedDelegate.Name}' and '{assignmentDelegate.Name}' is not allowed.";
			context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.NominalDelegateConversion);
		}
	}

	/// <summary>
	/// Records the accepted implicit conversion for a successful assignment binding.
	/// </summary>
	private void RecordAssignmentValueConversion(BinaryExpressionSyntax binary, ResolvedBinaryExpression store)
	{
		if (!store.IsSuccess)
		{
			return;
		}

		if (store.LeftType is not { } target)
		{
			return;
		}

		if (store.RightType is not { } source)
		{
			return;
		}

		if (NumericConversionSemantics.DescribeAcceptedConversion(source, target) is not { } conversion)
		{
			return;
		}

		if (!NumericConversionSemantics.IsImplicitConversionAllowed(target, source, binary.Right, context))
		{
			return;
		}

		context.FactsWriter.ValueConversions[binary] = conversion;
	}

	/// <summary>
	/// Determines whether the variable is the current read-only foreach loop item.
	/// </summary>
	private bool IsReadOnlyForeachItem(string name)
	{
		if (_validation.ReadOnlyForeachItems.Count == 0)
		{
			return false;
		}

		return _validation.ReadOnlyForeachItems.Peek().Contains(name);
	}

	/// <summary>
	/// Determines whether an assignment path is a read-only member or array-index access.
	/// </summary>
	private bool IsReadOnlyAssignmentTarget(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is IndexExpressionSyntax { Left: var indexedBase })
		{
			if (GetType(indexedBase, scope) is not ArrayTypeSymbol)
			{
				return false;
			}
		}
		else if (expression is not MemberAccessExpressionSyntax)
		{
			return false;
		}

		return IsExplicitReadOnlyPath(expression, scope);
	}

	/// <summary>
	/// Determines whether the callee owner names an open generic struct or union template.
	/// </summary>
	private bool IsOpenGenericConstructorOwner(TypeSymbol? owner)
	{
		if (owner is null)
		{
			return false;
		}

		if (context.GenericStructTemplates.ContainsKey(owner.Name))
		{
			return true;
		}

		return context.GenericUnionTemplates.ContainsKey(owner.Name);
	}

	/// <summary>
	/// Determines whether a callable declares an implicit receiver parameter.
	/// </summary>
	private static bool HasImplicitThisParameter(FunctionSymbol function)
	{
		if (function.IsInstanceExtension)
		{
			return true;
		}

		if (function.Parameters.Count == 0)
		{
			return false;
		}

		return function.Parameters[0].Name == "this";
	}

	/// <summary>
	/// Determines whether the deferred argument positions for a call are shifted by an implicit receiver.
	/// </summary>
	private static bool IsExtensionForDeferredArgument(FunctionSymbol function)
	{
		if (function.IsInstanceExtension)
		{
			return true;
		}

		if (function.CallableKind != CallableKind.Free)
		{
			return false;
		}

		return HasImplicitThisParameter(function);
	}

	/// <summary>
	/// Determines whether a selected callable requires the caller to satisfy the NoAlias contract.
	/// </summary>
	private static bool RequiresNoAliasCallerContract(FunctionSymbol function)
	{
		if (!function.RequiresNoAliasPrecondition)
		{
			return false;
		}

		if (function.SafetyTier != SafetyTier.Unsafe)
		{
			return true;
		}

		return function.IsUnsafeBody;
	}

	/// <summary>
	/// Determines whether a validated call must record its NoAlias precondition for the caller.
	/// </summary>
	private bool ShouldRecordNoAliasCall(FunctionSymbol function, bool isExtensionCall, bool isVariadic)
	{
		if (_validation.UnsafeDepth == 0)
		{
			return false;
		}

		if (isExtensionCall)
		{
			return false;
		}

		if (isVariadic)
		{
			return false;
		}

		return function.RequiresNoAliasPrecondition;
	}

	/// <summary>
	/// Validates an index expression and records the indexed storage place when known.
	/// </summary>
	private void CheckIndexExpression(IndexExpressionSyntax index, SymbolTable scope)
	{
		// Indexing is an expression container. Its children must be validated before any
		// surrounding expression is typed; otherwise a binary index such as a[i - 1]
		// can escape canonical binding and first reach LLVM codegen unbound.
		Check(index.Left, scope);
		Check(index.Index, scope);
		CheckRawPointerIndex(index, scope);
		context.FactsWriter.ArrayPlaces.Remove(index);
		context.FactsWriter.SlicePlaces.Remove(index);
		context.FactsWriter.RawPointerPlaces.Remove(index);
		context.FactsWriter.StringCharIndexes.Remove(index);
		var indexedType = GetType(index.Left, scope);
		var subscriptType = GetType(index.Index, scope);
		if (indexedType is ArrayTypeSymbol { Size: > 0 } array && subscriptType == TypeSymbol.Int)
		{
			context.FactsWriter.ArrayPlaces[index] = (array.Identity, array.ElementType.Identity, array.Size);

			return;
		}

		if (subscriptType is null || !TypeSymbol.IsIntegerType(subscriptType))
		{
			return;
		}

		if (indexedType is SliceTypeSymbol slice)
		{
			if (IsCharsView(index.Left))
			{
				if (subscriptType.Equals(TypeSymbol.Int))
				{
					context.FactsWriter.StringCharIndexes[index] = TypeSymbol.Int.Identity;
				}

				return;
			}

			context.FactsWriter.SlicePlaces[index] = (slice.Identity, slice.ElementType.Identity, subscriptType.Identity);

			return;
		}

		if (indexedType is RawPointerTypeSymbol pointer)
		{
			if (_validation.UnsafeDepth == 0)
			{
				return;
			}

			if (!RawPointerPointeeIsIndexable(pointer.ElementType))
			{
				return;
			}

			context.FactsWriter.RawPointerPlaces[index] = (pointer.Identity, pointer.ElementType.Identity, subscriptType.Identity);
		}
	}

	/// <summary>
	/// Determines whether the expression selects the character view of a string.
	/// </summary>
	private bool IsCharsView(ExpressionSyntax expression)
	{
		if (expression is not MemberAccessExpressionSyntax viewMember)
		{
			return false;
		}

		if (!context.Facts.StringViews.TryGetValue(viewMember, out var charView))
		{
			return false;
		}

		return charView.Kind == Semantics.StringViewKind.Chars;
	}

	/// <summary>
	/// Validates a heap array allocation size and records its unsafe usage.
	/// </summary>
	private void CheckHeapArrayAllocationExpression(HeapArrayAllocationExpressionSyntax heapArr, SymbolTable scope)
	{
		Check(heapArr.CountExpression, scope);
		_validation.RecordUnsafeUsage(UnsafeUsageKind.HeapAllocation);

		if (GetType(heapArr.CountExpression, scope) is { } heapCountTy && !heapCountTy.Equals(TypeSymbol.Int))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Heap array allocation size must be an integer.";
			context.Diagnostics.Report(
				currentFileContext,
				heapArr.CountExpression.Span,
				message,
				DiagnosticIds.HeapArrayAllocationSizeMustBeAnInteger);
		}
	}

	/// <summary>
	/// Records the expected element type and validates each element of an array initializer.
	/// </summary>
	private void CheckArrayInitializerExpression(
		ArrayInitializationExpressionSyntax arrInit,
		SymbolTable scope,
		TypeSymbol? expectedType)
	{
		if (expectedType is ArrayTypeSymbol expectedArray)
		{
			context.BoundArrayInitializerTypes[arrInit] = expectedArray;
		}
		else
		{
			context.BoundArrayInitializerTypes.Remove(arrInit);
		}

		foreach (var element in arrInit.Elements)
		{
			Check(element, scope);
		}
	}

	/// <summary>
	/// Validates an array replication expression and its count type.
	/// </summary>
	private void CheckArrayReplicationExpression(ArrayReplicationExpressionSyntax arrRepl, SymbolTable scope)
	{
		Check(arrRepl.Value, scope);
		Check(arrRepl.Count, scope);

		if (GetType(arrRepl.Count, scope) is { } countTy && !countTy.Equals(TypeSymbol.Int))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Array replication count must be an integer.";
			context.Diagnostics.Report(
				currentFileContext,
				arrRepl.Count.Span,
				message,
				DiagnosticIds.ArrayReplicationCountMustBeAnInteger);
		}
	}

	/// <summary>
	/// Assigns the expected struct type to a parenthesized initializer and validates its slots.
	/// </summary>
	private void CheckParenthesizedStructInitializerExpression(
		ParenthesizedStructInitializerExpressionSyntax parenStruct,
		SymbolTable scope,
		TypeSymbol? expectedType)
	{
		// The field slots inside aggregate literals set this during their own validation.
		// Other contexts (such as an explicitly typed local) supply the target type here.
		parenStruct.ResolvedStructTypeName ??= expectedType?.Name;
		CheckParenthesizedStructInitialization(parenStruct, scope);
	}

	/// <summary>
	/// Determines whether the operator spelling is a parenthesized cast type name.
	/// </summary>
	private static bool IsCastOperatorSpelling(string spelling)
	{
		if (spelling.Length < 3)
		{
			return false;
		}

		if (spelling[0] != '(')
		{
			return false;
		}

		return spelling[^1] == ')';
	}

	/// <summary>
	/// Validates a sizeof or alignof query and records its constant layout result.
	/// </summary>
	private void ValidateLayoutQuery(ExpressionSyntax node, string typeName, bool wantAlignment)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var queryName = wantAlignment ? "alignof" : "sizeof";
		var diagnosticId = wantAlignment ? DiagnosticIds.AlignofInvalidTypeError : DiagnosticIds.SizeofInvalidTypeError;
		var type = context.ResolveType(typeName);
		if (type is null)
		{
			var message = $"Unknown type '{typeName}' in {queryName} expression.";
			context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);

			return;
		}

		if (type.Equals(TypeSymbol.Void))
		{
			var message = $"{queryName} cannot be applied to 'void'.";
			context.Diagnostics.Report(currentFileContext, node.Span, message, DiagnosticIds.LayoutQueryOnVoid);

			return;
		}

		var result = ConstantExpressionEvaluator.EvaluateLayout(node, context, type);
		if (result is ConstantDependent)
			return;

		if (result is IntegerConstant integer)
		{
			context.FactsWriter.LayoutConstants[node] = (long)integer.Value;

			return;
		}

		var incompleteMessage = $"Type '{typeName}' has no concrete runtime layout and cannot be used with {queryName}.";
		context.Diagnostics.Report(
			currentFileContext,
			node.Span,
			incompleteMessage,
			DiagnosticIds.LayoutQueryIncompleteType);
	}

	/// <summary>
	/// Validates an offsetof expression and reports the failing member path when no layout exists.
	/// </summary>
	private void ValidateOffsetof(OffsetofExpressionSyntax node)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var type = context.ResolveType(node.TypeName);
		if (type is null)
		{
			var message = $"Unknown type '{node.TypeName}' in offsetof expression.";
			context.Diagnostics.Report(currentFileContext, node.Span, message, DiagnosticIds.OffsetofInvalidTargetError);

			return;
		}

		if (type.Equals(TypeSymbol.Void) || type is ProtocolTypeSymbol or InterfaceTypeSymbol or EnumTypeSymbol)
		{
			var message = $"Type '{node.TypeName}' does not have addressable stored members.";
			context.Diagnostics.Report(currentFileContext, node.Span, message, DiagnosticIds.OffsetofInvalidTargetError);

			return;
		}

		var result = ConstantExpressionEvaluator.EvaluateLayout(node, context, type);
		if (result is ConstantDependent)
			return;

		if (result is IntegerConstant integer)
		{
			context.FactsWriter.LayoutConstants[node] = (long)integer.Value;

			return;
		}

		// Only the diagnostic path inspects individual member segments. The
		// value comes exclusively from the complete checked offset query.
		var current = type;

		foreach (var member in node.Members)
		{
			if (current is UnionTypeSymbol { IsUnsafe: false })
			{
				var safeUnionMessage = "offsetof cannot address a variant of a safe union.";
				context.Diagnostics.Report(currentFileContext, member.Span, safeUnionMessage, DiagnosticIds.OffsetofSafeUnionVariant);

				return;
			}

			var step = context.LayoutService.TryGetFieldOffset(current, [member.Name]);
			var next = ResolveStoredMemberType(current, member.Name);
			if (step is null || next is null)
			{
				var missingMemberMessage = $"Type '{current.Name}' does not contain a stored member named '{member.Name}'.";
				context.Diagnostics.Report(
					currentFileContext,
					member.Span,
					missingMemberMessage,
					DiagnosticIds.OffsetofMissingMember);

				return;
			}

			current = next;
		}

		var incompleteMessage = $"Type '{node.TypeName}' has no concrete runtime layout for the selected offsetof path.";
		context.Diagnostics.Report(
			currentFileContext,
			node.Span,
			incompleteMessage,
			DiagnosticIds.LayoutQueryIncompleteType);
	}

	/// <summary>
	/// Resolves the stored member type of a struct or union for offsetof path reporting.
	/// </summary>
	private static TypeSymbol? ResolveStoredMemberType(TypeSymbol type, string name)
	{
		return type switch
		{
			StructTypeSymbol structType => structType.FindField(name)?.Type,
			UnionTypeSymbol unionType => unionType.FindField(name)?.Type,
			_ => null
		};
	}

	/// <summary>
	/// Tests semantic dependence without imposing a depth limit on a
	/// finite concrete storage graph. Open applications are recognized
	/// before projecting their members, so this walk cannot demand an
	/// expanding specialization. The binder's separate demand budget
	/// still bounds actual generic instantiation.
	/// </summary>
	internal static bool ContainsTypeParameter(TypeSymbol type)
	{
		var visited = new HashSet<TypeIdentity>();
		var pending = new Stack<TypeSymbol>();
		pending.Push(type);

		while (pending.TryPop(out var current))
		{
			if (current.Identity.IsDependent || current.OpenApplication is not null || current is TypeParameterSymbol)
				return true;

			if (!visited.Add(current.Identity))
				continue;

			switch (current)
			{
				case StructTypeSymbol structure:
					foreach (var field in structure.Fields)
					{
						pending.Push(field.Type);
					}

					break;

				case UnionTypeSymbol union:
					foreach (var field in union.Fields)
					{
						pending.Push(field.Type);
					}

					break;

				case ArrayTypeSymbol array:
					pending.Push(array.ElementType);
					break;

				case SliceTypeSymbol slice:
					pending.Push(slice.ElementType);
					break;

				case PointerTypeSymbol reference:
					pending.Push(reference.ReferencedType);
					break;

				case RawPointerTypeSymbol pointer:
					pending.Push(pointer.ElementType);
					break;

				case DelegateTypeSymbol callable:
					pending.Push(callable.ReturnType);

					foreach (var parameter in callable.Parameters)
					{
						pending.Push(parameter.Type);
					}

					break;
			}
		}

		return false;
	}

	/// <summary>
	/// Binds a call through a delegate-typed value path before direct function lookup.
	/// </summary>
	private bool TryBindDelegateInvocation(
		CallExpressionSyntax call,
		SymbolTable scope,
		IReadOnlyList<TypeSymbol> argumentTypes,
		IReadOnlyList<(ExpressionSyntax Arg, int Index)> deferredGroupArgs)
	{
		if (!Calls.TryResolveDelegateInvocation(call, scope, out var delegateType, out var global) || delegateType is null)
			return false;

		var calleeName = call.FunctionName;
		var separator = calleeName.IndexOf('.', StringComparison.Ordinal);
		if (separator > 0)
		{
			calleeName = calleeName[..separator];
		}

		if (scope.Lookup(calleeName) is VariableSymbol calleeVariable && !calleeVariable.IsGlobal)
		{
			RecordLambdaCapture(new IdentifierExpressionSyntax(call.Span, calleeName), calleeVariable, scope);
		}

		context.PublishSelectedDelegateCall(call, delegateType, argumentTypes, global);

		// Delegate calls do not pass through ordinary function overload resolution, so validate
		// their argument shape explicitly. Reuse the ordinary signature compatibility rules to
		// preserve integer-width/reference conversions and contextual native-delegate null.
		var parameterTypes = delegateType.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();
		if (Overloads.CompareSignature(parameterTypes, argumentTypes, isVariadic: false) < 0)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var actual = string.Join(", ", argumentTypes.Select(type => type.Name));
			var message = $"Delegate '{delegateType.Name}' cannot be invoked with argument types ({actual}).";
			context.Diagnostics.Report(
				currentFileContext,
				call.ArgumentListSpan,
				message,
				DiagnosticIds.DelegateCannotBeInvokedWithArgumentTypes);
		}

		if (delegateType.IsNative)
		{
			var message = $"Invoking native delegate '{delegateType.Name}' requires an unsafe context.";
			_validation.RequireUnsafe(
				context,
				call,
				UnsafeUsageKind.NativeDelegateInvocation,
				message,
				DiagnosticIds.NativeDelegateInvokeRequiresUnsafe);
		}

		foreach (var (arg, argIndex) in deferredGroupArgs)
		{
			if (argIndex >= delegateType.Parameters.Count)
				continue;

			if (delegateType.Parameters[argIndex].Type is DelegateTypeSymbol parameterDelegate)
			{
				CheckDelegateValue(arg, parameterDelegate, scope);
			}
			else
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = "Callable expression requires a delegate-typed parameter at this argument position.";
				context.Diagnostics.Report(
					currentFileContext,
					arg.Span,
					message,
					DiagnosticIds.LambdaRequiresExpectedDelegateType);
			}
		}

		return true;
	}

	/// <summary>
	/// Binds the compiler-owned zero-argument operations on immutable string values.
	/// Receiver storage is resolved through ordinary lexical lookup; a user extension
	/// with the same spelling remains available on non-string receivers.
	/// </summary>
	private bool TryBindStringCall(CallExpressionSyntax call, SymbolTable scope)
	{
		if (call.Arguments.Count != 0 || call.TypeArguments.Count != 0)
		{
			return false;
		}

		var separator = call.FunctionName.LastIndexOf('.');
		if (separator <= 0)
		{
			return false;
		}

		var receiverName = call.FunctionName[..separator];
		var memberName = call.FunctionName[(separator + 1)..];

		if (receiverName.Contains('.'))
		{
			return false;
		}

		var receiver = scope.Lookup(receiverName) as VariableSymbol;
		if (receiver is null || receiver.IsGlobal)
		{
			return false;
		}

		if (!receiver.Type.Equals(TypeSymbol.String))
		{
			return false;
		}

		Semantics.StringCallBinding binding;

		switch (memberName)
		{
			case "Clone":
				binding = new Semantics.StringCallBinding(Semantics.StringCallOperation.Clone, TypeSymbol.String);
				break;

			case "AsCString":
				var asCStringMessage = "Extracting a native C string pointer requires an unsafe context.";
				_validation.RequireUnsafe(
					context,
					call,
					UnsafeUsageKind.StringPointerExtraction,
					asCStringMessage,
					DiagnosticIds.StringPointerExtractionRequiresUnsafe);
				binding = new Semantics.StringCallBinding(
					Semantics.StringCallOperation.AsCString,
					new RawPointerTypeSymbol(TypeSymbol.NChar));
				break;

			case "AsUtf8Pointer":
				var asUtf8Message = "Extracting a native UTF-8 pointer requires an unsafe context.";
				_validation.RequireUnsafe(
					context,
					call,
					UnsafeUsageKind.StringPointerExtraction,
					asUtf8Message,
					DiagnosticIds.StringPointerExtractionRequiresUnsafe);
				binding = new Semantics.StringCallBinding(
					Semantics.StringCallOperation.AsUtf8Pointer,
					new RawPointerTypeSymbol(TypeSymbol.Byte));
				break;

			case "TryAsCString":
				var tryAsCStringMessage = "Fallible native C string extraction requires an unsafe context.";
				_validation.RequireUnsafe(
					context,
					call,
					UnsafeUsageKind.StringPointerExtraction,
					tryAsCStringMessage,
					DiagnosticIds.StringPointerExtractionRequiresUnsafe);

				if (context.ResolveType("Result<nchar*, CStringError>") is not { } resultType)
				{
					return false;
				}

				binding = new Semantics.StringCallBinding(Semantics.StringCallOperation.TryAsCString, resultType);
				break;

			default:
				return false;
		}

		context.FactsWriter.StringCalls[call] = binding;

		return true;
	}

	/// <summary>
	/// Binds an interpolated string operation when the formatter pipeline accepts it.
	/// </summary>
	private void CheckStringInterpolation(InterpolatedStringExpressionSyntax interpolation, SymbolTable scope)
	{
		if (Formatting.TryBindStringInterpolation(interpolation, scope, out var operation))
		{
			context.FactsWriter.StringInterpolations[interpolation] = operation;
		}
	}

	/// <summary>
	/// Binds formatter-directed interpolation for a call before ordinary overload resolution.
	/// </summary>
	private bool TryBindFormatterInterpolation(CallExpressionSyntax call, SymbolTable scope)
	{
		if (call.Arguments.Count != 1)
			return false;

		if (call.Arguments[0] is not InterpolatedStringExpressionSyntax)
			return false;

		if (!Formatting.TryGetFormatterReceiver(call, scope, out var receiver))
			return false;

		if (receiver is null)
			return false;

		if (!Formatting.HasCatalogFormatterWriteOverload(receiver, "string"))
			return false;

		context.FactsWriter.FormatterReceivers[call] = receiver;

		if (Formatting.TryBindFormatterInterpolation(call, scope, out var operation))
		{
			context.FactsWriter.FormatterInterpolations[call] = operation;
		}

		// Handled either way: an empty interpolation binds a zero-segment operation, and a failed
		// expression segment already received the dedicated diagnostic. The call must not fall
		// through to ordinary Write(string) resolution.
		return true;
	}

	/// <summary>
	/// Binds the synthesized compiler-owned <c>array.IsLive(index)</c> query. It is intentionally
	/// not a user extension or overload: the receiver must be a local fixed array and the single
	/// argument an integer index. The ownership analyzer consumes the same binding for flow proof.
	/// </summary>
	private bool TryBindIsLiveQuery(CallExpressionSyntax call, SymbolTable scope, IReadOnlyList<TypeSymbol> argTypes)
	{
		const string memberSuffix = ".IsLive";

		if (!call.FunctionName.EndsWith(memberSuffix, StringComparison.Ordinal))
			return false;

		var receiverName = call.FunctionName[..^memberSuffix.Length];
		if (receiverName.Length == 0 || receiverName.Contains('.'))
			return false;

		var receiverSymbol = scope.Lookup(receiverName) as VariableSymbol
			?? context.ResolveGlobalReference(receiverName, out _) as VariableSymbol;
		if (receiverSymbol is null)
			return false;

		// IsLive is a compiler-owned operation on tracked resource arrays only. Other receivers
		// (including scalars and non-resource arrays) must remain available to ordinary user
		// methods instead of being intercepted by this intrinsic.
		if (receiverSymbol.Type is not ArrayTypeSymbol arrayType)
		{
			return false;
		}

		if (!OwnershipTypeFacts.NeedsDestruction(arrayType.ElementType, context))
		{
			return false;
		}

		// A declared user extension with this spelling owns ordinary resolution.
		// The compiler intrinsic is bound only when no user extension claims it.
		if (context.GetExtensionMethodCandidates(arrayType, context.CurrentUnit, "IsLive").Count > 0)
			return false;

		// Runtime element flags exist only for directly owned local fixed arrays. Globals,
		// reference aliases, and pointer receivers have no frame-local flag storage and must
		// fail closed instead of producing an unbacked proof.
		if (IsInvalidIsLiveReceiver(receiverSymbol))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"IsLive requires a directly owned local fixed array receiver, but '{receiverName}' is not one.";
			context.Diagnostics.Report(
				currentFileContext,
				call.ArgumentListSpan,
				message,
				DiagnosticIds.InvalidIsLiveQuery);

			return true;
		}

		if (call.Arguments.Count != 1 || argTypes.Count != 1 || !TypeSymbol.IsIntegerType(argTypes[0]))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"IsLive expects exactly one integer index for array '{receiverName}'.";
			context.Diagnostics.Report(
				currentFileContext,
				call.ArgumentListSpan,
				message,
				DiagnosticIds.InvalidIsLiveQuery);

			return true;
		}

		// A proof is only meaningful for an index whose canonical identity is stable. Calls,
		// increments, and other effectful expressions can differ between query and use.
		if (MovePathBuilder.GetStableIndexKey(call.Arguments[0]) is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"IsLive index for array '{receiverName}' must be a stable local, field, or literal index.";
			context.Diagnostics.Report(
				currentFileContext,
				call.ArgumentListSpan,
				message,
				DiagnosticIds.InvalidIsLiveQuery);

			return true;
		}

		var indexKey = MovePathBuilder.GetStableIndexKey(call.Arguments[0])!;
		var receiverPlace = new MovePath(receiverName).Canonical;
		var slotPlace = receiverPlace;

		if (MovePathBuilder.TryGetConstantIndex(call.Arguments[0], out var constantIndex))
		{
			slotPlace = receiverPlace.Append(PlaceProjection.FixedIndex(constantIndex, arrayType.ElementType.Identity));
		}

		var slot = new IndexedSlotIdentity(receiverPlace, slotPlace, indexKey, 0, arrayType.Size);
		context.FactsWriter.IsLiveQueries[call] = new IsLiveQuery(receiverName, call.Arguments[0], call.Span)
		{
			IntrinsicIdentity = IsLiveIntrinsicContract.Identity,
			IndexKey = indexKey,
			DependencyVersion = 0,
			ReceiverPlace = receiverPlace,
			SlotIdentity = slot
		};
		context.FactsWriter.Calls[call] = new FunctionSymbol($"$IsLive${receiverName}", TypeSymbol.Bool, []);

		return true;
	}

	/// <summary>
	/// Determines whether the receiver is unsuitable for the IsLive intrinsic's direct ownership proof.
	/// </summary>
	private static bool IsInvalidIsLiveReceiver(VariableSymbol receiver)
	{
		if (receiver.IsGlobal)
		{
			return true;
		}

		if (receiver.Type is PointerTypeSymbol)
		{
			return true;
		}

		if (!receiver.IsMutable && receiver.Origin != OriginKind.Parameter)
		{
			return true;
		}

		if (receiver.IsMoved)
		{
			return true;
		}

		return receiver.Origin is not (OriginKind.Local or OriginKind.Parameter);
	}

	/// <summary>
	/// §7.2 fallback hook at the head of the 'no overload' block: when ordinary resolution found no
	/// applicable overload for a formatting-context call, bind the canonical formatting operation.
	/// Returns whether the call was fully handled (bound, or reported "not formattable").
	/// </summary>
	private bool TryBindFormattingFallback(CallExpressionSyntax call, SymbolTable scope, IReadOnlyList<TypeSymbol> argTypes)
	{
		if (call.Arguments.Count != 1 || argTypes.Count == 0)
			return false;

		if (!Formatting.TryClassifyContext(call, scope, out var kind))
			return false;

		var argumentType = argTypes[0];
		if (ReferenceEquals(argumentType, OverloadResolver.DeferredCallableArgument))
		{
			return false;
		}

		if (ReferenceEquals(argumentType, OverloadResolver.UnresolvedArgument))
		{
			return false;
		}

		var operation = Formatting.TryBind(argumentType, scope);
		if (operation is null)
		{
			Formatting.ReportTypeIsNotFormattable(call, argumentType, call.ArgumentListSpan);

			return true;
		}

		context.FactsWriter.FormattingOperations[call] = operation with { Context = kind };

		return true;
	}

	/// <summary>
	/// Reports the dedicated diagnostic for a dotted call that used the wrong receiver form, and
	/// returns whether one was reported. A leading-dot associated function is receiverless, so it
	/// can only be reached through its owner type; a receiver-backed method is the mirror image.
	/// </summary>
	/// <param name="ownerName">
	/// Owner type resolved for the mismatched call, preferred over the receiver text so a
	/// value-receiver call still names the type the associated function belongs to.
	/// </param>
	private bool ReportDottedCallMismatch(CallExpressionSyntax call, DottedCallMismatch mismatch, string? ownerName)
	{
		var lastDot = LastTopLevelDotIndex(call.FunctionName);
		if (lastDot <= 0 || lastDot == call.FunctionName.Length - 1)
			return false;

		var writtenOwner = call.FunctionName[..lastDot];
		var memberName = call.FunctionName[(lastDot + 1)..];
		var qualifiedOwner = $"{ownerName ?? writtenOwner}.{memberName}";

		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		switch (mismatch)
		{
			case DottedCallMismatch.AssociatedCalledThroughValue:
				var associatedMessage = $"Associated function `{qualifiedOwner}` must be called through the type.";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					associatedMessage,
					DiagnosticIds.AssociatedFunctionCalledThroughValue);

				return true;

			case DottedCallMismatch.InstanceCalledThroughType:
				var instanceMessage = $"'{memberName}' is an instance method of '{ownerName ?? writtenOwner}' and must be called on a value, not through the type.";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					instanceMessage,
					DiagnosticIds.InstanceExtensionCalledThroughType);

				return true;

			default:
				return false;
		}
	}

	/// <summary>
	/// Reports a dotted call whose receiver names neither a type nor a value, and returns whether one
	/// was reported. The member name behind an unresolvable receiver cannot be resolved, matched, or
	/// argued about, so continuing into overload resolution produces an argument-mismatch diagnostic
	/// against candidates that were never candidates. The receiver is the finding; the stable
	/// catalog entry for "this type name is not a type" is reused so no new identifier is minted.
	/// </summary>
	private bool ReportUnresolvedCallReceiver(SymbolTable scope, CallExpressionSyntax call)
	{
		var lastDot = LastTopLevelDotIndex(call.FunctionName);
		if (lastDot <= 0 || lastDot == call.FunctionName.Length - 1)
			return false;

		var receiver = call.FunctionName[..lastDot];

		// A receiver the type namespace can name is a type, and the ordinary member path reports
		// whatever is actually wrong with the member.
		if (context.ResolveType(receiver) is not null)
			return false;

		// A receiver that names a namespace is not missing either: `Console.Write()` is a namespace
		// member that does not exist, not a type that does not exist. Reporting it as an unknown type
		// would blame the wrong thing and change an established diagnostic for a common mistake.
		if (NamesNamespace(receiver))
			return false;

		// Any segment naming a value makes the receiver a value chain (`this.field`, `a.b.c`).
		// Its members are found by instance lookup, so a failure there is a different finding.
		if (IsValueReceiverChain(receiver, scope))
		{
			return false;
		}

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"Unknown type '{receiver}' in call to '{call.FunctionName}'";
		context.Diagnostics.Report(
			currentFileContext,
			call.ArgumentListSpan,
			message,
			DiagnosticIds.UnknownTypeInExpression);

		return true;
	}

	/// <summary>
	/// Determines whether any dotted receiver segment names a scope or global value.
	/// </summary>
	private bool IsValueReceiverChain(string receiver, SymbolTable scope)
	{
		foreach (var segment in receiver.Split('.'))
		{
			if (segment is "self" or "this")
			{
				return true;
			}

			if (scope.Lookup(segment) is VariableSymbol)
			{
				return true;
			}

			if (context.ResolveGlobalReference(segment, out _) is VariableSymbol)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Reports a dotted call whose receiver names a real struct or union type that has no such member,
	/// and returns whether one was reported. Overload resolution has already failed at this point, so
	/// the member genuinely does not exist rather than merely being called the wrong way. Reporting the
	/// member keeps the finding on the line that names it instead of emitting an argument-mismatch
	/// against a fabricated candidate set. Existing catalog entries are reused for the two aggregate
	/// kinds, so no new identifier is minted.
	/// </summary>
	private bool ReportMissingMemberOnKnownReceiver(CallExpressionSyntax call)
	{
		var lastDot = LastTopLevelDotIndex(call.FunctionName);
		if (lastDot <= 0 || lastDot == call.FunctionName.Length - 1)
			return false;

		var receiver = call.FunctionName[..lastDot];
		var memberName = call.FunctionName[(lastDot + 1)..];

		// A namespace-qualified receiver (e.g. `System.Console.Write`) is not a type name; a
		// type-qualified receiver (e.g. `Outer.Inner.Method`) is not this finding either.
		if (NamesNamespace(receiver))
			return false;

		if (context.ResolveType(receiver) is not TypeSymbol owner || owner is not (StructTypeSymbol or UnionTypeSymbol))
			return false;

		// A member that exists in any callable table is not missing; it simply did not match these
		// arguments, which the ordinary overload diagnostic already explains.
		if (HasCallableMember(memberName))
			return false;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var isUnion = owner is UnionTypeSymbol;
		var noun = isUnion ? "variant" : "field";
		var message = $"Type '{owner.Name}' does not contain {noun} '{memberName}'";
		context.Diagnostics.Report(
			currentFileContext,
			call.ArgumentListSpan,
			message,
			isUnion ? DiagnosticIds.UnionDoesNotContainVariant : DiagnosticIds.StructDoesNotContainField);

		return true;
	}

	/// <summary>
	/// Determines whether any callable with the given leaf name is known to the compiler in any receiver form.
	/// Deliberately over-inclusive: a false positive only suppresses a missing-member report, whereas
	/// a false negative would replace a legitimate overload diagnostic with the wrong finding.
	/// </summary>
	private bool HasCallableMember(string memberName)
	{
		// <summary>
		// Returns whether any key has the requested leaf name after its last dot.
		// </summary>
		static bool HasLeaf(IEnumerable<string> keys, string leaf)
		{
			foreach (var key in keys)
			{
				var lastDot = key.LastIndexOf('.');
				var keyLeaf = lastDot < 0 ? key : key[(lastDot + 1)..];
				if (string.Equals(keyLeaf, leaf, StringComparison.Ordinal))
					return true;
			}

			return false;
		}

		if (HasLeaf(context.OverloadedFunctions.Keys, memberName))
		{
			return true;
		}

		if (HasLeaf(context.AssociatedFunctions.Keys, memberName))
		{
			return true;
		}

		if (HasLeaf(context.GenericFunctionTemplates.Keys, memberName))
		{
			return true;
		}

		var templateNames = context.GenericExtensionMethodTemplates.Keys
			.Select(key => key.LookupName);
		if (HasLeaf(templateNames, memberName))
		{
			return true;
		}

		if (HasLeaf(context.InterfaceFunctionTemplates.Keys, memberName))
		{
			return true;
		}

		return HasLeaf(context.ProtocolFunctionTemplates.Keys, memberName);
	}

	/// <summary>
	/// Determines whether <paramref name="receiver"/> names a namespace rather than a type, either as
	/// written, through one of the file's active imports, or through a namespace alias. Uses the
	/// compiler's own symbol tables, so it agrees with what completion offers at the same position.
	/// </summary>
	private bool NamesNamespace(string receiver)
	{
		// 'using Native = OpenGL.Native;' makes the alias spelling itself name a namespace, so
		// Native.Callback(...) is a qualified value path and never a type-prefix diagnostic.
		if (context.GetNamespaceAliases(context.CurrentUnit).ContainsKey(receiver))
			return true;

		if (IsNamespaceName(receiver))
			return true;

		foreach (var active in context.GetActiveUsings(context.CurrentUnit))
		{
			if (IsNamespaceName(active + "." + receiver))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Determines whether the candidate is a declared namespace or a prefix of any declared symbol path.
	/// </summary>
	private bool IsNamespaceName(string candidate)
	{
		if (context.DeclaredNamespaces.Contains(candidate))
		{
			return true;
		}

		var prefix = candidate + ".";
		if (HasNamespacePrefix(context.OverloadedFunctions.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.AssociatedFunctions.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.GenericFunctionTemplates.Keys, prefix))
		{
			return true;
		}

		if (HasExtensionTemplatePrefix(prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.InterfaceFunctionTemplates.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.ProtocolFunctionTemplates.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.StructTypes.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.UnionTypes.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.EnumTypes.Keys, prefix))
		{
			return true;
		}

		if (HasNamespacePrefix(context.InterfaceTypes.Keys, prefix))
		{
			return true;
		}

		return HasNamespacePrefix(context.ProtocolTypes.Keys, prefix);
	}

	/// <summary>
	/// Determines whether any key starts with the qualified namespace prefix.
	/// </summary>
	private static bool HasNamespacePrefix(IEnumerable<string> keys, string prefix)
	{
		foreach (var key in keys)
		{
			if (key.StartsWith(prefix, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Determines whether any generic extension template lookup name starts with the namespace prefix.
	/// </summary>
	private bool HasExtensionTemplatePrefix(string prefix)
	{
		foreach (var templateKey in context.GenericExtensionMethodTemplates.Keys)
		{
			if (templateKey.LookupName.StartsWith(prefix, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Finds the last '.' of a dotted call path that is not nested inside generic argument brackets, so a
	/// generic owner written as <c>Result&lt;int, Ns.MyError&gt;.Ok</c> keeps its inner qualified type names.
	/// </summary>
	private static int LastTopLevelDotIndex(string name)
	{
		var genericDepth = 0;
		var lastTopLevelDot = -1;

		for (var i = 0; i < name.Length; i++)
		{
			switch (name[i])
			{
				case '<':
					genericDepth++;
					break;
				case '>':
					if (genericDepth > 0)
					{
						genericDepth--;
					}

					break;
				case '.' when genericDepth == 0:
					lastTopLevelDot = i;
					break;
			}
		}

		return lastTopLevelDot;
	}

	/// <summary>
	/// Instantiates a generic extension member reached through its owner, such as
	/// <c>Layout.FromType&lt;MyStruct&gt;()</c>, <c>Pair&lt;int, Error&gt;.Ok(42)</c>, or
	/// <c>block.Scale&lt;int&gt;(3)</c>. The owner is resolved semantically, never assembled by string
	/// concatenation, and the type arguments are substituted into the signature before any overload
	/// validation runs; the resulting candidate is then an ordinary associated or instance symbol in the
	/// owner's overload table. A value receiver selects the receiver-backed form, a type receiver the
	/// receiverless one, matching the language's dispatch rule.
	/// </summary>
	/// <returns>
	/// Null when the callee is not a generic extension member, so the caller keeps its other generic-call
	/// paths. False when the callee was recognized but no concrete candidate should be materialized
	/// (invalid arguments, or an open TypeParameterSymbol argument while binding a template). True when
	/// a concrete candidate was registered and the call should be resolved again.
	/// </returns>
	private bool TryResolveGenericExtensionMember(
		CallExpressionSyntax call,
		IReadOnlyList<TypeSymbol> argTypes,
		SymbolTable scope,
		out FunctionSymbol? selected)
	{
		selected = null;
		var didSplitReceiver = Overloads.TrySplitDottedReceiver(
			call.FunctionName,
			scope,
			out var receiverIsValue,
			out var receiverType,
			out var memberName);
		if (!didSplitReceiver)
			return false;

		TypeSymbol? ownerType;

		if (receiverIsValue)
		{
			ownerType = receiverType;

			if (ownerType is PointerTypeSymbol receiverPointer)
			{
				ownerType = receiverPointer.ReferencedType;
			}

			if (ownerType is null)
				return true;
		}
		else
		{
			if (!context.TrySplitTypeQualifiedName(call.FunctionName, context.CurrentUnit, out var ownerTypeName, out _))
			{
				return false;
			}

			if (!context.TryResolveTypeByLookupName(ownerTypeName, context.CurrentUnit, out ownerType))
			{
				return false;
			}
		}

		// A value receiver can only reach a receiver-backed member, and a type receiver only a
		// receiverless one; the wrong form is reported by the ordinary resolution that follows.
		var templates = context.GetGenericExtensionMethodTemplates(ownerType, context.CurrentUnit, memberName)
			.Where(template => template.Method.IsAssociated != receiverIsValue)
			.ToList();
		if (templates.Count == 0)
			return false;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var eligible = templates
			.Where(template => call.TypeArguments.Count <= template.Method.GenericParameters.Count)
			.ToList();
		if (eligible.Count == 0)
		{
			var expected = templates.Min(template => template.Method.GenericParameters.Count);
			var expectedArgs = expected == 1 ? "argument" : "arguments";
			var message = $"Function '{call.FunctionName}' expects {expected} type {expectedArgs} but received {call.TypeArguments.Count}";
			context.Diagnostics.Report(
				currentFileContext,
				call.Span,
				message,
				DiagnosticIds.FunctionExpectsTypeButReceived);

			return true;
		}

		var explicitArgs = new List<TypeSymbol>(call.TypeArguments.Count);

		foreach (var writtenTypeArg in call.TypeArguments)
		{
			if (context.ResolveType(writtenTypeArg) is not TypeSymbol resolvedTypeArg)
			{
				var message = $"Unknown type '{writtenTypeArg}' in type argument list of '{call.FunctionName}'";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.UnknownTypeInTypeArgumentListOf);

				return true;
			}

			explicitArgs.Add(resolvedTypeArg);
		}

		var preparedArguments = new List<(GenericExtensionMethodTemplate Template, List<TypeSymbol> TypeArguments, GenericArgumentOrigin[] Origins)>();
		var hasOpenArguments = explicitArgs.Any(ContainsTypeParameter);

		foreach (var template in eligible)
		{
			var method = template.Method;
			var genericParams = method.GenericParameters.ToList();
			var inferred = new TypeSymbol?[genericParams.Count];
			var defaulted = new bool[genericParams.Count];

			for (var index = 0; index < explicitArgs.Count; index++)
			{
				inferred[index] = explicitArgs[index];
			}

			var compatible = true;
			var writtenCount = Math.Min(method.Parameters.Count, argTypes.Count);

			if (explicitArgs.Count < genericParams.Count)
			{
				var explicitSlots = Enumerable.Range(0, explicitArgs.Count).ToArray();

				for (var index = 0; index < writtenCount; index++)
				{
					var didInfer = Resolution.GenericTypeInference.TryInfer(
						method.Parameters[index].Type,
						argTypes[index],
						genericParams,
						inferred,
						explicitSlots);
					if (!didInfer)
					{
						compatible = false;
						break;
					}
				}
			}

			if (!compatible)
				continue;

			var definingUnit = context.RequireFunctionTemplateUnit(method);

			for (var index = 0; index < inferred.Length; index++)
			{
				if (inferred[index] is not null)
					continue;

				if (!method.GenericParameterDefaults.TryGetValue(genericParams[index], out var defaultTypeName))
				{
					compatible = false;
					break;
				}

				var resolvedPrefix = inferred
					.Take(index)
					.OfType<TypeSymbol>()
					.ToArray();
				inferred[index] = context.ResolveGenericDefaultType(
					method,
					method.GenericParameters,
					resolvedPrefix,
					defaultTypeName,
					definingUnit);

				if (inferred[index] is null)
				{
					compatible = false;
					break;
				}

				defaulted[index] = true;
			}

			if (!compatible)
				continue;

			var typeArgs = inferred
				.Select(static type => type!)
				.ToList();
			if (typeArgs.Any(ContainsTypeParameter))
			{
				hasOpenArguments = true;
				continue;
			}

			var origins = new GenericArgumentOrigin[typeArgs.Count];

			for (var index = 0; index < origins.Length; index++)
			{
				if (index < explicitArgs.Count)
				{
					origins[index] = GenericArgumentOrigin.Explicit;
				}
				else
				{
					origins[index] = defaulted[index]
						? GenericArgumentOrigin.Defaulted
						: GenericArgumentOrigin.Inferred;
				}
			}

			preparedArguments.Add((template, typeArgs, origins));
		}

		// Template binding is not monomorphization. `Layout.FromType<T>()` inside an open generic
		// declaration may be checked while T is a TypeParameterSymbol, but registering a synthetic
		// `FromType<T>` declaration would enqueue its body for validation after the generic scope has
		// been popped. That poisoned the validation queue with false CVL2103/CVL2104 diagnostics from
		// `sizeof<T>()` / `alignof<T>()`. Keep the call deferred until a concrete call-site supplies
		// concrete type arguments; generic-scope validation intentionally suppresses the unresolved
		// concrete-overload diagnostic for that open call.
		if (hasOpenArguments)
			return true;

		var candidates = preparedArguments
			.Select(entry => Generics.PrepareGenericExtensionMethod(
				entry.Template,
				entry.TypeArguments,
				call,
				scope,
				entry.Origins,
				call.WrittenArgumentCount))
			.ToList();
		var symbols = candidates
			.Select(candidate => candidate.Symbol)
			.OfType<FunctionSymbol>()
			.ToList();
		var winner = Overloads.SelectExplicitExtensionCandidate(call, argTypes, scope, ownerType, symbols, out var ambiguous);
		if (winner is null)
		{
			if (ambiguous)
			{
				var message = $"Call to '{call.FunctionName}' is ambiguous between multiple overloads.";
				context.Diagnostics.Report(
					currentFileContext,
					call.ArgumentListSpan,
					message,
					DiagnosticIds.AmbiguousFunctionConversion);
			}
			else if (symbols.Count == 0)
			{
				var failed = candidates.FirstOrDefault(candidate =>
					candidate.Diagnostics.Count > 0 || candidate.Failure is not null);
				if (failed is not null)
				{
					if (failed.Failure is { } failure)
					{
						context.ReportConstraintFailure(failure, failed.Unit, failed.Template.Method.Span);
					}

					context.Diagnostics.AddDiagnostics(failed.Diagnostics);
				}
				else if (candidates.Count == 0)
				{
					var expected = eligible.Min(template => template.Method.GenericParameters.Count);
					var expectedArgs = expected == 1 ? "argument" : "arguments";
					var message = $"Function '{call.FunctionName}' expects {expected} type {expectedArgs} but received {call.TypeArguments.Count}";
					context.Diagnostics.Report(
						currentFileContext,
						call.Span,
						message,
						DiagnosticIds.FunctionExpectsTypeButReceived);
				}
				else
				{
					var message = $"Cannot resolve the signature of '{call.FunctionName}' for the given type arguments";
					context.Diagnostics.Report(
						currentFileContext,
						call.Span,
						message,
						DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);
				}
			}
			else
			{
				var message = $"Cannot resolve the signature of '{call.FunctionName}' for the given type arguments";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);
			}

			return true;
		}

		var chosen = candidates.Single(candidate => ReferenceEquals(candidate.Symbol, winner));
		context.Diagnostics.AddDiagnostics(chosen.Diagnostics);
		selected = Generics.CommitGenericExtensionMethod(chosen);

		return true;
	}

	/// <summary>
	/// Ranks an explicitly selected generic declaration against the written call shape.
	/// A failed candidate cannot demand its body or fall back to an ordinary declaration.
	/// </summary>
	private FunctionSymbol? ResolveExplicitGenericCandidate(
		CallExpressionSyntax call,
		FunctionDeclarationSyntax declaration,
		IReadOnlyList<TypeSymbol> typeArguments,
		string templateName,
		IReadOnlyList<TypeSymbol> argumentTypes,
		SymbolTable scope)
	{
		var origins = typeArguments
			.Select((_, index) => index < call.TypeArguments.Count
				? GenericArgumentOrigin.Explicit
				: GenericArgumentOrigin.Defaulted)
			.ToArray();
		var candidate = Generics.PrepareGenericFunction(
			declaration,
			typeArguments,
			templateName,
			call,
			scope,
			origins,
			call.WrittenArgumentCount);
		if (candidate.Failure is { } failure)
		{
			context.ReportConstraintFailure(failure, candidate.Unit, declaration.Span);

			return null;
		}

		context.Diagnostics.AddDiagnostics(candidate.Diagnostics);

		if (candidate.Symbol is not { } symbol)
			return null;

		var writtenCount = call.WrittenArgumentCount;
		if (!symbol.IsApplicableWithDeclaredArgumentCount(writtenCount))
		{
			var required = symbol.RequiredParameterCount;
			var total = symbol.TotalDeclaredParameterCount;
			var expectation = required == total ? $"expects {total}" : $"expects between {required} and {total}";
			var message = $"Function '{call.FunctionName}' {expectation} arguments but received {writtenCount}";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				call.ArgumentListSpan,
				message,
				DiagnosticIds.FunctionExpectsArgumentsButReceived);

			return null;
		}

		if (Overloads.SelectBestCandidate([symbol], argumentTypes, writtenCount, call, out _) is null)
		{
			var writtenNames = argumentTypes
				.Take(writtenCount)
				.Select(type => type.Name);
			var signature = string.Join(", ", writtenNames);
			var message = $"No overload of function '{call.FunctionName}' matches argument types ({signature})";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				call.ArgumentListSpan,
				message,
				DiagnosticIds.NoOverloadOfFunctionMatchesArgumentTypes);

			return null;
		}

		return Generics.CommitGenericFunction(candidate);
	}

	/// <summary>
	/// Applies omitted-argument type inference to a top-level generic function call
	/// (spec: Generic Constraint Semantic Parity §10/§11). Type arguments are unified positionally
	/// from the concrete argument types; the substituted constraints are evaluated without
	/// reporting. A satisfied candidate is instantiated and returned; a failed candidate is
	/// non-applicable (the failure is surfaced as the primary diagnostic only when nothing else
	/// resolves); an uninferrable signature — composed parameter types, wrapped refs without a
	/// pointer argument, conflicting or unfillable positions — falls through to ordinary
	/// no-overload reporting.
	/// </summary>
	private GenericFunctionInstantiator.GenericCandidate? TryInferTopLevelGenericFunction(
		CallExpressionSyntax call,
		IReadOnlyList<TypeSymbol> argTypes,
		SymbolTable scope)
	{
		var templateName = Generics.ResolveFunctionTemplateName(call.FunctionName, scope);
		if (templateName is null)
		{
			return null;
		}

		if (!context.GenericFunctionTemplates.TryGetValue(templateName, out var templateDecl))
		{
			return null;
		}

		if (context.InterfaceFunctionTemplates.ContainsKey(templateName))
		{
			return null;
		}

		var requiredCount = 0;

		foreach (var parameter in templateDecl.Parameters)
		{
			if (parameter.DefaultValue is not null)
				break;

			requiredCount++;
		}

		var writtenCount = Math.Min(call.WrittenArgumentCount, argTypes.Count);
		if (writtenCount < requiredCount || writtenCount > templateDecl.Parameters.Count)
			return null;

		var writtenTypes = argTypes
			.Take(writtenCount)
			.ToList();
		var genericParams = templateDecl.GenericParameters.ToList();
		var inferred = new TypeSymbol?[genericParams.Count];

		for (var i = 0; i < writtenCount; i++)
		{
			// Structural unification covers wrapped, nested and constructed parameter shapes.
			// A non-inferential slot still participates in effective-signature conversion ranking,
			// and an omitted ordinary value default never supplies generic inference evidence.
			var didInfer = Resolution.GenericTypeInference.TryInfer(
				templateDecl.Parameters[i].Type,
				writtenTypes[i],
				genericParams,
				inferred);
			if (!didInfer)
				return null;
		}

		var defaulted = new bool[inferred.Length];

		for (var i = 0; i < inferred.Length; i++)
		{
			if (inferred[i] is not null)
				continue;

			if (!templateDecl.GenericParameterDefaults.TryGetValue(genericParams[i], out var defaultTypeName))
				return null;

			var definingUnit = context.RequireFunctionTemplateUnit(templateDecl);
			var resolvedPrefix = inferred
				.Take(i)
				.OfType<TypeSymbol>()
				.ToArray();
			inferred[i] = context.ResolveGenericDefaultType(
				templateDecl,
				templateDecl.GenericParameters,
				resolvedPrefix,
				defaultTypeName,
				definingUnit);

			if (inferred[i] is null)
				return null;

			defaulted[i] = true;
		}

		var origins = new GenericArgumentOrigin[inferred.Length];

		for (var i = 0; i < inferred.Length; i++)
		{
			origins[i] = defaulted[i] ? GenericArgumentOrigin.Defaulted : GenericArgumentOrigin.Inferred;
		}

		var typeArgs = inferred
			.Select(static type => type!)
			.ToList();
		if (typeArgs.Any(ContainsTypeParameter))
			return null;

		return Generics.PrepareGenericFunction(templateDecl, typeArgs, templateName, call, scope, origins, call.WrittenArgumentCount);
	}

	/// <summary>
	/// Validates member access and returns the resolved semantic member type when available.
	/// </summary>
	/// <param name="expr">
	/// The member access expression.
	/// </param>
	/// <param name="scope">
	/// The scope the expression is evaluated in.
	/// </param>
	/// <param name="expectedType">
	/// The surrounding target type, consulted only for the context-typed <c>Option.None</c> form.
	/// </param>
	private TypeSymbol? CheckMemberAccessExpression(MemberAccessExpressionSyntax expr, SymbolTable scope, TypeSymbol? expectedType = null)
	{
		context.FactsWriter.EnumVariants.Remove(expr);
		context.FactsWriter.EnumMetadata.Remove(expr);
		context.FactsWriter.ReceiverFields.Remove(expr);
		context.FactsWriter.FieldPlaces.Remove(expr);
		context.FactsWriter.UnionPlaces.Remove(expr);
		context.FactsWriter.RawUnionPlaces.Remove(expr);
		context.FactsWriter.GlobalPlaces.Remove(expr);
		context.FactsWriter.SliceLengths.Remove(expr);
		context.FactsWriter.StringViews.Remove(expr);

		// Context-typed `Option.None`. The bare `Option` template has no payload type of its own, so
		// the surrounding target type is the only thing that can supply `T`. Like the enum path below,
		// the receiver is a *type name* here, so this must resolve before the receiver is checked as a
		// value expression or `Option` would be reported as an undefined variable.
		if (TryResolveOptionTemplateReceiver(expr) is { } optionTemplate)
		{
			return ResolveTargetTypedOptionNone(expr, optionTemplate, expectedType);
		}

		// Namespace-qualified global access: Ns.Sub.Member. Resolved before the receiver is
		// checked as an expression so 'Math' is not reported as an undefined variable.
		if (TryResolveNamespaceGlobal(expr, scope, out var globalSymbol) && globalSymbol is not null)
		{
			RecordGlobalPlace(expr, globalSymbol);

			return globalSymbol.Type;
		}

		// Enum scoped-variant access: EnumName.Variant (optionally namespaced). The
		// receiver is a *type name*, not a value expression — resolve it before the
		// scope lookup so the receiver is not reported as an undefined variable.
		if (TryResolveEnumVariantReceiver(expr) is { } enumType)
		{
			var variant = enumType.FindVariant(expr.MemberName);
			if (variant is null)
			{
				// Enum metaprogramming constants (spec §5): Min, Max, Count are
				// compile-time integers; Values is a read-only slice of the enum.
				if (expr.MemberName is "Min" or "Max" or "Count")
				{
					context.FactsWriter.EnumMetadata[expr] = (enumType, expr.MemberName);
					return TypeSymbol.Int;
				}

				if (expr.MemberName == "Values")
				{
					context.FactsWriter.EnumMetadata[expr] = (enumType, expr.MemberName);
					return new SliceTypeSymbol(enumType);
				}

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Enum '{enumType.Name}' does not contain variant '{expr.MemberName}'";
				context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.EnumDoesNotContainVariant);

				return null;
			}

			var ordinal = Array.IndexOf(enumType.Variants.ToArray(), variant);
			if (ordinal >= 0)
			{
				context.FactsWriter.EnumVariants[expr] = (enumType, ordinal);
			}

			return enumType;
		}

		// GetType already validates a member receiver and records its selected
		// field. Checking it again doubles the recursive walk at every
		// projection in a nested path.
		if (expr.Expression is not MemberAccessExpressionSyntax)
		{
			Check(expr.Expression, scope);
		}

		var leftType = GetType(expr.Expression, scope);
		if (leftType is null)
			return null;

		if (IsCharsLength(expr))
		{
			context.FactsWriter.SliceLengths[expr] = TypeSymbol.String.Identity;

			return TypeSymbol.Int;
		}

		if (leftType is SliceTypeSymbol slice && expr.MemberName == "Length")
		{
			context.FactsWriter.SliceLengths[expr] = slice.Identity;
		}

		if (leftType.Equals(TypeSymbol.String) && expr.MemberName is "Bytes" or "NChars" or "Chars")
		{
			var kind = expr.MemberName switch
			{
				"NChars" => Semantics.StringViewKind.NChars,
				"Chars" => Semantics.StringViewKind.Chars,
				_ => Semantics.StringViewKind.Bytes
			};
			var element = kind switch
			{
				Semantics.StringViewKind.NChars => TypeSymbol.NChar,
				Semantics.StringViewKind.Chars => TypeSymbol.Char,
				_ => TypeSymbol.Byte
			};
			var binding = new Semantics.StringViewBinding(kind, context.GetSliceType(element));
			context.FactsWriter.StringViews[expr] = binding;

			return binding.ViewType;
		}

		if (leftType.Equals(TypeSymbol.String) && expr.MemberName == "Length")
		{
			context.FactsWriter.SliceLengths[expr] = TypeSymbol.String.Identity;

			return TypeSymbol.Int;
		}

		if (leftType is PointerTypeSymbol pointerType)
		{
			leftType = pointerType.ReferencedType;
		}

		if (leftType.Name.EndsWith("[]") && expr.MemberName == "Length")
		{
			return TypeSymbol.Int;
		}

		if (leftType is EnumTypeSymbol)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{leftType.Name}' is an enum; only scoped variant access ('{leftType.Name}.VariantName') is allowed.";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.TypeIsAnEnumOnlyScopedVariantAccessVariantNameIsAllowed);

			return null;
		}

		if (leftType is UnionTypeSymbol unionType)
		{
			// Raw-union projection is a reinterpretation operation. Validate it here, after
			// ordinary member/namespace resolution has already produced the receiver type.
			// Do not re-run GetType(expr.Expression): namespace-qualified expressions are not
			// value receivers and a second generic lookup would spuriously diagnose their root
			// namespace (for example `System`) as an undefined variable.
			if (unionType.IsUnsafe)
			{
				var message = $"Accessing field '{expr.MemberName}' of raw unsafe union '{unionType.Name}' requires an unsafe context.";
				_validation.RequireUnsafe(
					context,
					expr,
					UnsafeUsageKind.UnsafeUnionAccess,
					message,
					DiagnosticIds.UnsafeUnionAccessRequiresUnsafe);
			}

			var variantField = unionType.FindField(expr.MemberName);
			if (variantField is null)
			{
				if (context.TryFindInvalidAggregateMember(unionType.Name, expr.MemberName, isUnion: true, out _))
					return null;

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Union '{unionType.Name}' does not contain variant '{expr.MemberName}'";
				context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.UnionDoesNotContainVariant);

				return null;
			}

			if (IsInaccessibleMember(variantField.Visibility, variantField.Type, unionType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Member '{expr.MemberName}' on type '{unionType.Name}' is inaccessible due to its visibility level.";
				context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.InaccessibleMember);

				return variantField.Type;
			}

			if (!unionType.IsNpoEligible && !variantField.IsVoidVariant)
			{
				var ordinal = Array.IndexOf(unionType.Fields.ToArray(), variantField);
				if (ordinal >= 0)
				{
					var places = unionType.IsUnsafe ? context.FactsWriter.RawUnionPlaces : context.FactsWriter.UnionPlaces;
					places[expr] = (unionType.Identity, variantField.Type.Identity, ordinal);
				}
			}

			return variantField.Type;
		}

		if (leftType is not StructTypeSymbol structType)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{leftType.Name}' is not a struct or union; cannot access member '{expr.MemberName}'";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.TypeIsNotAStructOrUnionCannotAccessMember);

			return null;
		}

		var field = structType.FindField(expr.MemberName);
		if (field is null)
		{
			if (context.TryFindInvalidAggregateMember(structType.Name, expr.MemberName, isUnion: false, out _))
				return null;

			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Struct '{structType.Name}' does not contain field '{expr.MemberName}'";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.StructDoesNotContainField);

			return null;
		}

		if (IsInaccessibleMember(field.Visibility, field.Type, structType))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Member '{expr.MemberName}' on type '{structType.Name}' is inaccessible due to its visibility level.";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.InaccessibleMember);
		}
		else
		{
			var ordinal = structType.Fields.IndexOf(field);
			if (ordinal >= 0)
			{
				var selected = (structType.Identity, field.Type.Identity, ordinal);
				context.FactsWriter.FieldPlaces[expr] = selected;

				if (IsReceiverFieldAccess(expr, structType, scope))
				{
					context.FactsWriter.ReceiverFields[expr] = selected;
				}
			}
		}

		return field.Type;
	}

	/// <summary>
	/// Determines whether the member access is the Length query of a string character view.
	/// </summary>
	private bool IsCharsLength(MemberAccessExpressionSyntax expr)
	{
		if (expr.MemberName != "Length")
		{
			return false;
		}

		if (expr.Expression is not MemberAccessExpressionSyntax charsMember)
		{
			return false;
		}

		if (!context.Facts.StringViews.TryGetValue(charsMember, out var charsView))
		{
			return false;
		}

		return charsView.Kind == Semantics.StringViewKind.Chars;
	}

	/// <summary>
	/// Determines whether the member is inaccessible under the current visibility and unbound rules.
	/// </summary>
	private bool IsInaccessibleMember(Visibility visibility, TypeSymbol memberType, TypeSymbol ownerType)
	{
		if (context.LegacyVisibility)
		{
			return false;
		}

		if (VisibilityChecker.IsAccessible(visibility, context.CurrentUnit, GetDeclaringUnit(ownerType)))
		{
			return false;
		}

		if (_validation.InUnbound && memberType is PointerTypeSymbol)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Determines whether the member access reads a field through the current receiver and struct type.
	/// </summary>
	private bool IsReceiverFieldAccess(MemberAccessExpressionSyntax expr, StructTypeSymbol structType, SymbolTable scope)
	{
		if (context.Facts.ReceiverFields.ContainsKey(expr.Expression))
		{
			return true;
		}

		if (expr.Expression is not IdentifierExpressionSyntax { Name: "this" })
		{
			return false;
		}

		if (scope.Lookup("this") is not VariableSymbol { Type: PointerTypeSymbol receiver })
		{
			return false;
		}

		return receiver.ReferencedType.Equals(structType);
	}

	/// <summary>
	/// Records the field selected by lexical binding, including writes that
	/// bypass the ordinary identifier-expression validation path.
	/// </summary>
	private void RecordGlobalPlace(ExpressionSyntax syntax, VariableSymbol? symbol)
	{
		context.FactsWriter.GlobalPlaces.Remove(syntax);

		if (symbol is { IsGlobal: true })
		{
			context.FactsWriter.GlobalPlaces[syntax] = symbol;
		}
	}

	/// <summary>
	/// Records the receiver-relative field selected for an identifier binding.
	/// </summary>
	private void CaptureReceiverField(IdentifierExpressionSyntax syntax, VariableSymbol? symbol)
	{
		context.FactsWriter.ReceiverFields.Remove(syntax);

		if (symbol?.ReceiverField is { } field)
		{
			context.FactsWriter.ReceiverFields[syntax] = field;
		}
	}

	/// <summary>
	/// Determines whether the member access is a namespace-qualified reference to a global variable
	/// (<c>Ns.Sub.Member</c>) and returns the resolved symbol. Only identifier chains are treated as
	/// namespace paths; value receivers such as struct fields and unions fall through.
	/// </summary>
	private bool TryResolveNamespaceGlobal(MemberAccessExpressionSyntax expr, SymbolTable? scope, out VariableSymbol? globalSymbol)
	{
		globalSymbol = null;

		if (expr.Expression is not (IdentifierExpressionSyntax or MemberAccessExpressionSyntax))
			return false;

		var segments = new List<string>();
		var current = expr.Expression;

		while (current is MemberAccessExpressionSyntax memberAccess)
		{
			if (memberAccess.Expression is not (IdentifierExpressionSyntax or MemberAccessExpressionSyntax))
				return false;

			segments.Add(memberAccess.MemberName);
			current = memberAccess.Expression;
		}

		if (current is not IdentifierExpressionSyntax leaf)
			return false;

		segments.Add(leaf.Name);
		segments.Reverse();

		globalSymbol = context.ResolveQualifiedGlobal(string.Join(".", segments), expr.MemberName, scope);

		return globalSymbol is not null;
	}

	/// <summary>
	/// Finds the compilation unit that declares a semantic type, including instantiated generic templates.
	/// </summary>
	private CompilationUnitSyntax? GetDeclaringUnit(TypeSymbol type)
	{
		foreach (var name in ExpandTemplateNames(type))
		{
			if (context.SymbolUnits.TryGetValue(name, out var unit))
				return unit;
		}

		return null;
	}

	/// <summary>
	/// Enumerates progressively less-instantiated generic names used to locate a declaring template.
	/// </summary>
	private static IEnumerable<string> ExpandTemplateNames(TypeSymbol type)
	{
		yield return type.Name;
		var name = type.Name;
		var lt = name.IndexOf('<');
		if (lt > 0)
		{
			yield return name[..lt];
		}
	}

	/// <summary>
	/// Resolves the target type of a bare <c>default</c> expression that was bound to a
	/// struct-field slot. Bare defaults elsewhere have no type.
	/// </summary>
	private TypeSymbol? ResolveBareDefaultType(DefaultExpressionSyntax defaultExpr)
	{
		return context.ContextualDefaultTypes.GetValueOrDefault(defaultExpr);
	}

	/// <summary>
	/// Default formation is gated on real unsafe context only. <c>unbound</c> is a distinct,
	/// non-unsafe tier (matching <c>FunctionSafetyAnalyzer</c>), so it does not unlock
	/// unsafe-only defaults like raw-pointer values; only an active <c>unsafe</c> region does.
	/// </summary>
	private SafetyTier CurrentDefaultTier =>
		_validation.UnsafeDepth > 0 ? SafetyTier.Unsafe : SafetyTier.Safe;

	/// <summary>
	/// Determines whether the type is declared in a package-API metadata unit whose producer has
	/// not supplied a verified defaultability proof. Source-fallback package units are ordinary
	/// bound source and are not treated as imported for this purpose.
	/// </summary>
	private bool IsImportedDefaultType(TypeSymbol type)
	{
		var unit = GetDeclaringUnit(type);
		if (unit is null)
		{
			return false;
		}

		return context.ExternalPackageUnits.Contains(unit);
	}

	/// <summary>
	/// Consults a producer-emitted type-level defaultability certificate for an imported
	/// type. Returns false when no certificate is registered (the caller must fail closed). When
	/// true, <paramref name="eligible"/> is the honored verdict and <paramref name="reason"/> carries
	/// the producer's cause; <paramref name="fingerprintMatches"/> is false when the registered proof
	/// no longer matches the type's serialized shape, in which case the caller must treat it as
	/// Unverified rather than honor a stale verdict.
	/// </summary>
	private bool TryGetImportedCertificate(
		TypeSymbol type,
		out bool eligible,
		out string? reason,
		out bool fingerprintMatches)
	{
		return ImportedDefaultCertificateResolver.TryResolve(
			context,
			type,
			out eligible,
			out reason,
			out fingerprintMatches);
	}

	/// <summary>
	/// Runs the recursive defaultability plan for an already-resolved default type and reports
	/// the fail-closed diagnostics when the plan cannot be formed.
	/// </summary>
	private void ValidateDefaultPlan(
		DefaultExpressionSyntax defaultExpr,
		TypeSymbol defaultTy,
		IFormationContext formation,
		DefaultabilityAnalyzer analyzer)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		// An imported aggregate's verdict comes from the producer's certificate, never
		// from re-parsing Sector 1 fields or co-packaged source. Eligible -> analyze as a local root;
		// Ineligible -> the producer's lifecycle/resource cause; absent or stale -> Unverified.
		var hasCertificate = TryGetImportedCertificate(
			defaultTy,
			out var eligible,
			out var certificateReason,
			out var fingerprintMatches);
		if (hasCertificate)
		{
			if (!fingerprintMatches)
			{
				var message = $"Type '{defaultExpr.TypeName ?? defaultTy.Name}' has no verified defaultability proof for this build; the producer certificate does not match the imported type layout.";
				context.Diagnostics.Report(currentFileContext, defaultExpr.Span, message, DiagnosticIds.ImportedDefaultProofUnavailable);

				return;
			}

			if (eligible)
			{
				var localRoot = defaultTy;
				var plan = analyzer.GetDefaultPlan(
					defaultTy,
					formation,
					CurrentDefaultTier,
					type => !ReferenceEquals(type, localRoot) && IsImportedDefaultType(type),
					Classification.Classify);
				if (plan.IsEligible)
				{
					context.FactsWriter.DefaultPlans[defaultExpr] = plan;

					return;
				}

				ReportDefaultPlanFailure(defaultExpr, defaultTy, plan, currentFileContext);

				return;
			}

			var ineligibleMessage = $"Type '{defaultExpr.TypeName ?? defaultTy.Name}' cannot be default-initialized: {certificateReason ?? "the producing package marked it ineligible"}";
			context.Diagnostics.Report(currentFileContext, defaultExpr.Span, ineligibleMessage, DiagnosticIds.DefaultNotAllowedForType);

			return;
		}

		var planFallback = analyzer.GetDefaultPlan(
			defaultTy,
			formation,
			CurrentDefaultTier,
			IsImportedDefaultType,
			Classification.Classify);
		if (planFallback.IsEligible)
		{
			context.FactsWriter.DefaultPlans[defaultExpr] = planFallback;

			return;
		}

		ReportDefaultPlanFailure(defaultExpr, defaultTy, planFallback, currentFileContext);
	}

	/// <summary>
	/// Reports the fail-closed diagnostic for a default plan that cannot be formed.
	/// </summary>
	private void ReportDefaultPlanFailure(
		DefaultExpressionSyntax defaultExpr,
		TypeSymbol defaultTy,
		DefaultPlan plan,
		Cvolo.Core.Diagnostics.CompilationContext currentFileContext)
	{
		if (plan.State == DefaultabilityState.Unverified)
		{
			var message = $"Type '{defaultExpr.TypeName ?? defaultTy.Name}' has no verified defaultability proof; default(...) is not allowed until the producing package supplies one.";
			context.Diagnostics.Report(currentFileContext, defaultExpr.Span, message, DiagnosticIds.ImportedDefaultProofUnavailable);

			return;
		}

		var displayName = defaultExpr.TypeName ?? defaultTy.Name;

		if (defaultTy is RawPointerTypeSymbol && plan.Reason is not null && plan.Reason.Contains("unsafe"))
		{
			var message = $"default({displayName}) creates a null raw pointer; raw pointer defaults require unsafe or an embedded struct-field slot.";
			context.Diagnostics.Report(currentFileContext, defaultExpr.Span, message, DiagnosticIds.RawPointerDefaultRequiresUnsafeOrEmbedded);

			return;
		}

		var defaultMessage = $"Type '{displayName}' cannot be default-initialized: {plan.Reason}";
		context.Diagnostics.Report(currentFileContext, defaultExpr.Span, defaultMessage, DiagnosticIds.DefaultNotAllowedForType);
	}

	/// <summary>
	/// Binds a <c>default</c>/<c>default(T)</c> expression that directly occupies a field
	/// initializer slot. Bare defaults are target-typed to the field type and recorded in
	/// <see cref="BindingContext.ContextualDefaultTypes"/>; explicit defaults are checked for
	/// field compatibility. Struct-field slots are validated with an Embedded formation context
	/// so a raw pointer field slot may form a null pointer without an unsafe block;
	/// union variant slots are not struct fields and pass General formation instead (callers
	/// supply it via <paramref name="slotFormation"/>). The privilege is granted to this expression
	/// node only; nested expressions (call arguments, casts, conditionals) keep General semantics.
	/// </summary>
	private void BindFieldSlotDefault(
		DefaultExpressionSyntax defaultExpr,
		TypeSymbol fieldType,
		string ownerTypeName,
		string memberName,
		SymbolTable scope,
		IFormationContext? slotFormation = null)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		// Struct-field slots are Embedded; union variant slots are NOT struct fields and
		// keep General semantics, so a raw-pointer variant payload does not get the embedded privilege.
		context.FactsWriter.DefaultPlans.Remove(defaultExpr);
		var formation = slotFormation ?? new EmbeddedFormationContext($"{ownerTypeName}.{memberName}");
		var analyzer = context.Defaultability;

		if (defaultExpr.TypeName is null)
		{
			// Bare 'default' in a typed field slot: target-typed to the field type.
			context.ContextualDefaultTypes[defaultExpr] = fieldType;
			ValidateDefaultPlan(defaultExpr, fieldType, formation, analyzer);

			return;
		}

		var defaultTy = context.ResolveType(defaultExpr.TypeName);
		if (defaultTy is null)
		{
			var unknownMessage = $"Unknown type '{defaultExpr.TypeName}' in default expression";
			context.Diagnostics.Report(currentFileContext, defaultExpr.Span, unknownMessage, DiagnosticIds.UnknownTypeInDefaultExpression);

			return;
		}

		// An explicit default(T) must still be compatible with the field type it initializes.
		if (!TypesAssignable(fieldType, defaultTy))
		{
			var mismatchMessage = $"Cannot initialize field of type '{fieldType.Name}' with default of type '{defaultTy.Name}'";
			context.Diagnostics.Report(
				currentFileContext,
				defaultExpr.Span,
				mismatchMessage,
				DiagnosticIds.CannotInitializeFieldOfTypeWithValueOfType);

			return;
		}

		if (defaultTy is TypeParameterSymbol)
		{
			// Deferred to specialization, same as the general default branch.
			return;
		}

		if (defaultTy == TypeSymbol.Void)
		{
			var voidMessage = "'void' has no default value; default(void) is not allowed.";
			context.Diagnostics.Report(currentFileContext, defaultExpr.Span, voidMessage, DiagnosticIds.DefaultCannotBeFormedForVoid);

			return;
		}

		if (defaultTy is PointerTypeSymbol)
		{
			var referenceMessage = $"default({defaultExpr.TypeName}) is not allowed; nonnullable references have no default value.";
			context.Diagnostics.Report(
				currentFileContext,
				defaultExpr.Span,
				referenceMessage,
				DiagnosticIds.DefaultCannotBeFormedForReference);

			return;
		}

		if (defaultTy is DelegateTypeSymbol { IsNative: true })
		{
			var nativeDelegateMessage = $"default({defaultExpr.TypeName}) creates a null native function pointer and requires unsafe.";
			_validation.RequireUnsafe(
				context,
				defaultExpr,
				UnsafeUsageKind.NullUnsafeLiteral,
				nativeDelegateMessage,
				DiagnosticIds.NullForNativeDelegate);
			ValidateDefaultPlan(defaultExpr, defaultTy, formation, analyzer);

			return;
		}

		if (defaultTy is DelegateTypeSymbol { IsNative: false })
		{
			var safeDelegateMessage = $"Type '{defaultExpr.TypeName}' is a delegate and cannot be default-initialized; delegates are non-null values and require an initializer (function, lambda, or method group).";
			context.Diagnostics.Report(
				currentFileContext,
				defaultExpr.Span,
				safeDelegateMessage,
				DiagnosticIds.DelegateNotDefaultInitializable);

			return;
		}

		ValidateDefaultPlan(defaultExpr, defaultTy, formation, analyzer);
	}

	/// <summary>
	/// Distinguishes implicit global storage from explicit field defaults.
	/// Only explicit defaults require semantic defaultability; reserved
	/// storage preserves the legacy unbound formation contract.
	/// </summary>
	internal void ValidateGlobalDefaultSlots(TypeSymbol target, ExpressionSyntax? initializer, TextSpan origin)
	{
		if (initializer is null)
		{
			ValidateImplicitGlobalStorage(target, origin);
			return;
		}

		if (initializer is not StructInitializationExpressionSyntax aggregate)
		{
			return;
		}

		if (target is not StructTypeSymbol structure)
		{
			return;
		}

		foreach (var field in structure.Fields)
		{
			var member = aggregate.Initializers.FirstOrDefault(candidate => candidate.MemberName == field.Name);
			if (member is null)
			{
				ValidateImplicitGlobalStorage(field.Type, aggregate.Span);
			}
			else if (member.Expression is DefaultExpressionSyntax fieldDefault)
			{
				BindFieldSlotDefault(fieldDefault, field.Type, structure.Name, field.Name, new SymbolTable());
			}
			else
			{
				ValidateGlobalDefaultSlots(field.Type, member.Expression, member.Expression.Span);
			}
		}
	}

	/// <summary>
	/// Enforces the safe-delegate invariant without requiring default(T)
	/// eligibility for storage that has no explicit initializer.
	/// </summary>
	private void ValidateImplicitGlobalStorage(TypeSymbol type, TextSpan origin)
	{
		if (context.Defaultability.GetImplicitGlobalStorageFailure(type) is not { } reason)
			return;

		var message = $"Type '{type.Name}' cannot be implicitly initialized in global storage: {reason}";
		context.Diagnostics.Report(
			context.FileContexts[context.CurrentUnit!],
			origin,
			message,
			DiagnosticIds.DefaultNotAllowedForType);
	}

	/// <summary>
	/// Resolves an enum type name used as a scoped-variant-access receiver
	/// (e.g. the 'Status' in 'Status.Active', possibly namespaced). Returns null
	/// when the receiver is a value expression rather than an enum type name.
	/// </summary>
	private EnumTypeSymbol? TryResolveEnumVariantReceiver(MemberAccessExpressionSyntax memberAccess)
	{
		var dotted = GetDottedName(memberAccess.Expression);
		if (dotted is null)
			return null;

		return context.ResolveType(dotted) as EnumTypeSymbol;
	}

	/// <summary>
	/// Resolves the receiver of a context-typed <c>Option.None</c> when it is the Option template
	/// used as a type name. Returns the resolved union when <paramref name="memberAccess"/> is the
	/// context-typed none-state constructor, and null otherwise.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The two-token surface shape <c>Option.None</c> is what makes this a language form rather than
	/// an ordinary member access, so the name is matched here exactly as the optional-syntax rewriter
	/// matches it. Nothing is bound to the Option type itself: the payload type comes from the
	/// surrounding target type at each use site.
	/// </para>
	/// <para>
	/// The structural Option check is applied only when the template's variants are populated. An
	/// unresolved generic template has no payload type to inspect, so demanding the full shape there
	/// would reject every use of the form.
	/// </para>
	/// </remarks>
	private UnionTypeSymbol? TryResolveOptionTemplateReceiver(MemberAccessExpressionSyntax memberAccess)
	{
		var dotted = GetDottedName(memberAccess.Expression);
		if (dotted is null || memberAccess.MemberName != "None")
			return null;

		if (dotted != "Option" && !dotted.EndsWith(".Option", StringComparison.Ordinal))
			return null;

		if (context.ResolveType(dotted) is not UnionTypeSymbol optionUnion)
			return null;

		// A union that borrowed the Option name but does not have the Option shape is not
		// constructible through this form.
		if (optionUnion.NoneVariant is not null && !optionUnion.IsOption)
			return null;

		return optionUnion;
	}

	/// <summary>
	/// Types a context-typed <c>Option.None</c> against the surrounding target type, or reports that no
	/// target type is available to supply the payload type.
	/// </summary>
	/// <remarks>
	/// The verdict is cached per expression node, including the diagnosed failure. <see cref="GetType"/>
	/// re-runs member-access validation, so without the cache a failing <c>Option.None</c> would be
	/// diagnosed once per query, and a later query that carries no target type would silently discard
	/// an earlier successful binding.
	/// </remarks>
	private TypeSymbol? ResolveTargetTypedOptionNone(
		MemberAccessExpressionSyntax expr,
		UnionTypeSymbol optionTemplate,
		TypeSymbol? expectedType)
	{
		if (context.Facts.TargetTypedOptionNone.TryGetValue(expr, out var cached))
			return cached;

		if (expectedType is not UnionTypeSymbol { IsOption: true } targetOption)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"'Option.{expr.MemberName}' requires a target Option<T> type to determine the payload type. Declare the target as 'T?' or 'Option<T>', or name the type explicitly.";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.OptionNoneRequiresTargetType);

			context.FactsWriter.TargetTypedOptionNone.Add(expr, null);

			return null;
		}

		// The payload types must agree: a target Option<long> cannot accept an Option.None that the
		// surrounding context reads as Option<long> only if they are the same type, which the target
		// type already guarantees by being the single source of truth here.
		context.FactsWriter.TargetTypedOptionNone.Add(expr, targetOption);

		return targetOption;
	}

	/// <summary>
	/// Reconstructs a dotted identifier/member-access chain when the expression is purely a qualified name.
	/// </summary>
	private static string? GetDottedName(ExpressionSyntax expr)
	{
		if (expr is IdentifierExpressionSyntax id)
			return id.Name;

		if (expr is MemberAccessExpressionSyntax memberAccess && GetDottedName(memberAccess.Expression) is { } baseName)
			return $"{baseName}.{memberAccess.MemberName}";

		return null;
	}

	/// <summary>
	/// Determines whether a value of type <paramref name="source"/> may be used where type
	/// <paramref name="target"/> is expected. Beyond exact equality, permits the safe refvar-to-ref
	/// downcast that drops mutability of a reference to the same type.
	/// </summary>
	private static bool TypesAssignable(TypeSymbol target, TypeSymbol source)
	{
		if (target.Equals(source))
			return true;

		if (source is not PointerTypeSymbol srcPtr)
		{
			return false;
		}

		if (target is not PointerTypeSymbol tgtPtr)
		{
			return false;
		}

		if (tgtPtr.IsMutable)
		{
			return false;
		}

		if (!srcPtr.IsMutable)
		{
			return false;
		}

		return tgtPtr.ReferencedType.Equals(srcPtr.ReferencedType);
	}

	/// <summary>
	/// Determines whether a <c>null</c> literal is an allowed field value for a raw pointer or
	/// Option union field. Conversion legality is decided here; whether the use site is allowed is
	/// a separate safety question reported independently by the safety pass, so an allowed
	/// conversion must not also raise a field-initializer mismatch.
	/// </summary>
	private static bool IsValidNullFieldValue(TypeSymbol fieldType, TypeSymbol initType)
	{
		if (!initType.Equals(TypeSymbol.Null))
		{
			return false;
		}

		if (fieldType is RawPointerTypeSymbol)
		{
			return true;
		}

		if (fieldType is UnionTypeSymbol union)
		{
			return union.IsOption;
		}

		return false;
	}

	/// <summary>
	/// Classifies <c>T*[index]</c> as a raw-pointer storage access. Raw-pointer indexing is a
	/// genuine unsafe operation in its own right, so it is recorded through the canonical
	/// <see cref="ValidationContext.RequireUnsafe"/> path whether the value is read, written, or
	/// addressed. It deliberately carries no bounds check and no null check: it is unchecked C-style
	/// pointer arithmetic, and an invalid resulting address stays ordinary unsafe raw-pointer
	/// behavior.
	/// </summary>
	private void CheckRawPointerIndex(IndexExpressionSyntax index, SymbolTable scope)
	{
		if (GetType(index.Left, scope) is not RawPointerTypeSymbol rawPointer)
			return;

		var unsafeMessage = "Indexing a raw pointer requires an unsafe context.";
		_validation.RequireUnsafe(
			context,
			index,
			UnsafeUsageKind.RawPointerIndex,
			unsafeMessage,
			DiagnosticIds.RawPointerIndexRequiresUnsafe);

		if (!RawPointerPointeeIsIndexable(rawPointer.ElementType))
		{
			var pointeeMessage = $"Raw-pointer indexing requires an indexable pointee type, but '{rawPointer.ElementType.Name}' has no element stride.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				index.Left.Span,
				pointeeMessage,
				DiagnosticIds.RawPointerIndexPointeeIsNotIndexable);

			return;
		}

		// The index operand is source-language semantics, not an LLVM GEP detail. Reuse the
		// canonical integer domain that raw-pointer arithmetic already accepts for `ptr + index`
		// so this check introduces no new implicit index conversions.
		var indexType = GetType(index.Index, scope);
		if (indexType is not null && !TypeSymbol.IsIntegerType(indexType))
		{
			var indexMessage = $"Raw-pointer index must be an integer, but it is '{indexType.Name}'.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				index.Index.Span,
				indexMessage,
				DiagnosticIds.RawPointerIndexMustBeAnInteger);
		}
	}

	/// <summary>
	/// Raw-pointer indexing is available only where raw-pointer stepping already accepts the
	/// pointee, because both forms need the same concrete element stride. An opaque or unsized
	/// pointee such as <c>void</c> stays non-indexable rather than becoming indexable here.
	/// </summary>
	private static bool RawPointerPointeeIsIndexable(TypeSymbol? elementType)
	{
		if (elementType is null)
		{
			return false;
		}

		return !elementType.Equals(TypeSymbol.Void);
	}

	/// <summary>
	/// Validates named struct or union initialization and returns the constructed semantic type,
	/// caching each syntax occurrence for the current scope and compilation unit.
	/// </summary>
	private TypeSymbol? GetOrBindStructInitializer(StructInitializationExpressionSyntax expr, SymbolTable scope)
	{
		// Avoid resolving the type a second time during a type query. The cache is scoped
		// to the validator/binding snapshot, syntax occurrence, lexical scope and type.
		var key = (expr, scope, context.CurrentUnit, expr.StructTypeName);
		if (_resolvedInitializers.TryGetValue(key, out var result))
			return result;

		var type = context.ResolveType(expr.StructTypeName);
		result = BindStructInitializer(expr, scope, type);

		// Even a null result from a failed bind is cached to keep later queries consistent.
		_resolvedInitializers[key] = result;

		return result;
	}

	/// <summary>
	/// Binds a named struct or union initializer, validates its member slots, and records the exact place.
	/// </summary>
	private TypeSymbol? BindStructInitializer(StructInitializationExpressionSyntax expr, SymbolTable scope, TypeSymbol? type)
	{
		if (type is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown type '{expr.StructTypeName}'";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.UnknownType);

			return null;
		}

		// Bare generic declarations are not concrete types. Preserve the existing
		// explicit-default rule, but do not infer type arguments from field values.
		if (type is StructTypeSymbol or UnionTypeSymbol && !expr.StructTypeName.Contains('<'))
		{
			IReadOnlyList<string>? defaultArguments = null;

			if (context.GenericStructTemplates.TryGetValue(type.Name, out var structTemplate))
			{
				if (structTemplate.GenericParameters.All(parameter => structTemplate.GenericParameterDefaults.ContainsKey(parameter)))
				{
					defaultArguments = structTemplate.GenericParameters
						.Select(parameter => structTemplate.GenericParameterDefaults[parameter])
						.ToList();
				}
			}
			else if (context.GenericUnionTemplates.TryGetValue(type.Name, out var unionTemplate))
			{
				if (unionTemplate.GenericParameters.All(parameter => unionTemplate.GenericParameterDefaults.ContainsKey(parameter)))
				{
					defaultArguments = unionTemplate.GenericParameters
						.Select(parameter => unionTemplate.GenericParameterDefaults[parameter])
						.ToList();
				}
			}
			else
			{
				defaultArguments = [];
			}

			if (defaultArguments is null)
			{
				var message = $"Generic type '{expr.StructTypeName}' requires explicit type arguments.";
				context.Diagnostics.Report(
					context.FileContexts[context.CurrentUnit!],
					new TextSpan(expr.Span.Start, expr.StructTypeName.Length),
					message,
					DiagnosticIds.GenericInitializerRequiresTypeArguments);

				return null;
			}

			if (defaultArguments.Count > 0)
			{
				type = context.ResolveType($"{expr.StructTypeName}<{string.Join(", ", defaultArguments)}>");

				if (type is null)
					return null;
			}
		}

		if (type is UnionTypeSymbol unionType)
			return CheckUnionInitialization(unionType, expr.Initializers, scope, expr.Span);

		if (type is not StructTypeSymbol structType)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{expr.StructTypeName}' is not a struct type";
			context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.TypeIsNotAStructType);

			return null;
		}

		context.FactsWriter.OwnedInitializers.Remove(expr);
		context.FactsWriter.StructInitializers.Remove(expr);
		var diagnosticCount = context.Diagnostics.Diagnostics.Count;
		var selectedOrdinals = new List<int>();
		var exact = true;
		var initializedFields = new HashSet<string>();

		foreach (var init in expr.Initializers)
		{
			if (!initializedFields.Add(init.MemberName))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Duplicate initializer for field '{init.MemberName}'";
				context.Diagnostics.Report(currentFileContext, init.Span, message, DiagnosticIds.DuplicateInitializerForField);

				continue;
			}

			var field = structType.FindField(init.MemberName);
			if (field is null)
			{
				if (context.TryFindInvalidAggregateMember(structType.Name, init.MemberName, isUnion: false, out _))
					continue;

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Struct '{structType.Name}' does not contain field '{init.MemberName}'";
				context.Diagnostics.Report(currentFileContext, init.Span, message, DiagnosticIds.StructDoesNotContainField);

				continue;
			}

			if (IsInaccessiblePrivateFieldLiteral(field.Visibility, structType))
			{
				ReportPrivateFieldLiteralInit(init.Span, init.MemberName);
			}

			if (init.Expression is DefaultExpressionSyntax slotDefault)
			{
				// A default expression directly occupying a field slot is
				// target-typed to the field type and formed under an Embedded context.
				BindFieldSlotDefault(slotDefault, field.Type, structType.Name, init.MemberName, scope);
			}
			else if (init.Expression is ParenthesizedStructInitializerExpressionSyntax nested)
			{
				nested.ResolvedStructTypeName = field.Type.Name;
				CheckParenthesizedStructInitialization(nested, scope);
			}
			else if (field.Type is DelegateTypeSymbol delegateFieldType)
			{
				CheckDelegateValue(init.Expression, delegateFieldType, scope);
			}
			else
			{
				Check(init.Expression, scope);
			}

			// Delegate fields are target-typed against the declared member type; the
			// group/lambda check above already verified assignability. Defaults were
			// checked against the field type inside BindFieldSlotDefault.
			var isDelegateOrDefault = field.Type is DelegateTypeSymbol || init.Expression is DefaultExpressionSyntax;
			var initType = isDelegateOrDefault ? null : GetType(init.Expression, scope);
			TypeSymbol? selectedType;

			if (init.Expression is DefaultExpressionSyntax writtenDefault)
			{
				selectedType = context.Facts.DefaultPlans.GetValueOrDefault(writtenDefault)?.Type;
			}
			else if (field.Type is DelegateTypeSymbol)
			{
				selectedType = field.Type;
			}
			else
			{
				selectedType = initType;
			}

			if (init.Expression is NullLiteralExpressionSyntax && IsValidNullFieldValue(field.Type, TypeSymbol.Null))
			{
				selectedType = field.Type;
			}

			context.FactsWriter.ValueConversions.Remove(init.Expression);

			if (TryRecordInitializerValueConversion(init.Expression, field.Type, initType))
			{
				selectedType = field.Type;
			}

			if (selectedType is null || !field.Type.Equals(selectedType))
			{
				exact = false;
			}

			selectedOrdinals.Add(structType.Fields.IndexOf(field));

			if (initType is not null && IsIncompatibleInitializerValue(init.Expression, field.Type, initType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];

				if (_validation.UnsafeDepth > 0 && initType.Equals(TypeSymbol.Null))
				{
					context.Diagnostics.Report(
						currentFileContext,
						init.Span,
						NullLiteralRequiresPointerTypeMessage,
						DiagnosticIds.TheNullLiteralRequiresAPointerTypeOptionOrRawPointer);
				}
				else
				{
					var message = $"Cannot initialize field '{init.MemberName}' of type '{field.Type.Name}' with value of type '{initType.Name}'";
					context.Diagnostics.Report(
						currentFileContext,
						init.Span,
						message,
						DiagnosticIds.CannotInitializeFieldOfTypeWithValueOfType);
				}
			}
		}

		foreach (var field in structType.Fields)
		{
			if (!initializedFields.Contains(field.Name))
			{
				// Rule 10 (Deferred Reference Initialization): inside an unbound context, reference
				// fields (`ref`/`refvar`) that point to self-referential structures are exempted from
				// strict immediate-initialization; they are filled in subsequently within the unbound body.
				if (IsDeferredReferenceInitialization(field.Type))
				{
					selectedOrdinals.Add(structType.Fields.IndexOf(field));

					continue;
				}

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Missing initializer for field '{field.Name}' of struct '{structType.Name}'";
				context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.MissingInitializerForFieldOfStruct);
			}
		}

		if (CanRecordStructInitializer(exact, diagnosticCount, selectedOrdinals, structType))
		{
			var selected = (structType, selectedOrdinals.ToImmutableArray());

			if (OwnershipTypeFacts.NeedsDestruction(structType, context))
			{
				context.FactsWriter.OwnedInitializers[expr] = selected;
			}
			else
			{
				context.FactsWriter.StructInitializers[expr] = selected;
			}
		}

		return context.HasInvalidAggregateMembers(structType.Name, isUnion: false) ? null : structType;
	}

	/// <summary>
	/// Determines whether a private field cannot be initialized from an external struct literal.
	/// </summary>
	private bool IsInaccessiblePrivateFieldLiteral(Visibility visibility, TypeSymbol ownerType)
	{
		if (context.LegacyVisibility)
		{
			return false;
		}

		if (visibility != Visibility.Private)
		{
			return false;
		}

		return !VisibilityChecker.IsAccessible(visibility, context.CurrentUnit, GetDeclaringUnit(ownerType));
	}

	/// <summary>
	/// Reports an external struct literal that attempts to initialize a private field.
	/// </summary>
	private void ReportPrivateFieldLiteralInit(TextSpan span, string memberName)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"Cannot initialize private field '{memberName}' using an external struct literal. Use an authorized constructor within the type's defining package module boundary.";
		context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.PrivateFieldLiteralInit);
	}

	/// <summary>
	/// Records an implicit numeric conversion for an initializer slot and returns whether one was accepted.
	/// </summary>
	private bool TryRecordInitializerValueConversion(
		ExpressionSyntax expression,
		TypeSymbol targetType,
		TypeSymbol? initType)
	{
		if (initType is null)
		{
			return false;
		}

		if (!NumericConversionSemantics.IsImplicitConversionAllowed(targetType, initType, expression, context))
		{
			return false;
		}

		if (NumericConversionSemantics.DescribeAcceptedConversion(initType, targetType) is not { } conversion)
		{
			return false;
		}

		context.FactsWriter.ValueConversions[expression] = conversion;

		return true;
	}

	/// <summary>
	/// Determines whether an initialized field value has no assignable, null, or numeric conversion.
	/// </summary>
	private bool IsIncompatibleInitializerValue(
		ExpressionSyntax expression,
		TypeSymbol fieldType,
		TypeSymbol initType)
	{
		if (TypesAssignable(fieldType, initType))
		{
			return false;
		}

		if (IsValidNullFieldValue(fieldType, initType))
		{
			return false;
		}

		return !NumericConversionSemantics.IsImplicitConversionAllowed(fieldType, initType, expression, context);
	}

	/// <summary>
	/// Determines whether an uninitialized reference field is deferred inside an unbound or unsafe body.
	/// </summary>
	private bool IsDeferredReferenceInitialization(TypeSymbol fieldType)
	{
		if (fieldType is not PointerTypeSymbol)
		{
			return false;
		}

		if (_validation.InUnbound)
		{
			return true;
		}

		return _validation.UnsafeDepth > 0;
	}

	/// <summary>
	/// Determines whether a struct initializer has exact fields and can record its place selection.
	/// </summary>
	private bool CanRecordStructInitializer(
		bool exact,
		int diagnosticCount,
		List<int> selectedOrdinals,
		StructTypeSymbol structType)
	{
		if (!exact)
		{
			return false;
		}

		if (context.Diagnostics.Diagnostics.Count != diagnosticCount)
		{
			return false;
		}

		if (selectedOrdinals.Count != structType.Fields.Count)
		{
			return false;
		}

		if (!selectedOrdinals.All(ordinal => ordinal >= 0))
		{
			return false;
		}

		return !context.HasInvalidAggregateMembers(structType.Name, isUnion: false);
	}

	/// <summary>
	/// Infers and validates the semantic type of an array literal.
	/// </summary>
	private TypeSymbol? CheckArrayInitialization(ArrayInitializationExpressionSyntax expr, SymbolTable scope)
	{
		// An empty array has no element from which to infer its type yet.
		if (expr.Elements.Count == 0)
			return null;

		var elementType = GetType(expr.Elements[0], scope) ?? TypeSymbol.Int;

		for (var i = 1; i < expr.Elements.Count; i++)
		{
			var currentElementType = GetType(expr.Elements[i], scope);
			if (currentElementType is not null && !currentElementType.Equals(elementType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Array elements must have the same type. Expected '{elementType.Name}', found '{currentElementType.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					expr.Elements[i].Span,
					message,
					DiagnosticIds.ArrayElementsMustHaveTheSameTypeExpectedFound);
			}
		}

		return new ArrayTypeSymbol(elementType, expr.Elements.Count);
	}

	/// <summary>
	/// Validates a borrow expression and returns the resulting reference type.
	/// </summary>
	private TypeSymbol? CheckBorrowExpression(BorrowExpressionSyntax expr, SymbolTable scope)
	{
		Check(expr.Expression, scope);
		var innerType = GetType(expr.Expression, scope);
		if (innerType is null)
			return null;

		var isVariableMutable = IsExpressionMutable(expr.Expression, scope);
		context.BorrowedStorageMutability[expr] = isVariableMutable;

		if (expr.IsMutable && !isVariableMutable)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Cannot take a mutable reference (refvar) of a read-only variable.";
			context.Diagnostics.Report(
				currentFileContext,
				expr.Span,
				message,
				DiagnosticIds.CannotTakeAMutableReferenceRefvarOfAReadOnlyVariable);
		}

		return context.GetReferenceType(innerType, expr.IsMutable);
	}

	/// <summary>
	/// Detects source-level `val` and readonly `ref` access paths without treating a
	/// legacy bare typed binding as deeply immutable. Slices and raw pointers are
	/// intentionally not reclassified by this check.
	/// </summary>
	private bool IsExplicitReadOnlyPath(ExpressionSyntax expression, SymbolTable scope)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				{
					var symbol = scope.Lookup(identifier.Name) as VariableSymbol
						?? context.ResolveGlobalReference(identifier.Name, out _);
					if (symbol is null && identifier.Name == "this")
					{
						symbol = scope.Lookup("this") as VariableSymbol;
					}

					if (symbol is null)
						return false;

					if (symbol.Type is PointerTypeSymbol reference)
					{
						return !reference.IsMutable;
					}

					return symbol.IsExplicitVal;
				}

			case MemberAccessExpressionSyntax member:
				return IsExplicitReadOnlyPath(member.Expression, scope);
			case IndexExpressionSyntax index:
				return IsExplicitReadOnlyPath(index.Left, scope);
			default:
				return false;
		}
	}

	/// <summary>
	/// Returns whether an expression denotes storage that may be mutably borrowed or assigned.
	/// </summary>
	private bool IsExpressionMutable(ExpressionSyntax expr, SymbolTable scope)
	{
		// In unsafe context/[UnsafeBody], raw pointer dereferences are mutable l-values.
		if (_validation.UnsafeDepth > 0 && expr is UnaryExpressionSyntax { Operator: "*" })
			return true;

		if (expr is UnaryExpressionSyntax { Operator: "*" } dereference)
		{
			var operandType = GetType(dereference.Operand, scope);
			if (operandType is RawPointerTypeSymbol)
			{
				return true;
			}

			if (operandType is PointerTypeSymbol pointer)
			{
				return pointer.IsMutable;
			}

			return false;
		}

		if (expr is IdentifierExpressionSyntax id)
		{
			var symbol = scope.Lookup(id.Name) as VariableSymbol
				?? context.ResolveGlobalReference(id.Name, out _);
			if (symbol is not null)
			{
				if (symbol.IsMutable)
				{
					return true;
				}

				if (symbol.Type is PointerTypeSymbol symbolPointer)
				{
					return symbolPointer.IsMutable;
				}

				return false;
			}

			if (scope.Lookup("this") is VariableSymbol thisSymbol)
			{
				if (thisSymbol.Type is PointerTypeSymbol thisPointer)
				{
					return thisPointer.IsMutable;
				}

				return false;
			}
		}

		if (expr is MemberAccessExpressionSyntax memberAccess)
		{
			var targetType = GetType(memberAccess.Expression, scope);
			if (targetType is RawPointerTypeSymbol)
				return true;

			if (targetType is PointerTypeSymbol pointer)
				return pointer.IsMutable;

			return IsExpressionMutable(memberAccess.Expression, scope);
		}

		if (expr is IndexExpressionSyntax index)
		{
			var parentType = GetType(index.Left, scope);
			if (parentType is SliceTypeSymbol or RawPointerTypeSymbol)
				return true;

			return IsExpressionMutable(index.Left, scope);
		}

		return false;
	}

	/// <summary>
	/// Validates a conditional expression and returns its common result type when compatible.
	/// </summary>
	private TypeSymbol? CheckTernaryExpression(TernaryExpressionSyntax expr, SymbolTable scope)
	{
		Check(expr.Condition, scope);
		var conditionType = GetType(expr.Condition, scope);
		if (conditionType is not null && !conditionType.Equals(TypeSymbol.Bool))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Ternary condition must be 'bool', found '{conditionType.Name}'";
			context.Diagnostics.Report(
				currentFileContext,
				expr.Condition.Span,
				message,
				DiagnosticIds.TernaryConditionMustBeBoolFound);
		}

		Check(expr.ThenExpression, scope);
		Check(expr.ElseExpression, scope);

		var thenType = GetType(expr.ThenExpression, scope);
		var elseType = GetType(expr.ElseExpression, scope);
		if (thenType is not null && elseType is not null && !thenType.Equals(elseType))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Ternary branches must have the same type. Found '{thenType.Name}' and '{elseType.Name}'";
			context.Diagnostics.Report(
				currentFileContext,
				expr.Span,
				message,
				DiagnosticIds.TernaryBranchesMustHaveTheSameTypeFoundAnd);
		}

		return thenType;
	}

	/// <summary>
	/// Validates an Option fallback expression and returns its canonical semantic descriptor.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Both operands are always checked, so an error confined to the right operand is still reported
	/// even though the right operand's code is only emitted on the runtime <c>None</c> path.
	/// </para>
	/// <para>
	/// The operator stays strictly left-driven: the left operand must resolve to an
	/// <c>Option&lt;T&gt;</c> on its own before the right operand is considered. That is what keeps
	/// <c>val x = Option.None ?? 123;</c> an error — with no target type there is nothing to type the
	/// left operand with, and the payload type must not be back-inferred from the right operand. The
	/// target type is still allowed to flow in, because <c>int? b = Option.None ?? 123;</c> gets its
	/// <c>Option&lt;int&gt;</c> from the declaration, not from the fallback.
	/// </para>
	/// </remarks>
	/// <param name="coalesce">
	/// The fallback expression.
	/// </param>
	/// <param name="scope">
	/// The scope the expression is evaluated in.
	/// </param>
	/// <param name="expectedType">
	/// The surrounding target type, forwarded to the left operand only.
	/// </param>
	private ResolvedCoalesceExpression GetOrBindCoalesceExpression(
		CoalesceExpressionSyntax coalesce,
		SymbolTable scope,
		TypeSymbol? expectedType = null)
	{
		if (context.Facts.CoalesceExpressions.TryGetValue(coalesce, out var existing))
			return existing;

		// The left operand is always evaluated, so it is checked first. The right operand is checked
		// unconditionally too: short-circuiting defers its code emission to the None branch, not its
		// validation.
		Check(coalesce.Left, scope, expectedType);
		Check(coalesce.Right, scope);

		var leftType = GetType(coalesce.Left, scope, expectedType);
		var rightType = GetType(coalesce.Right, scope);
		var resolved = CoalesceExpressionBinder.Bind(coalesce, leftType, rightType, expectedType);

		// An operand typing that is merely incomplete is not a verdict. Validation continues with a
		// non-cached descriptor so a later, better-informed query can resolve it.
		if (resolved.ErrorKind == CoalesceBindingErrorKind.UnresolvedOperand)
			return resolved;

		context.FactsWriter.CoalesceExpressions.Add(coalesce, resolved);

		if (!resolved.IsSuccess)
		{
			ReportCoalesceBindingError(resolved);
		}

		return resolved;
	}

	/// <summary>
	/// Reports the primary diagnostic retained by an error-bound fallback operation.
	/// </summary>
	private void ReportCoalesceBindingError(ResolvedCoalesceExpression resolved)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		switch (resolved.ErrorKind)
		{
			case CoalesceBindingErrorKind.LeftOperandNotOption:
				var leftMessage = $"Coalescing operator requires Option<T> on the left operand; found '{resolved.LeftType?.Name ?? "unknown"}'";
				context.Diagnostics.Report(
					currentFileContext,
					resolved.Syntax.Left.Span,
					leftMessage,
					DiagnosticIds.CoalesceLeftOperandMustBeOptionFound);

				break;

			case CoalesceBindingErrorKind.RightOperandNotCompatible:
				var rightMessage = $"Right operand is not compatible with coalescing payload type '{resolved.PayloadType?.Name ?? resolved.OptionType?.PayloadVariant?.Type.Name ?? "unknown"}'";
				context.Diagnostics.Report(
					currentFileContext,
					resolved.Syntax.Right.Span,
					rightMessage,
					DiagnosticIds.CoalesceRightOperandNotCompatibleWithPayloadTypeOf);

				break;

			case CoalesceBindingErrorKind.UnresolvedOperand:
			case null:
				break;
		}
	}

	/// <summary>
	/// Binds an optional-chaining expression, caching the resolved descriptor on success.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The receiver is always checked, and so are the arguments: skipping an argument because the
	/// receiver may be absent would leave it unvalidated. Only evaluation is conditional, never
	/// binding (<c>bind always, evaluate conditionally</c>).
	/// </para>
	/// <para>
	/// The member is resolved against the Option <em>payload</em> type, never the Option itself, so
	/// <c>handler?.Invoke(42)</c> finds the synthesized <c>Delegate.Invoke</c> of the delegate type
	/// stored inside the Option.
	/// </para>
	/// </remarks>
	private ResolvedOptionalChainExpression GetOrBindOptionalChain(OptionalChainExpressionSyntax chain, SymbolTable scope)
	{
		if (context.Facts.OptionalChains.TryGetValue(chain, out var cached))
			return cached;

		Check(chain.Receiver, scope);

		var argumentTypes = new List<TypeSymbol>();
		var allArgumentsTyped = true;

		if (chain.Arguments is not null)
		{
			foreach (var argument in chain.Arguments)
			{
				Check(argument, scope);
				var argumentType = GetType(argument, scope);
				allArgumentsTyped &= argumentType is not null;
				argumentTypes.Add(argumentType ?? TypeSymbol.Int);
			}
		}

		var receiverType = GetType(chain.Receiver, scope);
		if (receiverType is null)
			return ResolvedOptionalChainExpression.Error(chain, OptionalChainBindingErrorKind.UnresolvedOperand, null, null);

		if (receiverType is PointerTypeSymbol receiverPointer)
		{
			receiverType = receiverPointer.ReferencedType;
		}

		// `?.` is Option semantics, not null magic: a plain value has no absence to propagate.
		if (receiverType is not UnionTypeSymbol { IsOption: true, PayloadVariant: { } payload } optionType)
		{
			return CacheOptionalChainError(chain, OptionalChainBindingErrorKind.ReceiverNotOption, receiverType, null);
		}

		var payloadType = payload.Type;
		if (payloadType is PointerTypeSymbol payloadPointer)
		{
			payloadType = payloadPointer.ReferencedType;
		}

		FunctionSymbol? method = null;
		DelegateTypeSymbol? delegateType = null;
		TypeSymbol? memberType = null;
		var memberKind = OptionalChainMemberKind.Field;
		int? fieldOrdinal = null;

		if (chain.IsInvocation)
		{
			// `Invoke` on a delegate receiver is the compiler-owned semantic member synthesized from
			// the DelegateTypeSymbol. It is not a source declaration, not an extension method and not
			// an emitted wrapper, so it shares the ordinary delegate-call lowering verbatim.
			if (payloadType is DelegateTypeSymbol synthesizedDelegate && chain.MemberName == "Invoke")
			{
				delegateType = synthesizedDelegate;
				memberKind = OptionalChainMemberKind.DelegateInvoke;
				memberType = synthesizedDelegate.ReturnType;

				if (argumentTypes.Count != synthesizedDelegate.Parameters.Count)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Delegate '{synthesizedDelegate.Name}' expects {synthesizedDelegate.Parameters.Count} argument(s) but received {argumentTypes.Count}";
					context.Diagnostics.Report(
						currentFileContext,
						chain.Span,
						message,
						DiagnosticIds.DelegateExpectsArgumentSButReceived);
				}
				else
				{
					var parameterTypes = synthesizedDelegate.Parameters
						.Select(parameter => parameter.Type)
						.ToArray();
					if (Overloads.CompareSignature(parameterTypes, argumentTypes, isVariadic: false) < 0)
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						var actual = string.Join(", ", argumentTypes.Select(type => type.Name));
						var message = $"Delegate '{synthesizedDelegate.Name}' cannot be invoked with argument types ({actual}).";
						context.Diagnostics.Report(
							currentFileContext,
							chain.Span,
							message,
							DiagnosticIds.DelegateCannotBeInvokedWithArgumentTypes);
					}
				}

				// `?.` tests only the outer Option state; the inner native function pointer keeps its
				// existing unsafe requirement and receives no implicit null check.
				if (synthesizedDelegate.IsNative)
				{
					var message = $"Invoking native delegate '{synthesizedDelegate.Name}' requires an unsafe context.";
					_validation.RequireUnsafe(
						context,
						chain,
						UnsafeUsageKind.NativeDelegateInvocation,
						message,
						DiagnosticIds.NativeDelegateInvokeRequiresUnsafe);
				}
			}
			else
			{
				// Resolve against the payload type directly rather than through a dotted source name:
				// there is no source-level `payload.Method` spelling to hand the overload resolver.
				var candidates = context
					.GetExtensionMethodCandidates(optionType.PayloadVariant!.Type, context.CurrentUnit, chain.MemberName)
					.Select(candidate => candidate.Function)
					.ToList();

				// Instance extensions take the payload as an implicit leading `this` argument, so the
				// written argument types are scored one position later. A chained invocation only
				// borrows the payload read-only, so candidates needing mutable receiver capability are
				// inapplicable; the shared selector then contributes default applicability and the
				// approved fewer-defaults tie-break.
				var receiverCandidates = candidates
					.Where(candidate => IsReadOnlyPayloadReceiverCandidate(candidate, payloadType))
					.ToList();
				FunctionSymbol? bestMatch = null;

				if (receiverCandidates.Count > 0)
				{
					var scoredArgumentTypes = new List<TypeSymbol>(argumentTypes.Count + 1)
					{
						receiverCandidates[0].Parameters[0].Type
					};
					scoredArgumentTypes.AddRange(argumentTypes);
					bestMatch = Overloads.SelectBestCandidate(
						receiverCandidates,
						scoredArgumentTypes,
						scoredArgumentTypes.Count,
						null,
						out var ambiguous);

					if (ambiguous)
						return CacheOptionalChainError(chain, OptionalChainBindingErrorKind.AmbiguousMember, receiverType, payload.Type);
				}

				if (bestMatch is null)
					return CacheOptionalChainError(chain, OptionalChainBindingErrorKind.MemberNotFound, receiverType, payload.Type);

				method = bestMatch;
				memberKind = OptionalChainMemberKind.Method;
				memberType = bestMatch.ReturnType;
			}
		}
		else
		{
			// Member lookup uses the referent of a borrowed payload just as
			// ordinary member access does; the descriptor retains the loan.
			var declaredPayload = optionType.PayloadVariant.Type;
			TypeSymbol? fieldType = null;

			if (payloadType is StructTypeSymbol structType && structType.FindField(chain.MemberName) is { } field)
			{
				fieldType = field.Type;
				fieldOrdinal = structType.Fields.IndexOf(field);
			}
			else if (payloadType is UnionTypeSymbol unionType && declaredPayload is not PointerTypeSymbol)
			{
				fieldType = unionType.FindField(chain.MemberName)?.Type;
			}

			if (fieldType is null)
				return CacheOptionalChainError(chain, OptionalChainBindingErrorKind.MemberNotFound, receiverType, declaredPayload);

			memberType = fieldType;
		}

		IReadOnlyList<BoundDefaultArgument> methodDefaults = [];
		var exactMethodArguments = false;

		if (allArgumentsTyped && method is { IsInstanceExtension: true, DeclaredParameterStart: 1 })
		{
			var declared = method.DeclaredParameters;
			var writtenCount = argumentTypes.Count;
			var writtenTypesMatch = false;

			if (writtenCount <= declared.Count)
			{
				var declaredTypes = declared
					.Take(writtenCount)
					.Select(parameter => parameter.Type);
				writtenTypesMatch = declaredTypes.SequenceEqual(argumentTypes);
			}

			if (writtenTypesMatch && method.IsApplicableWithDeclaredArgumentCount(writtenCount))
			{
				methodDefaults = CallDefaultQueries.Get(context.SemanticQueries, method, writtenCount).ToArray();
				exactMethodArguments = methodDefaults.Count == declared.Count - writtenCount;
			}
		}
		else if (allArgumentsTyped && delegateType is not null)
		{
			var delegateParameterTypes = delegateType.Parameters
				.Select(parameter => parameter.Type);
			exactMethodArguments = delegateParameterTypes.SequenceEqual(argumentTypes);
		}

		// A `void` member produces no value at all: no Option<void> is synthesized, so the None
		// branch is a plain no-op.
		if (memberType is null || memberType.Equals(TypeSymbol.Void))
		{
			var voidResult = ResolvedOptionalChainExpression.Void(chain, optionType, receiverType, payload.Type,
				memberKind, method, delegateType, exactMethodArguments, methodDefaults);
			context.FactsWriter.OptionalChains[chain] = voidResult;

			return voidResult;
		}

		// LiftOptional adds exactly one synthetic Option layer, even if the member
		// already returns Option<U>. The two presence states are independent.
		var resultOption = ResolveLiftedOption(memberType);
		if (resultOption is null)
			return CacheOptionalChainError(chain, OptionalChainBindingErrorKind.MemberNotFound, receiverType, payload.Type);

		var resolved = ResolvedOptionalChainExpression.Success(
			chain,
			optionType,
			receiverType,
			payload.Type,
			memberType,
			resultOption,
			memberKind,
			method,
			delegateType,
			lifts: true,
			fieldOrdinal: fieldOrdinal,
			hasExactMethodArguments: exactMethodArguments,
			methodDefaults: methodDefaults);
		context.FactsWriter.OptionalChains[chain] = resolved;

		return resolved;
	}

	/// <summary>
	/// Determines whether a candidate method takes a read-only borrowed pointer to the payload.
	/// </summary>
	private static bool IsReadOnlyPayloadReceiverCandidate(FunctionSymbol candidate, TypeSymbol payloadType)
	{
		if (candidate.Parameters.Count == 0)
		{
			return false;
		}

		if (candidate.Parameters[0].Type is not PointerTypeSymbol { IsMutable: false } receiver)
		{
			return false;
		}

		return receiver.ReferencedType.Equals(payloadType);
	}

	/// <summary>
	/// Returns <c>Option&lt;R&gt;</c> for a lifted member result of type <paramref name="memberType"/>.
	/// </summary>
	/// <remarks>
	/// One synthetic layer is always added, so a member that already returns <c>Option&lt;U&gt;</c> is
	/// typed <c>Option&lt;Option&lt;U&gt;&gt;</c> rather than collapsing back to <c>Option&lt;U&gt;</c>: the
	/// chain's own presence and the member's presence are independent facts and both must survive.
	/// </remarks>
	private UnionTypeSymbol? ResolveLiftedOption(TypeSymbol memberType)
	{
		return context.ResolveType($"Option<{memberType.Name}>") as UnionTypeSymbol;
	}

	/// <summary>
	/// Caches and reports a failed optional-chain binding result.
	/// </summary>
	private ResolvedOptionalChainExpression CacheOptionalChainError(
		OptionalChainExpressionSyntax chain,
		OptionalChainBindingErrorKind errorKind,
		TypeSymbol? receiverType,
		TypeSymbol? payloadType)
	{
		var error = ResolvedOptionalChainExpression.Error(chain, errorKind, receiverType, payloadType);
		context.FactsWriter.OptionalChains[chain] = error;
		ReportOptionalChainBindingError(error);

		return error;
	}

	/// <summary>
	/// Reports the primary diagnostic retained by an error-bound optional-chain operation.
	/// </summary>
	private void ReportOptionalChainBindingError(ResolvedOptionalChainExpression resolved)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		switch (resolved.ErrorKind)
		{
			case OptionalChainBindingErrorKind.ReceiverNotOption:
				var receiverMessage = $"Optional chaining requires Option<T> as the receiver; found '{resolved.ReceiverType?.Name ?? "unknown"}'";
				context.Diagnostics.Report(
					currentFileContext,
					resolved.Syntax.Receiver.Span,
					receiverMessage,
					DiagnosticIds.OptionalChainReceiverMustBeOptionFound);

				break;

			case OptionalChainBindingErrorKind.MemberNotFound:
				var memberMessage = $"Type '{resolved.PayloadType?.Name ?? "unknown"}' does not contain member '{resolved.Syntax.MemberName}'";
				context.Diagnostics.Report(
					currentFileContext,
					resolved.Syntax.Span,
					memberMessage,
					resolved.Syntax.IsInvocation
						? DiagnosticIds.NoOverloadOfFunctionMatchesArgumentTypes
						: DiagnosticIds.OptionalChainPayloadDoesNotContainMember);

				break;

			case OptionalChainBindingErrorKind.AmbiguousMember:
				var ambiguousMessage = $"Call to member '{resolved.Syntax.MemberName}' is ambiguous between multiple overloads.";
				context.Diagnostics.Report(
					currentFileContext,
					resolved.Syntax.Span,
					ambiguousMessage,
					DiagnosticIds.AmbiguousFunctionConversion);

				break;

			case OptionalChainBindingErrorKind.UnresolvedOperand:
				break;
		}
	}

	/// <summary>
	/// Returns the final canonical binary binding for the current validation context, creating it
	/// exactly once after declaration registration is complete. Error bindings are cached as final
	/// results as well, so repeated type queries cannot repeat overload search or diagnostics.
	/// </summary>
	private ResolvedBinaryExpression GetOrBindBinaryExpression(
		BinaryExpressionSyntax binary,
		SymbolTable scope,
		bool final = false,
		PreboundAssignmentRight? preboundRight = null)
	{
		if (context.Facts.BinaryExpressions.TryGetValue(binary, out var existing))
			return existing;

		var leftType = GetType(binary.Left, scope);
		var rightType = preboundRight is null ? GetType(binary.Right, scope) : preboundRight.Type;
		var resolved = BinaryExpressionBinder.Bind(context, binary, leftType, rightType);

		// A type probe can happen before a child call/lambda has itself been bound. Such an
		// incomplete result is not canonical: caching it would poison later validation with a
		// transient Error. Final validation, on the other hand, records failure as well as success.
		if (!final && resolved.ErrorKind == BinaryBindingErrorKind.UnresolvedOperand)
			return resolved;

		context.FactsWriter.BinaryExpressions.Add(binary, resolved);

		if (resolved.State == BinaryBindingState.Error)
		{
			ReportBinaryBindingError(resolved);
		}

		return resolved;
	}

	/// <summary>
	/// Reports the one primary diagnostic retained by a final error-bound binary operation.
	/// </summary>
	private void ReportBinaryBindingError(ResolvedBinaryExpression resolved)
	{
		switch (resolved.ErrorKind)
		{
			case BinaryBindingErrorKind.None:
			case BinaryBindingErrorKind.UnresolvedOperand:
				return;
			case BinaryBindingErrorKind.EnumIntegerMix:
				CheckEnumIntMismatch(resolved.LeftType, resolved.RightType, resolved.Syntax.Span);

				return;
		}

		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (resolved.ErrorKind == BinaryBindingErrorKind.DynamicStringConcatenation)
		{
			var message = "The `+` operator on strings is only allowed between compile-time constant strings (literals).";
			context.Diagnostics.Report(
				currentFileContext,
				resolved.Syntax.Span,
				message,
				DiagnosticIds.DynamicStringConcatenation);

			return;
		}

		if (resolved.ErrorKind == BinaryBindingErrorKind.OperatorOverloadNoMatch && resolved.ErrorOwnerType is { } owner)
		{
			var message = $"No '{resolved.Operator}' operator overload declared on '{owner.Name}' accepts operand type(s) {resolved.LeftType?.Name ?? "?"}, {resolved.RightType?.Name ?? "?"}.";
			context.Diagnostics.Report(
				currentFileContext,
				resolved.Syntax.Span,
				message,
				DiagnosticIds.OperatorNoMatch);

			return;
		}

		var fallbackMessage = $"Operator '{resolved.Operator}' is not valid/applicable for '{resolved.LeftType?.Name ?? "?"}' and '{resolved.RightType?.Name ?? "?"}'.";
		context.Diagnostics.Report(
			currentFileContext,
			resolved.Syntax.Span,
			fallbackMessage,
			DiagnosticIds.OperatorNoMatch);
	}

	/// <summary>
	/// Reports a compile-time-known invalid integer edge (division/remainder by zero, signed
	/// division overflow, or out-of-domain shift count) using the shared integer-edge classifier.
	/// </summary>
	private void ReportIntegerEdgeConstantFailure(BinaryExpressionSyntax binary, SymbolTable scope)
	{
		var resolved = GetOrBindBinaryExpression(binary, scope, final: true);
		var failure = IntegerEdgeSemantics.ClassifyConstantEdge(resolved, context);
		if (failure == IntegerEdgeConstantFailure.None)
			return;

		var (message, diagnosticId) = failure switch
		{
			IntegerEdgeConstantFailure.DivisionByZero => (
				"Division by zero is not allowed: the divisor is a compile-time constant zero.",
				DiagnosticIds.DivisionByZeroConstant),
			IntegerEdgeConstantFailure.SignedMinDivMinusOne => (
				"Signed division/remainder overflow is not allowed: the dividend is the minimum value of its type and the divisor is a compile-time constant -1.",
				DiagnosticIds.SignedMinDivisionOverflow),
			IntegerEdgeConstantFailure.InvalidShiftCount => (
				$"Invalid shift count: the shift count must be within [0, {resolved.GetIntegerEdgeValueBitWidth(context.Target)}) but is a compile-time constant.",
				DiagnosticIds.InvalidShiftCountConstant),
			_ => ("", "")
		};

		context.Diagnostics.Report(context.FileContexts[context.CurrentUnit!], binary.Span, message, diagnosticId);
	}

	/// <summary>
	/// Returns the semantic result type used by validation for an already parsed expression.
	/// </summary>
	/// <param name="expr">
	/// The expression to type.
	/// </param>
	/// <param name="scope">
	/// The scope the expression is evaluated in.
	/// </param>
	/// <param name="expectedType">
	/// The surrounding target type, when the position supplies one. Forwarded only to the
	/// context-typed forms; see <see cref="Check"/>.
	/// </param>
	public TypeSymbol? GetType(
		ExpressionSyntax expr,
		SymbolTable scope,
		TypeSymbol? expectedType = null)
	{
		return expr switch
		{
			IdentifierExpressionSyntax identifier =>
				(scope.Lookup(identifier.Name) as VariableSymbol)?.Type
				?? context.ResolveGlobalReference(identifier.Name, out _)?.Type,
			IntegerLiteralExpressionSyntax integerLiteral =>
				TypeSymbol.IntegerLiteralType(integerLiteral.Value, integerLiteral.LiteralType),
			DoubleLiteralExpressionSyntax doubleLiteral =>
				doubleLiteral.IsFloat ? TypeSymbol.Float : TypeSymbol.Double,
			BooleanLiteralExpressionSyntax => TypeSymbol.Bool,
			NullLiteralExpressionSyntax => TypeSymbol.Null,
			StringLiteralExpressionSyntax => TypeSymbol.String,
			InterpolatedStringExpressionSyntax interpolation =>
				context.Facts.StringInterpolations.ContainsKey(interpolation)
					? TypeSymbol.String
					: null,
			CharacterLiteralExpressionSyntax => TypeSymbol.Char,
			SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax => TypeSymbol.NUInt,
			CallExpressionSyntax call =>
				context.Facts.StringCalls.TryGetValue(call, out var stringCall)
					? stringCall.ResultType
					: context.Facts.Calls.TryGetValue(call, out var resolved)
						? resolved.ReturnType
						: context.Facts.DelegateCalls.TryGetValue(call, out var resolvedDelegate)
							? resolvedDelegate.ReturnType
							: null,
			LambdaExpressionSyntax lambda =>
				context.Facts.Lambdas.TryGetValue(lambda, out var lambdaInfo)
					? lambdaInfo.Delegate
					: null,
			MemberAccessExpressionSyntax memberAccess =>
				CheckMemberAccessExpression(memberAccess, scope, expectedType),
			BorrowExpressionSyntax borrow =>
				context.GetReferenceType(GetType(borrow.Expression, scope) ?? TypeSymbol.Int, borrow.IsMutable),
			StructInitializationExpressionSyntax structInitializer =>
				GetOrBindStructInitializer(structInitializer, scope),
			HeapAllocationExpressionSyntax heap => GetType(heap.Expression, scope),
			HeapArrayAllocationExpressionSyntax heapArray =>
				new SliceTypeSymbol(context.ResolveType(heapArray.ElementTypeName)!),
			IndexExpressionSyntax index => GetType(index.Left, scope) switch
			{
				ArrayTypeSymbol array => array.ElementType,
				SliceTypeSymbol slice => slice.ElementType,
				// `T*[i]` is normal indexed storage over the pointee and yields `T`. Raw-pointer
				// indexing deliberately resolves no bounds/null policy here; unchecked C-style
				// pointer arithmetic is the whole point of the form.
				RawPointerTypeSymbol rawPointer => rawPointer.ElementType,
				_ => null
			},
			ArrayInitializationExpressionSyntax arrayInitializer =>
				CheckArrayInitialization(arrayInitializer, scope),
			ArrayReplicationExpressionSyntax arrayReplication =>
				CheckArrayReplication(arrayReplication, scope),
			ParenthesizedStructInitializerExpressionSyntax parenthesized =>
				parenthesized.ResolvedStructTypeName is not null
					? context.ResolveType(parenthesized.ResolvedStructTypeName)
					: null,
			TernaryExpressionSyntax ternary => CheckTernaryExpression(ternary, scope),
			CoalesceExpressionSyntax coalesce =>
				GetOrBindCoalesceExpression(coalesce, scope, expectedType).ResultType,
			OptionalChainExpressionSyntax chain => GetOrBindOptionalChain(chain, scope).ResultType,
			VoidLiteralExpressionSyntax => TypeSymbol.Void,
			DefaultExpressionSyntax defaultExpr =>
				defaultExpr.TypeName is not null
					? context.ResolveType(defaultExpr.TypeName)
					: ResolveBareDefaultType(defaultExpr),
			UnaryExpressionSyntax unary => GetUnaryExpressionType(unary, scope),
			AsmExpressionSyntax asmExpr => InlineAsm.GetResultType(asmExpr, scope),
			NameofExpressionSyntax => TypeSymbol.String,
			TypeofExpressionSyntax => context.ResolveType("Type"),
			IsPatternExpressionSyntax => TypeSymbol.Bool,
			BinaryExpressionSyntax binary => GetOrBindBinaryExpression(binary, scope).ResultType,
			_ => null
		};
	}

	/// <summary>
	/// Target-types a lambda against an expected DelegateTypeSymbol (§4 contextual lambda
	/// typing): parameters bind positionally from the delegate signature, and the body is
	/// validated against the delegate's return type. Records the binding in
	/// <see cref="BindingContext.Facts.Lambdas"/> for the emitter.
	/// </summary>
	public void CheckTargetTypedLambda(LambdaExpressionSyntax lam, DelegateTypeSymbol delegateType, SymbolTable scope)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (lam.CaptureMode == LambdaCaptureMode.RefVar)
		{
			// 'refvar' is parsed but deliberately unsupported for lambdas (§6, §21.4):
			// there is no mutable-borrow semantics for closure environments in this increment.
			var message = "'refvar (...) =>' lambda mode is not supported: use 'move', 'ref', or default (immutable copy) capture.";
			context.Diagnostics.Report(
				currentFileContext,
				lam.Span,
				message,
				DiagnosticIds.RefvarLambdaModeUnsupported);

			return;
		}

		if (lam.Parameters.Count != delegateType.Parameters.Count)
		{
			var message = $"Lambda has {lam.Parameters.Count} parameter(s) but delegate '{delegateType.Name}' expects {delegateType.Parameters.Count}.";
			context.Diagnostics.Report(
				currentFileContext,
				lam.Span,
				message,
				DiagnosticIds.LambdaParameterTypeMismatch);

			return;
		}

		// Declare lambda parameters in a child scope, resolving explicit types against
		// the delegate's signature. Positional types dominate any explicit annotations.
		var lambdaScope = new SymbolTable(scope);

		for (var i = 0; i < lam.Parameters.Count; i++)
		{
			var lambdaParam = lam.Parameters[i];
			var delegateParam = delegateType.Parameters[i];

			if (lambdaParam.ExplicitType is not null)
			{
				var annotatedType = context.ResolveType(lambdaParam.ExplicitType);
				if (annotatedType is null)
				{
					var message = $"Unknown type '{lambdaParam.ExplicitType}' in lambda parameter.";
					context.Diagnostics.Report(
						currentFileContext,
						lambdaParam.Span,
						message,
						DiagnosticIds.UnknownTypeInLambdaParameter);
				}
				else if (!annotatedType.Equals(delegateParam.Type))
				{
					var message = $"Lambda parameter '{lambdaParam.Name}' has type '{annotatedType.Name}' but delegate '{delegateType.Name}' declares '{delegateParam.Type.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						lambdaParam.Span,
						message,
						DiagnosticIds.LambdaParameterTypeMismatch);
				}
			}

			lambdaScope.Declare(new VariableSymbol(lambdaParam.Name, delegateParam.Type, isMutable: false)
			{
				IsInitialized = true,
				Origin = OriginKind.Parameter,
			});
		}

		var binding = new LambdaBindingInfo
		{
			Delegate = delegateType,
			CaptureMode = lam.CaptureMode,
			ParameterTypes = [.. delegateType.Parameters.Select(parameter => parameter.Type)],
			ReturnType = delegateType.ReturnType,
			BodyIsValueExpression = lam.BodyKind == LambdaBodyKind.Expression,
		};
		context.FactsWriter.Lambdas[lam] = binding;
		var captures = new LambdaCaptureFrame(scope);
		_lambdaCaptures.Push(captures);

		// Unsafe usage inside a lambda body belongs to that nested callable, never to the
		// syntactically enclosing function (§ nested callable ownership).
		var prevCallableBody = _validation.CurrentCallableBody;
		_validation.CurrentCallableBody = lam;

		try
		{
			if (lam.ExpressionBody is not null)
			{
				Check(lam.ExpressionBody, lambdaScope);
				var bodyType = GetType(lam.ExpressionBody, lambdaScope);
				if (bodyType != null && !bodyType.Equals(delegateType.ReturnType))
				{
					var message = $"Lambda body has type '{bodyType.Name}' but delegate '{delegateType.Name}' returns '{delegateType.ReturnType.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						lam.ExpressionBody.Span,
						message,
						DiagnosticIds.LambdaReturnTypeMismatch);
				}
			}
			else if (lam.BlockBody is not null)
			{
				var prevLambdaReturn = _validation.LambdaReturnType;
				_validation.LambdaReturnType = delegateType.ReturnType;
				var prevUnsafeDepth = _validation.UnsafeDepth;

				// Lambda bodies are validated as safe-callable bodies (§21.3): the enclosing
				// function's unsafe context must not leak into the lambda.
				_validation.UnsafeDepth = 0;

				try
				{
					CheckBlock(lam.BlockBody, lambdaScope, _validation.EnclosingFunction!);
				}
				finally
				{
					_validation.LambdaReturnType = prevLambdaReturn;
					_validation.UnsafeDepth = prevUnsafeDepth;
				}

				if (!delegateType.ReturnType.Equals(TypeSymbol.Void) && !EndsWithReturn(lam.BlockBody))
				{
					var message = $"Lambda body does not end with a return statement but delegate '{delegateType.Name}' returns '{delegateType.ReturnType.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						lam.BlockBody.Span,
						message,
						DiagnosticIds.LambdaReturnTypeMismatch);
				}
			}
		}
		finally
		{
			_validation.CurrentCallableBody = prevCallableBody;
			_lambdaCaptures.Pop();
			binding.CaptureSources = Array.AsReadOnly(captures.Captures.Values.ToArray());
		}
	}

	/// <summary>
	/// Converts a function/method group reference (identifier, or receiver-qualified member)
	/// to a target delegate type via contextual overload resolution (§22). Records the chosen
	/// <see cref="FunctionSymbol"/> in <see cref="BindingContext.Facts.FunctionConversions"/>.
	/// </summary>
	public void CheckFunctionGroupConversion(ExpressionSyntax groupRef, DelegateTypeSymbol delegateType, SymbolTable scope)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var candidates = new List<FunctionSymbol>();

		switch (groupRef)
		{
			case IdentifierExpressionSyntax id:
				Overloads.GatherCandidates(id.Name, candidates);
				break;
			case MemberAccessExpressionSyntax memberAccess when IsMethodGroupReference(memberAccess, scope):
				{
					var receiverType = GetType(memberAccess.Expression, scope);
					if (receiverType is PointerTypeSymbol pointer)
					{
						receiverType = pointer.ReferencedType;
					}

					if (receiverType is null)
						return;

					var extensionCandidates = context
						.GetExtensionMethodCandidates(receiverType, context.CurrentUnit, memberAccess.MemberName)
						.Select(candidate => candidate.Function);
					candidates.AddRange(extensionCandidates);
					break;
				}
		}

		var isBoundMethod = groupRef is MemberAccessExpressionSyntax;
		var matches = candidates
			.Where(function => MatchesDelegateSignature(function, isBoundMethod, delegateType))
			.ToList();
		if (matches.Any(function => function.IsBuiltin))
		{
			ReportBuiltinMethodGroupAsDelegate(groupRef.Span, groupRef.ToString() ?? string.Empty, delegateType.Name);

			return;
		}

		if (matches.Count == 0)
		{
			var message = $"No function or method group named '{groupRef.ToString()}' matches delegate '{delegateType.Name}'.";
			context.Diagnostics.Report(currentFileContext, groupRef.Span, message, DiagnosticIds.InvalidFunctionConversion);

			return;
		}

		if (matches.Count > 1)
		{
			var names = string.Join(", ", matches.Select(function => function.Name));
			var message = $"Function or method group '{groupRef.ToString()}' is ambiguous for delegate '{delegateType.Name}': {names}";
			context.Diagnostics.Report(currentFileContext, groupRef.Span, message, DiagnosticIds.AmbiguousFunctionConversion);

			return;
		}

		var selected = matches[0];

		// A bound-method delegate stores a context pointer to its receiver and may invoke it later,
		// which would require an exclusive mutable borrow-lock for the delegate's whole live range.
		// That contract is not defined yet, so a bound method whose *effective* receiver is mutable
		// (an explicit 'refvar this', or an unmarked extension the body analysis inferred as mutating)
		// is rejected here. The check reads the resolved symbol's receiver mutability rather than the
		// source spelling, so an inferred mutation cannot bypass the restriction.
		if (RequiresMutableReceiverDelegate(isBoundMethod, selected))
		{
			var message = "Receiver delegation via 'refvar this' is unsupported for bound-method delegates.";
			context.Diagnostics.Report(currentFileContext, groupRef.Span, message, DiagnosticIds.RefvarThisDelegation);

			return;
		}

		if (!delegateType.IsNative && selected.RequiresNoAliasPrecondition)
		{
			// A safe delegate can be stored and invoked after construction. Checking
			// only the conversion site's unsafe depth would silently erase the
			// [NoAlias] precondition at all later indirect calls.
			var message = "A function with [NoAlias] reference parameters cannot be converted to a safe delegate; its caller must satisfy an unsafe noalias contract.";
			context.Diagnostics.Report(currentFileContext, groupRef.Span, message, DiagnosticIds.NoAliasSafeDelegateConversion);

			return;
		}

		context.FactsWriter.FunctionConversions[groupRef] = selected;
	}

	/// <summary>
	/// Determines whether the function matches the target delegate's parameter count, return type,
	/// and positional parameter types.
	/// </summary>
	private static bool MatchesDelegateSignature(FunctionSymbol function, bool isBoundMethod, DelegateTypeSymbol delegateType)
	{
		if (function.IsVariadic)
		{
			return false;
		}

		var signatureParams = HasBoundThisParameter(function, isBoundMethod)
			? function.Parameters.Skip(1).ToList()
			: function.Parameters;
		if (signatureParams.Count != delegateType.Parameters.Count)
		{
			return false;
		}

		if (!function.ReturnType.Equals(delegateType.ReturnType))
		{
			return false;
		}

		return signatureParams
			.Zip(
				delegateType.Parameters,
				(parameter, delegateParameter) => parameter.Type.Equals(delegateParameter.Type))
			.All(match => match);
	}

	/// <summary>
	/// Determines whether the callable exposes a synthetic bound `this` parameter to skip.
	/// </summary>
	private static bool HasBoundThisParameter(FunctionSymbol function, bool isBoundMethod)
	{
		if (!isBoundMethod)
		{
			return false;
		}

		if (function.Parameters.Count == 0)
		{
			return false;
		}

		return function.Parameters[0].Name == "this";
	}

	/// <summary>
	/// Determines whether a bound-method delegate would capture a mutable receiver.
	/// </summary>
	private static bool RequiresMutableReceiverDelegate(bool isBoundMethod, FunctionSymbol function)
	{
		if (!HasBoundThisParameter(function, isBoundMethod))
		{
			return false;
		}

		return function.Parameters[0].Type is PointerTypeSymbol { IsMutable: true };
	}

	/// <summary>
	/// Determines whether the operand of unary '&amp;' denotes a visible function group rather than
	/// ordinary value storage. This keeps raw data-address semantics separate from target-typed
	/// native function addresses without introducing a second syntax node.
	/// </summary>
	private bool IsFunctionAddressOperand(ExpressionSyntax operand, SymbolTable scope)
	{
		if (operand is IdentifierExpressionSyntax id)
		{
			if (Calls.IsKnownVariable(id, scope))
				return false;

			if (Overloads.HasCandidates(id.Name))
				return true;

			var mangledTemplate = context.GetMangledName(id.Name, context.CurrentNamespace);

			return IsGenericFunctionTemplateName(id.Name, mangledTemplate);
		}

		if (operand is MemberAccessExpressionSyntax member)
		{
			var name = GetQualifiedMemberPath(member);
			if (name is not null)
			{
				var candidates = new List<FunctionSymbol>();
				Overloads.GatherCandidates(name, candidates);

				if (candidates.Count > 0)
					return true;
			}

			// A bound extension method is a callable group, but it cannot become a raw native
			// function pointer because doing so would lose its receiver/context. Recognize it here
			// so the dedicated function-address diagnostic is emitted instead of a data-address path.
			return IsMethodGroupReference(member, scope);
		}

		return false;
	}

	/// <summary>
	/// Determines whether either the mangled or source function name identifies a generic function template.
	/// </summary>
	private bool IsGenericFunctionTemplateName(string name, string mangledTemplate)
	{
		if (context.GenericFunctionTemplates.ContainsKey(mangledTemplate))
		{
			return true;
		}

		return context.GenericFunctionTemplates.ContainsKey(name);
	}

	/// <summary>
	/// Contextually resolves one <c>&amp;Function</c> expression against an expected nominal native
	/// delegate and records the exact function selected for code generation.
	/// </summary>
	private void BindNativeFunctionAddress(
		UnaryExpressionSyntax address,
		DelegateTypeSymbol delegateType,
		SymbolTable scope)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var unsafeMessage = "Taking a native function address requires an unsafe context.";
		_validation.RequireUnsafe(
			context,
			address,
			UnsafeUsageKind.NativeFunctionAddress,
			unsafeMessage,
			DiagnosticIds.FunctionAddressRequiresUnsafe);

		var candidates = new List<FunctionSymbol>();
		var isBoundMethod = false;

		switch (address.Operand)
		{
			case IdentifierExpressionSyntax id:
				{
					var mangledTemplate = context.GetMangledName(id.Name, context.CurrentNamespace);
					if (IsGenericFunctionTemplateName(id.Name, mangledTemplate))
					{
						var message = $"Taking the address of generic function '{id.Name}' is not supported in this increment.";
						context.Diagnostics.Report(
							currentFileContext,
							address.Span,
							message,
							DiagnosticIds.FunctionAddressGeneric);

						return;
					}

					Overloads.GatherCandidates(id.Name, candidates);
					break;
				}

			case MemberAccessExpressionSyntax member:
				{
					var qualifiedName = GetQualifiedMemberPath(member);
					if (qualifiedName is not null)
					{
						Overloads.GatherCandidates(qualifiedName, candidates);
					}

					if (candidates.Count == 0 && IsMethodGroupReference(member, scope))
					{
						isBoundMethod = true;
						var receiverType = GetType(member.Expression, scope);
						if (receiverType is PointerTypeSymbol pointer)
						{
							receiverType = pointer.ReferencedType;
						}

						if (receiverType is not null)
						{
							var extensionCandidates = context
								.GetExtensionMethodCandidates(receiverType, context.CurrentUnit, member.MemberName)
								.Select(candidate => candidate.Function);
							candidates.AddRange(extensionCandidates);
						}
					}

					break;
				}
		}

		if (isBoundMethod)
		{
			if (candidates.Any(function => function.IsBuiltin))
			{
				var message = $"Builtin method '{address.Operand}' has no executable body and cannot be used as a function address for delegate '{delegateType.Name}'.";
				context.Diagnostics.Report(
					currentFileContext,
					address.Span,
					message,
					DiagnosticIds.BuiltinCallableNotDelegate);
			}
			else
			{
				var message = "A bound method cannot be converted to a native function pointer because it requires receiver state.";
				context.Diagnostics.Report(
					currentFileContext,
					address.Span,
					message,
					DiagnosticIds.FunctionAddressNotAddressable);
			}

			return;
		}

		var addressable = candidates
			.Where(IsNativeAddressableFunction)
			.ToList();
		if (addressable.Count == 0)
		{
			var message = "Function is not addressable as a native callback. Use an imported extern, expose extern, or unsafe native-ABI Cvolo function.";
			context.Diagnostics.Report(
				currentFileContext,
				address.Span,
				message,
				DiagnosticIds.FunctionAddressNotAddressable);

			return;
		}

		var signatureMatches = addressable
			.Where(function => NativeFunctionSignatureMatches(function, delegateType))
			.ToList();
		if (signatureMatches.Count == 0)
		{
			var message = $"No addressable function matches native delegate '{delegateType.Name}' parameter and return types.";
			context.Diagnostics.Report(
				currentFileContext,
				address.Span,
				message,
				DiagnosticIds.FunctionAddressSignatureMismatch);

			return;
		}

		var conventionMatches = signatureMatches
			.Where(function => string.Equals(
				GetSourceCallingConvention(function),
				delegateType.CallingConvention,
				StringComparison.Ordinal))
			.ToList();
		if (conventionMatches.Count == 0)
		{
			var message = $"Function calling convention does not match native delegate '{delegateType.Name}' ({delegateType.CallingConvention}).";
			context.Diagnostics.Report(
				currentFileContext,
				address.Span,
				message,
				DiagnosticIds.FunctionAddressCallingConventionMismatch);

			return;
		}

		if (conventionMatches.Count > 1)
		{
			var message = "Function address is ambiguous for the expected native delegate signature.";
			context.Diagnostics.Report(
				currentFileContext,
				address.Span,
				message,
				DiagnosticIds.FunctionAddressOverloadAmbiguous);

			return;
		}

		var selected = conventionMatches[0];
		var callbackParameters = delegateType.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();
		var transportMatches = context.AbiPlans.MatchesNativeCallback(
			selected,
			delegateType.ReturnType,
			callbackParameters,
			delegateType.CallingConvention);
		if (!transportMatches)
		{
			var message = $"Function transport does not match native delegate '{delegateType.Name}' on the selected target.";
			context.Diagnostics.Report(
				currentFileContext,
				address.Span,
				message,
				DiagnosticIds.FunctionAddressSignatureMismatch);

			return;
		}

		context.FactsWriter.NativeFunctionAddresses[address] = (selected, delegateType);
	}

	/// <summary>
	/// Determines whether the function matches the delegate's parameter and return type identities.
	/// </summary>
	private static bool NativeFunctionSignatureMatches(FunctionSymbol function, DelegateTypeSymbol delegateType)
	{
		if (function.IsVariadic || function.Parameters.Count != delegateType.Parameters.Count)
			return false;

		if (!function.ReturnType.Identity.Equals(delegateType.ReturnType.Identity))
			return false;

		for (var i = 0; i < function.Parameters.Count; i++)
		{
			if (!function.Parameters[i].Type.Identity.Equals(delegateType.Parameters[i].Type.Identity))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Determines whether the function is exported or native-ABI callable from a native callback slot.
	/// </summary>
	private static bool IsNativeAddressableFunction(FunctionSymbol function)
	{
		if (function.IsExtern)
		{
			return true;
		}

		if (function.IsExported)
		{
			return true;
		}

		return function.IsNativeAbi;
	}

	/// <summary>
	/// Returns the source calling convention of the function, defaulting to the C convention.
	/// </summary>
	private static string GetSourceCallingConvention(FunctionSymbol function)
	{
		return function.CallingConvention ?? "C";
	}

	/// <summary>
	/// Reconstructs a dotted qualified member name when the expression is purely identifier or member access.
	/// </summary>
	private static string? GetQualifiedMemberPath(ExpressionSyntax expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => identifier.Name,
			MemberAccessExpressionSyntax member when GetQualifiedMemberPath(member.Expression) is { } prefix =>
				$"{prefix}.{member.MemberName}",
			_ => null
		};
	}

	/// <summary>
	/// Checks an expression that supplies a delegate-typed value: target-typed lambdas,
	/// function/method group conversions, rejected null literals, or a plain value expression.
	/// Shared by variable declarations, struct/union member initializers, and parameter passes.
	/// </summary>
	public void CheckDelegateValue(ExpressionSyntax expr, DelegateTypeSymbol delegateType, SymbolTable scope)
	{
		CheckDelegateValue(expr, delegateType, scope, out _);
	}

	/// <summary>
	/// Exposes the actual type of an already typed delegate operand to
	/// aggregate binding. Contextual conversions remain separate facts.
	/// </summary>
	private void CheckDelegateValue(
		ExpressionSyntax expr,
		DelegateTypeSymbol delegateType,
		SymbolTable scope,
		out TypeSymbol? valueType)
	{
		valueType = null;

		if (expr is UnaryExpressionSyntax { Operator: "&" } functionAddress)
		{
			if (IsFunctionAddressOperand(functionAddress.Operand, scope))
			{
				if (functionAddress.Operand is MemberAccessExpressionSyntax addressMember)
				{
					if (IsBuiltinExtensionMethodGroup(addressMember, scope))
					{
						ReportBuiltinMethodGroupAsDelegate(addressMember.Span, addressMember.ToString() ?? string.Empty, delegateType.Name);

						return;
					}
				}

				if (!delegateType.IsNative)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Function addresses can only be converted to native delegates; '{delegateType.Name}' is a safe delegate.";
					context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.SafeNativeDelegateConversion);

					return;
				}

				BindNativeFunctionAddress(functionAddress, delegateType, scope);
				valueType = delegateType;

				return;
			}
		}

		if (expr is LambdaExpressionSyntax targetLambda)
		{
			if (delegateType.IsNative)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Native delegate '{delegateType.Name}' cannot be created from a safe lambda; use the address of a compatible native-ABI function.";
				context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.InvalidFunctionConversion);
			}
			else
			{
				CheckTargetTypedLambda(targetLambda, delegateType, scope);
				valueType = delegateType;
			}
		}
		else if (expr is NullLiteralExpressionSyntax)
		{
			if (!delegateType.IsNative)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Cannot initialize delegate '{delegateType.Name}' with 'null'; delegates are non-null values.";
				context.Diagnostics.Report(currentFileContext, expr.Span, message, DiagnosticIds.NullLiteralForDelegate);
			}
			else
			{
				valueType = delegateType;
			}
		}
		else if (expr is IdentifierExpressionSyntax groupId && IsFunctionGroupIdentifier(groupId, scope))
		{
			if (delegateType.IsNative)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Native delegate '{delegateType.Name}' requires an explicit function address; use '&{groupId.Name}'.";
				context.Diagnostics.Report(currentFileContext, groupId.Span, message, DiagnosticIds.InvalidFunctionConversion);
			}
			else
			{
				CheckFunctionGroupConversion(groupId, delegateType, scope);
				valueType = delegateType;
			}
		}
		else if (expr is MemberAccessExpressionSyntax groupMember && IsMethodGroupReference(groupMember, scope))
		{
			if (IsBuiltinExtensionMethodGroup(groupMember, scope))
			{
				ReportBuiltinMethodGroupAsDelegate(groupMember.Span, groupMember.ToString() ?? string.Empty, delegateType.Name);

				return;
			}

			if (delegateType.IsNative)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Native delegate '{delegateType.Name}' requires an explicit function address ('&Function'); implicit function-group conversion is not defined.";
				context.Diagnostics.Report(currentFileContext, groupMember.Span, message, DiagnosticIds.InvalidFunctionConversion);
			}
			else
			{
				CheckFunctionGroupConversion(groupMember, delegateType, scope);
				valueType = delegateType;
			}
		}
		else
		{
			Check(expr, scope);
			var actualType = GetType(expr, scope);
			if (actualType is DelegateTypeSymbol actualDelegate)
			{
				valueType = actualDelegate;
				ReportDelegateConversionMismatch(expr.Span, delegateType, actualDelegate);
			}
		}
	}

	/// <summary>
	/// Determines whether an identifier is an unshadowed function group with known candidates.
	/// </summary>
	private bool IsFunctionGroupIdentifier(IdentifierExpressionSyntax identifier, SymbolTable scope)
	{
		if (Calls.IsKnownVariable(identifier, scope))
		{
			return false;
		}

		return Overloads.HasCandidates(identifier.Name);
	}

	/// <summary>
	/// Determines whether the member access names a builtin extension method group.
	/// </summary>
	private bool IsBuiltinExtensionMethodGroup(MemberAccessExpressionSyntax memberAccess, SymbolTable scope)
	{
		var receiverType = GetType(memberAccess.Expression, scope);
		if (receiverType is PointerTypeSymbol pointer)
		{
			receiverType = pointer.ReferencedType;
		}

		if (receiverType is null)
			return false;

		return context.GetExtensionMethodCandidates(receiverType, context.CurrentUnit, memberAccess.MemberName)
			.Any(candidate => candidate.Function.IsBuiltin);
	}

	/// <summary>
	/// Reports a builtin method group used where a delegate conversion requires an executable body.
	/// </summary>
	private void ReportBuiltinMethodGroupAsDelegate(TextSpan span, string expression, string delegateName)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"Builtin method '{expression}' has no executable body and cannot be converted to delegate '{delegateName}'.";
		context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.BuiltinCallableNotDelegate);
	}

	/// <summary>
	/// Determines whether the member access names a zero-argument-this extension member on the
	/// receiver's type (a bound-method group) rather than a struct or union field.
	/// </summary>
	public bool IsMethodGroupReference(MemberAccessExpressionSyntax ma, SymbolTable scope)
	{
		// Namespace-qualified globals are values, not method groups. Resolve the full
		// access before inspecting its receiver so namespace prefixes are not checked
		// as ordinary variables (for example: System.Math.Int.MaxValue).
		if (TryResolveNamespaceGlobal(ma, scope, out _))
			return false;

		var receiverType = GetType(ma.Expression, scope);
		if (receiverType is PointerTypeSymbol pointer)
		{
			receiverType = pointer.ReferencedType;
		}

		if (receiverType is null)
			return false;

		if (receiverType is StructTypeSymbol structType && structType.FindField(ma.MemberName) is not null)
			return false;

		if (receiverType is UnionTypeSymbol unionType && unionType.FindField(ma.MemberName) is not null)
			return false;

		return context.GetExtensionMethodCandidates(receiverType, context.CurrentUnit, ma.MemberName).Count > 0;
	}

	/// <summary>
	/// Returns the root identifier of a nested member or borrow expression when present.
	/// </summary>
	public string? GetBaseIdentifierName(ExpressionSyntax expr)
	{
		if (expr is IdentifierExpressionSyntax identifier)
			return identifier.Name;

		if (expr is MemberAccessExpressionSyntax member)
			return GetBaseIdentifierName(member.Expression);

		if (expr is BorrowExpressionSyntax borrow)
			return GetBaseIdentifierName(borrow.Expression);

		return null;
	}

	/// <summary>
	/// Validates array replication and returns the resulting fixed-array type.
	/// </summary>
	private TypeSymbol? CheckArrayReplication(ArrayReplicationExpressionSyntax expr, SymbolTable scope)
	{
		var valueType = GetType(expr.Value, scope) ?? TypeSymbol.Int;

		if (expr.Count is IntegerLiteralExpressionSyntax countLiteral)
		{
			return new ArrayTypeSymbol(valueType, checked((int)countLiteral.Value));
		}

		return new ArrayTypeSymbol(valueType, 0);
	}

	/// <summary>
	/// Validates union aggregate initialization shared by explicit and contextual forms.
	/// </summary>
	private TypeSymbol? CheckUnionInitialization(
		UnionTypeSymbol unionType,
		IReadOnlyList<MemberInitializerSyntax> initializers,
		SymbolTable scope,
		TextSpan initializerSpan)
	{
		if (initializers.Count != 1)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Union initialization of '{unionType.Name}' must specify exactly one variant.";
			context.Diagnostics.Report(
				currentFileContext,
				initializerSpan,
				message,
				DiagnosticIds.UnionInitializationOfMustSpecifyExactlyOneVariant);

			return unionType;
		}

		var init = initializers[0];
		context.FactsWriter.TaggedInitializers.Remove(init);
		context.FactsWriter.RawUnionInitializers.Remove(init);
		var diagnosticCount = context.Diagnostics.Diagnostics.Count;
		var field = unionType.FindField(init.MemberName);
		if (field is null)
		{
			// A declared but invalid member owns its error on the type declaration.
			if (context.TryFindInvalidAggregateMember(unionType.Name, init.MemberName, isUnion: true, out _))
				return null;

			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Union '{unionType.Name}' does not contain variant '{init.MemberName}'";
			context.Diagnostics.Report(currentFileContext, init.Span, message, DiagnosticIds.UnionDoesNotContainVariant);

			return unionType;
		}

		if (IsInaccessiblePrivateFieldLiteral(field.Visibility, unionType))
		{
			ReportPrivateFieldLiteralInit(init.Span, init.MemberName);
		}

		TypeSymbol? delegateValueType = null;

		if (init.Expression is DefaultExpressionSyntax slotDefault)
		{
			// A default expression directly occupying a field slot is
			// target-typed to the field type. A union variant slot is not a struct field,
			// so it keeps General formation semantics (no embedded raw-pointer privilege).
			BindFieldSlotDefault(slotDefault, field.Type, unionType.Name, init.MemberName, scope, GeneralFormationContext.Instance);
		}
		else if (init.Expression is ParenthesizedStructInitializerExpressionSyntax nested)
		{
			nested.ResolvedStructTypeName = field.Type.Name;
			CheckParenthesizedStructInitialization(nested, scope);
		}
		else if (field.Type is DelegateTypeSymbol delegateFieldType)
		{
			CheckDelegateValue(init.Expression, delegateFieldType, scope, out delegateValueType);
		}
		else
		{
			Check(init.Expression, scope);
		}

		// Delegate fields are target-typed against the declared member type; the
		// group/lambda check above already verified assignability. Defaults were
		// checked against the field type inside BindFieldSlotDefault.
		var isDelegateOrDefault = field.Type is DelegateTypeSymbol || init.Expression is DefaultExpressionSyntax;
		var initType = isDelegateOrDefault ? null : GetType(init.Expression, scope);
		if (initType is not null && !TypesAssignable(field.Type, initType))
		{
			if (!IsValidNullFieldValue(field.Type, initType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];

				if (_validation.UnsafeDepth > 0 && initType.Equals(TypeSymbol.Null))
				{
					context.Diagnostics.Report(
						currentFileContext,
						init.Span,
						NullLiteralRequiresPointerTypeMessage,
						DiagnosticIds.TheNullLiteralRequiresAPointerTypeOptionOrRawPointer);
				}
				else
				{
					var message = $"Cannot initialize field '{init.MemberName}' of type '{field.Type.Name}' with value of type '{initType.Name}'";
					context.Diagnostics.Report(
						currentFileContext,
						init.Span,
						message,
						DiagnosticIds.CannotInitializeFieldOfTypeWithValueOfType);
				}
			}
		}

		if (context.HasInvalidAggregateMembers(unionType.Name, isUnion: true))
			return null;

		// Delegate validation can supply an exact already typed value without
		// rechecking the expression or changing contextual conversion rules.
		var selectedType = delegateValueType ?? initType;

		if (init.Expression is NullLiteralExpressionSyntax && IsValidNullFieldValue(field.Type, TypeSymbol.Null))
		{
			selectedType = field.Type;
		}

		var exactReferenceQualification = IsExactReferenceQualification(field.Type, selectedType);
		if (CanRecordUnionInitializer(unionType, diagnosticCount, field.Type, selectedType, exactReferenceQualification))
		{
			var ordinal = Array.IndexOf(unionType.Fields.ToArray(), field);
			if (ordinal >= 0)
			{
				var bindings = unionType.IsUnsafe ? context.FactsWriter.RawUnionInitializers : context.FactsWriter.TaggedInitializers;
				bindings[init] = (unionType, ordinal);
			}
		}

		return unionType;
	}

	/// <summary>
	/// Determines whether the initializer value has the exact field type or only a safe reference downcast.
	/// </summary>
	private static bool IsExactReferenceQualification(TypeSymbol targetType, TypeSymbol? selectedType)
	{
		if (targetType is not PointerTypeSymbol { IsMutable: false } immutableReference)
		{
			return false;
		}

		if (selectedType is not PointerTypeSymbol { IsMutable: true } mutableReference)
		{
			return false;
		}

		return immutableReference.ReferencedType.Equals(mutableReference.ReferencedType);
	}

	/// <summary>
	/// Determines whether a union initializer can record its selected variant without dependent or changed state.
	/// </summary>
	private bool CanRecordUnionInitializer(
		UnionTypeSymbol unionType,
		int diagnosticCount,
		TypeSymbol fieldType,
		TypeSymbol? selectedType,
		bool exactReferenceQualification)
	{
		if (unionType.Identity.IsDependent)
		{
			return false;
		}

		if (context.Diagnostics.Diagnostics.Count != diagnosticCount)
		{
			return false;
		}

		if (selectedType is null)
		{
			return false;
		}

		if (fieldType.Equals(selectedType))
		{
			return true;
		}

		return exactReferenceQualification;
	}

	/// <summary>
	/// Validates positional aggregate initialization against declaration field order.
	/// </summary>
	private void CheckParenthesizedStructInitialization(ParenthesizedStructInitializerExpressionSyntax expr, SymbolTable scope)
	{
		context.FactsWriter.StructInitializers.Remove(expr);
		var expectedTypeMessage = "Contextual initializer '(Member: value)' requires an expected struct or union type.";

		if (expr.ResolvedStructTypeName is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(
				currentFileContext,
				expr.Span,
				expectedTypeMessage,
				DiagnosticIds.ContextualInitializerRequiresExpectedType);

			return;
		}

		var type = context.ResolveType(expr.ResolvedStructTypeName);
		if (type is UnionTypeSymbol unionType)
		{
			CheckUnionInitialization(unionType, expr.Initializers, scope, expr.Span);

			return;
		}

		if (type is not StructTypeSymbol structType)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(
				currentFileContext,
				expr.Span,
				expectedTypeMessage,
				DiagnosticIds.ContextualInitializerRequiresExpectedType);

			return;
		}

		var diagnosticCount = context.Diagnostics.Diagnostics.Count;
		var selectedOrdinals = new List<int>();
		var exact = true;

		foreach (var init in expr.Initializers)
		{
			var field = structType.FindField(init.MemberName);
			if (field is null)
				continue;

			if (IsInaccessiblePrivateFieldLiteral(field.Visibility, structType))
			{
				ReportPrivateFieldLiteralInit(init.Span, init.MemberName);
			}

			if (init.Expression is DefaultExpressionSyntax slotDefault)
			{
				// Nested parenthesized typed initializer field slot.
				BindFieldSlotDefault(slotDefault, field.Type, structType.Name, init.MemberName, scope);
			}
			else if (init.Expression is ParenthesizedStructInitializerExpressionSyntax nestedInitializer)
			{
				nestedInitializer.ResolvedStructTypeName = field.Type.Name;
				CheckParenthesizedStructInitialization(nestedInitializer, scope);
			}
			else if (field.Type is DelegateTypeSymbol delegateFieldType)
			{
				CheckDelegateValue(init.Expression, delegateFieldType, scope);
			}
			else
			{
				Check(init.Expression, scope);
			}

			var isDelegateOrDefault = field.Type is DelegateTypeSymbol || init.Expression is DefaultExpressionSyntax;
			var initType = isDelegateOrDefault ? null : GetType(init.Expression, scope);
			TypeSymbol? selectedType;

			if (init.Expression is DefaultExpressionSyntax writtenDefault)
			{
				selectedType = context.Facts.DefaultPlans.GetValueOrDefault(writtenDefault)?.Type;
			}
			else if (field.Type is DelegateTypeSymbol)
			{
				selectedType = field.Type;
			}
			else
			{
				selectedType = initType;
			}

			if (init.Expression is NullLiteralExpressionSyntax && IsValidNullFieldValue(field.Type, TypeSymbol.Null))
			{
				selectedType = field.Type;
			}

			context.FactsWriter.ValueConversions.Remove(init.Expression);

			if (TryRecordInitializerValueConversion(init.Expression, field.Type, initType))
			{
				selectedType = field.Type;
			}

			if (selectedType is null || !field.Type.Equals(selectedType))
			{
				exact = false;
			}

			selectedOrdinals.Add(structType.Fields.IndexOf(field));
		}

		var canRecordInitializer = CanRecordParenthesizedStructInitializer(
			exact,
			diagnosticCount,
			selectedOrdinals,
			expr.Initializers.Count,
			structType);
		if (canRecordInitializer)
		{
			context.FactsWriter.StructInitializers[expr] = (structType, [.. selectedOrdinals]);
		}
	}

	/// <summary>
	/// Determines whether a parenthesized struct initializer has complete unique fields and can record its place.
	/// </summary>
	private bool CanRecordParenthesizedStructInitializer(
		bool exact,
		int diagnosticCount,
		List<int> selectedOrdinals,
		int initializerCount,
		StructTypeSymbol structType)
	{
		if (!exact)
		{
			return false;
		}

		if (context.Diagnostics.Diagnostics.Count != diagnosticCount)
		{
			return false;
		}

		if (selectedOrdinals.Count != initializerCount)
		{
			return false;
		}

		if (selectedOrdinals.Count != structType.Fields.Count)
		{
			return false;
		}

		if (!selectedOrdinals.All(ordinal => ordinal >= 0))
		{
			return false;
		}

		var distinctOrdinalCount = selectedOrdinals
			.Distinct()
			.Count();
		if (distinctOrdinalCount != selectedOrdinals.Count)
		{
			return false;
		}

		if (context.HasInvalidAggregateMembers(structType.Name, isUnion: false))
		{
			return false;
		}

		return !OwnershipTypeFacts.NeedsDestruction(structType, context);
	}

	/// <summary>
	/// Reports passing a large union by value where the current calling rules forbid it.
	/// </summary>
	private void CheckLargeUnionByValueArgument(ExpressionSyntax arg, TypeSymbol? paramType, SymbolTable scope)
	{
		if (paramType is PointerTypeSymbol)
			return;

		var type = GetType(arg, scope);
		if (type is not UnionTypeSymbol unionType)
			return;

		var size = Classification.CalculateValuePassingSize(unionType);
		if (size > MaxUnionByValueSizeBytes)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Union '{unionType.Name}' is {size} bytes. Passing by value is forbidden for unions larger than {MaxUnionByValueSizeBytes} bytes; pass by 'ref'/'refvar' instead.";
			context.Diagnostics.Report(
				currentFileContext,
				arg.Span,
				message,
				DiagnosticIds.UnionIsBytesPassingByValueIsForbiddenForUnionsLargerThan16By);
		}
	}

	/// <summary>
	/// Reports invalid implicit mixing between enum and integer operands.
	/// </summary>
	private void CheckEnumIntMismatch(TypeSymbol? left, TypeSymbol? right, TextSpan span)
	{
		if (left is null || right is null)
			return;

		var leftIsEnum = left is EnumTypeSymbol;
		var rightIsEnum = right is EnumTypeSymbol;
		if (leftIsEnum == rightIsEnum)
			return;

		var enumType = leftIsEnum ? left : right;
		var otherType = leftIsEnum ? right : left;
		if (!TypeSymbol.IsIntegerType(otherType))
			return;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"Implicit conversion between enum '{enumType.Name}' and '{otherType.Name}' is forbidden; use an explicit cast.";
		context.Diagnostics.Report(
			currentFileContext,
			span,
			message,
			DiagnosticIds.ImplicitConversionBetweenEnumAndIsForbiddenUseAnExplicitCast);
	}

	/// <summary>
	/// Validates an explicit unary cast and reports unsupported or unsafe conversions.
	/// </summary>
	private void CheckUnaryCast(UnaryExpressionSyntax unary, SymbolTable scope)
	{
		if (!IsCastOperatorSpelling(unary.Operator))
			return;

		var targetTypeName = unary.Operator[1..^1];
		var targetType = context.ResolveType(targetTypeName);
		var operandType = GetType(unary.Operand, scope);
		if (targetType is null || operandType is null)
			return;

		var invalid = FindOutOfRangeFloatingCast(unary, targetType, operandType);
		if (invalid is not null)
		{
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				unary.Span,
				invalid.Reason,
				DiagnosticIds.FloatingToIntegerConstantOutOfRange);

			return;
		}

		var targetDelegate = targetType as DelegateTypeSymbol;
		var operandDelegate = operandType as DelegateTypeSymbol;
		var targetRawPointer = targetType as RawPointerTypeSymbol;
		var operandRawPointer = operandType as RawPointerTypeSymbol;

		// Safe/native delegates have deliberately incompatible representations. No explicit
		// reinterpret bridge is provided between {invoke,context} and one-word native addresses.
		if (HasMismatchedDelegateCategory(targetDelegate, operandDelegate))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Explicit conversion between safe delegates and native delegates is not defined.";
			context.Diagnostics.Report(currentFileContext, unary.Span, message, DiagnosticIds.SafeNativeDelegateReinterpret);

			return;
		}

		// Native-delegate reinterpretation is intentionally narrow: raw pointer <-> native
		// delegate and native delegate <-> native delegate, all only in an unsafe context.
		if (IsNativeDelegateReinterpretation(targetDelegate, operandDelegate, targetRawPointer, operandRawPointer))
		{
			var message = "Casting a native delegate to/from a raw pointer or another native delegate requires an unsafe context.";
			_validation.RequireUnsafe(
				context,
				unary,
				UnsafeUsageKind.NativeDelegateCast,
				message,
				DiagnosticIds.NativeDelegateCastRequiresUnsafe);

			return;
		}

		// Any other cast whose target is a raw pointer is a raw-pointer cast. It may be a valid
		// reinterpretation but still only belongs in unsafe code; record the canonical usage so
		// UnsafeBody effectiveness sees it. The operation-specific safety check lives with the
		// raw-pointer rules below and in the safety validator.
		if (targetRawPointer is not null)
		{
			_validation.RecordUnsafeUsage(UnsafeUsageKind.RawPointerCast);
		}

		// From here down preserve the existing destructive raw-pointer cast rules.
		if (targetRawPointer is null)
			return;

		if (operandType is UnionTypeSymbol optionUnion && optionUnion.IsNpoEligible)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Cannot cast nullable reference option '{optionUnion.Name}' directly to a raw pointer; pattern-match it (switch on 'ref'/'refvar') to extract a non-null reference first.";
			context.Diagnostics.Report(
				currentFileContext,
				unary.Span,
				message,
				DiagnosticIds.CannotCastNullableReferenceOptionDirectlyToARawPointerPatter);

			return;
		}

		// Destructive cast '(T*)x' extracts the owning heap pointer from a heap-allocated
		// handle. A plain stack value has no hidden pointer to extract, so reject it here.
		if (targetRawPointer.ElementType.Equals(operandType) && unary.Operand is IdentifierExpressionSyntax id)
		{
			var symbol = scope.Lookup(id.Name) as VariableSymbol;
			if (symbol is not null)
			{
				if (!symbol.IsHeapAllocated && symbol.Origin != OriginKind.Parameter)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Destructive cast '({targetTypeName})' requires an owning heap handle; '{id.Name}' is a stack value. Allocate it with 'heap {operandType.Name} {{ ... }}' or 'heap {operandType.Name}(...)', or cast its address with '&{id.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						unary.Span,
						message,
						DiagnosticIds.DestructiveCastRequiresAnOwningHeapHandleIsAStackValueAlloca);
				}
			}
		}

		if (IsStringToCharPointerCast(targetRawPointer.ElementType, operandType))
		{
			var message = "Casting a `string` to `char*` requires an unsafe context. Wrap the cast in `unsafe { }` or mark the enclosing function `[UnsafeBody]`.";
			_validation.RequireUnsafe(
				context,
				unary,
				UnsafeUsageKind.RawPointerCast,
				message,
				DiagnosticIds.StringToCharPointerOutsideUnsafe);
		}
	}

	/// <summary>
	/// Finds the constant failure when a floating-point constant is cast to an integer out of range.
	/// </summary>
	private ConstantInvalid? FindOutOfRangeFloatingCast(
		UnaryExpressionSyntax unary,
		TypeSymbol targetType,
		TypeSymbol operandType)
	{
		if (!TypeSymbol.IsNumericIntegerType(targetType))
		{
			return null;
		}

		if (!TypeSymbol.IsFloatingPointType(operandType))
		{
			return null;
		}

		var constant = ConstantExpressionEvaluator.Evaluate(unary, context, IntegerConstantPolicy.NumericProbe);
		if (constant is ConstantInvalid { DiagnosticId: DiagnosticIds.FloatingToIntegerConstantOutOfRange } invalid)
		{
			return invalid;
		}

		return null;
	}

	/// <summary>
	/// Determines whether safe and native delegate categories are paired across a cast.
	/// </summary>
	private static bool HasMismatchedDelegateCategory(
		DelegateTypeSymbol? targetDelegate,
		DelegateTypeSymbol? operandDelegate)
	{
		if (targetDelegate is null)
		{
			return false;
		}

		if (operandDelegate is null)
		{
			return false;
		}

		return targetDelegate.IsNative != operandDelegate.IsNative;
	}

	/// <summary>
	/// Determines whether the cast is a native-delegate reinterpretation requiring an unsafe context.
	/// </summary>
	private static bool IsNativeDelegateReinterpretation(
		DelegateTypeSymbol? targetDelegate,
		DelegateTypeSymbol? operandDelegate,
		RawPointerTypeSymbol? targetRawPointer,
		RawPointerTypeSymbol? operandRawPointer)
	{
		if (targetDelegate is { IsNative: true })
		{
			if (operandRawPointer is not null || operandDelegate is { IsNative: true })
			{
				return true;
			}
		}

		if (operandDelegate is { IsNative: true })
		{
			return targetRawPointer is not null;
		}

		return false;
	}

	/// <summary>
	/// Determines whether the cast converts a string to a character raw pointer.
	/// </summary>
	private static bool IsStringToCharPointerCast(TypeSymbol targetElementType, TypeSymbol operandType)
	{
		if (!targetElementType.Equals(TypeSymbol.Char))
		{
			return false;
		}

		return operandType.Equals(TypeSymbol.String);
	}

	/// <summary>
	/// Validates an is-pattern expression and records any promoted binding.
	/// </summary>
	private void CheckIsPatternExpression(IsPatternExpressionSyntax isPat, SymbolTable scope)
	{
		context.FactsWriter.VariantTests.Remove(isPat);
		Check(isPat.Operand, scope);
		var operandType = GetType(isPat.Operand, scope);
		if (operandType is null)
			return;

		var sourceType = operandType;

		if (operandType is PointerTypeSymbol pointer)
		{
			operandType = pointer.ReferencedType;
		}

		if (operandType is not UnionTypeSymbol unionType)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"The 'is' pattern can only be applied to a union type, got '{operandType.Name}'.";
			context.Diagnostics.Report(currentFileContext, isPat.Span, message, DiagnosticIds.TheIsPatternCanOnlyBeAppliedToAUnionTypeGot);

			return;
		}

		if (unionType.IsUnsafe)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Cannot apply the 'is' pattern to raw 'unsafe union' '{unionType.Name}'; it has no tag and cannot be pattern-matched over variants.";
			context.Diagnostics.Report(
				currentFileContext,
				isPat.Span,
				message,
				DiagnosticIds.UnsafeUnionTaggedOperation);

			return;
		}

		var variant = unionType.FindField(isPat.VariantName);
		if (variant is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Union '{unionType.Name}' does not contain variant '{isPat.VariantName}'";
			context.Diagnostics.Report(currentFileContext, isPat.Span, message, DiagnosticIds.UnionDoesNotContainVariant);

			return;
		}

		if (isPat.BoundName is null)
		{
			context.FactsWriter.VariantTests[isPat] = (unionType, sourceType, Array.IndexOf(unionType.Fields.ToArray(), variant), null);
		}

		// NPO options (Option<ref T>) carry the stored reference flat, so the match test is a
		// single null-check and the bound value is the payload pointer; tagged unions (Option<T>
		// and general unions such as Result<T, E>) compare the tag and bind the payload value (or
		// a reference to it when the operand is a borrow).
		if (isPat.BoundName is not null)
		{
			if (variant.IsVoidVariant)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Void variant '{isPat.VariantName}' cannot carry a bound variable.";
				context.Diagnostics.Report(currentFileContext, isPat.Span, message, DiagnosticIds.VoidVariantCannotCarryABoundVariable);

				return;
			}

			// NPO option: the payload is the stored reference/pointer itself.
			// Tagged option: the payload is the value (bound by value), or a reference to the
			// payload slot when the operand was taken by borrow ('ref opt is Some v').
			TypeSymbol promotedType;

			if (unionType.IsNpoEligible)
			{
				if (variant.Type is PointerTypeSymbol innerPointer)
				{
					promotedType = context.GetReferenceType(innerPointer.ReferencedType, innerPointer.IsMutable);
				}
				else
				{
					promotedType = variant.Type;
				}
			}
			else if (isPat.Operand is BorrowExpressionSyntax borrowOperand)
			{
				promotedType = context.GetReferenceType(variant.Type, borrowOperand.IsMutable);
			}
			else
			{
				promotedType = variant.Type;
			}

			scope.Declare(new VariableSymbol(isPat.BoundName, promotedType, isMutable: true) { IsInitialized = true });
			context.FactsWriter.VariantTests[isPat] = (unionType, sourceType, Array.IndexOf(unionType.Fields.ToArray(), variant), promotedType);
		}
	}

	/// <summary>
	/// Validates bitwise complement on a flags enum.
	/// </summary>
	private void CheckUnaryEnumTilde(UnaryExpressionSyntax unary, SymbolTable scope)
	{
		// (§3.B) `~` is only meaningful for [Flags] enums, where it is the masked bitwise
		// complement (~v & CombinedAtomicMask).
		if (unary.Operator != "~")
			return;

		if (GetType(unary.Operand, scope) is not EnumTypeSymbol enumType)
			return;

		if (enumType.IsFlags)
			return;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"Operator '~' cannot be applied to non-[Flags] enum '{enumType.Name}'.";
		context.Diagnostics.Report(currentFileContext, unary.Span, message, DiagnosticIds.OperatorCannotBeAppliedToNonFlagsEnum);
	}

	/// <summary>
	/// Records the builtin scalar operation after the ordinary overload and
	/// cast checks. HIR consumes this decision without looking up operators
	/// or resolving a cast's type spelling again.
	/// </summary>
	private void CaptureScalarUnary(UnaryExpressionSyntax unary, TypeSymbol? operand, SymbolTable scope)
	{
		if (operand is null)
			return;

		var integer = TypeSymbol.IsNumericIntegerType(operand);
		var numeric = integer || TypeSymbol.IsFloatingPointType(operand);
		var result = operand;
		ScalarUnaryKind? kind = unary.Operator switch
		{
			"+" when numeric => ScalarUnaryKind.Plus,
			"-" when numeric => ScalarUnaryKind.Negate,
			"~" when integer => ScalarUnaryKind.BitwiseNot,
			"!" when operand == TypeSymbol.Bool => ScalarUnaryKind.LogicalNot,
			"++_prefix" when integer => ScalarUnaryKind.PrefixIncrement,
			"--_prefix" when integer => ScalarUnaryKind.PrefixDecrement,
			"++_postfix" when integer => ScalarUnaryKind.PostfixIncrement,
			"--_postfix" when integer => ScalarUnaryKind.PostfixDecrement,
			_ => null
		};

		if (kind is null)
		{
			var isNumericOrCharOperand = numeric
				|| operand == TypeSymbol.Char
				|| operand == TypeSymbol.NChar;
			if (isNumericOrCharOperand && IsCastOperatorSpelling(unary.Operator))
			{
				var target = context.ResolveType(unary.Operator[1..^1]);
				if (target is not null)
				{
					var isNumericTarget = TypeSymbol.IsIntegerType(target)
						|| TypeSymbol.IsFloatingPointType(target);
					if (isNumericTarget)
					{
						result = target;
						kind = TypeSymbol.IsFloatingPointType(operand) || TypeSymbol.IsFloatingPointType(target)
							? ScalarUnaryKind.NumericCast
							: ScalarUnaryKind.IntegerCast;
					}
				}
			}
		}

		if (kind is not { } selected)
			return;

		// Only selected storage paths may reach the mutation adapter.
		// Its place contract also checks the writable capability.
		if (IsIncrementOrDecrementKind(selected) && !HasMutableUnaryPlace(unary, scope))
		{
			return;
		}

		context.FactsWriter.ScalarUnaryExpressions[unary] = new ResolvedScalarUnary(selected, operand.Identity, result.Identity);
	}

	/// <summary>
	/// Determines whether the selected unary kind mutates its operand.
	/// </summary>
	private static bool IsIncrementOrDecrementKind(ScalarUnaryKind kind)
	{
		return kind is ScalarUnaryKind.PrefixIncrement
			or ScalarUnaryKind.PrefixDecrement
			or ScalarUnaryKind.PostfixIncrement
			or ScalarUnaryKind.PostfixDecrement;
	}

	/// <summary>
	/// Determines whether the unary operand refers to a selected mutable storage place.
	/// </summary>
	private bool HasMutableUnaryPlace(UnaryExpressionSyntax unary, SymbolTable scope)
	{
		var operandSyntax = unary.Operand;
		if (operandSyntax is IdentifierExpressionSyntax identifier)
		{
			if (scope.Lookup(identifier.Name) is VariableSymbol { IsMutable: true })
			{
				return true;
			}
		}

		if (context.Facts.GlobalPlaces.ContainsKey(operandSyntax))
		{
			return true;
		}

		if (context.Facts.ReceiverFields.ContainsKey(operandSyntax))
		{
			return true;
		}

		if (operandSyntax is MemberAccessExpressionSyntax member)
		{
			if (context.Facts.FieldPlaces.ContainsKey(member))
			{
				return true;
			}
		}

		if (operandSyntax is IndexExpressionSyntax index)
		{
			if (context.Facts.ArrayPlaces.ContainsKey(index))
			{
				return true;
			}

			if (context.Facts.SlicePlaces.ContainsKey(index))
			{
				return true;
			}

			if (context.Facts.RawPointerPlaces.ContainsKey(index))
			{
				return true;
			}
		}

		if (operandSyntax is UnaryExpressionSyntax { Operator: "*" } dereference)
		{
			return context.Facts.RawUnaryExpressions.ContainsKey(dereference);
		}

		return false;
	}

	/// <summary>
	/// Captures the existing enum cast mode, including the canonical Option
	/// selected in safe code. No variant membership is guessed in HIR.
	/// </summary>
	private void CaptureEnumUnary(UnaryExpressionSyntax unary, TypeSymbol? source)
	{
		if (source is PointerTypeSymbol { ReferencedType: EnumTypeSymbol referencedEnum })
		{
			source = referencedEnum;
		}

		if (source is null)
			return;

		if (unary.Operator == "~" && source is EnumTypeSymbol { IsFlags: true } flags)
		{
			context.FactsWriter.EnumUnaryExpressions[unary] = (EnumUnaryKind.FlagsComplement, source, source, flags);

			return;
		}

		if (!IsCastOperatorSpelling(unary.Operator))
			return;

		var target = context.ResolveType(unary.Operator[1..^1]);
		if (target is EnumTypeSymbol enumeration)
		{
			if (source is EnumTypeSymbol)
			{
				context.FactsWriter.EnumUnaryExpressions[unary] = (EnumUnaryKind.EnumToEnum, source, target, enumeration);
			}
			else if (TypeSymbol.IsIntegerType(source))
			{
				if (_validation.UnsafeDepth > 0)
				{
					context.FactsWriter.EnumUnaryExpressions[unary] = (EnumUnaryKind.UncheckedIntegerToEnum, source, target, enumeration);
				}
				else if (context.ResolveType($"Option<{enumeration.Name}>") is UnionTypeSymbol { IsCanonicalOption: true } option)
				{
					context.FactsWriter.EnumUnaryExpressions[unary] = (EnumUnaryKind.CheckedIntegerToEnum, source, option, enumeration);
				}
			}

			return;
		}

		if (source is EnumTypeSymbol sourceEnum && target is not null && TypeSymbol.IsIntegerType(target))
		{
			context.FactsWriter.EnumUnaryExpressions[unary] = (EnumUnaryKind.EnumToInteger, source, target, sourceEnum);
		}
	}

	/// <summary>
	/// Captures raw data operations without admitting destructive handle casts.
	/// </summary>
	private void CaptureRawUnary(UnaryExpressionSyntax unary, TypeSymbol? operand)
	{
		if (operand is null)
			return;

		if (unary.Operator == "&" && _validation.UnsafeDepth > 0)
		{
			context.FactsWriter.RawUnaryExpressions[unary] = (operand, context.GetRawPointerType(operand));

			return;
		}

		if (unary.Operator == "*" && operand is RawPointerTypeSymbol pointer && _validation.UnsafeDepth > 0)
		{
			context.FactsWriter.RawUnaryExpressions[unary] = (operand, pointer.ElementType);

			return;
		}

		if (!IsCastOperatorSpelling(unary.Operator))
			return;

		var target = context.ResolveType(unary.Operator[1..^1]);
		if (target is null)
			return;

		// Owning heap handles retain their allocation pointer in the first
		// declared field; the destructive cast extracts that pointer.
		var targetRawPointer = target as RawPointerTypeSymbol;
		var sourceHandle = IsOwningHeapHandle(operand);
		if (targetRawPointer is not null && targetRawPointer.ElementType.Equals(operand) && sourceHandle)
		{
			context.FactsWriter.RawUnaryExpressions[unary] = (operand, target);

			return;
		}

		// Only representation conversions between raw pointers, native delegates and integers.
		// A cast extracting an owning handle requires its own ownership plan.
		var sourceRepresentation = IsRawRepresentationSource(operand);
		var targetRepresentation = target is RawPointerTypeSymbol or DelegateTypeSymbol { IsNative: true };
		if (IsRawRepresentationConversion(operand, target, sourceRepresentation, targetRepresentation))
		{
			context.FactsWriter.RawUnaryExpressions[unary] = (operand, target);
		}
	}

	/// <summary>
	/// Determines whether the type is an owning heap handle whose first field stores its allocation pointer.
	/// </summary>
	private static bool IsOwningHeapHandle(TypeSymbol operand)
	{
		if (operand is not StructTypeSymbol { Fields.Count: > 0 } handle)
		{
			return false;
		}

		return handle.Fields[0].Type is PointerTypeSymbol or RawPointerTypeSymbol;
	}

	/// <summary>
	/// Determines whether the operand can supply a raw representation bit pattern.
	/// </summary>
	private static bool IsRawRepresentationSource(TypeSymbol operand)
	{
		if (operand.Identity.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return operand is RawPointerTypeSymbol or DelegateTypeSymbol { IsNative: true };
	}

	/// <summary>
	/// Determines whether the cast is a raw representation conversion between pointers, delegates,
	/// and integers. A cast extracting an owning handle requires its own ownership plan.
	/// </summary>
	private static bool IsRawRepresentationConversion(
		TypeSymbol operand,
		TypeSymbol target,
		bool sourceRepresentation,
		bool targetRepresentation)
	{
		if (sourceRepresentation)
		{
			if (targetRepresentation || TypeSymbol.IsIntegerType(target))
			{
				return true;
			}
		}

		if (!targetRepresentation)
		{
			return false;
		}

		return TypeSymbol.IsIntegerType(operand);
	}

	/// <summary>
	/// Returns the selected source-language result type of a unary expression.
	/// </summary>
	private TypeSymbol? GetUnaryExpressionType(UnaryExpressionSyntax unary, SymbolTable scope)
	{
		// Operator overloads (§14) answer before the builtin meanings of '-', '!' and '~'.
		var unaryOperand = GetType(unary.Operand, scope);
		if (unaryOperand is not null)
		{
			var overloaded = context.FindOperatorOverload(unary.Operator, unaryOperand);
			if (overloaded is not null)
			{
				return overloaded.ReturnType;
			}
		}

		if (unary.Operator == "&")
		{
			if (context.Facts.NativeFunctionAddresses.TryGetValue(unary, out var nativeAddress))
				return nativeAddress.Delegate;

			var operandType = GetType(unary.Operand, scope);
			return operandType is not null ? context.GetRawPointerType(operandType) : null;
		}

		if (unary.Operator == "*")
		{
			var operandType = GetType(unary.Operand, scope);
			if (operandType is RawPointerTypeSymbol rawPointer)
				return rawPointer.ElementType;

			if (operandType is PointerTypeSymbol pointer)
				return pointer.ReferencedType;

			return null;
		}

		if (IsCastOperatorSpelling(unary.Operator))
		{
			var result = context.ResolveType(unary.Operator[1..^1]);
			if (result is EnumTypeSymbol castEnum && _validation.UnsafeDepth == 0)
			{
				// Safe/unbound zone: an explicit (Enum)integer cast is a checked
				// conversion yielding Option<Enum> (None when the value matches no
				// declared variant); the raw enum is only available in unsafe code.
				var operandType = GetType(unary.Operand, scope);
				if (operandType is not null && operandType is not EnumTypeSymbol && TypeSymbol.IsIntegerType(operandType))
					return context.ResolveType($"Option<{castEnum.Name}>") ?? result;
			}

			return result;
		}

		// (§3.B) `~` on a [Flags] enum yields the enum again (inverted bits, masked at codegen).
		if (unary.Operator == "~")
		{
			if (GetType(unary.Operand, scope) is EnumTypeSymbol enumType)
				return enumType;
		}

		return GetType(unary.Operand, scope);
	}

	/// <summary>
	/// Reports an operator expression whose operand type declares the operator but accepts none of
	/// these operands. Without it the expression falls back to builtin lowering and fails later with
	/// an unrelated type error, or silently ignores the declared operator.
	/// </summary>
	private void ReportMissingOperatorOverload(string spelling, TypeSymbol? left, TypeSymbol? right, bool unary, TextSpan span)
	{
		if (OperatorTokens.TryGetToken(spelling, unary) is null)
			return;

		TypeSymbol? owner = null;

		if (left is not null && context.DeclaresOperatorOverload(spelling, left, unary))
		{
			owner = left;
		}
		else if (right is not null && context.DeclaresOperatorOverload(spelling, right, unary))
		{
			owner = right;
		}

		if (owner is null)
			return;

		var operandTypes = unary ? left?.Name ?? "?" : $"{left?.Name ?? "?"}, {right?.Name ?? "?"}";
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"No '{spelling}' operator overload declared on '{owner.Name}' accepts operand type(s) {operandTypes}.";
		context.Diagnostics.Report(currentFileContext, span, message, DiagnosticIds.OperatorNoMatch);
	}

	/// <summary>
	/// Emits the [MustUse] warning when a marked function or return type is used as a standalone statement.
	/// </summary>
	public void CheckMustUseDiscard(ExpressionSyntax expr, SymbolTable scope)
	{
		if (expr is not CallExpressionSyntax call)
			return;

		if (!context.Facts.Calls.TryGetValue(call, out var func))
			return;

		// Check whether the function itself is marked [MustUse].
		var isFuncMustUse = func.IsMustUse;
		var funcMessage = func.MustUseMessage;

		// Check whether the returned type is marked [MustUse].
		var returnType = func.ReturnType;
		if (returnType is PointerTypeSymbol pointer)
		{
			returnType = pointer.ReferencedType;
		}

		var isTypeMustUse = false;
		string? typeMessage = null;

		if (returnType is StructTypeSymbol structType && structType.IsMustUse)
		{
			isTypeMustUse = true;
			typeMessage = structType.MustUseMessage;
		}
		else if (returnType is UnionTypeSymbol unionType && unionType.IsMustUse)
		{
			isTypeMustUse = true;
			typeMessage = unionType.MustUseMessage;
		}
		else if (returnType is EnumTypeSymbol enumType && enumType.IsMustUse)
		{
			isTypeMustUse = true;
			typeMessage = enumType.MustUseMessage;
		}

		if (isFuncMustUse || isTypeMustUse)
		{
			var reason = funcMessage ?? typeMessage;
			var message = reason is not null
				? $"Return value of '{call.FunctionName}' is marked '[MustUse]' and must not be ignored: {reason}"
				: $"Return value of '{call.FunctionName}' is marked '[MustUse]' and must not be ignored.";

			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.ReportWarning(
				currentFileContext,
				call.Span,
				message,
				DiagnosticIds.MustUseIgnoredWarning);
		}
	}

	/// <summary>
	/// Carries the right-hand type already supplied by a try binding seam.
	/// </summary>
	private sealed record PreboundAssignmentRight(TypeSymbol? Type);

	/// <summary>
	/// Stores one lambda capture frame's outer scope and captured sources.
	/// </summary>
	private sealed class LambdaCaptureFrame(SymbolTable outer)
	{
		internal SymbolTable Outer { get; } = outer;
		internal Dictionary<string, LambdaCaptureSource> Captures { get; } = new(StringComparer.Ordinal);
	}
}
