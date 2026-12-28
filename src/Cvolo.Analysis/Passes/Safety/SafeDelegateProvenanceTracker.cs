using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns safe-delegate provenance state and expression classification, including propagation through
/// delegate declarations and reassignments while escape policy remains in <see cref="SafeDelegateEscapeValidator"/>.
/// </summary>
internal sealed class SafeDelegateProvenanceTracker(
	BindingContext context,
	LambdaCaptureResolver captureResolver,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> resolveExpressionType,
	Func<ExpressionSyntax, string?> getBaseIdentifierName)
{
	/// <summary>
	/// Delegate provenance records for delegate-typed variables declared so far in the current
	/// function. Copy assignments propagate the carried closure or receiver context.
	/// </summary>
	private readonly Dictionary<string, DelegateProvenance> _delegateProvenances = [];

	private readonly Func<ExpressionSyntax, SymbolTable, TypeSymbol?> _resolveExpressionType = resolveExpressionType;
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;

	internal enum DelegateProvenanceKind
	{
		/// <summary>
		/// Free function or non-capturing lambda with no retained context that may escape freely.
		/// </summary>
		Free,

		/// <summary>
		/// Capturing lambda that carries a closure environment and may not escape (CVL1318).
		/// </summary>
		Capturing,

		/// <summary>
		/// Ref-capturing lambda that carries borrowed references and may not escape (CVL1316).
		/// </summary>
		RefBorrow,

		/// <summary>
		/// Bound method or delegate field whose escape is limited by its receiver lifetime (CVL1321/CVL1319).
		/// </summary>
		BoundMethod
	}

	/// <summary>
	/// Classifies a delegate value by provenance kind, captured names, and receiver base.
	/// </summary>
	internal sealed record DelegateProvenance(
		DelegateProvenanceKind Kind,
		IReadOnlyList<string> CapturedNames,
		string? ReceiverBase);

	/// <summary>
	/// Clears per-function delegate provenance while preserving the existing state model.
	/// </summary>
	public void Reset()
	{
		_delegateProvenances.Clear();
	}

	/// <summary>
	/// Records declaration-time provenance for a delegate-typed local after its initializer has
	/// already been checked by the enclosing safety traversal.
	/// </summary>
	public void TrackDeclaration(VariableDeclarationSyntax declaration, VariableSymbol symbol, SymbolTable scope)
	{
		if (symbol.Type is DelegateTypeSymbol && declaration.Initializer is not null)
		{
			_delegateProvenances[declaration.Name] = GetDelegateProvenance(declaration.Initializer, scope);
		}
	}

	/// <summary>
	/// Propagates delegate provenance through reassignment of a delegate-typed variable.
	/// </summary>
	public void TrackAssignment(BinaryExpressionSyntax assignment, SymbolTable scope)
	{
		var leftName = _getBaseIdentifierName(assignment.Left);
		if (leftName is null)
			return;

		if (scope.Lookup(leftName) is not VariableSymbol destinationSymbol)
			return;

		if (destinationSymbol.Type is not DelegateTypeSymbol)
			return;

		_delegateProvenances[leftName] = GetDelegateProvenance(assignment.Right, scope);
	}

	/// <summary>
	/// Computes the delegate provenance (context) of a delegate value expression. Capturing/ref
	/// lambdas carry closure environments, while bound methods carry receiver context.
	/// </summary>
	public DelegateProvenance GetDelegateProvenance(ExpressionSyntax expression, SymbolTable scope)
	{
		switch (expression)
		{
			case LambdaExpressionSyntax lambda:
				var capturedNames = captureResolver.ComputeCapturedNames(lambda, scope);
				if (capturedNames.Count == 0)
					return CreateFreeProvenance();

				var captureKind = lambda.CaptureMode == LambdaCaptureMode.Ref
					? DelegateProvenanceKind.RefBorrow
					: DelegateProvenanceKind.Capturing;

				return new DelegateProvenance(captureKind, [.. capturedNames], null);

			case MemberAccessExpressionSyntax memberAccess:
				// A delegate field or method group bound to a receiver has context == &receiver.
				// Only classify as a bound delegate value when the accessed member is genuinely a
				// delegate-typed field or a method group; a plain member read (e.g. 's.Id' where
				// Id is an int field) is not a delegate value.
				var memberReceiverType = _resolveExpressionType(memberAccess.Expression, scope);
				if (memberReceiverType is PointerTypeSymbol memberReceiverPointer)
				{
					memberReceiverType = memberReceiverPointer.ReferencedType;
				}

				if (memberReceiverType is StructTypeSymbol structReceiver)
				{
					if (structReceiver.FindField(memberAccess.MemberName)?.Type is DelegateTypeSymbol)
						return CreateBoundMethodProvenance(memberAccess.Expression);
				}

				if (memberReceiverType is UnionTypeSymbol unionReceiver)
				{
					if (unionReceiver.FindField(memberAccess.MemberName)?.Type is DelegateTypeSymbol)
						return CreateBoundMethodProvenance(memberAccess.Expression);
				}

				if (memberReceiverType is null)
					return CreateFreeProvenance();

				var extensionCandidates = context.GetExtensionMethodCandidates(
					memberReceiverType,
					context.CurrentUnit,
					memberAccess.MemberName);
				if (extensionCandidates.Count > 0)
					return CreateBoundMethodProvenance(memberAccess.Expression);

				return CreateFreeProvenance();

			case IdentifierExpressionSyntax identifier:
				if (scope.Lookup(identifier.Name) is VariableSymbol variable)
				{
					if (variable.Type is not DelegateTypeSymbol)
						return CreateFreeProvenance();
				}

				if (_delegateProvenances.TryGetValue(identifier.Name, out var prior))
					return prior;

				return CreateFreeProvenance();

			default:
				return CreateFreeProvenance();
		}
	}

	/// <summary>
	/// Creates free-delegate provenance with no retained capture or receiver context.
	/// </summary>
	private DelegateProvenance CreateFreeProvenance()
	{
		return new DelegateProvenance(DelegateProvenanceKind.Free, [], null);
	}

	/// <summary>
	/// Creates bound-method provenance that pins the delegate to its receiver base.
	/// </summary>
	private DelegateProvenance CreateBoundMethodProvenance(ExpressionSyntax receiverExpression)
	{
		return new DelegateProvenance(
			DelegateProvenanceKind.BoundMethod,
			[],
			_getBaseIdentifierName(receiverExpression));
	}

	/// <summary>
	/// Projects the syntactic provenance into a canonical delegate value fact
	/// while preserving the existing provenance classification and diagnostics.
	/// </summary>
	public DelegateValueFact GetDelegateValueFact(ExpressionSyntax expression, SymbolTable scope)
	{
		var nominal = _resolveExpressionType(expression, scope)?.Identity ?? TypeSymbol.Int.Identity;
		var provenance = GetDelegateProvenance(expression, scope);

		return provenance.Kind switch
		{
			DelegateProvenanceKind.Free => DelegateValueFact.Static(nominal),
			DelegateProvenanceKind.Capturing or DelegateProvenanceKind.RefBorrow =>
				DelegateValueFact.ScopedEnvironment(
					nominal,
					RetentionNode.Context(provenance.CapturedNames.Count)),
			DelegateProvenanceKind.BoundMethod =>
				DelegateValueFact.ReceiverBorrow(
					nominal,
					RetentionNode.Receiver(provenance.ReceiverBase?.Length ?? 0)),
			_ => DelegateValueFact.UnknownValue(nominal)
		};
	}

	/// <summary>
	/// Returns whether an expression denotes a safe-delegate value.
	/// </summary>
	public bool IsDelegateValueExpr(ExpressionSyntax expression, SymbolTable scope)
	{
		return expression switch
		{
			LambdaExpressionSyntax => true,
			MemberAccessExpressionSyntax memberAccess =>
				GetDelegateProvenance(memberAccess, scope).Kind == DelegateProvenanceKind.BoundMethod,
			IdentifierExpressionSyntax identifier => scope.Lookup(identifier.Name) is VariableSymbol { Type: DelegateTypeSymbol },
			_ => false
		};
	}
}
