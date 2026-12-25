using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Borrowing;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Owns per-function borrow exclusivity state and parent-variable locks. Non-lexical borrow-use
/// scanning is delegated to <see cref="BorrowLivenessAnalyzer"/>. Value-move analysis is owned by
/// <see cref="MoveAnalyzer"/>, while safe-delegate provenance is owned by
/// <see cref="SafeDelegateProvenanceTracker"/>.
/// </summary>
internal sealed class BorrowTracker(BindingContext context, Func<ExpressionSyntax, string?> getBaseIdentifierName, Func<SafetyTier> getCurrentTier)
{
	/// <summary>
	/// Declares the finite active-borrow exclusivity fact domain.
	/// </summary>
	internal static readonly FlowDomainContract Contract = new(
		"borrow.exclusivity",
		"Active borrow loans and parent locks",
		"May-set of active loans with must-proven exclusive paths",
		"No active borrows",
		"Opaque active borrow in every capacity",
		"Union of possible active loans with conservative exclusivity intersection",
		"Declaration, use, release and scope-end transfer",
		"Release matching loans and invalidate unknown alias paths",
		"Borrow safety diagnostics and liveness queries",
		"borrow.exclusivity.v1");

	private readonly List<BorrowSymbol> _activeBorrows = [];
	private readonly Dictionary<string, DirectLoan> _indexedLoans = [];
	private readonly Stack<BlockStatementSyntax> _loanBlocks = [];

	private sealed record DirectLoan(VariableSymbol Root, BlockStatementSyntax Block, BorrowExpressionSyntax Borrow, IndexExpressionSyntax Place, ImmutableArray<int> Fields, VariableSymbol Binding);
	private readonly Dictionary<string, (string BorrowedName, bool IsMutable, int LastUseEnd, TextSpan DeclSpan)> _activeRefs = [];
	private readonly Dictionary<string, HashSet<string>> _parentLocks = [];
	// Entry snapshots protect outer references from inner-block NLL scans that
	// cannot see uses after the inner block or on a loop backedge.
	private readonly Stack<HashSet<string>> _protectedRefScopes = [];
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;
	private readonly Func<SafetyTier> _getCurrentTier = getCurrentTier;
	private BorrowLivenessAnalyzer? _livenessAnalyzer;
	private MirCallEffects? _loanEffects;

	/// <summary>
	/// The safety pass sees the completed ordinary binding publications.
	/// Build the closed call evidence only when a loan actually crosses
	/// a selected call, and reuse it within this pass instance.
	/// </summary>
	private bool ProvesNonRetainingLoanCall(HirCallSelection selection)
	{
		_loanEffects ??= MirCallEffects.Analyze(context);
		return _loanEffects.ProvesNonRetainingLoanCall(selection);
	}

	/// <summary>
	/// Provides non-lexical borrow-use scanning over the shared active-reference state.
	/// </summary>
	private BorrowLivenessAnalyzer LivenessAnalyzer => _livenessAnalyzer ??= new BorrowLivenessAnalyzer(_activeRefs, RemoveBorrower,
		name => _protectedRefScopes.Any(scope => scope.Contains(name)));

	/// <summary>Snapshot used to release borrows and reference names created inside one lexical block.
	/// </summary>
	internal readonly record struct BlockState(int BorrowCount, HashSet<string> RefNames);

	/// <summary>
	/// Clears all per-function borrow state.
	/// </summary>
	public void Reset()
	{
		_activeBorrows.Clear();
		_indexedLoans.Clear();
		_loanBlocks.Clear();
		_activeRefs.Clear();
		_parentLocks.Clear();
		_protectedRefScopes.Clear();
	}

	/// <summary>Returns whether a value currently has one or more child-reference locks.</summary>
	public bool HasParentLock(string name) => _parentLocks.ContainsKey(name);

