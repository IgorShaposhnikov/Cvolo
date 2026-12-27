using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Lifts the admitted scalar binding product into body-local typed operations.
/// Only completed ordinary binding or its validated replay may enter here.
/// This adapter does not select overloads or infer types for unsupported nodes.
/// </summary>
internal sealed class ScalarHirBuilder(BindingContext context, string filePath, HirAggregateBindings? aggregates = null, bool ownershipReady = false, bool inferBackingTransfers = false, bool splitConditionalReturns = false, bool splitPredecessorReturns = false, HirOrigin? bodyOrigin = null)
{
	private readonly HirBodyRevision _revision = new();
	private readonly HirBodyInstanceId _bodyInstanceId = context.AllocateHirBodyInstance();
	private readonly GenericSubstitutionIdentity _substitution = context.CurrentHirSubstitution();
	private readonly HirEnvironmentId _environmentId = context.CaptureHirEnvironmentId();
	private readonly HirDeclarationEnvironment _declarationEnvironment = context.CaptureHirDeclarationEnvironment();
	private readonly List<HirOperation> _operations = [];
	private readonly List<HirLocal> _locals = [];
	private readonly Stack<Dictionary<string, HirLocal>> _scopes = new();
	private readonly List<ScopeDraft> _scopeDrafts = [];
	private readonly Stack<HirScopeId> _scopeIds = new();
	private readonly Stack<(HirRegionId Region, string? Label, bool IsLoop)> _targets = new();
	private readonly Stack<HirRegionId> _switchTargets = new();
	private readonly Dictionary<DeferSite, BlockStatementSyntax> _deferActions = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<DeferSite> _boundDefers = new(ReferenceEqualityComparer.Instance);
	private bool _allowsUnsafe;
	private int _unsafeDepth;
	private int _regionCount;
	private TypeIdentity? _referenceReturn;
	private TypeIdentity? _bodyReturnType;
	private TypeIdentity? _destructorOwner;
	private bool _constructorInitialization;
	private TypeIdentity? _earlyFreshReturn;
	private readonly Dictionary<BinaryExpressionSyntax, HirOperationId> _destructorReplacements = new(ReferenceEqualityComparer.Instance);
	private IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? _directHeapReturns;
	private readonly ImmutableDictionary<TypeIdentity, HirStorageShape>.Builder _shapes =
		(aggregates?.Shapes ?? ImmutableDictionary<TypeIdentity, HirStorageShape>.Empty).ToBuilder();
	private readonly HashSet<TypeIdentity> _activeShapes = [];
	private readonly ImmutableDictionary<TypeIdentity, HirGlobalStorage>.Builder _globals =
		ImmutableDictionary.CreateBuilder<TypeIdentity, HirGlobalStorage>();
	private readonly Dictionary<CallExpressionSyntax, HirOperationId> _calls = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<BorrowExpressionSyntax, HirOperationId> _capturedLoans = new(ReferenceEqualityComparer.Instance);

	private readonly Dictionary<LambdaExpressionSyntax, Publication> _nestedBodies = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, SyntaxNode> _inferenceLocalNames = new(StringComparer.Ordinal);
	private bool _replayingHeapReturnSuffix;
	private bool _hasUniqueCleanupNames = true;
	private readonly Dictionary<HirLocalId, VariableDeclarationSyntax> _heapOwners = [];
	private readonly Dictionary<HirLocalId, VariableDeclarationSyntax> _cleanupDeclarations = [];
	private readonly Dictionary<HirOperationId, HeapReturnSite> _heapReturnSites = [];
	private readonly Dictionary<HirOperationId, SyntaxNode> _heapJumpSites = [];
	private readonly Dictionary<HirOperationId, ForEachStatementSyntax> _structuralIteratorSites = [];
	private readonly Dictionary<HirOperationId, (TryStatementSyntax Attempt, CallExpressionSyntax Call)> _heapErrorSites = [];
	private readonly Stack<(bool AcceptsPrelude, List<HirOperationId> Operations)> _pendingRegionPreludes = new();
	private readonly Stack<ImmutableArray<HirOperationId>.Builder> _statementSinks = new();
	private readonly List<CleanupFrame> _cleanupFrames = [];
	private readonly HashSet<HirLocalId> _actionOwnedLocals = [];
	private int _hiddenLocalCount;
	private int _selectedFinallyDepth;
	private int _nestedActionDepth;

	/// <summary>
	/// Tracks whether one lexical region has a live deferred action so return
	/// values are staged before cleanup without materializing exit copies.
	/// </summary>
	private sealed class CleanupFrame(HirRegionId region)
	{
		internal HirRegionId Region { get; } = region;
		internal bool HasDefer { get; set; }
	}

	/// <summary>
	/// Distinguishes the original return from terminal alternatives
	/// introduced by conditional or predecessor splitting.
	/// </summary>
	internal enum HeapReturnArm
	{
		Single,
		Then,
		Else
	}

	internal sealed record HeapReturnSite(ReturnStatementSyntax Syntax, HeapReturnArm Arm, IReadOnlyList<SyntaxNode>? PredecessorStatements = null);

	/// <summary>
	/// Mutable construction draft for one lexical scope. It is frozen into an
	/// immutable <see cref="HirScope"/> only when the completed body is built.
	/// </summary>
	private sealed class ScopeDraft(HirScopeId id, HirScopeId? parent, HirScopeKind kind)
	{
		internal HirScopeId Id { get; } = id;
		internal HirScopeId? Parent { get; } = parent;
		internal HirScopeKind Kind { get; } = kind;
		internal HirRegionId? Region { get; set; }
		internal List<HirLocalId> Locals { get; } = [];
		internal List<HirLocalId> Parameters { get; } = [];

		internal HirScope Freeze()
		{
			return new HirScope(Id, Parent, Kind, Region, [.. Locals], [.. Parameters]);
		}
	}

	internal sealed record Publication(HirBody Body, ImmutableDictionary<CallExpressionSyntax, HirOperationId> Calls,
		ImmutableDictionary<LambdaExpressionSyntax, Publication> NestedBodies)
	{
		/// <summary>
		/// Exact syntax identities for the legacy backend adapter. They
		/// are not semantic operands of HIR and never authorize retention.
		/// </summary>
		internal bool HasUniqueCleanupNames { get; init; }
		internal ImmutableDictionary<HirLocalId, VariableDeclarationSyntax> HeapOwners { get; init; } = ImmutableDictionary<HirLocalId, VariableDeclarationSyntax>.Empty;
		internal ImmutableDictionary<HirLocalId, VariableDeclarationSyntax> CleanupDeclarations { get; init; } = ImmutableDictionary<HirLocalId, VariableDeclarationSyntax>.Empty;
		internal ImmutableDictionary<HirOperationId, HeapReturnSite> HeapReturnSites { get; init; } = ImmutableDictionary<HirOperationId, HeapReturnSite>.Empty;
		internal ImmutableDictionary<BinaryExpressionSyntax, HirOperationId> DestructorReplacements { get; init; }
			= ImmutableDictionary<BinaryExpressionSyntax, HirOperationId>.Empty;
		internal ImmutableDictionary<HirOperationId, SyntaxNode> HeapJumpSites { get; init; } = ImmutableDictionary<HirOperationId, SyntaxNode>.Empty;
		internal ImmutableDictionary<HirOperationId, ForEachStatementSyntax> StructuralIteratorSites { get; init; }
			= ImmutableDictionary<HirOperationId, ForEachStatementSyntax>.Empty;
		internal ImmutableDictionary<HirOperationId, (TryStatementSyntax Attempt, CallExpressionSyntax Call)> HeapErrorSites { get; init; }
			= ImmutableDictionary<HirOperationId, (TryStatementSyntax Attempt, CallExpressionSyntax Call)>.Empty;

		/// <summary>
		/// Set only after independent MIR inference and strict verification
		/// have completed; a provisional builder cannot publish this fact.
		/// </summary>
		internal bool HasInferredHeapReturns { get; init; }
	}

	/// <summary>
	/// The first failed capture boundary for an unpublished body.
	/// This is diagnostic context, never a substitute for verification.
	/// </summary>
	internal string? CaptureFailure { get; private set; }

	private Publication? Freeze(HirBody body)
	{
		if (body.DestructorOwner is not null && _cleanupDeclarations.Count != 0 && !_hasUniqueCleanupNames)
		{
			CaptureFailure ??= "Frozen HIR failed destructor cleanup name verification.";
			return null;
		}

		if (!HirVerifier.TryValidate(body, inferBackingTransfers, out var failure))
		{
			CaptureFailure ??= failure?.ToString() ?? "Frozen HIR failed structural verification.";
			return null;
		}

		return new Publication(body, _calls.ToImmutableDictionary(ReferenceEqualityComparer.Instance),
			_nestedBodies.ToImmutableDictionary(ReferenceEqualityComparer.Instance))
		{
			HasUniqueCleanupNames = _hasUniqueCleanupNames,
			HeapOwners = _heapOwners.ToImmutableDictionary(),
			CleanupDeclarations = _cleanupDeclarations.ToImmutableDictionary(),
			HeapReturnSites = _heapReturnSites.ToImmutableDictionary(),
			DestructorReplacements = _destructorReplacements.ToImmutableDictionary(ReferenceEqualityComparer.Instance),
			HeapJumpSites = _heapJumpSites.ToImmutableDictionary(),
			StructuralIteratorSites = _structuralIteratorSites.ToImmutableDictionary(),
			HeapErrorSites = _heapErrorSites.ToImmutableDictionary()
		};
	}

	internal Publication? Build(FunctionDeclarationSyntax declaration, FunctionSymbol callable, bool isConstructor = false, CallExpressionSyntax? delegation = null, bool isDestructor = false)
	{
		var receiverCount = callable.IsInstanceExtension || isConstructor ? 1 : 0;
		_bodyReturnType = callable.ReturnType.Identity;
		_constructorInitialization = isConstructor && delegation is null;
		_directHeapReturns = ownershipReady && !inferBackingTransfers ? context.GetDirectHeapReturnPlan(declaration) : null;
		if (!isConstructor && CaptureReferenceReturnStorage(callable.ReturnType))
		{
			_referenceReturn = callable.ReturnType.Identity;
		}

		// A leaf factory may publish its fresh result before the ownership
		// pass. Only direct fresh literal or selected factory returns are
		// captured here; existing-place consumption remains ownership-dependent.
		if (!ownershipReady && !isConstructor && !isDestructor && receiverCount == 0
			&& callable.CallableKind == CallableKind.Free && callable.SafetyTier == SafetyTier.Safe
			&& !callable.IsExtern && !callable.IsNativeAbi && !callable.IsExported && !callable.IsUnsafeBody
			&& callable.Parameters.All(parameter => IsScalar(parameter.Type))
			&& CaptureScalarResource(callable.ReturnType))
			_earlyFreshReturn = callable.ReturnType.Identity;

		if (declaration.Body is null || declaration.GenericParameters.Count != 0
			|| callable.DeclaredParameterStart != receiverCount || callable.TotalDeclaredParameterCount != declaration.Parameters.Count
			|| receiverCount == 1 && callable.Parameters[0].Type is not PointerTypeSymbol
			|| isDestructor && (isConstructor || !CaptureDestructorReceiver(callable))
			|| callable.Parameters.Any(parameter => !IsParameterStorage(parameter.Type))
			|| !(isConstructor ? CaptureConstructionStorage(callable.ReturnType) : _referenceReturn is not null || _earlyFreshReturn is not null || IsReturnStorage(callable.ReturnType) || CaptureNullableBackingReturn(callable.ReturnType) || ownershipReady && CaptureNullableReferenceOption(callable.ReturnType))
			|| isConstructor && (callable.Parameters[0].Type is not PointerTypeSymbol { IsMutable: true } destination || !destination.ReferencedType.Equals(callable.ReturnType))
			|| delegation is not null && !isConstructor)
			return null;

		_destructorOwner = isDestructor ? ((PointerTypeSymbol)callable.Parameters[0].Type).ReferencedType.Identity : null;
		_allowsUnsafe = callable.IsUnsafeBody || callable.SafetyTier == SafetyTier.Unsafe;

		HirNativeExport? nativeExport = null;
		if (callable.IsExported)
		{
			if (isConstructor || isDestructor || receiverCount != 0 || callable.IsVariadic
				|| callable.ExposeName is not { Length: > 0 } linkage
				|| (callable.CallingConvention ?? "C") != "C"
				|| !context.AbiPlans.TryGetSignature(callable.ReturnType, callable.Parameters.Select(parameter => parameter.Type).ToArray(),
					AbiSignatureKind.Native, callable.CallingConvention, callable.IsVariadic, out var exportPlan))
				return null;

			nativeExport = new HirNativeExport(linkage, exportPlan.Identity);
		}

		PushScope(HirScopeKind.Body);
		for (var index = 0; index < callable.Parameters.Count; index++)
		{
			var parameter = callable.Parameters[index];
			var origin = index < receiverCount ? (SyntaxNode)declaration : declaration.Parameters[index - receiverCount];
			if (!AddLocal(parameter.Name, parameter.Type, origin, true, false, out _, isSignatureParameter: true))
				return null;
		}

		HirOperationId? initializer = null;
		if (delegation is not null)
		{
			if (BindCall(delegation, isDelegation: true) is not { } invocation)
				return null;

			initializer = Add(new HirExpressionStatement(NextId(), Origin(delegation), invocation.Id)).Id;
		}

		if (!PrepareDeferActions(declaration.Body))
			return null;

		var root = BindRegion(declaration.Body, NewRegion(), nested: false, prefix: initializer);
		if (root is null)
			return null;

		if (bodyOrigin is not null)
		{
			root = root with { Origin = bodyOrigin };
		}

		var signature = Signature(callable);
		if (isConstructor)
			signature = signature with { ReturnType = TypeSymbol.Void.Identity };

		var body = new HirBody(_revision, signature, [.. _locals], root, [.. _operations])
		{
			SourceExtent = WrittenOrigin(declaration.Span),
			StorageShapes = _shapes.ToImmutable(),
			GlobalStorage = _globals.ToImmutable(),
			NativeExport = nativeExport,
			Receiver = receiverCount == 1 ? _locals[0].Id : null,
			ConstructorOwner = isConstructor ? callable.ReturnType.Identity : null,
			DestructorOwner = _destructorOwner,
			Delegation = initializer,
			AllowsUnsafe = _allowsUnsafe,
			NativeIntegerBits = context.Target.PointerBytes * 8
		};
		return Freeze(CompleteBody(body));
	}

	/// <summary>
	/// A destructor may inspect its existing resource through the receiver
	/// without admitting the resource as a copyable value. Scalar fields
	/// and finite owned child storage are described before ownership binding;
	/// child cleanup authority must still be proved from the checked body.
	/// </summary>
	private bool CaptureDestructorReceiver(FunctionSymbol callable)
	{
		if (!callable.IsInstanceExtension || callable.Parameters.Count != 1 || callable.ReturnType != TypeSymbol.Void
			|| callable.Parameters[0].Type is not PointerTypeSymbol { ReferencedType: StructTypeSymbol structure } reference
			|| !ReferenceEquals(context.Destructors.GetValueOrDefault(structure.Identity), callable)
			|| structure.Identity.IsDependent || !(structure.Identity.IsNominalDeclaration || structure.Identity.ConstructedArity > 0)
			|| !structure.IsLayoutComplete || structure.RequiresProducerLayout
			|| structure.ProjectOpenFields is not null || structure.EmbeddedType is not null || structure.IsCanonicalFormatter
			|| context.HasInvalidAggregateMembers(structure.Name, isUnion: false)
			|| structure.Fields.Any(field => field.IsCycleCut))
			return false;

		if (!_activeShapes.Add(structure.Identity))
			return false;

		try
		{
			foreach (var field in structure.Fields)
			{
				if (!CaptureOwnerMember(field.Type, allowBeforeOwnership: true))
					return false;
			}

			_shapes[structure.Identity] = new HirStructShape(structure.Identity,
				[.. structure.Fields.Select(field => new HirStorageField(field.Name, field.Type.Identity))])
			{
				Destructor = context.GetSelectedCallableIdentity(callable),
				IsSequentialLayout = structure.IsSequentialLayout
			};
			_shapes[reference.Identity] = new HirReferenceShape(reference.Identity, structure.Identity, reference.IsMutable);
			return true;
		}
		finally
		{
			_activeShapes.Remove(structure.Identity);
		}
	}

