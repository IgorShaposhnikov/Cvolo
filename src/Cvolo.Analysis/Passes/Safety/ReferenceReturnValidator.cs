using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Validates return-time reference lifetimes against the shared provenance state maintained by
/// <see cref="ReferenceLifetimeAnalyzer"/> without introducing an additional syntax traversal.
/// </summary>
internal sealed class ReferenceReturnValidator(
	BindingContext context,
	Dictionary<string, HashSet<string>> structRefTargets,
	Dictionary<string, string> refVarTargets,
	HashSet<string> heapVariables,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> resolveExpressionType,
	Func<ExpressionSyntax, string?> getBaseIdentifierName,
	Func<string, bool> hasParentLock,
	Func<SafetyTier> getCurrentTier)
{
	private readonly Dictionary<string, HashSet<string>> _structRefTargets = structRefTargets;
	private readonly Dictionary<string, string> _refVarTargets = refVarTargets;
	private readonly HashSet<string> _heapVariables = heapVariables;
	private readonly Func<ExpressionSyntax, SymbolTable, TypeSymbol?> _resolveExpressionType = resolveExpressionType;
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;
	private readonly Func<string, bool> _hasParentLock = hasParentLock;
	private readonly Func<SafetyTier> _getCurrentTier = getCurrentTier;
	private AggregateReturnLifetimeValidator? _aggregateReturns;
	private StructReturnLifetimeValidator? _structReturns;

	/// <summary>
	/// Lazily creates the validator for inline pointer-bearing aggregate return values.
	/// </summary>
	private AggregateReturnLifetimeValidator AggregateReturns
	{
		get => _aggregateReturns ??= new AggregateReturnLifetimeValidator(
			context,
			_getBaseIdentifierName,
			IsDanglingTarget,
			ResolveUltimateTarget);
	}

	/// <summary>
	/// Lazily creates the validator for tracked struct values returned by value.
	/// </summary>
	private StructReturnLifetimeValidator StructReturns
	{
		get => _structReturns ??= new StructReturnLifetimeValidator(
			context,
			_structRefTargets,
			IsDanglingTarget);
	}

	/// <summary>
	/// Validates reference lifetimes for a return statement, including direct references,
	/// reference-bearing structs, and inline pointer-bearing aggregate values.
	/// </summary>
	public void VerifyReturnLifetime(
		ReturnStatementSyntax returnStatement,
		FunctionDeclarationSyntax function,
		SymbolTable scope)
	{
		if (returnStatement.Expression is null)
			return;

		// Lifetime checks are disabled in the unsafe tier.
		if (_getCurrentTier() == SafetyTier.Unsafe)
			return;

		// Case 1: return ref expr; — BorrowExpressionSyntax wrapping an identifier.
		if (returnStatement.Expression is BorrowExpressionSyntax { Expression: IdentifierExpressionSyntax borrowIdentifier })
		{
			if (IsDanglingTarget(borrowIdentifier.Name, scope))
			{
				var message = $"Cannot return reference to local variable '{borrowIdentifier.Name}' (dangling reference)";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					returnStatement.Expression.Span,
					message,
					DiagnosticIds.CannotReturnReferenceToLocalVariableDanglingReference);
			}

			return;
		}

		// Case 2: return r; where r is a ref/refvar variable (PointerTypeSymbol).
		if (returnStatement.Expression is IdentifierExpressionSyntax identifier)
		{
			if (scope.Lookup(identifier.Name) is VariableSymbol { Type: PointerTypeSymbol })
			{
				if (IsDanglingTarget(identifier.Name, scope))
				{
					var message = $"Cannot return reference to local variable '{identifier.Name}' (dangling reference)";
					context.Diagnostics.Report(
						context.CurrentUnit!.Context,
						returnStatement.Expression.Span,
						message,
						DiagnosticIds.CannotReturnReferenceToLocalVariableDanglingReference);
				}
			}

			// Case 3: return by value of a variable whose fields are currently borrowed.
			if (_hasParentLock(identifier.Name))
			{
				var message = $"Cannot return '{identifier.Name}' by value while a field borrow is still active";
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					returnStatement.Expression.Span,
					message,
					DiagnosticIds.CannotReturnByValueWhileAFieldBorrowIsStillActive);
			}

			// Case 4: return by value of a struct whose ref fields point to locals (§3C).
			if (scope.Lookup(identifier.Name) is VariableSymbol { Type: StructTypeSymbol returnedStruct })
			{
				StructReturns.VerifyStructByValueReturn(
					returnedStruct,
					identifier.Name,
					returnStatement.Expression.Span,
					scope);
			}

			return;
		}

		// Case 5: return a pointer-bearing value constructed inline (struct literal, non-nullable
		// reference option literal, or a reference-field member access). Every reachable reference
		// payload must ultimately point at heap, global, or parameter storage; a non-heap stack local
		// would dangle once the caller takes ownership of the returned graph (heap-relative provenance).
		if (_resolveExpressionType(returnStatement.Expression, scope) is not { } returnType)
			return;

		if (!AggregateReturnLifetimeValidator.TypeTransitivelyHasRefs(returnType))
			return;

		AggregateReturns.VerifyHeapRelativeReturn(
			returnStatement.Expression,
			returnType,
			returnStatement.Expression.Span,
			scope);
	}

	/// <summary>
	/// Resolves a variable name through reference chains to the concrete variable whose storage the
	/// reference ultimately points at (heap-relative provenance). The search is cycle-safe.
	/// </summary>
	private string? ResolveUltimateTarget(string name, SymbolTable scope)
	{
		var visitedNames = new HashSet<string>();
		string? currentName = name;

		while (currentName is not null)
		{
			if (!visitedNames.Add(currentName))
				break;

			if (!_refVarTargets.TryGetValue(currentName, out var nextName))
				break;

			currentName = nextName;
		}

		return currentName;
	}

	/// <summary>
	/// Returns whether a reference target points at a non-heap stack-local variable that would dangle
	/// once ownership of the returned graph transfers to a caller. Heap allocations, globals, and
	/// parameters all outlive the function and are therefore safe escape targets.
	/// </summary>
	private bool IsDanglingTarget(string targetName, SymbolTable scope)
	{
		var ultimate = ResolveUltimateTarget(targetName, scope) ?? targetName;
		if (_heapVariables.Contains(ultimate))
			return false;

		if (scope.Lookup(ultimate) is not VariableSymbol symbol)
			return false;

		return symbol.Origin == OriginKind.Local;
	}
}
