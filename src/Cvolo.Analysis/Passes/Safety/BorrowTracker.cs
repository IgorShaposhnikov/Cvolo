using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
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

	/// <summary>
	/// Captures one direct captured-index loan with its root local, lexical block,
	/// borrow expression, selected place, field path, and pointer binding.
	/// </summary>
	private sealed record DirectLoan(
		VariableSymbol Root,
		BlockStatementSyntax Block,
		BorrowExpressionSyntax Borrow,
		IndexExpressionSyntax Place,
		ImmutableArray<int> Fields,
		VariableSymbol Binding);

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
	private BorrowLivenessAnalyzer LivenessAnalyzer
	{
		get => _livenessAnalyzer ??= new BorrowLivenessAnalyzer(
			_activeRefs,
			RemoveBorrower,
			IsProtectedReference);
	}

	/// <summary>
	/// Returns whether any active protected scope still contains the named reference.
	/// </summary>
	private bool IsProtectedReference(string referenceName)
	{
		return _protectedRefScopes.Any(scope => scope.Contains(referenceName));
	}

	/// <summary>
	/// Snapshot used to release borrows and reference names created inside one lexical block.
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

	/// <summary>
	/// Returns whether a value currently has one or more child-reference locks.
	/// </summary>
	public bool HasParentLock(string name)
	{
		return _parentLocks.ContainsKey(name);
	}

	/// <summary>
	/// Captures the borrow state visible on entry to a lexical block.
	/// </summary>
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
		{
			_activeBorrows.RemoveRange(state.BorrowCount, _activeBorrows.Count - state.BorrowCount);
		}

		var refsToRemove = _activeRefs.Keys
			.Where(referenceName => !state.RefNames.Contains(referenceName))
			.ToList();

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
	public void VerifyDeclarationBorrow(VariableDeclarationSyntax declaration, SymbolTable scope, FunctionDeclarationSyntax function)
	{
		if (TryRetainReadOnlyLoan(declaration, scope))
			return;

		var direct = DirectIndexedLoan(declaration, scope);
		if (declaration.Type is not ("refvar" or "ref") && direct is null)
			return;

		if (declaration.Initializer is not BorrowExpressionSyntax borrow)
			return;

		var borrowedName = _getBaseIdentifierName(borrow.Expression);
		if (borrowedName is null)
			return;

		var isMutable = direct is not null ? borrow.IsMutable : declaration.Type == "refvar";

		// The unbound tier suspends *exclusive* borrow diagnostics, not provenance
		// bookkeeping. Record its syntactic origin and NLL lifetime without
		// registering a parent lock (which would re-enable old XOR restrictions).
		// Unsafe keeps the legacy responsibility for its raw-pointer accesses.
		if (_getCurrentTier() == SafetyTier.Unbound)
		{
			_activeRefs[declaration.Name] = (borrowedName, isMutable, declaration.Span.End, declaration.Span);

			return;
		}

		if (_getCurrentTier() != SafetyTier.Safe)
			return;

		if (direct is not null && TryResolveCapturedLoan(declaration, direct, function))
		{
			RegisterBorrow(declaration.Name, borrowedName, isMutable, declaration.Span);
			_indexedLoans[declaration.Name] = direct;

			return;
		}

		// Outside the closed direct loan domain keep the existing conservative restrictions.
		var isIndexBorrow = borrow.Expression is IndexExpressionSyntax;
		if (isIndexBorrow && _parentLocks.ContainsKey(borrowedName))
		{
			var alreadyBorrowedMessage = $"'{borrowedName}' is already borrowed; cannot borrow multiple elements of the same array";
			context.Diagnostics.Report(
				context.CurrentUnit!.Context,
				declaration.Span,
				alreadyBorrowedMessage,
				DiagnosticIds.IsAlreadyBorrowedCannotBorrowMultipleElementsOfTheSameArray);
		}

		// Exclusive mutability: check parent-level conflicts through the canonical
		// capability predicate without runtime borrow tables.
		var conflicts = _activeBorrows.Where(borrowSymbol => borrowSymbol.BorrowedName == borrowedName);
		if (BorrowCapabilityRules.Conflicts(isMutable, conflicts.Select(conflict => conflict.IsMutable)))
		{
			var incompatibleBorrowMessage = $"Cannot borrow '{borrowedName}' because an incompatible borrow is already active";
			context.Diagnostics.Report(
				context.CurrentUnit!.Context,
				declaration.Span,
				incompatibleBorrowMessage,
				DiagnosticIds.CannotBorrowBecauseAnIncompatibleBorrowIsAlreadyActive);
		}

		RegisterBorrow(declaration.Name, borrowedName, isMutable, declaration.Span);

		if (direct is not null)
		{
			_indexedLoans[declaration.Name] = direct;
		}
	}

	/// <summary>
	/// A readonly copy keeps its own parent lock and the original
	/// evaluated index. Releasing the written source name must not
	/// release the backing while this descriptor is still needed.
	/// </summary>
	private bool TryRetainReadOnlyLoan(VariableDeclarationSyntax declaration, SymbolTable scope)
	{
		if (_getCurrentTier() != SafetyTier.Safe)
			return false;

		if (declaration.Initializer is not IdentifierExpressionSyntax source)
			return false;

		if (!_indexedLoans.TryGetValue(source.Name, out var prior))
			return false;

		if (!ReferenceEquals(scope.Lookup(source.Name), prior.Binding))
			return false;

		if (prior.Binding.Type is not PointerTypeSymbol reference)
			return false;

		if (!CapturedIndexLoanDomain.IsReadOnlyCopy(context, declaration, reference))
			return false;

		if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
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
		if (_loanBlocks.Count == 0)
			return null;

		if (declaration.Initializer is not BorrowExpressionSyntax borrow)
			return null;

		if (CapturedIndexLoanDomain.GetIndex(borrow.Expression) is not
			{
				Left: IdentifierExpressionSyntax identifier
			} place)
		{
			return null;
		}

		if (scope.Lookup(identifier.Name) is not VariableSymbol
			{
				IsGlobal: false,
				IsHeapAllocated: false,
				IsMoved: false,
				IsMutable: true,
				Origin: OriginKind.Local,
				Type: ArrayTypeSymbol array
			} root)
		{
			return null;
		}

		if (!IsSupportedElementType(array.ElementType))
			return null;

		if (!CapturedIndexLoanDomain.TryGetProjection(
			context,
			borrow.Expression,
			array.ElementType,
			out var fields,
			out var target))
		{
			return null;
		}

		if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
			return null;

		if (symbol.Type is not PointerTypeSymbol reference)
			return null;

		if (!reference.ReferencedType.Equals(target))
			return null;

		if (reference.IsMutable != borrow.IsMutable)
			return null;

		return new DirectLoan(root, _loanBlocks.Peek(), borrow, place, fields, symbol);
	}

	/// <summary>
	/// Returns whether an array element may take part in a captured-index loan
	/// because it is a scalar aggregate or a struct requiring destruction.
	/// </summary>
	private bool IsSupportedElementType(TypeSymbol elementType)
	{
		if (CapturedIndexLoanDomain.IsScalarAggregate(elementType, context))
			return true;

		if (elementType is not StructTypeSymbol structure)
			return false;

		return OwnershipTypeFacts.NeedsDestruction(structure, context);
	}

	/// <summary>
	/// Admits a new combination of captured-index loans only when every active loan
	/// on the same backing is represented and the restricted declaration domain rules
	/// out retained or rebound aliases; other cases retain prior compile-time rejection.
	/// </summary>
	private bool TryResolveCapturedLoan(VariableDeclarationSyntax declaration, DirectLoan current, FunctionDeclarationSyntax function)
	{
		var active = _activeBorrows
			.Where(loan => loan.BorrowedName == current.Root.Name)
			.ToArray();
		if (active.Length == 0)
			return false;

		if (!_parentLocks.TryGetValue(current.Root.Name, out var locked))
			return false;

		if (locked.Count != active.Length)
			return false;

		if (!CapturedIndexLoanDomain.IsClosed(
			context,
			function,
			current.Block,
			current.Root,
			ProvesNonRetainingLoanCall))
		{
			return false;
		}

		var conflicts = ImmutableArray.CreateBuilder<BorrowExpressionSyntax>();
		var previous = new List<DirectLoan>();
		var seen = new HashSet<BorrowExpressionSyntax>(ReferenceEqualityComparer.Instance);

		foreach (var loan in active)
		{
			if (!_indexedLoans.TryGetValue(loan.BorrowerName, out var prior))
				return false;

			if (!ReferenceEquals(prior.Root, current.Root))
				return false;

			if (!ReferenceEquals(prior.Block, current.Block))
				return false;

			if (!seen.Add(prior.Borrow))
				continue;

			previous.Add(prior);

			if (!current.Borrow.IsMutable && !loan.IsMutable)
				continue;

			if (CapturedIndexLoan.AreFieldsDisjoint(current.Fields, prior.Fields))
				continue;

			if (TryGetConstantLoanIndices(current.Place, prior.Place, out var currentIndex, out var previousIndex))
			{
				if (currentIndex == previousIndex)
				{
					var message = $"Cannot borrow '{current.Root.Name}[{currentIndex}]' because an incompatible borrow is already active";
					context.Diagnostics.Report(
						context.CurrentUnit!.Context,
						declaration.Span,
						message,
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
	/// Resolves both constant index expressions of two conflicting captured loans and
	/// reports whether both indices are compile-time constants.
	/// </summary>
	private static bool TryGetConstantLoanIndices(
		IndexExpressionSyntax currentPlace,
		IndexExpressionSyntax previousPlace,
		out int currentIndex,
		out int previousIndex)
	{
		if (!MovePathBuilder.TryGetConstantIndex(currentPlace.Index, out currentIndex))
		{
			previousIndex = 0;

			return false;
		}

		if (!MovePathBuilder.TryGetConstantIndex(previousPlace.Index, out previousIndex))
			return false;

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
		_activeBorrows.RemoveAll(borrow => borrow.BorrowerName == borrowerName);
		ReleaseParentLock(borrowerName);
	}

	/// <summary>
	/// Reports a move or reassignment while the value still has an active child borrow.
	/// </summary>
	public void VerifyUnlocked(ExpressionSyntax expression, string verb)
	{
		var name = _getBaseIdentifierName(expression);
		if (name is not null && _parentLocks.ContainsKey(name))
		{
			var message = $"Cannot {verb} '{name}' while a field borrow is still active";
			context.Diagnostics.Report(
				context.CurrentUnit!.Context,
				expression.Span,
				message,
				DiagnosticIds.CannotWhileAFieldBorrowIsStillActive);
		}
	}

	/// <summary>
	/// Adds a child-reference lock for the parent value.
	/// </summary>
	private void RegisterParentLock(string parentName, string referenceName)
	{
		if (!_parentLocks.TryGetValue(parentName, out var refs))
		{
			refs = [];
			_parentLocks[parentName] = refs;
		}

		refs.Add(referenceName);
	}

	/// <summary>
	/// Removes a child-reference lock from every parent that currently owns it.
	/// </summary>
	private void ReleaseParentLock(string referenceName)
	{
		var parentKeys = _parentLocks
			.Where(parentEntry => parentEntry.Value.Contains(referenceName))
			.Select(parentEntry => parentEntry.Key)
			.ToList();

		foreach (var parent in parentKeys)
		{
			_parentLocks[parent].Remove(referenceName);

			if (_parentLocks[parent].Count == 0)
			{
				_parentLocks.Remove(parent);
			}
		}
	}
}