	/// <summary>
	/// Captures finite whole-resource storage. A custom destructor may
	/// own nested fields only when its checked local definition retains
	/// automatic child cleanup responsibility.
	/// </summary>
	private bool CaptureOwnedLocal(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return (ownershipReady || allowBeforeOwnership) && existing is HirStructShape && IsOwnedStorage(type.Identity);

		if ((!ownershipReady && !allowBeforeOwnership) || type is not StructTypeSymbol { IsLayoutComplete: true } structure
			|| structure.Identity.IsDependent || !(structure.Identity.IsNominalDeclaration || structure.Identity.ConstructedArity > 0)
			|| structure.RequiresProducerLayout || structure.ProjectOpenFields is not null
			|| structure.EmbeddedType is not null || structure.IsCanonicalFormatter
			|| context.HasInvalidAggregateMembers(structure.Name, isUnion: false)
			|| !OwnershipTypeFacts.NeedsDestruction(type, context) || !_activeShapes.Add(type.Identity))
		{
			return false;
		}

		try
		{
			var destructor = context.Destructors.GetValueOrDefault(type.Identity);
			if (structure.HasDestructor && destructor is null
				|| destructor is not null && structure.Fields.Any(field => OwnershipTypeFacts.NeedsDestruction(field.Type, context))
					&& !context.HasAutomaticDestructorChildren(destructor))
			{
				return false;
			}

			foreach (var field in structure.Fields)
			{
				if (field.IsCycleCut || !CaptureOwnerMember(field.Type, allowBeforeOwnership))
					return false;
			}

			_shapes.Add(type.Identity, new HirStructShape(type.Identity,
				[.. structure.Fields.Select(field => new HirStorageField(field.Name, field.Type.Identity))])
			{
				Destructor = destructor is null ? null : context.GetSelectedCallableIdentity(destructor),
				IsSequentialLayout = structure.IsSequentialLayout
			});
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	/// <summary>
	/// Detached fields contribute no owner state. The same frozen
	/// detached-storage predicate is used by final physical admission;
	/// pointer-bearing non-owning fields are not implicitly detached.
	/// </summary>
	private bool CaptureOwnerMember(TypeSymbol type, bool allowBeforeOwnership)
	{
		if (OwnershipTypeFacts.NeedsDestruction(type, context))
			return CaptureOwnedStorage(type, allowBeforeOwnership);

		return CaptureOptionPayload(type) && HirCopyableCallValue.SupportsDetachedStorage(type.Identity, _shapes);
	}

	/// <summary>
	/// Captures only the shape of a complete scalar-field resource before
	/// ordinary ownership binding. The actual formation and consumption
	/// must be checked separately; no existing-place move is admitted.
	/// </summary>
	private bool CaptureScalarResource(TypeSymbol type)
	{
		return type is StructTypeSymbol structure && context.Destructors.ContainsKey(type.Identity)
			&& structure.Fields.All(field => IsScalar(field.Type))
			&& CaptureOwnedLocal(type, allowBeforeOwnership: true);
	}

	/// <summary>
	/// A destructor-free struct remains an owner when one of its fields
	/// contains an owned value. The captured shape graph is acyclic.
	/// </summary>
	private bool IsOwnedStorage(TypeIdentity type)
	{
		if (type.Equals(TypeSymbol.String.Identity))
			return true;

		return _shapes.GetValueOrDefault(type) switch
		{
			HirStructShape structure => structure.Destructor is not null || structure.Fields.Any(field => IsOwnedStorage(field.Type)),
			HirArrayShape array => IsOwnedStorage(array.Element),
			HirOptionShape option => !option.IsNpo && IsOwnedStorage(option.Payload),
			HirResultShape result => IsOwnedStorage(result.Ok.Payload) || IsOwnedStorage(result.Err.Payload),
			HirUnionShape union => union.Variants.Any(variant => IsOwnedStorage(variant.Type)),
			_ => false
		};
	}

	/// <summary>
	/// Captures an owning local only when every nested storage shape has a
	/// concrete lifetime contract. Non-owning arrays use ordinary binding.
	/// </summary>
	private bool CaptureOwnedStorage(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		if ((!ownershipReady && !allowBeforeOwnership) || !OwnershipTypeFacts.NeedsDestruction(type, context))
		{
			return false;
		}

		if (type.Equals(TypeSymbol.String))
			return true;

		if (CaptureOwnedLocal(type, allowBeforeOwnership))
			return true;

		if (type is UnionTypeSymbol { IsUnsafe: false, IsNpoEligible: false })
			return (CaptureOption(type, allowBeforeOwnership) || CaptureResult(type, allowBeforeOwnership)
				|| CaptureTaggedUnion(type, allowBeforeOwnership)) && IsOwnedStorage(type.Identity);

		if (type is not ArrayTypeSymbol { Size: > 0 } array
			|| !(array.ElementType is StructTypeSymbol or UnionTypeSymbol || array.ElementType.Equals(TypeSymbol.String))
			|| !CaptureOwnedStorage(array.ElementType, allowBeforeOwnership))
			return false;

		_shapes.TryAdd(type.Identity, new HirArrayShape(type.Identity, array.ElementType.Identity, array.Size));
		return IsOwnedStorage(type.Identity);
	}

	private static bool IsScalar(TypeSymbol type)
	{
		return ScalarPrimitiveFacts.IsScalar(type.Identity);
	}

	private bool IsStorage(TypeSymbol type)
	{
		return IsScalar(type) || type.Equals(TypeSymbol.String) || _shapes.ContainsKey(type.Identity) || CaptureFixedArray(type) || CaptureOption(type) || CaptureResult(type) || CaptureEnum(type)
			|| type is StructTypeSymbol && CaptureOptionPayload(type) || CaptureTaggedUnion(type)
			|| CaptureDelegate(type) || CaptureReference(type) || CaptureRawPointer(type) || CaptureRawUnion(type) || CaptureSlice(type);
	}

	/// <summary>
	/// Freezes finite non-owning array storage using the existing logical
	/// payload domain, including nominal enum and aggregate elements.
	/// Owned arrays are admitted only through CaptureOwnedStorage.
	/// </summary>
	private bool CaptureFixedArray(TypeSymbol type)
	{
		if (type is not ArrayTypeSymbol { Size: > 0 } array)
			return false;

		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirArrayShape && !IsOwnedStorage(type.Identity);

		if (!_activeShapes.Add(type.Identity))
			return false;

		try
		{
			if (!CaptureOptionPayload(array.ElementType))
				return false;

			_shapes.Add(type.Identity, new HirArrayShape(type.Identity, array.ElementType.Identity, array.Size));
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	/// <summary>
	/// Safe reference parameters require a checked finite referent shape.
	/// Finite tagged Options use their selected nominal value type.
	/// Finite non-owning structs are transported by value; resource
	/// aggregates still require ownership and cleanup contracts.
	/// </summary>
	private bool IsParameterStorage(TypeSymbol type)
	{
		return IsScalar(type) || type.Equals(TypeSymbol.String) || CaptureReference(type) || CaptureOption(type) || CaptureResult(type) || CaptureEnum(type)
			|| CaptureDelegate(type) || CaptureSlice(type) || CaptureRawPointer(type)
			|| CaptureTaggedUnion(type) || CaptureRawUnion(type) || CaptureOwnedLocal(type)
			|| type is ArrayTypeSymbol && (CaptureOwnedStorage(type) || CaptureFixedArray(type)) || type is StructTypeSymbol && CaptureOptionPayload(type);
	}

	/// <summary>
	/// Captures non-owning slice transport with a concrete scalar element.
	/// Heap allocation and returned slice lifetime are not admitted here.
	/// </summary>
	private bool CaptureSlice(TypeSymbol type)
	{
		if (type is not SliceTypeSymbol slice || !(IsScalar(slice.ElementType) || slice.ElementType.Equals(TypeSymbol.String) || CaptureEnum(slice.ElementType)))
			return false;

		_shapes.TryAdd(type.Identity, new HirSliceShape(type.Identity, slice.ElementType.Identity));
		return true;
	}

	/// <summary>
	/// Captures raw-pointer transport separately from safe reference storage.
	/// Scalar and fixed-array pointees and opaque void pointers are admitted.
	/// The opaque pointer cannot be stepped or dereferenced.
	/// </summary>
	private bool CaptureRawPointer(TypeSymbol type)
	{
		if (type is not RawPointerTypeSymbol pointer)
			return false;

		var element = pointer.ElementType;
		var supported = element.Equals(TypeSymbol.Void) || IsScalar(element)
			|| element is ArrayTypeSymbol array && IsScalar(array.ElementType) && CaptureFixedArray(array)
			|| element is StructTypeSymbol && (_activeShapes.Contains(element.Identity)
				|| CaptureOptionPayload(element)
				|| ownershipReady && CaptureOwnedLocal(element));
		if (!supported)
			return false;

		_shapes.TryAdd(type.Identity, new HirRawPointerShape(type.Identity, element.Identity));
		return true;
	}

	/// <summary>
	/// Captures a safe reference parameter from its selected type, including
	/// ordinary bodies that do not have a reusable aggregate binding plan.
	/// An owner with only scalar fields may also be described before
	/// ownership analysis: a borrowed shape does not grant permission to
	/// copy or destroy it.
	/// </summary>
	private bool CaptureReference(TypeSymbol type)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirReferenceShape;

		if (type is not PointerTypeSymbol reference
			|| !(reference.ReferencedType is StructTypeSymbol && _activeShapes.Contains(reference.ReferencedType.Identity)
				|| IsScalar(reference.ReferencedType) || reference.ReferencedType.Equals(TypeSymbol.String)
				|| CaptureEnum(reference.ReferencedType) || CaptureFixedArray(reference.ReferencedType)
				|| CaptureOption(reference.ReferencedType) || CaptureResult(reference.ReferencedType)
				|| CaptureTaggedUnion(reference.ReferencedType) || CaptureOptionPayload(reference.ReferencedType)
				|| CaptureFormatter(reference.ReferencedType)
				|| ownershipReady && CaptureOwnedLocal(reference.ReferencedType)
				|| reference.ReferencedType is StructTypeSymbol leaf && leaf.Fields.All(field => IsScalar(field.Type))
					&& CaptureOwnedLocal(leaf, allowBeforeOwnership: true)))
			return false;

		_shapes.Add(type.Identity, new HirReferenceShape(type.Identity, reference.ReferencedType.Identity, reference.IsMutable));
		return true;
	}

	/// <summary>
	/// Captures the canonical sink without exposing its runtime layout.
	/// Only a reference parameter or a default local may supply a receiver.
	/// </summary>
	private bool CaptureFormatter(TypeSymbol type)
	{
		if (type is not StructTypeSymbol { IsCanonicalFormatter: true } || !type.Identity.IsNominalDeclaration)
			return false;

		_shapes.TryAdd(type.Identity, new HirFormatterShape(type.Identity));
		return _shapes[type.Identity] is HirFormatterShape;
	}

	/// <summary>
	/// Freezes the nominal delegate signature. Safe delegates transport
	/// finite copyable values; native delegates retain their scalar ABI.
	/// </summary>
	private bool CaptureDelegate(TypeSymbol type)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirDelegateShape;

		if (type is not DelegateTypeSymbol callable || type.Identity.IsDependent
			|| callable.IsTemplate && !callable.IsInstantiation || callable.OpenApplication is not null
			|| callable.ReturnType != TypeSymbol.Void && !CaptureDelegateValue(callable.ReturnType, callable.IsNative)
			|| callable.Parameters.Any(parameter => parameter.HasDefault || !CaptureDelegateValue(parameter.Type, callable.IsNative)))
			return false;

		AbiSignatureIdentity? nativeAbi = null;
		if (callable.IsNative)
		{
			if (!context.AbiPlans.TryGetSignature(callable.ReturnType, callable.Parameters.Select(parameter => parameter.Type).ToArray(),
				AbiSignatureKind.Native, callable.CallingConvention, false, out var plan))
				return false;

			nativeAbi = plan.Identity;
		}

		_shapes.Add(type.Identity, new HirDelegateShape(type.Identity, callable.ReturnType.Identity,
			[.. callable.Parameters.Select(parameter => parameter.Type.Identity)], nativeAbi));
		return true;
	}

	/// <summary>
	/// Captures only the finite value domain selected for this callable
	/// representation. No new native or partial-owner ABI is inferred.
	/// </summary>
	private bool CaptureDelegateValue(TypeSymbol type, bool native)
	{
		return native ? IsScalar(type) : CaptureOptionPayload(type) && HirCopyableCallValue.Supports(type.Identity, _shapes);
	}

	/// <summary>
	/// Consumes the checked function-group selection, not an overload lookup.
	/// A bound method retains its receiver borrow; no thunk or owner copy is
	/// synthesized here. Lambda formation has a separate capture contract.
	/// </summary>
	private HirValue? BindFunctionDelegate(ExpressionSyntax expression, TypeIdentity type)
	{
		if (_shapes.GetValueOrDefault(type) is not HirDelegateShape { NativeAbi: null } shape
			|| !context.Facts.FunctionConversions.TryGetValue(expression, out var target)
			|| target.IsVariadic || target.IsExtern
			|| target.IsNativeAbi || target.RequiresNoAliasPrecondition || target.SafetyTier != SafetyTier.Safe && !target.IsUnsafeBody
			|| target.IntrinsicName is not null || !target.ReturnType.Identity.Equals(shape.ReturnType)
			|| !target.DeclaredParameters.Select(parameter => parameter.Type.Identity).SequenceEqual(shape.Parameters))
			return null;

		if (target.DeclaredParameterStart == 0)
		{
			var thunk = new ScalarHirBuilder(context, filePath).BuildForwardingThunk(expression, type, target);
			return thunk is null ? null : Add(new HirFunctionDelegate(NextId(), Origin(expression), type, Signature(target), thunk));
		}

		if (expression is not MemberAccessExpressionSyntax member || !target.IsInstanceExtension
			|| target.DeclaredParameterStart != 1 || target.Parameters[0].Type is not PointerTypeSymbol { IsMutable: false } receiver
			|| !CaptureReference(receiver) || BindPlace(member.Expression) is not { } place)
			return null;

		if (_shapes.GetValueOrDefault(place.Type) is HirReferenceShape)
		{
			var reference = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
			if (Dereference(reference) is not { } referent)
				return null;

			place = referent;
		}

		if (!place.Type.Equals(receiver.ReferencedType.Identity))
			return null;

		var borrow = Add(new HirBorrow(NextId(), Origin(member.Expression), receiver.Identity, place.Id, false));
		var methodThunk = new ScalarHirBuilder(context, filePath).BuildForwardingThunk(expression, type, target);
		return methodThunk is null ? null : Add(new HirBoundMethodDelegate(NextId(), Origin(expression), type, Signature(target), borrow.Id, methodThunk));
	}

	/// <summary>
	/// Captures a static delegate's context-free forwarder from the same
	/// selected function conversion as ordinary delegate formation.
	/// Unsupported transport leaves the generated body unavailable.
	/// </summary>
	internal HirBody? BuildStaticForwardingThunk(ExpressionSyntax expression, DelegateTypeSymbol type, FunctionSymbol target)
	{
		if (type.IsNative || target.DeclaredParameterStart != 0 || target.IsVariadic || target.IsExtern
			|| target.IsNativeAbi || target.RequiresNoAliasPrecondition
			|| target.IntrinsicName is not null || target.SafetyTier != SafetyTier.Safe && !target.IsUnsafeBody
			|| !CaptureDelegate(type) || _shapes[type.Identity] is not HirDelegateShape { NativeAbi: null } shape
			|| !target.ReturnType.Identity.Equals(shape.ReturnType)
			|| !target.DeclaredParameters.Select(parameter => parameter.Type.Identity).SequenceEqual(shape.Parameters))
			return null;

		return BuildForwardingThunk(expression, type.Identity, target);
	}

	/// <summary>
	/// Materializes the selected forwarding call as an independent generated
	/// body. The hidden context is a logical slot, never a source argument
	/// or a physical pointer type invented by HIR.
	/// </summary>
	private HirBody? BuildForwardingThunk(ExpressionSyntax expression, TypeIdentity delegateType, FunctionSymbol target)
	{
		if (target.DeclaredParameterStart is < 0 or > 1 || !IsReturnStorage(target.ReturnType)
			|| OwnershipTypeFacts.NeedsDestruction(target.ReturnType, context)
			|| target.DeclaredParameters.Any(parameter => !IsParameterStorage(parameter.Type)
				|| OwnershipTypeFacts.NeedsDestruction(parameter.Type, context)))
			return null;

		var writtenOrigin = WrittenOrigin(expression.Span);
		var origin = HirOrigin.Generated(writtenOrigin, HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter);
		var targetSignature = Signature(target);
		var parameters = targetSignature.Parameters.RemoveRange(0, target.DeclaredParameterStart);
		PushScope(HirScopeKind.Forwarding);
		for (var index = 0; index < parameters.Length; index++)
		{
			if (!AddLocal($"arg{index}", parameters[index].Type, expression, true, false, out _, isSignatureParameter: true))
				return null;
		}

		HirLocalId? contextReceiver = null;
		HirReceiver? receiver = null;
		HirOperationId? receiverPlace = null;
		if (target.DeclaredParameterStart == 1)
		{
			if (target.Parameters[0].Type is not PointerTypeSymbol { IsMutable: false } reference
				|| !CaptureReference(reference) || !AddLocal("context", reference, expression, true, false, out var slot))
				return null;

			contextReceiver = slot.Id;
			var place = Add(new HirLocalPlace(NextId(), origin, slot.Type, slot.Id, false));
			var load = Add(new HirLoad(NextId(), origin, slot.Type, place.Id));
			if (Dereference(load) is not { } referent)
				return null;

			receiverPlace = referent.Id;
			receiver = new HirReceiver(reference.Identity, HirPassingMode.ReadOnlyReference, origin,
				new HirReceiverSource(HirReceiverKind.ExplicitValue, reference.Identity, false, "context"));
		}

		var arguments = ImmutableArray.CreateBuilder<HirOperationId>();
		var selected = ImmutableArray.CreateBuilder<HirCallArgument>();
		for (var index = 0; index < parameters.Length; index++)
		{
			var parameter = parameters[index];
			var operand = Add(new HirLocalReference(NextId(), origin, parameter.Type, _locals[index].Id));
			arguments.Add(operand.Id);
			selected.Add(new HirCallArgument(index + target.DeclaredParameterStart, parameter.Type, parameter.PassingMode, origin,
				null, new HirArgumentConversion(CallArgumentConversionKind.Identity, parameter.Type, parameter.Type)));
		}

		var selection = new HirCallSelection(targetSignature with { Parameters = parameters }, target.CallableKind,
			target.DeclaredParameterStart, false, false, false, parameters.Length, selected.ToImmutable(), receiver)
		{
			QueryRevision = context.SnapshotRevision
		};
		var call = Add(new HirCall(NextId(), origin, targetSignature.ReturnType, selection, arguments.ToImmutable(), receiverPlace));
		var statement = target.ReturnType.Equals(TypeSymbol.Void)
			? (HirOperation)Add(new HirExpressionStatement(NextId(), origin, call.Id))
			: Add(new HirReturn(NextId(), origin, call.Id));
		var signature = new HirSignature(context.AllocateThunkIdentity(), "delegate forwarder", targetSignature.ReturnType, parameters);
		var root = new HirRegion(NewRegion(), origin, [statement.Id]);
		SetCurrentScopeRegion(root.Id);
		var body = new HirBody(_revision, signature, [.. _locals], root, [.. _operations])
		{
			SourceExtent = writtenOrigin,
			StorageShapes = _shapes.ToImmutable(),
			ForwardingThunk = new HirForwardingThunk(delegateType, targetSignature, contextReceiver),
			NativeIntegerBits = context.Target.PointerBytes * 8
		};
		body = CompleteBody(body);
		return HirVerifier.IsValid(body) ? body : null;
	}

	/// <summary>
	/// Freezes native address formation using the exact successful contextual
	/// binding and the managed ABI signature. No overload is selected here.
	/// </summary>
	private HirNativeFunctionAddress? BindNativeAddress(UnaryExpressionSyntax expression)
	{
		if (!context.Facts.NativeFunctionAddresses.TryGetValue(expression, out var selected)
			|| !CaptureDelegate(selected.Delegate)
			|| _shapes[selected.Delegate.Identity] is not HirDelegateShape { NativeAbi: { } abi }
			|| selected.Function.DeclaredParameterStart != 0 || selected.Function.IsVariadic)
			return null;

		return Add(new HirNativeFunctionAddress(NextId(), Origin(expression), selected.Delegate.Identity, Signature(selected.Function), abi));
	}

	/// <summary>
	/// Uses the identifier bindings recorded while checking the selected
	/// lambda. The closure body is frozen independently of the parent body.
	/// The admitted capture domain is detached Copy values and read-only
	/// borrows of those values, without independent resource obligations.
	/// </summary>
	private HirLambda? BindLambda(LambdaExpressionSyntax lambda, TypeIdentity type)
	{
		if (!context.Facts.Lambdas.TryGetValue(lambda, out var binding)
			|| !binding.Delegate.Identity.Equals(type) || !CaptureDelegate(binding.Delegate)
			|| _shapes[type] is not HirDelegateShape { NativeAbi: null }
			|| binding.CaptureMode == LambdaCaptureMode.RefVar)
			return null;

		var captures = ImmutableArray.CreateBuilder<HirOperationId>();
		foreach (var capture in binding.CaptureSources)
		{
			if (!CaptureLambdaValue(capture.Type) || FindLocal(capture.Origin.Name) is not { } local
				|| !local.Type.Equals(capture.Type.Identity))
				return null;

			var origin = Origin(capture.Origin);
			if (binding.CaptureMode == LambdaCaptureMode.Ref)
			{
				var reference = context.GetReferenceType(capture.Type, isMutable: false);
				if (!CaptureReference(reference))
					return null;

				var place = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
				captures.Add(Add(new HirBorrow(NextId(), origin, reference.Identity, place.Id, false)).Id);
			}
			else
			{
				captures.Add(Add(new HirLocalReference(NextId(), origin, local.Type, local.Id)).Id);
			}
		}

		var child = new ScalarHirBuilder(context, filePath);
		if (child.BuildLambdaBody(lambda, binding) is not { } publication || !_nestedBodies.TryAdd(lambda, publication))
			return null;

		return Add(new HirLambda(NextId(), Origin(lambda), type, publication.Body, captures.ToImmutable()));
	}

	/// <summary>
	/// Captures the exact finite value shape for both sides of a closure
	/// environment, including safe delegate values and the read-only receiver
	/// reference captured by a lambda in a ref-receiver method. References
	/// inside a copied owned value still need a separate provenance or cleanup
	/// contract.
	/// </summary>
	private bool CaptureLambdaValue(TypeSymbol type)
	{
		if (type is DelegateTypeSymbol { IsNative: false } delegateType)
		{
			return CaptureDelegate(delegateType) && HirCopyableCallValue.SupportsDetachedStorage(type.Identity, _shapes);
		}

		if (type is PointerTypeSymbol { IsMutable: false })
		{
			return CaptureReference(type);
		}

		return CaptureOptionPayload(type) && HirCopyableCallValue.SupportsDetachedStorage(type.Identity, _shapes);
	}

	private Publication? BuildLambdaBody(LambdaExpressionSyntax lambda, LambdaBindingInfo binding)
	{
		if (lambda.Parameters.Count != binding.ParameterTypes.Count || !IsReturnStorage(binding.ReturnType))
			return null;

		_bodyReturnType = binding.ReturnType.Identity;
		PushScope(HirScopeKind.Lambda);
		var parameters = ImmutableArray.CreateBuilder<HirParameter>();
		for (var index = 0; index < lambda.Parameters.Count; index++)
		{
			var parameter = lambda.Parameters[index];
			var type = binding.ParameterTypes[index];
			if (!CaptureDelegateValue(type, native: false) || !AddLocal(parameter.Name, type, parameter, true, false, out _, isSignatureParameter: true))
				return null;

			parameters.Add(new HirParameter(type.Identity, null));
		}

		var slots = ImmutableArray.CreateBuilder<HirCaptureSlot>();
		foreach (var capture in binding.CaptureSources)
		{
			if (!CaptureLambdaValue(capture.Type) || !AddLocal(capture.Origin.Name, capture.Type, capture.Origin, true, false, out var local))
				return null;

			slots.Add(new HirCaptureSlot(local.Id, local.Type, binding.CaptureMode));
		}

		HirRegion? root;
		if (lambda.ExpressionBody is { } expression)
		{
			if (BindValue(expression) is not { } result)
				return null;
			result = LiftOptionValue(expression, result, binding.ReturnType.Identity);
			if (!result.Type.Equals(binding.ReturnType.Identity))
				return null;

			var statement = binding.ReturnType.Equals(TypeSymbol.Void)
				? (HirOperation)Add(new HirExpressionStatement(NextId(), Origin(expression), result.Id))
				: Add(new HirReturn(NextId(), Origin(expression), result.Id));
			root = new HirRegion(NewRegion(), Origin(lambda), [statement.Id]);
			SetCurrentScopeRegion(root.Id);
		}
		else
		{
			root = lambda.BlockBody is { } block && PrepareDeferActions(block)
				? BindRegion(block, NewRegion(), nested: false) : null;
		}

		if (root is null)
			return null;

		var signature = new HirSignature(context.GetLambdaIdentity(lambda), "lambda", binding.ReturnType.Identity, parameters.ToImmutable());
		return Freeze(CompleteBody(new HirBody(_revision, signature, [.. _locals], root, [.. _operations])
		{
			SourceExtent = WrittenOrigin(lambda.Span),
			StorageShapes = _shapes.ToImmutable(),
			GlobalStorage = _globals.ToImmutable(),
			LambdaOrigin = HirOrigin.Generated(Origin(lambda), HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody),
			CaptureSlots = slots.ToImmutable(),
			NativeIntegerBits = context.Target.PointerBytes * 8
		}));
	}

	private HirValue? BindTargetTypedCallable(ExpressionSyntax expression, TypeIdentity type)
	{
		if (expression is LambdaExpressionSyntax lambda)
			return BindLambda(lambda, type);

		if (context.Facts.FunctionConversions.ContainsKey(expression))
			return BindFunctionDelegate(expression, type);

		if (expression is UnaryExpressionSyntax { Operator: "&" } address
			&& context.Facts.NativeFunctionAddresses.ContainsKey(address)
			&& BindNativeAddress(address) is { } native && native.Type.Equals(type))
			return native;

		return null;
	}

	/// <summary>
	/// Native calls can produce unmanaged pointer words without granting a
	/// safe reference lifetime or admitting general delegate return transport.
	/// </summary>
	private bool IsCallReturnStorage(TypeSymbol type, bool isNative)
	{
		return IsReturnStorage(type) || !isNative && CaptureReferenceReturnStorage(type)
			|| !isNative && CaptureNullableReferenceOption(type)
			|| isNative && (CaptureRawPointer(type)
				|| type is DelegateTypeSymbol { IsNative: true } && CaptureDelegate(type));
	}

	/// <summary>
	/// A canonical nullable option over a finite non-owning reference
	/// descriptor is represented as a nullable reference value. Its returned
	/// origins are still proved independently by the checked body and MIR.
	/// </summary>
	private bool CaptureNullableReferenceOption(TypeSymbol type)
	{
		return type is UnionTypeSymbol { IsCanonicalOption: true, IsNpoEligible: true }
			&& CaptureOption(type)
			&& _shapes[type.Identity] is HirOptionShape { IsNpo: true } option
			&& _shapes.GetValueOrDefault(option.Payload) is HirReferenceShape reference
			&& IsReferenceResultReferent(reference.Referent);
	}

	/// <summary>
	/// Shares the finite reference result contract between ordinary callable
	/// bodies and their invocations. This does not infer returned provenance.
	/// </summary>
	private bool CaptureReferenceReturnStorage(TypeSymbol type)
	{
		return type is PointerTypeSymbol reference && CaptureReference(reference)
			&& IsReferenceResultReferent(reference.ReferencedType.Identity);
	}

	/// <summary>
	/// Recursively checks the finite, non-owning storage admitted for reference
	/// results. This does not establish the lifetime of the returned loan.
	/// </summary>
	private bool IsReferenceResultReferent(TypeIdentity type)
	{
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return Visit(type);

		bool Visit(TypeIdentity candidate)
		{
			if (ScalarPrimitiveFacts.IsScalar(candidate) || verified.Contains(candidate) || active.Contains(candidate))
				return true;

			active.Add(candidate);
			var valid = _shapes.GetValueOrDefault(candidate) switch
			{
				HirEnumShape => true,
				HirArrayShape array => Visit(array.Element),
				HirStructShape { Destructor: null } structure => structure.Fields.All(field => Visit(field.Type)),
				HirReferenceShape reference => Visit(reference.Referent),
				HirOptionShape { IsNpo: true } option => _shapes.GetValueOrDefault(option.Payload) is HirReferenceShape reference
					&& Visit(reference.Referent),
				_ => false
			};
			active.Remove(candidate);
			if (valid)
				verified.Add(candidate);

			return valid;
		}
	}

	/// <summary>
	/// Admits only checked direct heap-return definitions for NPO.
	/// General nullable call results and forwarding bodies still need
	/// their own returned provenance contract.
	/// </summary>
	private bool CaptureNullableBackingReturn(TypeSymbol type)
	{
		return (_directHeapReturns is not null || inferBackingTransfers) && CaptureNullableReferenceOption(type);
	}

	private bool IsReturnStorage(TypeSymbol type)
	{
		if (type is UnionTypeSymbol { IsNpoEligible: true })
			return false;

		return type == TypeSymbol.Void || IsScalar(type) || type.Equals(TypeSymbol.String) || CaptureOption(type) || CaptureResult(type) || CaptureEnum(type)
			|| CaptureRawPointer(type) || type is DelegateTypeSymbol { IsNative: true } && CaptureDelegate(type)
			|| CaptureTaggedUnion(type) || CaptureRawUnion(type) || CaptureOwnedLocal(type)
			|| type is ArrayTypeSymbol && (CaptureOwnedStorage(type) || CaptureFixedArray(type)) || type is StructTypeSymbol && CaptureOptionPayload(type);
	}

	/// <summary>
	/// Freezes the actual compiler-authorized Option declaration and its
	/// selected payload. This is not a source-name lookup or layout query.
	/// Owned payloads require ownership binding or a destructor receiver's
	/// shape-only capture. The latter grants no move or cleanup permission.
	/// </summary>
	private bool CaptureOption(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirOptionShape;

		if (type is not UnionTypeSymbol { IsCanonicalOption: true, IsLayoutComplete: true, IsUnsafe: false } option
			|| option.ProjectOpenFields is not null || option.Identity.IsDependent
			|| option.PayloadVariant is not { } some || option.NoneVariant is not { } none || !_activeShapes.Add(type.Identity))
			return false;

		try
		{
			if (!(option.IsNpoEligible ? CaptureReference(some.Type)
				: some.Type is DelegateTypeSymbol { IsNative: false } ? CaptureDelegate(some.Type) : CaptureTaggedPayload(some.Type, allowBeforeOwnership)))
				return false;

			var fields = option.Fields.ToArray();
			_shapes.Add(type.Identity, new HirOptionShape(type.Identity, some.Type.Identity, Array.IndexOf(fields, some), Array.IndexOf(fields, none))
			{
				IsNpo = option.IsNpoEligible
			});
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	/// <summary>
	/// Freezes finite payload storage directly from the already bound type.
	/// No member lookup or layout calculation is performed. Reference and
	/// owning payloads require additional lifetime and cleanup contracts.
	/// </summary>
	private bool CaptureOptionPayload(TypeSymbol type)
	{
		if (IsScalar(type) || type.Equals(TypeSymbol.String))
			return true;

		if (type is DelegateTypeSymbol)
			return CaptureDelegate(type);

		if (OwnershipTypeFacts.NeedsDestruction(type, context))
			return false;

		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirStructShape { Destructor: null } or HirOptionShape or HirResultShape or HirUnionShape or HirArrayShape or HirEnumShape or HirRawPointerShape;

		if (type is EnumTypeSymbol)
			return CaptureEnum(type);

		if (type is ArrayTypeSymbol)
			return CaptureFixedArray(type);

		if (type is RawPointerTypeSymbol)
			return CaptureRawPointer(type);

		if (type is UnionTypeSymbol union)
			return union.IsNpoEligible ? union.IsCanonicalOption && CaptureOption(type)
				: CaptureOption(type) || CaptureResult(type) || CaptureTaggedUnion(type);

		return CaptureNonOwningStruct(type, nativeFields: false);
	}

	/// <summary>
	/// Shares the logical field capture for ordinary aggregates and native objects.
	/// Native members have a separate representation contract.
	/// </summary>
	private bool CaptureNonOwningStruct(TypeSymbol type, bool nativeFields)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirStructShape { Destructor: null };

		if (type is not StructTypeSymbol { IsLayoutComplete: true } structure
			|| nativeFields && !structure.IsSequentialLayout
			|| type.Identity.IsDependent || !(type.Identity.IsNominalDeclaration || type.Identity.ConstructedArity > 0)
			|| structure.IsCanonicalFormatter
			|| structure.RequiresProducerLayout && !context.LayoutService.HasImportedPlan(structure)
			|| structure.ProjectOpenFields is not null || structure.HasDestructor
			|| OwnershipTypeFacts.NeedsDestruction(structure, context) || context.HasInvalidAggregateMembers(structure.Name, isUnion: false)
			|| !_activeShapes.Add(type.Identity))
			return false;

		try
		{
			var fields = ImmutableArray.CreateBuilder<HirStorageField>();
			foreach (var field in structure.Fields)
			{
				if (field.IsCycleCut || !(nativeFields ? CaptureNativeObjectStorage(field.Type)
					: CaptureRawPointer(field.Type) || CaptureOptionPayload(field.Type)
						|| field.Type is PointerTypeSymbol && CaptureReference(field.Type)))
					return false;

				fields.Add(new HirStorageField(field.Name, field.Type.Identity));
			}

			_shapes.Add(type.Identity, new HirStructShape(type.Identity, fields.ToImmutable()) { IsSequentialLayout = structure.IsSequentialLayout });
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	/// <summary>
	/// Admits finite owned payloads for checked ownership binding or
	/// shape-only capture of an existing destructor receiver.
	/// </summary>
	private bool CaptureTaggedPayload(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		return OwnershipTypeFacts.NeedsDestruction(type, context)
			? CaptureOwnedStorage(type, allowBeforeOwnership) : CaptureOptionPayload(type);
	}

	/// <summary>
	/// Reuses the attributed Result shape shared with checked try/catch
	/// binding. Owned payload transport does not imply consuming patterns.
	/// </summary>
	private bool CaptureResult(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirResultShape;

		if (type is not UnionTypeSymbol { IsLayoutComplete: true } result || result.ProjectOpenFields is not null
			|| result.Identity.IsDependent || HirResultShape.Capture(result) is not { } shape || !_activeShapes.Add(type.Identity))
			return false;

		try
		{
			var ok = result.Fields[shape.Ok.Ordinal].Type;
			var err = result.Fields[shape.Err.Ordinal].Type;
			if ((ok != TypeSymbol.Void && !CaptureResultPayload(ok, allowBeforeOwnership)) || !CaptureResultPayload(err, allowBeforeOwnership))
				return false;

			_shapes.Add(type.Identity, shape);
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	private bool CaptureResultPayload(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		return CaptureEnum(type) || CaptureTaggedPayload(type, allowBeforeOwnership);
	}

	/// <summary>
	/// Captures finite native-compatible overlapping fields without inventing a tag.
	/// Members must have a supported native object representation.
	/// </summary>
	private bool CaptureRawUnion(TypeSymbol type)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirRawUnionShape;

		if (type is not UnionTypeSymbol { IsUnsafe: true, IsLayoutComplete: true } union
			|| !type.Identity.IsNominalDeclaration || union.ProjectOpenFields is not null
			|| union.Fields.Count == 0 || context.HasInvalidAggregateMembers(union.Name, isUnion: true)
			|| !NativeAbiRepresentability.IsNativeAbiRepresentable(type, NativeAbiPosition.ForeignGlobalStorage)
			|| !_activeShapes.Add(type.Identity))
			return false;

		try
		{
			foreach (var field in union.Fields)
			{
				if (field.IsVoidVariant || !CaptureNativeObjectStorage(field.Type))
					return false;
			}

			_shapes.Add(type.Identity, new HirRawUnionShape(type.Identity,
				[.. union.Fields.Select(field => new HirStorageField(field.Name, field.Type.Identity))]));
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	/// <summary>
	/// Captures the supported logical members of an already checked native object.
	/// Physical offsets and transport classification remain outside HIR.
	/// </summary>
	private bool CaptureNativeObjectStorage(TypeSymbol type)
	{
		if (IsScalar(type))
			return true;

		if (type is ArrayTypeSymbol { Size: > 0 } array)
		{
			if (!CaptureNativeObjectStorage(array.ElementType))
				return false;

			_shapes.TryAdd(type.Identity, new HirArrayShape(type.Identity, array.ElementType.Identity, array.Size));
			return true;
		}

		return type switch
		{
			EnumTypeSymbol { HasExplicitStorageType: true } => CaptureEnum(type),
			RawPointerTypeSymbol => CaptureRawPointer(type),
			DelegateTypeSymbol { IsNative: true } => CaptureDelegate(type),
			StructTypeSymbol { IsSequentialLayout: true } => CaptureNonOwningStruct(type, nativeFields: true),
			UnionTypeSymbol { IsUnsafe: true } => CaptureRawUnion(type),
			_ => false
		};
	}

	/// <summary>
	/// Captures safe tagged storage and its selected logical variants.
	/// Raw unions and nullable references remain distinct representations.
	/// </summary>
	private bool CaptureTaggedUnion(TypeSymbol type, bool allowBeforeOwnership = false)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirUnionShape;

		if (type is not UnionTypeSymbol { IsUnsafe: false, IsLayoutComplete: true } union
			|| union.IsCanonicalOption || union.IsDeclaredResult || union.IsNpoEligible || union.ProjectOpenFields is not null
			|| type.Identity.IsDependent || !(type.Identity.IsNominalDeclaration || type.Identity.ConstructedArity > 0)
			|| union.Fields.Count == 0 || context.HasInvalidAggregateMembers(union.Name, isUnion: true)
			|| OwnershipTypeFacts.NeedsDestruction(union, context) && !ownershipReady && !allowBeforeOwnership || !_activeShapes.Add(type.Identity))
			return false;

		try
		{
			var variants = ImmutableArray.CreateBuilder<HirStorageField>();
			foreach (var variant in union.Fields)
			{
				if (!variant.IsVoidVariant && !CaptureTaggedPayload(variant.Type, allowBeforeOwnership))
					return false;

				variants.Add(new HirStorageField(variant.Name, variant.IsVoidVariant ? TypeSymbol.Void.Identity : variant.Type.Identity));
			}

			_shapes.Add(type.Identity, new HirUnionShape(type.Identity, variants.ToImmutable()));
			return true;
		}
		finally
		{
			_activeShapes.Remove(type.Identity);
		}
	}

	private bool CaptureEnum(TypeSymbol type)
	{
		if (_shapes.TryGetValue(type.Identity, out var existing))
			return existing is HirEnumShape;

		if (type is not EnumTypeSymbol enumeration || !type.Identity.IsNominalDeclaration)
			return false;

		var storage = enumeration.StorageType.Identity;
		if (storage.Primitive is not (PrimitiveKind.Byte or PrimitiveKind.SByte or PrimitiveKind.Short or PrimitiveKind.UShort
			or PrimitiveKind.Int or PrimitiveKind.UInt or PrimitiveKind.Long or PrimitiveKind.ULong or PrimitiveKind.Char)
			|| enumeration.IsFlags && ScalarPrimitiveFacts.IsSignedInteger(storage))
			return false;

		_shapes.Add(type.Identity, new HirEnumShape(type.Identity, storage, [.. enumeration.Variants.Select(variant => variant.Value)])
		{
			IsFlags = enumeration.IsFlags,
			HasExplicitStorageType = enumeration.HasExplicitStorageType
		});
		return true;
	}

	private HirOrigin Origin(SyntaxNode syntax)
	{
		return WrittenOrigin(syntax.Span);
	}

	/// <summary>
	/// Rejects a syntax node whose kind has no manifest row before any
	/// operation binding fallback can run. The failure is an internal
	/// dispatch invariant, never a source diagnostic or type guess.
	/// </summary>
	internal static void RequireKnownExecutableSyntax(SyntaxNode syntax, string producer)
	{
		HirSyntaxCoverageManifest.Require(syntax, producer);
	}

	private HirWrittenOrigin WrittenOrigin(TextSpan span)
	{
		return context.WrittenOrigin(filePath, span);
	}

	private HirOrigin GeneratedOrigin(SyntaxNode syntax, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return HirOrigin.Generated(Origin(syntax), purpose, role);
	}

	private HirOperationId NextId()
	{
		return new HirOperationId(_revision, _operations.Count);
	}

	private T Add<T>(T operation) where T : HirOperation
	{
		if (!HirOperationCatalog.TryGetDescriptor(operation.GetType(), out var descriptor) || !HirOperationCatalog.IsWellFormed(descriptor))
			throw new InvalidOperationException($"HIR operation '{operation.GetType().Name}' has no well-formed catalog descriptor.");

		var annotated = ((HirOperation)operation) with
		{
			ValueCategory = descriptor.ResultCategory,
			SafetyContext = _allowsUnsafe ? HirSafetyContext.CheckedUnsafe : HirSafetyContext.CheckedSafe,
			RequiredObligations = descriptor.RequiredObligations,
			DischargePhase = descriptor.DischargePhase,
			OriginId = new HirSourceOriginId(_revision, _operations.Count)
		};
		_operations.Add(annotated);
		return (T)annotated;
	}

	/// <summary>
	/// Pushes one lexical scope onto the builder stack and records its parent
	/// in the immutable scope tree draft.
	/// </summary>
	private ScopeDraft PushScope(HirScopeKind kind = HirScopeKind.Block)
	{
		var ordinal = _scopeDrafts.Count;
		var parent = _scopeIds.Count == 0 ? (HirScopeId?)null : _scopeIds.Peek();
		var id = new HirScopeId(_revision, ordinal);
		var draft = new ScopeDraft(id, parent, kind);
		_scopeDrafts.Add(draft);
		_scopeIds.Push(id);
		_scopes.Push([with(StringComparer.Ordinal)]);
		return draft;
	}

	private void PopScope()
	{
		_scopeIds.Pop();
		_scopes.Pop();
	}

	private void SetCurrentScopeRegion(HirRegionId region)
	{
		_scopeDrafts[_scopeIds.Peek().Ordinal].Region = region;
	}

	/// <summary>
	/// Completes a frozen body with its explicit identity, environment,
	/// substitution, scope tree, source map and generated-body requests before
	/// structural verification. No syntax keyed dictionary defines identity.
	/// </summary>
	private HirBody CompleteBody(HirBody body)
	{
		var scopeTree = _scopeDrafts.Select(draft => draft.Freeze()).ToImmutableArray();
		var parameters = _scopeDrafts.Count == 0 ? [] : _scopeDrafts[0].Parameters.ToImmutableArray();
		var sourceMap = body.Operations.Select((operation, index) =>
			new HirSourceMapEntry(new HirSourceOriginId(_revision, index), operation.Origin, operation.Id)).ToImmutableArray();
		var requests = ImmutableArray.CreateBuilder<HirGeneratedBodyRequest>();
		foreach (var publication in _nestedBodies.Values)
		{
			var nested = publication.Body;
			var origin = nested.LambdaOrigin ?? nested.Root.Origin;
			var purpose = origin is HirGeneratedOrigin generated ? generated.Purpose : HirGeneratedPurpose.GeneratedBody;
			var role = origin is HirGeneratedOrigin generatedRole ? generatedRole.Role : HirGeneratedRole.GeneratedBody;
			requests.Add(new HirGeneratedBodyRequest(nested.BodyInstanceId, nested.Signature.Callable, purpose, role, origin));
		}

		return body with
		{
			BodyInstanceId = _bodyInstanceId,
			EnvironmentId = _environmentId,
			DeclarationEnvironment = _declarationEnvironment,
			Substitution = _substitution,
			Parameters = parameters,
			ScopeTree = scopeTree,
			SourceMap = sourceMap,
			Status = HirBodyStatus.ValidConcrete,
			DiagnosticReferences = [],
			GeneratedBodyRequests = requests.ToImmutable()
		};
	}

	private bool AddLocal(string name, TypeSymbol type, SyntaxNode syntax, bool isParameter, bool isMutable, out HirLocal local, bool isSignatureParameter = false)
	{
		return AddLocal(name, type.Identity, syntax, isParameter, isMutable, out local, isSignatureParameter: isSignatureParameter);
	}

	private bool AddLocal(string name, TypeIdentity type, SyntaxNode syntax, bool isParameter, bool isMutable, out HirLocal local, bool isHeapAllocated = false, bool isDeferInvocationSlot = false, HirOrigin? origin = null, bool isSignatureParameter = false)
	{
		local = new HirLocal(new HirLocalId(_revision, _locals.Count), type, origin ?? Origin(syntax), isParameter, isMutable)
		{
			Name = name,
			IsHeapAllocated = isHeapAllocated,
			AllowsProjectionWrite = !isMutable && !isHeapAllocated
				&& (isParameter || syntax is VariableDeclarationSyntax { Type: not null, IsExplicitVal: false })
				&& _shapes.GetValueOrDefault(type) is HirStructShape { Destructor: null } or HirArrayShape or HirRawUnionShape
		};
		// The legacy emitter still addresses local backing flags by name.
		// Distinct HIR identities alone cannot make a reused name safe
		// until the backend consumes those identities directly. A verified
		// defer invocation slot is the non-heap destination of its synthetic
		// registration capture, not a second named allocation obligation.
		if (!isDeferInvocationSlot && !_inferenceLocalNames.TryAdd(name, syntax)
			&& !(_replayingHeapReturnSuffix && syntax is VariableDeclarationSyntax
				&& ReferenceEquals(_inferenceLocalNames[name], syntax)))
		{
			_hasUniqueCleanupNames = false;
			if (inferBackingTransfers)
				return false;
		}

		if (!_scopes.Peek().TryAdd(name, local))
			return false;

		_locals.Add(local);
		var scope = _scopeDrafts[_scopeIds.Peek().Ordinal];
		scope.Locals.Add(local.Id);
		if (isSignatureParameter)
		{
			scope.Parameters.Add(local.Id);
		}

		if (syntax is VariableDeclarationSyntax declaration && (isHeapAllocated || IsOwnedStorage(type)))
		{
			_cleanupDeclarations.Add(local.Id, declaration);
		}

		if (_nestedActionDepth > 0 && !isHeapAllocated && IsOwnedStorage(type))
		{
			_actionOwnedLocals.Add(local.Id);
		}

		return true;
	}

	/// <summary>
	/// Only lexical locals in the admitted scalar slice are supported. A
	/// global, member or unresolved name cannot become a local operation.
	/// </summary>
	private HirLocal? FindLocal(string name)
	{
		foreach (var scope in _scopes)
		{
			if (scope.TryGetValue(name, out var local))
				return local;
		}

		return null;
	}

	private HirRegionId NewRegion()
	{
		return new HirRegionId(_revision, _regionCount++);
	}

	/// <summary>
	/// Finds one already validated legacy copy of each source defer action.
	/// Finally exit copies are not independent source registrations.
	/// </summary>
	private bool PrepareDeferActions(BlockStatementSyntax body)
	{
		var registrations = new HashSet<DeferSite>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<SyntaxNode>();
		pending.Push(body);
		while (pending.TryPop(out var node))
		{
			if (node is LambdaExpressionSyntax or BlockStatementSyntax { IsFinallyExitCopy: true })
				continue;
			if (node is BlockStatementSyntax { DeferredAction: { } site } block)
			{
				if (block.IsDeferRegistration)
				{
					if (block.Statements.Count != 0 || !registrations.Add(site))
						return false;
				}
				else
				{
					_deferActions.TryAdd(site, block);
				}
			}

			foreach (var child in node.GetChildren().Reverse())
				pending.Push(child);
		}

		// A source registration after a definite transfer may have no
		// executable exit copy. Require an origin for every collected copy;
		// BindDefer separately requires a copy for each reachable registration.
		return _deferActions.Keys.All(registrations.Contains);
	}

	/// <summary>
	/// Binds the selected action once at its registration, with explicit
	/// snapshot identities. The action region is not executed at this point.
	/// </summary>
	private HirOperationId? BindDefer(BlockStatementSyntax registration, HirRegionId scope)
	{
		if (registration.DeferredAction is not { } site || !_deferActions.TryGetValue(site, out var action)
			|| !_boundDefers.Add(site))
			return null;

		var owner = scope;
		if (site.TargetLabel is { } label)
		{
			var found = false;
			foreach (var target in _targets)
			{
				if (target.Label != label)
					continue;

				owner = target.Region;
				found = true;
				break;
			}

			if (!found)
				return null;
		}

		var captures = ImmutableArray.CreateBuilder<HirLocalId>();
		foreach (var name in site.Captures)
		{
			if (FindLocal(name) is not { IsMutable: false, IsParameter: false } local
				|| !(ScalarPrimitiveFacts.IsScalar(local.Type) || local.Type.Equals(TypeSymbol.String.Identity)
					|| ownershipReady && IsOwnedStorage(local.Type)))
				return null;

			if (owner != scope && !ScalarPrimitiveFacts.IsScalar(local.Type)
				&& !(site.Stack is not null && CanTransportDeferOwner(local)))
				return null;

			captures.Add(local.Id);
		}

		var transfers = ImmutableArray.CreateBuilder<HirDeferOwnerCapture>();
		HirRegion? region;
		if (site.Stack is not null && site.Captures.Count != 0)
		{
			var slots = action.Statements.Take(site.Captures.Count).OfType<VariableDeclarationSyntax>().ToArray();
			if (!slots.Select(slot => slot.Name).SequenceEqual(site.Captures))
				return null;

			PushScope();
			try
			{
				for (var index = 0; index < slots.Length; index++)
				{
					var source = _locals[captures[index].Ordinal];
					if (!IsOwnedStorage(source.Type))
						continue;

					if (!CanTransportDeferOwner(source)
						|| !AddLocal(slots[index].Name, source.Type, slots[index], false, false, out var destination, isDeferInvocationSlot: true))
						return null;

					transfers.Add(new HirDeferOwnerCapture(source.Id, destination.Id));
				}

				action = new BlockStatementSyntax(action.Span, action.Statements.Skip(slots.Length).ToArray());
				region = BindRegion(action, NewRegion(), nested: false);
			}
			finally
			{
				PopScope();
			}
		}
		else
		{
			region = BindRegion(action, NewRegion());
		}

		if (region is null)
			return null;

		region = region with { OwnedCleanup = region.OwnedCleanup.AddRange(transfers.Select(capture => capture.Destination).Reverse()) };
		return Add(new HirDefer(NextId(), Origin(registration), owner, captures.ToImmutable(), region)
		{
			IsTargeted = site.TargetLabel is not null,
			OwnerCaptures = transfers.ToImmutable()
		}).Id;
	}

	/// <summary>
	/// Admits whole resources, direct arrays with an element-state plan,
	/// and tagged values whose payload needs no separate projection state.
	/// </summary>
	private bool CanTransportDeferOwner(HirLocal local)
	{
		return !local.IsHeapAllocated && ownershipReady
			&& HirDeferOwnerCapture.SupportsTransport(local.Type, _shapes);
	}

	/// <summary>
	/// Binds a source defer directly as a typed cleanup registration. Free
	/// local reads in the action are captured into immutable locals at the
	/// registration point; the action region observes those snapshots.
	/// </summary>
	private bool BindSourceDefer(DeferStatementSyntax syntax, HirRegionId currentRegion, ImmutableArray<HirOperationId>.Builder statements)
	{
		var owner = currentRegion;
		if (syntax.TargetLabel is { } label)
		{
			var found = false;
			foreach (var target in _targets)
			{
				if (target.Label != label)
				{
					continue;
				}

				owner = target.Region;
				found = true;
				break;
			}

			if (!found)
			{
				return false;
			}
		}

		var captures = new List<(string Name, IdentifierExpressionSyntax Site, HirLocal Source)>();
		if (!TryCollectDeferCaptures(syntax.Body, out captures))
		{
			return false;
		}

		var targeted = syntax.TargetLabel is not null;
		var captureLocals = ImmutableArray.CreateBuilder<HirLocalId>(captures.Count);
		var captureTargets = new List<(string Name, HirLocal Snapshot, bool Owned, HirOrigin Origin)>(captures.Count);
		foreach (var (name, site, source) in captures)
		{
			var scalar = ScalarPrimitiveFacts.IsScalar(source.Type) || source.Type.Equals(TypeSymbol.String);
			var owned = ownershipReady && IsOwnedStorage(source.Type);
			if (!scalar && !owned || owned && targeted && !CanTransportDeferOwner(source))
			{
				return false;
			}

			var origin = Origin(site);
			var captureName = $"__defer_snapshot_{_hiddenLocalCount++}";
			if (!AddLocal(captureName, source.Type, syntax, false, false, out var capture, isDeferInvocationSlot: true, origin: origin))
			{
				return false;
			}

			HirValue initializer = owned
				? CreateOwnedLocalMove(source, origin)
				: Add(new HirLocalReference(NextId(), origin, source.Type, source.Id));
			var declaration = Add(new HirDeclaration(NextId(), Origin(syntax), capture.Id, initializer.Id));
			statements.Add(declaration.Id);
			captureLocals.Add(capture.Id);
			captureTargets.Add((name, capture, owned, origin));
		}

		var actionBlock = syntax.Body as BlockStatementSyntax
			?? new BlockStatementSyntax(syntax.Body.Span, [syntax.Body]);
		var transfers = ImmutableArray.CreateBuilder<HirDeferOwnerCapture>();
		HirRegion? action = null;
		PushScope();
		try
		{
			_nestedActionDepth++;
			try
			{
				var scope = _scopes.Peek();
				foreach (var capture in captureTargets)
				{
					if (capture.Owned && targeted)
					{
						var destinationName = $"__defer_owner_{_hiddenLocalCount++}";
						if (!AddLocal(destinationName, capture.Snapshot.Type, syntax, false, false, out var destination,
							isDeferInvocationSlot: true, origin: capture.Origin))
						{
							return false;
						}

						_actionOwnedLocals.Add(destination.Id);
						transfers.Add(new HirDeferOwnerCapture(capture.Snapshot.Id, destination.Id));
						scope[capture.Name] = destination;
					}
					else
					{
						scope[capture.Name] = capture.Snapshot;
						if (capture.Owned)
						{
							_actionOwnedLocals.Add(capture.Snapshot.Id);
						}
					}
				}

				action = BindRegion(actionBlock, NewRegion(), nested: false);
			}
			finally
			{
				_nestedActionDepth--;
			}
		}
		finally
		{
			PopScope();
		}

		if (action is null)
		{
			return false;
		}

		if (transfers.Count != 0)
		{
			action = action with
			{
				OwnedCleanup = action.OwnedCleanup.AddRange(transfers.Select(capture => capture.Destination).Reverse())
			};
		}

		foreach (var frame in _cleanupFrames)
		{
			if (frame.Region == owner)
			{
				frame.HasDefer = true;
				break;
			}
		}

		var registration = Add(new HirDefer(NextId(), Origin(syntax), owner, captureLocals.ToImmutable(), action)
		{
			IsTargeted = targeted,
			OwnerCaptures = transfers.ToImmutable()
		});
		statements.Add(registration.Id);
		return true;
	}

	/// <summary>
	/// Forms a direct whole-owner move from an already bound local slot.
	/// The place and move share one source origin, and array moves retain
	/// the frozen element-state plan required by structural verification.
	/// </summary>
	private HirOwnedMove CreateOwnedLocalMove(HirLocal local, HirOrigin origin)
	{
		var place = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
		var arrayState = _shapes.GetValueOrDefault(local.Type) is HirArrayShape array
			? new OwnershipArrayStatePlan(array.Type, array.Element, array.Extent)
			: null;
		return Add(new HirOwnedMove(NextId(), origin, local.Type, place.Id)
		{
			ArrayState = arrayState
		});
	}

	/// <summary>
	/// Collects free local reads in one defer body in source order. A name
	/// declared inside the action is not a registration-time capture.
	/// </summary>
	private bool TryCollectDeferCaptures(SyntaxNode body, out List<(string Name, IdentifierExpressionSyntax Site, HirLocal Source)> captures)
	{
		captures = [];
		var declared = new HashSet<string>(StringComparer.Ordinal);
		CollectDeferDeclaredNames(body, declared);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var pending = new Stack<SyntaxNode>();
		pending.Push(body);
		while (pending.TryPop(out var node))
		{
			if (node is IdentifierExpressionSyntax identifier && !declared.Contains(identifier.Name) && seen.Add(identifier.Name)
				&& FindLocal(identifier.Name) is { } source)
			{
				captures.Add((identifier.Name, identifier, source));
			}

			var children = node.GetChildren().ToArray();
			for (var index = children.Length - 1; index >= 0; index--)
			{
				pending.Push(children[index]);
			}
		}

		return true;
	}

	/// <summary>
	/// Collects declaration names introduced inside a defer action body so
	/// local shadowing is not mistaken for a free-variable capture.
	/// </summary>
	private static void CollectDeferDeclaredNames(SyntaxNode node, HashSet<string> declared)
	{
		switch (node)
		{
			case VariableDeclarationSyntax declaration:
				declared.Add(declaration.Name);
				break;

			case ForEachStatementSyntax forEach:
				declared.Add(forEach.ItemName);
				break;

			case IsPatternExpressionSyntax pattern when pattern.BoundName is { } boundName:
				declared.Add(boundName);
				break;

			case SwitchCaseSyntax switchCase when switchCase.VariableName is { } caseName:
				declared.Add(caseName);
				break;

			case CatchLambdaExpressionSyntax lambda:
				declared.Add(lambda.ErrorName);
				break;
		}

		foreach (var child in node.GetChildren())
		{
			CollectDeferDeclaredNames(child, declared);
		}
	}

	/// <summary>
	/// The legacy rewriter wraps natural-fallthrough defer copies in a
	/// synthetic block. These copies have no independent HIR execution:
	/// their marked registration is the single source of the action.
	/// Only a group consisting entirely of known marked copies is omitted.
	/// </summary>
	private bool IsDeferExitGroup(SyntaxNode statement)
	{
		return statement is BlockStatementSyntax { DeferredAction: null } group && group.Statements.Count != 0
			&& group.Statements.All(child => child is BlockStatementSyntax { DeferredAction: { } site, IsDeferRegistration: false }
				&& _deferActions.ContainsKey(site));
	}

	/// <summary>
	/// Binds a lexical region using already selected child operations. Branch
	/// bodies must be blocks, matching the scope boundaries of validation.
	/// </summary>
	private HirRegion? BindRegion(BlockStatementSyntax block, HirRegionId id, bool nested = true, HirOperationId? prefix = null)
	{
		if (nested)
		{
			PushScope();
		}

		SetCurrentScopeRegion(id);
		var cleanupFrame = new CleanupFrame(id);
		_cleanupFrames.Add(cleanupFrame);
		var pendingPrelude = new List<HirOperationId>();
		_pendingRegionPreludes.Push((block.StreamInterpolationSegmentCount is null, pendingPrelude));
		var statements = ImmutableArray.CreateBuilder<HirOperationId>();
		_statementSinks.Push(statements);

		try
		{
			if (prefix is { } first)
				statements.Add(first);

			for (var index = 0; index < block.Statements.Count; index++)
			{
				var statement = block.Statements[index];
				if (statement is IfStatementSyntax branch
					&& (inferBackingTransfers && splitPredecessorReturns
						? FindInferencePredecessorSplit(block, index, branch)
						: HeapReturnSelection.FindSplit(block, index, _directHeapReturns)) is { } selected)
				{
					if (BindSplitBackingReturn(branch, selected.Returned, selected.Selection, selected.Suffix) is not { } split)
						return null;

					statements.Add(split.Id);
					break;
				}

				if (statement is BlockStatementSyntax { IsFinallyExitCopy: true } || IsDeferExitGroup(statement))
					continue;

				if (statement is DeferStatementSyntax sourceDefer)
				{
					if (!BindSourceDefer(sourceDefer, id, statements))
						return null;

					continue;
				}

				if (statement is IfStatementSyntax { Condition: UnaryExpressionSyntax { Operator: "!", Operand: IsPatternExpressionSyntax { BoundName: not null } pattern } } guard
					&& TrySwapNegatedPatternGuard(block, index, guard, pattern) is { } inverted)
				{
					if (BindStatement(inverted) is not { } invertedOperation)
					{
						CaptureFailure ??= $"Cannot capture negated pattern guard at source offset {guard.Span.Start}.";
						return null;
					}

					statements.Add(invertedOperation);
					break;
				}

				if (statement is BlockStatementSyntax { DeferredAction: { } site } deferred)
				{
					if (deferred.IsDeferRegistration)
					{
						if (BindDefer(deferred, id) is not { } registration)
							return null;

						statements.Add(registration);
					}
					else if (!_deferActions.ContainsKey(site))
					{
						return null;
					}

					continue;
				}

				if (BindStatement(statement) is not { } operation)
				{
					CaptureFailure ??= $"Cannot capture {statement.Kind} at source offset {statement.Span.Start}.";
					return null;
				}

				if (pendingPrelude.Count != 0)
				{
					statements.AddRange(pendingPrelude);
					pendingPrelude.Clear();
				}

				statements.Add(operation);
				if (LeavesRegion(_operations[operation.Ordinal]))
					break;
			}

			var cleanup = statements.Select(statement => _operations[statement.Ordinal]).Select(operation => operation switch
			{
				HirDeclaration declaration => (HirLocalId?)declaration.Local,
				HirHeapDeclaration allocation => allocation.Local,
				_ => null
			}).OfType<HirLocalId>().Where(IsCleanupLocal).Reverse();

			if (id.Ordinal == 0)
				cleanup = cleanup.Concat(_locals.Where(local => local.IsParameter
					&& IsOwnedStorage(local.Type) && !local.Type.Equals(TypeSymbol.String.Identity)).Reverse().Select(local => local.Id));

			return new HirRegion(id, Origin(block), statements.ToImmutable()) { OwnedCleanup = cleanup.ToImmutableArray() };
		}
		finally
		{
			_statementSinks.Pop();
			_cleanupFrames.Remove(cleanupFrame);
			_pendingRegionPreludes.Pop();
			if (nested)
			{
				PopScope();
			}
		}
	}

	/// <summary>
	/// A negated pattern condition exits its branch and continues in the
	/// enclosing block only when the matched variant was selected. Reorient
	/// it into a positive pattern branch whose matched arm is the remaining
	/// block or the explicit else clause, preserving the matched binding.
	/// </summary>
	private static IfStatementSyntax? TrySwapNegatedPatternGuard(BlockStatementSyntax block, int index,
		IfStatementSyntax guard, IsPatternExpressionSyntax pattern)
	{
		if (guard.ElseClause is { } alternative)
		{
			var negative = guard.ThenStatement as BlockStatementSyntax
				?? new BlockStatementSyntax(guard.ThenStatement.Span, [guard.ThenStatement]);
			return new IfStatementSyntax(guard.Span, pattern, alternative.Body, new ElseClauseSyntax(guard.Span, negative));
		}

		if (!StatementExits(guard.ThenStatement) || index + 1 >= block.Statements.Count)
			return null;

		var remaining = new BlockStatementSyntax(block.Span, block.Statements.Skip(index + 1).ToArray());
		var failedGuard = guard.ThenStatement as BlockStatementSyntax
			?? new BlockStatementSyntax(guard.ThenStatement.Span, [guard.ThenStatement]);
		return new IfStatementSyntax(guard.Span, pattern, remaining, new ElseClauseSyntax(guard.Span, failedGuard));
	}

	/// <summary>
	/// Recognizes the leaf control transfers that make a negated pattern
	/// guard a definite assignment of its matched binding on fallthrough.
	/// </summary>
	private static bool StatementExits(SyntaxNode statement)
	{
		return statement switch
		{
			ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
			BlockStatementSyntax block => block.Statements.Count > 0 && StatementExits(block.Statements[^1]),
			IfStatementSyntax branch when branch.ElseClause is { } alternative
				=> StatementExits(branch.ThenStatement) && StatementExits(alternative.Body),
			_ => false
		};
	}

	/// <summary>
	/// Executable regions omit the already validated source suffix after
	/// a definite transfer. Do not manufacture storage or registrations
	/// for a scope path that cannot execute. A labeled block or dispatch
	/// completes through a break only when a bound jump targets its exit.
	/// </summary>
	private bool LeavesRegion(HirOperation operation)
	{
		return operation switch
		{
			HirReturn or HirJump => true,
			HirWhile loop => HirControlCompletion.IsEndless(loop.Condition, loop.Body, _operations),
			HirFor loop => HirControlCompletion.IsEndless(loop.Condition, loop.Body, _operations),
			HirBlock block => EndsInTransfer(block.Body)
				&& (!block.IsBreakTarget || !HirControlCompletion.HasCompletingBreak(block.Body.Id, [block.Body], _operations)),
			HirIf { Else: { } alternative } branch => EndsInTransfer(branch.Then) && EndsInTransfer(alternative),
			HirSwitch dispatch => (dispatch.TrapUnmatched || dispatch.Arms.Any(arm => arm.VariantOrdinal is null))
				&& dispatch.Arms.All(arm => EndsInTransfer(arm.Body))
				&& !HirControlCompletion.HasCompletingBreak(dispatch.Exit, dispatch.Arms.Select(arm => arm.Body), _operations),
			HirTry attempt => attempt.Finally is { } cleanup && HirControlCompletion.CannotCompleteCleanup(cleanup, _operations)
				|| EndsInTransfer(attempt.Body) && attempt.Catches.All(handler => EndsInTransfer(handler.Body))
				&& attempt.ErrorAlternatives.All(error => attempt.Catches.Any(handler => handler.Pattern.VariantOrdinal is null
					&& (handler.Pattern.Error is null || handler.Pattern.Error.Equals(error)))),
			_ => false
		};

		bool EndsInTransfer(HirRegion region)
		{
			return HirControlCompletion.HasNonreturningFallthrough(region, _operations)
				|| !region.Statements.IsEmpty && LeavesRegion(_operations[region.Statements[^1].Ordinal]);
		}

	}

	private HirRegion? BindTarget(SyntaxNode statement, string? label, bool isLoop)
	{
		var id = NewRegion();
		_targets.Push((id, label, isLoop));
		try
		{
			if (statement is BlockStatementSyntax block)
				return BindRegion(block, id);

			// A bare declaration has no independently validated body scope.
			if (statement is VariableDeclarationSyntax)
				return null;

			return BindRegion(new BlockStatementSyntax(statement.Span, [statement]), id);
		}
		finally
		{
			_targets.Pop();
		}
	}

	private HirOperationId? BindJump(SyntaxNode syntax, string? label, bool isContinue)
	{
		// Existing unlabeled break semantics prioritize the active switch.
		if (!isContinue && label is null && _switchTargets.TryPeek(out var exit))
			return CaptureJump(exit);

		foreach (var target in _targets)
		{
			if ((isContinue || label is null) && !target.IsLoop)
				continue;

			if (label is not null && target.Label != label)
				continue;

			return CaptureJump(target.Region);
		}

		return null;

		HirOperationId CaptureJump(HirRegionId target)
		{
			var jump = Add(new HirJump(NextId(), Origin(syntax), target, isContinue));
			_heapJumpSites.Add(jump.Id, syntax);

			return jump.Id;
		}
	}

	private HirSignature Signature(FunctionSymbol callable)
	{
		return new HirSignature(context.GetSelectedCallableIdentity(callable), callable.Name, callable.ReturnType.Identity,
			[.. callable.Parameters.Select(parameter => new HirParameter(parameter.Type.Identity, parameter.DefaultArgument, BindingContext.PassingMode(parameter.Type))
			{
				ArrayState = callable.IsExported || callable.IsNativeAbi || callable.IsExtern ? null : context.AbiPlans.GetOwnershipArrayState(parameter.Type)
			})])
		{
			ReturnArrayState = callable.IsExported || callable.IsNativeAbi || callable.IsExtern ? null : context.AbiPlans.GetOwnershipArrayState(callable.ReturnType)
		};
	}

	internal HirOperationId? BindStatement(SyntaxNode statement)
	{
		RequireKnownExecutableSyntax(statement, nameof(BindStatement));
		var discardedCatch = statement switch
		{
			ExpressionStatementSyntax { Expression: CatchExpressionSyntax discarded } => discarded,
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax { Name: "_" }, Right: CatchExpressionSyntax discarded } } => discarded,
			_ => null
		};
		if (discardedCatch is not null && context.GetCatchExpressionPlan(discardedCatch) is { Seam: HirCatchSeam.Discard } discardPlan)
			return BindCatchDiscard(discardedCatch, discardPlan);

		if (statement is ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Right: CatchExpressionSyntax catcher } catchAssignment }
			&& context.GetCatchExpressionPlan(catcher) is { } catchPlan)
		{
			return BindCatchAssignment(statement, catchAssignment, catcher, catchPlan);
		}

		switch (statement)
		{
			case VariableDeclarationSyntax declaration:
				{
					if (!context.VariableSymbols.TryGetValue(declaration, out var symbol))
						return null;

					if (symbol.IsHeapAllocated)
						return BindHeapDeclaration(declaration, symbol);

					if (symbol.Type is SliceTypeSymbol)
						return null;

					if (symbol.Type is StructTypeSymbol { IsCanonicalFormatter: true })
					{
						if (declaration.Initializer is not null || !CaptureFormatter(symbol.Type)
							|| !AddLocal(symbol.Name, symbol.Type, declaration, false, symbol.IsMutable, out var sink))
							return null;

						return Add(new HirDeclaration(NextId(), Origin(statement), sink.Id, null)).Id;
					}

					if (OwnershipTypeFacts.NeedsDestruction(symbol.Type, context))
					{
						// The destructor is bound before the ordinary ownership
						// pass. Admit only a fresh, independent scalar-field leaf;
						// no consuming source or receiver ownership is inferred.
						if (!ownershipReady && _destructorOwner is { } owner)
						{
							if (symbol.Type.Identity.Equals(owner)
								|| !CaptureScalarResource(symbol.Type))
								return null;

							var initial = declaration.Initializer switch
							{
								StructInitializationExpressionSyntax fresh => (HirValue?)BindOwnedInitializer(fresh, symbol.Type.Identity),
								CallExpressionSyntax call => BindCall(call),
								CatchExpressionSyntax catchExpression => BindOwnedValue(catchExpression, symbol.Type.Identity),
								_ => null
							};
							if (initial is null || !initial.Type.Equals(symbol.Type.Identity)
								|| !AddLocal(symbol.Name, symbol.Type, declaration, false, symbol.IsMutable, out var independent))
								return null;

							return Add(new HirDeclaration(NextId(), Origin(statement), independent.Id, initial.Id)).Id;
						}

						if (!CaptureOwnedStorage(symbol.Type))
						{
							return null;
						}

						HirValue? initialized = null;
						if (declaration.Initializer is { } source)
						{
							initialized = BindOwnedValue(source, symbol.Type.Identity);
							if (initialized is null)
							{
								return null;
							}
						}
						else if (declaration.IsExplicitVal
							|| symbol.IsMutable && symbol.Type is not ArrayTypeSymbol
								&& OwnershipStructStatePlan.Create(symbol.Type.Identity, _shapes).IsEmpty)
						{
							return null;
						}
						else if (symbol.Type is StructTypeSymbol
							&& HirDefaultRecipe.FormsWithoutActiveResources(symbol.Type.Identity, _shapes))
						{
							initialized = Add(new HirFormDefault(NextId(), Origin(declaration), symbol.Type.Identity,
								FormationContextKind.General));
						}

						var localMutable = symbol.IsMutable || (declaration.Type is not null && !declaration.IsExplicitVal && _shapes.GetValueOrDefault(symbol.Type.Identity) is HirStructShape);
						if (!AddLocal(symbol.Name, symbol.Type, declaration, false, localMutable, out var owned))
							return null;

						return Add(new HirDeclaration(NextId(), Origin(statement), owned.Id, initialized?.Id)).Id;
					}

					if (!IsStorage(symbol.Type))
						return null;

					var value = declaration.Initializer switch
					{
						NullLiteralExpressionSyntax literal when symbol.Type is RawPointerTypeSymbol
							|| _shapes.GetValueOrDefault(symbol.Type.Identity) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null }
							=> Add(new HirRawNull(NextId(), Origin(literal), symbol.Type.Identity)),
						NullLiteralExpressionSyntax literal when _shapes.GetValueOrDefault(symbol.Type.Identity) is HirOptionShape option
							=> Add(new HirOptionValue(NextId(), Origin(literal), symbol.Type.Identity, option.NoneOrdinal, null)),
						BorrowExpressionSyntax borrow when _shapes.GetValueOrDefault(symbol.Type.Identity) is HirOptionShape { IsNpo: true } option
							=> BindBorrow(borrow, option.Payload) is { } borrowedPayload && borrowedPayload.Type.Equals(option.Payload)
								? Add(new HirOptionValue(NextId(), Origin(borrow), symbol.Type.Identity, option.SomeOrdinal, borrowedPayload.Id))
								: null,
						BorrowExpressionSyntax borrow => BindBorrow(borrow, symbol.Type.Identity),
						{ } initializer when initializer is LambdaExpressionSyntax || context.Facts.FunctionConversions.ContainsKey(initializer)
							=> BindTargetTypedCallable(initializer, symbol.Type.Identity),
						ArrayInitializationExpressionSyntax array when _shapes.GetValueOrDefault(symbol.Type.Identity) is HirArrayShape shape
							=> BindArrayInitializer(array, shape),
						ArrayReplicationExpressionSyntax replication when _shapes.GetValueOrDefault(symbol.Type.Identity) is HirArrayShape arrayShape
							=> BindArrayReplication(replication, symbol.Type.Identity, arrayShape.Element, arrayShape.Extent),
						{ } initializer => BindValue(initializer),
						_ => null
					};
					if (value is not null)
						value = ApplyBoundaryConversion(declaration, value);
					if (value is not null && !value.Type.Equals(symbol.Type.Identity))
						value = LiftOptionValue(declaration.Initializer, value, symbol.Type.Identity);
					if (value is not null && !value.Type.Equals(symbol.Type.Identity)
						&& _shapes.GetValueOrDefault(value.Type) is HirReferenceShape referencedDeclaration
						&& referencedDeclaration.Referent.Equals(symbol.Type.Identity)
						&& (ScalarPrimitiveFacts.IsScalar(symbol.Type.Identity) || _shapes.GetValueOrDefault(symbol.Type.Identity) is HirStructShape { Destructor: null }))
					{
						if (Dereference(value) is not { } referent)
							return null;

						value = Add(new HirLoad(NextId(), value.Origin, symbol.Type.Identity, referent.Id));
					}
					if (declaration.Initializer is not null && (value is null || !value.Type.Equals(symbol.Type.Identity)))
						return null;

					if (value is null && (!symbol.IsMutable && !(declaration.Type is not null && !declaration.IsExplicitVal
						&& _shapes.GetValueOrDefault(symbol.Type.Identity) is HirStructShape { Destructor: null } or HirArrayShape or HirRawUnionShape)
						|| symbol.Type.Equals(TypeSymbol.String)
						|| _shapes.GetValueOrDefault(symbol.Type.Identity) is HirDelegateShape))
						return null;

					// Reading an existing reference field copies its checked
					// descriptor, not the referent or the field's storage address.
					if (_shapes.GetValueOrDefault(symbol.Type.Identity) is HirReferenceShape
						&& value is not (HirBorrow or HirLocalReference or HirReferenceQualification
							or HirOptionPayload or HirCall { Selection: { IsNative: false, IsDelegate: false } })
						&& !(value is HirLoad load && _operations[load.Place.Ordinal] is HirFieldPlace field
							&& _operations[field.Receiver.Ordinal] is HirLocalPlace))
						return null;

					// Ordinary validation permits rebinding a local refvar T
					// without a separate var modifier. Keep that slot capability
					// distinct from the referent type and from parameter passing.
					var writableSlot = symbol.IsMutable
						|| symbol.Type is PointerTypeSymbol { IsMutable: true }
						|| (declaration.Type is not null && !declaration.IsExplicitVal
							&& _shapes.GetValueOrDefault(symbol.Type.Identity) is HirStructShape);
					if (!AddLocal(symbol.Name, symbol.Type, declaration, false, writableSlot, out var local))
						return null;

					return Add(new HirDeclaration(NextId(), Origin(statement), local.Id, value?.Id)).Id;
				}

			case TryStatementSyntax attempt:
				return BindTry(attempt);

			case UnsafeBlockStatementSyntax unsafeBlock:
				{
					_unsafeDepth++;
					try
					{
						var region = BindRegion(unsafeBlock.Body, NewRegion());
						return region is null ? null : Add(new HirBlock(NextId(), Origin(unsafeBlock), region, false, IsUnsafe: true)).Id;
					}
					finally
					{
						_unsafeDepth--;
					}
				}

			case BlockStatementSyntax block:
				{
					var region = BindRegion(block, NewRegion());
					return region is null ? null : Add(new HirBlock(NextId(), Origin(block), region, false)
					{
						StreamInterpolationSegmentCount = block.StreamInterpolationSegmentCount
					}).Id;
				}

			case LabeledBlockStatementSyntax labeled:
				{
					var region = BindTarget(labeled.Body, labeled.Label, false);
					return region is null ? null : Add(new HirBlock(NextId(), Origin(labeled), region, true)).Id;
				}

			case IfStatementSyntax { Condition: IsPatternExpressionSyntax { BoundName: not null } pattern } matched:
				return BindPatternBranch(matched, pattern);

			case IfStatementSyntax branch:
				{
					if (BindValue(branch.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
						|| BindBranch(branch.ThenStatement) is not { } thenRegion)
						return null;

					var elseRegion = branch.ElseClause is null ? null : BindRegion(branch.ElseClause.Body, NewRegion());
					if (branch.ElseClause is not null && elseRegion is null)
						return null;

					return Add(new HirIf(NextId(), Origin(branch), condition.Id, thenRegion, elseRegion)).Id;
				}

			case WhileStatementSyntax loop:
				{
					if (BindValue(loop.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
						|| BindTarget(loop.Body, loop.Label, true) is not { } region)
						return null;

					return Add(new HirWhile(NextId(), Origin(loop), condition.Id, region)).Id;
				}

			case ForStatementSyntax loop:
				return BindFor(loop);

			case ForEachStatementSyntax loop:
				return BindForeach(loop);

			case SwitchStatementSyntax dispatch:
				return BindSwitch(dispatch);

			case BreakStatementSyntax jump:
				return BindJump(jump, jump.TargetLabel, false);

			case ContinueStatementSyntax jump:
				return BindJump(jump, jump.Label, true);

			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax { Name: "_" } } discard }:
				return BindDiscard(discard, statement);

			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=" } assignment }:
				return BindAssignment(assignment)?.Id;

			case ReturnStatementSyntax ret:
				{
					var selection = _directHeapReturns?.GetValueOrDefault(ret);
					if (_directHeapReturns is not null && selection is null || selection is { SplitPredecessor: true })
						return null;

					if (selection?.ElseBackings is not null || inferBackingTransfers && splitConditionalReturns && ret.Expression is TernaryExpressionSyntax)
					{
						// A provisional split carries no selected owner. MIR
						// must infer each terminal set from its evaluated value.
						if (ret.Expression is not TernaryExpressionSyntax conditional
							|| BindValue(conditional.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
							|| BindBackingReturnArm(ret, conditional.ThenExpression, selection?.Backings ?? [], HeapReturnArm.Then) is not { } thenRegion
							|| BindBackingReturnArm(ret, conditional.ElseExpression, selection?.ElseBackings ?? [], HeapReturnArm.Else) is not { } elseRegion)
							return null;

						return Add(new HirIf(NextId(), Origin(ret), condition.Id, thenRegion, elseRegion)).Id;
					}

					if (_earlyFreshReturn is not null && ret.Expression is not (StructInitializationExpressionSyntax or CallExpressionSyntax))
						return null;

					var value = ret.Expression switch
					{
						StructInitializationExpressionSyntax fresh when _earlyFreshReturn is { } resource => BindOwnedInitializer(fresh, resource),
						null => null,
						BorrowExpressionSyntax borrow when _referenceReturn is { } reference => BindBorrow(borrow, reference),
						_ when _bodyReturnType is { } stringReturn && stringReturn.Equals(TypeSymbol.String.Identity)
							=> BindOwnedStringReturn(ret.Expression),
						_ => BindValue(ret.Expression)
					};
					if (value is not null)
						value = ApplyBoundaryConversion(ret, value);
					if (value is not null && ret.Expression is not null && _bodyReturnType is { } bodyReturnType)
						value = LiftOptionValue(ret.Expression, value, bodyReturnType);

					if (ret.Expression is not null && value is null)
						return null;

					var transferredBackings = ImmutableArray.CreateBuilder<HirLocalId>();
					if (selection is not null)
					{
						foreach (var owner in selection.Backings)
						{
							if (FindLocal(owner.Name) is not { IsHeapAllocated: true } local || local.Origin != Origin(owner))
								return null;

							transferredBackings.Add(local.Id);
						}
					}

					var localCatchDefers = ret.Expression is CatchExpressionSyntax { Lambda: { } catchLambda }
						&& ContainsDeferSyntax(catchLambda.Body);
					var hasSelectedFinally = _selectedFinallyDepth > 0;
					var anyDefers = hasSelectedFinally || _cleanupFrames.Any(frame => frame.HasDefer) || localCatchDefers;
					var stageReturn = anyDefers && ret.Expression is not null
						&& (hasSelectedFinally || ret.Expression is not IdentifierExpressionSyntax)
						&& ret.Expression is not NullLiteralExpressionSyntax
						&& ret.Expression is not VoidLiteralExpressionSyntax
						&& value is not null && !value.Type.Equals(TypeSymbol.Void.Identity);
					if (stageReturn)
					{
						var exprOrigin = Origin(ret.Expression!);
						var stagedName = $"__defer_ret_{_hiddenLocalCount++}";
						if (!AddLocal(stagedName, value!.Type, ret.Expression!, false, false, out var staged, isDeferInvocationSlot: true))
						{
							return null;
						}

						if (IsOwnedStorage(staged.Type))
						{
							var declaration = Add(new HirDeclaration(NextId(), exprOrigin, staged.Id, value.Id));
							_statementSinks.Peek().Add(declaration.Id);
							var stagedMove = CreateOwnedLocalMove(staged, exprOrigin);
							var movedReturn = Add(new HirReturn(NextId(), Origin(ret), stagedMove.Id)
							{
								TransferredBackings = transferredBackings.ToImmutable(),
								HasExactBackingSelection = selection is not null || inferBackingTransfers
							});
							_heapReturnSites.Add(movedReturn.Id, new HeapReturnSite(ret, HeapReturnArm.Single));
							return movedReturn.Id;
						}

						var stagedDeclaration = Add(new HirDeclaration(NextId(), exprOrigin, staged.Id, value.Id));
						var stagedReference = Add(new HirLocalReference(NextId(), exprOrigin, staged.Type, staged.Id));
						var stagedReturn = Add(new HirReturn(NextId(), Origin(ret), stagedReference.Id)
						{
							TransferredBackings = transferredBackings.ToImmutable(),
							HasExactBackingSelection = selection is not null || inferBackingTransfers
						});
						_heapReturnSites.Add(stagedReturn.Id, new HeapReturnSite(ret, HeapReturnArm.Single));
						var stagedRegion = new HirRegion(NewRegion(), Origin(ret), [stagedDeclaration.Id, stagedReturn.Id]);
						return Add(new HirBlock(NextId(), Origin(ret), stagedRegion, false)).Id;
					}

					var returned = Add(new HirReturn(NextId(), Origin(ret), value?.Id)
					{
						TransferredBackings = transferredBackings.ToImmutable(),
						HasExactBackingSelection = selection is not null || inferBackingTransfers
					});
					_heapReturnSites.Add(returned.Id, new HeapReturnSite(ret, HeapReturnArm.Single));

					return returned.Id;
				}

			case ExpressionStatementSyntax { Expression: UnaryExpressionSyntax unary }:
				return BindMutationStatement(unary, statement);

			case ExpressionStatementSyntax { Expression: OptionalChainExpressionSyntax chain }:
				{
					if (BindOptionalChain(chain) is not { } value || !IsDiscardableCallResult(value))
						return null;

					return Add(new HirExpressionStatement(NextId(), Origin(statement), value.Id)).Id;
				}

			case ExpressionStatementSyntax { Expression: AsmExpressionSyntax asm }:
				{
					if (BindInlineAsm(asm) is not { } assembly)
						return null;

					return Add(new HirExpressionStatement(NextId(), Origin(statement), assembly.Id)).Id;
				}

			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call } when context.Facts.FormatterInterpolations.TryGetValue(call, out var interpolation):
				return BindFormatterInterpolation(call, interpolation);

			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call } when context.Facts.FormattingOperations.TryGetValue(call, out var formatting):
				return formatting.Context == FormattingContextKind.FormatterWrite
					? BindFormatterValue(call, formatting) : BindConsoleFormat(call, formatting);

			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call }:
				{
					if (BindCall(call) is not { } value || !IsDiscardableCallResult(value))
						return null;

					return Add(new HirExpressionStatement(NextId(), Origin(statement), value.Id)).Id;
				}

			default:
				return null;
		}
	}

