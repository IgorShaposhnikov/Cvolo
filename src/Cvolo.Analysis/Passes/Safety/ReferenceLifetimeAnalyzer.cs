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
/// Tracks ordinary ref/refvar and nullable-reference-option provenance for one function. Struct
/// reference-field provenance is delegated to <see cref="StructReferenceProvenanceTracker"/>, while
/// return-time validation is delegated to <see cref="ReferenceReturnValidator"/>.
/// </summary>
internal sealed class ReferenceLifetimeAnalyzer(
	BindingContext context,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> resolveExpressionType,
	Func<ExpressionSyntax, string?> getBaseIdentifierName,
	Func<string, bool> hasParentLock,
	Func<SafetyTier> getCurrentTier)
{
	private readonly StructReferenceProvenanceTracker _structReferences = new(context, resolveExpressionType, getBaseIdentifierName);
	private readonly Dictionary<string, string> _refVarTargets = [];
	private readonly HashSet<string> _heapVariables = [];
	private readonly Func<ExpressionSyntax, SymbolTable, TypeSymbol?> _resolveExpressionType = resolveExpressionType;
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;
	private readonly Func<string, bool> _hasParentLock = hasParentLock;
	private readonly Func<SafetyTier> _getCurrentTier = getCurrentTier;
	private ReferenceReturnValidator? _returnValidator;

	/// <summary>
	/// Lazily creates the validator that consumes the shared reference-provenance state for return checks.
	/// </summary>
	private ReferenceReturnValidator ReturnValidator
	{
		get => _returnValidator ??= new ReferenceReturnValidator(
			context,
			_structReferences.Targets,
			_refVarTargets,
			_heapVariables,
			_resolveExpressionType,
			_getBaseIdentifierName,
			_hasParentLock,
			_getCurrentTier);
	}

	/// <summary>
	/// Clears all per-function reference provenance state.
	/// </summary>
	public void Reset()
	{
		_structReferences.Reset();
		_refVarTargets.Clear();
		_heapVariables.Clear();
	}

	/// <summary>
	/// Removes block-scoped provenance associated with a reference variable leaving scope.
	/// Heap-owner state is intentionally retained for the duration of the function, matching
	/// the previous pass behavior.
	/// </summary>
	public void RemoveVariable(string name)
	{
		_structReferences.RemoveVariable(name);
		_refVarTargets.Remove(name);
	}

	/// <summary>
	/// Marks a local as owning heap-backed storage that may safely outlive the function.
	/// </summary>
	public void MarkHeapVariable(string name)
	{
		_heapVariables.Add(name);
	}

	/// <summary>
	/// Records reference provenance introduced by a variable declaration, including origin
	/// propagation for ref/refvar borrows, heap ownership, reference chains, and struct ref fields.
	/// </summary>
	public void TrackDeclaration(VariableDeclarationSyntax declaration, VariableSymbol symbol, SymbolTable scope)
	{
		if (declaration.Initializer is not { } initializer)
			return;

		var isReferenceDeclaration = declaration.Type is "ref" or "refvar";
		if (isReferenceDeclaration && initializer is BorrowExpressionSyntax borrowExpression)
		{
			TrackBorrowOrigin(symbol, borrowExpression, scope);
		}

		if (initializer is HeapAllocationExpressionSyntax)
		{
			MarkHeapVariable(declaration.Name);
		}

		if (IsTrackedReferenceType(symbol.Type))
		{
			TrackReferenceTarget(declaration.Name, initializer, scope, clearWhenMissing: false);
		}

		if (!isReferenceDeclaration && symbol.Type is StructTypeSymbol)
		{
			_structReferences.TrackStructRefTargets(declaration.Name, initializer, scope);
		}
	}

	/// <summary>
	/// Copies the borrowed local's origin onto a ref/refvar declaration symbol.
	/// </summary>
	private void TrackBorrowOrigin(VariableSymbol symbol, BorrowExpressionSyntax borrowExpression, SymbolTable scope)
	{
		var borrowedName = _getBaseIdentifierName(borrowExpression.Expression);
		if (borrowedName is null)
			return;

		if (scope.Lookup(borrowedName) is not VariableSymbol borrowed)
			return;

		symbol.Origin = borrowed.Origin;
	}

	/// <summary>
	/// Updates reference provenance after assignment to a named variable and enforces the global
	/// lifetime inequality for ref/refvar values.
	/// </summary>
	public void TrackAssignment(
		IdentifierExpressionSyntax left,
		VariableSymbol leftSymbol,
		ExpressionSyntax right,
		TextSpan span,
		SymbolTable scope)
	{
		if (leftSymbol.Type is StructTypeSymbol)
		{
			_structReferences.TrackStructRefTargets(left.Name, right, scope);
		}

		if (IsTrackedReferenceType(leftSymbol.Type))
		{
			TrackReferenceTarget(left.Name, right, scope, clearWhenMissing: true);
		}

		if (leftSymbol.Type is not PointerTypeSymbol)
			return;

		VariableSymbol? rightSymbol = null;

		if (right is BorrowExpressionSyntax borrow)
		{
			var rightName = _getBaseIdentifierName(borrow.Expression);
			if (rightName is not null)
			{
				rightSymbol = scope.Lookup(rightName) as VariableSymbol;
			}
		}
		else if (right is IdentifierExpressionSyntax rightIdentifier)
		{
			if (scope.Lookup(rightIdentifier.Name) is VariableSymbol { Type: PointerTypeSymbol } candidate)
			{
				rightSymbol = candidate;
			}
		}

		if (rightSymbol is null)
			return;

		leftSymbol.Origin = rightSymbol.Origin;

		if (leftSymbol.IsGlobal && rightSymbol.Origin != OriginKind.Global)
		{
			var message = $"Cannot assign {rightSymbol.Origin.ToString().ToLower()}-origin reference to global variable '{left.Name}': only global-origin references may be stored in globals";
			context.Diagnostics.Report(
				context.CurrentUnit!.Context,
				span,
				message,
				DiagnosticIds.CannotAssignOriginReferenceToGlobalVariableOnlyGlobalOriginR);
		}
	}

	/// <summary>
	/// Returns whether a type participates in tracked reference-chain provenance.
	/// </summary>
	private static bool IsTrackedReferenceType(TypeSymbol type)
	{
		if (type is PointerTypeSymbol)
			return true;

		return type is UnionTypeSymbol { IsOption: true, IsNpoEligible: true };
	}

	/// <summary>
	/// Records the base storage targeted by a ref/refvar or nullable-reference-option value.
	/// Reassignments may request removal when the new value has no trackable payload.
	/// </summary>
	public void TrackReferenceTarget(string name, ExpressionSyntax expression, SymbolTable scope, bool clearWhenMissing)
	{
		var targetBase = TryGetPayloadBase(expression, scope);
		if (targetBase is not null)
		{
			_refVarTargets[name] = targetBase;
		}
		else if (clearWhenMissing)
		{
			_refVarTargets.Remove(name);
		}
	}

	/// <summary>
	/// Validates reference lifetimes for a return statement using the shared per-function provenance state.
	/// </summary>
	public void VerifyReturnLifetime(ReturnStatementSyntax returnStatement, FunctionDeclarationSyntax function, SymbolTable scope)
	{
		ReturnValidator.VerifyReturnLifetime(returnStatement, function, scope);
	}

	/// <summary>
	/// For a ref/refvar or nullable-reference-option initializer, return the base identifier the
	/// reference ultimately points at (the payload expression for a reference option literal).
	/// </summary>
	private string? TryGetPayloadBase(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is StructInitializationExpressionSyntax { Initializers.Count: 1 } structInitialization)
		{
			if (_resolveExpressionType(structInitialization, scope) is UnionTypeSymbol unionType)
			{
				var variant = unionType.FindField(structInitialization.Initializers[0].MemberName);
				if (variant?.Type is PointerTypeSymbol)
					return _getBaseIdentifierName(structInitialization.Initializers[0].Expression);

				return null;
			}
		}

		return _getBaseIdentifierName(expression);
	}
}
