using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Holds semantic binding state and published facts for one compilation snapshot.
/// </summary>
public sealed partial class BindingContext
{
	internal BoundFactStore Facts { get; } = new();
	private BoundFactStore.Writer? _factsWriter;

	/// <summary>
	/// Binding-only write surface for <see cref="Facts"/>. It is available until binding seals
	/// the bound facts, after which reads come only from read-only snapshots.
	/// </summary>
	internal BoundFactStore.Writer FactsWriter
	{
		get => Facts.IsFrozen
			? throw new InvalidOperationException("Bound facts are frozen after binding.")
			: _factsWriter ??= new BoundFactStore.Writer(Facts);
	}

	/// <summary>
	/// Binds and records a binary node synthesized by a post-binding
	/// executable lowering. The operation uses canonical scalar binding so
	/// later consumers never infer operator semantics from syntax.
	/// </summary>
	internal ResolvedBinaryExpression RegisterSynthesizedBinary(BinaryExpressionSyntax syntax)
	{
		var resolved = BinaryExpressionBinder.Bind(this, syntax, TypeSymbol.Int, TypeSymbol.Int);
		if (!resolved.IsSuccess)
		{
			throw new InvalidOperationException(
				$"Synthesized binary operation '{syntax.Operator}' failed canonical binding.");
		}

		Facts.RegisterSynthesizedBinary(syntax, resolved);

		return resolved;
	}

	private readonly QuerySnapshot _queries;

	internal QuerySnapshot SemanticQueries
	{
		get => _queries;
	}

	/// <summary>
	/// Snapshot identity attached to every written origin created by this
	/// binding run. A new analysis revision allocates a distinct token.
	/// </summary>
	internal HirSnapshotRevision SnapshotRevision { get; }

	/// <summary>
	/// Creates a written source origin tied to this binding snapshot revision.
	/// </summary>
	internal HirWrittenOrigin WrittenOrigin(string filePath, TextSpan span)
	{
		return HirOrigin.Written(filePath, SnapshotRevision, span);
	}

	/// <summary>
	/// Creates a written source origin for one exact source syntax occurrence.
	/// </summary>
	internal HirWrittenOrigin WrittenOrigin(string filePath, SyntaxNode syntax)
	{
		return WrittenOrigin(filePath, syntax.Span);
	}

	/// <summary>
	/// Complete explicit closure observed during the current binding run.
	/// </summary>
	internal string? CapturedModuleClosure { get; set; }

	private DefaultabilityAnalyzer? _defaultability;
	internal DefaultabilityAnalyzer Defaultability
	{
		get => _defaultability ??= new DefaultabilityAnalyzer(_queries);
	}

	/// <summary>
	/// Creates a binding context over the standalone compilation snapshot.
	/// </summary>
	public BindingContext()
		: this(CompilationInputDomain.CreateStandaloneSnapshot())
	{
	}

	/// <summary>
	/// Creates a binding context over the supplied semantic query snapshot and pins its revision.
	/// </summary>
	internal BindingContext(QuerySnapshot queries)
	{
		_queries = queries;
		SnapshotRevision = new HirSnapshotRevision(queries.RevisionIdentity);
	}

	private readonly Dictionary<CompilationContext, IReadOnlyDictionary<string, string>> _importedAbiContracts = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Associates persisted callable contracts with the selected producer unit.
	/// Source-backed units do not require precompiled transport descriptors.
	/// </summary>
	public void RegisterImportedAbiContracts(CompilationContext unit, IReadOnlyDictionary<string, string> contracts)
	{
		_importedAbiContracts.Add(unit, contracts.ToImmutableDictionary(StringComparer.Ordinal));
	}

	/// <summary>
	/// Validates reconstructed concrete signatures after binding and before lowering.
	/// A recorded contract cannot be replaced by a locally guessed ABI.
	/// </summary>
	public void ValidateImportedAbiContracts()
	{
		foreach (var (declaration, symbol) in DeclaredFunctionSymbols)
		{
			var unit = symbol.DeclaringUnit;
			if (unit is null)
				continue;

			if (!_importedAbiContracts.TryGetValue(unit.Context, out var contracts))
				continue;

			var key = CallableAbiContractKey(unit.NamespaceDeclaration?.Name, declaration);

			if (declaration.GenericParameters.Count != 0)
				continue;

			if (!contracts.TryGetValue(key, out var expected))
			{
				var missingContractMessage = $"Imported callable '{symbol.Name}' has no producer ABI contract. Rebuild the package.";
				Diagnostics.Report(unit.Context, declaration.NameSpan, missingContractMessage, DiagnosticIds.ImportedCallableAbiMismatch);

				continue;
			}

			var kind = symbol.IsNativeAbi || symbol.IsExported ? ABI.AbiSignatureKind.Native : ABI.AbiSignatureKind.Internal;
			if (HasCompatibleImportedAbiContract(symbol, kind, expected))
				continue;

			var incompatibleContractMessage = $"Imported callable '{symbol.Name}' has an incompatible ABI contract. Rebuild the package for this compiler and target.";
			Diagnostics.Report(unit.Context, declaration.NameSpan, incompatibleContractMessage, DiagnosticIds.ImportedCallableAbiMismatch);
		}
	}

	/// <summary>
	/// Checks whether the callable's canonical signature matches the producer's persisted ABI contract.
	/// </summary>
	private bool HasCompatibleImportedAbiContract(FunctionSymbol symbol, ABI.AbiSignatureKind kind, string expected)
	{
		var parameterTypes = symbol.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();
		var hasSignature = AbiPlans.TryGetSignature(
			symbol.ReturnType,
			parameterTypes,
			kind,
			symbol.CallingConvention,
			symbol.IsVariadic,
			out var plan);
		if (!hasSignature)
			return false;

		if (!plan.TryGetExternalContract(out var actual))
			return false;

		return string.Equals(expected, actual, StringComparison.Ordinal);
	}

	/// <summary>
	/// Locates a serialized callable declaration within its producer unit.
	/// The actual compatibility proof uses bound semantic identities, not this lookup key.
	/// </summary>
	public static string CallableAbiContractKey(string? namespaceName, FunctionDeclarationSyntax declaration)
	{
		return CallableAbiContractKey(namespaceName, declaration.Name, declaration.Parameters.Select(parameter => parameter.Type));
	}

	/// <summary>
	/// Builds the same declaration lookup key for syntax and serialized API metadata.
	/// Length prefixes preserve parameter boundaries, including nested generic arguments.
	/// </summary>
	public static string CallableAbiContractKey(string? namespaceName, string name, IEnumerable<string> parameterTypes)
	{
		var parts = new[] { namespaceName ?? string.Empty, name }.Concat(parameterTypes);

		return string.Concat(parts.Select(part => part.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + part));
	}

	private TargetContext? _target;
	private int _configuredPointerBytes = IntPtr.Size;
	private string _configuredTargetDisplay = "host";
	private string? _configuredDataLayout;
	private bool _allowNativeAggregates = true;

	/// <summary>
	/// One target input for the entire binding snapshot. Access seals the pre-bind configuration;
	/// facts and imported plans can never survive a target mutation within this snapshot.
	/// </summary>
	public TargetContext Target
	{
		get => _target ??= TargetContext.Create(_configuredTargetDisplay, _configuredPointerBytes, _configuredDataLayout, _allowNativeAggregates);
	}

	/// <summary>
	/// Configures the resolved target before any semantic query or imported-plan registration.
	/// Changing target requires a new binding context.
	/// </summary>
	public void ConfigureTarget(TargetContext target)
	{
		ArgumentNullException.ThrowIfNull(target);

		if (_target is not null && !ReferenceEquals(_target, target))
		{
			throw new InvalidOperationException(
				"The target is already fixed for this binding snapshot.");
		}

		_target = target;
		var environment = _resolutionEnvironment.Value;
		if (environment is not null)
		{
			_resolutionEnvironment.Value = environment with { Target = target };
		}
	}

	/// <summary>
	/// Rejects pre-bind configuration changes once a resolved target has been published.
	/// </summary>
	private void RequireUnsealedTarget()
	{
		if (_target is not null)
		{
			throw new InvalidOperationException(
				"The target is already fixed for this binding snapshot.");
		}
	}

	/// <summary>
	/// Pre-bind compatibility configuration for existing standalone binder clients.
	/// Production clients supply one resolved TargetContext.
	/// </summary>
	public int NativePointerBytes
	{
		get => _target?.PointerBytes ?? _configuredPointerBytes;
		set
		{
			RequireUnsealedTarget();
			_configuredPointerBytes = value;
		}
	}

	public bool NativeAggregateAbiSupported
	{
		get => Target.SupportsNativeAggregateAbi;
		set
		{
			RequireUnsealedTarget();
			_allowNativeAggregates = value;
		}
	}
	public DiagnosticBag Diagnostics { get; } = new();
	private ClassificationAnalyzer? _classification;
	public ClassificationAnalyzer Classification
	{
		get => _classification ??= new ClassificationAnalyzer(this);
	}
	public SymbolTable Globals { get; } = new();
	public Dictionary<string, StructTypeSymbol> StructTypes { get; } = [];

	/// <summary>
	/// Source-declared aggregate members whose type could not be resolved. These are
	/// NOT storage fields: a successful ABI/layout may never be synthesized from them.
	/// Entries belong to this compilation snapshot, including its generic instances.
	/// </summary>
	public sealed record InvalidAggregateMember(SyntaxNode Declaration, string CauseDiagnosticId);

	private readonly Dictionary<string, Dictionary<string, InvalidAggregateMember>> _invalidStructMembers = new(StringComparer.Ordinal);
	private readonly Dictionary<string, Dictionary<string, InvalidAggregateMember>> _invalidUnionMembers = new(StringComparer.Ordinal);

	/// <summary>
	/// Records an unresolved aggregate member so later layout and ABI queries fail closed.
	/// </summary>
	public void RegisterInvalidAggregateMember(string owner, string member, SyntaxNode declaration, string causeDiagnosticId, bool isUnion)
	{
		var table = isUnion ? _invalidUnionMembers : _invalidStructMembers;
		if (!table.TryGetValue(owner, out var members))
		{
			members = new Dictionary<string, InvalidAggregateMember>(StringComparer.Ordinal);
			table[owner] = members;
		}

		members.TryAdd(member, new InvalidAggregateMember(declaration, causeDiagnosticId));
	}

	/// <summary>
	/// Finds the recorded unresolved member for an owner, falling back to its constructed generic template.
	/// </summary>
	public bool TryFindInvalidAggregateMember(string owner, string member, bool isUnion, out InvalidAggregateMember? invalid)
	{
		var table = isUnion ? _invalidUnionMembers : _invalidStructMembers;
		if (table.TryGetValue(owner, out var direct))
		{
			if (direct.TryGetValue(member, out invalid))
				return true;
		}

		// A constructed generic inherits the invalid declaration of the template.
		var genericStart = owner.IndexOf('<');
		if (genericStart >= 0 && table.TryGetValue(owner[..genericStart], out var template))
		{
			if (template.TryGetValue(member, out invalid))
				return true;
		}

		invalid = null;

		return false;
	}

	/// <summary>
	/// Checks whether an owner or its constructed generic template has any unresolved member.
	/// </summary>
	public bool HasInvalidAggregateMembers(string owner, bool isUnion)
	{
		var table = isUnion ? _invalidUnionMembers : _invalidStructMembers;
		if (table.TryGetValue(owner, out var direct) && direct.Count > 0)
			return true;

		var genericStart = owner.IndexOf('<');
		if (genericStart < 0)
			return false;

		if (!table.TryGetValue(owner[..genericStart], out var template))
			return false;

		return template.Count > 0;
	}

	public Dictionary<VariableDeclarationSyntax, VariableSymbol> VariableSymbols { get; } = [];
	public Dictionary<CompilationUnitSyntax, CompilationContext> FileContexts { get; } = [];
	// Store generic struct templates (e.g. "Point<T>")
	public Dictionary<string, StructDeclarationSyntax> GenericStructTemplates { get; } = [];
	// Store generic function templates (e.g., "Swap<T>")
	public Dictionary<string, FunctionDeclarationSyntax> GenericFunctionTemplates { get; } = [];

	// Store monomorphized concrete instantiations (e.g., "Swap<int>")
	public Dictionary<string, FunctionSymbol> MonomorphizedFunctions { get; } = [];
	public List<FunctionDeclarationSyntax> MonomorphizedFunctionDecls { get; } = [];

	// Canonical Type Cache (Phase 3: Ensuring structural equality)
	private readonly Dictionary<(CompilationUnitSyntax? Unit, string? Namespace, GenericParameterScope? Scope, string Name), TypeSymbol> _typeCache = [];
	private readonly TypeUniverse _typeUniverse = new();
	private readonly Dictionary<TypeIdentity, TypeSymbol> _constructedTypes = [];
	private readonly Dictionary<SyntaxNode, TypeIdentity> _genericOwners = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Enumerates the concrete aggregate applications already materialized
	/// by this compilation. Validation must not instantiate a new type
	/// merely to inspect its cleanup graph.
	/// </summary>
	internal IEnumerable<TypeSymbol> GetConstructedAggregateTypes()
	{
		return _constructedTypes.Values.Where(IsConstructedAggregate);
	}

	/// <summary>
	/// Checks whether a materialized constructed type is a closed, layout-complete aggregate.
	/// </summary>
	private static bool IsConstructedAggregate(TypeSymbol type)
	{
		if (type.Identity.IsDependent)
			return false;

		if (type.OpenApplication is not null)
			return false;

		return type is StructTypeSymbol { IsLayoutComplete: true }
			or UnionTypeSymbol { IsUnsafe: false, IsLayoutComplete: true };
	}

	// Per-compilation work budget for expanding specialization demands. The limit is a
	// resource guard (not a language nesting limit): finite nesting is a handful of
	// levels, while an expanding pointee/body chain materializes a fresh specialization
	// at every level and must stop with a diagnostic instead of exhausting the stack.
	private const int _maxGenericDemandDepth = 32;
	private int _genericDemandDepth;
	private string? _genericDemandRoot;
	private bool _genericDemandRootRejected;
	private readonly HashSet<string> _rejectedGenericDemandRoots = new(StringComparer.Ordinal);
	private readonly HashSet<string> _reportedGenericDemandFailures = new(StringComparer.Ordinal);

	public Dictionary<string, CompilationUnitSyntax> SymbolUnits { get; } = [];
	public Dictionary<string, List<FunctionSymbol>> OverloadedFunctions { get; } = [];

	/// <summary>
	/// Receiverless extension members (declared with a leading dot) keyed by the same base mangled
	/// name shape as <see cref="OverloadedFunctions"/> (<c>Namespace.Type.Member</c>).
	/// Associated and instance extension members that share a source name live in separate tables so
	/// that the two callable groups never merge into one overload set, and so that code generation
	/// declares exactly the candidates that belong to each declaration.
	/// </summary>
	public Dictionary<string, List<FunctionSymbol>> AssociatedFunctions { get; } = [];

	/// <summary>
	/// Ordinary function declarations mapped to the symbol created by declaration binding. Package
	/// metadata uses this to export canonical default arguments without re-evaluating source syntax.
	/// </summary>
	public Dictionary<FunctionDeclarationSyntax, FunctionSymbol> DeclaredFunctionSymbols { get; } = [];

	/// <summary>
	/// Synthesized `array.IsLive(index)` queries bound during validation. The emitter lowers the
	/// runtime flag load directly; the ownership analyzer uses these bindings to add an exact,
	/// invalidatable true-edge proof for the queried element.
	/// </summary>

	/// <summary>
	/// The closed set of captured direct array loans selected by safety
	/// analysis. Consumers must compare the original evaluated indices.
	/// </summary>

