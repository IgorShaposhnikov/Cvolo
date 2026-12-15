using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Emitter.LLVM.Codegen.ControlFlow;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen;

/// <summary>
/// Owns mutable LLVM code-generation state whose lifetime is exactly one emitted function.
/// A fresh instance is created for every user function and synthetic thunk so state cannot leak
/// across function boundaries.
/// </summary>
/// <remarks>
/// Compilation- and module-lifetime state deliberately does not belong here. Keeping that state
/// separate makes ownership, cleanup, unsafe-region tracking, and control-flow bookkeeping local
/// to the function currently being emitted.
/// </remarks>
internal sealed class FunctionCodegenContext
{
	/// <summary>
	/// Maps visible variable names to the LLVM storage or address used to read and write them.
	/// Entries include parameters, locals, captures, and function-visible aliases for globals.
	/// </summary>
	public Dictionary<string, LLVMValueRef> Locals { get; } = [];
	/// <summary>
	/// Tracks the semantic type associated with each entry in <see cref="Locals"/>.
	/// </summary>
	public Dictionary<string, TypeSymbol> VariableTypes { get; } = [];
	/// <summary>
	/// Names whose storage represents heap-owned values and therefore participates in heap cleanup.
	/// </summary>
	public HashSet<string> HeapAllocatedVars { get; } = [];
	private readonly Dictionary<string, VariableDeclarationSyntax> _heapOwnerDeclarations = new(StringComparer.Ordinal);

	/// <summary>
	/// Records the exact source owner represented by the current LLVM
	/// storage. Generated cleanup copies share their original declaration.
	/// </summary>
	internal void RegisterHeapOwner(VariableDeclarationSyntax declaration)
	{
		HeapAllocatedVars.Add(declaration.Name);
		_heapOwnerDeclarations[declaration.Name] = declaration.CleanupOrigin ?? declaration;
	}

	/// <summary>
	/// A name identifies a storage lookup, not a verified ownership
	/// obligation. Require the same source declaration before consuming
	/// a checked release or transfer selection.
	/// </summary>
	internal bool MatchesHeapOwner(VariableDeclarationSyntax declaration)
	{
		return _heapOwnerDeclarations.TryGetValue(declaration.Name, out var registered)
			&& ReferenceEquals(registered, declaration.CleanupOrigin ?? declaration);
	}

	/// <summary>
	/// Names whose ownership has already been moved out of the current function scope.
	/// Moved values must not be destroyed again during cleanup.
	/// </summary>
	public HashSet<string> MovedVars { get; } = [];
	/// <summary>
	/// Dotted field paths (for example <c>pair.First</c>) whose ownership has been moved out of
	/// an aggregate local. Projection-aware cleanup must skip these fields so a moved resource is
	/// not destroyed a second time.
	/// </summary>
	public HashSet<string> MovedFieldPaths { get; } = [];
	/// <summary>
	/// Names for which destruction or disposal has already been emitted.
	/// </summary>
	public HashSet<string> DisposedVars { get; } = [];
	/// <summary>
	/// Runtime ownership liveness flags keyed by move path (a whole local name such as
	/// <c>r</c> or a dotted field path such as <c>pair.First</c>). A flag holds an <c>i1</c>
	/// whose value is true when the projection currently owns a live value that must be
	/// destroyed. Flags make cleanup and replacement correct when a move, initialization, or
	/// reassignment occurs on only some control-flow paths.
	/// </summary>
	public Dictionary<string, LLVMValueRef> LiveFlags { get; } = [];

	/// <summary>
	/// Extra acquisition flags are required only when backing can exist
	/// independently of whole-value publication. Atomic declarations
	/// reuse their ordinary whole-live flag.
	/// </summary>
	internal Dictionary<string, LLVMValueRef> IndependentBackingFlags { get; } = [];

	/// <summary>
	/// Per-element liveness flag arrays for owned fixed arrays, keyed by the array root name.
	/// Each value is an alloca of <c>[N x i1]</c> where N is the element count; element i is true
	/// when element i currently holds a live owned value. Lets the array destructor loop and
	/// element replacement touch only live elements (uninitialized elements must never be destroyed).
	/// </summary>
	public Dictionary<string, LLVMValueRef> ElementLiveFlagArrays { get; } = [];

