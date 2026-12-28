using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns safe-delegate escape policy for non-escaping parameters, return boundaries, and stores into
/// long-lived destinations while provenance classification remains in <see cref="SafeDelegateProvenanceTracker"/>.
/// </summary>
internal sealed class SafeDelegateEscapeValidator(
	BindingContext context,
	Func<ExpressionSyntax, string?> getBaseIdentifierName)
{
	/// <summary>
	/// Names of non-escaping safe-delegate parameters of the current function (§13.0).
	/// </summary>
	private readonly HashSet<string> _delegateParams = [];
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;

	/// <summary>
	/// Clears per-function non-escaping delegate parameter state.
	/// </summary>
	public void Reset()
	{
		_delegateParams.Clear();
	}

	/// <summary>
	/// Registers a safe-delegate parameter as non-escaping for the current function.
	/// </summary>
	public void TrackParameter(string name, TypeSymbol type)
	{
		if (type is DelegateTypeSymbol)
		{
			_delegateParams.Add(name);
		}
	}

	/// <summary>
	/// Applies safe-delegate escape rules to a value returned from the current function.
	/// </summary>
	public void ValidateReturn(
		ExpressionSyntax expression,
		SymbolTable scope,
		SafeDelegateProvenanceTracker provenance)
	{
		if (!provenance.IsDelegateValueExpr(expression, scope))
			return;

		CheckDelegateEscape(
			expression,
			scope,
			expression.Span,
			provenance,
			isReturn: true);
	}

	/// <summary>
	/// Applies the long-lived-store escape check for an assignment after captured-variable mutation
	/// validation and before provenance propagation.
	/// </summary>
	public void ValidateStore(
		BinaryExpressionSyntax assignment,
		SymbolTable scope,
		SafeDelegateProvenanceTracker provenance)
	{
		if (!IsLongLivedStoreDestination(assignment.Left, scope))
			return;

		if (!provenance.IsDelegateValueExpr(assignment.Right, scope))
			return;

		CheckDelegateEscape(
			assignment.Right,
			scope,
			assignment.Span,
			provenance,
			isReturn: false);
	}

	/// <summary>
	/// Enforces delegate escape rules at return and long-lived-store boundaries while preserving the
	/// existing diagnostic IDs, text, and ordering.
	/// </summary>
	private void CheckDelegateEscape(
		ExpressionSyntax expression,
		SymbolTable scope,
		TextSpan span,
		SafeDelegateProvenanceTracker provenanceTracker,
		bool isReturn)
	{
		if (expression is not (LambdaExpressionSyntax or MemberAccessExpressionSyntax or IdentifierExpressionSyntax))
			return;

		// Delegate parameters are non-escaping (§13.0): they may be invoked, copied to call-local
		// storage, or forwarded to another non-escaping parameter — never returned or stored long-lived.
		if (expression is IdentifierExpressionSyntax identifier)
		{
			if (_delegateParams.Contains(identifier.Name))
			{
				var message = isReturn
					? $"Cannot return delegate parameter '{identifier.Name}': safe-delegate parameters are non-escaping."
					: $"Cannot store delegate parameter '{identifier.Name}' into long-lived storage: safe-delegate parameters are non-escaping.";
				var diagnosticId = isReturn
					? DiagnosticIds.ParameterReturnedUnsupported
					: DiagnosticIds.DelegateParameterEscapes;
				context.Diagnostics.Report(context.CurrentUnit!.Context, span, message, diagnosticId);

				return;
			}
		}

		var provenance = provenanceTracker.GetDelegateProvenance(expression, scope);
		if (provenance.Kind == SafeDelegateProvenanceTracker.DelegateProvenanceKind.BoundMethod)
		{
			var receiver = provenance.ReceiverBase;
			if (receiver is null)
				return;

			if (scope.Lookup(receiver) is VariableSymbol { IsGlobal: true })
				return;
		}

		var escape = DelegateRetentionRules.ValidateEscape(provenanceTracker.GetDelegateValueFact(expression, scope));
		if (escape == DelegateEscapeVerdict.Allowed)
			return;

		switch (provenance.Kind)
		{
			case SafeDelegateProvenanceTracker.DelegateProvenanceKind.Capturing:
				var capturingMessage = isReturn
					? $"Captured closure environment cannot escape: the lambda captures '{string.Join(", ", provenance.CapturedNames)}' and may not cross the return boundary."
					: $"Captured closure environment cannot escape: the lambda captures '{string.Join(", ", provenance.CapturedNames)}' and may not be stored into long-lived storage.";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					span,
					capturingMessage,
					DiagnosticIds.ClosureEnvironmentEscapes);

				break;

			case SafeDelegateProvenanceTracker.DelegateProvenanceKind.RefBorrow:
				var refBorrowMessage = isReturn
					? $"Reference lambda borrow cannot escape: the lambda borrows '{string.Join(", ", provenance.CapturedNames)}' and may not cross the return boundary."
					: $"Reference lambda borrow cannot escape: the lambda borrows '{string.Join(", ", provenance.CapturedNames)}' and may not be stored into long-lived storage.";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					span,
					refBorrowMessage,
					DiagnosticIds.RefLambdaBorrowEscapes);

				break;

			case SafeDelegateProvenanceTracker.DelegateProvenanceKind.BoundMethod:
				if (provenance.ReceiverBase is not { } boundReceiver)
					return;

				if (scope.Lookup(boundReceiver) is not VariableSymbol boundReceiverSymbol)
					break;

				// A global receiver outlives every delegate value.
				if (boundReceiverSymbol.IsGlobal)
					return;

				var boundMessage = $"Bound method on receiver '{boundReceiver}' cannot escape: the receiver does not outlive the delegate.";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					span,
					boundMessage,
					DiagnosticIds.BoundReceiverLifetimeEscapes);

				break;
		}
	}

	/// <summary>
	/// Returns whether an assignment destination outlives local delegate contexts and therefore
	/// requires provenance-free storage.
	/// </summary>
	private bool IsLongLivedStoreDestination(ExpressionSyntax destinationExpression, SymbolTable scope)
	{
		var baseName = _getBaseIdentifierName(destinationExpression);
		if (baseName is null)
			return false;

		if (scope.Lookup(baseName) is not VariableSymbol destination)
			return false;

		if (destination.IsGlobal)
			return true;

		if (destination.Origin == OriginKind.Parameter)
		{
			// A parameter that exposes a delegate directly, through a read-only or mutable
			// reference, or through a slice/view destination can outlive the local value.
			// Value aggregates that contain a delegate inline are also escaping destinations.
			if (destination.Type is DelegateTypeSymbol)
				return true;

			if (destination.Type is PointerTypeSymbol or SliceTypeSymbol)
				return DelegateTypeHelpers.MayExposeSafeDelegate(destination.Type);

			if (DelegateTypeHelpers.ContainsSafeDelegate(destination.Type))
				return true;

			return DelegateTypeHelpers.MayExposeSafeDelegate(destination.Type);
		}

		return false;
	}
}