	/// <summary>
	/// Records whether the storage named by a source borrow expression was
	/// writable. Call argument conversion uses this to admit a readonly borrow
	/// spelling of mutable storage for a mutable reference parameter without
	/// promoting borrows of readonly storage.
	/// </summary>
	internal Dictionary<BorrowExpressionSyntax, bool> BorrowedStorageMutability { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Ownership-consuming reads from runtime-selected elements of tracked local fixed arrays,
	/// keyed by the source index expression so emission can clear the exact selected element flag
	/// after the payload load.
	/// </summary>

	/// <summary>
	/// Canonical formatting operations bound for formatting-context calls (Console.Write/WriteLine
	/// falls back and formatter.Write values with no applicable ordinary overload). Populated by
	/// validation; the emitter consumes these descriptors instead of re-running conformance checks.
	/// </summary>

	/// <summary>
	/// Bound formatter-directed interpolations for <c>formatter.Write($"...")</c> calls. The
	/// interpolation is never materialized as a string; the emitter writes literal segments and
	/// per-segment formatting operations straight to the target formatter.
	/// </summary>

	/// <summary>
	/// Exact receiver selected during canonical formatter classification.
	/// The legacy adapter consumes the selected storage instead of resolving a dotted name.
	/// </summary>

	/// <summary>
	/// Projects the selected receiver into the existing physical storage adapter.
	/// </summary>
	public (string Name, TypeSymbol Type, bool IsGlobal, bool IsReceiverField) RequireFormatterReceiver(CallExpressionSyntax call)
	{
		if (!Facts.FormatterReceivers.TryGetValue(call, out var receiver))
			throw new InvalidOperationException("Missing selected formatter receiver.");

		return (receiver.IsGlobal ? receiver.QualifiedGlobalName : receiver.Name, receiver.Type, receiver.IsGlobal, receiver.ReceiverField is not null);
	}

	/// <summary>
	/// Final canonical binary-expression bindings for this semantic binding context. Source entries are
	/// populated by validation after declaration/header registration is complete; post-binding compiler
	/// synthesized nodes are registered explicitly. Successful and failed source bindings are retained
	/// so later consumers never repeat operator resolution.
	/// </summary>

	/// <summary>
	/// Selected nonidentity numeric conversions at declaration, store and
	/// return boundaries. The boundary, not a shared operand node, owns the conversion.
	/// </summary>

	/// <summary>
	/// Returns the numeric conversion selected during binding for the given value boundary.
	/// </summary>
	public bool TryGetResolvedValueConversion(SyntaxNode boundary, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryOperandConversion? conversion)
	{
		return Facts.ValueConversions.TryGetValue(boundary, out conversion);
	}

	/// <summary>
	/// Selected builtin scalar unary operations from ordinary validation.
	/// Unsupported forms and user-defined operators have no scalar entry.
	/// </summary>

	/// <summary>
	/// Selected explicit cast result types (numeric, enum, reference and raw-pointer
	/// casts) recorded by validation, including contextual enum Option results.
	/// </summary>
	internal Dictionary<UnaryExpressionSyntax, TypeSymbol> BoundExplicitCastTypes { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Contextual fixed-array types for array initializers, including empty
	/// initializers whose element type is supplied by the declaration target.
	/// </summary>
	internal Dictionary<ArrayInitializationExpressionSyntax, TypeSymbol> BoundArrayInitializerTypes { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Selected callable/evidence state for unary operator overloads.
	/// </summary>

	/// <summary>
	/// Nominal enum conversions and masked complement selected by validation.
	/// </summary>

	/// <summary>
	/// Selected raw data address, dereference and non-owning cast types.
	/// Destructive handle extraction is not represented by these facts.
	/// </summary>

	/// <summary>
	/// Selected inline assembly result and operand types in written order.
	/// Only successful validation publishes this revision-local descriptor.
	/// </summary>

	/// <summary>
	/// Selected logical field slots reached through the enclosing receiver.
	/// Both lifted identifiers and explicit this accesses retain the same slot.
	/// </summary>

	/// <summary>
	/// Exact global and aggregate projections selected by ordinary binding.
	/// Finite replay already restores its equivalent field and array facts.
	/// These syntax indexes are current-revision inputs, never frozen HIR.
	/// </summary>

	/// <summary>
	/// Logical tagged payload projections and selected overlapping field slots. The use of a
	/// tagged projection determines its active-variant obligation; overlapping slots carry none.
	/// </summary>

	/// <summary>
	/// Exact variant selected during validation of a canonical Option or
	/// attributed Result literal. This adapter is revision-local.
	/// </summary>

	/// <summary>
	/// Selected initialization field of untagged storage.
	/// </summary>

	/// <summary>
	/// Fully selected non-owning struct literal slots from ordinary binding,
	/// in written evaluation order. Reusable aggregate queries retain their own facts.
	/// </summary>

	/// <summary>
	/// Fully selected resource literal slots, in written evaluation order.
	/// </summary>

	/// <summary>
	/// Selected scoped enum constants, retaining the declaration slot even
	/// when several variants share the same numeric representation.
	/// </summary>

	/// <summary>
	/// Unqualified enum variants lifted into an enum extension body.
	/// </summary>

	/// <summary>
	/// Selected enum type metadata members folded by the HIR builder.
	/// </summary>

	/// <summary>
	/// Validated switch subject and case selections. Null ordinal denotes
	/// the default arm; a payload binding retains its selected type.
	/// </summary>

	/// <summary>
	/// Selected tagged-union variant test without a promoted binding.
	/// </summary>

	/// <summary>
	/// Semantic ownership decisions for assignments whose destination may contain an owned
	/// resource-move value, keyed by the assignment (<c>=</c>) syntax node. Populated by the
	/// ownership pass and consumed by code generation, which must never rediscover ownership
	/// legality, cleanup plans, or overlap.
	/// </summary>

	/// <summary>
	/// Assignment expressions that rebind a borrowed 'ref'/'refvar' local to another reference
	/// (a pointer reassignment) rather than writing through the reference. The emitter stores the
	/// new pointer into the reference slot for these; all other reference-typed assignments write
	/// the referent value.
	/// </summary>

	/// <summary>
	/// Source move paths for local declarations whose initializer transfers ownership out of an
	/// owned projection (e.g. <c>var Resource x = pair.First;</c>). Keyed by declaration syntax.
	/// Projection-aware cleanup consults these so the moved-from field is not destroyed twice.
	/// </summary>

	/// <summary>
	/// Whole-storage transfers selected at consuming expression sites.
	/// Projection moves keep their existing separate legacy descriptors.
	/// </summary>

	/// <summary>
	/// Conditional array results selected at an approved direct-owner
	/// boundary. The chosen arm supplies both payload and logical state.
	/// </summary>

	/// <summary>
	/// Returns the selected conditional array transport, not a newly
	/// inferred result type. Compatibility emission uses this same fact.
	/// </summary>
	public ArrayTypeSymbol? GetResolvedConditionalArrayResult(ExpressionSyntax expression)
	{
		return Facts.ConditionalArrayResults.GetValueOrDefault(expression);
	}

	/// <summary>
	/// Returns whether the selected conditional-array transport matches the
	/// requested array type.
	/// </summary>
	internal bool IsCompatibilityConditionalArrayResult(ExpressionSyntax expression, ArrayTypeSymbol type)
	{
		if (!Facts.ConditionalArrayResults.TryGetValue(expression, out var selected))
			return false;

		return selected.Equals(type);
	}

	/// <summary>
	/// Selected stable consuming reads through destructor-free struct fields
	/// or a direct fixed resource-array element. Ownership validates the source path.
	/// </summary>

	/// <summary>
	/// Returns the ownership analyzer's selected whole-local transfer at
	/// an expression site. An absent selection is not permission to move.
	/// </summary>
	public MovePath? GetResolvedWholeOwnerMove(ExpressionSyntax expression)
	{
		return Facts.WholeOwnerMoves.GetValueOrDefault(expression);
	}

	/// <summary>
	/// Verified MIR selections identify the exact allocation declaration
	/// transferred by each admitted direct heap return. LLVM must reverify
	/// the published body before using its selection. Missing plans do not
	/// authorize changing the legacy escape behavior of unrepresented forms.
	/// </summary>
	internal Dictionary<FunctionDeclarationSyntax, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>> DirectHeapReturnPlans { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Returns the heap-return plan published for a function, or null when none was verified.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? GetDirectHeapReturnPlan(FunctionDeclarationSyntax function)
	{
		return DirectHeapReturnPlans.GetValueOrDefault(function);
	}

	/// <summary>
	/// Returns a validated consuming projection, not an ordinary read.
	/// Cleanup uses this selection to suppress destruction of the moved source.
	/// </summary>
	public MovePath? GetResolvedOwnedProjectionMove(ExpressionSyntax expression)
	{
		return Facts.OwnedProjectionMoves.GetValueOrDefault(expression);
	}

	/// <summary>
	/// Canonical fallback (<c>??</c>) expression bindings, keyed by syntax node. Populated by
	/// validation once declaration registration is complete. Tooling and code generation read these
	/// descriptors so the runtime lowering, the result type and the diagnostics all agree on one
	/// resolution instead of each re-deriving the Option shape from source syntax.
	/// </summary>

	/// <summary>
	/// Records the verdict for each context-typed <c>Option.None</c> member access, keyed by the
	/// expression node. A present entry with a <see langword="null"/> value is a diagnosed failure,
	/// not an absent binding: <c>GetType</c> re-enters member-access validation from whichever path
	/// asks for the type first, so caching both outcomes is what keeps the diagnostic from being
	/// reported twice and keeps a second, less-informed query from overturning the first verdict.
	/// </summary>

	/// <summary>
	/// Optional chaining expressions (<c>receiver?.member</c>) that have been resolved. Validation,
	/// tooling and codegen read the descriptor from here instead of re-deriving Option semantics
	/// from the syntax tree.
	/// </summary>

	/// <summary>
	/// Compile-time layout constants folded for <c>sizeof</c>/<c>alignof</c>/<c>offsetof</c>,
	/// keyed by the operator expression node, consumed by LLVM emission and global/array
	/// constant evaluation.
	/// </summary>

	/// <summary>
	/// Validated nameof results. The operand is not a runtime evaluation.
	/// </summary>

	/// <summary>
	/// The selected descriptor, subject and constant payload of each checked typeof.
	/// </summary>

	/// <summary>
	/// Supplies the immutable bound descriptor payload to physical lowering.
	/// Missing binding cannot be repaired by resolving source names in the emitter.
	/// </summary>
	public (TypeSymbol Descriptor, string Name, uint Id) RequireTypeofConstant(TypeofExpressionSyntax expression)
	{
		if (!Facts.TypeofConstants.TryGetValue(expression, out var constant))
			throw new InvalidOperationException("Missing bound typeof constant.");

		return (constant.Descriptor, constant.Name, constant.Id);
	}

	/// <summary>
	/// Pre-bind target spelling. After target publication this is a read-only projection.
	/// </summary>
	public string NativeTargetDisplay
	{
		get => _target?.Triple ?? _configuredTargetDisplay;
		set
		{
			RequireUnsealedTarget();
			_configuredTargetDisplay = value;
		}
	}

	/// <summary>
	/// Pre-bind native data-layout input, retained for existing binder clients.
	/// </summary>
	public string? NativeDataLayout
	{
		get => _target is null ? _configuredDataLayout : _target.DataLayout;
		set
		{
			RequireUnsealedTarget();
			_configuredDataLayout = value;
		}
	}

	private TypeLayoutService? _layoutService;

	/// <summary>
	/// The layout authority for this snapshot's immutable target, including imported plans.
	/// </summary>
	public TypeLayoutService LayoutService
	{
		get => _layoutService ??= new TypeLayoutService(Target, _queries);
	}

	private AbiPlanService? _abiPlans;

	/// <summary>
	/// Managed callable transport producer bound to this snapshot's target and layout service.
	/// </summary>
	public AbiPlanService AbiPlans
	{
		get => _abiPlans ??= new AbiPlanService(
			LayoutService,
			type => OwnershipTypeFacts.NeedsDestruction(type, this));
	}

	/// <summary>
	/// Consumes the layout fact published by semantic validation in this context.
	/// Emission must not resolve source names again or turn a missing fact into zero.
	/// </summary>
	public long RequireLayoutConstant(ExpressionSyntax expression)
	{
		if (Facts.LayoutConstants.TryGetValue(expression, out var value))
			return value;

		throw new InvalidOperationException("No concrete layout constant is available for emission.");
	}

	/// <summary>
	/// Encodes the existing int-valued enum metadata surface through the
	/// shared semantic query, never by recalculating variant facts in LLVM.
	/// </summary>
	public int RequireEnumMetadata(EnumTypeSymbol enumeration, string member)
	{
		var result = Constants.ConstantExpressionEvaluator.EvaluateEnumMetadata(enumeration, member, this, Constants.IntegerConstantPolicy.GlobalInitializer);
		if (result is Constants.IntegerConstant integer)
			return (int)integer.Value;

		throw new InvalidOperationException("No concrete enum metadata constant is available for emission.");
	}

	/// <summary>
	/// Lambda expressions bound against an expected delegate type (Â§4/Â§5).
	/// Keyed by the lambda AST node so the safety pass and code generator can find them.
	/// </summary>

	/// <summary>
	/// Call expressions that resolve to a delegate value invocation (h(42), obj.Handler(42)).
	/// Parallel to <see cref="Facts.Calls"/> which only holds function-symbol calls.
	/// </summary>

	/// <summary>
	/// The dotted value path that actually holds the delegate value behind each entry of
	/// <see cref="Facts.DelegateCalls"/>, for example <c>state.Dispatch.Callback</c>.
	/// </summary>
	/// <remarks>
	/// This is the semantic counterpart of the synthesized <c>Delegate.Invoke</c> member: the emitter
	/// walks this path to find the storage slot instead of re-deriving it from the written callee,
	/// which keeps <c>handler.Invoke(42)</c> and <c>handler(42)</c> on one code path while still
	/// preferring a real delegate-valued member that happens to be spelled <c>Invoke</c>.
	/// </remarks>

	/// <summary>
	/// Function/method-group conversions against a target delegate (Â§22):
	/// expression â†’ resolved FunctionSymbol that was selected for the conversion.
	/// </summary>

	/// <summary>
	/// Target-typed native function-address expressions (<c>&amp;Function</c>). The selected
	/// function and the expected nominal native delegate are retained so code generation
	/// never repeats overload/name lookup and can emit the exact native function pointer.
	/// </summary>
	// Native libraries requested via [LibraryImport] on extern blocks, keyed by the bare
	// library identifier; consumed by the linker strategy to emit -l/--library flags.
	public Dictionary<string, NativeLibraryInfo> NativeLibraries { get; } = [];

	/// <summary>
	/// Source files that declare each logical native-library requirement. Used only for verbose
	/// build diagnostics; the linker still consumes <see cref="NativeLibraries"/>.
	/// </summary>
	public Dictionary<string, HashSet<string>> NativeLibraryUsages { get; } = new(StringComparer.Ordinal);

	/// <summary>
	/// Records that the current source file references a native library.
	/// </summary>
	public void RecordNativeLibraryUsage(string libraryName)
	{
		if (CurrentUnit is null)
			return;

		if (!FileContexts.TryGetValue(CurrentUnit, out var fileContext))
			return;

		if (!NativeLibraryUsages.TryGetValue(libraryName, out var files))
		{
			files = new HashSet<string>(StringComparer.Ordinal);
			NativeLibraryUsages[libraryName] = files;
		}

		files.Add(fileContext.FilePath);
	}

	/// <summary>
	/// Destructors bound to the exact owner declaration or concrete specialization.
	/// The callable's linkage name is not a key for ownership facts.
	/// </summary>
	public Dictionary<TypeIdentity, FunctionSymbol> Destructors { get; } = [];

	/// <summary>
	/// Registers a bound destructor and publishes the corresponding struct fact for
	/// consumers that inspect a type without access to the binding context.
	/// </summary>
	internal void RegisterDestructor(TypeSymbol owner, FunctionSymbol symbol)
	{
		Destructors[owner.Identity] = symbol;

		if (owner is StructTypeSymbol structType)
		{
			structType.HasDestructor = true;
		}
	}

	// Data-segment globals in declaration order
	public List<(GlobalVariableDeclarationSyntax Node, VariableSymbol Symbol)> GlobalVariables { get; } = [];
	// Globals keyed by fully-qualified name ("Ns.Sub.Name"); the declaration-time collision check.
	public Dictionary<string, VariableSymbol> GlobalsByQualifiedName { get; } = new(StringComparer.Ordinal);
	// Globals keyed by short name, for unqualified-reference resolution and ambiguity reporting.
	public Dictionary<string, List<VariableSymbol>> GlobalsByShortName { get; } = new(StringComparer.Ordinal);
	// Constructors registered via 'T(...)' extension members, keyed by the struct type name
	public Dictionary<string, List<FunctionSymbol>> Constructors { get; } = [];
	// Generic extension templates belong to the resolved nominal definition.
	public Dictionary<TypeIdentity, List<ExtensionDeclarationSyntax>> GenericExtensionTemplates { get; } = [];
	// Generic extensions can live in a different source unit than the generic owner (for example
	// user code extending System.Result<T, E>). Keep the declaration unit per template so a later
	// monomorphized body resolves names, spans, and associated calls in the extension's own file.
	public Dictionary<ExtensionDeclarationSyntax, CompilationUnitSyntax> GenericExtensionTemplateUnits { get; } = [];

	private readonly Dictionary<ExtensionDeclarationSyntax, (TypeSymbol Definition, SyntaxNode Declaration, IReadOnlyList<string> Parameters)> _genericExtensionOwners = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Links an extension header to its resolved owner declaration. The existing extension model
	/// exposes the owner's named generic parameters; it does not introduce unrelated parameters
	/// with the same spelling.
	/// </summary>
	internal void RegisterGenericExtensionOwner(ExtensionDeclarationSyntax extension, TypeSymbol owner)
	{
		if (GenericStructTemplates.TryGetValue(owner.Name, out var structure))
		{
			_genericExtensionOwners.Add(extension, (owner, structure, structure.GenericParameters));
		}
		else if (GenericUnionTemplates.TryGetValue(owner.Name, out var union))
		{
			_genericExtensionOwners.Add(extension, (owner, union, union.GenericParameters));
		}
	}

	/// <summary>
	/// Extension members that declare their own type parameters (<c>extension Box { Box .From&lt;T&gt;() }</c>),
	/// keyed by semantic owner and the base mangled name used by <see cref="OverloadedFunctions"/>
	/// (<c>Namespace.Type.Member</c>). The owner type is retained so a call site can resolve the owner
	/// semantically, substitute the type arguments, and only then register a concrete candidate in the
	/// associated or instance overload table. A template never becomes a callable symbol on its own.
	/// </summary>
	public Dictionary<(TypeIdentity Owner, string LookupName), List<GenericExtensionMethodTemplate>> GenericExtensionMethodTemplates { get; } = [];

	// Store monomorphized extension method/constructor declarations
	public List<SyntaxNode> MonomorphizedExtensionDecls { get; } = [];

	// Maps monomorphized extension function/constructor name to the concrete extended type name (e.g., Pair<int, double>)
	public Dictionary<string, string> MonomorphizedExtensionExtendedTypes { get; } = [];

	// Maps monomorphized extension node to its unique overloaded mangled name
	public Dictionary<SyntaxNode, string> MonomorphizedExtensionNames { get; } = [];
	public Dictionary<string, UnionTypeSymbol> UnionTypes { get; } = [];
	public Dictionary<string, UnionDeclarationSyntax> GenericUnionTemplates { get; } = [];
	public Dictionary<string, EnumTypeSymbol> EnumTypes { get; } = [];

	// Nominal delegate declarations (mangled name -> symbol) and generic templates.
	// Registered during DeclarationPass Pass 0a; resolved like any nominal type name.
	public Dictionary<string, DelegateTypeSymbol> DelegateTypes { get; } = [];
	public Dictionary<string, DelegateDeclarationSyntax> GenericDelegateTemplates { get; } = [];

	// Zero-cost type aliases ('alias Name = Type;'), keyed by the mangled alias name
	// (namespace-aware, mirroring type registration). Resolved at bind time and erased
	// before code generation.
	public Dictionary<string, TypeAliasDeclarationSyntax> TypeAliases { get; } = [];

	/// <summary>
	/// Aliases that participate in a detected resolution cycle (dedup guard for CVL1201
	/// and suppression of cascading CVL1200 'cannot resolve' reports for cycle members).
	/// </summary>
	public HashSet<string> ReportedAliasCycles { get; } = [];

	// Active alias expansions during a single ResolveType call (cycle detection).
	private readonly HashSet<string> _aliasExpansionStack = [];

	// Nominal interface declarations (mangled name -> declaration) and types.
	public Dictionary<string, InterfaceDeclarationSyntax> InterfaceTemplates { get; } = [];
	public Dictionary<string, InterfaceTypeSymbol> InterfaceTypes { get; } = [];

	// Published nominal conformance evidence belongs to the exact concrete and interface identities.
	private readonly Dictionary<TypeIdentity, ImmutableHashSet<TypeIdentity>> _conformance = [];
	private readonly object _conformanceScope = new();

	/// <summary>
	/// Read-only snapshot of published nominal evidence for inspection and verification.
	/// Neither the dictionary nor its sets expose mutable registry state.
	/// </summary>
	internal IReadOnlyDictionary<TypeIdentity, IReadOnlySet<TypeIdentity>> Conformance
	{
		get => _conformance.ToDictionary(
			entry => entry.Key,
			entry => (IReadOnlySet<TypeIdentity>)new HashSet<TypeIdentity>(entry.Value));
	}

	/// <summary>
	/// Tests published nominal conformance without repeating source-name resolution.
	/// </summary>
	public bool HasInterfaceConformance(TypeSymbol owner, InterfaceTypeSymbol iface)
	{
		var key = new ConformanceLookupKey(_conformanceScope, owner.Identity, iface.Identity);
		var input = ConformanceInput(key.Scope, key.Owner);

		if (!_conformance.ContainsKey(owner.Identity))
		{
			SemanticQueries.SetBindingInput(input, ImmutableHashSet<TypeIdentity>.Empty);
		}

		return SemanticQueries.Get(_nominalConformance, key);
	}

	/// <summary>
	/// Identifies a nominal conformance query by registry scope and concrete interface identities.
	/// </summary>
	private sealed record ConformanceLookupKey(object Scope, TypeIdentity Owner, TypeIdentity Interface);

	/// <summary>
	/// Builds the binding input that carries the published conformance set for an owner.
	/// </summary>
	private static QueryInput<ImmutableHashSet<TypeIdentity>> ConformanceInput(object scope, TypeIdentity owner)
	{
		return new QueryInput<ImmutableHashSet<TypeIdentity>>("conformance.nominal.owner", (scope, owner));
	}

	/// <summary>
	/// Only validated, published nominal evidence is visible to consumers.
	/// An absent relation is an ordinary negative dependency; publication of an
	/// owner or ancestor relation invalidates that owner's previous answers.
	/// Keys contain local identities, so no result is reusable across universes.
	/// </summary>
	private static readonly QueryDefinition<ConformanceLookupKey, bool> _nominalConformance = new("conformance.nominal", EvaluateNominalConformance);

	/// <summary>
	/// Tests the queried interface against the owner's published conformance set.
	/// </summary>
	private static bool EvaluateNominalConformance(QueryContext query, ConformanceLookupKey key)
	{
		return query.Read(ConformanceInput(key.Scope, key.Owner)).Contains(key.Interface);
	}

	/// <summary>
	/// A conformance staged until its members and requires-clause are validated.
	/// </summary>
	private sealed record PendingInterfaceConformance(
		TypeSymbol Owner,
		InterfaceTypeSymbol Interface,
		ExtensionDeclarationSyntax Extension,
		CompilationUnitSyntax? Unit,
		GenericSubstitution? OwnerSubstitution);

	private readonly List<PendingInterfaceConformance> _pendingInterfaceConformances = [];
	private readonly HashSet<(TypeIdentity Owner, TypeIdentity Interface)> _pendingInterfaceConformanceKeys = [];
	private readonly HashSet<(TypeIdentity Owner, TypeIdentity Interface)> _publishedInterfaceConformanceKeys = [];
	public Dictionary<TypeIdentity, IReadOnlyList<InterfaceMethodDeclarationSyntax>> InterfaceEffectiveMembers { get; } = [];
	private readonly HashSet<TypeIdentity> _interfaceMemberCycles = [];
	private readonly HashSet<TypeIdentity> _interfaceAncestorCycles = [];

	// Interface-parameterized function templates (implicit generics, e.g. void Draw(IWidget w)),
	// keyed by the mangled base name. Monomorphized per call site with a concrete conforming type.
	public Dictionary<string, FunctionDeclarationSyntax> InterfaceFunctionTemplates { get; } = [];

	// Structural protocol declarations (mangled name -> declaration) and types.
	public Dictionary<string, ProtocolDeclarationSyntax> ProtocolTemplates { get; } = [];
	public Dictionary<string, ProtocolTypeSymbol> ProtocolTypes { get; } = [];

	// Protocol-parameterized function templates (implicit generics, e.g. void Draw(IPrintable p)),
	// keyed by the mangled base name. Monomorphized per call site with a structurally conforming type.
	public Dictionary<string, FunctionDeclarationSyntax> ProtocolFunctionTemplates { get; } = [];

	// Default implementations for contracts: extension blocks written directly on a
	// protocol definition (mangled protocol name -> (member name, method declaration)).
	// Conforming concrete types inherit these automatically unless they override them.
	public Dictionary<string, List<(string MemberName, FunctionDeclarationSyntax Decl)>> ProtocolDefaults { get; } = [];

	// Module-level dedup of default-implementation materialization
	// ("{ConcreteTypeName}|{ProtocolName}" once a conformer's inherited methods exist).
	public HashSet<string> MaterializedProtocolDefaults { get; } = [];

	// Transitive closure of a protocol's members after `:` base-clause aggregation
	// (mangled protocol name -> (owning protocol mangled name, member declaration)).
	// Built by DeclarationPass Pass 0b; used for conformance checks, dispatch
	// templates, generic protocol instantiation, and default-implementation lookup.
	public Dictionary<string, List<(string OwnerProtocol, ProtocolMethodDeclarationSyntax Member)>> ProtocolEffectiveMembers { get; } = [];

	// Child protocol -> its declared base edges with the written type arguments, needed to
	// rebind inherited members when a generic base reorders its parent's parameters.
	public Dictionary<string, List<(string BaseProtocol, IReadOnlyList<string> Arguments)>> ProtocolBaseEdges { get; } = [];

	/// <summary>
	/// Stack of active generic type parameters currently in scope during binding/resolution.
	/// Each entry is the name set contributed by one owner (struct, class, extension, function or
	/// delegate). Use <see cref="PushGenericScope"/> / <see cref="PopGenericScope"/> rather than
	/// pushing directly so the owner identity stays available to editor services.
	/// </summary>
	public Stack<HashSet<string>> ActiveGenericParametersStack
	{
		get => _activeGenericParametersStack.Value ??= [];
	}

	private readonly AsyncLocal<Stack<HashSet<string>>?> _activeGenericParametersStack = new();

	/// <summary>
	/// One owner of generic parameter names, i.e. one declaration whose body is being bound while
	/// its own type parameters are visible. Kept separately from the plain name set so completion
	/// and go-to-definition can tell a type parameter apart from a real type of the same name, and
	/// so the same mechanism serves every declaration kind instead of one special-cased form.
	/// </summary>
	public sealed record GenericParameterScope(string OwnerKind, string OwnerName, IReadOnlyList<string> ParameterNames, TypeIdentity OwnerIdentity)
	{
		internal TypeSymbol? ExtendedDefinition { get; init; }
		internal IReadOnlyDictionary<string, TypeIdentity> OwnerParameterBindings { get; init; } = new Dictionary<string, TypeIdentity>(StringComparer.Ordinal);

		/// <summary>
		/// Checks whether this scope declares the supplied type-parameter name.
		/// </summary>
		public bool Contains(string name)
		{
			return ParameterNames.Any(parameter => string.Equals(parameter, name, StringComparison.Ordinal));
		}

		/// <summary>
		/// Resolves an imported owner parameter or the scope's own parameter by declaration ordinal.
		/// </summary>
		internal TypeIdentity GetParameterIdentity(string name)
		{
			if (OwnerParameterBindings.TryGetValue(name, out var identity))
				return identity;

			var ordinal = ParameterNames.ToList().IndexOf(name);

			return TypeIdentity.Parameter(OwnerIdentity, ordinal);
		}
	}

	/// <summary>
	/// Owner scopes, innermost last.
	/// </summary>
	public Stack<GenericParameterScope> GenericParameterScopes
	{
		get => _genericParameterScopes.Value ??= [];
	}

	private readonly AsyncLocal<Stack<GenericParameterScope>?> _genericParameterScopes = new();

	/// <summary>
	/// Makes <paramref name="parameterNames"/> resolve as type parameters for the duration of the
	/// pushed scope. This is the single generalized entry point for binding an uninstantiated
	/// generic declaration: it does not instantiate the generic and emits no code, it only makes
	/// the parameter names resolvable while the template body is bound.
	/// </summary>
	public GenericParameterScope PushGenericScope(string ownerKind, string ownerName, IEnumerable<string> parameterNames, SyntaxNode? owner = null)
	{
		var names = parameterNames as IReadOnlyList<string> ?? parameterNames.ToList();
		var scope = new GenericParameterScope(ownerKind, ownerName, names, owner is null ? _typeUniverse.AllocateDeclaration() : GetGenericOwner(owner));

		if (owner is ExtensionDeclarationSyntax extension)
		{
			if (_genericExtensionOwners.TryGetValue(extension, out var extended))
			{
				var bindings = new Dictionary<string, TypeIdentity>(StringComparer.Ordinal);
				var ownerIdentity = GetGenericOwner(extended.Declaration);

				for (var ordinal = 0; ordinal < extended.Parameters.Count; ordinal++)
				{
					var parameter = extended.Parameters[ordinal];
					if (names.Contains(parameter, StringComparer.Ordinal))
					{
						bindings.Add(parameter, TypeIdentity.Parameter(ownerIdentity, ordinal));
					}
				}

				scope = scope with { ExtendedDefinition = extended.Definition, OwnerParameterBindings = bindings };
			}
		}

		GenericParameterScopes.Push(scope);
		ActiveGenericParametersStack.Push([.. names]);

		return scope;
	}

	/// <summary>
	/// Assigns one immutable parameter owner token to a declaration within this binding context.
	/// </summary>
	private TypeIdentity GetGenericOwner(SyntaxNode declaration)
	{
		if (!_genericOwners.TryGetValue(declaration, out var identity))
		{
			identity = _typeUniverse.AllocateDeclaration(stableToken: CreateStableDeclarationToken(declaration));
			_genericOwners.Add(declaration, identity);
		}

		return identity;
	}

	/// <summary>
	/// Ends the innermost generic scope pushed by <see cref="PushGenericScope"/>.
	/// </summary>
	public void PopGenericScope()
	{
		if (GenericParameterScopes.Count > 0)
		{
			GenericParameterScopes.Pop();
		}

		if (ActiveGenericParametersStack.Count > 0)
		{
			ActiveGenericParametersStack.Pop();
		}
	}

	/// <summary>
	/// The innermost scope declaring <paramref name="name"/> as a type parameter, or null when the
	/// name is not a type parameter in any active scope.
	/// </summary>
	public GenericParameterScope? FindGenericParameterScope(string name)
	{
		foreach (var scope in GenericParameterScopes)
		{
			if (scope.Contains(name))
				return scope;
		}

		return null;
	}

	/// <summary>
	/// Checks whether <paramref name="name"/> is a generic type parameter in an active scope.
	/// </summary>
	public bool IsActiveGenericParameter(string name)
	{
		return FindGenericParameterScope(name) is not null;
	}

	private readonly AsyncLocal<ResolutionEnvironment?> _resolutionEnvironment = new();

	private DeclarationIndex? _declarationIndex;

	/// <summary>
	/// Returns the per-context declaration-name index, building a local immutable
	/// index on first use. Concurrent readers may build the same value and one
	/// candidate is published atomically; no process-wide or context lock makes
	/// semantic isolation correct.
	/// </summary>
	internal DeclarationIndex GetDeclarationIndex()
	{
		var current = Volatile.Read(ref _declarationIndex);
		if (current is not null)
			return current;

		var built = DeclarationIndex.Build(this);

		return Interlocked.CompareExchange(ref _declarationIndex, built, null) ?? built;
	}

	/// <summary>
	/// Current immutable resolution environment. Legacy ambient setters update this value
	/// through the scoped entry points below; query evaluators consume explicit key fields.
	/// </summary>
	public ResolutionEnvironment CurrentResolution
	{
		get => _resolutionEnvironment.Value ??= CreateResolutionEnvironment(null, null, null, null);
	}

	/// <summary>
	/// Legacy projection of the declaring unit in the current resolution environment.
	/// </summary>
	public CompilationUnitSyntax? CurrentUnit
	{
		get => CurrentResolution.DeclaringUnit;
		set
		{
			var current = CurrentResolution;
			_resolutionEnvironment.Value = CreateResolutionEnvironment(value, current.Namespace, current.LexicalOwner, null);
		}
	}

	/// <summary>
	/// Legacy projection of the namespace in the current resolution environment.
	/// </summary>
	public string? CurrentNamespace
	{
		get => CurrentResolution.Namespace;
		set
		{
			_resolutionEnvironment.Value = CurrentResolution with { Namespace = value };
		}
	}

	/// <summary>
	/// Captures a complete immutable resolution environment for <paramref name="unit"/>.
	/// Visibility and extension sets are copied from the current binding universe so a
	/// memoized evaluator receives an exact value instead of consulting mutable ambient state.
	/// </summary>
	public ResolutionEnvironment CreateResolutionEnvironment(CompilationUnitSyntax? unit, string? namespaceName = null,
		SyntaxNode? lexicalOwner = null, GenericSubstitution? substitution = null)
	{
		var target = _target ?? TargetContext.Create(_configuredTargetDisplay, _configuredPointerBytes, _configuredDataLayout, _allowNativeAggregates);
		var policy = new CompilationSessionPolicy(StrictOption, LegacyVisibility,
			[.. BaseSourcePaths.OrderBy(path => path, StringComparer.Ordinal)], []);
		var effectiveNamespace = namespaceName ?? unit?.NamespaceDeclaration?.Name;
		var imports = unit is null
			? ImmutableArray<string>.Empty
			: GetActiveUsings(unit)
				.Distinct(StringComparer.Ordinal)
				.ToImmutableArray();
		var visibility = DeclaredNamespaces
			.OrderBy(name => name, StringComparer.Ordinal)
			.ToImmutableArray();
		var extensions = AssociatedFunctions.Keys
			.Concat(OverloadedFunctions.Keys)
			.Distinct(StringComparer.Ordinal)
			.OrderBy(name => name, StringComparer.Ordinal)
			.ToImmutableArray();
		var substitutionIdentity = substitution?.GetEnvironmentIdentity() ?? Resolution.GenericSubstitutionIdentity.Empty;

		return new ResolutionEnvironment(unit, effectiveNamespace, lexicalOwner, imports, visibility, extensions,
			substitutionIdentity, target, policy);
	}

	/// <summary>
	/// Installs an explicit resolution environment for the duration of a scoped operation.
	/// Disposal restores the exact previous environment, including on exceptions.
	/// </summary>
	public ResolutionEnvironmentScope EnterResolutionEnvironment(ResolutionEnvironment environment)
	{
		ArgumentNullException.ThrowIfNull(environment);

		return new ResolutionEnvironmentScope(this, CurrentResolution, environment);
	}

	/// <summary>
	/// Installs the declaring unit's immutable resolution environment for the duration of a
	/// scoped operation and restores the previous environment when disposed.
	/// </summary>
	public ResolutionEnvironmentScope EnterResolutionEnvironment(CompilationUnitSyntax? unit, string? namespaceName = null,
		SyntaxNode? lexicalOwner = null, GenericSubstitution? substitution = null)
	{
		return EnterResolutionEnvironment(CreateResolutionEnvironment(unit, namespaceName, lexicalOwner, substitution));
	}

	/// <summary>
	/// Restores the exact environment captured by <see cref="EnterResolutionEnvironment(ResolutionEnvironment)"/>.
	/// </summary>
	internal void RestoreResolutionEnvironment(ResolutionEnvironment environment)
	{
		_resolutionEnvironment.Value = environment;
	}

	/// <summary>
	/// Disposable lexical scope for one explicit resolution environment.
	/// </summary>
	public sealed class ResolutionEnvironmentScope : IDisposable
	{
		private readonly BindingContext _context;
		private readonly ResolutionEnvironment _previous;
		private bool _disposed;

		/// <summary>
		/// Installs the current environment on the owning context until disposal.
		/// </summary>
		internal ResolutionEnvironmentScope(BindingContext context, ResolutionEnvironment previous, ResolutionEnvironment current)
		{
			_context = context;
			_previous = previous;
			_context._resolutionEnvironment.Value = current;
		}

		/// <summary>
		/// Restores the previous resolution environment once.
		/// </summary>
		public void Dispose()
		{
			if (_disposed)
				return;

			_disposed = true;
			_context.RestoreResolutionEnvironment(_previous);
		}
	}

	/// <summary>
	/// Synthetic package API units participate in name/type binding but their implementations
	/// live in linked Sector 3 bitcode, so the emitter must not generate their bodies again.
	/// </summary>
	public HashSet<CompilationUnitSyntax> ExternalPackageUnits { get; } = [];
	public HashSet<CompilationUnitSyntax> PackageTemplateUnits { get; } = [];

	private ImmutableHashSet<CompilationContext> _deferredImplementationSources = ImmutableHashSet.Create<CompilationContext>(ReferenceEqualityComparer.Instance);
	private bool _definitionScopeSealed;

	/// <summary>
	/// The producer can bind declarations and source templates from a
	/// broader universe than it emits. Freeze that distinction before
	/// any pass can derive definition-specific effects from source.
	/// </summary>
	internal void ConfigureDeferredImplementations(IEnumerable<CompilationUnitSyntax> units)
	{
		if (_definitionScopeSealed)
		{
			throw new InvalidOperationException(
				"Executable definition scope is already sealed.");
		}

		_deferredImplementationSources = units
			.Select(unit => FileContexts.TryGetValue(unit, out var file)
				? file
				: throw new InvalidOperationException("Deferred implementation has no registered source context."))
			.ToImmutableHashSet<CompilationContext>(ReferenceEqualityComparer.Instance);
	}

	/// <summary>
	/// Freezes the deferred implementation set so later changes cannot alter definition effects.
	/// </summary>
	internal void SealDefinitionScope()
	{
		_definitionScopeSealed = true;
	}

	/// <summary>
	/// Source context identity survives executable container rewriting.
	/// Deferred definitions remain visible to binding but never become
	/// local effect authority merely because their source was available.
	/// </summary>
	internal bool IsDeferredImplementation(CompilationUnitSyntax unit)
	{
		if (_deferredImplementationSources.Contains(unit.Context))
			return true;

		if (!FileContexts.TryGetValue(unit, out var file))
			return false;

		return _deferredImplementationSources.Contains(file);
	}

	/// <summary>
	/// Local effect evidence requires the implementation to be compiled
	/// here. An imported API, even if it retains source-shaped metadata
	/// or a verified archive fingerprint, is not an executable local body.
	/// Match source contexts as well as AST identities across rewriting.
	/// </summary>
	internal bool HasLocalEffectImplementation(CompilationUnitSyntax? unit)
	{
		if (unit is null)
			return false;

		if (IsDeferredImplementation(unit))
			return false;

		if (ExternalPackageUnits.Contains(unit))
			return false;

		return !ExternalPackageUnits.Any(external => ReferenceEquals(external.Context, unit.Context));
	}

	/// <summary>
	/// Producer-emitted type-level defaultability certificates for imported types, keyed by
	/// the type's mangled name. Absent entries mean "no proof" and force the consumer to fail closed
	/// (<c>Unverified</c>) rather than assuming an imported aggregate is defaultable.
	/// </summary>
	public Dictionary<string, ImportedDefaultCertificate> ImportedDefaultCertificates { get; } = new(StringComparer.Ordinal);

	/// <summary>
	/// Bare or explicit <c>default</c> expressions that a struct-field initializer bound to a
	/// verified field-slot type with an Embedded formation context. Keyed by
	/// the exact default expression node so nested expressions inside the same initializer
	/// (call arguments, cast operands, conditional arms) never inherit the privilege.
	/// </summary>
	public Dictionary<DefaultExpressionSyntax, TypeSymbol> ContextualDefaultTypes { get; } = [];

	/// <summary>
	/// Successful defaultability verdicts for concrete source expressions.
	/// The formation context belongs to this exact occurrence.
	/// </summary>

	/// <summary>
	/// The package that owns each packaged unit. A package contributes two kinds of unit - the API
	/// stub that declares its public types and the template source that carries their bodies - and
	/// both belong to the same package, which is what lets a rule such as operator ownership
	/// (spec Â§16) be enforced per package instead of per compilation unit. Units that are ordinary
	/// project source are absent, because a project is its own ownership scope.
	/// </summary>
	public Dictionary<CompilationContext, string> UnitPackageIds { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// The verified producer binding retained for each imported unit, separate from its source name.
	/// </summary>
	public sealed record PackageProducer(string PackageId, string Version, string? ArtifactFingerprint);

	private PackageModuleKey? _projectPackageModule;
	private readonly Dictionary<PackageDeclarationKey, TypeIdentity> _packageDeclarationIdentities = [];

	/// <summary>
	/// Identifies this package being built, before declarations are registered. Unlike imported
	/// producers it has no completed archive fingerprint, and its units keep project ownership.
	/// </summary>
	public void SetProjectPackageModule(string packageId, string version)
	{
		var module = new PackageModuleKey(packageId, version);
		if (_projectPackageModule is not null && _projectPackageModule != module)
		{
			var message = "The project package module cannot change during binding.";

			throw new InvalidOperationException(message);
		}

		_projectPackageModule = module;
	}

	/// <summary>
	/// Allocates the declaration identity once and shares it with its generic parameter owner.
	/// Duplicate source declarations are rejected by the registrar before this publication.
	/// A package key is derived from resolved producer facts, not the reconstructed unit path.
	/// </summary>
	internal TypeIdentity RegisterNominalIdentity(SyntaxNode declaration, NominalDeclarationKind kind, string qualifiedName)
	{
		PackageModuleKey? module = null;

		if (TryGetPackageProducer(CurrentUnit, out var producer))
		{
			module = new PackageModuleKey(producer.PackageId, producer.Version);
		}
		else if (CurrentUnit?.Context.Origin == SourceOrigin.Project)
		{
			module = _projectPackageModule;
		}
		else if (CurrentUnit?.Context.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk)
		{
			module = new PackageModuleKey(CurrentUnit.Context.Origin == SourceOrigin.BaseSdk ? "Cvolo.BaseSdk" : "Cvolo.SystemSdk", "0.0.0");
		}

		var key = module is null ? null : new PackageDeclarationKey(module, kind, qualifiedName);
		var stableToken = key is null
			? CreateStableProducerPrefix(CurrentUnit, qualifiedName) + ":declaration:" + kind + ":" + qualifiedName
			: null;
		var identity = _typeUniverse.AllocateDeclaration(key, stableToken);

		if (key is not null)
		{
			var isNewDeclaration = _packageDeclarationIdentities.TryAdd(key, identity);
			if (!isNewDeclaration)
			{
				var message = $"Duplicate registered producer declaration '{qualifiedName}' in '{key.Module.PackageId}'.";

				throw new InvalidOperationException(message);
			}
		}

		_genericOwners.Add(declaration, identity);

		return identity;
	}

	private readonly Dictionary<CompilationContext, PackageProducer> _packageProducers = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<CompilationContext> _unitsRequiringProducerLayouts = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, PackageProducer> _selectedProducers = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Registers a unit against the selected package graph rather than deriving identity from its file path.
	/// An inconsistent producer cannot replace previously bound declarations.
	/// </summary>
	public void RegisterPackageUnit(CompilationContext unit, string packageId, string version, string? artifactFingerprint, bool requiresProducerLayout = false)
	{
		var producer = new PackageProducer(packageId, version, artifactFingerprint);

		if (_selectedProducers.TryGetValue(packageId, out var selected))
		{
			if (HasConflictingProducer(selected, version, artifactFingerprint))
			{
				var message = $"Conflicting resolved producer for '{packageId}'.";

				throw new InvalidOperationException(message);
			}

			producer = selected;
		}
		else
		{
			_selectedProducers.Add(packageId, producer);
		}

		if (_packageProducers.TryGetValue(unit, out var existing))
		{
			if (existing != producer)
			{
				var message = $"Compilation unit '{unit.FilePath}' already has a different producer.";

				throw new InvalidOperationException(message);
			}
		}

		_packageProducers[unit] = producer;
		UnitPackageIds[unit] = producer.PackageId;

		if (requiresProducerLayout)
		{
			_unitsRequiringProducerLayouts.Add(unit);
		}
	}

	/// <summary>
	/// Checks whether a selected producer disagrees with a requested package version or fingerprint.
	/// </summary>
	private static bool HasConflictingProducer(PackageProducer selected, string version, string? artifactFingerprint)
	{
		if (!string.Equals(selected.Version, version, StringComparison.Ordinal))
			return true;

		return !string.Equals(selected.ArtifactFingerprint, artifactFingerprint, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Only an API unit backed by a precompiled layout set is required to consume producer
	/// plans. API-only archives and source rebuilds do not supply executable representations.
	/// </summary>
	internal bool RequiresProducerLayout(CompilationUnitSyntax unit)
	{
		return _unitsRequiringProducerLayouts.Contains(unit.Context);
	}

	/// <summary>
	/// Resolves provenance for the original context, including AST nodes produced by source rewriting.
	/// </summary>
	public bool TryGetPackageProducer(CompilationUnitSyntax? unit, out PackageProducer producer)
	{
		producer = null!;

		if (unit is null)
			return false;

		return _packageProducers.TryGetValue(unit.Context, out producer!);
	}

	/// <summary>
	/// Describes a collision between independently resolved producers when the current
	/// language lookup cannot distinguish their declarations. Ordinary same-module
	/// duplicate diagnostics retain their existing wording and rules.
	/// </summary>
	internal string? DescribeProducerConflict(CompilationUnitSyntax? first, CompilationUnitSyntax? second)
	{
		if (first is null || second is null)
			return null;

		var firstImported = TryGetPackageProducer(first, out var firstProducer);
		var secondImported = TryGetPackageProducer(second, out var secondProducer);
		if (!firstImported && !secondImported)
			return null;

		if (firstImported && secondImported)
		{
			var isSamePackage = string.Equals(
				firstProducer.PackageId,
				secondProducer.PackageId,
				StringComparison.OrdinalIgnoreCase);
			if (isSamePackage)
				return null;
		}

		var firstName = firstImported ? $"package '{firstProducer.PackageId}'" : "the current compilation";
		var secondName = secondImported ? $"package '{secondProducer.PackageId}'" : "the current compilation";

		return $"{firstName} and {secondName}";
	}

	/// <summary>
	/// The owning package of a unit, if it came from a package rather than from project source.
	/// Keyed by the unit's source context so the answer survives the AST rewrites that produce the
	/// unit the binding passes actually see.
	/// </summary>
	public bool TryGetUnitPackageId(CompilationUnitSyntax? unit, out string packageId)
	{
		packageId = string.Empty;

		if (unit?.Context is not { } unitContext)
			return false;

		return UnitPackageIds.TryGetValue(unitContext, out packageId!);
	}

	public Dictionary<SyntaxNode, Builtins.BuiltinId> BuiltinBindings { get; } = new(ReferenceEqualityComparer.Instance);
	public HashSet<string> CompileTimeOnlyBuiltinTypes { get; } = new(StringComparer.Ordinal);
	public HashSet<string> BaseSourcePaths { get; } = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

	/// <summary>
	/// Current safety tier used during attribute validation in DeclarationPass.
	/// </summary>
	public SafetyTier CurrentSafetyTier { get; set; }

	/// <summary>
	/// When true (driven by the --legacy-visibility CLI flag), the Binder treats every
	/// declaration as 'public': all visibility diagnostics are suppressed. This restores the
	/// pre-modifier behavior of the v0.2.0-alpha compiler after any upgrade work.
	/// </summary>
	public bool LegacyVisibility { get; set; }

	/// <summary>
	/// When true (driven by the --strict-option CLI flag / .cvlproj setting), the '?' optional
	/// type syntax is disabled entirely: any residual use resolves to a compile error.
	/// </summary>
	public bool StrictOption { get; set; }

	/// <summary>
	/// Dedup set for per-instantiation visibility-leak diagnostics (CVL1038).
	/// </summary>
	public HashSet<string> ReportedVisibilityLeaks { get; } = [];

	/// <summary>
	/// Dedup set for per-instantiation bad 'ref'/'refvar' type-argument diagnostics (CVL1103).
	/// </summary>
	public HashSet<string> ReportedRefTypeArgumentInstantiations { get; } = [];

	/// <summary>
	/// Maps a namespace to the set of namespaces directly re-exported via 'expose using'.
	/// e.g. "System.Math" -> ["System.Math.Constants", "System.Math.Double"]
	/// </summary>
	public Dictionary<string, HashSet<string>> NamespaceReExports { get; } = [];

	/// <summary>
	/// All known/declared namespace names across compilation units.
	/// </summary>
	public HashSet<string> DeclaredNamespaces { get; } = [];

	/// <summary>
	/// Namespace aliases declared by <c>using Alias = Namespace.Path;</c>, keyed by the owning unit's
	/// <see cref="CompilationUnitSyntax.Context"/> and then by local alias name. Aliases are lexical
	/// to a single physical compilation unit: two files declaring the same namespace never share an
	/// alias table. The file context is the key rather than the unit node itself because every
	/// AST rewriter rebuilds the <c>CompilationUnitSyntax</c> root while preserving its context
	/// instance, so the table stays addressable from the rewritten tree the emitter walks.
	/// Populated by the declaration pass; see <see cref="Passes.Declaration.NamespaceAliasValidator"/>.
	/// </summary>
	public Dictionary<CompilationContext, Dictionary<string, UsingDirectiveSyntax>> NamespaceAliases { get; } =
		new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Returns the namespace aliases visible in <paramref name="unit"/>, merging the file-level
	/// and namespace-level using scopes. Namespace-level declarations are added last so, within one
	/// compilation unit, the narrower scope is the one that wins.
	/// </summary>
	public IReadOnlyDictionary<string, UsingDirectiveSyntax> GetNamespaceAliases(CompilationUnitSyntax? unit)
	{
		if (unit?.Context is not { } unitContext)
			return _emptyNamespaceAliases;

		if (!NamespaceAliases.TryGetValue(unitContext, out var declared))
			return _emptyNamespaceAliases;

		if (declared.Count == 0)
			return _emptyNamespaceAliases;

		return declared;
	}

	private static readonly IReadOnlyDictionary<string, UsingDirectiveSyntax> _emptyNamespaceAliases = ImmutableDictionary.Create<string, UsingDirectiveSyntax>(StringComparer.Ordinal);

	/// <summary>
	/// Rewrites the namespace prefix of a qualified name when that prefix is a namespace alias
	/// declared by <paramref name="unit"/>, so <c>Native.Callback</c> is looked up as
	/// <c>OpenGL.Native.Callback</c>.
	/// </summary>
	/// <remarks>
	/// Expansion is deliberately late and narrow:
	/// <list type="bullet">
	/// <item>only a leading alias segment in a qualified path is rewritten; an unqualified name
	/// and a name whose prefix is not an alias are returned untouched, so ordinary shadowing and
	/// diagnostic messages still speak in the author's spelling;</item>
	/// <item>a leading segment already claimed by a runtime value (<paramref name="valueScope"/> or a
	/// module global) is left alone, preserving the value-path-before-namespace lookup order;</item>
	/// <item>the alias target is used verbatim. Alias-on-alias right-hand sides are not required by
	/// the language and are not canonicalized here.</item>
	/// </list>
	/// </remarks>
	/// <param name="unit">
	/// The compilation unit whose alias scope applies.
	/// </param>
	/// <param name="dottedName">
	/// The written qualified name, or a namespace path such as the prefix of a qualified global.
	/// </param>
	/// <param name="valueScope">
	/// Optional call-site scope consulted for value-path precedence.
	/// </param>
	public string ExpandNamespaceAlias(CompilationUnitSyntax? unit, string dottedName, SymbolTable? valueScope = null)
	{
		if (string.IsNullOrEmpty(dottedName) || unit is null)
			return dottedName;

		// A bare segment is never rewritten here: unqualified names keep their own resolution and
		// diagnostic spelling, which is why namespace-path callers use ResolveNamespacePathAlias.
		var separator = FirstTopLevelDotIndex(dottedName);
		if (separator <= 0)
			return dottedName;

		return RewriteAliasPrefix(unit, dottedName, separator, valueScope);
	}

	/// <summary>
	/// Rewrites <paramref name="namespacePath"/> through the aliases of <paramref name="unit"/>
	/// even when the path consists of the alias alone, so <c>Native</c> behind
	/// <c>using Native = MathLib.Constants;</c> yields <c>MathLib.Constants</c>.
	/// </summary>
	/// <remarks>
	/// This is the namespace-prefix half of a qualified lookup, where the member name has already
	/// been split off. Every <see cref="ExpandNamespaceAlias"/> rule still applies, including
	/// value-path precedence over <paramref name="valueScope"/>.
	/// </remarks>
	/// <param name="unit">
	/// The compilation unit whose alias scope applies.
	/// </param>
	/// <param name="namespacePath">
	/// The written namespace path, with or without further segments.
	/// </param>
	/// <param name="valueScope">
	/// Optional call-site scope consulted for value-path precedence.
	/// </param>
	public string ResolveNamespacePathAlias(CompilationUnitSyntax? unit, string namespacePath, SymbolTable? valueScope = null)
	{
		if (string.IsNullOrEmpty(namespacePath) || unit is null)
			return namespacePath;

		var separator = FirstTopLevelDotIndex(namespacePath);

		return RewriteAliasPrefix(unit, namespacePath, separator < 0 ? namespacePath.Length : separator, valueScope);
	}

	/// <summary>
	/// Replaces the leading <paramref name="prefixEnd"/>-bounded segment of <paramref name="name"/>
	/// with its alias target when that segment names an alias of <paramref name="unit"/> and no
	/// runtime value owns the same spelling.
	/// </summary>
	private string RewriteAliasPrefix(CompilationUnitSyntax unit, string name, int prefixEnd, SymbolTable? valueScope)
	{
		if (prefixEnd <= 0)
			return name;

		var prefix = name[..prefixEnd];
		var aliases = GetNamespaceAliases(unit);
		var target = aliases.TryGetValue(prefix, out var alias) ? alias.NamespaceName : null;
		var shadowed = false;

		if (!string.IsNullOrEmpty(target))
		{
			var isScopedValue = valueScope?.Lookup(prefix) is VariableSymbol;
			shadowed = isScopedValue || GlobalsByShortName.ContainsKey(prefix);
		}

		var key = new NamespaceAliasKey(unit.Context.FilePath, prefix, shadowed);
		SemanticQueries.SetBindingInput(NamespaceAliasBucket(key), target);
		var expanded = SemanticQueries.Get(_namespaceAliasLookup, key);

		return expanded is null ? name : expanded + name[prefixEnd..];
	}

	/// <summary>
	/// Identifies a namespace alias lookup by file path, prefix, and shadowing state.
	/// </summary>
	private sealed record NamespaceAliasKey(string FilePath, string Prefix, bool Shadowed);

	/// <summary>
	/// Builds the binding input that carries the captured alias target for a namespace prefix.
	/// </summary>
	private static QueryInput<string?> NamespaceAliasBucket(NamespaceAliasKey key)
	{
		return new QueryInput<string?>($"lookup.namespace.alias:{key.FilePath.Length}:{key.FilePath}{key.Prefix}");
	}

	/// <summary>
	/// Resolves a namespace alias from the current file's captured declaration, including
	/// its absence. Value-path precedence is explicit and no lexical scope or syntax is retained.
	/// </summary>
	private static readonly QueryDefinition<NamespaceAliasKey, string?> _namespaceAliasLookup = new("lookup.namespace.alias", EvaluateNamespaceAliasLookup, revisionIndependent: true);

	/// <summary>
	/// Returns the captured alias target unless value-path shadowing hides it.
	/// </summary>
	private static string? EvaluateNamespaceAliasLookup(QueryContext query, NamespaceAliasKey key)
	{
		var target = query.Read(NamespaceAliasBucket(key));

		if (key.Shadowed)
			return null;

		return string.IsNullOrEmpty(target) ? null : target;
	}

	/// <summary>
	/// Index of the first '.' that is not nested inside a generic argument list, so
	/// <c>Ns.Result&lt;int, Other.Error&gt;.Ok</c> splits after the alias segment only.
	/// </summary>
	private static int FirstTopLevelDotIndex(string name)
	{
		var genericDepth = 0;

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
					return i;
			}
		}

		return -1;
	}

	/// <summary>
	/// Reports a deterministic diagnostic when demanded generic specializations expand without bound.
	/// Only the failing demand chain is rejected; unrelated later requests remain usable.
	/// </summary>
	private void ReportGenericDemandExceeded(string name, TextSpan span = default)
	{
		var root = _genericDemandRoot ?? name;
		var isFirstFailure = _reportedGenericDemandFailures.Add(root);
		if (!isFirstFailure)
			return;

		var fileContext = GetCurrentFileContextOrFirst();
		if (fileContext is null)
			return;

		// Type resolution has no call-site syntax node; anchor the diagnostic at the
		// compilation unit currently demanding the specialization so CLI and LSP show
		// the same source location.
		var reportSpan = span;

		if (span.Start == 0 && span.Length == 0 && CurrentUnit is not null)
		{
			reportSpan = CurrentUnit.Span;
		}

		var message = $"Generic specialization demand for '{name}' exceeded the compiler work budget; the required type arguments expand without a finite concrete specialization.";
		Diagnostics.Report(fileContext, reportSpan, message, DiagnosticIds.GenericSpecializationBudgetExceeded);
	}

	/// <summary>
	/// Checks whether a type spelling starts with the ref or refvar prefix.
	/// </summary>
	private static bool IsReferencePrefix(string name)
	{
		if (name.StartsWith("ref ", StringComparison.Ordinal))
			return true;

		return name.StartsWith("refvar ", StringComparison.Ordinal);
	}

	/// <summary>
	/// Returns the current unit's file context, falling back to the first loaded context.
	/// </summary>
	private CompilationContext? GetCurrentFileContextOrFirst()
	{
		if (CurrentUnit is null)
			return FileContexts.Values.FirstOrDefault();

		if (FileContexts.TryGetValue(CurrentUnit, out var current))
			return current;

		return FileContexts.Values.FirstOrDefault();
	}

	/// <summary>
	/// Returns the supplied unit's file context, falling back to the current unit's context.
	/// </summary>
	private CompilationContext GetFileContext(CompilationUnitSyntax? unit)
	{
		if (unit is not null && FileContexts.TryGetValue(unit, out var context))
			return context;

		return FileContexts[CurrentUnit!];
	}

	/// <summary>
	/// Enters one nested generic demand. Depth is per active chain rather than cumulative work, so
	/// independent sequential specializations are not punished by an earlier expanded chain.
	/// </summary>
	private bool TryEnterGenericDemand(string kind, string name, TextSpan span = default)
	{
		var root = kind + ":" + name;

		if (_genericDemandDepth == 0)
		{
			_genericDemandRoot = root;
			_genericDemandRootRejected = _rejectedGenericDemandRoots.Contains(root);
		}

		if (_genericDemandRootRejected)
			return false;

		_genericDemandDepth++;

		if (_genericDemandDepth <= _maxGenericDemandDepth)
			return true;

		_genericDemandDepth--;
		_genericDemandRootRejected = true;
		_rejectedGenericDemandRoots.Add(_genericDemandRoot ?? root);
		ReportGenericDemandExceeded(name, span);

		return false;
	}

	/// <summary>
	/// Enters one nested generic type resolution, enforcing the per-compilation work budget.
	/// </summary>
	private bool TryEnterGenericTypeResolution(string name)
	{
		return TryEnterGenericDemand("type", name);
	}

	/// <summary>
	/// Enters one demanded generic function/method body instantiation, enforcing the same work budget.
	/// </summary>
	internal bool TryEnterGenericBodyInstantiation(string name, TextSpan span)
	{
		return TryEnterGenericDemand("body", name, span);
	}

	/// <summary>
	/// Leaves one nested generic demand and clears the chain root when the chain completes.
	/// </summary>
	internal void ExitGenericDemand()
	{
		if (_genericDemandDepth == 0)
			return;

		_genericDemandDepth--;

		if (_genericDemandDepth == 0)
		{
			_genericDemandRoot = null;
			_genericDemandRootRejected = false;
		}
	}

	/// <summary>
	/// Leaves one demanded generic body instantiation on the shared demand stack.
	/// </summary>
	internal void ExitGenericBodyInstantiation()
	{
		ExitGenericDemand();
	}

	/// <summary>
	/// Resolves a string type name to its canonical, immutable TypeSymbol object. Generic
	/// instantiations are depth-budgeted so expanding demands fail deterministically.
	/// </summary>
	public TypeSymbol? ResolveType(string name)
	{
		var substitution = _extentTypeSubstitution;
		_extentTypeSubstitution = null;
		try
		{
			return ResolveType(name, substitution ?? ActiveGenericSubstitution);
		}
		finally
		{
			_extentTypeSubstitution = substitution;
		}
	}

	/// <summary>
	/// Binds a written type with the already resolved arguments of its defining declaration.
	/// Recursive components retain argument symbols instead of rebinding display names.
	/// </summary>
	internal TypeSymbol? ResolveType(string name, GenericSubstitution? substitution)
	{
		if (string.IsNullOrEmpty(name))
			return null;

		if (!name.Contains('<'))
		{
			return ApplySubstitutionReplacement(
				ResolveTypeCore(name, substitution),
				substitution);
		}

		if (!TryEnterGenericTypeResolution(name))
			return null;

		try
		{
			return ApplySubstitutionReplacement(ResolveTypeCore(name, substitution), substitution);
		}
		finally
		{
			ExitGenericDemand();
		}
	}

	/// <summary>
	/// Applies the substituted parameter argument or selected concrete contract owner to a
	/// resolved type identity without consulting rendered names.
	/// </summary>
	private TypeSymbol? ApplySubstitutionReplacement(TypeSymbol? type, GenericSubstitution? substitution)
	{
		if (type is null || substitution is null)
			return type;

		if (substitution.TryGetArgument(type.Identity, out var argument))
		{
			if (argument is not null)
				return argument;
		}

		if (substitution.TryGetBoundType(type.Identity, out var replacement))
		{
			if (replacement is not null)
				return replacement;
		}

		return type;
	}

	/// <summary>
	/// Resolves a string type name without the generic demand budget; call through <see cref="ResolveType"/>.
	/// </summary>
	private TypeSymbol? ResolveTypeCore(string name, GenericSubstitution? substitution)
	{
		if (string.IsNullOrEmpty(name))
			return null;

		// Written parameter names bind to their declaring parameter identity before nominal lookup.
		if (substitution is not null && substitution.TryGetArgument(name, out var argument))
			return argument;

		// Substituted spellings are not cache keys. The compound and constructed-type
		// interners below already reuse the actual semantic identities.
		// 1. Check Canonical Type Cache first (Flyweight Pattern)
		var cacheKey = TypeCacheKey(name);
		if (substitution is null && _typeCache.TryGetValue(cacheKey, out var cached))
			return cached;

		// 1a. Expand Namespace Aliases ('using Alias = Namespace.Path;'). Only the namespace prefix of
		//      a qualified name is rewritten; the canonical path then resolves through the very same
		//      type tables a fully-qualified spelling would reach. An alias claims its prefix, so an
		//      unresolvable expansion does not fall back to the written spelling.
		var namespaceAliased = ExpandNamespaceAlias(CurrentUnit, name);
		if (!string.Equals(namespaceAliased, name, StringComparison.Ordinal))
		{
			var aliasedType = ResolveType(namespaceAliased, substitution);

			return aliasedType;
		}

		// 1b. Expand Type Aliases ('alias Name = Type;'). Aliases are transparent: the
		//     underlying type string is resolved in place of the alias name, and generic
		//     aliases substitute their type arguments first. Resolution recurses so
		//     aliases-of-aliases and nested alias references work naturally; a cycle
		//     short-circuits with CVL1201.
		var aliasHit = TryResolveAliasName(name, out var aliasTypeArgs);
		if (aliasHit is not null)
		{
			// A chain that already exploded stays consistently unresolvable; it was
			// reported once, so fail fast here instead of cascading CVL1200-style noise.
			var isReportedCycle = ReportedAliasCycles.Contains(aliasHit.Value.Key);
			if (isReportedCycle)
			{
				var isActiveExpansion = _aliasExpansionStack.Contains(aliasHit.Value.Key);
				if (!isActiveExpansion)
					return null;
			}

			var declaration = aliasHit.Value.Decl;
			var aliasUnit = SymbolUnits.GetValueOrDefault(aliasHit.Value.Key);
			var aliasArguments = new List<TypeSymbol>();

			if (aliasTypeArgs is { Count: > 0 })
			{
				if (aliasTypeArgs.Count != declaration.GenericParameters.Count)
				{
					if (CurrentUnit is not null && FileContexts.TryGetValue(CurrentUnit, out var fileContext))
					{
						var arityMessage = $"Type alias '{declaration.Name}' expects {declaration.GenericParameters.Count} type argument(s), but {aliasTypeArgs.Count} was given.";
						Diagnostics.Report(fileContext, declaration.Span, arityMessage, DiagnosticIds.TypeAliasExpectsTypeArgumentSButWasGiven);
					}

					return null;
				}

				foreach (var writtenArgument in aliasTypeArgs)
				{
					var aliasArgument = ResolveType(writtenArgument, substitution);
					if (aliasArgument is null)
						return null;

					aliasArguments.Add(aliasArgument);
				}
			}
			else if (declaration.GenericParameters.Count > 0)
			{
				return null;
			}

			// Only expansion of the declared RHS participates in alias-cycle detection.
			var isNewExpansion = _aliasExpansionStack.Add(aliasHit.Value.Key);
			if (!isNewExpansion)
			{
				foreach (var active in _aliasExpansionStack)
				{
					ReportedAliasCycles.Add(active);
				}

				ReportedAliasCycles.Add(aliasHit.Value.Key);

				if (CurrentUnit is not null)
				{
					if (FileContexts.TryGetValue(CurrentUnit, out var cycleFileContext))
					{
						var cycleMessage = $"Cyclic type alias detected: '{aliasHit.Value.Decl.Name}'.";
						Diagnostics.Report(cycleFileContext, aliasHit.Value.Decl.Span, cycleMessage, DiagnosticIds.CyclicTypeAlias);
					}
				}

				return null;
			}

			try
			{
				var aliasSubstitution = CreateGenericSubstitution(declaration, declaration.GenericParameters, aliasArguments);

				return ResolveDeclaredTypeInUnit(declaration.Type, aliasUnit, aliasSubstitution);
			}
			finally
			{
				_aliasExpansionStack.Remove(aliasHit.Value.Key);
			}
		}

		// 2. Resolve Raw Pointer Types (e.g., int*, char*) â€” must check before ref/refvar
		if (name.EndsWith('*') && !name.StartsWith("ref"))
		{
			var innerName = name[..^1];
			var innerType = ResolveType(innerName, substitution);
			if (innerType is not null)
				return ConstructCompound(CompoundKind.RawPointer, innerType);
		}

		// 3. Resolve Pointer/Reference Types (ref / refvar)
		if (name.StartsWith("refvar ") || name.StartsWith("ref "))
		{
			if (!name.EndsWith('?'))
			{
				var isMutable = name.StartsWith("refvar ");
				var innerName = isMutable ? name[7..] : name[4..];
				var innerType = ResolveType(innerName, substitution);
				if (innerType is null)
					return null;

				return ConstructCompound(isMutable ? CompoundKind.MutableReference : CompoundKind.Reference, innerType);
			}
		}

		// 3b. Desugar Optional Type Syntax (X? -> Option<X>; ref X? -> Option<ref X>). This is a safety net
		//     for any '?' retained in structural positions (generic type arguments,
		//     cast targets, default(...) type names, ...); it also enforces the strict-option mode.
		if (name.EndsWith('?') && name.Length > 1)
		{
			var innerName = name[..^1];
			var currentFileContext = GetCurrentFileContextOrFirst();

			if (innerName == "void")
			{
				if (currentFileContext is not null)
				{
					var message = "Cannot use '?' on 'void' or function types.";
					Diagnostics.Report(currentFileContext, new TextSpan(0, 0), message, DiagnosticIds.OptionalOnVoid);
				}

				return null;
			}

			if (StrictOption)
			{
				if (currentFileContext is not null)
				{
					var message = "Optional syntax '?' is disabled. Use explicit Option<T> type.";
					Diagnostics.Report(currentFileContext, new TextSpan(0, 0), message, DiagnosticIds.OptionalSyntaxDisabled);
				}

				return null;
			}

			// 'ref X?' / 'refvar X?' resolve straight to the flat NPO Option<ref X> specialization.
			if (IsReferencePrefix(innerName))
			{
				var npoOptionType = ResolveType($"Option<{innerName}>", substitution);

				return npoOptionType;
			}

			var elementType = ResolveType(innerName, substitution);
			if (elementType is null)
				return null;

			var optionType = ResolveType($"Option<{innerName}>", substitution);

			return optionType;
		}

		// 4. Resolve Static Array Types (e.g., int[5] or int[Color.Max + 1])
		if (name.EndsWith(']'))
		{
			var openBracket = name.LastIndexOf('[');
			var sizePart = name.Substring(openBracket + 1, name.Length - openBracket - 2);
			var innerName = name[..openBracket];
			var innerType = ResolveType(innerName, substitution);
			if (innerType is not null)
			{
				var computedSize = TryEvaluateArrayExtent(name, sizePart, substitution);
				if (computedSize is { } size && size is >= 0 and <= int.MaxValue)
					return ConstructCompound(CompoundKind.Array, innerType, (int)size);
			}
		}

		// 5. Resolve Dynamic Slice Types (e.g., int[])
		if (name.EndsWith("[]") && !name.StartsWith("ref"))
		{
			var inner = name[..^2];
			var innerType = ResolveType(inner, substitution);
			if (innerType is not null)
				return ConstructCompound(CompoundKind.Slice, innerType);
		}

		// 5b. Resolve Generic Instantiations (e.g., Point<int>, Option<int>)
		if (name.Contains('<'))
		{
			if (substitution is null && _typeCache.TryGetValue(cacheKey, out var cachedType))
				return cachedType;

			var openBracket = name.IndexOf('<');
			var baseName = name[..openBracket];
			var argsPart = name.Substring(openBracket + 1, name.Length - openBracket - 2);

			var baseType = ResolveType(baseName, substitution);
			if (TryGetGenericStructTemplate(baseType, out var baseStruct, out var templateDecl))
			{
				if (!TryResolveTypeArguments(argsPart, out var typeArgs, substitution))
					return null;

				if (typeArgs.Count > templateDecl.GenericParameters.Count)
					return null;

				if (HasRefTypeArgument(typeArgs))
				{
					ReportUnallowedRefTypeArgument(baseStruct.Name, typeArgs);

					return null;
				}

				// Fill in default generic arguments for missing trailing args
				if (typeArgs.Count < templateDecl.GenericParameters.Count)
				{
					var declaringUnit = SymbolUnits.GetValueOrDefault(baseStruct.Name);

					for (var i = typeArgs.Count; i < templateDecl.GenericParameters.Count; i++)
					{
						var paramName = templateDecl.GenericParameters[i];
						if (templateDecl.GenericParameterDefaults.TryGetValue(paramName, out var defaultTypeName))
						{
							var defaultType = ResolveGenericDefaultType(templateDecl, templateDecl.GenericParameters, typeArgs, defaultTypeName, declaringUnit);
							if (defaultType is null)
								return null;

							defaultType = SubstituteType(defaultType, substitution ?? ActiveGenericSubstitution ?? CreateDeclarationSubstitution(templateDecl, templateDecl.GenericParameters));

							if (defaultType is StructTypeSymbol or UnionTypeSymbol)
							{
								if (Classification.Classify(defaultType) is CopyKind.LargeCopy or CopyKind.ResourceMove)
								{
									if (declaringUnit is not null)
									{
										var message = $"Default value for generic parameter '{paramName}' must be a Trivial Copy Type";
										Diagnostics.Report(FileContexts[declaringUnit], new TextSpan(0, 0), message, DiagnosticIds.DefaultMustBeTrivialCopy);
									}

									return null;
								}
							}

							typeArgs.Add(defaultType);
						}
						else
						{
							if (declaringUnit is not null)
							{
								var message = $"Generic parameter '{paramName}' does not have a default value and must be specified";
								Diagnostics.Report(FileContexts[declaringUnit], new TextSpan(0, 0), message, DiagnosticIds.GenericParameterDoesNotHaveADefaultValueAndMustBeSpecified);
							}

							return null;
						}
					}
				}

				// An open application has its own canonical key, but is not a runtime specialization.
				if (typeArgs.Any(ExpressionValidator.ContainsTypeParameter))
					return GetOrCreateOpenApplication(baseStruct, typeArgs);

				var instantiatedType = InstantiateGenericStruct(templateDecl, baseStruct.Name, typeArgs);

				if (substitution is null)
				{
					_typeCache[cacheKey] = instantiatedType;
				}

				return instantiatedType;
			}
			else if (TryGetGenericUnionTemplate(baseType, out var baseUnion, out var unionTemplateDecl))
			{
				if (!TryResolveTypeArguments(argsPart, out var unionTypeArgs, substitution))
					return null;

				if (unionTypeArgs.Count > unionTemplateDecl.GenericParameters.Count)
					return null;

				if (HasRefTypeArgument(unionTypeArgs) && !IsOptionShapedTemplate(unionTemplateDecl))
				{
					ReportUnallowedRefTypeArgument(baseUnion.Name, unionTypeArgs);

					return null;
				}

				if (unionTypeArgs.Count < unionTemplateDecl.GenericParameters.Count)
				{
					var declaringUnit = SymbolUnits.GetValueOrDefault(baseUnion.Name);

					for (var i = unionTypeArgs.Count; i < unionTemplateDecl.GenericParameters.Count; i++)
					{
						var paramName = unionTemplateDecl.GenericParameters[i];
						if (unionTemplateDecl.GenericParameterDefaults.TryGetValue(paramName, out var defaultTypeName))
						{
							var defaultType = ResolveGenericDefaultType(unionTemplateDecl, unionTemplateDecl.GenericParameters, unionTypeArgs, defaultTypeName, declaringUnit);
							if (defaultType is null)
								return null;

							defaultType = SubstituteType(defaultType, substitution ?? ActiveGenericSubstitution ?? CreateDeclarationSubstitution(unionTemplateDecl, unionTemplateDecl.GenericParameters));

							if (defaultType is StructTypeSymbol or UnionTypeSymbol)
							{
								if (Classification.Classify(defaultType) is CopyKind.LargeCopy or CopyKind.ResourceMove)
								{
									if (declaringUnit is not null)
									{
										var message = $"Default value for generic parameter '{paramName}' must be a Trivial Copy Type";
										Diagnostics.Report(FileContexts[declaringUnit], new TextSpan(0, 0), message, DiagnosticIds.DefaultMustBeTrivialCopy);
									}

									return null;
								}
							}

							unionTypeArgs.Add(defaultType);
						}
						else
						{
							if (declaringUnit is not null)
							{
								var message = $"Generic parameter '{paramName}' does not have a default value and must be specified";
								Diagnostics.Report(FileContexts[declaringUnit], new TextSpan(0, 0), message, DiagnosticIds.GenericParameterDoesNotHaveADefaultValueAndMustBeSpecified);
							}

							return null;
						}
					}
				}

				if (unionTypeArgs.Any(ExpressionValidator.ContainsTypeParameter))
					return GetOrCreateOpenApplication(baseUnion, unionTypeArgs);

				var instantiatedType = InstantiateGenericUnion(unionTemplateDecl, baseUnion.Name, unionTypeArgs);

				if (substitution is null)
				{
					_typeCache[cacheKey] = instantiatedType;
				}

				return instantiatedType;
			}
			else if (TryGetGenericInterfaceTemplate(baseType, out var baseInterface, out var interfaceDecl))
			{
				if (!TryResolveTypeArguments(argsPart, out var interfaceTypeArgs, substitution))
					return null;

				if (interfaceTypeArgs.Count != interfaceDecl.GenericParameters.Count)
					return null;

				if (HasRefTypeArgument(interfaceTypeArgs))
				{
					ReportUnallowedRefTypeArgument(baseInterface.Name, interfaceTypeArgs);

					return null;
				}

				if (interfaceTypeArgs.Any(ExpressionValidator.ContainsTypeParameter))
					return GetOrCreateOpenApplication(baseInterface, interfaceTypeArgs);

				var closedInterface = InstantiateGenericInterface(baseInterface, interfaceDecl, interfaceTypeArgs);

				if (substitution is null)
				{
					_typeCache[cacheKey] = closedInterface;
				}

				return closedInterface;
			}
			else if (TryGetGenericProtocolTemplate(baseType, out var baseProtocol, out var protocolDecl))
			{
				if (!TryResolveTypeArguments(argsPart, out var protocolTypeArgs, substitution))
					return null;

				if (protocolTypeArgs.Count != baseProtocol.GenericParameters.Count)
					return null;

				if (protocolTypeArgs.Any(ExpressionValidator.ContainsTypeParameter))
					return GetOrCreateOpenApplication(baseProtocol, protocolTypeArgs);

				if (HasRefTypeArgument(protocolTypeArgs))
				{
					ReportUnallowedRefTypeArgument(baseProtocol.Name, protocolTypeArgs);

					return null;
				}

				var instantiatedProtocol = InstantiateGenericProtocol(protocolDecl, baseProtocol.Name, protocolTypeArgs);

				if (substitution is null)
				{
					_typeCache[cacheKey] = instantiatedProtocol;
				}

				return instantiatedProtocol;
			}
			else if (TryGetGenericDelegateTemplate(baseType, out var baseDelegate, out var delegateDecl))
			{
				if (!TryResolveTypeArguments(argsPart, out var delegateTypeArgs, substitution))
					return null;

				if (delegateTypeArgs.Count != delegateDecl.GenericParameters.Count)
					return null;

				if (delegateTypeArgs.Any(ExpressionValidator.ContainsTypeParameter))
					return GetOrCreateOpenApplication(baseDelegate, delegateTypeArgs);

				var instantiatedType = InstantiateGenericDelegate(delegateDecl, baseDelegate.Name, delegateTypeArgs);
				if (instantiatedType is not null)
				{
					if (substitution is null)
					{
						_typeCache[cacheKey] = instantiatedType;
					}
				}

				return instantiatedType;
			}
		}

		// 5c. Check Primitives
		var primitive = TypeSymbol.FromName(name);
		if (primitive is not null)
		{
			if (substitution is null)
			{
				_typeCache[cacheKey] = primitive;
			}

			return primitive;
		}

		// 5d. Check Active Generic Type Parameters (e.g., T, A)
		var parameterScope = FindGenericParameterScope(name);
		if (parameterScope is not null)
			return new TypeParameterSymbol(name, parameterScope.GetParameterIdentity(name));

		return ResolveNominalType(name);
	}

	/// <summary>
	/// Matches a resolved base type to a registered generic struct template.
	/// </summary>
	private bool TryGetGenericStructTemplate(
		TypeSymbol? baseType,
		out StructTypeSymbol baseStruct,
		out StructDeclarationSyntax templateDecl)
	{
		if (baseType is not StructTypeSymbol structType)
		{
			baseStruct = null!;
			templateDecl = null!;

			return false;
		}

		if (!GenericStructTemplates.TryGetValue(structType.Name, out var declaration))
		{
			baseStruct = null!;
			templateDecl = null!;

			return false;
		}

		baseStruct = structType;
		templateDecl = declaration;

		return true;
	}

	/// <summary>
	/// Matches a resolved base type to a registered generic union template.
	/// </summary>
	private bool TryGetGenericUnionTemplate(
		TypeSymbol? baseType,
		out UnionTypeSymbol baseUnion,
		out UnionDeclarationSyntax templateDecl)
	{
		if (baseType is not UnionTypeSymbol unionType)
		{
			baseUnion = null!;
			templateDecl = null!;

			return false;
		}

		if (!GenericUnionTemplates.TryGetValue(unionType.Name, out var declaration))
		{
			baseUnion = null!;
			templateDecl = null!;

			return false;
		}

		baseUnion = unionType;
		templateDecl = declaration;

		return true;
	}

	/// <summary>
	/// Matches a resolved base type to a registered generic interface template.
	/// </summary>
	private bool TryGetGenericInterfaceTemplate(
		TypeSymbol? baseType,
		out InterfaceTypeSymbol baseInterface,
		out InterfaceDeclarationSyntax templateDecl)
	{
		if (baseType is not InterfaceTypeSymbol interfaceType)
		{
			baseInterface = null!;
			templateDecl = null!;

			return false;
		}

		if (!InterfaceTemplates.TryGetValue(interfaceType.Name, out var declaration))
		{
			baseInterface = null!;
			templateDecl = null!;

			return false;
		}

		baseInterface = interfaceType;
		templateDecl = declaration;

		return true;
	}

	/// <summary>
	/// Matches a resolved base type to a registered generic protocol template.
	/// </summary>
	private bool TryGetGenericProtocolTemplate(
		TypeSymbol? baseType,
		out ProtocolTypeSymbol baseProtocol,
		out ProtocolDeclarationSyntax templateDecl)
	{
		if (baseType is not ProtocolTypeSymbol protocolType)
		{
			baseProtocol = null!;
			templateDecl = null!;

			return false;
		}

		if (!ProtocolTemplates.TryGetValue(protocolType.Name, out var declaration))
		{
			baseProtocol = null!;
			templateDecl = null!;

			return false;
		}

		baseProtocol = protocolType;
		templateDecl = declaration;

		return true;
	}

	/// <summary>
	/// Matches a resolved base type to a registered generic delegate template.
	/// </summary>
	private bool TryGetGenericDelegateTemplate(
		TypeSymbol? baseType,
		out DelegateTypeSymbol baseDelegate,
		out DelegateDeclarationSyntax templateDecl)
	{
		if (baseType is not DelegateTypeSymbol delegateType)
		{
			baseDelegate = null!;
			templateDecl = null!;

			return false;
		}

		if (!GenericDelegateTemplates.TryGetValue(delegateType.Name, out var declaration))
		{
			baseDelegate = null!;
			templateDecl = null!;

			return false;
		}

		baseDelegate = delegateType;
		templateDecl = declaration;

		return true;
	}

	/// <summary>
	/// Interns a current-revision compound symbol after semantic resolution of its
	/// element and extent. Construction is a representation operation, not an
	/// independent semantic fact: callers retain the actual lookup/extent reads.
	/// The local table owns only wrappers over current symbol references.
	/// </summary>
	private readonly Dictionary<CompoundKey, TypeSymbol> _compoundSymbols = [];

	/// <summary>
	/// Returns the canonical reference type for the referenced type and mutability.
	/// </summary>
	internal TypeSymbol GetReferenceType(TypeSymbol referencedType, bool isMutable)
	{
		return ConstructCompound(isMutable ? CompoundKind.MutableReference : CompoundKind.Reference, referencedType);
	}

	/// <summary>
	/// Returns the canonical raw-pointer type for the element type.
	/// </summary>
	internal TypeSymbol GetRawPointerType(TypeSymbol elementType)
	{
		return ConstructCompound(CompoundKind.RawPointer, elementType);
	}

	/// <summary>
	/// Returns the canonical fixed-array type for the element type and extent.
	/// </summary>
	internal ArrayTypeSymbol GetArrayType(TypeSymbol elementType, int extent)
	{
		return (ArrayTypeSymbol)ConstructCompound(CompoundKind.Array, elementType, extent);
	}

	/// <summary>
	/// Returns the canonical dynamic-slice type for the element type.
	/// </summary>
	internal SliceTypeSymbol GetSliceType(TypeSymbol elementType)
	{
		return (SliceTypeSymbol)ConstructCompound(CompoundKind.Slice, elementType);
	}

	/// <summary>
	/// Interns a compound type symbol so equal element and extent descriptions share one instance.
	/// </summary>
	private TypeSymbol ConstructCompound(CompoundKind kind, TypeSymbol element, int extent = 0)
	{
		var key = new CompoundKey(kind, element, extent);
		if (_compoundSymbols.TryGetValue(key, out var existing))
			return existing;

		TypeSymbol symbol = kind switch
		{
			CompoundKind.RawPointer => new RawPointerTypeSymbol(element),
			CompoundKind.Reference => new PointerTypeSymbol(element, false),
			CompoundKind.MutableReference => new PointerTypeSymbol(element, true),
			CompoundKind.Array => new ArrayTypeSymbol(element, extent),
			CompoundKind.Slice => new SliceTypeSymbol(element),
			_ => throw new InvalidOperationException("Unknown compound type kind.")
		};

		_compoundSymbols.Add(key, symbol);

		return symbol;
	}

	/// <summary>
	/// Describes the compound type family interned by <see cref="ConstructCompound"/>.
	/// </summary>
	private enum CompoundKind
	{
		/// <summary>
		/// A raw unmanaged pointer type.
		/// </summary>
		RawPointer,

		/// <summary>
		/// An immutable reference type.
		/// </summary>
		Reference,

		/// <summary>
		/// A mutable reference type.
		/// </summary>
		MutableReference,

		/// <summary>
		/// A fixed-size array type.
		/// </summary>
		Array,

		/// <summary>
		/// A dynamic slice type.
		/// </summary>
		Slice
	}

	/// <summary>
	/// Identifies a compound type by kind, element identity, and extent.
	/// </summary>
	private sealed class CompoundKey(CompoundKind kind, TypeSymbol element, int extent) : IEquatable<CompoundKey>
	{
		public CompoundKind Kind { get; } = kind;
		public TypeSymbol Element { get; } = element;
		public int Extent { get; } = extent;

		/// <summary>
		/// Checks identity equality of kind, extent, and element identity.
		/// </summary>
		public bool Equals(CompoundKey? other)
		{
			if (other is null)
				return false;

			if (Kind != other.Kind)
				return false;

			if (Extent != other.Extent)
				return false;

			return Element.Identity.Equals(other.Element.Identity);
		}

		/// <summary>
		/// Checks whether the other object is an equal compound key.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not CompoundKey other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Combines kind, element identity, and extent into a hash code.
		/// </summary>
		public override int GetHashCode()
		{
			return HashCode.Combine(Kind, Element.Identity, Extent);
		}
	}

	private static readonly QueryDefinition<NominalLookupKey, string?> _nominalLookup = new("lookup.type.nominal", EvaluateNominalLookup, revisionIndependent: true);

	/// <summary>
	/// Captures the explicit lookup environment and candidate sets. Only the selected
	/// index is reusable; the actual type always comes from the current binding universe.
	/// </summary>
	private TypeSymbol? ResolveNominalType(string name)
	{
		var environment = CurrentResolution;
		var local = environment.Namespace is null ? null : GetMangledName(name, environment.Namespace);
		var imports = environment.DeclaringUnit is null
			? Array.Empty<string>()
			: environment.Imports
				.Select(namespaceName => GetMangledName(name, namespaceName))
				.ToArray();
		var key = new NominalLookupKey(local, name, new OrderedLookupNames(imports), environment.Key);
		var candidates = new Dictionary<string, List<TypeSymbol>>(StringComparer.Ordinal);

		// <summary>
		// Captures one lookup spelling's candidate bucket exactly once.
		// </summary>
		void Capture(string spelling)
		{
			if (candidates.ContainsKey(spelling))
				return;

			var bucket = new List<TypeSymbol>();
			AppendNominalCandidates(spelling, bucket);
			candidates.Add(spelling, bucket);
			SemanticQueries.SetBindingInput(NominalBucket(spelling), bucket.Count);
		}

		if (local is not null)
		{
			Capture(local);
		}

		Capture(name);

		foreach (var spelling in imports)
		{
			Capture(spelling);
		}

		var selected = SemanticQueries.Get(_nominalLookup, key);

		return selected is not null ? candidates[selected][0] : null;
	}

	/// <summary>
	/// Appends every nominal type registered under a spelling to the candidate bucket.
	/// </summary>
	private void AppendNominalCandidates(string name, List<TypeSymbol> candidates)
	{
		if (StructTypes.TryGetValue(name, out var structure))
		{
			candidates.Add(structure);
		}

		if (UnionTypes.TryGetValue(name, out var union))
		{
			candidates.Add(union);
		}

		if (InterfaceTypes.TryGetValue(name, out var contract))
		{
			candidates.Add(contract);
		}

		if (ProtocolTypes.TryGetValue(name, out var protocol))
		{
			candidates.Add(protocol);
		}

		if (EnumTypes.TryGetValue(name, out var enumeration))
		{
			candidates.Add(enumeration);
		}

		if (DelegateTypes.TryGetValue(name, out var callable))
		{
			candidates.Add(callable);
		}
	}

	/// <summary>
	/// Identifies a nominal type lookup by local, global, and imported spellings.
	/// </summary>
	private sealed record NominalLookupKey(string? Local, string Global, OrderedLookupNames Imports, string Environment);

	/// <summary>
	/// Builds the binding input that carries one nominal lookup bucket count.
	/// </summary>
	private static QueryInput<int> NominalBucket(string spelling)
	{
		return new QueryInput<int>("lookup.type.nominal.bucket:" + spelling);
	}

	/// <summary>
	/// Reads only the priority groups that determine the answer. Empty buckets are
	/// dependencies, including every imported bucket when neither nearer group wins.
	/// The selected spelling is a lookup decision, not a persistent type identity.
	/// </summary>
	private static string? EvaluateNominalLookup(QueryContext query, NominalLookupKey key)
	{
		if (key.Local is not null)
		{
			var local = query.Read(NominalBucket(key.Local));
			if (local != 0)
				return local == 1 ? key.Local : null;
		}

		var global = query.Read(NominalBucket(key.Global));
		if (global != 0)
			return global == 1 ? key.Global : null;

		string? selected = null;
		var count = 0;

		foreach (var spelling in key.Imports.Names)
		{
			var imported = query.Read(NominalBucket(spelling));
			if (imported == 0)
				continue;

			count += imported;
			selected = spelling;
		}

		return count == 1 ? selected : null;
	}

	/// <summary>
	/// Evaluates the size expression of a static array type with the canonical
	/// <see cref="Constants.ConstantExpressionEvaluator"/> over the structured extent the parser
	/// recorded for <paramref name="typeName"/>. Operator precedence, parentheses and <c>%</c> follow
	/// the ordinary expression grammar. When only a serialized literal is available (synthesized or
	/// imported types with no source extent), that plain integer is accepted directly.
	/// Returns null when the extent is not a compile-time integer, so the caller treats the type as
	/// unresolvable rather than inventing a value.
	/// </summary>
	internal long? TryEvaluateArrayExtent(string typeName, string sizeText, GenericSubstitution? substitution, CancellationToken cancellation = default)
	{
		cancellation.ThrowIfCancellationRequested();

		if (FindArrayExtentExpression(typeName) is { } extent)
		{
			// The parsed expression is authoritative. An invalid source extent
			// must not be retried as an unrelated serialized integer.
			var previousSubstitution = _extentTypeSubstitution;
			_extentTypeSubstitution = substitution;
			try
			{
				var isInteger = Constants.ConstantExpressionEvaluator.TryEvaluateInteger(extent, this, out var evaluated, cancellation);
				if (isInteger)
					return evaluated;

				return null;
			}
			finally
			{
				_extentTypeSubstitution = previousSubstitution;
			}
		}

		var isLiteral = long.TryParse(
			sizeText.Trim(),
			System.Globalization.NumberStyles.Integer,
			System.Globalization.CultureInfo.InvariantCulture,
			out var literal);
		if (isLiteral)
			return literal;

		return null;
	}

	/// <summary>
	/// Finds the parser-recorded extent expression for a static array type name, preferring the unit
	/// being bound and then any other loaded unit (including external packages whose source was
	/// parsed in this compilation).
	/// </summary>
	private ExpressionSyntax? FindArrayExtentExpression(string typeName)
	{
		if (CurrentUnit is not null)
		{
			if (FileContexts.TryGetValue(CurrentUnit, out var currentContext))
			{
				var hasExtent = currentContext.ArrayExtentExpressions.TryGetValue(typeName, out var currentExtent);
				if (hasExtent)
					return currentExtent;
			}
		}

		foreach (var fileContext in FileContexts.Values)
		{
			if (fileContext.ArrayExtentExpressions.TryGetValue(typeName, out var extent))
				return extent;
		}

		return null;
	}

	/// <summary>
	/// Splits a generic argument list only at depth-zero commas. Recursive type
	/// arguments must remain whole (Pair&lt;Pair&lt;int, int&gt;, int&gt;),
	/// including ref, pointer, array and optional forms inside the list.
	/// </summary>
	internal static bool TrySplitTypeArguments(string text, out List<string> arguments)
	{
		arguments = [];
		var angleDepth = 0;
		var squareDepth = 0;
		var parenthesesDepth = 0;
		var start = 0;

		for (var i = 0; i < text.Length; i++)
		{
			switch (text[i])
			{
				case '<' when squareDepth == 0 && parenthesesDepth == 0:
					angleDepth++;
					break;

				case '>' when squareDepth == 0 && parenthesesDepth == 0:
					if (angleDepth == 0)
						return false;

					angleDepth--;
					break;

				case '[':
					squareDepth++;
					break;

				case ']':
					if (squareDepth == 0)
						return false;

					squareDepth--;
					break;

				case '(':
					parenthesesDepth++;
					break;

				case ')':
					if (parenthesesDepth == 0)
						return false;

					parenthesesDepth--;
					break;

				case ',' when angleDepth == 0 && squareDepth == 0 && parenthesesDepth == 0:
					var argument = text[start..i].Trim();
					if (argument.Length == 0)
						return false;

					arguments.Add(argument);
					start = i + 1;
					break;
			}
		}

		if (angleDepth != 0 || squareDepth != 0 || parenthesesDepth != 0)
			return false;

		var last = text[start..].Trim();
		if (last.Length == 0)
			return false;

		arguments.Add(last);

		return true;
	}

	/// <summary>
	/// Returns false with a diagnostic if any argument cannot be resolved, so a
	/// null type is never smuggled into generic instantiation (which would NRE).
	/// </summary>
	private bool TryResolveTypeArguments(string argsPart, out List<TypeSymbol> typeArgs, GenericSubstitution? substitution = null)
	{
		typeArgs = [];

		if (!TrySplitTypeArguments(argsPart, out var arguments))
			return false;

		foreach (var rawArg in arguments)
		{
			var argType = ResolveType(rawArg.Trim(), substitution);
			if (argType is null)
			{
				// Alias failures already produce their own diagnosis (CVL1200/1201/arity);
				// skipping here avoids cascading "Unknown type argument" noise for those.
				if (!IsAliasReference(rawArg.Trim()))
				{
					var currentFileContext = FileContexts[CurrentUnit!];
					var message = $"Unknown type argument '{rawArg.Trim()}'";
					Diagnostics.Report(currentFileContext, new TextSpan(0, 0), message, DiagnosticIds.UnknownTypeArgument);
				}

				return false;
			}

			typeArgs.Add(argType);
		}

		return true;
	}

	/// <summary>
	/// True when any resolved type argument is a <c>ref</c>/<c>refvar</c> reference type.
	/// </summary>
	private static bool HasRefTypeArgument(IReadOnlyList<TypeSymbol> typeArgs)
	{
		foreach (var arg in typeArgs)
		{
			if (arg is PointerTypeSymbol)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Structural Option shape at template level: exactly one void variant and exactly
	/// one non-void payload variant (mirrors <see cref="UnionTypeSymbol.IsOption"/>).
	/// </summary>
	private static bool IsOptionShapedTemplate(UnionDeclarationSyntax templateDecl)
	{
		var voidCount = 0;
		var payloadCount = 0;

		foreach (var field in templateDecl.Fields)
		{
			if (field.IsVoidVariant)
			{
				voidCount++;
			}
			else
			{
				payloadCount++;
			}
		}

		if (voidCount != 1)
			return false;

		return payloadCount == 1;
	}

	/// <summary>
	/// Reports one reference-type generic argument diagnostic per instantiation signature.
	/// </summary>
	private void ReportUnallowedRefTypeArgument(string hostName, IReadOnlyList<TypeSymbol> typeArgs)
	{
		if (CurrentUnit is null)
			return;

		var signature = $"{hostName}<{string.Join(",", typeArgs.Select(argument => argument.Name))}>";
		var isFirstReport = ReportedRefTypeArgumentInstantiations.Add(signature);
		if (!isFirstReport)
			return;

		var message = $"Generic type '{hostName}' cannot use 'ref'/'refvar' as a type argument; only Option-shaped unions (e.g. Option<ref T>) support reference type arguments.";
		Diagnostics.Report(FileContexts[CurrentUnit], new TextSpan(0, 0), message, DiagnosticIds.RefTypeArgumentNotAllowed);
	}

	/// <summary>
	/// Prepends the namespace to a name when a namespace is present.
	/// </summary>
	public string GetMangledName(string name, string? namespaceName)
	{
		if (string.IsNullOrEmpty(namespaceName))
			return name;

		return $"{namespaceName}.{name}";
	}

	/// <summary>
	/// Resolves an unqualified reference to a global variable using the same namespace-priority
	/// rules as overload lookup: the current namespace shadows; otherwise the root namespace and
	/// every active <c>using</c> contribute candidates. A reference that matches more than one
	/// distinct qualified name is reported via <paramref name="ambiguousCandidates"/> (null when
	/// unique or not found).
	/// </summary>
	public VariableSymbol? ResolveGlobalReference(string shortName, out List<string>? ambiguousCandidates)
	{
		return ResolveGlobalReference(shortName, null, out ambiguousCandidates);
	}

	/// <summary>
	/// Scope-aware overload of <see cref="ResolveGlobalReference(string, out List{string}?)"/> used from
	/// call sites that already classify value paths, so a local or global value named like a namespace
	/// alias keeps its path instead of being rewritten through the alias.
	/// </summary>
	/// <param name="valueScope">
	/// The call-site scope consulted before a namespace alias may claim the leading segment.
	/// </param>
	public VariableSymbol? ResolveGlobalReference(string shortName, SymbolTable? valueScope, out List<string>? ambiguousCandidates)
	{
		ambiguousCandidates = null;
		var environment = CurrentResolution;
		var canonicalName = ExpandNamespaceAlias(environment.DeclaringUnit, shortName, valueScope);
		var own = string.IsNullOrEmpty(environment.Namespace) ? null : GetMangledName(shortName, environment.Namespace);
		var imports = environment.DeclaringUnit is null
			? Enumerable.Empty<string>()
			: environment.Imports
				.Select(namespaceName => GetMangledName(shortName, namespaceName));
		var key = new GlobalLookupKey(canonicalName, shortName, own, new OrderedLookupNames(imports), environment.Key);

		GlobalsByQualifiedName.TryGetValue(canonicalName, out var qualified);
		GlobalsByShortName.TryGetValue(shortName, out var candidates);
		SemanticQueries.SetBindingInput(GlobalExactInput(canonicalName), qualified is not null);
		SemanticQueries.SetBindingInput(
			GlobalBucketInput(shortName),
			new OrderedLookupNames(candidates?.Select(candidate => candidate.QualifiedGlobalName) ?? []));

		var result = SemanticQueries.Get(_globalLookup, key);
		if (result.Exact)
			return qualified;

		if (result.Names.Names.Count > 1)
		{
			ambiguousCandidates = result.Names.Names.ToList();

			return null;
		}

		if (result.Names.Names.Count != 1)
			return null;

		return candidates!.First(candidate => candidate.QualifiedGlobalName == result.Names.Names[0]);
	}

	/// <summary>
	/// Identifies an unqualified global lookup by canonical, short, and imported spellings.
	/// </summary>
	private sealed record GlobalLookupKey(string Canonical, string ShortName, string? Own, OrderedLookupNames Imports, string Environment);

	/// <summary>
	/// Carries the exact-match verdict and the ordered visible global names.
	/// </summary>
	private sealed record GlobalLookupResult(bool Exact, OrderedLookupNames Names);

	private static readonly QueryDefinition<GlobalLookupKey, GlobalLookupResult> _globalLookup =
		new("lookup.global.visible", EvaluateGlobalLookup, revisionIndependent: true);

	/// <summary>
	/// Builds the binding input that carries the exact-name presence bit.
	/// </summary>
	private static QueryInput<bool> GlobalExactInput(string name)
	{
		return new QueryInput<bool>("lookup.global.exact", name);
	}

	/// <summary>
	/// Builds the binding input that carries the short-name candidate bucket.
	/// </summary>
	private static QueryInput<OrderedLookupNames> GlobalBucketInput(string name)
	{
		return new QueryInput<OrderedLookupNames>("lookup.global.bucket", name);
	}

	/// <summary>
	/// Selects only a spelling, never a mutable symbol. Empty buckets and
	/// exact-name absence participate in invalidation. The adapter resolves
	/// the selected spelling against the current binding universe.
	/// </summary>
	private static GlobalLookupResult EvaluateGlobalLookup(QueryContext query, GlobalLookupKey key)
	{
		if (query.Read(GlobalExactInput(key.Canonical)))
			return new GlobalLookupResult(true, new OrderedLookupNames([]));

		var candidates = query.Read(GlobalBucketInput(key.ShortName)).Names;
		if (key.Own is not null && candidates.Contains(key.Own, StringComparer.Ordinal))
			return new GlobalLookupResult(false, new OrderedLookupNames([key.Own]));

		var visible = new List<string>();

		if (candidates.Contains(key.ShortName, StringComparer.Ordinal))
		{
			visible.Add(key.ShortName);
		}

		foreach (var name in key.Imports.Names)
		{
			query.CheckCancellation();

			if (!candidates.Contains(name, StringComparer.Ordinal))
				continue;

			if (visible.Contains(name, StringComparer.Ordinal))
				continue;

			visible.Add(name);
		}

		return new GlobalLookupResult(false, new OrderedLookupNames(visible));
	}

	/// <summary>
	/// Resolves a namespace-qualified global reference <c>Ns.Sub.Member</c>. The namespace path
	/// is tried as-is, then prefixed with the current namespace, then each active <c>using</c>.
	/// Returns null when the path does not name a namespace or the member does not exist.
	/// </summary>
	/// <param name="namespacePath">
	/// The written namespace path, which may be a bare namespace alias.
	/// </param>
	/// <param name="memberName">
	/// The member name, already split from the namespace path.
	/// </param>
	/// <param name="valueScope">
	/// Optional call-site scope consulted for value-path precedence.
	/// </param>
	public VariableSymbol? ResolveQualifiedGlobal(string namespacePath, string memberName, SymbolTable? valueScope = null)
	{
		var environment = CurrentResolution;
		var resolvedNamespacePath = ResolveNamespacePathAlias(environment.DeclaringUnit, namespacePath, valueScope);
		var paths = new List<string> { GetMangledName(memberName, resolvedNamespacePath) };

		if (!string.IsNullOrEmpty(environment.Namespace))
		{
			paths.Add(GetMangledName(memberName, GetMangledName(resolvedNamespacePath, environment.Namespace)));
		}

		if (environment.DeclaringUnit is not null)
		{
			foreach (var ns in environment.Imports)
			{
				paths.Add(GetMangledName(memberName, GetMangledName(resolvedNamespacePath, ns)));
			}
		}

		foreach (var path in paths)
		{
			SemanticQueries.SetBindingInput(GlobalExactInput(path), GlobalsByQualifiedName.ContainsKey(path));
		}

		var key = new QualifiedGlobalLookupKey(new OrderedLookupNames(paths), environment.Key);
		var selected = SemanticQueries.Get(_qualifiedGlobalLookup, key);

		return selected is null ? null : GlobalsByQualifiedName[selected];
	}

	/// <summary>
	/// Identifies a qualified global lookup by ordered candidate paths and environment.
	/// </summary>
	private sealed record QualifiedGlobalLookupKey(OrderedLookupNames Paths, string Environment);

	private static readonly QueryDefinition<QualifiedGlobalLookupKey, string?> _qualifiedGlobalLookup =
		new("lookup.global.qualified", EvaluateQualifiedGlobalLookup, revisionIndependent: true);

	/// <summary>
	/// Preserves the existing qualified lookup ambiguity rule, including repeated
	/// successful paths. Only consulted buckets are dependencies; two matches
	/// are sufficient to establish ambiguity.
	/// </summary>
	private static string? EvaluateQualifiedGlobalLookup(QueryContext query, QualifiedGlobalLookupKey key)
	{
		string? selected = null;

		foreach (var path in key.Paths.Names)
		{
			if (!query.Read(GlobalExactInput(path)))
				continue;

			if (selected is not null)
				return null;

			selected = path;
		}

		return selected;
	}

	// CVL1038: a generic instantiation must not be visibly 'wider' than any of its type
	// arguments â€” exporting (or ABI-exposing) a container whose argument is more private
	// lets a less-visible type leak through the public surface. A private argument that is
	// confined to the referencing file is treated as internal: it cannot leak further.
	/// <summary>
	/// Reports a visibility leak when a generic instantiation is wider than one of its arguments.
	/// </summary>
	private void CheckInstantiationVisibilityLeak(string instantiationName, TypeSymbol host, IReadOnlyList<TypeSymbol> args)
	{
		if (LegacyVisibility || args.Count == 0)
			return;

		var hostRank = VisibilityRank(host.Visibility);
		var referencingUnit = CurrentUnit;

		for (var i = 0; i < args.Count; i++)
		{
			var arg = args[i];
			var argVisibility = arg.Visibility;

			if (SymbolUnits.TryGetValue(arg.Name, out var declaringUnit))
			{
				// A private argument that is confined to the referencing file counts as
				// internal: it cannot leak further through this instantiation.
				if (argVisibility == Visibility.Private)
				{
					if (ReferenceEquals(declaringUnit, referencingUnit))
					{
						argVisibility = Visibility.Internal;
					}
				}
			}
			else
			{
				// Primitives, slices and other built-in types have no declaring unit and
				// are inherently public at the ABI boundary.
				argVisibility = Visibility.Public;
			}

			if (hostRank > VisibilityRank(argVisibility))
			{
				var isFirstLeak = ReportedVisibilityLeaks.Add(instantiationName);
				if (isFirstLeak)
				{
					var message = $"The visibility of generic type instantiation '{host.Name}<{string.Join(",", args)}>' exceeds the visibility of its type argument '{arg.Name}'. Upgrade the argument visibility or restrict the parent declaration.";
					Diagnostics.Report(FileContexts[referencingUnit!], default, message, DiagnosticIds.GenericVisibilityLeak);
				}

				break;
			}
		}
	}

	/// <summary>
	/// Ranks a visibility level so wider declarations compare higher.
	/// </summary>
	private static int VisibilityRank(Visibility visibility)
	{
		return visibility switch
		{
			Visibility.Public => 2,
			Visibility.Internal => 1,
			_ => 0
		};
	}

	/// <summary>
	/// True when the (possibly generic-instantiated) type name refers to a declared type
	/// alias. Used to reject aliases in `where` constraint positions (CVL1202).
	/// </summary>
	public bool IsAliasReference(string typeName)
	{
		return TryResolveAliasName(typeName, out _) is not null;
	}

	/// <summary>
	/// Locates the alias declaration for a type name (or the base name of a generic
	/// instantiation) using the same namespace-priority rules as type resolution:
	/// current namespace, then global/exact, then imported `using` namespaces.
	/// Returns null when the name is not an alias.
	/// </summary>
	private (string Key, TypeAliasDeclarationSyntax Decl)? TryResolveAliasName(string name, out List<string>? typeArgs)
	{
		typeArgs = null;

		var openBracket = name.IndexOf('<');
		var isGeneric = openBracket >= 0;
		var baseName = isGeneric ? name[..openBracket] : name;

		if (isGeneric)
		{
			var argsPart = name.Substring(openBracket + 1, name.Length - openBracket - 2);
			if (!TrySplitTypeArguments(argsPart, out var splitArguments))
				return null;

			typeArgs = splitArguments;
		}

		var resolution = CurrentResolution;
		var names = new List<string>();

		if (resolution.Namespace is not null)
		{
			names.Add(GetMangledName(baseName, resolution.Namespace));
		}

		names.Add(baseName);
		names.AddRange(resolution.Imports.Select(namespaceName => GetMangledName(baseName, namespaceName)));
		var localSpelling = resolution.Namespace is null ? null : GetMangledName(baseName, resolution.Namespace);
		var importedSpellings = resolution.Imports
			.Select(namespaceName => GetMangledName(baseName, namespaceName))
			.ToArray();
		var spellings = new List<string>();

		if (localSpelling is not null)
		{
			spellings.Add(localSpelling);
		}

		spellings.Add(baseName);
		spellings.AddRange(importedSpellings);

		foreach (var spelling in spellings.Distinct(StringComparer.Ordinal))
		{
			AliasDeclarationFact? fact = null;

			if (TypeAliases.TryGetValue(spelling, out var declaration))
			{
				var rhs = declaration.Type;
				var parameters = string.Concat(declaration.GenericParameters.Select(parameter =>
					parameter.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + parameter));
				fact = new AliasDeclarationFact(rhs, parameters, declaration.Visibility);
			}

			SemanticQueries.SetBindingInput(new QueryInput<AliasDeclarationFact?>("lookup.alias.bucket:" + spelling), fact);
		}

		var key = new AliasLookupKey(localSpelling, baseName, new OrderedLookupNames(importedSpellings), resolution.Key);
		var selected = SemanticQueries.Get(_aliasLookup, key);

		return selected is not null ? (selected, TypeAliases[selected]) : null;
	}

	/// <summary>
	/// Captures the target spelling, parameter list, and visibility of one alias declaration.
	/// </summary>
	private sealed record AliasDeclarationFact(string Target, string Parameters, Visibility Visibility);

	/// <summary>
	/// Identifies a type alias lookup by local, global, and imported spellings.
	/// </summary>
	private sealed record AliasLookupKey(string? Local, string Global, OrderedLookupNames Imports, string Environment);

	private static readonly QueryDefinition<AliasLookupKey, string?> _aliasLookup = new("lookup.type.alias", EvaluateAliasLookup, revisionIndependent: true);

	/// <summary>
	/// Reads declaration buckets by the same priority groups as nominal type lookup. Local and
	/// global aliases shadow imports; two imported aliases at the same priority are ambiguous and
	/// are never selected by using or file order. Empty buckets remain real query inputs.
	/// </summary>
	private static string? EvaluateAliasLookup(QueryContext query, AliasLookupKey environment)
	{
		if (environment.Local is { } local)
		{
			var bucket = query.Read(new QueryInput<AliasDeclarationFact?>("lookup.alias.bucket:" + local));
			if (bucket is not null)
				return local;
		}

		var globalBucket = query.Read(new QueryInput<AliasDeclarationFact?>("lookup.alias.bucket:" + environment.Global));
		if (globalBucket is not null)
			return environment.Global;

		string? selected = null;
		var count = 0;

		foreach (var spelling in environment.Imports.Names)
		{
			var bucket = query.Read(new QueryInput<AliasDeclarationFact?>("lookup.alias.bucket:" + spelling));
			if (bucket is null)
				continue;

			count++;
			selected = spelling;
		}

		return count == 1 ? selected : null;
	}

	/// <summary>
	/// An immutable, order-sensitive list of lookup spellings used as a query key.
	/// </summary>
	internal sealed class OrderedLookupNames(IEnumerable<string> names) : IEquatable<OrderedLookupNames>
	{
		public IReadOnlyList<string> Names { get; } = Array.AsReadOnly(names.ToArray());

		/// <summary>
		/// Checks ordered spelling equality.
		/// </summary>
		public bool Equals(OrderedLookupNames? other)
		{
			if (other is null)
				return false;

			return Names.SequenceEqual(other.Names, StringComparer.Ordinal);
		}

		/// <summary>
		/// Checks whether the other object is an equal ordered spelling list.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not OrderedLookupNames other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Computes an order-sensitive hash code over the spellings.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();

			foreach (var name in Names)
			{
				hash.Add(name, StringComparer.Ordinal);
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Checks an alias using its dependent arguments, without inventing a concrete int
	/// specialization to validate a generic declaration.
	/// </summary>
	public TypeSymbol? ResolveAliasForValidation(string mangledName, TypeAliasDeclarationSyntax decl)
	{
		if (decl.GenericParameters.Count == 0)
			return ResolveType(mangledName);

		var owner = GetGenericOwner(decl);
		var arguments = decl.GenericParameters
			.Select((parameter, ordinal) => (TypeSymbol)new TypeParameterSymbol(parameter, TypeIdentity.Parameter(owner, ordinal)))
			.ToList();
		var substitution = CreateGenericSubstitution(decl, decl.GenericParameters, arguments);

		return ResolveType($"{mangledName}<{string.Join(", ", decl.GenericParameters)}>", substitution);
	}

	/// <summary>
	/// Updates the canonical type cache for a name. Used when a placeholder
	/// symbol registered for forward/self reference is replaced by its fully
	/// built symbol, so later resolution does not serve a stale placeholder.
	/// </summary>
	public void ReplaceTypeInCache(string name, TypeSymbol symbol)
	{
		_typeCache.Clear();
		_typeCache[TypeCacheKey(name)] = symbol;
	}

	/// <summary>
	/// Drops the flyweight cache entries for a bare type name and its namespaced (mangled)
	/// forms. Called when a declaration registers under a name that may collide with a
	/// previously cached â€” possibly imported â€” resolution (e.g. a user's global
	/// `union Result&lt;T&gt;` shadowing the stdlib `System.Result&lt;T,E&gt;` that was cached
	/// via a `using` lookup). Without invalidation, the stale cache serves the shadowed
	/// symbol and the local declaration can never be resolved.
	/// </summary>
	public void InvalidateTypeCache(string name)
	{
		// A spelling change can invalidate a compound or alias resolution in any lexical context.
		_typeCache.Clear();
	}

	/// <summary>
	/// Scope-local construction cache key. Nominal lookup is handled by the query runtime.
	/// </summary>
	private (CompilationUnitSyntax? Unit, string? Namespace, GenericParameterScope? Scope, string Name) TypeCacheKey(string name)
	{
		var environment = CurrentResolution;

		return (environment.DeclaringUnit, environment.Namespace, GenericParameterScopes.TryPeek(out var scope) ? scope : null, name);
	}

	/// <summary>
	/// Checks whether an imported template unit has its source stripped.
	/// </summary>
	private bool IsSourceStrippedImportedTemplate(CompilationUnitSyntax? originalUnit)
	{
		if (originalUnit is null)
			return false;

		if (!ExternalPackageUnits.Contains(originalUnit))
			return false;

		return string.IsNullOrWhiteSpace(originalUnit.Context.Source);
	}

	/// <summary>
	/// Instantiates a generic struct template for concrete arguments and registers the placeholder
	/// before resolving fields so recursive self-references can terminate.
	/// </summary>
	private StructTypeSymbol InstantiateGenericStruct(StructDeclarationSyntax templateDecl, string templateMangledName, List<TypeSymbol> typeArgs)
	{
		var identity = TypeIdentity.Constructed(StructTypes[templateMangledName].Identity, typeArgs);
		if (_constructedTypes.TryGetValue(identity, out var existing))
			return (StructTypeSymbol)existing;

		var instName = $"{templateMangledName}<{string.Join(", ", typeArgs.Select(argument => argument.Name))}>";

		// Restore the template's original namespace and file context through an isolated scope.
		var originalUnit = SymbolUnits.TryGetValue(templateMangledName, out var declaringUnit) ? declaringUnit : null;
		using var resolution = EnterResolutionEnvironment(originalUnit);

		if (IsSourceStrippedImportedTemplate(originalUnit))
		{
			var message = $"Imported generic struct '{templateDecl.Name}' has no source template body. Rebuild the package with its generic template source.";
			Diagnostics.Report(FileContexts[CurrentUnit!], templateDecl.Span, message, DiagnosticIds.ImportedGenericTemplateBodyUnavailable);
			var missing = new StructTypeSymbol(instName, Array.Empty<StructFieldSymbol>(), identity: identity)
			{
				GenericTypeArguments = Array.AsReadOnly(typeArgs.ToArray()),
				Visibility = templateDecl.Visibility,
				IsDeclaredError = StructTypes[templateMangledName].IsDeclaredError
			};
			missing.MarkLayoutIncomplete();
			StructTypes[instName] = missing;
			_constructedTypes.Add(identity, missing);

			return missing;
		}

		// Map placeholders to concrete type arguments (e.g., T -> int)
		var substitutionMap = new Dictionary<string, TypeSymbol>();

		for (var i = 0; i < templateDecl.GenericParameters.Count; i++)
		{
			substitutionMap[templateDecl.GenericParameters[i]] = typeArgs[i];
		}

		var substitution = CreateGenericSubstitution(templateDecl, templateDecl.GenericParameters, typeArgs);
		ValidateGenericConstraints(templateDecl.GenericParameters, templateDecl.GenericParameterConstraints, typeArgs, substitution, originalUnit, templateDecl.Span);

		var fields = new List<StructFieldSymbol>();

		// Compute effective visibility: min(Template.Visibility, TypeArgs.Visibility)
		var effectiveVisibility = templateDecl.Visibility;

		foreach (var arg in typeArgs)
		{
			var argVis = GetSymbolVisibility(arg);
			if (argVis < effectiveVisibility)
			{
				effectiveVisibility = argVis;
			}
		}

		var isStrictMut = templateDecl.Attributes.Any(attribute => NormalizeAttributeName(attribute.Name) == "StrictMutability");
		var isSequential = templateDecl.Attributes.Any(attribute => NormalizeAttributeName(attribute.Name) == "SequentialLayout");

		// CRITICAL: Register a placeholder in the cache BEFORE resolving fields to break
		// infinite recursion for self-referential generic structs (e.g. LinkedListNode<T>
		// with a field of type Option<refvar LinkedListNode<T>>, whose instantiation
		// re-enters this method for the same type argument while still in progress).
		var instantiatedType = new StructTypeSymbol(instName, Array.Empty<StructFieldSymbol>(), identity: identity)
		{
			GenericTypeArguments = Array.AsReadOnly(typeArgs.ToArray()),
			Visibility = effectiveVisibility,
			IsStrictMutability = isStrictMut,
			IsDeclaredError = StructTypes[templateMangledName].IsDeclaredError,
			IsSequentialLayout = isSequential
		};
		instantiatedType.MarkLayoutIncomplete();
		StructTypes[instName] = instantiatedType;
		_constructedTypes.Add(identity, instantiatedType);

		foreach (var field in templateDecl.Fields)
		{
			var fieldType = ResolveType(field.Type, substitution);
			if (fieldType is null)
			{
				// The template's field declaration owns this failure. Do not re-report it
				// at every instantiation and do not fabricate a concrete field layout.
				if (!TryFindInvalidAggregateMember(templateMangledName, field.Name, isUnion: false, out _))
				{
					var currentFileContext = FileContexts[CurrentUnit!];
					var message = $"Could not resolve field type '{QuerySubstitutedSignature(field.Type, substitutionMap)}' during generic instantiation of '{instName}'";
					Diagnostics.Report(currentFileContext, field.Span, message, DiagnosticIds.CouldNotResolveFieldTypeDuringGenericInstantiationOf);
					RegisterInvalidAggregateMember(
						instName,
						field.Name,
						field,
						DiagnosticIds.CouldNotResolveFieldTypeDuringGenericInstantiationOf,
						isUnion: false);
				}

				continue;
			}

			fields.Add(new StructFieldSymbol(field.Name, fieldType) { Visibility = field.Visibility });
		}

		instantiatedType.PopulateFields(fields);

		resolution.Dispose();
		MonomorphizeExtensionsForType(instantiatedType, typeArgs, templateMangledName, StructTypes[templateMangledName].Identity);

		return instantiatedType;
	}

	/// <summary>
	/// Instantiates a generic delegate template (e.g. Predicate&lt;T&gt; with T = int).
	/// Performs Â§3.2 provenance-independent re-validation on the instantiated return type
	/// and erases aliases before caching. Mirror of InstantiateGenericStruct.
	/// </summary>
	private DelegateTypeSymbol? InstantiateGenericDelegate(DelegateDeclarationSyntax templateDecl, string templateMangledName, List<TypeSymbol> typeArgs)
	{
		var identity = TypeIdentity.Constructed(DelegateTypes[templateMangledName].Identity, typeArgs);
		if (_constructedTypes.TryGetValue(identity, out var existing))
			return (DelegateTypeSymbol)existing;

		var instName = $"{templateMangledName}<{string.Join(", ", typeArgs.Select(argument => argument.Name))}>";

		var originalUnit = SymbolUnits.TryGetValue(templateMangledName, out var declaringUnit) ? declaringUnit : null;
		using var resolution = EnterResolutionEnvironment(originalUnit);

		var placeholder = new DelegateTypeSymbol(
			instName,
			TypeSymbol.Void,
			Array.Empty<ParameterSymbol>(),
			templateDecl.GenericParameters,
			typeArgs,
			templateDecl.IsNative,
			templateDecl.CallingConvention, identity)
		{
			Visibility = templateDecl.Visibility,
		};
		DelegateTypes[instName] = placeholder;
		_constructedTypes.Add(identity, placeholder);

		var substitution = CreateGenericSubstitution(templateDecl, templateDecl.GenericParameters, typeArgs);
		var returnType = ResolveType(templateDecl.ReturnType, substitution);
		if (returnType is null)
			return null;

		if (!DelegateTypeHelpers.IsProvenanceIndependentReturn(returnType))
		{
			var currentFileContext = FileContexts[CurrentUnit!];
			var message = $"Invalid delegate return type '{returnType.Name}': the instantiated delegate '{instName}' returns a provenance-bearing type (Â§3.2).";
			Diagnostics.Report(currentFileContext, templateDecl.ReturnTypeSpan, message, DiagnosticIds.DelegateReturnGenericInstantiation);
		}

		var parameters = new List<ParameterSymbol>();

		foreach (var parameterSyntax in templateDecl.Parameters)
		{
			var paramType = ResolveType(parameterSyntax.Type, substitution);
			if (paramType is null)
				return null;

			parameters.Add(new ParameterSymbol(parameterSyntax.Name, paramType));
		}

		placeholder.CompleteSignature(returnType, parameters);

		return placeholder;
	}

	/// <summary>
	/// Substitutes a signature spelling using the current ordered argument names.
	/// Only immutable textual evidence is reusable; binding the resulting spelling
	/// to a concrete type remains the responsibility of the current universe.
	/// </summary>
	internal string QuerySubstitutedSignature(string typeName, IReadOnlyDictionary<string, TypeSymbol> substitutionMap, bool matchConstructedTokens = false)
	{
		if (substitutionMap.Count == 0)
			return typeName;

		var arguments = new OrderedLookupNames(
			substitutionMap.SelectMany(pair => new[] { pair.Key, pair.Value.Name }));
		var key = new SignatureSubstitutionKey(typeName, arguments, matchConstructedTokens);

		return SemanticQueries.Get(SignatureSubstitution, key);
	}

	/// <summary>
	/// Produces one immutable substituted signature plan. Exact argument references
	/// retain their substitution slot, rather than being resolved again by display name.
	/// The plan contains no types or declaration handles and is safe across revisions.
	/// </summary>
	internal CallableSignaturePlan QueryCallableSignature(string returnType, IEnumerable<string> parameters, IReadOnlyDictionary<string, TypeSymbol> substitutions)
	{
		var arguments = new OrderedLookupNames(
			substitutions.SelectMany(pair => new[] { pair.Key, pair.Value.Name }));
		var key = new CallableSignatureKey(returnType, new OrderedLookupNames(parameters), arguments);

		return SemanticQueries.Get(_callableSignature, key);
	}

	/// <summary>
	/// Describes one substituted signature type and its optional reference wrapper.
	/// </summary>
	internal sealed record SignatureTypePlan(string Text, string? Argument, bool IsReference, bool IsMutable, SignatureTypePlan? Referent);

	/// <summary>
	/// Describes a substituted callable return and parameter signature.
	/// </summary>
	internal sealed record CallableSignaturePlan(SignatureTypePlan Return, IReadOnlyList<SignatureTypePlan> Parameters);

	/// <summary>
	/// Identifies a callable signature query by return, parameters, and argument names.
	/// </summary>
	private sealed record CallableSignatureKey(string Return, OrderedLookupNames Parameters, OrderedLookupNames Arguments);

	/// <summary>
	/// Identifies a signature type query by spelling text and argument names.
	/// </summary>
	private sealed record SignatureTypeKey(string Text, OrderedLookupNames Arguments);

	private static readonly QueryDefinition<SignatureTypeKey, SignatureTypePlan> _signatureType = new("signature.type.plan", EvaluateSignatureType, revisionIndependent: true);

	/// <summary>
	/// Evaluates one substituted signature type, preserving explicit reference kinds.
	/// </summary>
	private static SignatureTypePlan EvaluateSignatureType(QueryContext query, SignatureTypeKey key)
	{
		var arguments = key.Arguments.Names;

		for (var index = 0; index < arguments.Count; index += 2)
		{
			if (arguments[index] == key.Text)
			{
				return new SignatureTypePlan(
					arguments[index + 1],
					arguments[index],
					false,
					false,
					null);
			}
		}

		// Unwrap the written reference before substitution. An exact generic
		// referent must retain its argument slot rather than resolve a spelling
		// again in the defining namespace.
		var mutable = key.Text.StartsWith("refvar ", StringComparison.Ordinal);
		if (mutable || key.Text.StartsWith("ref ", StringComparison.Ordinal))
		{
			var prefixLength = mutable ? 7 : 4;
			var referent = query.Require(_signatureType, new SignatureTypeKey(key.Text[prefixLength..], key.Arguments));

			return new SignatureTypePlan(key.Text[..prefixLength] + referent.Text, null, true, mutable, referent);
		}

		var text = query.Require(SignatureSubstitution, new SignatureSubstitutionKey(key.Text, key.Arguments, true));

		return new SignatureTypePlan(text, null, false, false, null);
	}

	private static readonly QueryDefinition<CallableSignatureKey, CallableSignaturePlan> _callableSignature = new("specialization.signature", EvaluateCallableSignature, revisionIndependent: true);

	/// <summary>
	/// Evaluates a callable signature by planning its return type and each parameter type.
	/// </summary>
	private static CallableSignaturePlan EvaluateCallableSignature(QueryContext query, CallableSignatureKey key)
	{
		var returnPlan = query.Require(_signatureType, new SignatureTypeKey(key.Return, key.Arguments));
		var parameters = new List<SignatureTypePlan>(key.Parameters.Names.Count);

		foreach (var parameter in key.Parameters.Names)
		{
			parameters.Add(query.Require(_signatureType, new SignatureTypeKey(parameter, key.Arguments)));
		}

		return new CallableSignaturePlan(returnPlan, parameters.AsReadOnly());
	}

	/// <summary>
	/// Identifies a signature substitution by text, arguments, and constructed-token matching.
	/// </summary>
	private sealed record SignatureSubstitutionKey(string Text, OrderedLookupNames Arguments, bool MatchConstructedTokens);

	private static readonly QueryDefinition<SignatureSubstitutionKey, string> SignatureSubstitution = new("signature.substitution", EvaluateSignatureSubstitution, revisionIndependent: true);

	/// <summary>
	/// Substitutes parameter spellings in a textual signature while preserving exact reference forms.
	/// </summary>
	private static string EvaluateSignatureSubstitution(QueryContext query, SignatureSubstitutionKey key)
	{
		var result = key.Text;
		var arguments = key.Arguments.Names;

		for (var index = 0; index < arguments.Count; index += 2)
		{
			query.CheckCancellation();
			var parameter = arguments[index];
			var argument = arguments[index + 1];

			if (key.MatchConstructedTokens && parameter.Contains('<'))
			{
				result = result.Replace(parameter, argument);
			}
			else
			{
				result = Regex.Replace(result, $@"\b{Regex.Escape(parameter)}\b", argument);
			}
		}

		return result;
	}

	/// <summary>
	/// Publishes only a concrete interface specialization to the conformance registry.
	/// Open applications share the key domain but remain semantic-only descriptors.
	/// </summary>
	private InterfaceTypeSymbol InstantiateGenericInterface(InterfaceTypeSymbol definition, InterfaceDeclarationSyntax declaration, IReadOnlyList<TypeSymbol> arguments)
	{
		var identity = TypeIdentity.Constructed(definition.Identity, arguments);
		if (_constructedTypes.TryGetValue(identity, out var existing))
			return (InterfaceTypeSymbol)existing;

		var name = $"{definition.Name}<{string.Join(", ", arguments.Select(argument => argument.Name))}>";
		var instantiated = new InterfaceTypeSymbol(name, declaration, arguments, definition.Name, identity)
		{
			Visibility = definition.Visibility
		};
		InterfaceTypes[name] = instantiated;
		_constructedTypes.Add(identity, instantiated);

		return instantiated;
	}

	/// <summary>
	/// Returns the declaration attached to an interface or its registered template declaration.
	/// </summary>
	private InterfaceDeclarationSyntax? GetInterfaceDeclaration(InterfaceTypeSymbol iface)
	{
		return iface.Declaration ?? (InterfaceTemplates.TryGetValue(iface.TemplateName, out var declaration) ? declaration : null);
	}

	/// <summary>
	/// Binds the interface's own parameter slots to its actual ordered arguments,
	/// retaining dependent identities for an open definition. Self is supplied only
	/// when checking the requires-clause against a concrete owner.
	/// </summary>
	private GenericSubstitution BindInterfaceArguments(InterfaceTypeSymbol iface, InterfaceDeclarationSyntax declaration, TypeSymbol? subject = null)
	{
		var arguments = declaration.GenericParameters
			.Select((name, ordinal) =>
				ordinal < iface.TypeArguments.Count
					? iface.TypeArguments[ordinal]
					: new TypeParameterSymbol(name, TypeIdentity.Parameter(GetGenericOwner(declaration), ordinal)))
			.ToArray();

		return subject is null
			? CreateGenericSubstitution(declaration, declaration.GenericParameters, arguments)
			: CreateGenericSubstitution(declaration, [.. declaration.GenericParameters, "Self"], [.. arguments, subject]);
	}

	/// <summary>
	/// Resolves a written type name inside an explicit declaring unit environment.
	/// </summary>
	internal TypeSymbol? ResolveDeclaredTypeInUnit(string typeName, CompilationUnitSyntax? unit, GenericSubstitution? substitution = null)
	{
		using var resolution = unit is null ? null : EnterResolutionEnvironment(unit);

		return ResolveType(typeName, substitution);
	}

	/// <summary>
	/// Effective required members of a closed interface. Interface bases are resolved through the
	/// closed specialization's own arguments, so a base such as <c>IPair&lt;B,A&gt;</c> receives the
	/// child's arguments in the declared order rather than the child's positional order.
	/// </summary>
	public IReadOnlyList<InterfaceMethodDeclarationSyntax> GetEffectiveInterfaceMembers(InterfaceTypeSymbol iface)
	{
		if (iface.OpenApplication is null)
		{
			if (InterfaceEffectiveMembers.TryGetValue(iface.Identity, out var cached))
				return cached;
		}

		var result = BindEffectiveInterfaceMembers(iface, iface)
			.Select(member => member.Syntax)
			.ToArray();

		if (iface.OpenApplication is null)
		{
			InterfaceEffectiveMembers[iface.Identity] = result;
		}

		return result;
	}

	/// <summary>
	/// Holds one bound interface requirement with its resolved return and parameter types.
	/// </summary>
	private sealed record BoundInterfaceMember(InterfaceMethodDeclarationSyntax Syntax, TypeSymbol? ReturnType, IReadOnlyList<TypeSymbol?> Parameters)
	{
		/// <summary>
		/// Missing types cannot prove conformance, even if the source spellings agree.
		/// </summary>
		public bool Matches(BoundInterfaceMember other)
		{
			if (Syntax.Name != other.Syntax.Name)
				return false;

			if (ReturnType is null || other.ReturnType is null)
				return false;

			if (!ReturnType.Identity.Equals(other.ReturnType.Identity))
				return false;

			if (Parameters.Count != other.Parameters.Count)
				return false;

			return Parameters
				.Zip(other.Parameters)
				.All(HasMatchingParameterIdentity);
		}

		/// <summary>
		/// Checks that both sides of a parameter pair are bound and have equal identities.
		/// </summary>
		private static bool HasMatchingParameterIdentity((TypeSymbol? First, TypeSymbol? Second) pair)
		{
			if (pair.First is null || pair.Second is null)
				return false;

			return pair.First.Identity.Equals(pair.Second.Identity);
		}
	}

	/// <summary>
	/// Binds each requirement in its declaring unit before combining inherited
	/// signatures. The rendered syntax is a presentation projection of these types.
	/// </summary>
	private BoundInterfaceMember BindInterfaceMember(InterfaceMethodDeclarationSyntax member, CompilationUnitSyntax? unit, GenericSubstitution? substitution)
	{
		var returnType = ResolveDeclaredTypeInUnit(member.ReturnType, unit, substitution);
		var parameters = member.Parameters
			.Select(parameter => ResolveDeclaredTypeInUnit(parameter.Type, unit, substitution))
			.ToArray();
		var parameterSyntaxes = member.Parameters
			.Select((parameter, index) => new ParameterSyntax(
				parameter.Span,
				parameters[index]?.Name ?? parameter.Type,
				parameter.Name))
			.ToList();
		var syntax = new InterfaceMethodDeclarationSyntax(
			member.Span,
			returnType?.Name ?? member.ReturnType,
			member.Name,
			parameterSyntaxes);

		return new BoundInterfaceMember(syntax, returnType, parameters);
	}

	/// <summary>
	/// Uses the same effective-member traversal for conformance and presentation.
	/// Protocol base requirements retain the concrete conformer for Self binding.
	/// </summary>
	private IReadOnlyList<BoundInterfaceMember> BindEffectiveInterfaceMembers(InterfaceTypeSymbol iface, TypeSymbol subject)
	{
		var isFirstVisit = _interfaceMemberCycles.Add(iface.Identity);
		if (!isFirstVisit)
			return [];

		try
		{
			var declaration = GetInterfaceDeclaration(iface);
			if (declaration is null)
				return [];

			var substitution = BindInterfaceArguments(iface, declaration);
			var unit = SymbolUnits.TryGetValue(iface.TemplateName, out var declaredUnit) ? declaredUnit : CurrentUnit;
			var result = new List<BoundInterfaceMember>();

			foreach (var baseName in declaration.Bases)
			{
				var baseType = ResolveDeclaredTypeInUnit(baseName, unit, substitution);
				if (baseType is InterfaceTypeSymbol baseIface)
				{
					result.AddRange(BindEffectiveInterfaceMembers(baseIface, subject));
				}
				else if (baseType is ProtocolTypeSymbol baseProtocol)
				{
					foreach (var member in baseProtocol.Members)
					{
						var bound = BindProtocolRequirement(baseProtocol, member, subject, out var protocolUnit);
						var syntax = new InterfaceMethodDeclarationSyntax(member.Span, member.ReturnType, member.Name, member.Parameters);
						result.Add(BindInterfaceMember(syntax, protocolUnit, bound));
					}
				}
			}

			var own = declaration.Members
				.Select(member => BindInterfaceMember(member, unit, substitution))
				.ToArray();

			// <summary>
			// Checks whether one of the interface's own members overrides an inherited requirement.
			// </summary>
			bool IsOverriddenByOwn(BoundInterfaceMember inherited)
			{
				return own.Any(owned => owned.Matches(inherited));
			}

			result.RemoveAll(IsOverriddenByOwn);
			result.AddRange(own);

			return result;
		}
		finally
		{
			_interfaceMemberCycles.Remove(iface.Identity);
		}
	}

	/// <summary>
	/// Canonical required signatures used for conformance member checking.
	/// </summary>
	public IReadOnlyList<(string Name, string ReturnType, string Params)> GetRequiredInterfaceSignatures(InterfaceTypeSymbol iface)
	{
		// <summary>
		// Projects one interface requirement into its normalized signature triple.
		// </summary>
		(string Name, string ReturnType, string Params) ProjectSignature(InterfaceMethodDeclarationSyntax member)
		{
			var parameters = string.Join(",", member.Parameters.Select(parameter => parameter.Type));

			return (
				member.Name,
				NormalizeGenericName(member.ReturnType),
				NormalizeGenericName(parameters));
		}

		return GetEffectiveInterfaceMembers(iface)
			.Select(ProjectSignature)
			.ToList();
	}

	/// <summary>
	/// All transitive closed interface ancestors, using the specialization's own bindings.
	/// </summary>
	private HashSet<TypeIdentity> GetInterfaceAncestors(InterfaceTypeSymbol iface)
	{
		var result = new HashSet<TypeIdentity>();
		CollectInterfaceAncestors(iface, result);

		return result;
	}

	/// <summary>
	/// Collects every transitive closed interface ancestor into the supplied set.
	/// </summary>
	private void CollectInterfaceAncestors(InterfaceTypeSymbol iface, HashSet<TypeIdentity> result)
	{
		var isFirstVisit = _interfaceAncestorCycles.Add(iface.Identity);
		if (!isFirstVisit)
			return;

		var decl = GetInterfaceDeclaration(iface);
		if (decl is not null)
		{
			var boundArguments = BindInterfaceArguments(iface, decl);
			var unit = SymbolUnits.TryGetValue(iface.TemplateName, out var declaredUnit) ? declaredUnit : CurrentUnit;

			foreach (var baseName in decl.Bases)
			{
				var baseType = ResolveDeclaredTypeInUnit(baseName, unit, boundArguments);
				if (baseType is not InterfaceTypeSymbol baseIface)
					continue;

				var isNewAncestor = result.Add(baseIface.Identity);
				if (isNewAncestor)
				{
					CollectInterfaceAncestors(baseIface, result);
				}
			}
		}

		_interfaceAncestorCycles.Remove(iface.Identity);
	}

	/// <summary>
	/// Builds the owner and interface identity pair used as a conformance key.
	/// </summary>
	private static (TypeIdentity Owner, TypeIdentity Interface) ConformanceKey(TypeSymbol owner, InterfaceTypeSymbol iface)
	{
		return (owner.Identity, iface.Identity);
	}

	/// <summary>
	/// Validates the members declared by an extension and stages its conformance. Evidence is
	/// published only after every staged requires-clause has been proved, which makes extension
	/// declaration order irrelevant and keeps failed conformances out of the global table.
	/// </summary>
	public void QueueInterfaceConformance(
		TypeSymbol owner,
		InterfaceTypeSymbol iface,
		ExtensionDeclarationSyntax extDecl,
		CompilationUnitSyntax? unit,
		GenericSubstitution? ownerSubstitution)
	{
		var key = ConformanceKey(owner, iface);
		if (_publishedInterfaceConformanceKeys.Contains(key))
			return;

		if (_pendingInterfaceConformanceKeys.Contains(key))
			return;

		var substitution = ownerSubstitution ?? CreateEmptyGenericSubstitution(extDecl);
		var provided = extDecl.Methods
			.Where(method => !method.IsAssociated && method.GenericParameters.Count == 0)
			.Select(method => BindInterfaceMember(
				new InterfaceMethodDeclarationSyntax(method.Span, method.ReturnType, method.Name, method.Parameters),
				unit,
				substitution))
			.ToArray();

		// <summary>
		// Checks whether a required interface member is missing from the provided extension members.
		// </summary>
		bool IsMissingRequirement(BoundInterfaceMember requirement)
		{
			return !provided.Any(requirement.Matches);
		}

		var missing = BindEffectiveInterfaceMembers(iface, owner).FirstOrDefault(IsMissingRequirement);
		if (missing is not null)
		{
			var member = missing.Syntax;
			var returnType = NormalizeGenericName(member.ReturnType);
			var parameters = NormalizeGenericName(string.Join(",", member.Parameters.Select(parameter => parameter.Type)));
			var fileContext = GetFileContext(unit);
			var message = $"Type '{owner.Name}' does not implement member '{returnType} {member.Name}({parameters})' required by interface '{iface.Name}'.";
			Diagnostics.Report(fileContext, extDecl.Span, message, DiagnosticIds.ConformanceMissingMember);

			return;
		}

		_pendingInterfaceConformanceKeys.Add(key);
		RegisterInterfaceConformanceExtension(owner, iface, extDecl, unit, ownerSubstitution);
		_pendingInterfaceConformances.Add(new PendingInterfaceConformance(owner, iface, extDecl, unit, ownerSubstitution));
	}

	/// <summary>
	/// Resolves staged requires-clauses and publishes all conformance evidence that is now proved.
	/// </summary>
	public void PublishPendingInterfaceConformances()
	{
		while (_pendingInterfaceConformances.Count > 0)
		{
			var progressed = false;

			for (var i = _pendingInterfaceConformances.Count - 1; i >= 0; i--)
			{
				var pending = _pendingInterfaceConformances[i];
				if (!InterfaceRequiresSatisfied(pending))
					continue;

				PublishInterfaceConformance(pending.Owner, pending.Interface);
				_pendingInterfaceConformances.RemoveAt(i);
				progressed = true;
			}

			if (!progressed)
			{
				foreach (var pending in _pendingInterfaceConformances)
				{
					ReportInterfaceRequiresFailure(pending);
				}

				return;
			}
		}
	}

	/// <summary>
	/// Checks whether a staged conformance's requires-clause is now proved.
	/// </summary>
	private bool InterfaceRequiresSatisfied(PendingInterfaceConformance pending)
	{
		var decl = GetInterfaceDeclaration(pending.Interface);
		if (decl?.Constraint is null)
			return true;

		// The requires clause belongs to the interface's scope, not the owner's.
		// Identically named owner and interface parameters can bind different types.
		var substitution = BindInterfaceArguments(pending.Interface, decl, pending.Owner);
		var unit = SymbolUnits.TryGetValue(pending.Interface.TemplateName, out var declaredUnit) ? declaredUnit : pending.Unit;
		var contract = ResolveDeclaredTypeInUnit(decl.Constraint, unit, substitution);

		return contract switch
		{
			InterfaceTypeSymbol requiredInterface => HasInterfaceConformance(pending.Owner, requiredInterface),
			// A generic structural requirement is a capability proof, not a direct
			// protocol dispatch slot. Preserve legacy non-generic requires semantics;
			// constructed requirements must check substituted signatures without width-lock.
			ProtocolTypeSymbol requiredProtocol when requiredProtocol.GenericTypeArguments is not null
				=> SatisfiesConstraintConformance(pending.Owner, requiredProtocol, pending.Unit),
			ProtocolTypeSymbol requiredProtocol when requiredProtocol.GenericParameters.Count == 0
				=> TypeSatisfiesContract(pending.Owner, requiredProtocol),
			_ => false
		};
	}

	/// <summary>
	/// Reports a staged conformance whose requires-clause never became provable.
	/// </summary>
	private void ReportInterfaceRequiresFailure(PendingInterfaceConformance pending)
	{
		var decl = GetInterfaceDeclaration(pending.Interface);
		var constraintText = decl?.Constraint is null ? "" : decl.Constraint;

		if (decl?.Constraint is not null)
		{
			var substitution = BindInterfaceArguments(pending.Interface, decl, pending.Owner);
			var interfaceUnit = SymbolUnits.TryGetValue(pending.Interface.TemplateName, out var declaredUnit) ? declaredUnit : pending.Unit;
			constraintText = ResolveDeclaredTypeInUnit(decl.Constraint, interfaceUnit, substitution)?.Name ?? constraintText;
		}

		var fileContext = GetFileContext(pending.Unit);
		var message = $"Type '{pending.Owner.Name}' does not satisfy the requires-clause '{constraintText}' of interface '{pending.Interface.Name}'.";
		Diagnostics.Report(fileContext, pending.Extension.Span, message, DiagnosticIds.TypeDoesNotSatisfyTheRequiresClauseOfInterfaceItDoesNotConfo);
	}

	/// <summary>
	/// Publishes one proved interface conformance and its transitive ancestors for the owner.
	/// </summary>
	private void PublishInterfaceConformance(TypeSymbol owner, InterfaceTypeSymbol iface)
	{
		var key = ConformanceKey(owner, iface);
		var isFirstPublish = _publishedInterfaceConformanceKeys.Add(key);
		if (!isFirstPublish)
			return;

		var interfaces = _conformance.GetValueOrDefault(owner.Identity, ImmutableHashSet<TypeIdentity>.Empty);
		interfaces = interfaces.Add(iface.Identity).Union(GetInterfaceAncestors(iface));
		_conformance[owner.Identity] = interfaces;
		SemanticQueries.SetBindingInput(ConformanceInput(_conformanceScope, owner.Identity), interfaces);
	}

	/// <summary>
	/// Removes spaces from a type spelling so generic names compare consistently.
	/// </summary>
	public string NormalizeGenericName(string name)
	{
		// Remove all whitespace to ensure "Point<int>" matches "Point< int >"
		return name.Replace(" ", "").Trim();
	}

	/// <summary>
	/// Generates a unique name for an overloaded function based on its parameter types.
	/// </summary>
	public string GetOverloadedMangledName(string baseName, IReadOnlyList<TypeSymbol> parameterTypes)
	{
		if (baseName == "main" || baseName == "Main")
			return "main";

		var signature = string.Join("_", parameterTypes.Select(parameterType => NormalizeTypeNameForMangling(parameterType?.Name ?? "unknown")));

		return string.IsNullOrEmpty(signature) ? $"{baseName}_void" : $"{baseName}_{signature}";
	}

	/// <summary>
	/// Binds a materialized extension default in the member's own declaration environment
	/// under the structured substitution of the instantiated owner.
	/// </summary>
	private BoundDefaultArgument? BindGenericExtensionDefault(ParameterSyntax parameter, TypeSymbol parameterType, CompilationUnitSyntax? unit, GenericSubstitution substitution)
	{
		using var resolution = unit is null ? null : EnterResolutionEnvironment(unit);
		using var substitutionScope = EnterGenericSubstitution(substitution);

		return DefaultArgumentBinder.Bind(parameter, parameterType, this);
	}

	/// <summary>
	/// Encodes a type name into the stable mangled form used in overloaded callable names.
	/// </summary>
	private static string NormalizeTypeNameForMangling(string name)
	{
		return name.Replace("<", "_")
			.Replace(">", "_")
			.Replace("[", "Arr")
			.Replace("]", "")
			.Replace(" ", "")
			.Replace(",", "_")
			.Replace(".", "_")
			.Replace("*", "Ptr")
			.Replace("refvar", "refvar")
			.Replace("ref", "ref");
	}

	/// <summary>
	/// Materializes extension members and constructors for one closed generic owner instantiation.
	/// </summary>
	private void MonomorphizeExtensionsForType(TypeSymbol instantiatedType, List<TypeSymbol> typeArgs, string templateMangledName, TypeIdentity definitionIdentity)
	{
		if (!GenericExtensionTemplates.TryGetValue(definitionIdentity, out var templates))
			return;

		IReadOnlyList<string> genericParams;
		SyntaxNode ownerDeclaration;

		if (GenericStructTemplates.TryGetValue(templateMangledName, out var structTemplate))
		{
			genericParams = structTemplate.GenericParameters;
			ownerDeclaration = structTemplate;
		}
		else if (GenericUnionTemplates.TryGetValue(templateMangledName, out var unionTemplate))
		{
			genericParams = unionTemplate.GenericParameters;
			ownerDeclaration = unionTemplate;
		}
		else
		{
			return;
		}

		var ownerSubstitution = CreateGenericSubstitution(ownerDeclaration, genericParams, typeArgs);
		CompilationUnitSyntax? extensionResolutionUnit = null;

		// <summary>
		// Resolves one substituted type spelling in the current extension declaration unit.
		// </summary>
		TypeSymbol? ResolveSubstitutedType(string typeName)
		{
			return ResolveDeclaredTypeInUnit(typeName, extensionResolutionUnit, ownerSubstitution);
		}

		var cloner = new GenericSyntaxCloner();

		// <summary>
		// Clones a method or constructor body with the owner substitution applied.
		// </summary>
		BlockStatementSyntax CloneBlock(BlockStatementSyntax block)
		{
			return cloner.RewriteBlock(block);
		}

		// <summary>
		// Clones a default-value expression with the owner substitution applied.
		// </summary>
		ExpressionSyntax CloneExpression(ExpressionSyntax expression)
		{
			return cloner.RewriteExpression(expression);
		}

		foreach (var extDecl in templates)
		{
			// The extension declaration, not the generic owner, owns body lookup and diagnostics.
			// Using Result<T,E>'s declaration unit for a user-authored extension can make a
			// monomorphized body resolve against /base/Result.cvl instead of the caller's file.
			CompilationUnitSyntax? originalUnit;

			if (GenericExtensionTemplateUnits.TryGetValue(extDecl, out var extensionUnit))
			{
				originalUnit = extensionUnit;
			}
			else if (SymbolUnits.TryGetValue(templateMangledName, out var ownerUnit))
			{
				originalUnit = ownerUnit;
			}
			else
			{
				originalUnit = null;
			}

			extensionResolutionUnit = originalUnit;

			// An owner-constrained extension block only applies to owner instantiations whose
			// concrete type arguments satisfy its declared constraints. Skip the block entirely
			// so inapplicable members never enter the concrete overload table; the block remains
			// intact for instantiations that do satisfy it.
			var constraintsSatisfied = ExtensionConstraintsSatisfied(
				extDecl,
				genericParams,
				typeArgs,
				ownerSubstitution,
				originalUnit);
			if (!constraintsSatisfied)
				continue;

			// A generic owner conforms only for the closed interface produced by substituting
			// the owner's arguments into the extension's conformance clause.
			if (extDecl.ConformsTo is not null)
			{
				var conformsTo = ResolveSubstitutedType(extDecl.ConformsTo);
				if (conformsTo is InterfaceTypeSymbol closedInterface && closedInterface.IsClosed)
				{
					QueueInterfaceConformance(instantiatedType, closedInterface, extDecl, originalUnit, ownerSubstitution);
				}
			}

			// Monomorphize Methods & Destructors
			var methodCandidates = extDecl.Methods.Concat(
				extDecl.Destructors.Select(static destructor => destructor.ToFunctionDeclaration()));

			foreach (var method in methodCandidates)
			{
				var baseMangledName = $"{instantiatedType.Name}.{method.Name}";

				if (method.GenericParameters.Count > 0)
				{
					var templateKey = (instantiatedType.Identity, baseMangledName);
					if (!GenericExtensionMethodTemplates.TryGetValue(templateKey, out var methodTemplates))
					{
						methodTemplates = [];
						GenericExtensionMethodTemplates.Add(templateKey, methodTemplates);
					}

					if (originalUnit is not null && !_functionTemplateUnits.ContainsKey(method))
					{
						RegisterFunctionTemplateUnit(method, originalUnit);
					}

					methodTemplates.Add(new GenericExtensionMethodTemplate(method, instantiatedType, baseMangledName)
					{
						DeclaringUnit = originalUnit,
						OwnerSubstitution = ownerSubstitution
					});

					continue;
				}

				var returnType = ResolveSubstitutedType(method.ReturnType);
				if (returnType is null)
					continue;

				// Associated functions never receive a synthetic `this` receiver.
				var isAssociated = method.IsAssociated;

				var parameters = new List<ParameterSymbol>();
				var instParams = new List<ParameterSyntax>();

				if (!isAssociated)
				{
					parameters.Add(new ParameterSymbol("this", GetReferenceType(instantiatedType, false)));
				}

				foreach (var param in method.Parameters)
				{
					var paramType = ResolveSubstitutedType(param.Type);
					if (paramType is null)
					{
						if (originalUnit is not null)
						{
							var message = $"Cannot resolve type '{param.Type}'.";
							Diagnostics.Report(FileContexts[originalUnit], param.Span, message, DiagnosticIds.CannotResolveType);
						}

						break;
					}

					var defaultExpression = param.DefaultValue is null
						? null
						: CloneExpression(param.DefaultValue);
					var substitutedParam = new ParameterSyntax(
						param.Span,
						paramType.Name,
						param.Name,
						param.Attributes,
						defaultExpression);
					var boundDefault = BindGenericExtensionDefault(substitutedParam, paramType, extensionResolutionUnit, ownerSubstitution);
					parameters.Add(new ParameterSymbol(param.Name, paramType, boundDefault) { DeclarationSpan = param.Span });
					instParams.Add(substitutedParam);
				}

				if (instParams.Count != method.Parameters.Count)
					continue;

				var parameterTypes = parameters
					.Select(parameter => parameter.Type)
					.ToList();
				var overloadedName = GetOverloadedMangledName(baseMangledName, parameterTypes);

				var newSymbol = new FunctionSymbol(overloadedName, returnType, parameters)
				{
					SafetyTier = method.Modifier ?? SafetyTier.Safe,
					Visibility = method.Visibility,
					DeclaringUnit = originalUnit,
					CallableKind = isAssociated ? CallableKind.Associated : CallableKind.InstanceExtension
				};

				// Copy UnsafeBody and MustUse attributes to the monomorphized instance
				if (method.Attributes.Any(attribute => attribute.Name.Contains("UnsafeBody")))
				{
					newSymbol.IsUnsafeBody = true;
					// UnsafeBody promotes the safety tier to Unsafe.
					newSymbol.SafetyTier = SafetyTier.Unsafe;
				}

				if (method.Attributes.Any(attribute => attribute.Name.Contains("MustUse")))
				{
					newSymbol.IsMustUse = true;
				}

				Globals.Declare(newSymbol);

				var overloadTable = isAssociated ? AssociatedFunctions : OverloadedFunctions;
				if (!overloadTable.TryGetValue(baseMangledName, out var candidates))
				{
					candidates = [];
					overloadTable[baseMangledName] = candidates;
				}

				candidates.Add(newSymbol);

				if (originalUnit is not null)
				{
					SymbolUnits[overloadedName] = originalUnit;
				}

				if (method.Name.StartsWith('~'))
				{
					RegisterDestructor(instantiatedType, newSymbol);
				}

				var instBody = CloneBlock(method.Body);
				var instDecl = new FunctionDeclarationSyntax(
					method.Span,
					returnType.Name,
					overloadedName,
					[],
					instParams,
					instBody,
					method.Attributes,
					method.Modifier,
					method.Receiver,
					method.Visibility,
					method.NameSpan,
					method.ReturnTypeSpan,
					method.CallingConvention,
					method.BindingKind);

				RegisterGeneratedExtension(instDecl, newSymbol, instantiatedType);
				RegisterGeneratedGenericSubstitution(instDecl, ownerSubstitution);
			}

			// Monomorphize Constructors
			foreach (var ctorDecl in extDecl.Constructors)
			{
				var baseMangledName = instantiatedType.Name;

				var ctorThisParamType = GetReferenceType(instantiatedType, true);
				var ctorParameters = new List<ParameterSymbol> { new("this", ctorThisParamType) };
				var instParams = new List<ParameterSyntax>();

				foreach (var param in ctorDecl.Parameters)
				{
					var paramType = ResolveSubstitutedType(param.Type);
					if (paramType is null)
					{
						if (originalUnit is not null)
						{
							var message = $"Cannot resolve type '{param.Type}'.";
							Diagnostics.Report(FileContexts[originalUnit], param.Span, message, DiagnosticIds.CannotResolveType);
						}

						break;
					}

					var defaultExpression = param.DefaultValue is null
						? null
						: CloneExpression(param.DefaultValue);
					var substitutedParam = new ParameterSyntax(
						param.Span,
						paramType.Name,
						param.Name,
						param.Attributes,
						defaultExpression);
					var boundDefault = BindGenericExtensionDefault(substitutedParam, paramType, extensionResolutionUnit, ownerSubstitution);
					ctorParameters.Add(new ParameterSymbol(param.Name, paramType, boundDefault) { DeclarationSpan = param.Span });
					instParams.Add(substitutedParam);
				}

				if (instParams.Count != ctorDecl.Parameters.Count)
					continue;

				var ctorParameterTypes = ctorParameters
					.Select(parameter => parameter.Type)
					.ToList();
				var ctorOverloadedName = GetOverloadedMangledName(baseMangledName, ctorParameterTypes);
				var duplicateCtorSignature = false;

				if (OverloadedFunctions.TryGetValue(baseMangledName, out var existingCtorCandidates))
				{
					duplicateCtorSignature = existingCtorCandidates.Any(candidate => candidate.Name == ctorOverloadedName);
				}

				var ctorSymbol = new FunctionSymbol(ctorOverloadedName, instantiatedType, ctorParameters)
				{
					SafetyTier = SafetyTier.Safe,
					Visibility = ctorDecl.Visibility,
					DeclaringUnit = originalUnit
				};

				if (ctorDecl.Attributes.Any(attribute => attribute.Name.Contains("UnsafeBody")))
				{
					ctorSymbol.IsUnsafeBody = true;
					ctorSymbol.SafetyTier = SafetyTier.Unsafe;
				}

				if (ctorDecl.Attributes.Any(attribute => attribute.Name.Contains("MustUse")))
				{
					ctorSymbol.IsMustUse = true;
				}

				Globals.Declare(ctorSymbol);

				if (!OverloadedFunctions.TryGetValue(baseMangledName, out var ctorCandidates))
				{
					ctorCandidates = [];
					OverloadedFunctions[baseMangledName] = ctorCandidates;
				}

				ctorCandidates.Add(ctorSymbol);

				if (originalUnit is not null)
				{
					SymbolUnits[ctorOverloadedName] = originalUnit;
				}

				if (!Constructors.TryGetValue(instantiatedType.Name, out var registeredCtors))
				{
					registeredCtors = [];
					Constructors[instantiatedType.Name] = registeredCtors;
				}

				registeredCtors.Add(ctorSymbol);

				// Two source constructor overloads can instantiate to the same signature when
				// generic arguments coincide. Keep the competing symbol in the overload set so
				// direct constructor calls stay ambiguous, but publish only one generated body
				// for the shared linkage name.
				if (duplicateCtorSignature)
					continue;

				var instBody = CloneBlock(ctorDecl.Body);

				// Propagate a delegating ': this(...)' initializer value arguments under the same
				// structured owner substitution used by the generated body.
				IReadOnlyList<ExpressionSyntax>? instCtorArgs = null;
				TextSpan? instCtorInitSpan = ctorDecl.ConstructorInitializerSpan;

				if (ctorDecl.HasConstructorInitializer)
				{
					instCtorArgs = ctorDecl.ConstructorArguments!
						.Select(argument => CloneExpression(argument))
						.ToList();
				}

				var instDecl = new ConstructorDeclarationSyntax(
					ctorDecl.Span,
					instantiatedType.Name,
					instParams,
					instBody,
					instCtorArgs,
					instCtorInitSpan,
					ctorDecl.Attributes,
					ctorDecl.SyntacticVisibility,
					writtenConstructorArgumentCount: ctorDecl.WrittenConstructorArgumentCount);

				RegisterGeneratedExtension(instDecl, ctorSymbol, instantiatedType);
				RegisterGeneratedGenericSubstitution(instDecl, ownerSubstitution);
			}

			extensionResolutionUnit = null;
		}

		// Concrete-owner evidence can be proved as soon as every staged requires-clause is known.
		PublishPendingInterfaceConformances();
	}

	/// <summary>
	/// Instantiates a generic union template for concrete arguments and registers the result
	/// before materializing its extensions.
	/// </summary>
	private UnionTypeSymbol InstantiateGenericUnion(UnionDeclarationSyntax templateDecl, string templateMangledName, List<TypeSymbol> typeArgs)
	{
		var identity = TypeIdentity.Constructed(UnionTypes[templateMangledName].Identity, typeArgs);
		if (_constructedTypes.TryGetValue(identity, out var existing))
			return (UnionTypeSymbol)existing;

		var instName = $"{templateMangledName}<{string.Join(", ", typeArgs.Select(argument => argument.Name))}>";

		var originalUnit = SymbolUnits.TryGetValue(templateMangledName, out var declaringUnit) ? declaringUnit : null;
		using var resolution = EnterResolutionEnvironment(originalUnit);

		if (IsSourceStrippedImportedTemplate(originalUnit))
		{
			var message = $"Imported generic union '{templateDecl.Name}' has no source template body. Rebuild the package with its generic template source.";
			Diagnostics.Report(FileContexts[CurrentUnit!], templateDecl.Span, message, DiagnosticIds.ImportedGenericTemplateBodyUnavailable);
			var strippedTemplateSymbol = UnionTypes.TryGetValue(templateMangledName, out var strippedTemplate) ? strippedTemplate : null;
			var missing = new UnionTypeSymbol(instName, Array.Empty<UnionFieldSymbol>(), identity)
			{
				GenericTypeArguments = Array.AsReadOnly(typeArgs.ToArray()),
				Visibility = templateDecl.Visibility,
				IsErrorUnion = strippedTemplateSymbol?.IsErrorUnion ?? false,
				IsDeclaredResult = strippedTemplateSymbol?.IsDeclaredResult ?? false,
				IsCanonicalOption = strippedTemplateSymbol?.IsCanonicalOption ?? false,
				IsMustUse = strippedTemplateSymbol?.IsMustUse ?? false,
				MustUseMessage = strippedTemplateSymbol?.MustUseMessage
			};
			UnionTypes[instName] = missing;
			_constructedTypes.Add(identity, missing);

			return missing;
		}

		var substitutionMap = new Dictionary<string, TypeSymbol>();

		for (var i = 0; i < templateDecl.GenericParameters.Count; i++)
		{
			substitutionMap[templateDecl.GenericParameters[i]] = typeArgs[i];
		}

		var substitution = CreateGenericSubstitution(templateDecl, templateDecl.GenericParameters, typeArgs);
		ValidateGenericConstraints(templateDecl.GenericParameters, templateDecl.GenericParameterConstraints, typeArgs, substitution, originalUnit, templateDecl.Span);

		var fields = new List<UnionFieldSymbol>();

		foreach (var field in templateDecl.Fields)
		{
			TypeSymbol? fieldType;
			var isVoidVariant = IsVoidUnionField(field.Type, substitution);
			if (isVoidVariant)
			{
				fieldType = TypeSymbol.Void;
			}
			else
			{
				fieldType = ResolveType(field.Type, substitution);

				if (fieldType is null)
				{
					if (!TryFindInvalidAggregateMember(templateMangledName, field.Name, isUnion: true, out _))
					{
						var currentFileContext = FileContexts[CurrentUnit!];
						var message = $"Could not resolve field type '{QuerySubstitutedSignature(field.Type, substitutionMap)}' during generic instantiation of '{instName}'";
						Diagnostics.Report(currentFileContext, field.Span, message, DiagnosticIds.CouldNotResolveFieldTypeDuringGenericInstantiationOf);
						RegisterInvalidAggregateMember(
							instName,
							field.Name,
							field,
							DiagnosticIds.CouldNotResolveFieldTypeDuringGenericInstantiationOf,
							isUnion: true);
					}

					continue;
				}
			}

			fields.Add(new UnionFieldSymbol(field.Name, fieldType, isVoidVariant) { Visibility = field.Visibility });
		}

		var effectiveVisibility = templateDecl.Visibility;

		foreach (var arg in typeArgs)
		{
			var argVis = GetSymbolVisibility(arg);
			if (argVis < effectiveVisibility)
			{
				effectiveVisibility = argVis;
			}
		}

		var templateSymbol = UnionTypes.GetValueOrDefault(templateMangledName);
		var instantiatedType = new UnionTypeSymbol(instName, fields, identity)
		{
			GenericTypeArguments = Array.AsReadOnly(typeArgs.ToArray()),
			Visibility = effectiveVisibility,
			// Carry the template's semantic identity: [Error] try/catch error unions and the
			// Base-SDK canonical Option keep their default-recipe eligibility after substitution
			// (a substituted Failure<int> is still an [Error] union; Option<int> is still the
			// canonical Option). Name/shape alone never grants these.
			IsErrorUnion = templateSymbol?.IsErrorUnion ?? false,
			IsDeclaredResult = templateSymbol?.IsDeclaredResult ?? false,
			IsCanonicalOption = templateSymbol?.IsCanonicalOption ?? false,
			IsMustUse = templateSymbol?.IsMustUse ?? false,
			MustUseMessage = templateSymbol?.MustUseMessage
		};

		resolution.Dispose();

		// CRITICAL: Register in cache BEFORE calling the monomorphizer to break recursion cycles
		UnionTypes[instName] = instantiatedType;
		_constructedTypes.Add(identity, instantiatedType);

		MonomorphizeExtensionsForType(instantiatedType, typeArgs, templateMangledName, UnionTypes[templateMangledName].Identity);

		return instantiatedType;
	}

	/// <summary>
	/// Checks whether a union field spelling denotes the void variant after substitution.
	/// </summary>
	private static bool IsVoidUnionField(string fieldType, GenericSubstitution substitution)
	{
		if (fieldType == "void")
			return true;

		if (!substitution.TryGetArgument(fieldType, out var argument))
			return false;

		return argument == TypeSymbol.Void;
	}

	/// <summary>
	/// Instantiates a generic protocol (e.g. IContainer&lt;int&gt;): the template's
	/// canonical member tokens get each positional $T placeholder substituted with
	/// its concrete argument name, keeping structural pre-matching O(1). The
	/// declared type parameters are retained (width-lock arity), and the concrete
	/// argument list is recorded for deferred semantic re-validation.
	/// </summary>
	private ProtocolTypeSymbol InstantiateGenericProtocol(ProtocolDeclarationSyntax templateDecl, string templateMangledName, List<TypeSymbol> typeArgs)
	{
		var identity = TypeIdentity.Constructed(ProtocolTypes[templateMangledName].Identity, typeArgs);
		if (_constructedTypes.TryGetValue(identity, out var existing))
			return (ProtocolTypeSymbol)existing;

		var instName = $"{templateMangledName}<{string.Join(", ", typeArgs.Select(argument => argument.Name))}>";
		var argNames = typeArgs
			.Select(argument => argument.Name)
			.ToList();

		var (members, canonicalMembers) = GetEffectiveProtocolShape(templateMangledName, argNames, templateDecl);
		var instantiated = new ProtocolTypeSymbol(instName, members, templateDecl.GenericParameters, templateDecl.Constraint, canonicalMembers, argNames, identity)
		{
			BoundTypeArguments = Array.AsReadOnly(typeArgs.ToArray())
		};
		_constructedTypes.Add(identity, instantiated);

		return instantiated;
	}

	/// <summary>
	/// Binds one closed protocol requirement in its original owner environment.
	/// Base applications rebind ordered arguments at every inheritance edge; Self
	/// denotes the concrete conformer rather than a name in the consumer's scope.
	/// </summary>
	internal GenericSubstitution? BindProtocolRequirement(ProtocolTypeSymbol protocol, ProtocolMethodDeclarationSyntax member,
		TypeSymbol subject, out CompilationUnitSyntax? unit)
	{
		var owner = protocol.TemplateName;
		if (ProtocolEffectiveMembers.TryGetValue(owner, out var effective))
		{
			var entry = effective.FirstOrDefault(candidate => ReferenceEquals(candidate.Member, member));
			if (entry != default)
			{
				owner = entry.OwnerProtocol;
			}
		}

		unit = SymbolUnits.GetValueOrDefault(owner);

		if (!ProtocolTemplates.TryGetValue(owner, out var declaration))
			return null;

		var arguments = protocol.BoundTypeArguments ?? protocol.OpenApplication?.Arguments;
		if (arguments is null && protocol.GenericParameters.Count > 0)
			return null;

		var ownerArguments = ResolveProtocolOwnerArguments(protocol.TemplateName, owner, arguments ?? [], new HashSet<string>(StringComparer.Ordinal));
		if (ownerArguments is null)
			return null;

		if (ownerArguments.Count != declaration.GenericParameters.Count)
			return null;

		return CreateGenericSubstitution(declaration, [.. declaration.GenericParameters, "Self"], [.. ownerArguments, subject]);
	}

	/// <summary>
	/// Follows the declared base edges without re-resolving an argument's display name.
	/// A path that cannot supply the requested owner is not a valid requirement binding.
	/// </summary>
	private IReadOnlyList<TypeSymbol>? ResolveProtocolOwnerArguments(string child, string owner,
		IReadOnlyList<TypeSymbol> arguments, HashSet<string> visiting)
	{
		if (child == owner)
			return arguments;

		var isNewVisit = visiting.Add(child);
		if (!isNewVisit)
			return null;

		try
		{
			if (!ProtocolTemplates.TryGetValue(child, out var declaration))
				return null;

			if (declaration.GenericParameters.Count != arguments.Count)
				return null;

			if (!ProtocolBaseEdges.TryGetValue(child, out var edges))
				return null;

			var substitution = CreateGenericSubstitution(declaration, declaration.GenericParameters, arguments);
			var unit = SymbolUnits.GetValueOrDefault(child);

			foreach (var (baseProtocol, writtenArguments) in edges)
			{
				var bound = new List<TypeSymbol>();

				foreach (var written in writtenArguments)
				{
					var argument = ResolveDeclaredTypeInUnit(written, unit, substitution);
					if (argument is null)
						break;

					bound.Add(argument);
				}

				if (bound.Count != writtenArguments.Count)
					continue;

				var result = ResolveProtocolOwnerArguments(baseProtocol, owner, bound, visiting);
				if (result is not null)
					return result;
			}

			return null;
		}
		finally
		{
			visiting.Remove(child);
		}
	}

	/// <summary>
	/// The member list and canonical tokens of a protocol after `:` base-clause
	/// aggregation. Each member is canonicalized with its OWNER's generic
	/// parameters (the protocol it was declared on), so a parent protocol's
	/// placeholders keep their own width; concrete arguments from the current
	/// instantiation substitute throughout.
	/// </summary>
	private (IReadOnlyList<ProtocolMethodDeclarationSyntax> Members, IReadOnlySet<string> CanonicalMembers) GetEffectiveProtocolShape(
		string protoMangledName, List<string> concreteTypeArguments, ProtocolDeclarationSyntax fallbackDecl)
	{
		if (ProtocolEffectiveMembers.TryGetValue(protoMangledName, out var effective))
		{
			var canonical = new HashSet<string>();

			foreach (var (owner, member) in effective)
			{
				var ownerGenerics = ProtocolTemplates.TryGetValue(owner, out var ownerDecl)
					? ownerDecl.GenericParameters
					: fallbackDecl.GenericParameters;
				var ownerArguments = GetProtocolOwnerArguments(protoMangledName, owner, concreteTypeArguments);
				canonical.Add(ProtocolCanonicalizer.BuildMemberToken(member, ownerGenerics, this, selfReplacement: null, ownerArguments));
			}

			var members = effective
				.Select(entry => entry.Member)
				.ToList();

			return (members, canonical);
		}

		return (fallbackDecl.Members, ProtocolCanonicalizer.BuildCanonicalMembers(fallbackDecl, this, concreteTypeArguments));
	}

	/// <summary>
	/// Rebinds a protocol owner's generic parameters through the child's base edges. A base written
	/// as <c>IParent&lt;B,A&gt;</c> receives the child's arguments in that order, so instantiating the
	/// child must not feed the parent the child's positional order.
	/// </summary>
	private IReadOnlyList<string> GetProtocolOwnerArguments(
		string childName,
		string ownerName,
		IReadOnlyList<string> concreteArguments,
		HashSet<string>? visiting = null)
	{
		if (childName == ownerName)
			return concreteArguments;

		visiting ??= [];
		var isNewVisit = visiting.Add(childName);
		if (!isNewVisit)
			return [];

		if (!ProtocolBaseEdges.TryGetValue(childName, out var edges))
			return [];

		var childParameters = ProtocolTemplates.TryGetValue(childName, out var childDecl)
			? childDecl.GenericParameters
			: [];
		var bindings = new Dictionary<string, string>();

		for (var i = 0; i < childParameters.Count && i < concreteArguments.Count; i++)
		{
			bindings[childParameters[i]] = concreteArguments[i];
		}

		// <summary>
		// Substitutes the child parameter bindings into one written base argument.
		// </summary>
		string SubstituteArgument(string argument)
		{
			var result = argument;

			foreach (var binding in bindings)
			{
				result = Regex.Replace(result, $@"\b{Regex.Escape(binding.Key)}\b", binding.Value);
			}

			return result;
		}

		foreach (var (baseProtocol, writtenArguments) in edges)
		{
			var bound = writtenArguments
				.Select(SubstituteArgument)
				.ToList();

			if (baseProtocol == ownerName)
				return bound;

			var nested = GetProtocolOwnerArguments(baseProtocol, ownerName, bound, visiting);
			if (nested.Count > 0)
				return nested;
		}

		return [];
	}

	/// <summary>
	/// Returns all transitively re-exported namespaces for a given root namespace (cycle-safe).
	/// </summary>
	public HashSet<string> GetTransitiveReExports(string rootNamespace)
	{
		var result = new HashSet<string>(StringComparer.Ordinal);
		var visited = new HashSet<string>(StringComparer.Ordinal);

		// <summary>
		// Visits a namespace once and follows all direct re-exports transitively.
		// </summary>
		void Walk(string namespaceName)
		{
			var isFirstVisit = visited.Add(namespaceName);
			if (!isFirstVisit)
				return;

			if (NamespaceReExports.TryGetValue(namespaceName, out var reExports))
			{
				foreach (var target in reExports)
				{
					result.Add(target);
					Walk(target);
				}
			}
		}

		Walk(rootNamespace);

		return result;
	}

	/// <summary>
	/// Returns all active namespaces imported by the given file, expanding any 'expose using' re-exports.
	/// </summary>
	public List<string> GetActiveUsings(CompilationUnitSyntax? unit)
	{
		if (unit is null)
			return [];

		var directUsings = new HashSet<string>(StringComparer.Ordinal);

		// 1. Collect standard 'using' directives (exclude 'expose using' which only re-exports, and
		// namespace aliases which bind a prefix instead of importing members)
		foreach (var usingDirective in unit.Usings.Where(directive => !directive.IsExposed && !directive.IsAlias))
		{
			directUsings.Add(usingDirective.NamespaceName);
		}

		if (unit.NamespaceDeclaration is not null)
		{
			foreach (var usingDirective in unit.NamespaceDeclaration.Usings.Where(directive => !directive.IsExposed && !directive.IsAlias))
			{
				directUsings.Add(usingDirective.NamespaceName);
			}
		}

		// 2. Expand with all transitively re-exported namespaces
		var allUsings = new HashSet<string>(directUsings, StringComparer.Ordinal);

		foreach (var namespaceName in directUsings)
		{
			foreach (var reExported in GetTransitiveReExports(namespaceName))
			{
				allUsings.Add(reExported);
			}
		}

		return [.. allUsings];
	}

	/// <summary>
	/// Returns receiver-backed extension methods that are resolvable for <paramref name="baseType"/>
	/// from <paramref name="unit"/>. This is the compiler authority for the extension lookup
	/// key families shared by ordinary dotted calls, structural protocol checks, and completion.
	/// </summary>
	internal IReadOnlyList<(string MemberName, FunctionSymbol Function)> GetExtensionMethodCandidates(
		TypeSymbol baseType,
		CompilationUnitSyntax? unit,
		string? memberName = null)
	{
		return GetExtensionMethodCandidates(baseType, unit, memberName, out _);
	}

	/// <summary>
	/// Returns receiver-backed extension method candidates and exposes the lookup key used.
	/// </summary>
	internal IReadOnlyList<(string MemberName, FunctionSymbol Function)> GetExtensionMethodCandidates(TypeSymbol baseType, CompilationUnitSyntax? unit, string? memberName, out MemberLookupKey lookup)
	{
		if (baseType is PointerTypeSymbol pointer)
		{
			baseType = pointer.ReferencedType;
		}

		return GetMemberCandidates(
			BuildOwnerTypePrefixes(baseType, unit),
			memberName,
			OverloadedFunctions,
			false,
			function => IsExtensionReceiverFor(baseType, function),
			out lookup);
	}

	/// <summary>
	/// Tracks named member buckets and the visible member inventory for enumeration.
	/// Selection is remapped against the current callable table, and receiver applicability
	/// is evaluated against the current owner instead of retaining symbols from an ancestor.
	/// </summary>
	private IReadOnlyList<(string MemberName, FunctionSymbol Function)> GetMemberCandidates(
		List<string> prefixes, string? memberName, Dictionary<string, List<FunctionSymbol>> table, bool associated, Func<FunctionSymbol, bool> accepts, out MemberLookupKey lookup)
	{
		var environmentKey = CurrentResolution.Key;
		var key = new MemberLookupKey(associated, new OrderedLookupNames(prefixes), memberName, environmentKey);
		var bucketNames = new List<string>();

		if (memberName is not null)
		{
			foreach (var prefix in prefixes)
			{
				bucketNames.Add($"{prefix}.{memberName}");
			}
		}
		else
		{
			var allowedPrefixes = new HashSet<string>(prefixes, StringComparer.Ordinal);
			var orderedNames = table.Keys.OrderBy(bucketName => bucketName, StringComparer.Ordinal);

			foreach (var bucketName in orderedNames)
			{
				var separator = bucketName.LastIndexOf('.');
				if (separator >= 0 && allowedPrefixes.Contains(bucketName[..separator]))
				{
					bucketNames.Add(bucketName);
				}
			}

			SemanticQueries.SetBindingInput(MemberInventory(key), new OrderedLookupNames(bucketNames));
		}

		foreach (var name in bucketNames)
		{
			var evidence = table.TryGetValue(name, out var functions)
				? new MemberBucketEvidence(functions.Select(CallableLookupEvidence.Capture))
				: new MemberBucketEvidence([]);

			SemanticQueries.SetBindingInput(MemberBucket(associated, name), evidence);
		}

		lookup = key;
		var visible = SemanticQueries.Get(MemberLookup, key);
		var results = new List<(string MemberName, FunctionSymbol Function)>();
		var seen = new HashSet<FunctionSymbol>();

		foreach (var name in visible.Names)
		{
			var resolvedMemberName = memberName ?? name[(name.LastIndexOf('.') + 1)..];

			foreach (var function in table[name])
			{
				if (!accepts(function))
					continue;

				var isNewFunction = seen.Add(function);
				if (!isNewFunction)
					continue;

				results.Add((resolvedMemberName, function));
			}
		}

		return results;
	}

	/// <summary>
	/// Identifies a member lookup by association kind, owner prefixes, and member name.
	/// </summary>
	internal sealed record MemberLookupKey(bool Associated, OrderedLookupNames Prefixes, string? MemberName, string EnvironmentKey = "");

	/// <summary>
	/// Builds the binding input that carries one member bucket's callable evidence.
	/// </summary>
	private static QueryInput<MemberBucketEvidence> MemberBucket(bool associated, string name)
	{
		return new QueryInput<MemberBucketEvidence>($"lookup.member.bucket:{associated}:{name}");
	}

	/// <summary>
	/// Full ordered callable evidence distinguishes an empty bucket from a
	/// changed signature, default or safety contract in an existing bucket.
	/// </summary>
	private sealed class MemberBucketEvidence(IEnumerable<CallableLookupEvidence> callables) : IEquatable<MemberBucketEvidence>
	{
		private readonly CallableLookupEvidence[] _callables = callables.ToArray();

		public int Count
		{
			get => _callables.Length;
		}

		/// <summary>
		/// Checks ordered evidence equality with another member bucket.
		/// </summary>
		public bool Equals(MemberBucketEvidence? other)
		{
			if (other is null)
				return false;

			return _callables.SequenceEqual(other._callables);
		}

		/// <summary>
		/// Checks whether the other object is an equal member bucket.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not MemberBucketEvidence other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Computes an ordered hash over the captured callable evidence entries.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();

			foreach (var callable in _callables)
			{
				hash.Add(callable);
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Builds the binding input that carries the visible member bucket inventory.
	/// </summary>
	private static QueryInput<OrderedLookupNames> MemberInventory(MemberLookupKey key)
	{
		var prefixes = string.Concat(key.Prefixes.Names.Select(name => name.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + name));

		return new QueryInput<OrderedLookupNames>($"lookup.member.inventory:{key.Associated}:{prefixes}");
	}

	internal static readonly QueryDefinition<MemberLookupKey, OrderedLookupNames> MemberLookup = new("lookup.member.visible", EvaluateMemberLookup, revisionIndependent: true);

	/// <summary>
	/// Selects member names whose queried callable bucket contains at least one candidate.
	/// </summary>
	private static OrderedLookupNames EvaluateMemberLookup(QueryContext query, MemberLookupKey key)
	{
		var names = key.MemberName is null
			? query.Read(MemberInventory(key)).Names
			: key.Prefixes.Names
				.Select(prefix => $"{prefix}.{key.MemberName}")
				.ToArray();
		var visible = new List<string>();

		foreach (var name in names)
		{
			if (query.Read(MemberBucket(key.Associated, name)).Count > 0)
			{
				visible.Add(name);
			}
		}

		return new OrderedLookupNames(visible);
	}

	/// <summary>
	/// Splits a dotted call path into the longest prefix that names a type visible from
	/// <paramref name="unit"/> and the remaining member name. This is shared infrastructure for every
	/// type-qualified member lookup, so <c>System.Memory.Layout.FromType</c> resolves with
	/// <c>System.Memory.Layout</c> as the owner and <c>FromType</c> as the member.
	/// Returns false when no prefix of the path names a type.
	/// </summary>
	internal bool TrySplitTypeQualifiedName(
		string dottedName,
		CompilationUnitSyntax? unit,
		out string typeName,
		out string memberName)
	{
		typeName = "";
		memberName = "";

		// Longest prefix first: the owner type may itself be namespace-qualified, and its generic
		// argument list may contain qualified names that are not owner/member boundaries.
		for (var end = LastTopLevelDotIndex(dottedName); end > 0; end = LastTopLevelDotIndex(dottedName[..end]))
		{
			var candidate = dottedName[..end];
			var member = dottedName[(end + 1)..];
			if (member.Length == 0 || candidate.Length == 0)
				continue;

			if (!TryResolveTypeByLookupName(candidate, unit, out _))
				continue;

			typeName = candidate;
			memberName = member;

			return true;
		}

		return false;
	}

	/// <summary>
	/// Resolves a written type name (possibly namespace-qualified, possibly generic) without
	/// reporting diagnostics, honouring the current namespace and active usings.
	/// </summary>
	internal bool TryResolveTypeByLookupName(string writtenName, CompilationUnitSyntax? unit, out TypeSymbol type)
	{
		type = null!;

		if (string.IsNullOrEmpty(writtenName))
			return false;

		var currentNamespace = unit?.NamespaceDeclaration?.Name;

		IEnumerable<string> candidates = writtenName.Contains('.')
			? new[] { writtenName }
			: BuildLookupCandidates(writtenName, currentNamespace, unit);

		foreach (var candidate in candidates)
		{
			if (ResolveType(candidate) is TypeSymbol resolvedType)
			{
				type = resolvedType;

				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Enumerates the current-namespace, imported, and global spellings for a type lookup.
	/// </summary>
	private IEnumerable<string> BuildLookupCandidates(string writtenName, string? currentNamespace, CompilationUnitSyntax? unit)
	{
		if (!string.IsNullOrEmpty(currentNamespace))
		{
			yield return GetMangledName(writtenName, currentNamespace);
		}

		foreach (var namespaceName in GetActiveUsings(unit).OrderBy(name => name, StringComparer.Ordinal))
		{
			yield return GetMangledName(writtenName, namespaceName);
		}

		yield return writtenName;
	}

	/// <summary>
	/// Returns receiverless associated functions (leading-dot extension members) resolvable for
	/// <paramref name="ownerType"/> from <paramref name="unit"/>. Mirrors
	/// <see cref="GetExtensionMethodCandidates"/> but draws from the associated table and never
	/// synthesizes a receiver parameter.
	/// </summary>
	internal IReadOnlyList<(string MemberName, FunctionSymbol Function)> GetAssociatedFunctionCandidates(
		TypeSymbol ownerType,
		CompilationUnitSyntax? unit,
		string? memberName = null)
	{
		return GetMemberCandidates(
			BuildOwnerTypePrefixes(ownerType, unit),
			memberName,
			AssociatedFunctions,
			true,
			function => function.IsAssociated,
			out _);
	}

	/// <summary>
	/// Returns the operator overload that answers for a binary operator expression, or null when the
	/// expression is not an overloaded operator and must be lowered as a builtin operation.
	/// </summary>
	/// <remarks>
	/// An operator overload is a receiverless associated callable (spec Â§14), so it is looked up in
	/// the associated table under the operator's stable token. Spec Â§16 requires the owner type to be
	/// one of the operand types rather than the left operand specifically, so the right operand is
	/// tried as a fallback.
	/// </remarks>
	public FunctionSymbol? FindOperatorOverload(string spelling, TypeSymbol? left, TypeSymbol? right)
	{
		// The common case is an expression with no operator overloads declared anywhere: one field
		// read keeps every builtin arithmetic expression off the candidate-gathering path.
		if (AssociatedFunctions.Count == 0 || left is null || right is null)
			return null;

		if (OperatorTokens.TryGetToken(spelling, unary: false) is not { } token)

			return null;

		var argumentTypes = new[] { left, right };
		if (FindOwnerOperatorOverload(left, token, argumentTypes) is { } match)

			return match;

		return right.Name == left.Name ? null : FindOwnerOperatorOverload(right, token, argumentTypes);
	}

	/// <summary>
	/// Returns the operator overload that answers for a unary operator expression, or null when the
	/// expression is not an overloaded operator.
	/// </summary>
	public FunctionSymbol? FindOperatorOverload(string spelling, TypeSymbol? operand)
	{
		if (AssociatedFunctions.Count == 0 || operand is null)
			return null;

		return OperatorTokens.TryGetToken(spelling, unary: true) is { } token
			? FindOwnerOperatorOverload(operand, token, [operand])
			: null;
	}

	/// <summary>
	/// True when <paramref name="owner"/> declares at least one operator overload for the spelling.
	/// Lets a call site tell "this type has no such operator" apart from "the operator exists but does
	/// not accept these operands".
	/// </summary>
	public bool DeclaresOperatorOverload(string spelling, TypeSymbol? owner, bool unary)
	{
		if (AssociatedFunctions.Count == 0 || owner is null)
			return false;

		if (OperatorTokens.TryGetToken(spelling, unary) is not { } token)
			return false;

		return GetAssociatedFunctionCandidates(owner, CurrentUnit, token).Count > 0;
	}

	/// <summary>
	/// Selects the highest-scoring associated operator overload declared on one owner type.
	/// </summary>
	private FunctionSymbol? FindOwnerOperatorOverload(TypeSymbol owner, string token, IReadOnlyList<TypeSymbol> argumentTypes)
	{
		FunctionSymbol? bestMatch = null;
		var bestScore = -1;

		foreach (var (_, candidate) in GetAssociatedFunctionCandidates(owner, CurrentUnit, token))
		{
			var score = ScoreOperatorSignature([.. candidate.Parameters.Select(parameter => parameter.Type)], argumentTypes);
			if (score > bestScore)
			{
				bestScore = score;
				bestMatch = candidate;
			}
		}

		return bestScore >= 0 ? bestMatch : null;
	}

	/// <summary>
	/// Scores an operator candidate against the operand types. Identity wins outright; the only
	/// conversions an operator declaration can rely on are the builtin numeric widenings, so a literal
	/// still reaches a <c>float</c> operand. Anything else is not a match, which keeps a wrong
	/// operand type an honest "no matching operator" instead of a silent binding.
	/// </summary>
	private static int ScoreOperatorSignature(IReadOnlyList<TypeSymbol> parameterTypes, IReadOnlyList<TypeSymbol> argumentTypes)
	{
		if (parameterTypes.Count != argumentTypes.Count)
			return -1;

		var score = 0;

		for (var i = 0; i < parameterTypes.Count; i++)
		{
			var conversion = BinaryExpressionBinder.ClassifyOperatorArgumentConversion(argumentTypes[i], parameterTypes[i]);
			if (conversion is null)
				return -1;

			score += conversion.IsIdentity ? 4 : 1;
		}

		return score;
	}

	/// <summary>
	/// Returns the still-generic extension member templates owned by <paramref name="ownerType"/> and
	/// resolvable from <paramref name="unit"/>. A template is only a candidate here: the call site must
	/// supply type arguments, which materialize a concrete candidate in the owner's overload table
	/// before overload validation runs.
	/// </summary>
	internal IReadOnlyList<GenericExtensionMethodTemplate> GetGenericExtensionMethodTemplates(
		TypeSymbol ownerType,
		CompilationUnitSyntax? unit,
		string? memberName = null)
	{
		if (ownerType is PointerTypeSymbol pointer)
		{
			ownerType = pointer.ReferencedType;
		}

		var prefixes = BuildOwnerTypePrefixes(ownerType, unit);
		var results = new List<GenericExtensionMethodTemplate>();
		var seen = new HashSet<FunctionDeclarationSyntax>();

		// <summary>
		// Adds templates from one lookup bucket once, keeping only entries owned by the requested type.
		// </summary>
		void AddFromEntry(string baseMangledName, IReadOnlyList<GenericExtensionMethodTemplate> templates)
		{
			foreach (var template in templates)
			{
				// The extended type recorded at registration is the authoritative owner; a prefix may match
				// for a same-named type in another namespace, so re-check the resolved type identity.
				if (!template.OwnerType.Equals(ownerType))
					continue;

				var isNewTemplate = seen.Add(template.Method);
				if (!isNewTemplate)
					continue;

				results.Add(template);
			}
		}

		if (memberName is not null)
		{
			foreach (var prefix in prefixes)
			{
				if (GenericExtensionMethodTemplates.TryGetValue((ownerType.Identity, $"{prefix}.{memberName}"), out var templates))
				{
					AddFromEntry($"{prefix}.{memberName}", templates);
				}
			}

			return results;
		}

		var allowedPrefixes = new HashSet<string>(prefixes, StringComparer.Ordinal);
		var allowedEntries = GenericExtensionMethodTemplates
			.Where(entry => entry.Key.Owner.Equals(ownerType.Identity))
			.OrderBy(entry => entry.Key.LookupName, StringComparer.Ordinal);

		foreach (var entry in allowedEntries)
		{
			var lookupName = entry.Key.LookupName;
			var separator = lookupName.LastIndexOf('.');
			if (separator < 0 || !allowedPrefixes.Contains(lookupName[..separator]))
				continue;

			AddFromEntry(lookupName, entry.Value);
		}

		return results;
	}

	/// <summary>
	/// Builds the ordered set of mangled owner-name prefixes under which a member declared on
	/// <paramref name="ownerType"/> is registered: the fully qualified name, the unqualified leaf, the
	/// current-namespace mangling, and every active using.
	/// </summary>
	private List<string> BuildOwnerTypePrefixes(TypeSymbol ownerType, CompilationUnitSyntax? unit)
	{
		var leafName = GetUnqualifiedTypeName(ownerType.Name);
		var prefixes = new List<string>();
		var seenPrefixes = new HashSet<string>(StringComparer.Ordinal);

		// <summary>
		// Adds one non-empty owner prefix once while preserving first-seen order.
		// </summary>
		void AddPrefix(string prefix)
		{
			if (string.IsNullOrEmpty(prefix))
				return;

			var isNewPrefix = seenPrefixes.Add(prefix);
			if (isNewPrefix)
			{
				prefixes.Add(prefix);
			}
		}

		AddPrefix(ownerType.Name);
		AddPrefix(leafName);

		var currentNamespace = unit?.NamespaceDeclaration?.Name;
		if (!string.IsNullOrEmpty(currentNamespace))
		{
			AddPrefix(GetMangledName(leafName, currentNamespace));
		}

		foreach (var namespaceName in GetActiveUsings(unit).OrderBy(name => name, StringComparer.Ordinal))
		{
			AddPrefix(GetMangledName(leafName, namespaceName));
		}

		return prefixes;
	}

	/// <summary>
	/// Checks whether an extension candidate is receiver-backed for the requested base type.
	/// </summary>
	private static bool IsExtensionReceiverFor(TypeSymbol baseType, FunctionSymbol function)
	{
		if (function.Parameters.Count == 0)
			return false;

		var receiverParameter = function.Parameters[0];
		if (!string.Equals(receiverParameter.Name, "this", StringComparison.Ordinal))
			return false;

		if (receiverParameter.Type is not PointerTypeSymbol receiver)
			return false;

		return receiver.ReferencedType.Identity.Equals(baseType.Identity);
	}

	/// <summary>
	/// Returns the leaf type name after the last top-level dot.
	/// </summary>
	private static string GetUnqualifiedTypeName(string name)
	{
		var lastTopLevelDot = LastTopLevelDotIndex(name);

		return lastTopLevelDot < 0 ? name : name[(lastTopLevelDot + 1)..];
	}

	/// <summary>
	/// Finds the last '.' that is not nested inside generic argument brackets, or -1 when the name has
	/// no top-level separator. A dotted call path or written type name may contain a generic owner
	/// (<c>Result&lt;int, Ns.MyError&gt;.Ok</c>), whose inner qualified names must not be mistaken for the
	/// owner/member boundary.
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
	/// Returns the declared visibility of a nominal type, defaulting to public for built-ins.
	/// </summary>
	private Visibility GetSymbolVisibility(TypeSymbol type)
	{
		if (type is StructTypeSymbol structType)
			return structType.Visibility;

		if (type is UnionTypeSymbol unionType)
			return unionType.Visibility;

		if (type is EnumTypeSymbol enumType)
			return enumType.Visibility;

		// Primitives are always public.
		return Visibility.Public;
	}

	/// <summary>
	/// Normalizes an attribute spelling to its unqualified simple name without the Attribute suffix.
	/// </summary>
	private static string NormalizeAttributeName(string attributeName)
	{
		var simple = attributeName.Contains('.') ? attributeName[(attributeName.LastIndexOf('.') + 1)..] : attributeName;
		if (simple.EndsWith("Attribute", StringComparison.Ordinal))
		{
			simple = simple[..^"Attribute".Length];
		}

		return simple;
	}

	private ContractService? _contractService;

	/// <summary>
	/// Shared contract services used for generic-constraint conformance checks.
	/// </summary>
	private ContractService Contracts
	{
		get => _contractService ??= new ContractService(this);
	}

	/// <summary>
	/// Compatibility envelope around a typed <see cref="ConstraintResult"/> carrying the
	/// declaration parameter and display names used for diagnostics.
	/// </summary>
	internal sealed record GenericConstraintEvaluation(
		string ParamName,
		string TypeName,
		string SubstitutedText,
		ConstraintResult Result)
	{
		internal bool Passed
		{
			get => Result.IsAccepted;
		}

		internal bool Deferred
		{
			get => Result.IsDependent;
		}

		internal bool UnknownContract
		{
			get => Result.IsInvalid;
		}

		internal TypeIdentity? Requirement
		{
			get => Result.Requirement;
		}

		internal TypeIdentity? Subject
		{
			get => Result.Subject;
		}

		internal ProtocolConformanceEvidence? ProtocolEvidence
		{
			get => Result.Evidence?.Protocol;
		}

		internal InterfaceConformanceEvidence? InterfaceEvidence
		{
			get => Result.Evidence?.Interface;
		}

		internal ConstraintEvidence? ConstraintEvidence
		{
			get => Result.Evidence;
		}

		internal IReadOnlyList<ConstraintDependency> Dependencies
		{
			get => Result.Dependencies;
		}
	}

	/// <summary>
	/// Aggregates independently probed constraints into one typed proof carrying
	/// combined predicate, protocol and interface evidence.
	/// </summary>
	internal ConstraintResult AggregateConstraintResults(IEnumerable<GenericConstraintEvaluation> evaluations)
	{
		return ConstraintResult.Combine(
			evaluations
				.Select(evaluation => evaluation.Result)
				.ToArray());
	}

	/// <summary>
	/// Validates substituted generic-parameter constraints at concrete instantiation time
	/// (structs, unions, and top-level generic functions). The constraint RHS is substituted
	/// with the same map as field/parameter types, then resolved in the declaration's lexical
	/// context; the substituted bound is checked for conformance with the concrete type
	/// argument. Reports CVL4120 for an unknown contract and CVL4105 for a conformance failure.
	/// </summary>
	public void ValidateGenericConstraints(
		IReadOnlyList<string> genericParameters,
		IReadOnlyDictionary<string, List<string>> constraints,
		IReadOnlyList<TypeSymbol> typeArgs,
		IReadOnlyDictionary<string, TypeSymbol> substitutionMap,
		TextSpan reportSpan)
	{
		var substitution = CreateAnonymousGenericSubstitution(genericParameters, typeArgs);
		ValidateGenericConstraints(genericParameters, constraints, typeArgs, substitution, CurrentUnit, reportSpan);
	}

	/// <summary>
	/// Validates concrete type arguments against constraints resolved through the selected
	/// declaration's structured substitution and explicit defining unit.
	/// </summary>
	internal void ValidateGenericConstraints(
		IReadOnlyList<string> genericParameters,
		IReadOnlyDictionary<string, List<string>> constraints,
		IReadOnlyList<TypeSymbol> typeArgs,
		GenericSubstitution substitution,
		CompilationUnitSyntax? definingUnit,
		TextSpan reportSpan)
	{
		foreach (var result in ProbeGenericConstraints(genericParameters, constraints, typeArgs, substitution, definingUnit))
		{
			if (!result.Passed)
			{
				ReportConstraintFailure(result, definingUnit ?? CurrentUnit!, reportSpan);
			}
		}
	}

	/// <summary>
	/// Collects the actual ordered obligations of one candidate without publishing
	/// candidate-specific failures or demanding the callable's body.
	/// </summary>
	internal IReadOnlyList<GenericConstraintEvaluation> ProbeGenericConstraints(
		IReadOnlyList<string> genericParameters,
		IReadOnlyDictionary<string, List<string>> constraints,
		IReadOnlyList<TypeSymbol> typeArgs,
		GenericSubstitution? substitution,
		CompilationUnitSyntax? definingUnit = null,
		IReadOnlyDictionary<string, IReadOnlyList<ProtocolConformanceEvidence>>? forwardedEvidence = null)
	{
		var results = new List<GenericConstraintEvaluation>();

		for (var index = 0; index < genericParameters.Count && index < typeArgs.Count; index++)
		{
			var name = genericParameters[index];
			if (!constraints.TryGetValue(name, out var contracts))
				continue;

			foreach (var contract in contracts)
			{
				results.Add(EvaluateConstraint(
					name,
					contract,
					typeArgs[index],
					substitution,
					definingUnit,
					forwardedEvidence?.GetValueOrDefault(name)));
			}
		}

		return results.AsReadOnly();
	}

	/// <summary>
	/// Publishes the original constraint finding only when the candidate failure is relevant.
	/// </summary>
	internal void ReportConstraintFailure(GenericConstraintEvaluation result, CompilationUnitSyntax unit, TextSpan span)
	{
		var file = FileContexts[unit];

		if (result.Result.Kind == ConstraintResultKind.Invalid)
		{
			var message = $"Unknown contract '{result.SubstitutedText}' in constraint for parameter '{result.ParamName}'.";
			Diagnostics.Report(file, span, message, DiagnosticIds.UnknownContractInConstraintForParameter);
		}
		else
		{
			var message = $"Type '{result.TypeName}' does not satisfy required constraint '{result.SubstitutedText}' for type parameter '{result.ParamName}'.";
			Diagnostics.Report(file, span, message, DiagnosticIds.TypeDoesNotSatisfyConstraintOfGenericParameter);
		}
	}

	/// <summary>
	/// Evaluates one substituted generic-parameter bound without reporting a diagnostic. A bound
	/// that still references an enclosing active generic parameter or a type-parameter argument is
	/// evidence-satisfied and deferred to the outer concrete instantiation (INC Â§12); a genuinely
	/// unresolvable bound reports as an unknown contract (CVL4120); a conformance mismatch fails
	/// (CVL4105). The reporting caller decides whether the failure is the primary diagnostic.
	/// </summary>
	internal GenericConstraintEvaluation EvaluateConstraint(
		string paramName,
		string contractText,
		TypeSymbol concreteType,
		GenericSubstitution? substitution,
		CompilationUnitSyntax? definingUnit = null,
		IReadOnlyList<ProtocolConformanceEvidence>? forwardedEvidence = null)
	{
		using var resolution = definingUnit is null ? null : EnterResolutionEnvironment(definingUnit);

		return EvaluateConstraintCore(paramName, contractText, concreteType, substitution, definingUnit, forwardedEvidence);
	}

	/// <summary>
	/// Evaluates the resolved requirement in the declaration environment.
	/// Dependent identities carry obligations rather than concrete proof.
	/// </summary>
	private GenericConstraintEvaluation EvaluateConstraintCore(string paramName, string contractText, TypeSymbol concreteType,
		GenericSubstitution? substitution, CompilationUnitSyntax? definingUnit, IReadOnlyList<ProtocolConformanceEvidence>? forwardedEvidence)
	{
		var environmentKey = CurrentResolution.Key;
		var substitutionKey = substitution?.GetParameterIdentityKey() ?? string.Empty;
		var contractType = ResolveType(contractText, substitution);
		var substitutedText = contractType?.Name ?? contractText;

		if (contractType is null)
		{
			// A bound referencing an enclosing generic scope (e.g. `where T : IThing<U>`
			// inside an outer generic declaration) is deferred: the outer concrete
			// instantiation discharges the recorded obligation.
			if (substitution is null && ContainsActiveGenericParameter(substitutedText))
			{
				var obligation = new ConstraintObligation(paramName, substitutedText, concreteType.Identity, null,
					substitutionKey, environmentKey);
				var deferred = new ConstraintResult(ConstraintResultKind.Dependent, substitutedText, substitutedText,
					null, concreteType.Identity, substitutionKey, environmentKey, null, [obligation],
					"Enclosing generic obligation");

				return new GenericConstraintEvaluation(paramName, concreteType.Name, substitutedText, deferred);
			}

			var invalid = new ConstraintResult(ConstraintResultKind.Invalid, substitutedText, substitutedText,
				null, concreteType.Identity, substitutionKey, environmentKey, null, [],
				$"Unknown contract '{substitutedText}'", DiagnosticIds.UnknownContractInConstraintForParameter);

			return new GenericConstraintEvaluation(paramName, concreteType.Name, substitutedText, invalid);
		}

		// A type-parameter argument carries its enclosing generic's obligations rather than
		// asserting a concrete proof.
		if (concreteType.Identity.IsDependent || contractType.Identity.IsDependent)
		{
			var obligation = new ConstraintObligation(paramName, contractText, concreteType.Identity, contractType.Identity,
				substitutionKey, environmentKey);
			var requirementSignature = ConstraintSignature.Describe(contractType);
			var deferred = new ConstraintResult(ConstraintResultKind.Dependent, substitutedText, requirementSignature,
				contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, null, [obligation],
				"Dependent subject or requirement");

			return new GenericConstraintEvaluation(paramName, concreteType.Name, substitutedText, deferred);
		}

		var result = EvaluateContractProof(concreteType, contractType, substitutedText, substitutionKey, environmentKey,
			forwardedEvidence, recordLegacyPresence: true);

		return new GenericConstraintEvaluation(paramName, concreteType.Name, substitutedText, result);
	}

	/// <summary>
	/// Evaluates one concrete contract proof and builds typed evidence. Protocol proofs
	/// retain selected witnesses, interface proofs retain selected member bindings,
	/// and scalar nominal bounds record pure predicate facts instead of runtime slots.
	/// </summary>
	private ConstraintResult EvaluateContractProof(TypeSymbol concreteType, TypeSymbol contractType,
		string requirementText, string substitutionKey, string environmentKey,
		IReadOnlyList<ProtocolConformanceEvidence>? forwardedEvidence, bool recordLegacyPresence)
	{
		var requirementSignature = ConstraintSignature.Describe(contractType);
		var subject = concreteType;
		var baseType = concreteType is PointerTypeSymbol pointer ? pointer.ReferencedType : concreteType;

		if (contractType is ProtocolTypeSymbol protocol)
		{
			if (recordLegacyPresence && protocol.GenericParameters.Count == 0)
			{
				// Preserve the historical name-presence query family as a dependency while
				// the selected-member proof below remains the authoritative capability.
				_ = SatisfiesProtocolMemberPresence(baseType, protocol, CurrentResolution.DeclaringUnit);
			}

			ProtocolConformanceEvidence? proof = null;
			var forwarded = ProtocolConformance.TryFindForwardedEvidence(concreteType, protocol, forwardedEvidence, out proof);
			if (!forwarded)
			{
				proof = null;
				_ = Contracts.TryResolveProtocolEvidence(concreteType, protocol, out proof, enforceWidthLock: false);
			}

			if (proof is null)
			{
				return new ConstraintResult(ConstraintResultKind.Unsatisfied, requirementText, requirementSignature,
					contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, null, [],
					"Type does not structurally conform to protocol");
			}

			if (proof.IsAmbiguous)
			{
				return new ConstraintResult(ConstraintResultKind.Unsatisfied, requirementText, requirementSignature,
					contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, null, [],
					"Ambiguous protocol member witness");
			}

			var facts = new List<ConstraintProofFact>();

			foreach (var witness in proof.Members)
			{
				var selected = witness.Implementation?.Name ?? witness.Default?.Name ?? witness.Requirement.Name;
				facts.Add(new ConstraintProofFact("protocol.member", witness.Requirement.Name + ":" + selected,
					"selected " + (witness.Default is not null ? "default" : "implementation")));
			}

			var dependencies = (proof.Dependencies ?? [])
				.Concat([
					new ConstraintDependency(
						ConstraintDependencyKind.ResolutionEnvironment,
						proof.EnvironmentKey.Length > 0 ? proof.EnvironmentKey : environmentKey,
						true,
						"protocol.requirement"),
					new ConstraintDependency(
						ConstraintDependencyKind.PositiveLookup,
						"protocol.requirement:" + requirementSignature,
						true,
						forwarded ? "forwarded" : "structural"),
				])
				.Distinct()
				.ToArray();

			var evidence = new ConstraintEvidence(contractType.Identity, concreteType.Identity,
				proof.RequirementSignature.Length > 0 ? proof.RequirementSignature : requirementSignature,
				proof.RequirementSignature.Length > 0 ? proof.RequirementSignature : requirementSignature,
				substitutionKey, proof.EnvironmentKey.Length > 0 ? proof.EnvironmentKey : environmentKey,
				environmentKey, forwarded ? "forwarded.use-site" : "protocol.declaration",
				forwarded ? "forwarded.witness" : "structural.protocol",
				facts.AsReadOnly(), dependencies, ["identity"], proof, null, []);

			return new ConstraintResult(ConstraintResultKind.Satisfied, requirementText, requirementSignature,
				contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, evidence, []);
		}

		if (contractType is InterfaceTypeSymbol interfaceType)
		{
			var resolved = Contracts.TryResolveInterfaceEvidence(concreteType, interfaceType, out var proof);
			if (!resolved)
			{
				string reason;

				if (proof is { IsAmbiguous: true })
				{
					reason = "Ambiguous interface member witness";
				}
				else if (Contracts.ConformsToInterface(concreteType, interfaceType))
				{
					reason = "Missing selected interface member witness";
				}
				else
				{
					reason = "Type does not nominally conform to interface";
				}

				return new ConstraintResult(ConstraintResultKind.Unsatisfied, requirementText, requirementSignature,
					contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, null, [], reason);
			}

			if (proof is null)
			{
				return new ConstraintResult(ConstraintResultKind.Unsatisfied, requirementText, requirementSignature,
					contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, null, [],
					"Missing selected interface member witness");
			}

			var facts = proof.Members
				.Select(member => new ConstraintProofFact(
					"interface.member",
					member.Requirement.Name + ":" + (member.Symbol?.Name ?? member.Implementation.Name),
					member.ExactSignature))
				.ToArray();

			var dependencies = proof.Dependencies
				.Concat([
					new ConstraintDependency(
						ConstraintDependencyKind.PositiveLookup,
						"interface.requirement:" + requirementSignature,
						true,
						"nominal"),
				])
				.Distinct()
				.ToArray();

			var evidence = new ConstraintEvidence(contractType.Identity, concreteType.Identity,
				requirementSignature, proof.ExactConstructedSignature, substitutionKey,
				proof.EnvironmentKey, environmentKey, "interface.declaration", "nominal.interface",
				facts, dependencies, ["identity"], null, proof, []);

			return new ConstraintResult(ConstraintResultKind.Satisfied, requirementText, requirementSignature,
				contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, evidence, []);
		}

		return EvaluateScalarContractProof(
			concreteType,
			contractType,
			requirementText,
			requirementSignature,
			substitutionKey,
			environmentKey);
	}

	/// <summary>
	/// Evaluates nominal scalar and embedding bounds with pure proof facts. No selected
	/// runtime witness is invented for a compile-time predicate.
	/// </summary>
	private ConstraintResult EvaluateScalarContractProof(TypeSymbol concreteType, TypeSymbol contractType,
		string requirementText, string requirementSignature, string substitutionKey, string environmentKey)
	{
		var baseType = concreteType is PointerTypeSymbol pointer ? pointer.ReferencedType : concreteType;
		var facts = new List<ConstraintProofFact>();
		var kind = string.Empty;

		if (baseType.Identity.Equals(contractType.Identity))
		{
			kind = "identity";
			facts.Add(new ConstraintProofFact("scalar.identity", requirementSignature + "=" + baseType.Name,
				"concrete identity matches the requirement"));
		}
		else if (contractType is StructTypeSymbol contractStruct)
		{
			for (var current = baseType; current is StructTypeSymbol currentStruct && currentStruct.EmbeddedType is not null; current = currentStruct.EmbeddedType)
			{
				if (currentStruct.EmbeddedType.Identity.Equals(contractStruct.Identity))
				{
					kind = "embedding";
					facts.Add(new ConstraintProofFact("scalar.embedding", contractType.Name + "<-" + baseType.Name,
						"transitive embedded type matches the requirement"));

					break;
				}
			}
		}

		if (kind.Length == 0)
		{
			return new ConstraintResult(ConstraintResultKind.Unsatisfied, requirementText, requirementSignature,
				contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, null, [],
				"Type does not satisfy the scalar or nominal constraint");
		}

		facts.Add(new ConstraintProofFact("representability", contractType.Name, "value-representable"));
		var copyKind = Classification.Classify(concreteType);
		facts.Add(new ConstraintProofFact("default-copy", copyKind.ToString(), "copy classification"));
		var dependencies = new List<ConstraintDependency>
		{
			new(ConstraintDependencyKind.TypeFact, "scalar:" + requirementSignature + ":" + ConstraintSignature.Describe(concreteType), true, kind),
			new(ConstraintDependencyKind.ResolutionEnvironment, environmentKey, true, "scalar.requirement"),
		};
		var evidence = new ConstraintEvidence(contractType.Identity, concreteType.Identity,
			requirementSignature, requirementSignature, substitutionKey, environmentKey, environmentKey,
			"scalar.predicate", "compile-time.predicate", facts.AsReadOnly(), dependencies.AsReadOnly(),
			[kind], null, null, []);

		return new ConstraintResult(ConstraintResultKind.Satisfied, requirementText, requirementSignature,
			contractType.Identity, concreteType.Identity, substitutionKey, environmentKey, evidence, []);
	}

	/// <summary>
	/// True when the substituted constraint text still names an active generic parameter.
	/// </summary>
	private bool ContainsActiveGenericParameter(string typeText)
	{
		foreach (var token in Regex.Split(typeText, @"[<>,\.\s\*\[\]]+"))
		{
			if (token.Length > 0 && IsActiveGenericParameter(token))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Conformance of a concrete type to a substituted constraint. Simple (non-generic) protocol
	/// bounds keep the historical name-presence behavior; constructed generic protocol bounds use
	/// full signature-aware structural conformance with substituted generic arguments; nominal
	/// interface bounds use the registered interface-conformance relation.
	/// </summary>
	internal bool SatisfiesConstraintConformance(TypeSymbol type, TypeSymbol contract, CompilationUnitSyntax? environmentUnit = null)
	{
		using var resolution = environmentUnit is null ? null : EnterResolutionEnvironment(environmentUnit);
		var environments = CurrentResolution.Key;
		var substitutionKey = CurrentResolution.Substitution.Key;
		var result = EvaluateContractProof(type, contract, contract.Name, substitutionKey, environments,
			forwardedEvidence: null, recordLegacyPresence: true);

		return result.IsSatisfied;
	}

	/// <summary>
	/// Whether an extension block's owner constraints hold for the concrete type arguments of the
	/// owner instantiation being monomorphized. Unlike <see cref="ValidateGenericConstraints"/> this
	/// filters silently: an inapplicable extension block is not a type error â€” its members are simply
	/// not candidates on that instantiation, so they never pollute the concrete overload table or
	/// serve as protocol-conformance evidence for a failing owner argument.
	/// </summary>
	private bool ExtensionConstraintsSatisfied(
		ExtensionDeclarationSyntax extDecl,
		IReadOnlyList<string> genericParams,
		IReadOnlyList<TypeSymbol> typeArgs,
		GenericSubstitution substitution,
		CompilationUnitSyntax? extensionUnit)
	{
		if (extDecl.GenericParameterConstraints.Count == 0)
			return true;

		using var resolution = extensionUnit is null ? null : EnterResolutionEnvironment(extensionUnit);

		for (var i = 0; i < genericParams.Count && i < typeArgs.Count; i++)
		{
			var paramName = genericParams[i];
			if (!extDecl.GenericParameterConstraints.TryGetValue(paramName, out var contractNames))
				continue;

			foreach (var contractText in contractNames)
			{
				var contractType = ResolveType(contractText, substitution);
				if (contractType is null)
					return false;

				// An open argument carries the enclosing generic's own evidence; it is
				// re-checked when the enclosing instantiation binds concrete arguments.
				if (typeArgs[i] is TypeParameterSymbol)
					continue;

				if (!SatisfiesConstraintConformance(typeArgs[i], contractType, extensionUnit))
					return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Checks whether a concrete type satisfies a nominal, structural, or embedded contract.
	/// </summary>
	public bool TypeSatisfiesContract(TypeSymbol type, TypeSymbol contract, CompilationUnitSyntax? environmentUnit = null)
	{
		var baseType = type is PointerTypeSymbol pointer ? pointer.ReferencedType : type;
		// Nominal satisfaction: the concrete type IS the constrained type, or embeds it
		// transitively (`embed` flattens the base's fields, so it also satisfies the name).
		if (baseType.Identity.Equals(contract.Identity))
			return true;

		if (contract is StructTypeSymbol contractStruct)
		{
			for (var current = baseType; current is StructTypeSymbol currentStruct && currentStruct.EmbeddedType is not null; current = currentStruct.EmbeddedType)
			{
				if (currentStruct.EmbeddedType.Identity.Equals(contractStruct.Identity))
					return true;
			}
		}

		// 1. Nominal Interface Check
		if (contract is InterfaceTypeSymbol iface)
			return HasInterfaceConformance(baseType, iface);

		// 2. Structural Protocol Check
		if (contract is ProtocolTypeSymbol protocol)
			return SatisfiesProtocolMemberPresence(baseType, protocol, environmentUnit);

		return false;
	}

	/// <summary>
	/// Preserves the legacy name-presence rule for non-constructed protocol bounds.
	/// Each requirement records the consulted buckets, including empty buckets,
	/// and the receiver-filtered candidates from this semantic universe.
	/// </summary>
	private bool SatisfiesProtocolMemberPresence(TypeSymbol subject, ProtocolTypeSymbol protocol, CompilationUnitSyntax? environmentUnit)
	{
		var lookupUnit = environmentUnit ?? CurrentUnit;
		var requirements = new List<PresenceRequirement>();
		var members = protocol.Members;

		foreach (var member in members)
		{
			var candidates = GetExtensionMethodCandidates(subject, lookupUnit, member.Name, out var lookup);
			var evidence = new MemberBucketEvidence(candidates.Select(candidate => CallableLookupEvidence.Capture(candidate.Function)));
			requirements.Add(new PresenceRequirement(lookup, evidence));

			if (evidence.Count == 0)
				break;
		}

		var environmentKey = lookupUnit is null ? string.Empty : CreateResolutionEnvironment(lookupUnit).Key;
		var key = new ProtocolPresenceKey(subject.Identity, protocol.Identity, members.Count, new PresenceRequirements(requirements), environmentKey);

		return SemanticQueries.Get(_protocolPresence, key);
	}

	/// <summary>
	/// Pairs one protocol requirement's lookup key with its captured candidate evidence.
	/// </summary>
	private sealed record PresenceRequirement(MemberLookupKey Lookup, MemberBucketEvidence Candidates);

	/// <summary>
	/// Identifies a protocol presence query by subject, protocol, requirements, and environment.
	/// </summary>
	private sealed record ProtocolPresenceKey(TypeIdentity Subject, TypeIdentity Protocol, int Count, PresenceRequirements Requirements, string EnvironmentKey);

	/// <summary>
	/// An immutable ordered collection of protocol presence requirements.
	/// </summary>
	private sealed class PresenceRequirements(IEnumerable<PresenceRequirement> requirements) : IEquatable<PresenceRequirements>
	{
		public IReadOnlyList<PresenceRequirement> Items { get; } = Array.AsReadOnly(requirements.ToArray());

		/// <summary>
		/// Checks ordered presence-requirement equality.
		/// </summary>
		public bool Equals(PresenceRequirements? other)
		{
			if (other is null)
				return false;

			return Items.SequenceEqual(other.Items);
		}

		/// <summary>
		/// Checks whether the other object is an equal presence-requirement list.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not PresenceRequirements other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Computes an order-sensitive hash code over the presence requirements.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();

			foreach (var requirement in Items)
			{
				hash.Add(requirement);
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// The historical simple-protocol constraint is distinct from signature-aware
	/// dispatch conformance. Do not silently strengthen it during cache migration.
	/// </summary>
	private static readonly QueryDefinition<ProtocolPresenceKey, bool> _protocolPresence = new("constraint.protocol.presence", EvaluateProtocolPresence);

	/// <summary>
	/// Checks that every requirement has candidates and that the observed count matches the snapshot.
	/// </summary>
	private static bool EvaluateProtocolPresence(QueryContext query, ProtocolPresenceKey key)
	{
		foreach (var requirement in key.Requirements.Items)
		{
			query.Require(MemberLookup, requirement.Lookup);

			if (requirement.Candidates.Count == 0)
				return false;
		}

		return key.Requirements.Items.Count == key.Count;
	}
}