	/// <summary>
	/// SSA snapshots of bounds-checked logical indices at the corresponding
	/// admitted loan declarations. Never re-read a mutable index variable.
	/// </summary>
	public Dictionary<BorrowExpressionSyntax, LLVMValueRef> CapturedLoanIndices { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Entry-initialized registration counts for the legacy capture-free
	/// targeted defer adapter. Each normal owner exit drains to zero.
	/// </summary>
	public Dictionary<DeferSite, LLVMValueRef> CountedDefers { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Entry-initialized head slots of ordered legacy defer registrations.
	/// Each actual activation owns its nodes until the corresponding exit drains them.
	/// </summary>
	public Dictionary<DeferStack, LLVMValueRef> DeferStacks { get; } = new(ReferenceEqualityComparer.Instance);
	/// <summary>
	/// Current nesting depth of unsafe emission regions. A value greater than zero means the
	/// current emission point is allowed to perform operations guarded by unsafe semantics.
	/// </summary>
	public int UnsafeDepth { get; set; }
	/// <summary>
	/// Indicates that the source compatibility adapter cannot yet prove
	/// an exact backing disposition. This is not a transfer receipt and
	/// must not affect the physical cleanup of explicitly selected owners.
	/// </summary>
	public bool OwnershipTransferFunction { get; set; }

	/// <summary>
	/// A complete ordinary plan already accounts for every backing release
	/// on the verified executable graph. Compatibility edges cannot add
	/// heap obligations to this program.
	/// </summary>
	internal bool HasCompleteOrdinaryHeapCleanup { get; set; }

	/// <summary>
	/// A checked exact-transfer program covers all physical backing
	/// releases. Its additional compatibility exits have no authority
	/// to destroy heap owners.
	/// </summary>
	internal bool HasCompleteExactHeapCleanup { get; set; }

	/// <summary>
	/// A mapped release-only program accounts for every active reservation
	/// even when some dispositions remain unresolved. No unmapped exit
	/// may invent another physical release.
	/// </summary>
	internal bool HasCompletePartialHeapCleanup { get; set; }

	internal bool HasCompleteHeapCleanup => HasCompleteOrdinaryHeapCleanup || HasCompleteExactHeapCleanup || HasCompletePartialHeapCleanup;

	/// <summary>
	/// The verified hidden storage contract for each structural loop
	/// in a complete ordinary source plan.
	/// </summary>
	internal IReadOnlyDictionary<ForEachStatementSyntax, VerifiedStructuralIterator>? StructuralIterators { get; set; }

	/// <summary>
	/// Selects historical cleanup candidates only for source exits
	/// without a verified projection. Complete ordinary plans authorize
	/// no additional heap release here; unresolved escape behavior stays
	/// unchanged for the unsupported compatibility path.
	/// </summary>
	public IEnumerable<string> SelectCompatibilityCleanupOwners(IEnumerable<string> candidates)
	{
		return OwnershipTransferFunction || HasCompleteHeapCleanup
			? candidates.Where(name => !HeapAllocatedVars.Contains(name)) : candidates;
	}

	/// <summary>
	/// Shared normal exit for an admitted destructor's remaining children.
	/// Explicit void returns branch here after their lexical cleanup.
	/// </summary>
	public LLVMBasicBlockRef? DestructorEpilogue { get; set; }

	/// <summary>
	/// Exact return-edge selections supplied by the ownership pass for
	/// the bounded direct heap return compatibility path.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? DirectHeapReturnPlan { get; set; }

	/// <summary>
	/// Independently verified terminal releases without a complete
	/// backing transfer selection. Other owners stay on the unresolved
	/// compatibility route.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>? PartialHeapReturnReleases { get; set; }

	/// <summary>
	/// Active unresolved owners from the same verified terminal projection.
	/// They must match emitted storage but are not transfer selections.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>? PartialHeapReturnUnresolved { get; set; }

	/// <summary>
	/// Partial returns that must execute on their original conditional
	/// alternatives, even though both share the same cleanup obligations.
	/// </summary>
	public IReadOnlySet<ReturnStatementSyntax>? PartialSplitConditionalReturns { get; set; }

	/// <summary>
	/// Source suffixes replayed on independently checked predecessors.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<SyntaxNode>>? PartialSplitPredecessorReturns { get; set; }

	/// <summary>
	/// Ordered backing releases of direct verified source jumps. Missing
	/// sites still use the explicitly bounded compatibility route.
	/// </summary>
	public IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>>? DirectHeapJumpReleases { get; set; }

	/// <summary>
	/// Unresolved active owners on each independently checked direct
	/// jump. These declarations do not authorize release or transfer.
	/// </summary>
	public IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>>? DirectHeapJumpUnresolved { get; set; }

	/// <summary>
	/// Checked normal completions indexed by exact owner declarations.
	/// </summary>
	public IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion>? NormalHeapScopeReleases { get; set; }

	/// <summary>
	/// Verified intermediate release programs indexed by source splice.
	/// </summary>
	public IReadOnlyDictionary<CleanupExitSite, VerifiedHeapCleanupBoundary>? RoutedHeapReleases { get; set; }

	/// <summary>Hidden native ABI sret destination for the current function, when present.</summary>
	public LLVMValueRef? NativeSRetPointer { get; set; }
	/// <summary>Resolved native ABI signature plan for the current function, when it crosses a native boundary.</summary>
	public TypeLowering.NativeAbiFunctionPlan? NativeAbiPlan { get; set; }
	/// <summary>
	/// The <c>DISubprogram</c> describing the function currently being defined, or null when the
	/// function has no source-callable provenance (compiler-generated thunks) or when debug
	/// information is disabled. Null means no <c>!dbg</c> may be attached in this function.
	/// </summary>
	public IntPtr? DebugSubprogram { get; set; }
	/// <summary>
	/// Active loop targets, ordered from the innermost loop outward.
	/// </summary>
	public Stack<LoopCodegenFrame> LoopContexts { get; } = [];
	/// <summary>
	/// Break targets for active switch statements.
	/// </summary>
	public Stack<(LLVMBasicBlockRef Target, int EnclosingBlockDepth)> SwitchBreaks { get; } = [];
	/// <summary>
	/// Active labeled break targets used to resolve labeled <c>break</c> statements.
	/// </summary>
	public Stack<LabeledBreakCodegenFrame> LabeledBreaks { get; } = [];

	/// <summary>
	/// Lexical blocks active at the current emission point, containing
	/// only declarations already emitted in each block.
	/// </summary>
	public Stack<List<string>> LexicalBlocks { get; } = [];
}