	/// <summary>Captures the borrow state visible on entry to a lexical block.</summary>
	public BlockState CaptureBlockState(BlockStatementSyntax block)
	{
		_loanBlocks.Push(block);
		var state = new BlockState(_activeBorrows.Count, new HashSet<string>(_activeRefs.Keys));
		_protectedRefScopes.Push(state.RefNames);
		return state;
	}

	/// <summary>
	/// Releases borrows and reference names introduced after a block snapshot and returns the names
	/// whose separate lifetime-provenance state should also be discarded by the caller.
	/// </summary>
	public IReadOnlyList<string> ExitBlock(BlockState state)
	{
		// The child block has finished: outer borrows become eligible for
		// release when control returns to the enclosing block's NLL scan.
		_protectedRefScopes.Pop();
		_loanBlocks.Pop();
		if (_activeBorrows.Count > state.BorrowCount)
			_activeBorrows.RemoveRange(state.BorrowCount, _activeBorrows.Count - state.BorrowCount);

		var refsToRemove = _activeRefs.Keys.Where(k => !state.RefNames.Contains(k)).ToList();
		foreach (var name in refsToRemove)
		{
			RemoveBorrower(name);
		}

		return refsToRemove;
	}

	/// <summary>
	/// Releases active references whose names are not used by the current or any later statement in
	/// the block. The statement-start argument is retained to preserve the previous call contract.
	/// </summary>
	public void ReleaseExpiredBorrows(int currentStatementStart, BlockStatementSyntax block, int startIndex)
	{
		LivenessAnalyzer.ReleaseExpiredBorrows(currentStatementStart, block, startIndex);
	}

	/// <summary>
	/// Applies declaration-time borrow exclusivity rules for explicit <c>ref</c>/<c>refvar</c>
	/// bindings and registers the borrow when a base identifier can be determined.
	/// </summary>
	public void VerifyDeclarationBorrow(VariableDeclarationSyntax varDecl, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		if (TryRetainReadOnlyLoan(varDecl, scope))
			return;

		var direct = DirectIndexedLoan(varDecl, scope);
		if ((varDecl.Type is "refvar" or "ref" || direct is not null) && varDecl.Initializer is BorrowExpressionSyntax borrow)
		{
			var borrowedName = _getBaseIdentifierName(borrow.Expression);
			if (borrowedName != null)
			{
				var isMutable = direct is not null ? borrow.IsMutable : varDecl.Type == "refvar";

				// The unbound tier suspends *exclusive* borrow diagnostics, not provenance
				// bookkeeping. Record its syntactic origin and NLL lifetime without
				// registering a parent lock (which would re-enable old XOR restrictions).
				// Unsafe keeps the legacy responsibility for its raw-pointer accesses.
				if (_getCurrentTier() == SafetyTier.Unbound)
				{
					_activeRefs[varDecl.Name] = (borrowedName, isMutable, varDecl.Span.End, varDecl.Span);
					return;
				}
				if (_getCurrentTier() != SafetyTier.Safe)
					return;

				if (direct is not null && TryResolveCapturedLoan(varDecl, direct, function))
				{
					RegisterBorrow(varDecl.Name, borrowedName, isMutable, varDecl.Span);
					_indexedLoans[varDecl.Name] = direct;
					return;
				}

				// Outside the closed direct loan domain keep the existing conservative restrictions.
				var isIndexBorrow = borrow.Expression is IndexExpressionSyntax;
				if (isIndexBorrow && _parentLocks.ContainsKey(borrowedName))
				{
					context.Diagnostics.Report(context.CurrentUnit!.Context, varDecl.Span,
						$"'{borrowedName}' is already borrowed; cannot borrow multiple elements of the same array", DiagnosticIds.IsAlreadyBorrowedCannotBorrowMultipleElementsOfTheSameArray);
				}

				// Exclusive Mutability: check parent-level conflicts through the
				// canonical capability predicate without runtime borrow tables.
				var conflicts = _activeBorrows.Where(b => b.BorrowedName == borrowedName);
				if (BorrowCapabilityRules.Conflicts(isMutable, conflicts.Select(c => c.IsMutable)))
				{
					context.Diagnostics.Report(context.CurrentUnit!.Context, varDecl.Span,
						$"Cannot borrow '{borrowedName}' because an incompatible borrow is already active", DiagnosticIds.CannotBorrowBecauseAnIncompatibleBorrowIsAlreadyActive);
				}

				RegisterBorrow(varDecl.Name, borrowedName, isMutable, varDecl.Span);
				if (direct is not null)
					_indexedLoans[varDecl.Name] = direct;
			}
		}
	}