	/// <summary>
	/// Detects a deferred registration inside a source subtree without
	/// expanding or interpreting the defer statement.
	/// </summary>
	private static bool ContainsDeferSyntax(SyntaxNode node)
	{
		if (node is DeferStatementSyntax)
		{
			return true;
		}

		foreach (var child in node.GetChildren())
		{
			if (ContainsDeferSyntax(child))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Keeps heap backing ownership distinct from nominal value ownership.
	/// Scalar-field objects may have a selected whole-value destructor.
	/// Their backing is acquired before formation; publication makes the
	/// value live. Nested owning fields require separate partial-formation
	/// obligations and are not admitted by this path.
	/// </summary>
	private HirOperationId? BindHeapDeclaration(VariableDeclarationSyntax declaration, VariableSymbol symbol)
	{
		HirValue? operand;
		HirHeapKind kind;
		TypeIdentity allocated;
		TypeSymbol allocatedType;
		if (declaration.Initializer is HeapAllocationExpressionSyntax { Expression: StructInitializationExpressionSyntax initializer }
			&& symbol.Type is StructTypeSymbol structure && (CaptureOptionPayload(structure) || CaptureOwnedLocal(structure))
			&& _shapes.GetValueOrDefault(structure.Identity) is HirStructShape shape
			&& shape.SupportsHeapFormation(_shapes))
		{
			operand = BindValue(initializer);
			if (operand is not HirStructValue || !operand.Type.Equals(structure.Identity))
				return null;

			kind = HirHeapKind.Object;
			allocated = structure.Identity;
			allocatedType = structure;
		}
		else if (declaration.Initializer is HeapAllocationExpressionSyntax { Expression: CallExpressionSyntax constructor }
			&& symbol.Type is StructTypeSymbol constructedStructure && (CaptureOptionPayload(constructedStructure) || CaptureOwnedLocal(constructedStructure))
			&& _shapes.GetValueOrDefault(constructedStructure.Identity) is HirStructShape constructedShape
			&& constructedShape.SupportsHeapFormation(_shapes))
		{
			operand = BindValue(constructor);
			if (operand is not HirCall call || !operand.Type.Equals(constructedStructure.Identity)
				|| call.Selection.Receiver?.Source.Kind != HirReceiverKind.ConstructorDestination
				|| !call.Selection.Signature.ReturnType.Equals(constructedStructure.Identity))
				return null;

			kind = HirHeapKind.Object;
			allocated = constructedStructure.Identity;
			allocatedType = constructedStructure;
		}
		else if (declaration.Initializer is HeapArrayAllocationExpressionSyntax array
			&& symbol.Type is SliceTypeSymbol slice && CaptureSlice(slice))
		{
			operand = BindValue(array.CountExpression);
			if (operand is null || !operand.Type.Equals(TypeSymbol.Int.Identity))
				return null;

			kind = HirHeapKind.Array;
			allocated = slice.ElementType.Identity;
			allocatedType = slice.ElementType;
			if (!HirDefaultRecipe.FormsWithoutActiveResources(allocated, _shapes))
				return null;
		}
		else
		{
			return null;
		}

		if (!context.LayoutService.TryGetLayout(allocatedType, out var elementLayout)
			|| !context.LayoutService.TryComputeAllocationLayout(elementLayout,
				kind == HirHeapKind.Object ? 1 : 0, out _, out _))
			return null;

		if (!AddLocal(symbol.Name, symbol.Type.Identity, declaration, false, symbol.IsMutable, out var local, isHeapAllocated: true))
			return null;

		_heapOwners.Add(local.Id, declaration);

		return Add(new HirHeapDeclaration(NextId(), Origin(declaration), local.Id, kind, allocated, operand.Id,
			elementLayout.Size, elementLayout.Alignment, elementLayout.AuthoritativeAllocationStride,
			context.Target.LayoutProvenance)).Id;
	}

	/// <summary>
	/// Both value ownership and owning heap backing contribute to the same
	/// reverse lexical cleanup order.
	/// </summary>
	private bool IsCleanupLocal(HirLocalId id)
	{
		var local = _locals[id.Ordinal];
		return local.IsHeapAllocated || IsOwnedStorage(local.Type);
	}

	/// <summary>
	/// Binds a statement branch with its actual lexical declaration boundary.
	/// </summary>
	/// <summary>
	/// A checked conditional return with unequal backing sets is two
	/// terminal alternatives, not a merged value carrying both owners.
	/// Each arm keeps the ordinary return and lexical cleanup contract.
	/// </summary>
	private HirRegion? BindBackingReturnArm(ReturnStatementSyntax returned, ExpressionSyntax expression,
		IReadOnlyList<VariableDeclarationSyntax> selected, HeapReturnArm arm)
	{
		var result = BindBackingReturn(returned, expression, selected, arm);
		return result is null ? null : new HirRegion(NewRegion(), Origin(expression), [result.Id]);
	}

	/// <summary>
	/// Finds the finite syntax replay shape only. No origin or owner is
	/// selected here. Both branch scopes contain assignments only, and
	/// the suffix consists of reference copies or projected stores with
	/// no calls. The typed operations and actual backing sets are checked
	/// independently by the normal HIR and MIR verification.
	/// </summary>
	private (ReturnStatementSyntax Returned, HeapReturnSelection Selection, IReadOnlyList<SyntaxNode> Suffix)? FindInferencePredecessorSplit(
		BlockStatementSyntax block, int branchIndex, IfStatementSyntax branch)
	{
		if (!IsAssignmentArm(branch.ThenStatement)
			|| branch.ElseClause is { } alternative && !IsAssignmentArm(alternative.Body))
			return null;

		var suffix = new List<SyntaxNode>();
		for (var index = branchIndex + 1; index < block.Statements.Count; index++)
		{
			var statement = block.Statements[index];
			if (statement is ReturnStatementSyntax { Expression: IdentifierExpressionSyntax } returned)
				return (returned, new HeapReturnSelection([], []) { SplitPredecessor = true }, suffix.AsReadOnly());

			if (statement is VariableDeclarationSyntax { Initializer: IdentifierExpressionSyntax } copy
				&& context.VariableSymbols.TryGetValue(copy, out var symbol)
				&& !symbol.IsHeapAllocated && symbol.Type is PointerTypeSymbol)
			{
				suffix.Add(copy);
				continue;
			}

			if (statement is ExpressionStatementSyntax
				{ Expression: BinaryExpressionSyntax { Operator: "=", Left: MemberAccessExpressionSyntax } }
				&& !ContainsCall(statement))
			{
				suffix.Add(statement);
				continue;
			}

			return null;
		}

		return null;

		static bool IsAssignmentArm(SyntaxNode node)
		{
			return node switch
			{
				BlockStatementSyntax { DeferredAction: null, IsFinallyExitCopy: false } region => region.Statements.All(IsAssignment),
				_ => IsAssignment(node)
			};
		}

		static bool IsAssignment(SyntaxNode node)
		{
			return node is ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=" } }
				&& !ContainsCall(node);
		}

		static bool ContainsCall(SyntaxNode node)
		{
			return node is CallExpressionSyntax or LambdaExpressionSyntax || node.GetChildren().Any(ContainsCall);
		}
	}

	/// <summary>
	/// Places checked descriptor copies or projected stores and return
	/// on both original predecessors before provenance joins. The
	/// suffix introduces no ownership or cleanup obligation.
	/// </summary>
	private HirIf? BindSplitBackingReturn(IfStatementSyntax branch, ReturnStatementSyntax returned, HeapReturnSelection selection,
		IReadOnlyList<SyntaxNode> suffix)
	{
		if (returned.Expression is not IdentifierExpressionSyntax expression || selection.ElseBackings is not { } otherwise
			|| BindValue(branch.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
			|| BindBranch(branch.ThenStatement) is not { OwnedCleanup.IsEmpty: true } thenRegion
			|| AppendReturn(thenRegion, selection.Backings, HeapReturnArm.Then) is not { } thenArm)
			return null;

		var elseRegion = branch.ElseClause is { } alternative
			? BindRegion(alternative.Body, NewRegion()) : new HirRegion(NewRegion(), Origin(branch), []);
		if (elseRegion is not { OwnedCleanup.IsEmpty: true } || AppendReturn(elseRegion, otherwise, HeapReturnArm.Else) is not { } elseArm)
			return null;

		return Add(new HirIf(NextId(), Origin(branch), condition.Id, thenArm, elseArm));

		HirRegion? AppendReturn(HirRegion region, IReadOnlyList<VariableDeclarationSyntax> backings, HeapReturnArm arm)
		{
			PushScope();
			try
			{
				var statements = region.Statements.ToBuilder();
				_replayingHeapReturnSuffix = inferBackingTransfers;
				foreach (var statement in suffix)
				{
					if (BindStatement(statement) is not { } id)
						return null;

					switch (_operations[id.Ordinal])
					{
						case HirDeclaration declaration when _shapes.GetValueOrDefault(_locals[declaration.Local.Ordinal].Type) is HirReferenceShape
							&& !IsCleanupLocal(declaration.Local):
							break;

						case HirAssignment { RebindsReference: false } assignment
							when _operations[assignment.Place.Ordinal] is HirFieldPlace field && !IsOwnedStorage(field.Type):
							break;

						default:
							return null;
					}

					statements.Add(id);
				}

				if (BindBackingReturn(returned, expression, backings, arm) is not { } result)
					return null;

				_heapReturnSites[result.Id] = _heapReturnSites[result.Id] with { PredecessorStatements = suffix };
				statements.Add(result.Id);
				return region with { Statements = statements.ToImmutable() };
			}
			finally
			{
				_replayingHeapReturnSuffix = false;
				PopScope();
			}
		}
	}

	private HirReturn? BindBackingReturn(ReturnStatementSyntax returned, ExpressionSyntax expression,
		IReadOnlyList<VariableDeclarationSyntax> selected, HeapReturnArm arm)
	{
		var operand = expression is BorrowExpressionSyntax borrow && _referenceReturn is { } reference
			? BindBorrow(borrow, reference) : BindValue(expression);
		if (operand is null || ApplyBoundaryConversion(returned, operand) is not { } value)
			return null;

		var backings = ImmutableArray.CreateBuilder<HirLocalId>(selected.Count);
		foreach (var owner in selected)
		{
			if (FindLocal(owner.Name) is not { IsHeapAllocated: true } local || local.Origin != Origin(owner))
				return null;

			backings.Add(local.Id);
		}

		var result = Add(new HirReturn(NextId(), Origin(returned), value.Id)
		{
			TransferredBackings = backings.MoveToImmutable(),
			HasExactBackingSelection = true
		});
		_heapReturnSites.Add(result.Id, new HeapReturnSite(returned, arm));
		return result;
	}

	private HirRegion? BindBranch(SyntaxNode statement)
	{
		if (statement is BlockStatementSyntax block)
			return BindRegion(block, NewRegion());

		// A single statement has no separate declaration scope in ordinary
		// validation. Do not silently change the visibility of declarations.
		if (statement is VariableDeclarationSyntax)
			return null;

		return BindRegion(new BlockStatementSyntax(statement.Span, [statement]), NewRegion());
	}

	/// <summary>
	/// Copies the selected subject and logical variants from validation.
	/// By-value payload locals are scoped to their matching arm.
	/// </summary>
	private HirOperationId? BindSwitch(SwitchStatementSyntax syntax)
	{
		if (!context.Facts.SwitchSubjects.TryGetValue(syntax, out var selectedSubject)
			|| !IsStorage(selectedSubject.Owner)
			|| BindPatternSubject(syntax.Expression, selectedSubject.Source) is not { } subject)
			return null;

		var subjectType = selectedSubject.Owner;
		var arms = ImmutableArray.CreateBuilder<HirSwitchArm>();
		var exit = NewRegion();
		_switchTargets.Push(exit);
		try
		{
			foreach (var arm in syntax.Cases)
			{
				if (!context.Facts.SwitchCases.TryGetValue(arm, out var selected) || !selected.Owner.Equals(subjectType.Identity))
					return null;

				PushScope();
				try
				{
					HirLocalId? binding = null;
					if (arm.VariableName is { } name)
					{
						if (selected.Ordinal is null || selected.Binding is not { } type
							|| !(type is PointerTypeSymbol ? CaptureReference(type) : CaptureOptionPayload(type))
							|| !AddLocal(name, type, arm, false, false, out var local))
							return null;

						binding = local.Id;
					}

					if (BindRegion(new BlockStatementSyntax(arm.Span, arm.Body), NewRegion(), nested: false) is not { } region)
						return null;

					if (binding is { } boundLocal && IsCleanupLocal(boundLocal))
					{
						region = region with { OwnedCleanup = region.OwnedCleanup.Add(boundLocal) };
					}

					arms.Add(new HirSwitchArm(Origin(arm), selected.Ordinal, binding, region));
				}
				finally
				{
					PopScope();
				}
			}
		}
		finally
		{
			_switchTargets.Pop();
		}

		var trap = subjectType is EnumTypeSymbol && arms.All(arm => arm.VariantOrdinal is not null);
		return Add(new HirSwitch(NextId(), Origin(syntax), subjectType.Identity, subject.Id, exit, arms.ToImmutable(), trap)).Id;
	}

	/// <summary>
	/// Preserves an existing loan instead of materializing a detached subject.
	/// </summary>
	private HirVariantTest? BindVariantTest(IsPatternExpressionSyntax pattern)
	{
		if (!context.Facts.VariantTests.TryGetValue(pattern, out var test) || !IsStorage(test.Type)
			|| BindPatternSubject(pattern.Operand, test.Source) is not { } tested)
			return null;

		return Add(new HirVariantTest(NextId(), Origin(pattern), TypeSymbol.Bool.Identity, test.Type.Identity, test.Ordinal, tested.Id));
	}

	/// <summary>
	/// Admits direct matched-edge bindings only. Compound conditions and
	/// tagged reference promotion require additional flow contracts.
	/// </summary>
	private HirOperationId? BindPatternBranch(IfStatementSyntax branch, IsPatternExpressionSyntax pattern)
	{
		if (pattern.BoundName is not { } name || FindLocal(name) is not null
			|| !context.Facts.VariantTests.TryGetValue(pattern, out var selected) || selected.Binding is not { } type
			|| !(type is PointerTypeSymbol ? CaptureReference(type) : CaptureOptionPayload(type))
			|| BindVariantTest(pattern) is not { } condition)
			return null;

		HirRegion? thenRegion;
		HirLocal local;
		PushScope();
		try
		{
			if (!AddLocal(name, type, pattern, false, true, out local))
				return null;

			thenRegion = BindBranch(branch.ThenStatement);
		}
		finally
		{
			PopScope();
		}

		if (thenRegion is null)
			return null;

		if (IsCleanupLocal(local.Id))
		{
			thenRegion = thenRegion with { OwnedCleanup = thenRegion.OwnedCleanup.Add(local.Id) };
		}

		var elseRegion = branch.ElseClause is null ? null : BindRegion(branch.ElseClause.Body, NewRegion());
		if (branch.ElseClause is not null && elseRegion is null)
			return null;

		return Add(new HirIf(NextId(), Origin(branch), condition.Id, thenRegion, elseRegion) { PatternBinding = local.Id }).Id;
	}

	/// <summary>
	/// Retains the selected value or reference subject without copying a loan.
	/// </summary>
	private HirValue? BindPatternSubject(ExpressionSyntax expression, TypeSymbol source)
	{
		if (!IsStorage(source))
			return null;

		HirValue? value;
		if (expression is BorrowExpressionSyntax borrow)
		{
			value = BindBorrow(borrow, source.Identity);
		}
		else if (expression is IdentifierExpressionSyntax identifier
			&& FindLocal(identifier.Name) is { } local
			&& local.Type.Equals(source.Identity) && IsOwnedStorage(local.Type))
		{
			value = Add(new HirLocalReference(NextId(), Origin(identifier), local.Type, local.Id));
		}
		else
		{
			value = BindValue(expression);
		}

		return value is not null && value.Type.Equals(source.Identity) ? value : null;
	}

	private HirOperationId? BindConsoleFormat(CallExpressionSyntax call, ResolvedFormattingOperation operation)
	{
		if (operation.Context is not (FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine)
			|| call.Arguments.Count != 1 || CaptureFormatting(operation) is not { } selection
			|| BindFormattingValue(call.Arguments[0], selection.Type) is not { } value)
			return null;

		return Add(new HirConsoleFormat(NextId(), GeneratedOrigin(call, HirGeneratedPurpose.FormattingLowering, HirGeneratedRole.FormattingOperation), value.Id, operation.Context, selection)).Id;
	}

	/// <summary>
	/// Formats a borrowed value: owned composite locals and borrowed string
	/// fields stay read-only operands instead of transferring ownership into
	/// the formatting sink.
	/// </summary>
	private HirValue? BindFormattingValue(ExpressionSyntax expression, TypeIdentity type)
	{
		HirValue? value;
		if (type.Equals(TypeSymbol.String.Identity) || expression is MemberAccessExpressionSyntax)
		{
			value = BindValue(expression);
		}
		else if (IsOwnedStorage(type))
		{
			if (expression is not IdentifierExpressionSyntax identifier
				|| FindLocal(identifier.Name) is not { } local
				|| !local.Type.Equals(type))
				return null;

			value = Add(new HirLocalReference(NextId(), Origin(expression), local.Type, local.Id));
		}
		else
		{
			value = BindValue(expression);
		}

		return value is not null && value.Type.Equals(type) ? value : null;
	}

	/// <summary>
	/// Resolves only the lexical receiver of an already selected formatter
	/// call. Dotted projections and globals are not admitted by this seam.
	/// </summary>
	private HirLocal? FindFormatterReceiver(CallExpressionSyntax call)
	{
		if (!context.Facts.FormatterReceivers.TryGetValue(call, out var selected) || selected.IsGlobal || selected.ReceiverField is not null
			|| FindLocal(selected.Name) is not { } receiver || !receiver.Type.Equals(selected.Type.Identity))
			return null;

		return _shapes.GetValueOrDefault(receiver.Type) switch
		{
			HirFormatterShape => receiver,
			HirReferenceShape reference when _shapes.GetValueOrDefault(reference.Referent) is HirFormatterShape => receiver,
			_ => null
		};
	}

	private HirFormatterValue? BindFormatterSegment(ExpressionSyntax expression, ResolvedFormattingOperation operation)
	{
		var selection = CaptureFormatting(operation);
		if (selection is null)
			return null;

		if (BindFormattingValue(expression, selection.Type) is not { } value)
			return null;

		return new HirFormatterValue(value.Id, selection);
	}

	private HirValue? BindStringInterpolation(InterpolatedStringExpressionSyntax interpolation)
	{
		if (!context.Facts.StringInterpolations.TryGetValue(interpolation, out var operation))
			return null;

		var segments = ImmutableArray.CreateBuilder<HirFormatterSegment>();
		foreach (var segment in operation.Segments)
		{
			if (!segment.IsExpression)
			{
				if (segment.Expression is not null || segment.Operation is not null)
					return null;

				segments.Add(new HirFormatterText(segment.Text));
				continue;
			}

			if (segment.Expression is not { } expression || segment.Operation is not { } selected
				|| BindFormatterSegment(expression, selected) is not { } value)
				return null;

			segments.Add(value);
		}

		return Add(new HirStringInterpolation(NextId(), Origin(interpolation), TypeSymbol.String.Identity, segments.ToImmutable()));
	}

	private HirOperationId? BindFormatterValue(CallExpressionSyntax call, ResolvedFormattingOperation operation)
	{
		if (FindFormatterReceiver(call) is not { } receiver || call.Arguments.Count != 1
			|| BindFormatterSegment(call.Arguments[0], operation) is not { } value)
			return null;

		return Add(new HirFormatterWrite(NextId(), GeneratedOrigin(call, HirGeneratedPurpose.FormattingLowering, HirGeneratedRole.FormattingOperation), receiver.Id, [value])).Id;
	}

	/// <summary>
	/// Preserves the selected segment order rather than evaluating every
	/// expression before the first sink write.
	/// </summary>
	private HirOperationId? BindFormatterInterpolation(CallExpressionSyntax call, ResolvedFormatterInterpolationOperation interpolation)
	{
		if (FindFormatterReceiver(call) is not { } receiver || interpolation.Segments.Count == 0)
			return null;

		var segments = ImmutableArray.CreateBuilder<HirFormatterSegment>();
		foreach (var segment in interpolation.Segments)
		{
			if (!segment.IsExpression)
			{
				if (segment.Expression is not null || segment.Operation is not null)
					return null;

				segments.Add(new HirFormatterText(segment.Text));
				continue;
			}

			if (segment.Expression is not { } expression || segment.Operation is not { } operation
				|| BindFormatterSegment(expression, operation) is not { } value)
				return null;

			segments.Add(value);
		}

		return Add(new HirFormatterWrite(NextId(), GeneratedOrigin(call, HirGeneratedPurpose.FormattingLowering, HirGeneratedRole.FormattingOperation), receiver.Id, segments.ToImmutable())).Id;
	}

	/// <summary>
	/// Copies the resolver's recursive formatting selection, including the
	/// exact nominal payload and delimiters, without checking conformance again.
	/// </summary>
	private HirFormattingPlan? CaptureFormatting(ResolvedFormattingOperation operation)
	{
		var type = operation.ValueType;
		if (operation.TargetMethod is { } method)
		{
			if (!method.IsInstanceExtension || !IsStorage(type)
				|| method.Parameters.Count == 0 || method.Parameters[0].Type is not PointerTypeSymbol receiver
				|| !receiver.ReferencedType.Identity.Equals(type.Identity) || method.Parameters.Any(parameter => parameter.HasDefault))
				return null;

			if (operation.Kind == FormattingOperationKind.IStringable && method.Parameters.Count == 1
				&& method.ReturnType.Equals(TypeSymbol.String))
				return new HirMemberFormatting(type.Identity, operation.Kind, Signature(method), null);

			if (operation.Kind == FormattingOperationKind.IFormattable && method.Parameters.Count == 2
				&& method.ReturnType.Equals(TypeSymbol.Void)
				&& method.Parameters[1].Type is PointerTypeSymbol { IsMutable: true, ReferencedType: StructTypeSymbol { IsCanonicalFormatter: true } formatter }
				&& CaptureFormatter(formatter))
				return new HirMemberFormatting(type.Identity, operation.Kind, Signature(method), formatter.Identity);

			return null;
		}

		if (operation.Kind == FormattingOperationKind.Primitive && IsScalar(type))
			return new HirPrimitiveFormatting(type.Identity);

		if (operation.Kind == FormattingOperationKind.String && type.Equals(TypeSymbol.String))
			return new HirStringFormatting(type.Identity);

		if (operation.Kind == FormattingOperationKind.Option && CaptureOption(type)
			&& _shapes[type.Identity] is HirOptionShape option && operation.Payload is { } payload
			&& CaptureFormatting(payload) is { } selectedPayload && selectedPayload.Type.Equals(option.Payload)
			&& operation.OpenText is { } open && operation.CloseText is { } close && operation.AlternateText is { } none)
			return new HirOptionFormatting(type.Identity, option.SomeOrdinal, option.NoneOrdinal, selectedPayload, open, close, none);

		if (operation.Kind == FormattingOperationKind.Result && CaptureResult(type)
			&& _shapes[type.Identity] is HirResultShape result && operation.SuccessPayload is { } success && operation.ErrorPayload is { } error
			&& CaptureFormatting(success) is { } selectedSuccess && CaptureFormatting(error) is { } selectedError
			&& selectedSuccess.Type.Equals(result.Ok.Payload) && selectedError.Type.Equals(result.Err.Payload)
			&& operation.OpenText is { } okOpen && operation.AlternateOpenText is { } errOpen && operation.CloseText is { } resultClose)
			return new HirResultFormatting(type.Identity, result.Ok.Ordinal, result.Err.Ordinal, selectedSuccess, selectedError, okOpen, errOpen, resultClose);

		return null;
	}

	/// <summary>
	/// Attaches the selected Result plan to ordinary lexical regions. No
	/// synthetic default slots, exception mechanism or new cleanup rules
	/// are introduced. Checked Err edges refer to the already registered
	/// actions of the success region rather than cloned cleanup bodies.
	/// </summary>
	private HirOperationId? BindTry(TryStatementSyntax syntax)
	{
		if (context.GetTryPlan(syntax) is not { } plan || plan.Origin != Origin(syntax)
			|| plan.Catches.Length != syntax.CatchClauses.Count || plan.HasFinally != (syntax.FinallyBody is not null)
			|| plan.Steps.Any(step => step.StatementOrdinal < 0 || step.StatementOrdinal >= syntax.Body.Statements.Count)
			|| plan.Steps.Select(step => step.StatementOrdinal).Distinct().Count() != plan.Steps.Length)
			return null;

		var steps = plan.Steps.ToDictionary(step => step.StatementOrdinal);
		var controlScope = NewRegion();
		var bodyId = NewRegion();
		var statements = ImmutableArray.CreateBuilder<HirOperationId>();
		var hasFinally = syntax.FinallyBody is not null;
		var bodyFrame = new CleanupFrame(bodyId);
		_cleanupFrames.Add(bodyFrame);
		if (hasFinally)
		{
			_selectedFinallyDepth++;
		}

		PushScope();
		_statementSinks.Push(statements);
		try
		{
			for (var index = 0; index < syntax.Body.Statements.Count; index++)
			{
				var statement = syntax.Body.Statements[index];
				if (statement is BlockStatementSyntax { IsFinallyExitCopy: true } || IsDeferExitGroup(statement))
					continue;

				if (statement is DeferStatementSyntax sourceDefer)
				{
					if (!BindSourceDefer(sourceDefer, bodyId, statements))
						return null;

					continue;
				}

				if (statement is BlockStatementSyntax { DeferredAction: { } site } deferred)
				{
					if (deferred.IsDeferRegistration)
					{
						if (BindDefer(deferred, bodyId) is not { } registration)
							return null;

						statements.Add(registration);
					}
					else if (!_deferActions.ContainsKey(site))
					{
						return null;
					}

					continue;
				}

				HirOperationId? operation;
				if (steps.TryGetValue(index, out var step))
				{
					var errorDefers = step.Disposition == HirResultDisposition.Raw ? ImmutableArray<HirOperationId>.Empty
						: [.. statements.Select(id => _operations[id.Ordinal]).OfType<HirDefer>()
							.Where(defer => defer.Scope == bodyId).Reverse().Select(defer => defer.Id)];
					if (!errorDefers.Select(id => ((HirDefer)_operations[id.Ordinal]).Action.Origin).SequenceEqual(step.ErrorCleanup))
						return null;

					operation = BindTryStep(syntax, statement, step with { StatementOrdinal = statements.Count }, errorDefers);
				}
				else
				{
					operation = BindStatement(statement);
				}

				if (operation is null)
					return null;

				statements.Add(operation.Value);
				if (LeavesRegion(_operations[operation.Value.Ordinal]))
					break;
			}
		}
		finally
		{
			_statementSinks.Pop();
			PopScope();
		}

		// The checked branch remains executable even when its Err cannot
		// leave the success scope. Only errors that can finish their exit
		// actions need a dispatch destination.
		var reachableErrors = statements.Select(id => _operations[id.Ordinal]).OfType<HirTryStep>()
			.Where(step => step.Selection.Disposition != HirResultDisposition.Raw
				&& !step.ErrorDefers.Any(id => HirControlCompletion.CannotCompleteCleanup(((HirDefer)_operations[id.Ordinal]).Action, _operations)))
			.Select(step => step.Selection.Shape.Err.Payload).Distinct().ToImmutableArray();
		if (reachableErrors.Any(error => !plan.ErrorAlternatives.Contains(error)))
			return null;

		var ownedCleanup = statements.Select(id => _operations[id.Ordinal]).Select(operation => operation switch
		{
			HirDeclaration declaration => declaration.Local,
			HirHeapDeclaration allocation => allocation.Local,
			HirTryStep step => step.Local,
			_ => null
		}).OfType<HirLocalId>().Where(IsCleanupLocal).Reverse().ToImmutableArray();
		var body = new HirRegion(bodyId, Origin(syntax.Body), statements.ToImmutable()) { OwnedCleanup = ownedCleanup };
		var catches = ImmutableArray.CreateBuilder<HirCatchRegion>();
		for (var index = 0; index < syntax.CatchClauses.Count; index++)
		{
			var clause = syntax.CatchClauses[index];
			var pattern = plan.Catches[index];
			if (pattern.Origin != Origin(clause) || pattern.Binding != clause.BindingName)
				return null;

			if (reachableErrors.IsEmpty || pattern.Error is { } selectedError && !reachableErrors.Contains(selectedError))
				continue;

			PushScope();
			try
			{
				HirLocalId? binding = null;
				if (pattern.Binding is { } name)
				{
					if (pattern.Error is not { } bindingType || !AddLocal(name, bindingType, clause, false, false, out var local))
						return null;

					binding = local.Id;
				}

				if (BindRegion(clause.Body, NewRegion(), nested: false) is not { } handler)
					return null;

				if (binding is { } owner && IsCleanupLocal(owner))
					handler = handler with { OwnedCleanup = handler.OwnedCleanup.Add(owner) };

				catches.Add(new HirCatchRegion(pattern, binding, handler));
			}
			finally
			{
				PopScope();
			}
		}

		if (hasFinally)
		{
			_selectedFinallyDepth--;
		}

		_cleanupFrames.Remove(bodyFrame);
		var cleanup = syntax.FinallyBody is { } finallyBody ? BindRegion(finallyBody, NewRegion()) : null;
		if (syntax.FinallyBody is not null && cleanup is null)
			return null;

		return Add(new HirTry(NextId(), Origin(syntax), controlScope, body, catches.ToImmutable(), cleanup, reachableErrors)).Id;
	}

	/// <summary>
	/// The direct statement seam determines storage, but the existing plan
	/// determines whether that storage receives the raw Result or Ok.
	/// </summary>
	private HirOperationId? BindTryStep(TryStatementSyntax attempt, SyntaxNode statement, HirResultStep step, ImmutableArray<HirOperationId> errorDefers)
	{
		var syntax = statement switch
		{
			VariableDeclarationSyntax { Initializer: CallExpressionSyntax initializer } => initializer,
			ExpressionStatementSyntax { Expression: CallExpressionSyntax invocation } => invocation,
			ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Right: CallExpressionSyntax invocation } } => invocation,
			_ => null
		};
		if (syntax is null || BindCall(syntax) is not { } call || !ReferenceEquals(call.Selection, step.Selection)
			|| call.Origin != step.Origin || _shapes.GetValueOrDefault(call.Type) is not HirResultShape shape || shape != step.Shape)
			return null;

		var consumed = step.Disposition == HirResultDisposition.Raw ? shape.Type : shape.Ok.Payload;
		HirLocalId? destination = null;
		HirOperationId? place = null;
		switch (statement)
		{
			case VariableDeclarationSyntax declaration when step.Disposition != HirResultDisposition.CheckedDiscard:
				if (!context.VariableSymbols.TryGetValue(declaration, out var symbol) || symbol.IsHeapAllocated || symbol.IsRawPointer
					|| !symbol.Type.Identity.Equals(consumed) || !IsStorage(symbol.Type)
					|| !AddLocal(symbol.Name, symbol.Type, declaration, false, symbol.IsMutable, out var local))
					return null;

				destination = local.Id;
				break;

			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax { Name: "_" } } }:
			case ExpressionStatementSyntax { Expression: CallExpressionSyntax }:
				if (step.Disposition != HirResultDisposition.CheckedDiscard)
					return null;

				break;

			case ExpressionStatementSyntax { Expression: BinaryExpressionSyntax assignment } when step.Disposition != HirResultDisposition.CheckedDiscard:
				if (!context.Facts.BinaryExpressions.TryGetValue(assignment, out var selected) || !selected.IsSuccess
					|| selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
					|| selected.LeftConversion is not { IsIdentity: true } || selected.RightConversion is not { IsIdentity: true }
					|| BindPlace(assignment.Left) is not { IsWritable: true } target || !target.Type.Equals(consumed))
					return null;

				place = target.Id;
				break;

			default:
				return null;
		}

