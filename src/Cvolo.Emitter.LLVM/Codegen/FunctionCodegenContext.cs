using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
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

	/// <summary>
	/// Heap-owned locals that may be reachable from the returned graph of
	/// an unbound callable. Inner lexical cleanup preserves them until the
	/// actual return edge decides which owners transfer to the caller.
	/// </summary>
	internal HashSet<string> EscapingHeapOwners { get; } = new(StringComparer.Ordinal);
	/// <summary>
	/// Heap-owned locals whose storage escapes through each return
	/// expression of an unbound callable. The listed owners transfer to
	/// the caller on that return edge and are not released by lexical
	/// cleanup for the same path.
	/// </summary>
	internal Dictionary<ExpressionSyntax, HashSet<string>> EscapingReturnOwners { get; } = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, VariableDeclarationSyntax> _heapOwnerDeclarations = new(StringComparer.Ordinal);

	/// <summary>
	/// Reports whether a value type can transitively carry a heap-backed
	/// reference that must remain valid after a callable returns.
	/// </summary>
	internal static bool CarriesHeapReference(TypeSymbol type)
	{
		return type switch
		{
			PointerTypeSymbol or RawPointerTypeSymbol => true,
			StructTypeSymbol structType => structType.Fields.Any(field => CarriesHeapReference(field.Type)),
			UnionTypeSymbol { IsUnsafe: true } => false,
			UnionTypeSymbol unionType => unionType.Fields.Any(field => CarriesHeapReference(field.Type)),
			ArrayTypeSymbol arrayType => CarriesHeapReference(arrayType.ElementType),
			SliceTypeSymbol sliceType => CarriesHeapReference(sliceType.ElementType),
			_ => false
		};
	}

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
	public Dictionary<BorrowExpressionSyntax, LLVMValueRef> CapturedLoanIndices { get; } = [with(ReferenceEqualityComparer.Instance)];

	/// <summary>
	/// Entry-initialized registration counts for the legacy capture-free
	/// targeted defer adapter. Each normal owner exit drains to zero.
	/// </summary>
	public Dictionary<DeferSite, LLVMValueRef> CountedDefers { get; } = [with(ReferenceEqualityComparer.Instance)];

	/// <summary>
	/// Entry-initialized head slots of ordered legacy defer registrations.
	/// Each actual activation owns its nodes until the corresponding exit drains them.
	/// </summary>
	public Dictionary<DeferStack, LLVMValueRef> DeferStacks { get; } = [with(ReferenceEqualityComparer.Instance)];
	/// <summary>
	/// Current nesting depth of unsafe emission regions. A value greater than zero means the
	/// current emission point is allowed to perform operations guarded by unsafe semantics.
	/// </summary>
	public int UnsafeDepth { get; set; }
	/// <summary>
	/// Reports that a checked per-owner cleanup projection was supplied for
	/// the current function. This is a contract check only; it never selects
	/// owners or suppresses their cleanup.
	/// </summary>
	internal bool HasVerifiedCleanupProjection { get; set; }

	/// <summary>
	/// The verified hidden storage contract for each structural loop
	/// in a complete ordinary source plan.
	/// </summary>
	internal IReadOnlyDictionary<ForEachStatementSyntax, VerifiedStructuralIterator>? StructuralIterators { get; set; }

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