	/// <summary>
	/// A readonly copy keeps its own parent lock and the original
	/// evaluated index. Releasing the written source name must not
	/// release the backing while this descriptor is still needed.
	/// </summary>
	private bool TryRetainReadOnlyLoan(VariableDeclarationSyntax declaration, SymbolTable scope)
	{
		if (_getCurrentTier() != SafetyTier.Safe || declaration.Initializer is not IdentifierExpressionSyntax source
			|| !_indexedLoans.TryGetValue(source.Name, out var prior)
			|| !ReferenceEquals(scope.Lookup(source.Name), prior.Binding)
			|| prior.Binding.Type is not PointerTypeSymbol reference
			|| !CapturedIndexLoanDomain.IsReadOnlyCopy(context, declaration, reference)
			|| !context.VariableSymbols.TryGetValue(declaration, out var symbol))
			return false;

		RegisterBorrow(declaration.Name, prior.Root.Name, false, declaration.Span);
		_indexedLoans[declaration.Name] = prior with { Binding = symbol };
		return true;
	}

	/// <summary>
	/// Recognizes the exact local backing and the actual evaluated
	/// index expression. A reference alias is not an eligible backing.
	/// </summary>
	private DirectLoan? DirectIndexedLoan(VariableDeclarationSyntax declaration, SymbolTable scope)
	{
		if (_loanBlocks.Count == 0 || declaration.Initializer is not BorrowExpressionSyntax borrow
			|| CapturedIndexLoanDomain.GetIndex(borrow.Expression) is not { Left: IdentifierExpressionSyntax id } place
			|| scope.Lookup(id.Name) is not VariableSymbol
			{
				IsGlobal: false, IsHeapAllocated: false, IsMoved: false, IsMutable: true, Origin: OriginKind.Local,
				Type: ArrayTypeSymbol array
			} root
			|| !(CapturedIndexLoanDomain.IsScalarAggregate(array.ElementType, context)
				|| array.ElementType is StructTypeSymbol structure && OwnershipTypeFacts.NeedsDestruction(structure, context))
			|| !CapturedIndexLoanDomain.TryGetProjection(context, borrow.Expression, array.ElementType, out var fields, out var target)
			|| !context.VariableSymbols.TryGetValue(declaration, out var symbol)
			|| symbol.Type is not PointerTypeSymbol reference || !reference.ReferencedType.Equals(target)
			|| reference.IsMutable != borrow.IsMutable)
			return null;

		return new DirectLoan(root, _loanBlocks.Peek(), borrow, place, fields, symbol);
	}