		if (step.Disposition != HirResultDisposition.CheckedDiscard && !consumed.Equals(step.Destination))
			return null;

		var operation = Add(new HirTryStep(NextId(), Origin(statement), step, call.Id, destination, place) { ErrorDefers = errorDefers });
		if (step.Disposition != HirResultDisposition.Raw)
			_heapErrorSites.Add(operation.Id, (attempt, syntax));

		return operation.Id;
	}

	/// <summary>
	/// Lifts the selected array, slice or structural iteration contract.
	/// Reference items are per-iteration loans, not detached copies.
	/// </summary>
	private HirOperationId? BindForeach(ForEachStatementSyntax syntax)
	{
		var origin = GeneratedOrigin(syntax, HirGeneratedPurpose.ForeachLowering, HirGeneratedRole.LoopControl);
		if (!context.Facts.ForeachPlans.TryGetValue(syntax, out var plan) || plan.Origin != origin
			|| !CaptureForeachItem(plan))
		{
			return null;
		}

		HirOperationId collectionId;
		var collectionIsValue = false;
		var collectionIsStringChars = false;
		var isStringView = syntax.Collection is MemberAccessExpressionSyntax viewMember
			&& context.Facts.StringViews.TryGetValue(viewMember, out _);
		if (!isStringView && BindPlace(syntax.Collection) is { } collection)
		{
			if (!collection.Type.Equals(plan.Collection))
				return null;

			collectionId = collection.Id;
		}
		else if (syntax.Collection is MemberAccessExpressionSyntax charsMember
			&& context.Facts.StringViews.TryGetValue(charsMember, out var foreachView)
			&& foreachView.Kind == Semantics.StringViewKind.Chars
			&& CaptureSlice(foreachView.ViewType)
			&& plan.Enumerator is null && !plan.CurrentReturnsReference && plan.Extent is null
			&& _shapes.GetValueOrDefault(plan.Collection) is HirSliceShape { Element: var scalarElement }
			&& scalarElement.Equals(TypeSymbol.Char.Identity)
			&& BindValue(charsMember.Expression) is { } decodedSource
			&& decodedSource.Type.Equals(TypeSymbol.String.Identity))
		{
			collectionId = decodedSource.Id;
			collectionIsStringChars = true;
		}
		else if (isStringView && BindValue(syntax.Collection) is { } viewCollection
			&& viewCollection.Type.Equals(plan.Collection))
		{
			collectionId = viewCollection.Id;
			collectionIsValue = true;
		}
		else
		{
			return null;
		}

		if (collectionIsStringChars)
		{
			// The decoded view iterates UTF-8 scalars directly from the immutable
			// string payload; no slice storage shape is required.
		}
		else
		{
			var collectionType = _shapes.GetValueOrDefault(plan.Collection) is HirReferenceShape reference
				? reference.Referent : plan.Collection;
			var matches = plan.Enumerator is not null
				? CaptureForeachEnumerator(plan, collectionType)
				: !plan.CurrentReturnsReference && (_shapes.GetValueOrDefault(collectionType) switch
				{
					HirArrayShape array => array.Extent == plan.Extent && array.Element.Equals(plan.Element),
					HirSliceShape slice => plan.Extent is null && slice.Element.Equals(plan.Element),
					_ => false
				});
			if (!matches)
				return null;
		}

		var loopScope = NewRegion();
		HirLocalId? iterator = null;
		var requiresCleanup = false;
		if (plan.Enumerator is { } selection)
		{
			var type = selection.GetEnumerator.ReturnType;
			var storage = new HirLocal(new HirLocalId(_revision, _locals.Count), type, origin, false, true);
			_locals.Add(storage);
			_scopeDrafts[_scopeIds.Peek().Ordinal].Locals.Add(storage.Id);
			iterator = storage.Id;
			requiresCleanup = IsOwnedStorage(type);
		}

		PushScope();
		try
		{
			if (!AddLocal(syntax.ItemName, plan.Binding, syntax, false, plan.BindingKind is ForEachVariableKind.Var or ForEachVariableKind.RefVar, out var item, origin: origin)
				|| BindTarget(syntax.Body, syntax.Label, true) is not { } body)
				return null;

			var operation = Add(new HirForeach(NextId(), origin, loopScope, plan, collectionId, item.Id, body)
			{
				Iterator = iterator,
				RequiresIteratorCleanup = requiresCleanup,
				CollectionIsValue = collectionIsValue,
				CollectionIsStringChars = collectionIsStringChars
			});
			if (iterator.HasValue)
				_structuralIteratorSites.Add(operation.Id, syntax);

			return operation.Id;
		}
		finally
		{
			PopScope();
		}
	}

	/// <summary>
	/// Captures the registered iterator storage by the already selected return
	/// identity. No member lookup or overload selection is repeated. Resource
	/// iterators are admitted only after the existing ownership analysis.
	/// </summary>
	private bool CaptureForeachEnumerator(HirForeachPlan plan, TypeIdentity collection)
	{
		if (plan.Enumerator is not { } selection || plan.Extent is not null
			|| _shapes.GetValueOrDefault(collection) is not HirStructShape || IsOwnedStorage(collection))
			return false;

		var iterator = selection.GetEnumerator.ReturnType;
		if (!_shapes.ContainsKey(iterator))
		{
			var registered = context.StructTypes.Values.FirstOrDefault(type => type.Identity.Equals(iterator));
			if (registered is null || !(OwnershipTypeFacts.NeedsDestruction(registered, context)
				? CaptureOwnedLocal(registered) : CaptureOptionPayload(registered)))
				return false;
		}

		if (_shapes.GetValueOrDefault(iterator) is not HirStructShape || IsOwnedStorage(iterator) && !ownershipReady
			|| !CaptureForeachReceiver(selection.GetEnumerator, collection)
			|| !CaptureForeachReceiver(selection.MoveNext, iterator)
			|| !CaptureForeachReceiver(selection.Current, iterator))
			return false;

		if (!plan.CurrentReturnsReference)
			return selection.Current.ReturnType.Equals(plan.Element);

		return CaptureForeachReference(selection.Current.ReturnType, plan.Element);
	}

	private bool CaptureForeachReceiver(HirSignature signature, TypeIdentity owner)
	{
		return signature.Parameters.Length == 1 && CaptureForeachReference(signature.Parameters[0].Type, owner);
	}

	/// <summary>
	/// Captures the capability encoded in a selected reference identity.
	/// A readonly result cannot be upgraded to a mutable binding.
	/// </summary>
	private bool CaptureForeachReference(TypeIdentity type, TypeIdentity referent)
	{
		var mutable = type.MatchesReference(referent, true);
		if (!mutable && !type.MatchesReference(referent, false))
			return false;

		if (_shapes.TryGetValue(type, out var existing))
			return existing is HirReferenceShape reference && reference.IsMutable == mutable && reference.Referent.Equals(referent);

		_shapes.Add(type, new HirReferenceShape(type, referent, mutable));
		return true;
	}

	/// <summary>
	/// Freezes the reference shape selected by ordinary foreach validation.
	/// The existing iteration contract authorizes access to the current
	/// element; the binding cannot outlive the loop body.
	/// </summary>
	private bool CaptureForeachItem(HirForeachPlan plan)
	{
		if (!plan.IsReferenceBinding)
			return plan.BindingKind is ForEachVariableKind.Val or ForEachVariableKind.Var
				&& plan.Binding.Equals(plan.Element) && !IsOwnedStorage(plan.Element);

		if (!IsReferenceResultReferent(plan.Element))
			return false;

		var mutable = plan.BindingKind == ForEachVariableKind.RefVar;
		if (!mutable && (plan.BindingKind != ForEachVariableKind.Val || !plan.CurrentReturnsReference))
			return false;

		return plan.Binding.MatchesReference(plan.Element, mutable) && CaptureForeachReference(plan.Binding, plan.Element);
	}

	/// <summary>
	/// Uses the bound array type of a declaration, never a guessed element
	/// type or an invented default for missing initializer operands.
	/// </summary>
	private HirValue? BindArrayInitializer(ArrayInitializationExpressionSyntax syntax, HirArrayShape shape)
	{
		if (syntax.Elements.Count == 0 && HirDefaultRecipe.IsSupported(shape.Type, _shapes))
			return Add(new HirFormDefault(NextId(), Origin(syntax), shape.Type, FormationContextKind.General));

		if (syntax.Elements.Count != shape.Extent)
			return null;

		var elements = ImmutableArray.CreateBuilder<HirOperationId>();
		foreach (var expression in syntax.Elements)
		{
			if (BindAggregateOperand(expression, shape.Element) is not { } value)
				return null;

			elements.Add(value.Id);
		}

		return Add(new HirArrayValue(NextId(), Origin(syntax), shape.Type, elements.ToImmutable()));
	}

	/// <summary>
	/// The initializer is visible in the condition, body and increment,
	/// but the body has its own lexical scope and cannot leak locals.
	/// </summary>
	private HirOperationId? BindFor(ForStatementSyntax loop)
	{
		var initializerScope = NewRegion();
		PushScope();
		try
		{
			if (BindStatement(loop.Initializer) is not { } initializer)
			{
				return null;
			}

			if (BindValue(loop.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity))
			{
				return null;
			}

			if (BindTarget(loop.Body, loop.Label, true) is not { } body)
			{
				return null;
			}

			if (BindForIncrement(loop.Increment) is not { } step)
			{
				return null;
			}

			return Add(new HirFor(NextId(), Origin(loop), initializerScope, initializer, condition.Id, body, step)).Id;
		}
		finally
		{
			PopScope();
		}
	}

	/// <summary>
	/// Consumes the already checked catch dispatch for a stable local store.
	/// Whole owning results use the selected staging slot and replacement
	/// plan; copyable local values retain the selected identity assignment.
	/// </summary>
	private HirOperationId? BindCatchAssignment(SyntaxNode statement, BinaryExpressionSyntax assignment, CatchExpressionSyntax catcher, HirCatchExpressionPlan plan)
	{
		if (plan.Seam != HirCatchSeam.Assignment || assignment.Left is not IdentifierExpressionSyntax destination
			|| FindLocal(destination.Name) is not { IsMutable: true } local || !local.Type.Equals(plan.Shape.Ok.Payload))
			return null;

		if (IsOwnedStorage(local.Type))
		{
			return BindOwnedReplacement(assignment, local.Type)?.Id;
		}

		if (!HirCopyableCallValue.Supports(local.Type, _shapes)
			|| BindCatchValue(catcher) is not { } value
			|| BindPlace(destination) is not HirLocalPlace { IsWritable: true } place || !place.Type.Equals(value.Type))
			return null;

		return Add(new HirAssignment(NextId(), Origin(assignment), place.Id, value.Id)).Id;
	}

	/// <summary>
	/// Evaluates the selected discard once. Owning callable results retain
	/// their destruction obligation through the full-expression boundary.
	/// </summary>
	private HirOperationId? BindDiscard(BinaryExpressionSyntax syntax, SyntaxNode statement)
	{
		if (context.GetDiscardedResourceLiteral(syntax) is { } resource)
		{
			if (!CaptureOwnedLocal(resource, allowBeforeOwnership: _destructorOwner is not null)
				|| BindOwnedInitializer((StructInitializationExpressionSyntax)syntax.Right, resource.Identity) is not { } fresh)
				return null;

			return Add(new HirDiscard(NextId(), Origin(statement), fresh.Id)).Id;
		}

		if (!context.Facts.BinaryExpressions.TryGetValue(syntax, out var selected) || !selected.IsSuccess
			|| selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment || selected.LeftType is not null
			|| selected.RightType is not { } type || BindValue(syntax.Right) is not { } value
			|| !value.Type.Equals(type.Identity) || !IsDiscardableCallResult(value))
			return null;

		return Add(new HirDiscard(NextId(), Origin(statement), value.Id)).Id;
	}

	/// <summary>
	/// Both expression statements and for increments consume the selected
	/// assignment without introducing a read of the destination local.
	/// </summary>
	private HirOperation? BindAssignment(BinaryExpressionSyntax assignment)
	{
		if (assignment.Right is BinaryExpressionSyntax compound && ReferenceEquals(compound.Left, assignment.Left)
			&& compound.Operator is "+" or "-" or "*" or "/" or "%" or "<<" or ">>" or ">>>" or "&" or "|" or "^")
		{
			if (!context.Facts.BinaryExpressions.TryGetValue(compound, out var operation) || !operation.IsSuccess)
				return null;

			if (!operation.IsUserDefined)
				return BindCompoundAssignment(assignment, compound, operation);

			// The legacy user-operator store has no general single-evaluation
			// contract for projected places. Admit only stable local targets.
			if (assignment.Left is not IdentifierExpressionSyntax identifier || FindLocal(identifier.Name) is null)
				return null;
		}

		if (!context.Facts.BinaryExpressions.TryGetValue(assignment, out var selected) || !selected.IsSuccess
			|| selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
			|| selected.LeftConversion is not { IsIdentity: true } || selected.RightConversion is not { IsIdentity: true }
			|| selected.LeftType is not { } leftType)
			return null;

		if (assignment.Left is MemberAccessExpressionSyntax member
			&& context.Facts.UnionPlaces.TryGetValue(member, out var variant)
			&& IsOwnedTaggedStorage(variant.Owner))
			return BindOwnedVariantStore(assignment, member, variant.Owner);

		if (leftType is PointerTypeSymbol rebound
			&& (context.Facts.ReferenceRebinds.Contains(assignment)
				|| assignment.Left is MemberAccessExpressionSyntax && selected.RightType is PointerTypeSymbol))
			return BindReferenceRebind(assignment, selected, rebound);

		if (leftType is PointerTypeSymbol nullablePayload && IsNullableReferenceVariantTarget(assignment.Left))
			return BindNullableReferenceVariantAssignment(assignment, nullablePayload);

		if (context.Facts.ReceiverFields.TryGetValue(assignment.Left, out var unionReceiverField)
			&& _shapes.GetValueOrDefault(unionReceiverField.Owner) is HirOptionShape or HirResultShape or HirUnionShape
			&& _shapes.GetValueOrDefault(unionReceiverField.Owner) is not HirOptionShape { IsNpo: true })
			return BindReceiverVariantStore(assignment, unionReceiverField, leftType);

		// A reference-bearing tagged payload is stored into the logical
		// union projection, not into a local reference descriptor slot.
		if (leftType is PointerTypeSymbol && IsUnionPayloadTarget(assignment.Left)
			&& BindPlace(assignment.Left) is HirUnionPayloadPlace { IsWritable: true } unionPlace
			&& !IsOwnedTaggedStorage(unionPlace.Owner)
			&& BindValue(assignment.Right) is { } unionValue && unionValue.Type.Equals(unionPlace.Type))
			return Add(new HirUnionStore(NextId(), Origin(assignment), unionPlace.Id, unionValue.Id));

		if (OwnershipTypeFacts.NeedsDestruction(leftType, context))
		{
			if (_destructorOwner is not null && context.Facts.ReceiverFields.ContainsKey(assignment.Left))
				return BindDestructorChildReplacement(assignment, leftType.Identity);

			if (BindOwnedExternalStore(assignment, leftType.Identity) is { } externalStore)
				return externalStore;

			return BindOwnedReplacement(assignment, leftType.Identity);
		}

		if (leftType is PointerTypeSymbol heapReference
			&& assignment.Right is IdentifierExpressionSyntax heapIdentifier
			&& FindLocal(heapIdentifier.Name) is { IsHeapAllocated: true } heapLocal
			&& heapLocal.Type.Equals(heapReference.ReferencedType.Identity)
			&& CaptureReference(heapReference)
			&& _shapes.GetValueOrDefault(heapReference.Identity) is HirReferenceShape heapReferenceShape
			&& BindPlace(heapIdentifier) is HirLocalPlace heapPlace)
		{
			var heapBorrow = Add(new HirBorrow(NextId(), Origin(heapIdentifier), heapReference.Identity, heapPlace.Id, heapReferenceShape.IsMutable));
			if (BindPlace(assignment.Left) is HirPlace { IsWritable: true } heapDestination
				&& heapDestination.Type.Equals(heapReference.Identity))
			{
				return Add(new HirAssignment(NextId(), Origin(assignment), heapDestination.Id, heapBorrow.Id)
				{
					RebindsReference = true
				});
			}

			return null;
		}

		if (leftType is PointerTypeSymbol reference)
			return OwnershipTypeFacts.NeedsDestruction(reference.ReferencedType, context)
				? BindBorrowedOwnerReplacement(assignment, selected, reference)
				: BindReferenceStore(assignment, selected, reference);

		if (_shapes.GetValueOrDefault(leftType.Identity) is HirSliceShape)
			return null;

		HirValue? written;
		if (assignment.Right is NullLiteralExpressionSyntax nullLiteral
			&& _shapes.GetValueOrDefault(leftType.Identity) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null })
		{
			written = Add(new HirRawNull(NextId(), Origin(nullLiteral), leftType.Identity));
		}
		else if (assignment.Right is NullLiteralExpressionSyntax optionLiteral
			&& _shapes.GetValueOrDefault(leftType.Identity) is HirOptionShape option)
		{
			written = Add(new HirOptionValue(NextId(), Origin(optionLiteral), leftType.Identity, option.NoneOrdinal, null));
		}
		else
		{
			written = BindValue(assignment.Right);
		}

		if (written is null)
			return null;

		var value = ApplyBoundaryConversion(assignment, written);
		if (value is not null && !value.Type.Equals(leftType.Identity)
			&& _shapes.GetValueOrDefault(value.Type) is HirReferenceShape referenced
			&& referenced.Referent.Equals(leftType.Identity)
			&& Dereference(value) is { } referent)
			value = Add(new HirLoad(NextId(), value.Origin, leftType.Identity, referent.Id));
		if (value is not null && !value.Type.Equals(leftType.Identity))
			value = LiftOptionValue(assignment.Right, value, leftType.Identity);

		if (value is null || !value.Type.Equals(leftType.Identity)
			|| BindPlace(assignment.Left) is not { IsWritable: true } place || !place.Type.Equals(value.Type))
			return null;

		if (place is HirUnionPayloadPlace payload)
			return IsOwnedTaggedStorage(payload.Owner) ? null : Add(new HirUnionStore(NextId(), Origin(assignment), place.Id, value.Id));

		return Add(new HirAssignment(NextId(), Origin(assignment), place.Id, value.Id));
	}

	/// <summary>
	/// A selected variant store replaces the entire owned union. The receiver
	/// and logical payload slot are fixed before the source is materialized.
	/// </summary>
	private bool IsNullableReferenceVariantTarget(ExpressionSyntax expression)
	{
		return context.Facts.ReceiverFields.TryGetValue(expression, out var field)
			&& _shapes.GetValueOrDefault(field.Owner) is HirOptionShape { IsNpo: true };
	}

	private HirUnionStore? BindReceiverVariantStore(BinaryExpressionSyntax syntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal) field, TypeSymbol payloadType)
	{
		if (!field.Type.Equals(payloadType.Identity))
			return null;

		var tagAware = IsOwnedTaggedStorage(field.Owner) && !_constructorInitialization;
		HirValue? value;
		HirUnionPayloadPlace place;
		if (tagAware)
		{
			if (BindReceiverUnionPayload(Origin(syntax.Left), field) is not HirUnionPayloadPlace { IsWritable: true } ownedPlace
				|| !ownedPlace.Type.Equals(payloadType.Identity))
				return null;

			place = ownedPlace;
			value = BindReceiverVariantValue(syntax, place.Type);
		}
		else
		{
			value = BindReceiverVariantValue(syntax, payloadType.Identity);
			if (BindReceiverUnionPayload(Origin(syntax.Left), field) is not HirUnionPayloadPlace { IsWritable: true } plainPlace
				|| !plainPlace.Type.Equals(payloadType.Identity))
				return null;

			place = plainPlace;
		}

		if (value is null || !value.Type.Equals(place.Type))
			return null;

		return Add(new HirUnionStore(NextId(), Origin(syntax), place.Id, value.Id) { TagAwareCleanup = tagAware });
	}

	private HirValue? BindReceiverVariantValue(BinaryExpressionSyntax syntax, TypeIdentity payload)
	{
		if (IsOwnedStorage(payload) && syntax.Right is IdentifierExpressionSyntax sourceId
			&& FindLocal(sourceId.Name) is { IsParameter: true } sourceParameter && sourceParameter.Type.Equals(payload)
			&& BindPlace(sourceId) is HirLocalPlace parameterPlace && parameterPlace.Type.Equals(payload))
			return Add(new HirOwnedMove(NextId(), Origin(sourceId), payload, parameterPlace.Id));

		return IsOwnedStorage(payload) ? BindOwnedValue(syntax.Right, payload) : BindValue(syntax.Right);
	}

	/// <summary>
	/// An NPO option has no tagged payload projection: its active value is
	/// the reference word itself. Assigning the Some variant in a constructor
	/// forms the option value and writes it to the enclosing destination.
	/// </summary>
	private HirOperation? BindNullableReferenceVariantAssignment(BinaryExpressionSyntax syntax, PointerTypeSymbol payload)
	{
		if (!context.Facts.ReceiverFields.TryGetValue(syntax.Left, out var field)
			|| _shapes.GetValueOrDefault(field.Owner) is not HirOptionShape { IsNpo: true } option
			|| field.Ordinal != option.SomeOrdinal || !option.Payload.Equals(payload.Identity)
			|| BindValue(syntax.Right) is not { } written || !written.Type.Equals(payload.Identity))
			return null;

		var value = Add(new HirOptionValue(NextId(), Origin(syntax), field.Owner, field.Ordinal, written.Id));
		var destination = BindEnclosingReceiverPlace(Origin(syntax), field.Owner);
		if (destination is not { IsWritable: true })
			return null;

		return Add(new HirAssignment(NextId(), Origin(syntax), destination.Id, value.Id));
	}

	private HirPlace? BindEnclosingReceiverPlace(HirOrigin origin, TypeIdentity owner)
	{
		if (FindLocal("this") is not { IsParameter: true } local || local.Id.Ordinal != 0
			|| _shapes.GetValueOrDefault(local.Type) is not HirReferenceShape reference || !reference.IsMutable
			|| !reference.Referent.Equals(owner))
			return null;

		var slot = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
		var load = Add(new HirLoad(NextId(), origin, slot.Type, slot.Id));
		return Dereference(load);
	}

	private bool IsUnionPayloadTarget(ExpressionSyntax expression)
	{
		if (expression is MemberAccessExpressionSyntax member)
			return context.Facts.UnionPlaces.ContainsKey(member);

		return context.Facts.ReceiverFields.TryGetValue(expression, out var field)
			&& _shapes.GetValueOrDefault(field.Owner) is HirOptionShape or HirResultShape or HirUnionShape;
	}

	private HirUnionStore? BindOwnedVariantStore(BinaryExpressionSyntax syntax, MemberAccessExpressionSyntax member, TypeIdentity owner)
	{
		if (!ownershipReady || member.Expression is not IdentifierExpressionSyntax receiver
			|| FindLocal(receiver.Name) is not { IsMutable: true, IsParameter: false } local || !local.Type.Equals(owner)
			|| !context.Facts.Assignments.TryGetValue(syntax, out var plan)
			|| !plan.DestinationType.Identity.Equals(owner) || plan.DestinationMovePath is not { Depth: 0 } path
			|| path.Root != receiver.Name || plan.ReplacementKind != ReplacementKind.TagAwareUnionReplace
			|| plan.DestinationCleanupPlan != DestinationCleanupPlan.TagAwareUnionCleanup
			|| BindPlace(member) is not HirUnionPayloadPlace { IsWritable: true } place)
			return null;

		var value = IsOwnedStorage(place.Type) ? BindOwnedValue(syntax.Right, place.Type) : BindValue(syntax.Right);
		if (value is null || !value.Type.Equals(place.Type))
			return null;

		return Add(new HirUnionStore(NextId(), Origin(syntax), place.Id, value.Id) { TagAwareCleanup = true });
	}

	/// <summary>
	/// Captures a direct child replacement from ordinary checked field,
	/// initializer or independently verified factory selections. No consuming source or indirect
	/// receiver is admitted. MIR must prove that the complete transaction
	/// preserves all remaining receiver obligations before publication
	/// of a legacy emission plan.
	/// </summary>
	private HirOwnedReplace? BindDestructorChildReplacement(BinaryExpressionSyntax syntax, TypeIdentity type)
	{
		if (_destructorOwner is not { } owner
			|| !context.Facts.ReceiverFields.TryGetValue(syntax.Left, out var field) || !field.Owner.Equals(owner)
			|| !field.Type.Equals(type) || type.Equals(owner)
			|| syntax.Left is not (IdentifierExpressionSyntax or MemberAccessExpressionSyntax { Expression: IdentifierExpressionSyntax { Name: "this" } })
			|| _shapes.GetValueOrDefault(type) is not HirStructShape { Destructor: { } destructor } leaf
			|| !leaf.Fields.All(member => ScalarPrimitiveFacts.IsScalar(member.Type))
			|| BindPlace(syntax.Left) is not HirFieldPlace { IsWritable: true } place)
			return null;

		var value = syntax.Right switch
		{
			StructInitializationExpressionSyntax fresh => (HirValue?)BindOwnedInitializer(fresh, type),
			CallExpressionSyntax call => BindCall(call),
			_ => null
		};
		if (value is null || !value.Type.Equals(type))
			return null;

		var replacement = Add(new HirOwnedReplace(NextId(), Origin(syntax), place.Id, value.Id,
			DestinationOwnershipState.WholeLive, DestinationCleanupPlan.WholeLive, destructor));
		_destructorReplacements.Add(syntax, replacement.Id);
		return replacement;
	}

	/// <summary>
	/// Binds a stable owned destination before materializing the source.
	/// A fixed array slot carries the selected conditional cleanup obligation.
	/// </summary>
	/// <summary>
	/// Returns an owned string result. A movable local owns its storage and
	/// transfers it unchanged; a borrowed field or other immutable source is
	/// cloned so the returned value remains valid after the source aggregate's
	/// lifetime and is released exactly once by the caller.
	/// </summary>
	private HirValue? BindOwnedStringValue(ExpressionSyntax expression)
	{
		if (!ownershipReady)
			return null;

		if (BindOwnedValue(expression, TypeSymbol.String.Identity) is { } owned)
			return owned;

		if (BindValue(expression) is not { } borrowed || !borrowed.Type.Equals(TypeSymbol.String.Identity))
			return null;

		return Add(new HirStringClone(NextId(), Origin(expression), TypeSymbol.String.Identity, borrowed.Id));
	}

	private HirValue? BindOwnedStringReturn(ExpressionSyntax expression)
	{
		return BindOwnedStringValue(expression);
	}

	/// <summary>
	/// Transfers an owned string or composite value into storage reached through
	/// a mutable reference parameter. The external referent owns cleanup; only a
	/// single ownership transfer into a fresh element or field is admitted.
	/// </summary>
	private HirOwnedExternalStore? BindOwnedExternalStore(BinaryExpressionSyntax syntax, TypeIdentity type)
	{
		if (!ownershipReady || syntax.Left is not (MemberAccessExpressionSyntax or IndexExpressionSyntax))
			return null;

		var rootName = AssignmentRootName(syntax.Left);
		if (rootName is null)
			return null;

		if (FindLocal(rootName) is not { IsParameter: true } root
			|| _shapes.GetValueOrDefault(root.Type) is not HirReferenceShape { IsMutable: true })
			return null;

		if (BindPlace(syntax.Left) is not { IsWritable: true } destination || !destination.Type.Equals(type))
			return null;

		var value = type.Equals(TypeSymbol.String.Identity)
			? BindOwnedStringValue(syntax.Right)
			: BindOwnedValue(syntax.Right, type);
		if (value is null)
			return null;

		return Add(new HirOwnedExternalStore(NextId(), Origin(syntax), destination.Id, value.Id));
	}

	private static string? AssignmentRootName(ExpressionSyntax expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => identifier.Name,
			MemberAccessExpressionSyntax member => AssignmentRootName(member.Expression),
			IndexExpressionSyntax index => AssignmentRootName(index.Left),
			_ => null
		};
	}

	private HirOwnedReplace? BindOwnedReplacement(BinaryExpressionSyntax syntax, TypeIdentity type)
	{
		if (!ownershipReady || !IsOwnedStorage(type)
			|| !context.Facts.Assignments.TryGetValue(syntax, out var plan) || !plan.DestinationType.Identity.Equals(type)
			|| plan.ReplacementKind != (IsOwnedTaggedStorage(type) ? ReplacementKind.TagAwareUnionReplace : ReplacementKind.Ordinary))
			return null;

		var path = plan.DestinationMovePath;
		var runtimeSelected = plan.DestinationOwnershipRegion is not null;
		var previousState = plan.DestinationOwnershipState;
		var cleanup = plan.DestinationCleanupPlan;
		var stringFieldReplacement = type.Equals(TypeSymbol.String.Identity)
			&& syntax.Left is MemberAccessExpressionSyntax && path is { Depth: > 0 }
			&& FindLocal(path.Root) is { IsParameter: false } fieldRoot
			&& _shapes.GetValueOrDefault(fieldRoot.Type) is HirStructShape;
		if (stringFieldReplacement)
		{
			previousState = DestinationOwnershipState.WholeLive;
			cleanup = DestinationCleanupPlan.WholeLive;
		}

		switch (syntax.Left)
		{
			case IdentifierExpressionSyntax identifier:
				if (FindLocal(identifier.Name) is not { IsMutable: true, IsParameter: false } local || !local.Type.Equals(type)
					|| runtimeSelected || path is not { Depth: 0 } || path.Root != identifier.Name
					|| !MatchesOwnedReplacementSource(syntax.Right, plan, path)
					|| !MatchesReplacementCleanup(type, plan))
					return null;

				break;

			case MemberAccessExpressionSyntax member:
				if (runtimeSelected || path is not { Depth: > 0 } || !path.Equals(MovePathBuilder.TryBuild(member))
					|| path.Steps.Any(step => step.Kind != ProjectionStepKind.Field)
					|| FindLocal(path.Root) is not { IsMutable: true, IsParameter: false }
					|| !MatchesOwnedReplacementSource(syntax.Right, plan, path)
					|| !stringFieldReplacement && !MatchesReplacementCleanup(type, plan))
					return null;

				break;

			case IndexExpressionSyntax { Left: IdentifierExpressionSyntax arrayRoot } index:
				if (FindLocal(arrayRoot.Name) is not { IsMutable: true, IsParameter: false } arrayLocal
					|| _shapes.GetValueOrDefault(arrayLocal.Type) is not HirArrayShape array || !array.Element.Equals(type)
					|| !MatchesArrayDestination(index, arrayRoot.Name, array, plan)
					|| plan.DestinationOwnershipState != DestinationOwnershipState.Conditional
					|| plan.DestinationCleanupPlan != (IsOwnedTaggedStorage(type) ? DestinationCleanupPlan.TagAwareUnionCleanup : DestinationCleanupPlan.ConditionalProjectionAware)
					|| (runtimeSelected
						? plan.SourceOwnershipAction != SourceOwnershipAction.Copy || plan.SourceMovePath is not null
							|| plan.MovePathRelation != MovePathRelation.None || !IsFreshOwnedReplacementSource(syntax.Right)
						: !MatchesOwnedReplacementSource(syntax.Right, plan, path!)))
					return null;

				break;

			default:
				return null;
		}

		if (BindPlace(syntax.Left) is not { IsWritable: true } place || !place.Type.Equals(type)
			|| syntax.Left is MemberAccessExpressionSyntax && !MatchesOwnedFieldPath(place, path!)
			|| (type.Equals(TypeSymbol.String.Identity)
				? BindOwnedStringValue(syntax.Right) : BindOwnedValue(syntax.Right, type)) is not { } value)
			return null;

		return Add(new HirOwnedReplace(NextId(), Origin(syntax), place.Id, value.Id,
			previousState, cleanup,
			(_shapes.GetValueOrDefault(type) as HirStructShape)?.Destructor)
		{ RuntimeSelected = runtimeSelected });
	}

	/// <summary>
	/// Checks the fixed slot or runtime candidate region against the bound array.
	/// Dynamic destinations share the selected index between addressing and cleanup.
	/// </summary>
	private static bool MatchesArrayDestination(IndexExpressionSyntax syntax, string root, HirArrayShape array, ResolvedAssignmentOperation plan)
	{
		if (plan.DestinationOwnershipRegion is { } region)
		{
			return plan.DestinationMovePath is null && region.ArrayPath.Depth == 0 && region.ArrayPath.Root == root
				&& region.ElementCount == array.Extent && ReferenceEquals(region.IndexExpression, syntax.Index)
				&& !MovePathBuilder.TryGetConstantIndex(syntax.Index, out _);
		}

		return plan.DestinationMovePath is { Depth: 1 } path && path.Root == root
			&& path.Steps[0].Kind == ProjectionStepKind.FixedIndex
			&& MovePathBuilder.TryGetConstantIndex(syntax.Index, out var ordinal) && path.Steps[0].Index == ordinal
			&& ordinal >= 0 && ordinal < array.Extent;
	}

	/// <summary>
	/// Cross-checks the existing replacement and source transfer descriptors.
	/// A consuming source must be disjoint from the selected destination.
	/// </summary>
	private bool MatchesOwnedReplacementSource(ExpressionSyntax source, ResolvedAssignmentOperation plan, MovePath destination)
	{
		if (plan.DestinationType.Identity.Equals(TypeSymbol.String.Identity)
			&& plan.SourceOwnershipAction == SourceOwnershipAction.Copy)
			return true;

		if (plan.SourceOwnershipAction == SourceOwnershipAction.Move)
		{
			return plan.SourceMovePath is { } path && MovePath.Classify(destination, path) == MovePathRelation.Disjoint
				&& plan.MovePathRelation == MovePathRelation.Disjoint
				&& (context.Facts.WholeOwnerMoves.TryGetValue(source, out var whole) && whole.Equals(path)
					|| context.Facts.OwnedProjectionMoves.TryGetValue(source, out var projected) && projected.Equals(path));
		}

		if (plan.SourceOwnershipAction != SourceOwnershipAction.Copy || plan.SourceMovePath is not null
			|| plan.MovePathRelation != MovePathRelation.None)
			return false;

		return source is IndexExpressionSyntax index
			? context.Facts.DynamicMoves.ContainsKey(index)
			: IsFreshOwnedReplacementSource(source);
	}

	/// <summary>
	/// A fresh owned value is formed by its selected construction or
	/// alternative expression without consuming an existing place.
	/// </summary>
	private static bool IsFreshOwnedReplacementSource(ExpressionSyntax source)
	{
		return source is StructInitializationExpressionSyntax or ParenthesizedStructInitializerExpressionSyntax
			or CallExpressionSyntax or TernaryExpressionSyntax or CoalesceExpressionSyntax or CatchExpressionSyntax
			or OptionalChainExpressionSyntax or DefaultExpressionSyntax
			or StringLiteralExpressionSyntax or InterpolatedStringExpressionSyntax or BinaryExpressionSyntax or NameofExpressionSyntax;
	}

	/// <summary>
	/// Preserves the existing selected cleanup for stable destinations.
	/// Path-dependent availability remains a downstream flow obligation.
	/// </summary>
	private bool MatchesReplacementCleanup(TypeIdentity type, ResolvedAssignmentOperation plan)
	{
		if (IsOwnedTaggedStorage(type))
			return plan.DestinationCleanupPlan == (plan.DestinationOwnershipState == DestinationOwnershipState.Unavailable
				? DestinationCleanupPlan.None : DestinationCleanupPlan.TagAwareUnionCleanup);

		if (_shapes.GetValueOrDefault(type) is HirArrayShape)
			return plan.DestinationOwnershipState == DestinationOwnershipState.Conditional
				&& plan.DestinationCleanupPlan == DestinationCleanupPlan.ConditionalProjectionAware;

		if (plan.DestinationOwnershipState == DestinationOwnershipState.Conditional
			&& plan.DestinationMovePath is { } path
			&& (path.Depth == 0 && _shapes.GetValueOrDefault(type) is HirStructShape { Destructor: not null }
				|| path.Steps.All(step => step.Kind == ProjectionStepKind.Field) && FindLocal(path.Root) is { } root
				&& !OwnershipStructStatePlan.Create(root.Type, _shapes).IsEmpty))
			return plan.DestinationCleanupPlan == DestinationCleanupPlan.ConditionalProjectionAware;

		return (plan.DestinationOwnershipState, plan.DestinationCleanupPlan) is
			(DestinationOwnershipState.WholeLive, DestinationCleanupPlan.WholeLive)
			or (DestinationOwnershipState.Unavailable, DestinationCleanupPlan.None)
			or (DestinationOwnershipState.Partial, DestinationCleanupPlan.ProjectionAware);
	}

	/// <summary>
	/// Identifies tagged storage with a recursive ownership obligation.
	/// </summary>
	private bool IsOwnedTaggedStorage(TypeIdentity type)
	{
		return IsOwnedStorage(type) && _shapes.GetValueOrDefault(type) is HirOptionShape or HirResultShape or HirUnionShape;
	}

	/// <summary>
	/// Rebinds a writable reference slot only when both sides are reference
	/// descriptors. The referent is neither copied nor destroyed.
	/// </summary>
	private HirAssignment? BindReferenceRebind(BinaryExpressionSyntax assignment, ResolvedBinaryExpression selected, PointerTypeSymbol reference)
	{
		if (selected.RightType is not PointerTypeSymbol source || !source.ReferencedType.Identity.Equals(reference.ReferencedType.Identity)
			|| !CaptureReference(reference))
			return null;

		var value = assignment.Right is BorrowExpressionSyntax borrow
			? BindBorrow(borrow, reference.Identity) : BindValue(assignment.Right);
		if (value is not (HirBorrow or HirLocalReference or HirCall { Selection: { IsNative: false, IsDelegate: false } })
			|| !value.Type.Equals(reference.Identity)
			|| BindPlace(assignment.Left) is not { IsWritable: true } slot || !slot.Type.Equals(reference.Identity)
			|| slot is HirLocalPlace localPlace && _locals[localPlace.Local.Ordinal].IsParameter
			|| slot is not (HirLocalPlace or HirGlobalPlace or HirFieldPlace))
			return null;

		return Add(new HirAssignment(NextId(), Origin(assignment), slot.Id, value.Id) { RebindsReference = true });
	}

	/// <summary>
	/// A fresh replacement of a live resource through a mutable loan
	/// retains the evaluated destination before staging its fields or
	/// constructor arguments. No move-out, conditional referent or indirect owner-state ABI
	/// is admitted by this contract; MIR must prove the actual backing.
	/// </summary>
	private HirOwnedReplace? BindBorrowedOwnerReplacement(BinaryExpressionSyntax syntax, ResolvedBinaryExpression selected, PointerTypeSymbol reference)
	{
		var type = reference.ReferencedType.Identity;
		if (!ownershipReady || !reference.IsMutable || !CaptureReference(reference)
			|| syntax.Left is not IdentifierExpressionSyntax identifier
			|| FindLocal(identifier.Name) is not { IsParameter: false } local || !local.Type.Equals(reference.Identity)
			|| selected.RightType?.Identity.Equals(type) != true
			|| _shapes.GetValueOrDefault(type) is not HirStructShape { Destructor: not null } shape
			|| !shape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type))
			|| syntax.Right is not (StructInitializationExpressionSyntax or CallExpressionSyntax)
			|| !context.Facts.Assignments.TryGetValue(syntax, out var plan)
			|| !plan.DestinationType.Identity.Equals(type) || plan.DestinationMovePath is not { } path
			|| path.Steps.Any(step => step.Kind != ProjectionStepKind.Field)
			|| FindLocal(path.Root) is not { IsParameter: false, IsMutable: true } backing
			|| backing.Id == local.Id || plan.DestinationOwnershipRegion is not null
			|| plan.ReplacementKind != ReplacementKind.Ordinary
			|| plan.DestinationOwnershipState != DestinationOwnershipState.WholeLive
			|| plan.DestinationCleanupPlan != DestinationCleanupPlan.WholeLive
			|| !MatchesOwnedReplacementSource(syntax.Right, plan, path)
			|| BindValue(syntax.Left) is not { } alias || Dereference(alias) is not { IsWritable: true } destination
			|| !destination.Type.Equals(type) || BindOwnedValue(syntax.Right, type) is not { } value
			|| value is not HirStructValue && !(value is HirCall { Selection.Receiver.Source.Kind: HirReceiverKind.ConstructorDestination } constructor
				&& constructor.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value
					&& ScalarPrimitiveFacts.IsScalar(parameter.Type))))
			return null;

		return Add(new HirOwnedReplace(NextId(), Origin(syntax), destination.Id, value.Id,
			plan.DestinationOwnershipState, plan.DestinationCleanupPlan, shape.Destructor));
	}

	/// <summary>
	/// Writes non-owning storage through a mutable loan without rebinding its slot.
	/// </summary>
	private HirAssignment? BindReferenceStore(BinaryExpressionSyntax assignment, ResolvedBinaryExpression selected, PointerTypeSymbol reference)
	{
		if (!reference.IsMutable || !CaptureReference(reference)
			|| context.Facts.ReferenceRebinds.Contains(assignment)
			|| BindValue(assignment.Right) is not { } written)
			return null;

		var value = written;
		if (!value.Type.Equals(reference.ReferencedType.Identity))
		{
			if (_shapes.GetValueOrDefault(value.Type) is not HirReferenceShape writtenShape
				|| !writtenShape.Referent.Equals(reference.ReferencedType.Identity)
				|| Dereference(value) is not { } loadedPlace)
				return null;

			value = Add(new HirLoad(NextId(), value.Origin, reference.ReferencedType.Identity, loadedPlace.Id));
		}

		if (BindValue(assignment.Left) is not { } alias || Dereference(alias) is not { IsWritable: true } destination
			|| !destination.Type.Equals(value.Type))
			return null;

		return Add(new HirAssignment(NextId(), Origin(assignment), destination.Id, value.Id));
	}

	/// <summary>
	/// Resolves a writable storage destination, implicitly dereferencing a
	/// checked reference-valued place when the target type is its referent.
	/// </summary>
	private HirPlace? BindWritablePlace(ExpressionSyntax expression, TypeIdentity expectedType)
	{
		if (BindPlace(expression) is not { } place)
			return null;

		if (place.Type.Equals(expectedType))
			return place.IsWritable ? place : null;

		if (_shapes.GetValueOrDefault(place.Type) is not HirReferenceShape reference
			|| !reference.Referent.Equals(expectedType))
			return null;

		var alias = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
		return Dereference(alias) is { IsWritable: true } destination ? destination : null;
	}

	/// <summary>
	/// Preserves the single-evaluation builtin compound store contract.
	/// </summary>
	private HirCompoundAssignment? BindCompoundAssignment(BinaryExpressionSyntax assignment, BinaryExpressionSyntax compound, ResolvedBinaryExpression selected)
	{
		if (!context.Facts.BinaryExpressions.TryGetValue(assignment, out var store) || !store.IsSuccess
			|| store.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
			|| selected.BuiltinOperatorKind is not (BuiltinBinaryOperatorKind.IntegerArithmetic or BuiltinBinaryOperatorKind.IntegerBitwise
				or BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical
				or BuiltinBinaryOperatorKind.FloatingArithmetic)
			|| selected.OperationType is not { } operation || selected.ResultType is not { } result || !result.Equals(operation)
			|| selected.LeftConversion is not { } left || !left.TargetType.Equals(operation)
			|| selected.RightConversion is not { } right || !right.TargetType.Equals(operation))
			return null;

		var destination = left.ValueType;
		if (!(ScalarPrimitiveFacts.IsInteger(destination.Identity) && ScalarPrimitiveFacts.IsInteger(operation.Identity)
				|| ScalarPrimitiveFacts.IsFloating(destination.Identity) && ScalarPrimitiveFacts.IsFloating(operation.Identity))
			|| BindWritablePlace(assignment.Left, destination.Identity) is not { } place
			|| BindBinaryOperand(compound.Right, right) is not { } operand || !operand.Type.Equals(operation.Identity))
			return null;

		var checks = new HirIntegerEdgeChecks(selected.IntegerEdgeCheckDivisorNonZero, selected.IntegerEdgeCheckSignedMinMinusOne,
			selected.IntegerEdgeCheckShiftCountDomain, selected.GetIntegerEdgeValueBitWidth(context.Target));
		return Add(new HirCompoundAssignment(NextId(), Origin(assignment), place.Id, operand.Id, operation.Identity,
			selected.Operator, selected.BuiltinOperatorKind, left.NumericKind, checks, selected.UseUnsignedIntegerSemantics));
	}

	/// <summary>
	/// The loop step executes the selected assignment, mutation or call
	/// as a full expression. A discarded owning call result keeps its
	/// cleanup obligation just as it does in an ordinary statement.
	/// </summary>
	private HirOperationId? BindForIncrement(ExpressionSyntax expression)
	{
		return expression switch
		{
			BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax { Name: "_" } } discard => BindDiscard(discard, discard),
			BinaryExpressionSyntax assignment => BindAssignment(assignment)?.Id,
			UnaryExpressionSyntax unary => BindMutationStatement(unary, unary),
			CallExpressionSyntax call when BindCall(call) is { } value && IsDiscardableCallResult(value)
				=> Add(new HirExpressionStatement(NextId(), Origin(call), value.Id)).Id,
			_ => null
		};
	}

	private HirOperationId? BindMutationStatement(UnaryExpressionSyntax unary, SyntaxNode statement)
	{
		if (BindUnary(unary) is not HirMutation mutation)
			return null;

		return Add(new HirExpressionStatement(NextId(), Origin(statement), mutation.Id)).Id;
	}

	private HirValue? BindUnary(UnaryExpressionSyntax unary)
	{
		if (context.Facts.UserUnaryExpressions.TryGetValue(unary, out var user))
			return BindUserUnary(unary, user.Target, user.Conversion);

		if (context.Facts.EnumUnaryExpressions.TryGetValue(unary, out var enumeration))
			return BindEnumUnary(unary, enumeration.Kind, enumeration.Source, enumeration.Result, enumeration.Enum);

		if (context.Facts.RawUnaryExpressions.TryGetValue(unary, out var raw))
			return BindRawUnary(unary, raw.Operand, raw.Result);

		if (!context.Facts.ScalarUnaryExpressions.TryGetValue(unary, out var selected))
		{
			return null;
		}

		if (selected.IsMutation)
		{
			if (BindPlace(unary.Operand) is not { IsWritable: true } place
				|| place is HirUnionPayloadPlace or HirConstructionPlace || !place.Type.Equals(selected.OperandType))
			{
				return null;
			}

			return Add(new HirMutation(NextId(), Origin(unary), selected.ResultType, selected, place.Id));
		}

		if (unary.Operator == "-" && selected.OperandType.Equals(TypeSymbol.Long.Identity)
			&& unary.Operand is IntegerLiteralExpressionSyntax literal
			&& literal.Value == (ulong)long.MaxValue + 1)
			return Add(new HirInteger(NextId(), Origin(unary), selected.ResultType, literal.Value));

		if (BindValue(unary.Operand) is not { } operand || !operand.Type.Equals(selected.OperandType))
			return null;

		return Add(new HirUnary(NextId(), Origin(unary), selected.ResultType, selected, operand.Id));
	}

	/// <summary>
	/// Uses the same receiverless by-value callable domain as binary overloads.
	/// </summary>
	private HirUserUnary? BindUserUnary(UnaryExpressionSyntax unary, FunctionSymbol target, BinaryOperandConversion conversion)
	{
		if (target.CallableKind != CallableKind.Associated || target.DeclaredParameterStart != 0 || target.Parameters.Count != 1
			|| target.IsVariadic || target.IsExtern || target.IsNativeAbi || target.IsExported || target.IsUnsafeBody
			|| target.SafetyTier != SafetyTier.Safe || target.RequiresNoAliasPrecondition || target.IntrinsicName is not null
			|| target.Parameters[0].HasDefault || BindingContext.PassingMode(target.Parameters[0].Type) != HirPassingMode.Value
			|| !IsParameterStorage(target.Parameters[0].Type) || !IsReturnStorage(target.ReturnType)
			|| target.ReturnType.Equals(TypeSymbol.Void)
			|| BindBinaryOperand(unary.Operand, conversion) is not { } operand || !operand.Type.Equals(target.Parameters[0].Type.Identity))
			return null;

		return Add(new HirUserUnary(NextId(), Origin(unary), target.ReturnType.Identity, unary.Operator, Signature(target), operand.Id));
	}

	/// <summary>
	/// Freezes the enum declaration and canonical checked-cast result. The
	/// complement mask is computed from the actual bound variant bit patterns.
	/// </summary>
	private HirEnumUnary? BindEnumUnary(UnaryExpressionSyntax unary, EnumUnaryKind kind, TypeSymbol source, TypeSymbol result, EnumTypeSymbol enumeration)
	{
		if (!CaptureEnum(enumeration) || !IsStorage(source) || !IsStorage(result)
			|| BindValue(unary.Operand) is not { } operand)
			return null;

		if (!operand.Type.Equals(source.Identity))
		{
			if (_shapes.GetValueOrDefault(operand.Type) is not HirReferenceShape reference
				|| !reference.Referent.Equals(source.Identity)
				|| Dereference(operand) is not { } place)
				return null;

			operand = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
		}

		if (!operand.Type.Equals(source.Identity))
			return null;

		var mask = kind == EnumUnaryKind.FlagsComplement
			? enumeration.Variants.Aggregate(0L, (bits, variant) => bits | variant.Value)
			: 0L;
		return Add(new HirEnumUnary(NextId(), Origin(unary), result.Identity, kind, enumeration.Identity, source.Identity, operand.Id, mask));
	}

	/// <summary>
	/// Consumes the selected raw data operation. Address formation does not
	/// load the operand; explicit dereference produces a place before a load.
	/// </summary>
	private HirValue? BindRawUnary(UnaryExpressionSyntax unary, TypeSymbol source, TypeSymbol result)
	{
		if (unary.Operator == "&")
		{
			if (!CaptureRawPointer(result) || BindPlace(unary.Operand) is not { } place || !place.Type.Equals(source.Identity))
				return null;

			return Add(new HirRawAddress(NextId(), Origin(unary), result.Identity, place.Id));
		}

		if (unary.Operator == "*")
		{
			if (BindRawDereference(unary, source, result) is not { } place)
				return null;

			return Add(new HirLoad(NextId(), Origin(unary), place.Type, place.Id));
		}

		if (result is RawPointerTypeSymbol handleTarget && source is StructTypeSymbol handleStruct
			&& handleTarget.ElementType.Equals(handleStruct)
			&& _shapes.GetValueOrDefault(source.Identity) is HirStructShape { Fields.Length: > 0 } handleShape
			&& _shapes.GetValueOrDefault(handleShape.Fields[0].Type) is HirReferenceShape or HirRawPointerShape or HirDelegateShape { NativeAbi: not null }
			&& BindValue(unary.Operand) is { } handleOperand && handleOperand.Type.Equals(source.Identity))
		{
			return Add(new HirRawCast(NextId(), Origin(unary), result.Identity, source.Identity, handleOperand.Id, HirRawCastKind.HandleToPointer));
		}

		if (!IsRawCastPointerLike(source) || !IsRawCastPointerLike(result)
			|| BindValue(unary.Operand) is not { } operand || !operand.Type.Equals(source.Identity))
			return null;

		var sourcePointer = source.Identity.Equals(TypeSymbol.String.Identity)
			|| _shapes.GetValueOrDefault(source.Identity) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
		var targetPointer = _shapes.GetValueOrDefault(result.Identity) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
		var kind = sourcePointer && targetPointer ? HirRawCastKind.Reinterpret
			: sourcePointer ? HirRawCastKind.PointerToInteger
			: HirRawCastKind.IntegerToPointer;
		return Add(new HirRawCast(NextId(), Origin(unary), result.Identity, source.Identity, operand.Id, kind));
	}

	/// <summary>
	/// Raw representation casts admit scalar integers, unmanaged pointers and
	/// native delegates, whose unmanaged calling-convention word is carried as
	/// a pointer-sized value.
	/// </summary>
	private bool IsRawCastPointerLike(TypeSymbol type)
	{
		return type.Identity.Equals(TypeSymbol.String.Identity) || IsScalar(type) || CaptureRawPointer(type)
			|| type is DelegateTypeSymbol { IsNative: true } && CaptureDelegate(type);
	}

	private HirRawDereferencePlace? BindRawDereference(UnaryExpressionSyntax unary, TypeSymbol source, TypeSymbol result)
	{
		if (!CaptureRawPointer(source) || !IsStorage(result) || BindValue(unary.Operand) is not { } pointer
			|| !pointer.Type.Equals(source.Identity) || !source.Identity.MatchesRawPointer(result.Identity))
			return null;

		return Add(new HirRawDereferencePlace(NextId(), Origin(unary), result.Identity, pointer.Id));
	}

	/// <summary>
	/// Materializes a lexical storage path from the checked finite binding
	/// facts. Read-only paths are valid places but cannot be assignment targets.
	/// </summary>
	private HirPlace? BindPlace(ExpressionSyntax expression)
	{
		RequireKnownExecutableSyntax(expression, nameof(BindPlace));
		if (context.Facts.ReceiverFields.TryGetValue(expression, out var receiverField))
			return BindReceiverField(expression, receiverField);

		if (expression is IdentifierExpressionSyntax identifier && FindLocal(identifier.Name) is { } local)
			return Add(new HirLocalPlace(NextId(), Origin(identifier), local.Type, local.Id, local.IsMutable));

		if (context.Facts.GlobalPlaces.TryGetValue(expression, out var global))
			return BindGlobalPlace(expression, global);

		if (expression is UnaryExpressionSyntax { Operator: "*" } dereference
			&& context.Facts.RawUnaryExpressions.TryGetValue(dereference, out var raw))
			return BindRawDereference(dereference, raw.Operand, raw.Result);

		var fact = aggregates?.Expressions.GetValueOrDefault(expression);
		if (expression is MemberAccessExpressionSyntax member)
		{
			if (member.MemberName == "Some"
				&& !context.Facts.ReceiverFields.ContainsKey(expression)
				&& !context.Facts.RawUnionPlaces.ContainsKey(member)
				&& !context.Facts.UnionPlaces.ContainsKey(member)
				&& !context.Facts.FieldPlaces.ContainsKey(member)
				&& fact is null)
			{
				if (BindValue(member) is not { } optionPayload
					|| _shapes.GetValueOrDefault(optionPayload.Type) is not HirReferenceShape
					|| Dereference(optionPayload) is not { } payloadPlace)
					return null;

				return payloadPlace;
			}

			if (BindPlace(member.Expression) is not { } receiver)
				return null;

			if (_shapes.GetValueOrDefault(receiver.Type) is HirReferenceShape)
			{
				var reference = Add(new HirLoad(NextId(), receiver.Origin, receiver.Type, receiver.Id));
				if (Dereference(reference) is not { } referent)
					return null;

				receiver = referent;
			}

			if (context.Facts.RawUnionPlaces.TryGetValue(member, out var rawField))
			{
				if (!receiver.Type.Equals(rawField.Owner) || _shapes.GetValueOrDefault(rawField.Owner) is not HirRawUnionShape rawUnion
					|| rawField.Ordinal < 0 || rawField.Ordinal >= rawUnion.Fields.Length || !rawUnion.Fields[rawField.Ordinal].Type.Equals(rawField.Type))
					return null;

				return Add(new HirRawUnionFieldPlace(NextId(), Origin(member), rawField.Type, IsProjectionWritable(receiver), receiver.Id, rawField.Owner, rawField.Ordinal));
			}

			if (context.Facts.UnionPlaces.TryGetValue(member, out var payload))
			{
				if (!receiver.Type.Equals(payload.Owner) || payload.Type.Equals(TypeSymbol.Void.Identity)
					|| !Equals(GetTaggedPayload(payload.Owner, payload.Ordinal), payload.Type))
					return null;

				return Add(new HirUnionPayloadPlace(NextId(), Origin(member), payload.Type, receiver.IsWritable,
					receiver.Id, payload.Owner, payload.Ordinal));
			}

			// The finite replay descriptor is authoritative when available.
			// Ordinary binding supplies the same logical slot otherwise.
			if (fact is { FieldOrdinals.Length: 1 })
				return ProjectReceiverField(Origin(member), receiver, (receiver.Type, fact.Type, fact.FieldOrdinals[0]));

			return context.Facts.FieldPlaces.TryGetValue(member, out var selected)
				? ProjectReceiverField(Origin(member), receiver, selected) : null;
		}

		if (expression is IndexExpressionSyntax sliceIndex && context.Facts.SlicePlaces.TryGetValue(sliceIndex, out var selectedSlice))
		{
			if (BindValue(sliceIndex.Left) is not { } slice || !slice.Type.Equals(selectedSlice.Slice)
				|| _shapes.GetValueOrDefault(slice.Type) is not HirSliceShape sliceShape || !sliceShape.Element.Equals(selectedSlice.Element)
				|| BindValue(sliceIndex.Index) is not { } subscript || !subscript.Type.Equals(selectedSlice.Index))
				return null;

			return Add(new HirSliceIndexPlace(NextId(), Origin(sliceIndex), sliceShape.Element, slice.Id, subscript.Id, selectedSlice.Index));
		}

		if (expression is IndexExpressionSyntax rawIndex && context.Facts.RawPointerPlaces.TryGetValue(rawIndex, out var selectedRaw))
		{
			if (BindValue(rawIndex.Left) is not { } pointer || !pointer.Type.Equals(selectedRaw.Pointer)
				|| _shapes.GetValueOrDefault(pointer.Type) is not HirRawPointerShape rawShape || !rawShape.Element.Equals(selectedRaw.Element)
				|| BindValue(rawIndex.Index) is not { } subscript || !subscript.Type.Equals(selectedRaw.Index))
				return null;

			return Add(new HirRawIndexPlace(NextId(), Origin(rawIndex), rawShape.Element, pointer.Id, subscript.Id, selectedRaw.Index));
		}

		if (expression is IndexExpressionSyntax index && BindPlace(index.Left) is { } array
			&& _shapes.GetValueOrDefault(array.Type) is HirArrayShape shape)
		{
			var selected = fact is not null
				? shape.Element.Equals(fact.Type)
				: !context.Facts.ArrayPlaces.TryGetValue(index, out var ordinary)
					|| ordinary.Array.Equals(array.Type) && ordinary.Element.Equals(shape.Element) && ordinary.Extent == shape.Extent;
			if (!selected || BindValue(index.Index) is not { } subscript || !ScalarPrimitiveFacts.IsInteger(subscript.Type))
				return null;

			return Add(new HirIndexPlace(NextId(), Origin(index), shape.Element, IsProjectionWritable(array), array.Id, subscript.Id, shape.Extent));
		}

		return null;
	}

	/// <summary>
	/// Global lookup has already selected a declaration. Ordinary non-owning
	/// storage and imported native objects retain their distinct access contracts.
	/// </summary>
	private HirGlobalPlace? BindGlobalPlace(ExpressionSyntax expression, VariableSymbol symbol)
	{
		if (symbol.IsForeign && !NativeAbiRepresentability.IsNativeAbiRepresentable(symbol.Type, NativeAbiPosition.ForeignGlobalStorage)
			|| symbol.Type is SliceTypeSymbol or UnionTypeSymbol { IsNpoEligible: true }
			|| OwnershipTypeFacts.NeedsDestruction(symbol.Type, context)
			|| !(symbol.IsForeign ? CaptureNativeObjectStorage(symbol.Type) : IsStorage(symbol.Type))
			|| context.GetHirGlobalStorage(symbol) is not { } global)
			return null;

		_globals[global.Identity] = global;
		return Add(new HirGlobalPlace(NextId(), Origin(expression), global.Type, global.IsMutable, global.Identity));
	}

	/// <summary>
	/// Projects the selected logical field from the actual enclosing reference.
	/// The receiver's referent controls access; no member lookup is repeated.
	/// </summary>
	private HirPlace? BindReceiverField(ExpressionSyntax expression, (TypeIdentity Owner, TypeIdentity Type, int Ordinal) field)
	{
		var origin = Origin(expression);
		if (_shapes.GetValueOrDefault(field.Owner) is not HirStructShape)
			return BindReceiverUnionPayload(origin, field);

		if (expression is MemberAccessExpressionSyntax member && context.Facts.ReceiverFields.ContainsKey(member.Expression))
		{
			if (BindPlace(member.Expression) is not { } parent)
				return null;

			return ProjectReceiverField(origin, parent, field);
		}

		return BindEnclosingField(origin, field);
	}

	/// <summary>
	/// Lifted tagged-union variants use the enclosing receiver in the same way
	/// as struct fields; the selected variant ordinal identifies the logical
	/// payload projection rather than an ordinary field slot.
	/// </summary>
	private HirUnionPayloadPlace? BindReceiverUnionPayload(HirOrigin origin, (TypeIdentity Owner, TypeIdentity Type, int Ordinal) field)
	{
		if (_shapes.GetValueOrDefault(field.Owner) is not (HirOptionShape or HirResultShape or HirUnionShape)
			|| FindLocal("this") is not { IsParameter: true } local || local.Id.Ordinal != 0
			|| _shapes.GetValueOrDefault(local.Type) is not HirReferenceShape reference || !reference.Referent.Equals(field.Owner)
			|| GetTaggedPayload(field.Owner, field.Ordinal) is not { } payload || !payload.Equals(field.Type)
			|| payload.Equals(TypeSymbol.Void.Identity))
			return null;

		var slot = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
		var load = Add(new HirLoad(NextId(), origin, slot.Type, slot.Id));
		if (Dereference(load) is not { } referent || !referent.Type.Equals(field.Owner))
			return null;

		return Add(new HirUnionPayloadPlace(NextId(), origin, payload, referent.IsWritable, referent.Id, field.Owner, field.Ordinal));
	}

	/// <summary>
	/// Both implicit field access and a selected field receiver use the
	/// enclosing reference, rather than a fabricated local with the field name.
	/// </summary>
	private HirFieldPlace? BindEnclosingField(HirOrigin origin, (TypeIdentity Owner, TypeIdentity Type, int Ordinal) field)
	{
		if (FindLocal("this") is not { IsParameter: true } local
			|| _shapes.GetValueOrDefault(local.Type) is not HirReferenceShape reference || !reference.Referent.Equals(field.Owner))
			return null;

		var slot = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
		var load = Add(new HirLoad(NextId(), origin, slot.Type, slot.Id));
		if (Dereference(load) is not { } referent)
			return null;

		return ProjectReceiverField(origin, referent, field);
	}

	/// <summary>
	/// Returns a logical variant payload from a frozen storage shape.
	/// </summary>
	private TypeIdentity? GetTaggedPayload(TypeIdentity owner, int ordinal)
	{
		return _shapes.GetValueOrDefault(owner) switch
		{
			HirUnionShape union when ordinal >= 0 && ordinal < union.Variants.Length => union.Variants[ordinal].Type,
			HirOptionShape option when ordinal == option.SomeOrdinal => option.Payload,
			HirResultShape result when ordinal == result.Ok.Ordinal => result.Ok.Payload,
			HirResultShape result when ordinal == result.Err.Ordinal => result.Err.Payload,
			_ => null
		};
	}

	private bool IsProjectionWritable(HirPlace receiver)
	{
		return receiver.IsWritable || receiver is HirLocalPlace local && _locals[local.Local.Ordinal].AllowsProjectionWrite;
	}

	private HirFieldPlace? ProjectReceiverField(HirOrigin origin, HirPlace receiver, (TypeIdentity Owner, TypeIdentity Type, int Ordinal) field)
	{
		if (!receiver.Type.Equals(field.Owner) || _shapes.GetValueOrDefault(field.Owner) is not HirStructShape structure
			|| field.Ordinal < 0 || field.Ordinal >= structure.Fields.Length || !structure.Fields[field.Ordinal].Type.Equals(field.Type))
			return null;

		return Add(new HirFieldPlace(NextId(), origin, field.Type, IsProjectionWritable(receiver), receiver.Id, field.Owner, field.Ordinal));
	}

	/// <summary>
	/// Explicit borrows in checked local initializers and call arguments
	/// form a reference to a place, not a copy of its contents.
	/// </summary>
	private HirBorrow? BindBorrow(BorrowExpressionSyntax borrow, TypeIdentity type)
	{
		if (_shapes.GetValueOrDefault(type) is not HirReferenceShape shape
			|| BindPlace(borrow.Expression) is not { } place)
			return null;

		// Reborrowing a checked reference binding selects its referent,
		// not the storage containing the reference descriptor. Retain
		// the existing capability of that evaluated handle.
		if (!place.Type.Equals(shape.Referent) && _shapes.GetValueOrDefault(place.Type) is HirReferenceShape source
			&& source.Referent.Equals(shape.Referent))
		{
			var reference = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
			if (Dereference(reference) is not { } referent)
				return null;

			place = referent;
		}

		if (!place.Type.Equals(shape.Referent) || shape.IsMutable && !place.IsWritable)
			return null;

		if (!context.Facts.CapturedIndexLoans.TryGetValue(borrow, out var selected))
			return Add(new HirBorrow(NextId(), Origin(borrow), type, place.Id, shape.IsMutable));

		if (!ReferenceEquals(selected.Projection, borrow.Expression) || place is not (HirIndexPlace or HirFieldPlace))
			return null;

		var conflicts = ImmutableArray.CreateBuilder<HirOperationId>();
		foreach (var earlier in selected.Conflicts)
		{
			if (!_capturedLoans.TryGetValue(earlier, out var id))
				return null;

			conflicts.Add(id);
		}

		var loan = Add(new HirBorrow(NextId(), Origin(borrow), type, place.Id, shape.IsMutable)
		{
			CapturesIndex = true,
			ConflictingLoans = conflicts.ToImmutable()
		});
		if (!_capturedLoans.TryAdd(borrow, loan.Id))
			return null;

		return loan;
	}

	private HirDereferencePlace? Dereference(HirValue reference)
	{
		if (_shapes.GetValueOrDefault(reference.Type) is not HirReferenceShape shape)
			return null;

		return Add(new HirDereferencePlace(NextId(), reference.Origin, shape.Referent, shape.IsMutable, reference.Id));
	}

	/// <summary>
	/// Forms a fresh resource from the validated logical field slots.
	/// No owned local is copied or implicitly consumed by this operation.
	/// </summary>
	private HirValue? BindOwnedValue(ExpressionSyntax expression, TypeIdentity type)
	{
		if (!ownershipReady || !IsOwnedStorage(type))
			return null;

		if (type.Equals(TypeSymbol.String.Identity))
		{
			if (expression is DefaultExpressionSyntax)
				return null;

			if (expression is IdentifierExpressionSyntax or MemberAccessExpressionSyntax or IndexExpressionSyntax)
				return BindOwnedMove(expression);

			if (expression is StringLiteralExpressionSyntax or BinaryExpressionSyntax or InterpolatedStringExpressionSyntax
				or TernaryExpressionSyntax or CoalesceExpressionSyntax or CatchExpressionSyntax or OptionalChainExpressionSyntax
				or CallExpressionSyntax or NameofExpressionSyntax)
				return BindValue(expression) is { } text && text.Type.Equals(type) ? text : null;

			return null;
		}

		HirValue? value = expression switch
		{
			DefaultExpressionSyntax formation when HirDefaultRecipe.FormsWithoutActiveResources(type, _shapes)
				=> BindDefault(formation),
			StructInitializationExpressionSyntax { Initializers.Count: 1 } tagged when IsOwnedTaggedStorage(type)
				=> BindTaggedInitializer(tagged, tagged.Initializers[0]),
			ParenthesizedStructInitializerExpressionSyntax { Initializers.Count: 1 } tagged when IsOwnedTaggedStorage(type)
				=> BindTaggedInitializer(tagged, tagged.Initializers[0]),
			StructInitializationExpressionSyntax fresh => BindOwnedInitializer(fresh, type),
			ArrayInitializationExpressionSyntax array when _shapes.GetValueOrDefault(type) is HirArrayShape shape
				=> BindArrayInitializer(array, shape),
			IdentifierExpressionSyntax identifier => BindOwnedMove(identifier),
			MemberAccessExpressionSyntax member => BindOwnedMove(member),
			IndexExpressionSyntax index => BindOwnedMove(index),
			CallExpressionSyntax call => BindCall(call),
			TypeofExpressionSyntax descriptor => BindValue(descriptor),
			TernaryExpressionSyntax conditional => BindValue(conditional),
			CoalesceExpressionSyntax coalesce => BindCoalesce(coalesce),
			CatchExpressionSyntax catcher => BindCatchValue(catcher),
			OptionalChainExpressionSyntax chain => BindOptionalChain(chain),
			_ => null
		};

		return value is not null && value.Type.Equals(type) ? value : null;
	}

	/// <summary>
	/// Converts a selected consuming read to a body-local place reference.
	/// This does not resolve ownership again or create a normal load.
	/// </summary>
	private HirOwnedMove? BindOwnedMove(ExpressionSyntax expression)
	{
		if (!ownershipReady)
			return null;

		var runtimeSelected = false;
		MovePath? projectionPath = null;
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				if (FindLocal(identifier.Name) is { } actionLocal && _actionOwnedLocals.Contains(actionLocal.Id))
				{
					break;
				}

				if (!context.Facts.WholeOwnerMoves.TryGetValue(identifier, out var whole)
					|| whole.Depth != 0 || whole.Root != identifier.Name || FindLocal(identifier.Name) is null)
					return null;

				break;

			case MemberAccessExpressionSyntax member:
				if (context.Facts.OwnedProjectionMoves.TryGetValue(member, out var selected))
				{
					if (selected.Depth == 0 || !selected.Equals(MovePathBuilder.TryBuild(member))
						|| FindLocal(selected.Root) is not { } local || !IsOwnedStorage(local.Type)
						|| selected.Steps.Any(step => step.Kind != ProjectionStepKind.Field))
						return null;

					projectionPath = selected;
				}
				else if (MovePathBuilder.TryBuild(member) is { Depth: > 0 } actionPath
					&& actionPath.Steps.All(step => step.Kind == ProjectionStepKind.Field)
					&& FindLocal(actionPath.Root) is { } actionRoot && _actionOwnedLocals.Contains(actionRoot.Id)
					&& IsOwnedStorage(actionRoot.Type))
				{
					projectionPath = actionPath;
				}
				else
				{
					return null;
				}

				break;

			case IndexExpressionSyntax { Left: IdentifierExpressionSyntax arrayRoot } index:
				if (FindLocal(arrayRoot.Name) is not { } owner
					|| _shapes.GetValueOrDefault(owner.Type) is not HirArrayShape array || !IsOwnedStorage(array.Element))
					return null;

				if (context.Facts.DynamicMoves.TryGetValue(index, out var dynamicMove))
				{
					if (owner.IsParameter || !owner.IsMutable || dynamicMove.ArrayName != arrayRoot.Name
						|| dynamicMove.ArraySize != array.Extent || !ReferenceEquals(dynamicMove.Index, index.Index)
						|| MovePathBuilder.TryGetConstantIndex(index.Index, out _))
						return null;

					runtimeSelected = true;
				}
				else if (!context.Facts.OwnedProjectionMoves.TryGetValue(index, out var element)
					|| element.Depth != 1 || element.Root != arrayRoot.Name || element.Steps[0].Kind != ProjectionStepKind.FixedIndex
					|| !MovePathBuilder.TryGetConstantIndex(index.Index, out var ordinal) || element.Steps[0].Index != ordinal
					|| ordinal < 0 || ordinal >= array.Extent)
				{
					return null;
				}

				break;

			default:
				return null;
		}

		if (BindPlace(expression) is not { } place || !IsOwnedStorage(place.Type)
			|| expression is MemberAccessExpressionSyntax
				&& (projectionPath is not { } fieldPath || !MatchesOwnedFieldPath(place, fieldPath))
			|| expression is IndexExpressionSyntax && place is not HirIndexPlace)
			return null;

		var statePlan = _shapes.GetValueOrDefault(place.Type) is HirArrayShape arrayShape
			? new OwnershipArrayStatePlan(arrayShape.Type, arrayShape.Element, arrayShape.Extent) : null;
		return Add(new HirOwnedMove(NextId(), Origin(expression), place.Type, place.Id)
		{
			RuntimeSelected = runtimeSelected,
			ArrayState = statePlan
		});
	}

	/// <summary>
	/// Checks a selected field path against the actual lexical root and bound
	/// declaration slots. Every ancestor must be destructor-free struct storage.
	/// </summary>
	private bool MatchesOwnedFieldPath(HirPlace place, MovePath path)
	{
		for (var index = path.Depth - 1; index >= 0; index--)
		{
			if (place is not HirFieldPlace field || _shapes.GetValueOrDefault(field.Owner) is not HirStructShape { Destructor: null } owner
				|| field.FieldOrdinal < 0 || field.FieldOrdinal >= owner.Fields.Length
				|| owner.Fields[field.FieldOrdinal].Name != path.Steps[index].Name
				|| _operations[field.Receiver.Ordinal] is not HirPlace receiver)
				return false;

			place = receiver;
		}

		return place is HirLocalPlace root && FindLocal(path.Root)?.Id == root.Local;
	}

	/// <summary>
	/// Forms a fresh resource from the selected initializer slots.
	/// </summary>
	private HirStructValue? BindOwnedInitializer(StructInitializationExpressionSyntax syntax, TypeIdentity type)
	{
		if (!context.Facts.OwnedInitializers.TryGetValue(syntax, out var selected) || !selected.Type.Identity.Equals(type)
			|| _shapes.GetValueOrDefault(type) is not HirStructShape shape || !IsOwnedStorage(type)
			|| selected.Ordinals.Length != shape.Fields.Length || syntax.Initializers.Count != shape.Fields.Length)
			return null;

		var fields = ImmutableArray.CreateBuilder<HirFieldInitializer>();
		for (var index = 0; index < syntax.Initializers.Count; index++)
		{
			var ordinal = selected.Ordinals[index];
			if (ordinal < 0 || ordinal >= shape.Fields.Length
				|| BindAggregateOperand(syntax.Initializers[index].Expression, shape.Fields[ordinal].Type) is not { } value)
				return null;

			fields.Add(new HirFieldInitializer(ordinal, value.Id));
		}

		return Add(new HirStructValue(NextId(), Origin(syntax), type, fields.ToImmutable()));
	}

	/// <summary>
	/// Inline array literals use the exact field or variant type already
	/// selected by binding. The ordinary operand evaluation order remains
	/// unchanged and no array state is inferred from payload bytes.
	/// </summary>
	private HirValue? BindAggregateOperand(ExpressionSyntax expression, TypeIdentity type)
	{
		if (expression is NullLiteralExpressionSyntax && _shapes.GetValueOrDefault(type) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null })
			return Add(new HirRawNull(NextId(), Origin(expression), type));

		if (expression is NullLiteralExpressionSyntax && _shapes.GetValueOrDefault(type) is HirOptionShape nullOption)
			return Add(new HirOptionValue(NextId(), Origin(expression), type, nullOption.NoneOrdinal, null));

		if ((expression is LambdaExpressionSyntax || context.Facts.FunctionConversions.ContainsKey(expression))
			&& _shapes.GetValueOrDefault(type) is HirDelegateShape)
		{
			var callable = BindTargetTypedCallable(expression, type);
			return callable is not null && callable.Type.Equals(type) ? callable : null;
		}

		var value = expression is ArrayInitializationExpressionSyntax array
			&& _shapes.GetValueOrDefault(type) is HirArrayShape shape
			? BindArrayInitializer(array, shape)
			: expression is ArrayReplicationExpressionSyntax replication
				&& _shapes.GetValueOrDefault(type) is HirArrayShape replicated
				? BindArrayReplication(replication, type, replicated.Element, replicated.Extent)
				: BindValue(expression);
		if (value is not null)
			value = ApplyBoundaryConversion(expression, value);
		if (value is not null && !value.Type.Equals(type)
			&& _shapes.GetValueOrDefault(value.Type) is HirReferenceShape { IsMutable: true } from
			&& _shapes.GetValueOrDefault(type) is HirReferenceShape { IsMutable: false } to
			&& from.Referent.Equals(to.Referent))
			value = Add(new HirReferenceQualification(NextId(), value.Origin, type, value.Type, value.Id));

		return value is not null && value.Type.Equals(type) ? value : null;
	}

	/// <summary>
	/// Consumes the finite aggregate replay descriptor or the exact struct
	/// initializer slots published by ordinary semantic validation.
	/// </summary>
	private HirValue? BindAggregate(ExpressionSyntax expression)
	{
		var fact = aggregates?.Expressions.GetValueOrDefault(expression);
		if (fact is null)
		{
			if (!context.Facts.StructInitializers.TryGetValue(expression, out var selected)
				|| !CaptureOptionPayload(selected.Type))
				return null;

			fact = new HirAggregateFact(selected.Type.Identity, selected.Ordinals);
		}

		switch (expression)
		{
			case StructInitializationExpressionSyntax initializer:
				return BindStructFields(initializer, initializer.Initializers, fact);

			case ParenthesizedStructInitializerExpressionSyntax contextual:
				return BindStructFields(contextual, contextual.Initializers, fact);

			case ArrayInitializationExpressionSyntax array:
				{
					var elements = ImmutableArray.CreateBuilder<HirOperationId>();
					foreach (var element in array.Elements)
					{
						if (BindValue(element) is not { } value)
							return null;

						elements.Add(value.Id);
					}

					return Add(new HirArrayValue(NextId(), Origin(array), fact.Type, elements.ToImmutable()));
				}

			case ArrayReplicationExpressionSyntax replication:
				if (aggregates?.Shapes.GetValueOrDefault(fact.Type) is not HirArrayShape shape
					|| BindValue(replication.Value) is not { } repeated)
					return null;

				return Add(new HirArrayReplication(NextId(), Origin(replication), fact.Type, repeated.Id, shape.Extent));

			default:
				return null;
		}
	}

	private HirArrayReplication? BindArrayReplication(ArrayReplicationExpressionSyntax replication, TypeIdentity type,
		TypeIdentity element, int extent)
	{
		if (_shapes.GetValueOrDefault(type) is not HirArrayShape shape || shape.Extent != extent
			|| !shape.Element.Equals(element) || BindValue(replication.Value) is not { } repeated
			|| !repeated.Type.Equals(element))
			return null;

		return Add(new HirArrayReplication(NextId(), Origin(replication), type, repeated.Id, extent));
	}

	/// <summary>
	/// Materializes the selected field slots in written evaluation order,
	/// independently of the source initializer spelling.
	/// </summary>
	private HirStructValue? BindStructFields(ExpressionSyntax syntax, IReadOnlyList<MemberInitializerSyntax> initializers, HirAggregateFact fact)
	{
		if (fact.FieldOrdinals.Length < initializers.Count)
			return null;

		var shape = _shapes.GetValueOrDefault(fact.Type) as HirStructShape;
		var fields = ImmutableArray.CreateBuilder<HirFieldInitializer>();
		for (var index = 0; index < initializers.Count; index++)
		{
			var ordinal = fact.FieldOrdinals[index];
			var expression = initializers[index].Expression;
			if (shape is null || ordinal < 0 || ordinal >= shape.Fields.Length)
				return null;

			var fieldType = shape.Fields[ordinal].Type;
			if (expression is BorrowExpressionSyntax borrow && _shapes.GetValueOrDefault(fieldType) is HirReferenceShape)
			{
				var borrowed = BindBorrow(borrow, fieldType);
				if (borrowed is null || ApplyBoundaryConversion(expression, borrowed) is not { } converted)
					return null;

				fields.Add(new HirFieldInitializer(ordinal, converted.Id));
				continue;
			}

			if (BindAggregateOperand(expression, fieldType) is not { } value)
				return null;

			fields.Add(new HirFieldInitializer(ordinal, value.Id));
		}

		for (var index = initializers.Count; index < fact.FieldOrdinals.Length; index++)
		{
			var ordinal = fact.FieldOrdinals[index];
			if (shape is null || ordinal < 0 || ordinal >= shape.Fields.Length)
				return null;

			var fieldType = shape.Fields[ordinal].Type;
			if (_shapes.GetValueOrDefault(fieldType) is not (HirReferenceShape or HirRawPointerShape)
				|| !HirDefaultRecipe.IsSupported(fieldType, _shapes))
				return null;

			var empty = Add(new HirFormDefault(NextId(), Origin(syntax), fieldType, FormationContextKind.Embedded));
			fields.Add(new HirFieldInitializer(ordinal, empty.Id));
		}

		return Add(new HirStructValue(NextId(), Origin(syntax), fact.Type, fields.ToImmutable()));
	}

	/// <summary>
	/// Captures the existing single-register-result assembly contract without
	/// inventing a writeback to the output marker. Only scalar operands and
	/// lexical output markers are admitted by this finite seam.
	/// </summary>
	private HirInlineAsm? BindInlineAsm(AsmExpressionSyntax asm)
	{
		if (!context.Facts.InlineAsm.TryGetValue(asm, out var selected)
			|| selected.Operands.Length != asm.Operands.Count
			|| !(IsScalar(selected.Result) || selected.Result.Equals(TypeSymbol.Void)))
			return null;

		var operands = ImmutableArray.CreateBuilder<HirAsmOperand>();
		for (var index = 0; index < asm.Operands.Count; index++)
		{
			var operand = asm.Operands[index];
			var type = selected.Operands[index];
			if (!IsScalar(type))
				return null;

			if (operand.IsOutput)
			{
				if (operand.Expression is not IdentifierExpressionSyntax identifier || FindLocal(identifier.Name) is not { } local
					|| !local.Type.Equals(type.Identity) || !type.Equals(selected.Result))
					return null;

				operands.Add(new HirAsmOperand(operand.Name, operand.Constraint, type.Identity, null, local.Id));
			}
			else
			{
				if (BindValue(operand.Expression) is not { } value || !value.Type.Equals(type.Identity))
					return null;

				operands.Add(new HirAsmOperand(operand.Name, operand.Constraint, type.Identity, value.Id, null));
			}
		}

		return Add(new HirInlineAsm(NextId(), Origin(asm), selected.Result.Identity, asm.Template, operands.ToImmutable(), [.. asm.Clobbers], asm.Options));
	}

	/// <summary>
	/// Consumes the successful formation verdict without querying defaultability
	/// again. The finite storage contract supplies the logical default recipe.
	/// </summary>
	private HirFormDefault? BindDefault(DefaultExpressionSyntax syntax)
	{
		if (!context.Facts.DefaultPlans.TryGetValue(syntax, out var plan) || !plan.IsEligible
			|| plan.State != DefaultabilityState.Eligible || !IsStorage(plan.Type)
			|| !HirDefaultRecipe.IsSupported(plan.Type.Identity, _shapes))
			return null;

		return Add(new HirFormDefault(NextId(), Origin(syntax), plan.Type.Identity, plan.Context.Kind));
	}

	/// <summary>
	/// Pure receiver-type probe used to avoid materializing an obsolete
	/// local reference when a tagged union's 'Some' field spelling is not
	/// the nullable pointer option projection.
	/// </summary>
	private bool IsNpoOptionExpression(ExpressionSyntax expression)
	{
		TypeIdentity? identity = expression switch
		{
			IdentifierExpressionSyntax identifier when FindLocal(identifier.Name) is { } local => local.Type,
			IdentifierExpressionSyntax identifier when context.Facts.ReceiverFields.TryGetValue(identifier, out var field) => field.Type,
			IdentifierExpressionSyntax identifier when context.Facts.GlobalPlaces.TryGetValue(identifier, out var global) => global.Type.Identity,
			MemberAccessExpressionSyntax member when context.Facts.ReceiverFields.TryGetValue(member, out var field) => field.Type,
			MemberAccessExpressionSyntax member when context.Facts.UnionPlaces.TryGetValue(member, out var field) => field.Type,
			MemberAccessExpressionSyntax member when context.Facts.RawUnionPlaces.TryGetValue(member, out var field) => field.Type,
			MemberAccessExpressionSyntax member when context.Facts.FieldPlaces.TryGetValue(member, out var field) => field.Type,
			IndexExpressionSyntax index when context.Facts.ArrayPlaces.TryGetValue(index, out var array) => array.Element,
			IndexExpressionSyntax index when context.Facts.SlicePlaces.TryGetValue(index, out var slice) => slice.Element,
			_ => null
		};
		return identity is not null && _shapes.GetValueOrDefault(identity) is HirOptionShape { IsNpo: true };
	}

	private HirValue? BindValue(ExpressionSyntax expression)
	{
		RequireKnownExecutableSyntax(expression, nameof(BindValue));
		switch (expression)
		{
			case DefaultExpressionSyntax formation:
				return BindDefault(formation);

			case AsmExpressionSyntax asm:
				return BindInlineAsm(asm);

			case IntegerLiteralExpressionSyntax integer:
				{
					var type = TypeSymbol.IntegerLiteralType(integer.Value, integer.LiteralType);
					if (!IsScalar(type))
						return null;

					return Add(new HirInteger(NextId(), Origin(integer), type.Identity, integer.Value));
				}

			case BooleanLiteralExpressionSyntax boolean:
				return Add(new HirBoolean(NextId(), Origin(boolean), TypeSymbol.Bool.Identity, boolean.Value));

			case DoubleLiteralExpressionSyntax floating:
				{
					var type = floating.IsFloat ? TypeSymbol.Float.Identity : TypeSymbol.Double.Identity;
					var bits = floating.IsFloat
						? unchecked((uint)BitConverter.SingleToInt32Bits((float)floating.Value))
						: unchecked((ulong)BitConverter.DoubleToInt64Bits(floating.Value));
					return Add(new HirFloating(NextId(), Origin(floating), type, bits));
				}

			case CharacterLiteralExpressionSyntax character:
				return Add(new HirCharacter(NextId(), Origin(character), TypeSymbol.Char.Identity, character.Value));

			case StringLiteralExpressionSyntax literal:
				return Add(new HirString(NextId(), Origin(literal), TypeSymbol.String.Identity, literal.Value));

			case InterpolatedStringExpressionSyntax interpolation:
				return BindStringInterpolation(interpolation);

			case NameofExpressionSyntax name when context.Facts.NameofValues.TryGetValue(name, out var foldedName):
				return Add(new HirString(NextId(), Origin(name), TypeSymbol.String.Identity, foldedName));

			case TypeofExpressionSyntax descriptor:
				return context.Facts.TypeofConstants.TryGetValue(descriptor, out var constant)
					&& !constant.Subject.IsDependent
					&& (CaptureOptionPayload(constant.Descriptor)
						|| OwnershipTypeFacts.NeedsDestruction(constant.Descriptor, context) && CaptureOwnedStorage(constant.Descriptor))
					? Add(new HirTypeDescriptor(NextId(), Origin(descriptor), constant.Descriptor.Identity, constant.Subject, constant.Name, constant.Id))
					: null;

			case SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax:
				return context.Facts.LayoutConstants.TryGetValue(expression, out var layout) && layout >= 0
					? Add(new HirLayoutConstant(NextId(), Origin(expression), TypeSymbol.NUInt.Identity, (ulong)layout))
					: null;

			case IdentifierExpressionSyntax identifier when context.Facts.ReceiverFields.ContainsKey(identifier):
				return BindPlace(identifier) is { } field ? Add(new HirLoad(NextId(), Origin(identifier), field.Type, field.Id)) : null;

			case IdentifierExpressionSyntax identifier when context.Facts.GlobalPlaces.TryGetValue(identifier, out var global):
				return BindGlobalPlace(identifier, global) is { } globalPlace
					? Add(new HirLoad(NextId(), Origin(identifier), globalPlace.Type, globalPlace.Id)) : null;

			case IdentifierExpressionSyntax identifier when context.Facts.EnumVariantIdentifiers.TryGetValue(identifier, out var lifted) && CaptureEnum(lifted.Type):
				return Add(new HirEnumValue(NextId(), Origin(identifier), lifted.Type.Identity, lifted.Ordinal));

			case IdentifierExpressionSyntax identifier when FindLocal(identifier.Name) is { } local:
				if (local.Type.Equals(TypeSymbol.String.Identity))
					return Add(new HirLocalReference(NextId(), Origin(identifier), local.Type, local.Id));

				return IsOwnedStorage(local.Type)
					? BindOwnedMove(identifier)
					: Add(new HirLocalReference(NextId(), Origin(identifier), local.Type, local.Id));

			case MemberAccessExpressionSyntax member when context.Facts.EnumVariants.TryGetValue(member, out var variant):
				if (!CaptureEnum(variant.Type))
					return null;

				return Add(new HirEnumValue(NextId(), Origin(member), variant.Type.Identity, variant.Ordinal));

			case MemberAccessExpressionSyntax member when context.Facts.EnumMetadata.TryGetValue(member, out var metadata)
				&& metadata.Member == "Values":
				return BindEnumValues(member, metadata.Type);

			case MemberAccessExpressionSyntax member when context.Facts.EnumMetadata.TryGetValue(member, out var metadata):
				{
					var metadataValue = context.RequireEnumMetadata(metadata.Type, metadata.Member);
					return Add(new HirInteger(NextId(), Origin(member), TypeSymbol.Int.Identity, unchecked((ulong)(long)metadataValue)));
				}

			case MemberAccessExpressionSyntax member when context.Facts.TargetTypedOptionNone.TryGetValue(member, out var target):
				if (target is null || !CaptureOption(target) || _shapes[target.Identity] is not HirOptionShape none)
					return null;

				return Add(new HirOptionValue(NextId(), Origin(member), target.Identity, none.NoneOrdinal, null));

			case MemberAccessExpressionSyntax member when context.Facts.StringViews.TryGetValue(member, out var stringView)
				&& stringView.Kind != Semantics.StringViewKind.Chars:
				if (!CaptureSlice(stringView.ViewType)
					|| BindValue(member.Expression) is not { } viewedText
					|| !viewedText.Type.Equals(TypeSymbol.String.Identity))
					return null;

				return Add(new HirStringByteView(NextId(), Origin(member), stringView.ViewType.Identity, viewedText.Id,
					stringView.Kind == Semantics.StringViewKind.NChars));

			case MemberAccessExpressionSyntax member when context.Facts.SliceLengths.TryGetValue(member, out var stringType)
				&& stringType.Equals(TypeSymbol.String.Identity):
				var lengthSource = member.Expression is MemberAccessExpressionSyntax charsAccess
					&& context.Facts.StringViews.TryGetValue(charsAccess, out var charsView)
					&& charsView.Kind == Semantics.StringViewKind.Chars
						? charsAccess.Expression
						: member.Expression;
				if (BindValue(lengthSource) is not { } stringValue || !stringValue.Type.Equals(TypeSymbol.String.Identity))
					return null;

				return Add(new HirStringLength(NextId(), Origin(member), TypeSymbol.Int.Identity, stringValue.Id));

			case IndexExpressionSyntax scalarIndex when context.Facts.StringCharIndexes.TryGetValue(scalarIndex, out var scalarIndexType):
				if (scalarIndex.Left is not MemberAccessExpressionSyntax charsReceiver
					|| !context.Facts.StringViews.TryGetValue(charsReceiver, out var scalarView)
					|| scalarView.Kind != Semantics.StringViewKind.Chars
					|| BindValue(charsReceiver.Expression) is not { } scalarText
					|| !scalarText.Type.Equals(TypeSymbol.String.Identity)
					|| BindValue(scalarIndex.Index) is not { } scalarSubscript
					|| !scalarSubscript.Type.Equals(scalarIndexType))
					return null;

				return Add(new HirStringScalarAt(NextId(), Origin(scalarIndex), TypeSymbol.Char.Identity, scalarText.Id, scalarSubscript.Id));

			case MemberAccessExpressionSyntax member when context.Facts.SliceLengths.TryGetValue(member, out var sliceType):
				if (member.Expression is MemberAccessExpressionSyntax values && context.Facts.EnumMetadata.TryGetValue(values, out var valuesMetadata)
					&& valuesMetadata.Member == "Values")
				{
					var count = context.RequireEnumMetadata(valuesMetadata.Type, "Count");
					return Add(new HirInteger(NextId(), Origin(member), TypeSymbol.Int.Identity, unchecked((ulong)(long)count)));
				}

				if (BindValue(member.Expression) is not { } slice || !slice.Type.Equals(sliceType)
					|| _shapes.GetValueOrDefault(sliceType) is not HirSliceShape)
					return null;

				return Add(new HirSliceLength(NextId(), Origin(member), TypeSymbol.Int.Identity, slice.Id));

			case MemberAccessExpressionSyntax someMember when someMember.MemberName == "Some"
				&& IsNpoOptionExpression(someMember.Expression)
				&& BindValue(someMember.Expression) is { } optionReceiver
				&& _shapes.GetValueOrDefault(optionReceiver.Type) is HirOptionShape { IsNpo: true } optionShape:
				return Add(new HirOptionPayload(NextId(), Origin(someMember), optionShape.Payload, optionReceiver.Id));

			case MemberAccessExpressionSyntax member when ownershipReady && context.Facts.OwnedProjectionMoves.ContainsKey(member):
				return BindOwnedMove(member);

			case IndexExpressionSyntax index when ownershipReady && (context.Facts.OwnedProjectionMoves.ContainsKey(index)
				|| context.Facts.DynamicMoves.ContainsKey(index)):
				return BindOwnedMove(index);

			case MemberAccessExpressionSyntax or IndexExpressionSyntax:
				return BindPlace(expression) is { } place ? Add(new HirLoad(NextId(), Origin(expression), place.Type, place.Id)) : null;

			case StructInitializationExpressionSyntax initializer when ownershipReady && context.Facts.OwnedInitializers.TryGetValue(initializer, out var owned):
				return CaptureOwnedLocal(owned.Type) ? BindOwnedInitializer(initializer, owned.Type.Identity) : null;

			case StructInitializationExpressionSyntax initializer when initializer.Initializers.Count == 1
				&& context.Facts.RawUnionInitializers.ContainsKey(initializer.Initializers[0]):
				return BindRawUnionInitializer(initializer, initializer.Initializers[0]);

			case ParenthesizedStructInitializerExpressionSyntax initializer when initializer.Initializers.Count == 1
				&& context.Facts.RawUnionInitializers.ContainsKey(initializer.Initializers[0]):
				return BindRawUnionInitializer(initializer, initializer.Initializers[0]);

			case StructInitializationExpressionSyntax initializer when initializer.Initializers.Count == 1
				&& context.Facts.TaggedInitializers.ContainsKey(initializer.Initializers[0]):
				return BindTaggedInitializer(initializer, initializer.Initializers[0]);

			case ParenthesizedStructInitializerExpressionSyntax initializer when initializer.Initializers.Count == 1
				&& context.Facts.TaggedInitializers.ContainsKey(initializer.Initializers[0]):
				return BindTaggedInitializer(initializer, initializer.Initializers[0]);

			case StructInitializationExpressionSyntax or ParenthesizedStructInitializerExpressionSyntax or ArrayInitializationExpressionSyntax or ArrayReplicationExpressionSyntax:
				return BindAggregate(expression);

			case UnaryExpressionSyntax address when context.Facts.NativeFunctionAddresses.ContainsKey(address):
				return BindNativeAddress(address);

			case UnaryExpressionSyntax unary:
				return BindUnary(unary);

			case BinaryExpressionSyntax binary:
				return BindBinary(binary);

			case IsPatternExpressionSyntax { BoundName: null } pattern:
				return BindVariantTest(pattern);

			case CoalesceExpressionSyntax coalesce:
				return BindCoalesce(coalesce);

			case CatchExpressionSyntax catcher:
				return BindCatchValue(catcher);

			case OptionalChainExpressionSyntax chain:
				return BindOptionalChain(chain);

			case TernaryExpressionSyntax conditional:
				{
					if (BindValue(conditional.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
						|| BindValue(conditional.ThenExpression) is not { } thenValue
						|| BindValue(conditional.ElseExpression) is not { } elseValue
						|| !thenValue.Type.Equals(elseValue.Type) || thenValue.Type.Equals(TypeSymbol.Void.Identity))
						return null;

					if (_shapes.GetValueOrDefault(thenValue.Type) is HirArrayShape && IsOwnedStorage(thenValue.Type)
						&& context.GetResolvedConditionalArrayResult(conditional)?.Identity.Equals(thenValue.Type) != true)
						return null;

					return Add(new HirConditional(NextId(), Origin(conditional), thenValue.Type, condition.Id, thenValue.Id, elseValue.Id));
				}

			case CallExpressionSyntax call when context.Facts.IsLiveQueries.TryGetValue(call, out var query):
				return BindIsLive(call, query);

			case CallExpressionSyntax call when context.Facts.StringCalls.TryGetValue(call, out var stringCall):
				return BindStringCall(call, stringCall);

			case CallExpressionSyntax call when context.Facts.Calls.TryGetValue(call, out var synthesized)
				&& synthesized.Name.StartsWith("$Name$", StringComparison.Ordinal)
				|| context.Facts.Calls.TryGetValue(call, out synthesized)
					&& synthesized.Name.StartsWith("$HasFlag$", StringComparison.Ordinal):
				return BindSynthesizedEnumCall(call, synthesized);

			case CallExpressionSyntax call:
				return BindCall(call);

			default:
				return null;
		}
	}

	/// <summary>
	/// Binds one compiler-selected string operation against the receiver's local value.
	/// </summary>
	private HirValue? BindStringCall(CallExpressionSyntax call, Semantics.StringCallBinding binding)
	{
		var separator = call.FunctionName.LastIndexOf('.');
		if (separator <= 0)
		{
			return null;
		}

		var receiverName = call.FunctionName[..separator];
		if (FindLocal(receiverName) is not { } local || !local.Type.Equals(TypeSymbol.String.Identity))
		{
			return null;
		}

		var origin = Origin(call);
		var receiver = Add(new HirLocalReference(NextId(), origin, TypeSymbol.String.Identity, local.Id));
		return binding.Operation switch
		{
			Semantics.StringCallOperation.Clone =>
				Add(new HirStringClone(NextId(), origin, TypeSymbol.String.Identity, receiver.Id)),
			Semantics.StringCallOperation.AsCString =>
				Add(new HirStringAsCString(NextId(), origin, binding.ResultType.Identity, receiver.Id)),
			Semantics.StringCallOperation.AsUtf8Pointer =>
				Add(new HirStringAsUtf8Pointer(NextId(), origin, binding.ResultType.Identity, receiver.Id)),
			Semantics.StringCallOperation.TryAsCString =>
				Add(new HirStringTryAsCString(NextId(), origin, binding.ResultType.Identity, receiver.Id)),
			_ => null
		};
	}

	/// <summary>
	/// Binds the compiler-selected liveness query, never a name-matched call.
	/// It observes the local array's metadata rather than borrowing its payload.
	/// </summary>
	private HirIsLive? BindIsLive(CallExpressionSyntax syntax, IsLiveQuery query)
	{
		if (!ownershipReady || FindLocal(query.ArrayName) is not { } local || !local.IsParameter && !local.IsMutable
			|| _shapes.GetValueOrDefault(local.Type) is not HirArrayShape array || !IsOwnedStorage(array.Element)
			|| syntax.Arguments.Count != 1 || !ReferenceEquals(syntax.Arguments[0], query.Index)
			|| BindValue(query.Index) is not { } index || !ScalarPrimitiveFacts.IsInteger(index.Type))
			return null;

		return Add(new HirIsLive(NextId(), Origin(syntax), TypeSymbol.Bool.Identity, local.Id, index.Id, array.Extent));
	}

	/// <summary>
	/// Lowers the compiler-selected enum helpers without a callable body:
	/// Name compares against declared variants and HasFlag evaluates the
	/// masked membership test over the exact enum value.
	/// </summary>
	private HirValue? BindSynthesizedEnumCall(CallExpressionSyntax call, FunctionSymbol target)
	{
		var usesName = target.Name.StartsWith("$Name$", StringComparison.Ordinal);
		var usesHasFlag = target.Name.StartsWith("$HasFlag$", StringComparison.Ordinal);
		if (!usesName && !usesHasFlag)
			return null;

		var dot = call.FunctionName.IndexOf('.');
		if (dot <= 0)
			return null;

		var receiverName = call.FunctionName[..dot];
		if (FindLocal(receiverName) is not { } local || target.Parameters.Count == 0
			|| target.Parameters[0].Type is not PointerTypeSymbol { ReferencedType: EnumTypeSymbol enumeration }
			|| !CaptureEnum(enumeration))
			return null;

		if (usesHasFlag)
		{
			if (call.Arguments.Count != 1 || !IsPureEnumOperand(call.Arguments[0])
				|| _shapes.GetValueOrDefault(enumeration.Identity) is not HirEnumShape { IsFlags: true })
				return null;

			var receiver = BindLocalEnumValue(local, enumeration, Origin(call));
			if (receiver is null || BindValue(call.Arguments[0]) is not { } flagForIntersection
				|| !flagForIntersection.Type.Equals(enumeration.Identity))
				return null;

			var intersection = Add(new HirBinary(NextId(), Origin(call), enumeration.Identity, enumeration.Identity,
				"&", BuiltinBinaryOperatorKind.FlagsBitwise, receiver.Id, flagForIntersection.Id, new HirIntegerEdgeChecks(false, false, false, 0), false));
			if (BindValue(call.Arguments[0]) is not { } flagForComparison
				|| !flagForComparison.Type.Equals(enumeration.Identity))
				return null;

			return Add(new HirBinary(NextId(), Origin(call), TypeSymbol.Bool.Identity, enumeration.Identity,
				"==", BuiltinBinaryOperatorKind.EnumComparison, intersection.Id, flagForComparison.Id, new HirIntegerEdgeChecks(false, false, false, 0), false));
		}

		if (call.Arguments.Count != 0)
			return null;

		var arms = new List<(HirOperationId Condition, HirOperationId Value)>(enumeration.Variants.Count);
		for (var index = 0; index < enumeration.Variants.Count; index++)
		{
			var variant = enumeration.Variants[index];
			var receiver = BindLocalEnumValue(local, enumeration, Origin(call));
			if (receiver is null)
				return null;

			var value = Add(new HirEnumValue(NextId(), Origin(call), enumeration.Identity, index));
			var condition = Add(new HirBinary(NextId(), Origin(call), TypeSymbol.Bool.Identity, enumeration.Identity,
				"==", BuiltinBinaryOperatorKind.EnumComparison, receiver.Id, value.Id, new HirIntegerEdgeChecks(false, false, false, 0), false));
			var name = Add(new HirString(NextId(), Origin(call), TypeSymbol.String.Identity, variant.Name));
			arms.Add((condition.Id, name.Id));
		}

		HirValue result = Add(new HirString(NextId(), Origin(call), TypeSymbol.String.Identity, string.Empty));
		for (var index = arms.Count - 1; index >= 0; index--)
		{
			result = Add(new HirConditional(NextId(), Origin(call), TypeSymbol.String.Identity,
				arms[index].Condition, arms[index].Value, result.Id));
		}

		return result;
	}

	/// <summary>
	/// Reads a local enum receiver through a fresh reference so each synthetic
	/// comparison or mask consumes its own scalar value exactly once.
	/// </summary>
	private HirValue? BindLocalEnumValue(HirLocal local, EnumTypeSymbol enumeration, HirOrigin origin)
	{
		HirValue value = Add(new HirLocalReference(NextId(), origin, local.Type, local.Id));
		if (value.Type.Equals(enumeration.Identity))
			return value;

		if (_shapes.GetValueOrDefault(value.Type) is not HirReferenceShape reference
			|| !reference.Referent.Equals(enumeration.Identity) || Dereference(value) is not { } place)
			return null;

		return Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
	}

	/// <summary>
	/// Identifies side-effect-free enum operands that may be re-read for the
	/// two uses in the inline HasFlag comparison.
	/// </summary>
	private bool IsPureEnumOperand(ExpressionSyntax expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => context.Facts.EnumVariantIdentifiers.ContainsKey(identifier)
				|| FindLocal(identifier.Name) is not null,
			MemberAccessExpressionSyntax member => context.Facts.EnumVariants.ContainsKey(member),
			_ => false
		};
	}

	/// <summary>
	/// Adds a generated declaration to the closest enclosing ordinary region so
	/// stream-segment blocks retain their exact statement count.
	/// </summary>
	private void QueuePrelude(HirOperationId operation)
	{
		foreach (var frame in _pendingRegionPreludes)
		{
			if (frame.AcceptsPrelude)
			{
				frame.Operations.Add(operation);
				return;
			}
		}
	}

	/// <summary>
	/// Materializes the synthesized static enum values view as a hidden local
	/// array whose constant enum elements are exposed through a read-only slice.
	/// </summary>
	private HirValue? BindEnumValues(MemberAccessExpressionSyntax member, EnumTypeSymbol enumeration)
	{
		if (!CaptureEnum(enumeration))
			return null;

		var ordinals = new List<int>();
		for (var index = 0; index < enumeration.Variants.Count; index++)
		{
			var value = enumeration.Variants[index].Value;
			if (enumeration.IsFlags && !(value > 0 && (value & (value - 1)) == 0))
				continue;

			ordinals.Add(index);
		}

		if (ordinals.Count == 0)
			return null;

		var arrayType = context.GetArrayType(enumeration, ordinals.Count);
		var sliceType = context.GetSliceType(enumeration);
		if (!CaptureFixedArray(arrayType) || !CaptureSlice(sliceType))
			return null;

		var elements = ImmutableArray.CreateBuilder<HirOperationId>(ordinals.Count);
		foreach (var ordinal in ordinals)
			elements.Add(Add(new HirEnumValue(NextId(), Origin(member), enumeration.Identity, ordinal)).Id);

		var arrayValue = Add(new HirArrayValue(NextId(), Origin(member), arrayType.Identity, elements.ToImmutable()));
		var localName = $"$enum_values_{_hiddenLocalCount++}";
		if (!AddLocal(localName, arrayType, member, false, false, out var local))
			return null;

		var declaration = Add(new HirDeclaration(NextId(), Origin(member), local.Id, arrayValue.Id));
		QueuePrelude(declaration.Id);
		var place = Add(new HirLocalPlace(NextId(), Origin(member), arrayType.Identity, local.Id, false));
		return Add(new HirSliceFromArray(NextId(), Origin(member), sliceType.Identity, place.Id, ordinals.Count));
	}

	/// <summary>
	/// Copies the selected field or readonly receiver method. Written
	/// arguments are child operations of the conditional Some path, not
	/// eagerly evaluated siblings of the receiver.
	/// </summary>
	private HirOptionalChain? BindOptionalChain(OptionalChainExpressionSyntax syntax)
	{
		if (!context.Facts.OptionalChains.TryGetValue(syntax, out var selected) || !selected.IsSuccess
			|| selected.OptionType is not { } option || !CaptureOption(option)
			|| selected.ReceiverType is not { } receiverType || !receiverType.Identity.Equals(option.Identity)
			|| selected.PayloadType is not { } payload || !payload.Identity.Equals(((HirOptionShape)_shapes[option.Identity]).Payload)
			|| selected.MemberType is not { } memberType || selected.ResultType is not { } result || !IsReturnStorage(result)
			|| selected.Lifts != (memberType != TypeSymbol.Void)
			|| BindValue(syntax.Receiver) is not { } receiver || !receiver.Type.Equals(option.Identity))
			return null;

		var memberOwner = payload is PointerTypeSymbol loan ? loan.ReferencedType : payload;
		var ownerShape = _shapes.GetValueOrDefault(memberOwner.Identity);
		if (ownerShape is not (HirStructShape or HirDelegateShape { NativeAbi: null })
			|| option.IsNpoEligible && (ownerShape is not HirStructShape || IsOwnedStorage(memberOwner.Identity)))
			return null;

		HirOptionalMember member;
		var arguments = ImmutableArray.CreateBuilder<HirOperationId>();
		if (selected.MemberKind == OptionalChainMemberKind.Field && selected.FieldOrdinal is { } ordinal && !syntax.IsInvocation
			&& ownerShape is HirStructShape)
		{
			member = new HirOptionalField(ordinal);
		}
		else if (selected.MemberKind == OptionalChainMemberKind.Method && selected.HasExactMethodArguments
			&& selected.Method is { } method && syntax.Arguments is { } written
			&& method.IsInstanceExtension && method.DeclaredParameterStart == 1
			&& written.Count + selected.MethodDefaults.Count + 1 == method.Parameters.Count
			&& !method.IsExtern && !method.IsNativeAbi && !method.IsUnsafeBody && !method.IsVariadic
			&& !method.RequiresNoAliasPrecondition && method.IntrinsicName is null
			&& method.Parameters[0].Type is PointerTypeSymbol { IsMutable: false } reference && reference.ReferencedType.Equals(memberOwner))
		{
			var callOrigin = WrittenOrigin(syntax.Span);
			for (var index = 0; index < method.Parameters.Count - 1; index++)
			{
				var parameter = method.Parameters[index + 1];
				if (!CaptureOptionPayload(parameter.Type) || !HirCopyableCallValue.Supports(parameter.Type.Identity, _shapes))
					return null;

				HirValue? argument;
				if (index < written.Count)
				{
					if (BindValue(written[index]) is not { } writtenArgument || !writtenArgument.Type.Equals(parameter.Type.Identity))
						return null;

					argument = writtenArgument;
				}
				else
				{
					var omittedIndex = index - written.Count;
					if (omittedIndex >= selected.MethodDefaults.Count
						|| selected.MethodDefaults[omittedIndex] != parameter.DefaultArgument
						|| parameter.DefaultArgument is not { } omitted)
						return null;

					var origin = context.CreateDefaultedArgumentOrigin(method, parameter, callOrigin, index + 1);
					argument = Add(new HirDefault(NextId(), origin, parameter.Type.Identity, omitted));
				}

				arguments.Add(argument.Id);
			}

			member = new HirOptionalMethod(Signature(method));
		}
		else if (!option.IsNpoEligible && selected.MemberKind == OptionalChainMemberKind.DelegateInvoke && selected.HasExactMethodArguments
			&& selected.DelegateType is { IsNative: false } target && target.Identity.Equals(payload.Identity)
			&& syntax.Arguments is { } delegateArguments && target.Parameters.Count == delegateArguments.Count
			&& CaptureDelegate(target) && target.ReturnType.Equals(memberType))
		{
			var parameters = ImmutableArray.CreateBuilder<HirParameter>(delegateArguments.Count);
			var effective = ImmutableArray.CreateBuilder<HirCallArgument>(delegateArguments.Count);
			for (var index = 0; index < delegateArguments.Count; index++)
			{
				var parameter = target.Parameters[index];
				if (!CaptureDelegateValue(parameter.Type, native: false) || BindValue(delegateArguments[index]) is not { } argument
					|| !argument.Type.Equals(parameter.Type.Identity))
					return null;

				parameters.Add(new HirParameter(argument.Type, null));
				arguments.Add(argument.Id);
				effective.Add(new HirCallArgument(index, argument.Type, HirPassingMode.Value, argument.Origin, null,
					new HirArgumentConversion(CallArgumentConversionKind.Identity, argument.Type, argument.Type)));
			}

			var signature = new HirSignature(target.Identity, target.Name, target.ReturnType.Identity, parameters.MoveToImmutable());
			member = new HirOptionalDelegate(new HirCallSelection(signature, CallableKind.Free, 0, true, false, false,
				delegateArguments.Count, effective.MoveToImmutable())
			{
				QueryRevision = context.SnapshotRevision
			});
		}
		else
		{
			return null;
		}

		return Add(new HirOptionalChain(NextId(), Origin(syntax), result.Identity, receiver.Id, memberType.Identity, member, arguments.ToImmutable()));
	}

	/// <summary>
	/// Consumes the exact variant selected by union validation. No field
	/// lookup, contextual lifting or implicit payload conversion is repeated.
	/// </summary>
	private HirValue? BindRawUnionInitializer(ExpressionSyntax syntax, MemberInitializerSyntax initializer)
	{
		if (!context.Facts.RawUnionInitializers.TryGetValue(initializer, out var selected)
			|| !CaptureRawUnion(selected.Type) || _shapes[selected.Type.Identity] is not HirRawUnionShape shape
			|| selected.Ordinal < 0 || selected.Ordinal >= shape.Fields.Length)
			return null;

		var fieldType = shape.Fields[selected.Ordinal].Type;
		HirValue? value;
		if (initializer.Expression is NullLiteralExpressionSyntax literal
			&& _shapes.GetValueOrDefault(fieldType) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null })
		{
			value = Add(new HirRawNull(NextId(), Origin(literal), fieldType));
		}
		else
		{
			value = BindValue(initializer.Expression);
		}

		if (value is null || !fieldType.Equals(value.Type))
			return null;

		return Add(new HirRawUnionValue(NextId(), Origin(syntax), shape.Type, selected.Ordinal, value.Id));
	}

	/// <summary>
	/// Constructs the selected tagged variant from the checked binding fact.
	/// </summary>
	private HirValue? BindTaggedInitializer(ExpressionSyntax syntax, MemberInitializerSyntax initializer)
	{
		if (!context.Facts.TaggedInitializers.TryGetValue(initializer, out var selected))
			return null;

		if (CaptureResult(selected.Type) && _shapes[selected.Type.Identity] is HirResultShape result)
		{
			var variant = selected.Ordinal == result.Ok.Ordinal ? result.Ok : selected.Ordinal == result.Err.Ordinal ? result.Err : null;
			if (variant is null)
				return null;

			if (variant.Payload.Equals(TypeSymbol.Void.Identity) && initializer.Expression is VoidLiteralExpressionSyntax)
				return Add(new HirResultValue(NextId(), Origin(syntax), result.Type, selected.Ordinal, null));

			if (BindAggregateOperand(initializer.Expression, variant.Payload) is not { } resultPayload)
				return null;

			return Add(new HirResultValue(NextId(), Origin(syntax), result.Type, selected.Ordinal, resultPayload.Id));
		}

		if (CaptureTaggedUnion(selected.Type) && _shapes[selected.Type.Identity] is HirUnionShape union)
		{
			if (selected.Ordinal < 0 || selected.Ordinal >= union.Variants.Length)
				return null;

			var variant = union.Variants[selected.Ordinal];
			if (variant.Type.Equals(TypeSymbol.Void.Identity))
				return initializer.Expression is VoidLiteralExpressionSyntax
					? Add(new HirUnionValue(NextId(), Origin(syntax), union.Type, selected.Ordinal, null)) : null;

			if (BindAggregateOperand(initializer.Expression, variant.Type) is not { } unionPayload)
				return null;

			return Add(new HirUnionValue(NextId(), Origin(syntax), union.Type, selected.Ordinal, unionPayload.Id));
		}

		if (!CaptureOption(selected.Type) || _shapes[selected.Type.Identity] is not HirOptionShape shape)
			return null;

		if (selected.Ordinal == shape.NoneOrdinal && initializer.Expression is VoidLiteralExpressionSyntax)
			return Add(new HirOptionValue(NextId(), Origin(syntax), shape.Type, selected.Ordinal, null));

		if (selected.Ordinal != shape.SomeOrdinal)
			return null;

		var payload = shape.IsNpo && initializer.Expression is BorrowExpressionSyntax borrow
			? BindBorrow(borrow, shape.Payload) : BindAggregateOperand(initializer.Expression, shape.Payload);
		if (payload is null || !payload.Type.Equals(shape.Payload))
			return null;

		return Add(new HirOptionValue(NextId(), Origin(syntax), shape.Type, selected.Ordinal, payload.Id));
	}

	/// <summary>
	/// Consumes the existing checked catch plan, preserving the original
	/// invocation and its full Result type. Arrow handlers retain their
	/// selected Err binding and lexical region instead of becoming calls.
	/// </summary>
	private HirCatchValue? BindCatchValue(CatchExpressionSyntax syntax)
	{
		if (context.GetCatchExpressionPlan(syntax) is not { } plan
			|| BindValue(syntax.Operand) is not { } operand
			|| _shapes.GetValueOrDefault(operand.Type) is not HirResultShape shape || shape != plan.Shape
			|| (plan.Selection is not null && (operand is not HirCall call || !ReferenceEquals(call.Selection, plan.Selection))))
			return null;

		if (!plan.HasHandlerBinding)
		{
			if (syntax.Fallback is not { } fallbackSyntax || BindValue(fallbackSyntax) is not { } fallback
				|| !fallback.Type.Equals(shape.Ok.Payload))
				return null;

			return Add(new HirCatchValue(NextId(), Origin(syntax), shape.Ok.Payload, operand.Id, fallback.Id));
		}

		if (plan.Seam == HirCatchSeam.Discard || syntax.Lambda is not { } lambda
			|| lambda.Body.Statements.Count == 0
			|| lambda.Body.Statements[^1] is not ReturnStatementSyntax { Expression: { } tail })
			return null;

		PushScope();
		try
		{
			_nestedActionDepth++;
			try
			{
				if (!AddLocal(lambda.ErrorName, shape.Err.Payload, lambda, false, true, out var error)
					|| BindRegion(new BlockStatementSyntax(lambda.Body.Span, lambda.Body.Statements.Take(lambda.Body.Statements.Count - 1).ToArray()),
						NewRegion(), nested: false) is not { } region
					|| BindValue(tail) is not { } value || !value.Type.Equals(shape.Ok.Payload))
					return null;

				if (ContainsDeferSyntax(lambda.Body))
				{
					var origin = Origin(tail);
					var stagedName = $"__defer_ret_{_hiddenLocalCount++}";
					if (!AddLocal(stagedName, value.Type, tail, false, false, out var staged,
						isDeferInvocationSlot: true, origin: origin))
						return null;

					var declaration = Add(new HirDeclaration(NextId(), origin, staged.Id, value.Id));
					region = region with
					{
						Statements = region.Statements.Add(declaration.Id),
						OwnedCleanup = IsCleanupLocal(staged.Id) ? region.OwnedCleanup.Insert(0, staged.Id) : region.OwnedCleanup
					};
					value = IsOwnedStorage(staged.Type)
						? CreateOwnedLocalMove(staged, origin)
						: Add(new HirLocalReference(NextId(), origin, staged.Type, staged.Id));
				}

				if (IsCleanupLocal(error.Id))
					region = region with { OwnedCleanup = region.OwnedCleanup.Add(error.Id) };

				return Add(new HirCatchValue(NextId(), Origin(syntax), shape.Ok.Payload, operand.Id, value.Id)
				{
					Handler = region,
					ErrorBinding = error.Id
				});
			}
			finally
			{
				_nestedActionDepth--;
			}
		}
		finally
		{
			PopScope();
		}
	}

	/// <summary>
	/// Retains the selected side-effect-only handler and optional Err binding.
	/// The validated projection omits the arrow's terminal value expression
	/// when there is no destination. A literal fallback retains its effects.
	/// </summary>
	private HirOperationId? BindCatchDiscard(CatchExpressionSyntax syntax, HirCatchExpressionPlan plan)
	{
		if (BindValue(syntax.Operand) is not { } operand
			|| _shapes.GetValueOrDefault(operand.Type) is not HirResultShape shape || shape != plan.Shape
			|| (plan.Selection is not null && (operand is not HirCall call || !ReferenceEquals(call.Selection, plan.Selection))))
			return null;

		if (!plan.HasHandlerBinding)
		{
			if (syntax.Lambda is not null)
				return null;

			var regionId = NewRegion();
			HirOperationId? statement = null;
			if (syntax.Fallback is CallExpressionSyntax or OptionalChainExpressionSyntax)
			{
				statement = BindStatement(new ExpressionStatementSyntax(syntax.Fallback.Span, syntax.Fallback));
			}
			else if (syntax.Fallback is { } fallbackSyntax)
			{
				if (BindValue(fallbackSyntax) is not { } fallback || !IsDiscardableCallResult(fallback))
					return null;

				statement = Add(new HirDiscard(NextId(), Origin(fallbackSyntax), fallback.Id)).Id;
			}

			var emptyRegion = new HirRegion(regionId, Origin(syntax), statement is { } action ? [action] : []);
			return Add(new HirCatchDiscard(NextId(), Origin(syntax), operand.Id, emptyRegion, null)).Id;
		}

		if (syntax.Lambda is not { } lambda || lambda.Body.Statements.Count == 0
			|| lambda.Body.Statements[^1] is not ReturnStatementSyntax)
			return null;

		PushScope();
		try
		{
			_nestedActionDepth++;
			try
			{
				if (!AddLocal(lambda.ErrorName, shape.Err.Payload, lambda, false, true, out var error)
					|| BindRegion(new BlockStatementSyntax(lambda.Body.Span, lambda.Body.Statements.Take(lambda.Body.Statements.Count - 1).ToArray()),
						NewRegion(), nested: false) is not { } region)
					return null;

				if (IsCleanupLocal(error.Id))
					region = region with { OwnedCleanup = region.OwnedCleanup.Add(error.Id) };

				return Add(new HirCatchDiscard(NextId(), Origin(syntax), operand.Id, region, error.Id)).Id;
			}
			finally
			{
				_nestedActionDepth--;
			}
		}
		finally
		{
			PopScope();
		}
	}

	/// <summary>
	/// Copies the final contextual fallback selection without rebinding
	/// either operand or inferring the result from the surrounding syntax.
	/// </summary>
	private HirCoalesce? BindCoalesce(CoalesceExpressionSyntax syntax)
	{
		if (!context.Facts.CoalesceExpressions.TryGetValue(syntax, out var selected) || !selected.IsSuccess
			|| selected.OptionType is not { } option || !CaptureOption(option)
			|| selected.LeftType is not { } leftType || selected.RightType is not { } rightType
			|| selected.ResultType is not { } result
			|| selected.Mode is not { } mode || selected.RightConversion is not { } conversion
			|| !(IsReturnStorage(result) || option.IsNpoEligible && result.Identity.Equals(option.Identity)
				&& mode == CoalesceResultMode.PreserveOptionalOrFallback)
			|| BindValue(syntax.Left) is not { } left || !left.Type.Equals(leftType.Identity))
			return null;

		var right = option.IsNpoEligible && conversion == CoalesceRightConversion.Payload && syntax.Right is BorrowExpressionSyntax borrow
			? BindBorrow(borrow, rightType.Identity) : BindValue(syntax.Right);
		if (right is null || !right.Type.Equals(rightType.Identity))
			return null;

		return Add(new HirCoalesce(NextId(), Origin(syntax), result.Identity, left.Id, right.Id, mode, conversion));
	}

	/// <summary>
	/// Materializes a conversion already selected by binding. This adapter
	/// admits only identity and fixed signed integer width adjustments.
	/// </summary>
	/// <summary>
	/// Consumes the already selected numeric adjustment. Same-width signed
	/// and unsigned nominal conversions remain distinct semantic operations.
	/// </summary>
	private HirValue? ConvertValue(HirValue value, TypeIdentity source, TypeIdentity target, BinaryNumericConversionKind kind)
	{
		if (!value.Type.Equals(source))
			return null;

		if (kind == BinaryNumericConversionKind.None)
			return source.Equals(target) ? value : null;

		if (source.Equals(target))
			return null;

		return kind switch
		{
			BinaryNumericConversionKind.IntegerWidth when ScalarPrimitiveFacts.IsInteger(source) && ScalarPrimitiveFacts.IsInteger(target)
				=> Add(new HirIntegerConversion(NextId(), value.Origin, target, source, value.Id)),
			BinaryNumericConversionKind.IntegerToFloating when ScalarPrimitiveFacts.IsInteger(source) && ScalarPrimitiveFacts.IsFloating(target)
				=> Add(new HirFloatingConversion(NextId(), value.Origin, target, source, value.Id, kind)),
			BinaryNumericConversionKind.FloatToDouble when source.Equals(TypeSymbol.Float.Identity) && target.Equals(TypeSymbol.Double.Identity)
				=> Add(new HirFloatingConversion(NextId(), value.Origin, target, source, value.Id, kind)),
			_ => null
		};
	}

	/// <summary>
	/// Applies the conversion published at the checked destination.
	/// A selected scalar reference read precedes any numeric adjustment.
	/// The original expression retains its semantic type and origin;
	/// owning or reference-bearing payloads need separate transport.
	/// </summary>
	/// <summary>
	/// Lifts a plain payload value into the target Option's Some variant when
	/// validation admitted the implicit conversion.
	/// </summary>
	private HirValue? LiftOptionValue(SyntaxNode? source, HirValue value, TypeIdentity target)
	{
		if (value.Type.Equals(target) || _shapes.GetValueOrDefault(target) is not HirOptionShape option
			|| !value.Type.Equals(option.Payload))
		{
			return value;
		}

		return Add(new HirOptionValue(NextId(), Origin(source ?? throw new InvalidOperationException("Option lift requires source syntax.")),
			target, option.SomeOrdinal, value.Id));
	}

	private HirValue? ApplyBoundaryConversion(SyntaxNode boundary, HirValue value)
	{
		if (!context.Facts.ValueConversions.TryGetValue(boundary, out var selected))
			return value;

		if (!value.Type.Equals(selected.SourceType.Identity))
			return null;

		if (selected.Dereference)
		{
			if (!IsScalar(selected.ValueType) || Dereference(value) is not { } place
				|| !place.Type.Equals(selected.ValueType.Identity))
				return null;

			value = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
		}
		else if (!selected.SourceType.Equals(selected.ValueType))
		{
			return null;
		}

		return ConvertValue(value, selected.ValueType.Identity, selected.TargetType.Identity, selected.NumericKind);
	}

	private HirValue? ConvertCallValue(HirValue value, TypeIdentity source, TypeIdentity target, CallArgumentConversionKind kind)
	{
		return kind switch
		{
			CallArgumentConversionKind.Identity => ConvertValue(value, source, target, BinaryNumericConversionKind.None),
			CallArgumentConversionKind.IntegerWidth => ConvertValue(value, source, target, BinaryNumericConversionKind.IntegerWidth),
			CallArgumentConversionKind.IntegerToFloating => ConvertValue(value, source, target, BinaryNumericConversionKind.IntegerToFloating),
			CallArgumentConversionKind.FloatToDouble => ConvertValue(value, source, target, BinaryNumericConversionKind.FloatToDouble),
			_ => null
		};
	}

	private HirValue? BindBinaryOperand(ExpressionSyntax expression, BinaryOperandConversion conversion)
	{
		if (expression is NullLiteralExpressionSyntax literal && conversion.SourceType.Equals(TypeSymbol.Null)
			&& conversion.ValueType.Equals(TypeSymbol.Null) && !conversion.Dereference
			&& conversion.NumericKind == BinaryNumericConversionKind.None
			&& (CaptureRawPointer(conversion.TargetType) || _shapes.GetValueOrDefault(conversion.TargetType.Identity) is HirDelegateShape { NativeAbi: not null }))
			return Add(new HirRawNull(NextId(), Origin(literal), conversion.TargetType.Identity));

		if (BindValue(expression) is not { } value || !value.Type.Equals(conversion.SourceType.Identity))
			return null;

		if (conversion.Dereference)
		{
			if (Dereference(value) is not { } place || !place.Type.Equals(conversion.ValueType.Identity))
				return null;

			value = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
		}
		else if (!conversion.SourceType.Equals(conversion.ValueType))
		{
			return null;
		}

		return ConvertValue(value, conversion.ValueType.Identity, conversion.TargetType.Identity, conversion.NumericKind);
	}

	private HirValue? BindBinary(BinaryExpressionSyntax binary)
	{
		if (!context.Facts.BinaryExpressions.TryGetValue(binary, out var selected) || !selected.IsSuccess)
			return null;

		if (selected.IsUserDefined)
			return BindUserBinary(binary, selected);

		if (selected.BuiltinOperatorKind == BuiltinBinaryOperatorKind.ConstantStringConcatenation)
			return FoldString(binary) is { } folded ? Add(new HirString(NextId(), Origin(binary), TypeSymbol.String.Identity, folded)) : null;

		if (selected.BuiltinOperatorKind == BuiltinBinaryOperatorKind.StringConcatenation)
			return BindStringConcatenation(binary, selected);

		if (selected.BuiltinOperatorKind == BuiltinBinaryOperatorKind.StringComparison)
			return BindStringComparison(binary, selected);

		if (selected.BuiltinOperatorKind is BuiltinBinaryOperatorKind.RawPointerAdd or BuiltinBinaryOperatorKind.RawPointerAddReversed
			or BuiltinBinaryOperatorKind.RawPointerSubtract or BuiltinBinaryOperatorKind.RawPointerComparison)
			return BindRawBinary(binary, selected);

		if (selected.BuiltinOperatorKind == BuiltinBinaryOperatorKind.NativeDelegateEquality)
			return BindNativeDelegateEquality(binary, selected);

		if (selected.BuiltinOperatorKind is not (BuiltinBinaryOperatorKind.IntegerArithmetic or BuiltinBinaryOperatorKind.IntegerBitwise
				or BuiltinBinaryOperatorKind.IntegerComparison or BuiltinBinaryOperatorKind.FloatingArithmetic or BuiltinBinaryOperatorKind.FloatingComparison
				or BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical
				or BuiltinBinaryOperatorKind.BooleanComparison or BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr
				or BuiltinBinaryOperatorKind.EnumComparison or BuiltinBinaryOperatorKind.FlagsBitwise)
			|| selected.LeftConversion is not { } leftConversion || selected.RightConversion is not { } rightConversion
			|| selected.ResultType is not { } result || !(IsScalar(result) || CaptureEnum(result))
			|| selected.OperationType is not { } operation || !(IsScalar(operation) || CaptureEnum(operation))
			|| BindBinaryOperand(binary.Left, leftConversion) is not { } left
			|| BindBinaryOperand(binary.Right, rightConversion) is not { } right)
			return null;

		var checks = new HirIntegerEdgeChecks(selected.IntegerEdgeCheckDivisorNonZero, selected.IntegerEdgeCheckSignedMinMinusOne,
			selected.IntegerEdgeCheckShiftCountDomain, selected.GetIntegerEdgeValueBitWidth(context.Target));
		return Add(new HirBinary(NextId(), Origin(binary), result.Identity, operation.Identity,
			selected.Operator, selected.BuiltinOperatorKind, left.Id, right.Id, checks, selected.UseUnsignedIntegerSemantics));
	}

	/// <summary>
	/// Folds only concatenations that the binder classified as constant.
	/// No runtime operands are introduced for static string materialization.
	/// </summary>
	private string? FoldString(ExpressionSyntax expression)
	{
		if (expression is StringLiteralExpressionSyntax literal)
			return literal.Value;

		if (expression is not BinaryExpressionSyntax binary
			|| !context.Facts.BinaryExpressions.TryGetValue(binary, out var selected) || !selected.IsSuccess
			|| selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.ConstantStringConcatenation
			|| FoldString(binary.Left) is not { } left || FoldString(binary.Right) is not { } right)
			return null;

		return left + right;
	}

	/// <summary>
	/// Binds both operands of a dynamic string concatenation as borrowed
	/// strings; the owned result is materialized once by the runtime builder.
	/// </summary>
	private HirStringConcatenation? BindStringConcatenation(BinaryExpressionSyntax binary, ResolvedBinaryExpression selected)
	{
		if (selected.OperationType != TypeSymbol.String || selected.ResultType != TypeSymbol.String
			|| selected.LeftConversion is not { } leftConversion || selected.RightConversion is not { } rightConversion
			|| BindBinaryOperand(binary.Left, leftConversion) is not { } left || !left.Type.Equals(TypeSymbol.String.Identity)
			|| BindBinaryOperand(binary.Right, rightConversion) is not { } right || !right.Type.Equals(TypeSymbol.String.Identity))
			return null;

		return Add(new HirStringConcatenation(NextId(), Origin(binary), TypeSymbol.String.Identity, left.Id, right.Id));
	}

	private HirStringComparison? BindStringComparison(BinaryExpressionSyntax binary, ResolvedBinaryExpression selected)
	{
		if (selected.OperationType != TypeSymbol.String || selected.ResultType != TypeSymbol.Bool
			|| selected.LeftConversion is not { } leftConversion || selected.RightConversion is not { } rightConversion
			|| BindBinaryOperand(binary.Left, leftConversion) is not { } left || !left.Type.Equals(TypeSymbol.String.Identity)
			|| BindBinaryOperand(binary.Right, rightConversion) is not { } right || !right.Type.Equals(TypeSymbol.String.Identity))
			return null;

		return Add(new HirStringComparison(NextId(), Origin(binary), TypeSymbol.Bool.Identity, selected.Operator, left.Id, right.Id));
	}

	/// <summary>
	/// Copies the selected native delegate comparison over nullable
	/// function-pointer values without admitting general delegate arithmetic.
	/// </summary>
	private HirRawBinary? BindNativeDelegateEquality(BinaryExpressionSyntax binary, ResolvedBinaryExpression selected)
	{
		if (selected.ResultType is not { } result || !result.Equals(TypeSymbol.Bool)
			|| selected.OperationType is not { } operation
			|| operation is not DelegateTypeSymbol { IsNative: true } delegateType
			|| !CaptureDelegate(delegateType)
			|| _shapes.GetValueOrDefault(operation.Identity) is not HirDelegateShape { NativeAbi: not null }
			|| binary.Operator is not ("==" or "!=")
			|| selected.LeftConversion is not { } leftConversion || selected.RightConversion is not { } rightConversion
			|| BindBinaryOperand(binary.Left, leftConversion) is not { } left
			|| BindBinaryOperand(binary.Right, rightConversion) is not { } right
			|| !left.Type.Equals(operation.Identity) || !right.Type.Equals(operation.Identity)
			|| left is HirRawNull && right is HirRawNull)
			return null;

		return Add(new HirRawBinary(NextId(), Origin(binary), result.Identity, operation.Identity, binary.Operator,
			selected.BuiltinOperatorKind, left.Id, right.Id));
	}

	/// <summary>
	/// Copies pointer stepping and comparison from the final binary binding.
	/// A void pointer can be compared, but cannot supply an element stride.
	/// </summary>
	private HirRawBinary? BindRawBinary(BinaryExpressionSyntax binary, ResolvedBinaryExpression selected)
	{
		if (selected.OperationType is not RawPointerTypeSymbol pointer || !CaptureRawPointer(pointer)
			|| selected.ResultType is not { } result || !(IsScalar(result) || CaptureRawPointer(result))
			|| selected.BuiltinOperatorKind != BuiltinBinaryOperatorKind.RawPointerComparison && pointer.ElementType.Equals(TypeSymbol.Void)
			|| selected.LeftConversion is not { } leftConversion || selected.RightConversion is not { } rightConversion
			|| !(IsScalar(leftConversion.TargetType) || CaptureRawPointer(leftConversion.TargetType))
			|| !(IsScalar(rightConversion.TargetType) || CaptureRawPointer(rightConversion.TargetType))
			|| BindBinaryOperand(binary.Left, leftConversion) is not { } left
			|| BindBinaryOperand(binary.Right, rightConversion) is not { } right)
			return null;

		return Add(new HirRawBinary(NextId(), Origin(binary), result.Identity, pointer.Identity,
			selected.Operator, selected.BuiltinOperatorKind, left.Id, right.Id));
	}

	/// <summary>
	/// Consumes the binder-selected associated operator without performing
	/// another overload lookup. Only finite by-value arguments and results
	/// are admitted until resource and unsafe effects have their own plans.
	/// </summary>
	private HirUserBinary? BindUserBinary(BinaryExpressionSyntax binary, ResolvedBinaryExpression selected)
	{
		if (selected.OperatorOverload is not { CallableKind: CallableKind.Associated } target
			|| target.DeclaredParameterStart != 0 || target.Parameters.Count != 2 || target.IsVariadic
			|| target.IsExtern || target.IsNativeAbi || target.IsExported || target.IsUnsafeBody
			|| target.SafetyTier != SafetyTier.Safe || target.RequiresNoAliasPrecondition || target.IntrinsicName is not null
			|| target.Parameters.Any(parameter => parameter.HasDefault || BindingContext.PassingMode(parameter.Type) != HirPassingMode.Value
				|| !IsParameterStorage(parameter.Type))
			|| selected.ResultType is not { } result || !result.Equals(target.ReturnType) || !IsReturnStorage(result)
			|| result.Equals(TypeSymbol.Void)
			|| selected.LeftConversion is not { } leftConversion || selected.RightConversion is not { } rightConversion
			|| BindBinaryOperand(binary.Left, leftConversion) is not { } left || !left.Type.Equals(target.Parameters[0].Type.Identity)
			|| BindBinaryOperand(binary.Right, rightConversion) is not { } right || !right.Type.Equals(target.Parameters[1].Type.Identity))
			return null;

		return Add(new HirUserBinary(NextId(), Origin(binary), result.Identity, selected.Operator, Signature(target), left.Id, right.Id));
	}

	/// <summary>
	/// Ordinary binding already checked the discarded result. A direct owning
	/// callable result has a temporary destruction obligation.
	/// </summary>
	private bool IsDiscardableCallResult(HirValue value)
	{
		if (value is HirOptionalChain)
			return true;

		var type = value.Type;
		if (IsOwnedStorage(type))
			return value is HirCall { Selection: { IsNative: false, IsDelegate: false } };

		return type.Equals(TypeSymbol.Void.Identity) || type.Equals(TypeSymbol.String.Identity)
			|| HirCopyableCallValue.SupportsOrdinaryStorage(type, _shapes)
			|| _shapes.GetValueOrDefault(type) is HirReferenceShape reference
				&& IsReferenceResultReferent(reference.Referent);
	}

	/// <summary>
	/// Captures a lexical receiver, including the enclosing instance. An existing
	/// reference is loaded and dereferenced once, without copying its referent.
	/// Lifted fields retain their selected slot; arbitrary dotted and temporary
	/// receivers remain unsupported.
	/// </summary>
	private HirPlace? BindCallReceiver(CallExpressionSyntax call, FunctionSymbol target, HirCallSelection selection)
	{
		if (selection.Receiver is not { Source: { StoragePath: { } path } } receiver
			|| receiver.Source.Kind is not (HirReceiverKind.ExplicitValue or HirReceiverKind.ImplicitThis)
			|| target.Parameters[0].Type is not PointerTypeSymbol parameter
			|| !parameter.Identity.Equals(receiver.ParameterType) || receiver.PassingMode != BindingContext.PassingMode(parameter))
			return null;

		if (receiver.Source.ReceiverField is { } field)
		{
			if (BindEnclosingField(Origin(call), field) is not { } projected
				|| !projected.Type.Equals(parameter.ReferencedType.Identity) || parameter.IsMutable && !projected.IsWritable)
				return null;

			return projected;
		}

		if (FindLocal(path) is not { } local)
		{
			return BindGlobalReceiver(call, parameter, receiver);
		}

		if (receiver.Source.Kind == HirReceiverKind.ImplicitThis)
		{
			if (path != "this" || !local.IsParameter || local.Id.Ordinal != 0
				|| _shapes.GetValueOrDefault(local.Type) is not HirReferenceShape referenceShape
				|| receiver.Source.IsMutable != referenceShape.IsMutable)
				return null;
		}
		else
		{
			var projectionWritable = _locals[local.Id.Ordinal].AllowsProjectionWrite;
			var localMutable = _shapes.GetValueOrDefault(local.Type) is HirReferenceShape localReference
				? localReference.IsMutable
				: local.IsMutable || receiver.Source.IsMutable == true && projectionWritable;
			if (receiver.Source.IsMutable != localMutable)
				return null;
		}

		var origin = Origin(call);
		var writablePlace = local.IsMutable || receiver.Source.IsMutable == true && _locals[local.Id.Ordinal].AllowsProjectionWrite
			&& _shapes.GetValueOrDefault(local.Type) is not HirReferenceShape;
		HirPlace place = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
		if (_shapes.GetValueOrDefault(local.Type) is HirReferenceShape)
		{
			var reference = Add(new HirLoad(NextId(), origin, place.Type, place.Id));
			if (Dereference(reference) is not { } referent)
				return null;

			place = referent;
		}

		if (!place.Type.Equals(parameter.ReferencedType.Identity) || parameter.IsMutable && !place.IsWritable && !writablePlace)
			return null;

		return place;
	}

	/// <summary>
	/// Resolves an extension value receiver named by a global storage path.
	/// The selected declaration supplies the exact global identity and
	/// mutability rather than a local slot or synthesized placeholder.
	/// </summary>
	private HirGlobalPlace? BindGlobalReceiver(CallExpressionSyntax call, PointerTypeSymbol parameter, HirReceiver receiver)
	{
		if (receiver.Source.Kind != HirReceiverKind.ExplicitValue
			|| receiver.Source.StoragePath is not { } path || receiver.Source.IsMutable is not { } mutable)
			return null;

		var symbol = context.Globals.Lookup(path) as VariableSymbol
			?? context.GlobalVariables.FirstOrDefault(entry =>
				string.Equals(entry.Symbol.QualifiedGlobalName, path, StringComparison.Ordinal))
				.Symbol;
		if (symbol is null
			|| !symbol.Type.Identity.Equals(receiver.Source.Type)
			|| symbol.IsMutable != mutable
			|| BindGlobalPlace(call, symbol) is not { } global
			|| !global.Type.Equals(parameter.ReferencedType.Identity)
			|| parameter.IsMutable && !global.IsWritable)
			return null;

		return global;
	}

	/// <summary>
	/// The constructor initializes fresh logical storage, not an existing
	/// receiver value. Only finite non-owning objects are admitted here.
	/// </summary>
	private HirConstructionPlace? BindConstructionDestination(CallExpressionSyntax call, FunctionSymbol target, HirCallSelection selection)
	{
		if (selection.Receiver is not { Source: { Kind: HirReceiverKind.ConstructorDestination, IsMutable: true }, PassingMode: HirPassingMode.MutableReference } receiver
			|| target.Parameters[0].Type is not PointerTypeSymbol { IsMutable: true } parameter
			|| !parameter.Identity.Equals(receiver.ParameterType) || !parameter.ReferencedType.Equals(target.ReturnType)
			|| !target.ReturnType.Identity.Equals(receiver.Source.Type) || !CaptureConstructionStorage(target.ReturnType))
			return null;

		return Add(new HirConstructionPlace(NextId(), Origin(call), target.ReturnType.Identity));
	}

	private bool CaptureConstructionStorage(TypeSymbol type)
	{
		return type is StructTypeSymbol && (CaptureOptionPayload(type) || CaptureOwnedLocal(type))
			|| CaptureOption(type) || CaptureResult(type);
	}

	/// <summary>
	/// Delegation initializes the enclosing constructor's destination,
	/// without allocating fresh storage or loading the uninitialized owner.
	/// </summary>
	private HirDereferencePlace? BindDelegationDestination(CallExpressionSyntax call, FunctionSymbol target, HirCallSelection selection)
	{
		if (selection.Receiver is not { Source: { Kind: HirReceiverKind.DelegatingDestination, IsMutable: true }, PassingMode: HirPassingMode.MutableReference } receiver
			|| FindLocal("this") is not { IsParameter: true } local || local.Id.Ordinal != 0
			|| target.Parameters[0].Type is not PointerTypeSymbol { IsMutable: true } parameter
			|| !parameter.Identity.Equals(local.Type) || !parameter.Identity.Equals(receiver.ParameterType)
			|| !parameter.ReferencedType.Equals(target.ReturnType) || !target.ReturnType.Identity.Equals(receiver.Source.Type))
			return null;

		var origin = Origin(call);
		var slot = Add(new HirLocalPlace(NextId(), origin, local.Type, local.Id, local.IsMutable));
		var reference = Add(new HirLoad(NextId(), origin, slot.Type, slot.Id));
		return Dereference(reference);
	}

	private HirCall? BindCall(CallExpressionSyntax call, bool isDelegation = false)
	{
		var selection = context.GetCallSelection(call);
		if (!isDelegation && selection is { IsDelegate: true })
			return BindDelegateCall(call, selection);

		var constructs = selection?.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination;
		var delegates = selection?.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination;
		if (delegates != isDelegation)
			return null;
		if (!context.Facts.Calls.TryGetValue(call, out var selected)
			|| selected.CallableKind is not (CallableKind.Free or CallableKind.Associated or CallableKind.InstanceExtension)
			|| selected.DeclaredParameterStart != (selected.IsInstanceExtension || constructs || delegates ? 1 : 0) || selected.IsVariadic && selection is not { IsNative: true }
			|| (constructs || delegates) && selected.CallableKind != CallableKind.Free
			|| selected.RequiresNoAliasPrecondition && !_allowsUnsafe && _unsafeDepth == 0
			|| selected.DeclaredParameters.Any(parameter => !IsParameterStorage(parameter.Type))
			|| !(constructs || delegates ? CaptureConstructionStorage(selected.ReturnType)
				: IsCallReturnStorage(selected.ReturnType, selection is { IsNative: true })
					|| _destructorOwner is { } owner && !owner.Equals(selected.ReturnType.Identity)
						&& selection is { IsNative: false, IsDelegate: false, Receiver: null }
						&& CaptureScalarResource(selected.ReturnType)
					|| _earlyFreshReturn is { } freshReturn && freshReturn.Equals(selected.ReturnType.Identity)
						&& selection is { Kind: CallableKind.Free, IsNative: false, IsDelegate: false, IsVariadic: false, Intrinsic: null, Receiver: null }
						&& CaptureScalarResource(selected.ReturnType))
			|| context.GetEffectiveCallArguments(call).Count != selection?.Arguments.Length)
			return null;

		if (selection is null || selection.Kind != selected.CallableKind
			|| selected.IntrinsicName != selection.Intrinsic?.Operation
			|| selection.Intrinsic is { } intrinsic && !intrinsic.Matches(selection)
			|| selection.IsVariadic != selected.IsVariadic || selection.Arguments.Length < selected.TotalDeclaredParameterCount
			|| !selection.IsVariadic && selection.Arguments.Length != selected.TotalDeclaredParameterCount
			|| selection.ReceiverParameterCount != selected.DeclaredParameterStart)
			return null;

		AbiSignatureIdentity? nativeAbi = null;
		if (selection.IsNative)
		{
			if (!(selected.IsExtern || selected.IsNativeAbi || selected.IsExported) || constructs || delegates || selected.DeclaredParameterStart != 0
				|| selected.IntrinsicName is not null || (selected.CallingConvention ?? "C") != "C"
				|| !context.AbiPlans.TryGetSignature(selected.ReturnType, selected.Parameters.Select(parameter => parameter.Type).ToArray(),
					AbiSignatureKind.Native, selected.CallingConvention, selected.IsVariadic, out var nativePlan))
				return null;

			nativeAbi = nativePlan.Identity;
		}

		var defaults = context.GetSelectedCallDefaults(call);
		if (selection.IsVariadic ? defaults.Count != 0 || call.WrittenArgumentCount < selected.TotalDeclaredParameterCount
			: call.WrittenArgumentCount + defaults.Count != selected.TotalDeclaredParameterCount)
			return null;

		HirOperationId? receiverPlace = null;
		if (constructs)
		{
			if (BindConstructionDestination(call, selected, selection) is not { } destination)
				return null;

			receiverPlace = destination.Id;
		}
		else if (delegates)
		{
			if (BindDelegationDestination(call, selected, selection) is not { } destination)
				return null;

			receiverPlace = destination.Id;
		}
		else if (selected.IsInstanceExtension)
		{
			if (BindCallReceiver(call, selected, selection) is not { } receiver)
			{
				CaptureFailure ??= $"Cannot capture selected receiver of '{call.FunctionName}' at source offset {call.Span.Start}.";
				return null;
			}

			receiverPlace = receiver.Id;
		}

		var arguments = ImmutableArray.CreateBuilder<HirOperationId>();
		for (var index = 0; index < selected.TotalDeclaredParameterCount; index++)
		{
			var parameter = selected.Parameters[index + selected.DeclaredParameterStart];
			HirValue? argument;
			if (index < call.WrittenArgumentCount)
			{
				var conversion = selection.Arguments[index].Conversion;
				if (conversion is not { Target: { } target })
					return null;

				var expression = call.Arguments[index];
				if (conversion.Kind == CallArgumentConversionKind.TargetTypedCallable)
				{
					argument = BindTargetTypedCallable(expression, target);
				}
				else
				{
					if (conversion.Source is not { } source)
						return null;

					argument = BindSelectedCallOperand(expression, source, target, conversion.Kind, parameter.Type);
				}
			}
			else
			{
				var omitted = defaults[index - call.WrittenArgumentCount];
				if (omitted != parameter.DefaultArgument)
					return null;

				var origin = selection.Arguments[index].Origin;
				argument = Add(new HirDefault(NextId(), origin, parameter.Type.Identity, omitted));
			}

			if (argument is null || !argument.Type.Equals(parameter.Type.Identity)
				|| selection.Arguments[index].Conversion is null)
			{
				CaptureFailure ??= $"Cannot capture argument {index} of '{call.FunctionName}' with conversion {selection.Arguments[index].Conversion?.Kind} at source offset {call.Span.Start}.";
				return null;
			}

			arguments.Add(argument.Id);
		}

		var variadicConversions = ImmutableArray.CreateBuilder<AbiScalarConversion>();
		for (var index = selected.TotalDeclaredParameterCount; index < selection.Arguments.Length; index++)
		{
			if (selection.Arguments[index].Conversion is not { Kind: CallArgumentConversionKind.Variadic, Source: { } source, Target: null }
				|| !ScalarPrimitiveFacts.IsScalar(source) && !source.Equals(TypeSymbol.String.Identity)
				|| BindValue(call.Arguments[index]) is not { } argument || !argument.Type.Equals(source))
				return null;

			arguments.Add(argument.Id);
			variadicConversions.Add(AbiPlanService.GetVariadicScalarConversion(source));
		}

		var result = delegates ? TypeSymbol.Void.Identity : selected.ReturnType.Identity;
		var operation = Add(new HirCall(NextId(), Origin(call), result, selection, arguments.ToImmutable(), receiverPlace)
		{
			NativeAbi = nativeAbi,
			VariadicConversions = variadicConversions.ToImmutable()
		});
		if (!_calls.TryAdd(call, operation.Id))
			return null;

		return operation;
	}

	/// <summary>
	/// Consumes reference conversions selected by call binding. A borrow
	/// starts from a place, while a dereference consumes a reference value.
	/// Neither operation re-runs applicability or overload resolution.
	/// </summary>
	private HirValue? BindSelectedCallOperand(ExpressionSyntax expression, TypeIdentity source, TypeIdentity target,
		CallArgumentConversionKind kind, TypeSymbol parameter)
	{
		if (parameter.Identity.Equals(TypeSymbol.String.Identity)
			&& kind is not (CallArgumentConversionKind.ArrayToString or CallArgumentConversionKind.SliceToString))
			return kind == CallArgumentConversionKind.Identity && source.Equals(target) && target.Equals(parameter.Identity)
				? BindValue(expression) is { } borrowed && borrowed.Type.Equals(target) ? borrowed : null : null;

		if (IsOwnedStorage(parameter.Identity) && !parameter.Identity.Equals(TypeSymbol.String.Identity))
			return kind == CallArgumentConversionKind.Identity && source.Equals(target) && target.Equals(parameter.Identity)
				? BindOwnedValue(expression, target) : null;

		if (kind == CallArgumentConversionKind.ContextualNull && expression is NullLiteralExpressionSyntax literal
			&& source.Equals(TypeSymbol.Null.Identity) && parameter.Identity.Equals(target)
			&& (CaptureRawPointer(parameter)
				|| parameter is DelegateTypeSymbol { IsNative: true } && CaptureDelegate(parameter)))
			return Add(new HirRawNull(NextId(), Origin(literal), target));

		if (kind is CallArgumentConversionKind.ArrayToString or CallArgumentConversionKind.SliceToString)
		{
			if (!parameter.Equals(TypeSymbol.String) || !target.Equals(TypeSymbol.String.Identity)
				|| BindPlace(expression) is not { } backing || !backing.Type.Equals(source))
				return null;

			var matches = _shapes.GetValueOrDefault(source) switch
			{
				HirArrayShape array => kind == CallArgumentConversionKind.ArrayToString && array.Element.Equals(TypeSymbol.Char.Identity),
				HirSliceShape slice => kind == CallArgumentConversionKind.SliceToString && slice.Element.Equals(TypeSymbol.Char.Identity),
				_ => false
			};
			if (!matches)
				return null;

			return Add(new HirStringView(NextId(), Origin(expression), target, backing.Id, kind));
		}

		if (kind == CallArgumentConversionKind.ArrayToSlice)
		{
			if (parameter is not SliceTypeSymbol || !CaptureSlice(parameter) || !parameter.Identity.Equals(target)
				|| BindPlace(expression) is not { } array || !array.Type.Equals(source)
				|| _shapes.GetValueOrDefault(array.Type) is not HirArrayShape arrayShape
				|| _shapes.GetValueOrDefault(target) is not HirSliceShape sliceShape || !arrayShape.Element.Equals(sliceShape.Element))
				return null;

			return Add(new HirSliceFromArray(NextId(), Origin(expression), target, array.Id, arrayShape.Extent));
		}

		if (kind == CallArgumentConversionKind.Borrow)
		{
			var borrowedExpression = expression is BorrowExpressionSyntax borrowed ? borrowed.Expression : expression;
			if (parameter is not PointerTypeSymbol reference || !CaptureReference(reference)
				|| BindPlace(borrowedExpression) is not { } place || !place.Type.Equals(source)
				|| !reference.ReferencedType.Identity.Equals(place.Type) || reference.IsMutable && !place.IsWritable)
				return null;

			return Add(new HirBorrow(NextId(), Origin(expression), target, place.Id, reference.IsMutable));
		}

		// A selected dereference of an explicit borrow of a reference slot
		// forwards the existing referent capability. Do not materialize a
		// nested reference descriptor in the finite HIR storage domain.
		if (kind == CallArgumentConversionKind.Dereference && expression is BorrowExpressionSyntax reborrow
			&& parameter is PointerTypeSymbol referenceParameter && referenceParameter.Identity.Equals(target)
			&& source.MatchesReference(target, reborrow.IsMutable) && CaptureReference(referenceParameter))
			return BindBorrow(reborrow, target);

		var written = expression is BorrowExpressionSyntax borrow ? BindBorrow(borrow, source) : BindValue(expression);
		if (written is null || !written.Type.Equals(source))
			return null;

		if (kind == CallArgumentConversionKind.ReferenceQualification)
		{
			if (_shapes.GetValueOrDefault(source) is not HirReferenceShape { IsMutable: true } from
				|| _shapes.GetValueOrDefault(target) is not HirReferenceShape { IsMutable: false } to
				|| !from.Referent.Equals(to.Referent))
				return null;

			return Add(new HirReferenceQualification(NextId(), written.Origin, target, source, written.Id));
		}

		if (kind == CallArgumentConversionKind.Dereference)
		{
			if (Dereference(written) is not { } referent || !referent.Type.Equals(target))
				return null;

			return Add(new HirLoad(NextId(), written.Origin, target, referent.Id));
		}

		return ConvertCallValue(written, source, target, kind);
	}

	/// <summary>
	/// Evaluates the selected local or global delegate before its arguments.
	/// Its nominal signature is distinct from the concrete function identity.
	/// </summary>
	private HirCall? BindDelegateCall(CallExpressionSyntax call, HirCallSelection selection)
	{
		if (selection.IsVariadic || selection.Receiver is not null
			|| !context.Facts.DelegateCalls.TryGetValue(call, out var target) || !CaptureDelegate(target)
			|| selection.IsNative != target.IsNative
			|| !context.Facts.DelegateTargets.TryGetValue(call, out var path)
			|| !selection.Signature.Callable.Equals(target.Identity)
			|| call.WrittenArgumentCount != target.Parameters.Count || selection.Arguments.Length != target.Parameters.Count)
			return null;

		HirValue callable;
		if (selection.DelegateGlobal is { } global)
		{
			if (global.IsForeign && !target.IsNative || !global.Type.Equals(target.Identity))
				return null;

			_globals[global.Identity] = global;
			var place = Add(new HirGlobalPlace(NextId(), Origin(call), global.Type, global.IsMutable, global.Identity));
			callable = Add(new HirLoad(NextId(), Origin(call), global.Type, place.Id));
		}
		else
		{
			if (FindLocal(path) is { } local && local.Type.Equals(target.Identity))
			{
				callable = Add(new HirLocalReference(NextId(), Origin(call), local.Type, local.Id));
			}
			else if (BindDelegateFieldCallable(call, path, target) is { } loaded)
			{
				callable = loaded;
			}
			else
			{
				return null;
			}
		}

		var arguments = ImmutableArray.CreateBuilder<HirOperationId>();
		for (var index = 0; index < call.WrittenArgumentCount; index++)
		{
			if (selection.Arguments[index].Conversion is not { Source: { } source, Target: { } destination } conversion
				|| conversion.Kind is not (CallArgumentConversionKind.Identity or CallArgumentConversionKind.IntegerWidth
							or CallArgumentConversionKind.IntegerToFloating or CallArgumentConversionKind.FloatToDouble)
				|| BindValue(call.Arguments[index]) is not { } written
				|| ConvertCallValue(written, source, destination, conversion.Kind) is not { } argument
				|| !argument.Type.Equals(target.Parameters[index].Type.Identity))
				return null;

			arguments.Add(argument.Id);
		}

		var operation = Add(new HirCall(NextId(), Origin(call), target.ReturnType.Identity, selection, arguments.ToImmutable(),
			DelegateValue: callable.Id)
		{ NativeAbi = ((HirDelegateShape)_shapes[target.Identity]).NativeAbi });
		return _calls.TryAdd(call, operation.Id) ? operation : null;
	}

	/// <summary>
	/// Loads a delegate stored in an aggregate field path selected by binding.
	/// The path is walked through the captured logical struct shapes rather than
	/// repeating member lookup; the returned value feeds the indirect call.
	/// </summary>
	private HirValue? BindDelegateFieldCallable(CallExpressionSyntax call, string path, DelegateTypeSymbol target)
	{
		var segments = path.Split('.');
		if (segments.Length == 1)
		{
			if (FindLocal("this") is not { IsParameter: true } receiver || !CaptureDelegate(target))
				return null;

			var origin = Origin(call);
			var receiverSlot = Add(new HirLocalPlace(NextId(), origin, receiver.Type, receiver.Id, receiver.IsMutable));
			var receiverReference = Add(new HirLoad(NextId(), origin, receiverSlot.Type, receiverSlot.Id));
			if (Dereference(receiverReference) is not { } enclosing
				|| _shapes.GetValueOrDefault(enclosing.Type) is not HirStructShape enclosingShape)
				return null;

			var fieldOrdinal = Array.FindIndex(enclosingShape.Fields.ToArray(), field => field.Name.Equals(segments[0], StringComparison.Ordinal));
			if (fieldOrdinal < 0 || !enclosingShape.Fields[fieldOrdinal].Type.Equals(target.Identity))
				return null;

			var fieldPlace = ProjectReceiverField(origin, enclosing,
				(enclosing.Type, enclosingShape.Fields[fieldOrdinal].Type, fieldOrdinal));
			return fieldPlace is null ? null : Add(new HirLoad(NextId(), origin, target.Identity, fieldPlace.Id));
		}

		if (segments.Length < 2 || FindLocal(segments[0]) is not { } root)
			return null;

		HirPlace place = Add(new HirLocalPlace(NextId(), Origin(call), root.Type, root.Id, root.IsMutable));
		for (var index = 1; index < segments.Length; index++)
		{
			if (_shapes.GetValueOrDefault(place.Type) is HirReferenceShape)
			{
				var reference = Add(new HirLoad(NextId(), place.Origin, place.Type, place.Id));
				if (Dereference(reference) is not { } referent)
					return null;

				place = referent;
			}

			if (_shapes.GetValueOrDefault(place.Type) is not HirStructShape shape)
				return null;

			var ordinal = Array.FindIndex(shape.Fields.ToArray(), field => field.Name.Equals(segments[index], StringComparison.Ordinal));
			if (ordinal < 0)
				return null;

			var selected = shape.Fields[ordinal];
			place = Add(new HirFieldPlace(NextId(), Origin(call), selected.Type, IsProjectionWritable(place), place.Id, place.Type, ordinal));
		}

		if (!place.Type.Equals(target.Identity) || !CaptureDelegate(target))
			return null;

		return Add(new HirLoad(NextId(), Origin(call), place.Type, place.Id));
	}
}
