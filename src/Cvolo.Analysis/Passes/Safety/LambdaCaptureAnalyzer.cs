using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns lambda capture-policy enforcement, including move/ref capture transitions, while capture
/// discovery and lambda-body safety are delegated to dedicated collaborators.
/// </summary>
internal sealed class LambdaCaptureAnalyzer(
	BindingContext context,
	BorrowTracker borrows,
	MoveAnalyzer moves,
	LambdaCaptureResolver captureResolver,
	UnsafeContextValidator unsafeContext,
	Func<ExpressionSyntax, string?> getBaseIdentifierName,
	Action<ExpressionSyntax, SymbolTable> checkExpressionSafety,
	Action<BlockStatementSyntax, SymbolTable, FunctionDeclarationSyntax> checkBlockSafety)
{
	/// <summary>
	/// Selects the active file context, falling back to the current compilation unit
	/// or any recorded unit when a generated specialization reports during a pass.
	/// </summary>
	private CompilationContext CurrentContext
	{
		get
		{
			if (context.CurrentUnit is { } unit && context.FileContexts.TryGetValue(unit, out var file))
				return file;

			if (context.CurrentUnit?.Context is { } current)
				return current;

			return context.FileContexts.Values.First();
		}
	}

	private readonly LambdaBodySafetyValidator _bodySafety = new(
		context,
		unsafeContext,
		getBaseIdentifierName,
		checkExpressionSafety,
		checkBlockSafety);

	/// <summary>Clears per-function lambda-capture state and resets lambda-body safety state.</summary>
	public void Reset(FunctionDeclarationSyntax func)
	{
		_bodySafety.Reset(func);
	}

	/// <summary>
	/// Validates one lambda in-place, preserving the existing capture checks, move transitions,
	/// ref-capture locks, safe-tier body validation, and recursive traversal order.
	/// </summary>
	public void ValidateLambda(LambdaExpressionSyntax lambda, SymbolTable scope)
	{
		// §8.7 capture sources are outer locals + by-value parameters only; borrowed-ref
		// lexical bindings are never capture sources (§8.8). Compute the set from the
		// enclosing scope: any identifier in the body resolving to a non-global variable.
		var capturedNames = captureResolver.ComputeCapturedNames(lambda, scope);

		// Capture-policy validation (§8.2/8.3/8.5/8.7/8.9)
		foreach (var name in capturedNames)
		{
			if (scope.Lookup(name) is not VariableSymbol capturedSym)
				continue;

			if (capturedSym.ReceiverField is not null)
			{
				if (scope.Lookup("this") is VariableSymbol receiver && receiver.Type is PointerTypeSymbol receiverPointer)
				{
					if (receiverPointer.IsMutable)
					{
						context.Diagnostics.Report(CurrentContext, lambda.Span,
							$"Cannot capture receiver field '{name}': a lambda may not capture receiver state from a 'refvar this' method.",
							DiagnosticIds.RefvarThisFieldCapture);
					}
					else if (lambda.CaptureMode == LambdaCaptureMode.Ref)
					{
						RegisterRefCaptureLock("this", lambda.Span);
					}
				}

				continue;
			}

			if (ReferenceEquals(scope.Lookup("this"), capturedSym) && capturedSym.Type is PointerTypeSymbol receiverType)
			{
				if (receiverType.IsMutable)
				{
					context.Diagnostics.Report(CurrentContext, lambda.Span,
						$"Cannot capture receiver '{name}': a lambda may not capture the receiver from a 'refvar this' method.",
						DiagnosticIds.RefvarThisFieldCapture);
				}
				else if (lambda.CaptureMode == LambdaCaptureMode.Ref)
				{
					RegisterRefCaptureLock("this", lambda.Span);
				}

				continue;
			}

			var isReferenceBinding = capturedSym.Type is PointerTypeSymbol;
			var hasMutableCapability = DelegateTypeHelpers.ContainsMutableBorrowCapabilityStatus(capturedSym.Type) == TypeFactStatus.True;
			var isMoveOnly = moves.IsMoveOnly(capturedSym.Type);
			var captureMode = lambda.CaptureMode switch
			{
				LambdaCaptureMode.Move => DelegateCaptureMode.Move,
				LambdaCaptureMode.Ref => DelegateCaptureMode.Ref,
				_ => DelegateCaptureMode.Default
			};
			var captureVerdict = DelegateRetentionRules.InspectCapture(captureMode, isReferenceBinding,
				hasMutableCapability, isMoveOnly);
			var captureEffect = DelegateRetentionRules.CaptureEffect(captureMode, isMoveOnly, !isMoveOnly);
			if (captureVerdict == DelegateCaptureVerdict.RejectedDirectReferenceBinding)
			{
				// §8.8 borrowed-ref lexical bindings are never capture sources in any mode.
				context.Diagnostics.Report(CurrentContext, lambda.Span,
					$"Cannot capture reference binding '{name}' in a lambda; capture sources must be by-value locals and parameters.",
					DiagnosticIds.RefBindingCaptureUnsupported);
			}
			else if (captureVerdict == DelegateCaptureVerdict.RejectedMutableCapability)
			{
				// §8.9 the captured value carries a concrete mutable-borrow capability.
				// Dependent generic values defer until concrete substitution.
				context.Diagnostics.Report(CurrentContext, lambda.Span,
					$"Cannot capture '{name}' of type '{capturedSym.Type.Name}': the type carries a mutable-borrow capability (refvar/slice/aggregate) which may not be captured.",
					DiagnosticIds.MutableBorrowCapabilityCapture);
			}
			else if (captureVerdict == DelegateCaptureVerdict.RejectedDefaultModeMoveOnly)
			{
				// §8.2 default mode copies a snapshot; move-only values cannot be copied.
				context.Diagnostics.Report(CurrentContext, lambda.Span,
					$"Cannot capture '{name}' in default mode: '{capturedSym.Type.Name}' is move-only and cannot be copied; use 'move' or 'ref' capture.",
					DiagnosticIds.DefaultModeCaptureOfMoveOnly);
			}

			if (captureEffect.MovesOwner)
			{
				// §8.3 'move' capture moves the move-only source: it becomes unavailable.
				moves.MarkMoved(capturedSym);
			}

			if (captureEffect.BorrowsReadonly)
			{
				// §8.6 active immutable-borrow lock while the lambda may be invoked:
				// mutation, move, and incompatible mutable borrows of the captured
				// variable are blocked while the borrow is live.
				RegisterRefCaptureLock(name, lambda.Span);
			}
		}

		_bodySafety.Validate(lambda, scope, capturedNames);
	}

	/// <summary>
	/// Enforces the existing prohibition on assigning to captured variables while a lambda body
	/// is being checked, preserving the original diagnostic text and ordering.
	/// </summary>
	public void ValidateCapturedAssignment(BinaryExpressionSyntax assignment)
	{
		_bodySafety.ValidateCapturedAssignment(assignment);
	}

	/// <summary>
	/// Registers the immutable borrow lock held by a ref-capturing lambda for the lifetime of the
	/// resulting delegate value.
	/// </summary>
	private void RegisterRefCaptureLock(string name, TextSpan span)
	{
		var lockName = "$refλ:" + name;
		borrows.RegisterBorrow(lockName, name, false, span);
	}
}