	/// <summary>
	/// P04 only admits a new combination of loans when every active loan
	/// on the same backing is represented, and the restricted declaration
	/// domain rules out retained or rebound aliases. Other cases retain
	/// the prior compile-time rejection.
	/// </summary>
	private bool TryResolveCapturedLoan(VariableDeclarationSyntax declaration, DirectLoan current, FunctionDeclarationSyntax function)
	{
		var active = _activeBorrows.Where(loan => loan.BorrowedName == current.Root.Name).ToArray();
		if (active.Length == 0 || !_parentLocks.TryGetValue(current.Root.Name, out var locked)
			|| locked.Count != active.Length
			|| !CapturedIndexLoanDomain.IsClosed(context, function, current.Block, current.Root, ProvesNonRetainingLoanCall))
			return false;

		var conflicts = ImmutableArray.CreateBuilder<BorrowExpressionSyntax>();
		var previous = new List<DirectLoan>();
		var seen = new HashSet<BorrowExpressionSyntax>(ReferenceEqualityComparer.Instance);
		foreach (var loan in active)
		{
			if (!_indexedLoans.TryGetValue(loan.BorrowerName, out var prior)
				|| !ReferenceEquals(prior.Root, current.Root) || !ReferenceEquals(prior.Block, current.Block))
				return false;

			if (!seen.Add(prior.Borrow))
				continue;

			previous.Add(prior);
			if (!current.Borrow.IsMutable && !loan.IsMutable || CapturedIndexLoan.AreFieldsDisjoint(current.Fields, prior.Fields))
				continue;

			if (MovePathBuilder.TryGetConstantIndex(current.Place.Index, out var currentIndex)
				&& MovePathBuilder.TryGetConstantIndex(prior.Place.Index, out var previousIndex))
			{
				if (currentIndex == previousIndex)
				{
					context.Diagnostics.Report(context.CurrentUnit!.Context, declaration.Span,
						$"Cannot borrow '{current.Root.Name}[{currentIndex}]' because an incompatible borrow is already active",
						DiagnosticIds.CannotBorrowBecauseAnIncompatibleBorrowIsAlreadyActive);
				}

				continue;
			}

			conflicts.Add(prior.Borrow);
		}

		foreach (var prior in previous)
		{
			context.FactsWriter.CapturedIndexLoans.TryAdd(prior.Borrow, new CapturedIndexLoan(prior.Place, prior.Borrow.Expression, []));
		}

		context.FactsWriter.CapturedIndexLoans[current.Borrow] = new CapturedIndexLoan(current.Place, current.Borrow.Expression, conflicts.ToImmutable());
		return true;
	}

	/// <summary>
	/// Registers a borrow directly. This is used for compiler-created promoted references and the
	/// immutable lock associated with a ref-capturing lambda.
	/// </summary>
	public void RegisterBorrow(string borrowerName, string borrowedName, bool isMutable, TextSpan span)
	{
		_activeBorrows.Add(new BorrowSymbol(borrowerName, borrowedName, isMutable, span));
		_activeRefs[borrowerName] = (borrowedName, isMutable, span.End, span);
		RegisterParentLock(borrowedName, borrowerName);
	}

	/// <summary>
	/// Removes one borrower from the active borrow/ref sets and releases its parent lock.
	/// </summary>
	public void RemoveBorrower(string borrowerName)
	{
		_activeRefs.Remove(borrowerName);
		_indexedLoans.Remove(borrowerName);
		_activeBorrows.RemoveAll(b => b.BorrowerName == borrowerName);
		ReleaseParentLock(borrowerName);
	}

	///
	/// <summary>Reports a move or reassignment while the value still has an active child borrow.
	/// </summary>
	public void VerifyUnlocked(ExpressionSyntax expression, string verb)
	{
		var name = _getBaseIdentifierName(expression);
		if (name != null && _parentLocks.ContainsKey(name))
		{
			context.Diagnostics.Report(context.CurrentUnit!.Context, expression.Span,
				$"Cannot {verb} '{name}' while a field borrow is still active", DiagnosticIds.CannotWhileAFieldBorrowIsStillActive);
		}
	}


	///
	/// <summary>Adds a child-reference lock for the parent value.
	/// </summary>
	private void RegisterParentLock(string parentName, string refName)
	{
		if (!_parentLocks.TryGetValue(parentName, out var refs))
		{
			refs = [];
			_parentLocks[parentName] = refs;
		}

		refs.Add(refName);
	}

	/// <summary>
	/// Removes a child-reference lock from every parent that currently owns it.
	/// </summary>
	private void ReleaseParentLock(string refName)
	{
		var parentKeys = _parentLocks.Where(kv => kv.Value.Contains(refName)).Select(kv => kv.Key).ToList();
		foreach (var parent in parentKeys)
		{
			_parentLocks[parent].Remove(refName);
			if (_parentLocks[parent].Count == 0)
				_parentLocks.Remove(parent);
		}
	}
}
