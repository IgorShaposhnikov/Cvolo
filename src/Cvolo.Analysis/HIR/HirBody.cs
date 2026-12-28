using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// A body-local revision token. Rebuilding the same callable creates a distinct
/// token even within the same binding universe.
/// </summary>
internal sealed class HirBodyRevision
{
}

/// <summary>
/// Identity of one operation ordinal within a body revision.
/// </summary>
internal readonly record struct HirOperationId(HirBodyRevision Revision, int Ordinal);

/// <summary>
/// Identity of one local slot ordinal within a body revision.
/// </summary>
internal readonly record struct HirLocalId(HirBodyRevision Revision, int Ordinal);

/// <summary>
/// Identity of one lexical region ordinal within a body revision.
/// </summary>
internal readonly record struct HirRegionId(HirBodyRevision Revision, int Ordinal);

/// <summary>
/// Identity of one source origin entry within a body revision.
/// </summary>
internal readonly record struct HirSourceOriginId(HirBodyRevision Revision, int Ordinal);

/// <summary>
/// Identity of one lexical scope ordinal within a body revision.
/// </summary>
internal readonly record struct HirScopeId(HirBodyRevision Revision, int Ordinal);

/// <summary>
/// Identity of one published body product inside its binding snapshot. A
/// rebuilt or transformed body allocates a new ordinal even when its callable
/// signature is unchanged.
/// </summary>
internal sealed record HirBodyInstanceId(HirSnapshotRevision Snapshot, long Ordinal);

/// <summary>
/// Exact declaration environment identity used to publish a body product.
/// The key includes both the immutable resolution environment and the active
/// structured substitution so bodies from different specializations cannot
/// alias by callable spelling.
/// </summary>
internal sealed record HirEnvironmentId(HirSnapshotRevision Snapshot, string ResolutionKey, string SubstitutionKey)
{
	/// <summary>
	/// Captures the current resolution and substitution environment keys for
	/// the supplied snapshot revision.
	/// </summary>
	internal static HirEnvironmentId Capture(HirSnapshotRevision snapshot, ResolutionEnvironment resolution, GenericSubstitutionIdentity substitution)
	{
		return new HirEnvironmentId(snapshot, resolution.Key, substitution.Key);
	}
}

/// <summary>
/// Frozen environment description retained by a body after publication.
/// Mutable syntax owners and ambient binder state are never retained here.
/// </summary>
internal sealed record HirDeclarationEnvironment(string FilePath, string? Namespace,
	GenericSubstitutionIdentity Substitution);

/// <summary>
/// Publication state of a body product. Only valid concrete bodies may expose
/// executable operations; recovery and dependent bodies remain non-executable.
/// </summary>
internal enum HirBodyStatus
{
	/// <summary>
	/// The body is concretely represented, verified, and executable.
	/// </summary>
	ValidConcrete,

	/// <summary>
	/// The body awaits generic substitution before it can become executable.
	/// </summary>
	Dependent,

	/// <summary>
	/// The body is non-executable because source errors require recovery diagnostics.
	/// </summary>
	Recovery,

	/// <summary>
	/// The body is non-executable because its syntax has no represented HIR form.
	/// </summary>
	Unrepresented,

	/// <summary>
	/// The body is non-executable because the requested specialization was rejected.
	/// </summary>
	RejectedSpecialization
}

/// <summary>
/// Lexical scope category recorded in the immutable body scope tree.
/// </summary>
internal enum HirScopeKind
{
	/// <summary>
	/// The root scope containing the body signature parameters.
	/// </summary>
	Body,

	/// <summary>
	/// An ordinary lexical block scope.
	/// </summary>
	Block,

	/// <summary>
	/// A loop scope that owns its loop-local bindings.
	/// </summary>
	Loop,

	/// <summary>
	/// A catch handler binding scope.
	/// </summary>
	Catch,

	/// <summary>
	/// A closure or lambda body scope.
	/// </summary>
	Lambda,

	/// <summary>
	/// A generated forwarding thunk scope.
	/// </summary>
	Forwarding,

	/// <summary>
	/// A switch dispatch arm scope.
	/// </summary>
	Switch
}

/// <summary>
/// One lexical scope in the frozen body scope tree. Locals belong to exactly
/// one scope; parameters are ordered signature slots at the body root.
/// </summary>
internal sealed record HirScope(HirScopeId Id, HirScopeId? Parent, HirScopeKind Kind, HirRegionId? Region,
	ImmutableArray<HirLocalId> Locals, ImmutableArray<HirLocalId> Parameters);

/// <summary>
/// Canonical source-to-operation entry. The source origin id is local to the
/// body revision and addresses one verified operation ordinal.
/// </summary>
internal sealed record HirSourceMapEntry(HirSourceOriginId Id, HirOrigin Origin, HirOperationId Operation);

/// <summary>
/// Request for one compiler-generated nested body retained by a parent body.
/// The request records the exact generated instance instead of a syntax key
/// that could be confused with identity.
/// </summary>
internal sealed record HirGeneratedBodyRequest(HirBodyInstanceId InstanceId, TypeIdentity Callable,
	HirGeneratedPurpose Purpose, HirGeneratedRole Role, HirOrigin Origin);

/// <summary>
/// Result category of a catalog operation. Every concrete operation carries
/// exactly one category; unset is rejected by structural verification.
/// </summary>
internal enum HirValueCategory
{
	/// <summary>
	/// The operation category has not been selected and is rejected by verification.
	/// </summary>
	Unset,

	/// <summary>
	/// The operation produces a value.
	/// </summary>
	Value,

	/// <summary>
	/// The operation addresses writable or readable storage.
	/// </summary>
	Place,

	/// <summary>
	/// The operation updates existing storage.
	/// </summary>
	Update,

	/// <summary>
	/// The operation performs structured control or dispatch.
	/// </summary>
	Control,

	/// <summary>
	/// The operation declares or describes storage.
	/// </summary>
	Storage,

	/// <summary>
	/// The operation performs or schedules cleanup.
	/// </summary>
	Cleanup
}

/// <summary>
/// Safety context under which an operation was bound. The verifier rejects
/// unset or body-inconsistent contexts.
/// </summary>
internal enum HirSafetyContext
{
	/// <summary>
	/// The safety context has not been selected and is rejected by verification.
	/// </summary>
	Unset,

	/// <summary>
	/// The operation was bound under checked safe authority.
	/// </summary>
	CheckedSafe,

	/// <summary>
	/// The operation was bound under checked unsafe authority.
	/// </summary>
	CheckedUnsafe
}

/// <summary>
/// Obligation discharged before an operation can enter executable lowering.
/// </summary>
internal enum HirObligationKind
{
	/// <summary>
	/// Every operand must be defined before the operation executes.
	/// </summary>
	OperandDefined,

	/// <summary>
	/// The operation result must carry its selected semantic type.
	/// </summary>
	ResultTyped,

	/// <summary>
	/// The operation origin must resolve to the source map.
	/// </summary>
	OriginBound,

	/// <summary>
	/// The operation must stay within verified lexical scope bounds.
	/// </summary>
	ScopeValid,

	/// <summary>
	/// Ownership transfer semantics must be verified for the operation.
	/// </summary>
	TransferChecked,

	/// <summary>
	/// Required cleanup actions must be scheduled before lowering.
	/// </summary>
	CleanupScheduled,

	/// <summary>
	/// Every structured control exit must be closed.
	/// </summary>
	ControlClosed,

	/// <summary>
	/// The active safety context must admit the operation.
	/// </summary>
	SafetyChecked
}

/// <summary>
/// Phase that must discharge the operation's required obligations.
/// </summary>
internal enum HirDischargePhase
{
	/// <summary>
	/// The discharging phase has not been selected and is rejected by verification.
	/// </summary>
	Unset,

	/// <summary>
	/// Selection discharges binding-time obligations.
	/// </summary>
	Selection,

	/// <summary>
	/// Structure discharges shape and child-reference obligations.
	/// </summary>
	Structure,

	/// <summary>
	/// Flow discharges control-flow and reachability obligations.
	/// </summary>
	Flow,

	/// <summary>
	/// Ownership discharges transfer and cleanup obligations.
	/// </summary>
	Ownership,

	/// <summary>
	/// Completion discharges final body-level obligations.
	/// </summary>
	Completion
}

/// <summary>
/// Kind of source provenance carried by an origin node.
/// </summary>
internal enum HirOriginKind
{
	/// <summary>
	/// The origin names an exact written document span.
	/// </summary>
	Written,

	/// <summary>
	/// The origin was generated by a compiler transformation from a trigger origin.
	/// </summary>
	Generated,

	/// <summary>
	/// The origin was instantiated from a generic definition at a demand site.
	/// </summary>
	Instantiated,

	/// <summary>
	/// The origin was materialized from a default parameter at a call site.
	/// </summary>
	Defaulted
}

/// <summary>
/// Purpose recorded for a compiler-generated origin chain entry. The value
/// identifies the selected semantic transformation rather than display text.
/// </summary>
internal enum HirGeneratedPurpose
{
	/// <summary>
	/// The generated body implements a lambda expression.
	/// </summary>
	LambdaBody,

	/// <summary>
	/// The generated body adapts a delegate call to its target signature.
	/// </summary>
	ForwardingThunk,

	/// <summary>
	/// The generated body implements a constructor.
	/// </summary>
	ConstructorBody,

	/// <summary>
	/// The generated body implements a destructor.
	/// </summary>
	DestructorBody,

	/// <summary>
	/// The generated body implements an overloaded operator.
	/// </summary>
	OperatorBody,

	/// <summary>
	/// The generated body initializes a global declaration.
	/// </summary>
	GlobalInitializer,

	/// <summary>
	/// The generated body lowers a foreach iteration.
	/// </summary>
	ForeachLowering,

	/// <summary>
	/// The generated body lowers a console or string formatting operation.
	/// </summary>
	FormattingLowering,

	/// <summary>
	/// The generated body inserts a selected default value.
	/// </summary>
	DefaultInsertion,

	/// <summary>
	/// The generated body implements a concrete generic specialization.
	/// </summary>
	Specialization,

	/// <summary>
	/// The generated body was synthesized by the compiler without a narrower purpose.
	/// </summary>
	GeneratedBody
}

/// <summary>
/// Semantic role recorded alongside a generated purpose. The verifier admits
/// only known purpose/role pairs so a generated body cannot claim an unrelated
/// origin role.
/// </summary>
internal enum HirGeneratedRole
{
	/// <summary>
	/// The generated body supplies a closure environment.
	/// </summary>
	ClosureBody,

	/// <summary>
	/// The generated body converts a call to a forwarding delegate signature.
	/// </summary>
	ForwardingAdapter,

	/// <summary>
	/// The generated body has the constructor role.
	/// </summary>
	ConstructorBody,

	/// <summary>
	/// The generated body has the destructor role.
	/// </summary>
	DestructorBody,

	/// <summary>
	/// The generated body has the overloaded operator role.
	/// </summary>
	OperatorBody,

	/// <summary>
	/// The generated body initializes static storage.
	/// </summary>
	StaticInitializer,

	/// <summary>
	/// The generated body advances or exits loop control.
	/// </summary>
	LoopControl,

	/// <summary>
	/// The generated body performs a formatting write or conversion.
	/// </summary>
	FormattingOperation,

	/// <summary>
	/// The generated body materializes a default value.
	/// </summary>
	DefaultValue,

	/// <summary>
	/// The generated body is a concrete generic specialization.
	/// </summary>
	SpecializedBody,

	/// <summary>
	/// The generated body uses the generic synthesized role.
	/// </summary>
	GeneratedBody
}

/// <summary>
/// Identity of one analyzed snapshot revision. The token is compared by
/// reference so edits and remapped snapshots cannot reuse stale origins.
/// </summary>
internal sealed class HirSnapshotRevision(object identity)
{
	/// <summary>
	/// The reference identity token compared when matching snapshot revisions.
	/// </summary>
	internal object Identity { get; } = identity;

	/// <summary>
	/// Checks whether another revision shares the same identity token.
	/// </summary>
	internal bool IsSame(HirSnapshotRevision? other)
	{
		return other is not null && ReferenceEquals(Identity, other.Identity);
	}
}

/// <summary>
/// Logical identity of one source document within a snapshot.
/// </summary>
internal readonly record struct HirDocumentId(string FilePath);

/// <summary>
/// Typed source-origin chain for a bound fact. Written origins name one exact
/// document revision and span. Generated, instantiated and defaulted origins
/// retain their trigger or related origins instead of flattening provenance to
/// a synthetic source position.
/// </summary>
internal abstract record HirOrigin
{
	public abstract HirOriginKind Kind { get; }
	public abstract string FilePath { get; }
	public abstract TextSpan Span { get; }
	public virtual int? DefaultParameter => null;
	public virtual HirOrigin? Trigger => null;

	/// <summary>
	/// Creates a written origin for one document revision span.
	/// </summary>
	internal static HirWrittenOrigin Written(string filePath, HirSnapshotRevision revision, TextSpan span)
	{
		return new HirWrittenOrigin(new HirDocumentId(filePath), revision, span);
	}

	/// <summary>
	/// Creates a generated origin tied to its trigger and selected purpose and role.
	/// </summary>
	internal static HirGeneratedOrigin Generated(HirOrigin trigger, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return new HirGeneratedOrigin(trigger, purpose, role);
	}

	/// <summary>
	/// Creates an instantiated origin for a generic definition at a demand site.
	/// </summary>
	internal static HirInstantiatedOrigin Instantiated(HirOrigin definition, TypeIdentity instanceKey, HirOrigin? demandOrigin = null)
	{
		return new HirInstantiatedOrigin(definition, instanceKey, demandOrigin);
	}

	/// <summary>
	/// Creates a defaulted origin pairing parameter and call origins for an omitted argument.
	/// </summary>
	internal static HirDefaultedOrigin Defaulted(HirOrigin parameterOrigin, HirOrigin callOrigin, int parameterOrdinal)
	{
		return new HirDefaultedOrigin(parameterOrigin, callOrigin, parameterOrdinal);
	}

	/// <summary>
	/// Checks that a generated origin has the expected purpose, role and exact
	/// written trigger without comparing unrelated flattened source positions.
	/// </summary>
	internal static bool IsGeneratedFrom(HirOrigin? origin, HirOrigin? trigger, HirGeneratedPurpose purpose,
		HirGeneratedRole role)
	{
		if (origin is not HirGeneratedOrigin generated)
		{
			return false;
		}

		if (generated.Purpose != purpose)
		{
			return false;
		}

		if (generated.Role != role)
		{
			return false;
		}

		return Equals(generated.TriggerOrigin, trigger);
	}

	/// <summary>
	/// Produces a new origin chain for another snapshot revision without
	/// changing the original chain. Returns null when a cycle is present or a
	/// written origin does not belong to the expected source revision.
	/// </summary>
	internal HirOrigin? Remap(HirSnapshotRevision from, HirSnapshotRevision to,
		Func<HirDocumentId, HirDocumentId>? remapDocument = null)
	{
		return RemapCore(from, to, remapDocument, new HashSet<HirOrigin>(ReferenceEqualityComparer.Instance));
	}

	/// <summary>
	/// Remaps one origin node while tracking the active chain to reject cycles.
	/// </summary>
	private HirOrigin? RemapCore(HirSnapshotRevision from, HirSnapshotRevision to,
		Func<HirDocumentId, HirDocumentId>? remapDocument, HashSet<HirOrigin> active)
	{
		var added = active.Add(this);
		if (!added)
		{
			return null;
		}

		try
		{
			switch (this)
			{
				case HirWrittenOrigin written when written.Revision.IsSame(from):
					var document = remapDocument is null ? written.DocumentId : remapDocument(written.DocumentId);

					return new HirWrittenOrigin(document, to, written.Span);
				case HirGeneratedOrigin generated:
					var trigger = generated.TriggerOrigin?.RemapCore(from, to, remapDocument, active);

					return trigger is null ? null : new HirGeneratedOrigin(trigger, generated.Purpose, generated.Role);
				case HirInstantiatedOrigin instantiated:
					var definition = instantiated.Definition?.RemapCore(from, to, remapDocument, active);
					var demand = instantiated.DemandOrigin?.RemapCore(from, to, remapDocument, active);

					if (definition is null)
					{
						return null;
					}

					if (instantiated.DemandOrigin is not null && demand is null)
					{
						return null;
					}

					return new HirInstantiatedOrigin(definition, instantiated.InstanceKey, demand);
				case HirDefaultedOrigin defaulted:
					var parameter = defaulted.ParameterOrigin?.RemapCore(from, to, remapDocument, active);
					var call = defaulted.CallOrigin?.RemapCore(from, to, remapDocument, active);

					if (parameter is null)
					{
						return null;
					}

					if (call is null)
					{
						return null;
					}

					return new HirDefaultedOrigin(parameter, call, defaulted.ParameterOrdinal);
				default:
					return null;
			}
		}
		finally
		{
			active.Remove(this);
		}
	}
}

/// <summary>
/// Origin that names an exact written document revision span.
/// </summary>
internal sealed record HirWrittenOrigin : HirOrigin
{
	/// <summary>
	/// Creates a written origin from its document, revision, and source span.
	/// </summary>
	internal HirWrittenOrigin(HirDocumentId documentId, HirSnapshotRevision revision, TextSpan span)
	{
		DocumentId = documentId;
		Revision = revision;
		Span = span;
	}

	public HirDocumentId DocumentId { get; }
	public HirSnapshotRevision Revision { get; }
	public override HirOriginKind Kind => HirOriginKind.Written;

	/// <summary>
	/// The source file path of the written document.
	/// </summary>
	public override string FilePath
	{
		get => DocumentId.FilePath;
	}

	public override TextSpan Span { get; }
}

/// <summary>
/// Origin generated by a compiler transformation from a trigger origin.
/// </summary>
internal sealed record HirGeneratedOrigin : HirOrigin
{
	/// <summary>
	/// Creates a generated origin with its trigger and semantic purpose and role.
	/// </summary>
	internal HirGeneratedOrigin(HirOrigin trigger, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		TriggerOrigin = trigger;
		Purpose = purpose;
		Role = role;
	}

	public HirOrigin TriggerOrigin { get; }
	public HirGeneratedPurpose Purpose { get; }
	public HirGeneratedRole Role { get; }
	public override HirOriginKind Kind => HirOriginKind.Generated;
	public override string FilePath => TriggerOrigin?.FilePath ?? string.Empty;
	public override TextSpan Span => TriggerOrigin?.Span ?? default;

	/// <summary>
	/// The trigger origin from which this generated origin was formed.
	/// </summary>
	public override HirOrigin? Trigger
	{
		get => TriggerOrigin;
	}
}

/// <summary>
/// Origin instantiated from a generic definition at a demand site.
/// </summary>
internal sealed record HirInstantiatedOrigin : HirOrigin
{
	/// <summary>
	/// Creates an instantiated origin from its definition, instance key, and demand origin.
	/// </summary>
	internal HirInstantiatedOrigin(HirOrigin definition, TypeIdentity instanceKey, HirOrigin? demandOrigin = null)
	{
		Definition = definition;
		InstanceKey = instanceKey;
		DemandOrigin = demandOrigin;
	}

	public HirOrigin Definition { get; }
	public TypeIdentity InstanceKey { get; }
	public HirOrigin? DemandOrigin { get; }
	public override HirOriginKind Kind => HirOriginKind.Instantiated;
	public override string FilePath => Definition?.FilePath ?? string.Empty;
	public override TextSpan Span => Definition?.Span ?? default;
}

/// <summary>
/// Origin materialized from a default parameter at a call site.
/// </summary>
internal sealed record HirDefaultedOrigin : HirOrigin
{
	/// <summary>
	/// Creates a defaulted origin from its parameter origin, call origin, and ordinal.
	/// </summary>
	internal HirDefaultedOrigin(HirOrigin parameterOrigin, HirOrigin callOrigin, int parameterOrdinal)
	{
		ParameterOrigin = parameterOrigin;
		CallOrigin = callOrigin;
		ParameterOrdinal = parameterOrdinal;
	}

	public HirOrigin ParameterOrigin { get; }
	public HirOrigin CallOrigin { get; }
	public int ParameterOrdinal { get; }
	public override HirOriginKind Kind => HirOriginKind.Defaulted;
	public override string FilePath => CallOrigin?.FilePath ?? string.Empty;
	public override TextSpan Span => CallOrigin?.Span ?? default;

	/// <summary>
	/// The selected default parameter ordinal represented by this origin.
	/// </summary>
	public override int? DefaultParameter
	{
		get => ParameterOrdinal;
	}
}

/// <summary>
/// One declared callable parameter with its type, default, and passing mode.
/// </summary>
internal sealed record HirParameter(TypeIdentity Type, BoundDefaultArgument? Default, HirPassingMode PassingMode = HirPassingMode.Value)
{
	/// <summary>
	/// Selected ownership state plan when the parameter transports an array.
	/// </summary>
	internal OwnershipArrayStatePlan? ArrayState { get; init; }
}

/// <summary>
/// Concrete callable signature frozen for HIR binding.
/// </summary>
internal sealed record HirSignature(TypeIdentity Callable, string DisplayName, TypeIdentity ReturnType, ImmutableArray<HirParameter> Parameters)
{
	/// <summary>
	/// Selected ownership state plan when the return value transports an array.
	/// </summary>
	internal OwnershipArrayStatePlan? ReturnArrayState { get; init; }
}

/// <summary>
/// Frozen exported symbol and native transport signature. The ABI plan
/// belongs to the binding target, not the physical backend wrapper.
/// </summary>
internal sealed record HirNativeExport(string LinkageName, AbiSignatureIdentity Abi);

/// <summary>
/// One body local or parameter with its frozen type, origin, and mutability.
/// </summary>
internal sealed record HirLocal(HirLocalId Id, TypeIdentity Type, HirOrigin Origin, bool IsParameter, bool IsMutable)
{
	/// <summary>
	/// Owns backing storage through the existing heap allocation contract,
	/// independently of whether the stored value has a destructor.
	/// </summary>
	internal bool IsHeapAllocated { get; init; }

	/// <summary>
	/// Legacy bare typed aggregate storage permits member and element writes
	/// without permitting reassignment of the complete local binding.
	/// </summary>
	internal bool AllowsProjectionWrite { get; init; }

	/// <summary>
	/// Frozen source spelling for readable physical emission; it is presentation
	/// metadata and never participates in binding or identity resolution.
	/// </summary>
	internal string? Name { get; init; }
}

/// <summary>
/// Closed, typed operation vocabulary for values, places and structured control.
/// Operation references address this body revision, not source syntax nodes.
/// </summary>
internal abstract record HirOperation(HirOperationId Id, HirOrigin Origin)
{
	/// <summary>
	/// Catalog result category projected onto this frozen operation.
	/// </summary>
	internal HirValueCategory ValueCategory { get; init; }

	/// <summary>
	/// Safety context under which this operation was bound.
	/// </summary>
	internal HirSafetyContext SafetyContext { get; init; }

	/// <summary>
	/// Obligations required before executable lowering may consume this operation.
	/// </summary>
	internal ImmutableArray<HirObligationKind> RequiredObligations { get; init; }

	/// <summary>
	/// Phase responsible for discharging the required obligations.
	/// </summary>
	internal HirDischargePhase DischargePhase { get; init; }

	/// <summary>
	/// Canonical source-map entry projected for this operation.
	/// </summary>
	internal HirSourceOriginId OriginId { get; init; }
}

/// <summary>
/// Base operation producing a typed value from its evaluated child operands.
/// </summary>
internal abstract record HirValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type) : HirOperation(Id, Origin);

/// <summary>
/// Integer literal payload in its selected destination type.
/// </summary>
internal sealed record HirInteger(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, ulong Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Boolean literal payload in its selected destination type.
/// </summary>
internal sealed record HirBoolean(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Exact literal payload in the selected binary32 or binary64 representation.
/// </summary>
internal sealed record HirFloating(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, ulong Bits) : HirValue(Id, Origin, Type);

/// <summary>
/// Character literal scalar payload in its selected destination type.
/// </summary>
internal sealed record HirCharacter(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, int Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Static string data from a literal, validated nameof or folded constant
/// concatenation. Materialization uses the existing string pool contract.
/// </summary>
internal sealed record HirString(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, string Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Compile-time descriptor formation. The selected subject identity is distinct
/// from the historical name/hash payload observable through System.Type.
/// </summary>
internal sealed record HirTypeDescriptor(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity Subject, string Name, uint NameId) : HirValue(Id, Origin, Type);

/// <summary>
/// The selected string equality operation retains the existing address
/// comparison semantics; it does not introduce a content comparison.
/// </summary>
internal sealed record HirStringComparison(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	string Operator, HirOperationId Left, HirOperationId Right) : HirValue(Id, Origin, Type);

/// <summary>
/// Copies two string operands as UTF-8 into one owned immutable string. Both operands
/// are evaluated before the builder allocates the concatenated storage.
/// </summary>
internal sealed record HirStringConcatenation(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Left, HirOperationId Right) : HirValue(Id, Origin, Type);

/// <summary>
/// Reads the cached Unicode scalar count of an immutable UTF-8 string.
/// The count is authoritative string metadata and never scans the payload.
/// </summary>
internal sealed record HirStringLength(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Creates an independent immutable string copy when the source storage is owned;
/// static immortal storage may be shared by the result.
/// </summary>
internal sealed record HirStringClone(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Extracts the payload pointer for a native C string. An interior NUL byte causes
/// a fail-fast panic before any native call observes truncated input.
/// </summary>
internal sealed record HirStringAsCString(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Returns a pointer to the UTF-8 payload without NUL-termination validation.
/// </summary>
internal sealed record HirStringAsUtf8Pointer(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Attempts lossless native C string extraction without allocating or panicking.
/// A contained NUL byte yields the error variant and exposes no pointer.
/// </summary>
internal sealed record HirStringTryAsCString(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Forms a non-owning contiguous view over immutable UTF-8 string bytes.
/// The byte view exposes unsigned bytes; the nchar view reinterprets the same
/// encoded bytes without transcoding or copying storage.
/// </summary>
internal sealed record HirStringByteView(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value, bool AsNChar) : HirValue(Id, Origin, Type);

/// <summary>
/// Decodes the Unicode scalar at an index in the text view's logical sequence.
/// The operation reads the immutable UTF-8 bytes without materializing a view array.
/// </summary>
internal sealed record HirStringScalarAt(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Value, HirOperationId Index) : HirValue(Id, Origin, Type);

/// <summary>
/// Evaluates each interpolation segment once in source order and formats the
/// selected values through the canonical formatter into one immutable UTF-8
/// string. Expression segments are borrowed until copied into the result.
/// </summary>
internal sealed record HirStringInterpolation(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ImmutableArray<HirFormatterSegment> Segments) : HirValue(Id, Origin, Type);

/// <summary>
/// An argument view of existing character storage. The selected array or
/// slice conversion preserves backing storage without allocating or copying.
/// Lifetime and valid termination remain downstream obligations.
/// </summary>
internal sealed record HirStringView(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Storage, CallArgumentConversionKind Kind) : HirValue(Id, Origin, Type);

/// <summary>
/// Value of a successful managed layout query on the binding target.
/// Neither the original type spelling nor a backend layout lookup is needed.
/// </summary>
internal sealed record HirLayoutConstant(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, ulong Value) : HirValue(Id, Origin, Type);

/// <summary>
/// An omitted call argument materialized from its selected default binding.
/// </summary>
internal sealed record HirDefault(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, BoundDefaultArgument Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Forms an explicitly requested semantic default. The frozen storage graph
/// determines scalar zero, canonical None and recursive aggregate formation;
/// this is not an omitted call argument or an arbitrary zero-byte image.
/// </summary>
internal sealed record HirFormDefault(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	FormationContextKind Formation) : HirValue(Id, Origin, Type);

/// <summary>
/// Reads the value of one lexical local or parameter slot.
/// </summary>
internal sealed record HirLocalReference(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirLocalId Local) : HirValue(Id, Origin, Type);

/// <summary>
/// Transfers an owner from a lexical place. A runtime-selected array
/// element uses the same evaluated index for the payload and liveness bit.
/// Subsequent cleanup must skip the consumed storage.
/// </summary>
internal sealed record HirOwnedMove(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirOperationId Place) : HirValue(Id, Origin, Type)
{
	internal bool RuntimeSelected { get; init; }
	internal OwnershipArrayStatePlan? ArrayState { get; init; }
}

/// <summary>
/// Queries a local resource array's element liveness without loading its
/// payload. Out-of-range indices yield false; the index retains its width.
/// </summary>
internal sealed record HirIsLive(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirLocalId Array,
	HirOperationId Index, int Extent) : HirValue(Id, Origin, Type);

/// <summary>
/// An integer width adjustment selected by binding. The operand is evaluated
/// once in its original type, before conversion to the destination type.
/// </summary>
internal sealed record HirIntegerConversion(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity SourceType, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// Selected numeric promotion that produces a floating value.
/// </summary>
internal sealed record HirFloatingConversion(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity SourceType, HirOperationId Operand, BinaryNumericConversionKind Kind) : HirValue(Id, Origin, Type);

/// <summary>
/// A selected nonmutating unary operation, including an explicit signed
/// integer cast. Unlike an implicit conversion it has its own source origin.
/// </summary>
internal sealed record HirUnary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ResolvedScalarUnary Selection, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// Reads and updates one mutable place exactly once. The selected prefix
/// or postfix kind determines whether the old or new value is returned.
/// </summary>
internal sealed record HirMutation(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ResolvedScalarUnary Selection, HirOperationId Place) : HirValue(Id, Origin, Type);

/// <summary>
/// Runtime obligations copied from the selected integer operation. The shift
/// domain uses the original left-value width, not the promoted operand width.
/// </summary>
internal readonly record struct HirIntegerEdgeChecks(bool DivisorNonZero, bool SignedMinMinusOne, bool ShiftCountDomain, int ValueBitWidth);

/// <summary>
/// The selected builtin kind, operation type and edge obligations are copied
/// from the final binary binding. Logical-and/or retain short-circuit meaning.
/// </summary>
internal sealed record HirBinary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, TypeIdentity OperationType,
	string Operator, BuiltinBinaryOperatorKind Builtin, HirOperationId Left, HirOperationId Right,
	HirIntegerEdgeChecks EdgeChecks, bool UseUnsignedIntegerSemantics = false) : HirValue(Id, Origin, Type);

/// <summary>
/// A receiverless user operator retains its selected callable and concrete
/// signature. Its operands already include the selected conversions.
/// </summary>
internal sealed record HirUserBinary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	string Operator, HirSignature Signature, HirOperationId Left, HirOperationId Right) : HirValue(Id, Origin, Type);

/// <summary>
/// Receiverless unary overload with its already adjusted argument.
/// </summary>
internal sealed record HirUserUnary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	string Operator, HirSignature Signature, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// Checked integer casts first normalize to the selected enum storage width,
/// then test declared variant membership and construct the canonical Option.
/// Unchecked casts omit that test. Complement uses the declaration mask.
/// </summary>
internal sealed record HirEnumUnary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	EnumUnaryKind Kind, TypeIdentity Enum, TypeIdentity SourceType, HirOperationId Operand, long Mask = 0) : HirValue(Id, Origin, Type);

/// <summary>
/// Only the selected branch is evaluated after the condition. Operand
/// storage order does not imply eager evaluation of either branch.
/// </summary>
internal sealed record HirConditional(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Condition, HirOperationId Then, HirOperationId Else) : HirValue(Id, Origin, Type);

/// <summary>
/// Evaluates the left Option once. Only None evaluates the fallback.
/// The selected result mode determines whether a payload is extracted
/// or wrapped into the result Option; no recursive flattening occurs.
/// </summary>
internal sealed record HirCoalesce(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Left, HirOperationId Right, CoalesceResultMode Mode, CoalesceRightConversion RightConversion) : HirValue(Id, Origin, Type);

/// <summary>
/// Constructs the selected logical Option variant. None has no executable
/// payload; Some evaluates its operand exactly once.
/// </summary>
internal sealed record HirOptionValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	int VariantOrdinal, HirOperationId? Payload) : HirValue(Id, Origin, Type);

/// <summary>
/// Reads the checked payload reference from an NPO option as the reference
/// value represented by the same pointer word.
/// </summary>
internal sealed record HirOptionPayload(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Option) : HirValue(Id, Origin, Type);

/// <summary>
/// The selected member of an optional chain. A field ordinal identifies a
/// logical slot of the payload; a method retains its full receiver signature.
/// </summary>
internal abstract record HirOptionalMember;

/// <summary>
/// Selects one logical field slot of the optional payload.
/// </summary>
internal sealed record HirOptionalField(int Ordinal) : HirOptionalMember;

/// <summary>
/// Selects one method member invoked with the optional payload receiver.
/// </summary>
internal sealed record HirOptionalMethod(HirSignature Signature) : HirOptionalMember;

/// <summary>
/// Selects one delegate member invoked with the optional payload receiver.
/// </summary>
internal sealed record HirOptionalDelegate(HirCallSelection Selection) : HirOptionalMember;

/// <summary>
/// Evaluates Receiver once. Only Some projects the field or invokes the
/// method with Arguments, in source order. Nonvoid results add exactly one
/// Option layer; void members have no result on either path.
/// </summary>
internal sealed record HirOptionalChain(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Receiver, TypeIdentity MemberType, HirOptionalMember Member, ImmutableArray<HirOperationId> Arguments) : HirValue(Id, Origin, Type);

/// <summary>
/// Constructs one enum value at its selected declaration ordinal.
/// </summary>
internal sealed record HirEnumValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, int VariantOrdinal) : HirValue(Id, Origin, Type);

/// <summary>
/// Constructs a full Result value, without implicitly extracting Ok or
/// propagating Err. A void Ok variant has no payload operation.
/// </summary>
internal sealed record HirResultValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	int VariantOrdinal, HirOperationId? Payload) : HirValue(Id, Origin, Type);

/// <summary>
/// Constructs a tagged union at a logical declaration ordinal. A void
/// variant has no payload operand; physical tags are a lowering detail.
/// </summary>
internal sealed record HirUnionValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	int VariantOrdinal, HirOperationId? Payload) : HirValue(Id, Origin, Type);

/// <summary>
/// Initializes the overlapping storage through one selected field, without a tag.
/// </summary>
internal sealed record HirRawUnionValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	int FieldOrdinal, HirOperationId Value) : HirValue(Id, Origin, Type);

/// <summary>
/// Tests the active variant of a tagged value or reference, without
/// introducing a payload binding or reading an inactive alternative.
/// </summary>
internal sealed record HirVariantTest(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity Union, int VariantOrdinal, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// Evaluates the complete Result operand once. Ok supplies its payload;
/// only Err evaluates the fallback. The raw operand retains its full type.
/// </summary>
internal sealed record HirCatchValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Operand, HirOperationId Fallback) : HirValue(Id, Origin, Type)
{
	/// <summary>
	/// An arrow handler owns a lexical region and an Err-edge binding.
	/// Fallback is evaluated within that region, before its exit cleanup.
	/// </summary>
	internal HirRegion? Handler { get; init; }

	/// <summary>
	/// The local binding initialized from the matched Err payload on handler entry.
	/// </summary>
	internal HirLocalId? ErrorBinding { get; init; }
}

/// <summary>
/// A discarded catch runs only its selected Err handler and consumes
/// any unused success owner. There is no value continuation or fabricated
/// success or fallback payload.
/// </summary>
internal sealed record HirCatchDiscard(HirOperationId Id, HirOrigin Origin, HirOperationId Operand,
	HirRegion Handler, HirLocalId? ErrorBinding) : HirOperation(Id, Origin);

/// <summary>
/// A selected call evaluates its receiver place before the written arguments.
/// The receiver is separate from declared argument ordinals and default origins.
/// </summary>
internal sealed record HirCall(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection,
	ImmutableArray<HirOperationId> Arguments, HirOperationId? ReceiverPlace = null, HirOperationId? DelegateValue = null) : HirValue(Id, Origin, Type)
{
	/// <summary>
	/// The selected callable signature frozen in the call selection.
	/// </summary>
	internal HirSignature Signature
	{
		get => Selection.Signature;
	}

	/// <summary>
	/// The number of arguments written at the call site before omitted defaults.
	/// </summary>
	internal int WrittenArgumentCount
	{
		get => Selection.WrittenArgumentCount;
	}

	/// <summary>
	/// Frozen native transport for the selected invocation, independent of
	/// source argument ordinals and backend-only physical parameters.
	/// </summary>
	internal AbiSignatureIdentity? NativeAbi { get; init; }

	/// <summary>
	/// Physical conversions of the trailing variadic operands, in source order.
	/// Fixed parameters are described by the native signature instead.
	/// </summary>
	internal ImmutableArray<AbiScalarConversion> VariadicConversions { get; init; } = [];
}

/// <summary>
/// A written assembly operand. A register output identifies a lexical slot
/// used for typing only; the existing backend returns the register value
/// rather than evaluating the slot or storing into it implicitly.
/// </summary>
internal sealed record HirAsmOperand(string? Name, string Constraint, TypeIdentity Type, HirOperationId? Input, HirLocalId? Output);

/// <summary>
/// Selected inline assembly with source-ordered operands. Lowering orders
/// output constraints before input constraints. Memory effects are conservative;
/// a missing memory clobber does not establish purity or safe access.
/// </summary>
internal sealed record HirInlineAsm(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, string Template,
	ImmutableArray<HirAsmOperand> Operands, ImmutableArray<string> Clobbers, AsmOptions Options) : HirValue(Id, Origin, Type);

/// <summary>
/// Creates a safe callable value from the selected receiverless function.
/// No closure environment or physical thunk address is part of HIR.
/// </summary>
internal sealed record HirFunctionDelegate(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirSignature Target, HirBody Thunk) : HirValue(Id, Origin, Type);

/// <summary>
/// Captures a read-only borrow of the selected instance method's receiver.
/// The reference must remain valid for the delegate's live range; proving
/// that obligation belongs to lifetime and escape analysis, not HIR binding.
/// </summary>
internal sealed record HirBoundMethodDelegate(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirSignature Target, HirOperationId ReceiverBorrow, HirBody Thunk) : HirValue(Id, Origin, Type);

/// <summary>
/// A native function pointer has no captured context or safe thunk.
/// Its transport identity was selected for the concrete target.
/// </summary>
internal sealed record HirNativeFunctionAddress(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirSignature Target, AbiSignatureIdentity Abi) : HirValue(Id, Origin, Type);

/// <summary>
/// The environment is separate from the delegate's source parameters.
/// Each operand initializes one typed environment binding in the generated
/// body. Ref captures carry a read-only borrow, not a copied value.
/// </summary>
internal sealed record HirLambda(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirBody Implementation, ImmutableArray<HirOperationId> Captures) : HirValue(Id, Origin, Type);

/// <summary>
/// One captured environment binding stored in a generated closure body.
/// </summary>
internal sealed record HirCaptureSlot(HirLocalId Local, TypeIdentity Type, LambdaCaptureMode Mode);

/// <summary>
/// Generated forwarding body contract with its target and optional context slot.
/// </summary>
internal sealed record HirForwardingThunk(TypeIdentity DelegateType, HirSignature Target, HirLocalId? ContextReceiver);

/// <summary>
/// An addressable local is distinct from reading its value. The assignment
/// consumes the place without implicitly loading its previous contents.
/// </summary>
internal abstract record HirPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable) : HirOperation(Id, Origin);

/// <summary>
/// Addressable storage of one lexical local or parameter slot.
/// </summary>
internal sealed record HirLocalPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirLocalId Local,
	bool IsWritable = true) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// A global declaration has a single storage identity within the binding
/// universe. Neither the qualified name nor an address is its identity.
/// </summary>
internal sealed record HirGlobalStorage(TypeIdentity Identity, string QualifiedName, TypeIdentity Type, bool IsMutable, bool IsForeign)
{
	/// <summary>
	/// Imported object linkage, independent of the source declaration identity.
	/// Foreign bool objects occupy a byte rather than an internal boolean register.
	/// </summary>
	internal HirForeignGlobalLinkage? ForeignLinkage { get; init; }
}

/// <summary>
/// Imported native object linkage contract for one foreign global symbol.
/// </summary>
internal sealed record HirForeignGlobalLinkage(string Library, string Symbol, string CallingConvention, bool IsByteBoolean);

/// <summary>
/// Addressable storage of one declared global storage identity.
/// </summary>
internal sealed record HirGlobalPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable,
	TypeIdentity Global) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// Fresh, uninitialized logical storage owned by a constructor invocation.
/// Only that invocation may consume the destination; no load or borrow is
/// permitted before initialization. Physical allocation belongs to MIR.
/// </summary>
internal sealed record HirConstructionPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type) : HirPlace(Id, Origin, Type, true);

/// <summary>
/// A field is identified by its nominal owner and logical declaration slot,
/// not its physical layout offset or source spelling.
/// </summary>
internal sealed record HirFieldPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable,
	HirOperationId Receiver, TypeIdentity Owner, int FieldOrdinal) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// Logical payload storage. Reading, borrowing or modifying the existing
/// payload requires the selected variant to be active; a direct replacement
/// uses HirUnionStore instead and establishes the selected variant.
/// </summary>
internal sealed record HirUnionPayloadPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable,
	HirOperationId Receiver, TypeIdentity Owner, int VariantOrdinal) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// Projects an overlapping field under unsafe authority. No active-variant check is implied.
/// </summary>
internal sealed record HirRawUnionFieldPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable,
	HirOperationId Receiver, TypeIdentity Owner, int FieldOrdinal) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// Evaluates the receiver and index once. The fixed extent is the bound
/// runtime bounds-check obligation, not a physical address calculation.
/// </summary>
internal sealed record HirIndexPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable,
	HirOperationId Receiver, HirOperationId Index, int Extent) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// Creates a view of existing fixed-array storage, not an array copy.
/// The lifetime and access obligations remain downstream proof inputs.
/// </summary>
internal sealed record HirSliceFromArray(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Array, int Extent) : HirValue(Id, Origin, Type);

/// <summary>
/// Reads the dynamic extent from the selected slice value.
/// </summary>
internal sealed record HirSliceLength(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Slice) : HirValue(Id, Origin, Type);

/// <summary>
/// Evaluates the slice and original-width index once. The dynamic extent
/// requires a bounds check before addressing the element.
/// </summary>
internal sealed record HirSliceIndexPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Slice, HirOperationId Index, TypeIdentity IndexType) : HirPlace(Id, Origin, Type, true);

/// <summary>
/// Unchecked raw-pointer indexing requires an enclosing unsafe capability.
/// No implicit index narrowing, null check or bounds check is introduced.
/// </summary>
internal sealed record HirRawIndexPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Pointer, HirOperationId Index, TypeIdentity IndexType) : HirPlace(Id, Origin, Type, true);

/// <summary>
/// Forms a raw data address of a place without reading its stored value.
/// </summary>
internal sealed record HirRawAddress(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Place) : HirValue(Id, Origin, Type);

/// <summary>
/// Explicit unchecked access to a raw pointee, separate from safe loans.
/// </summary>
internal sealed record HirRawDereferencePlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Pointer) : HirPlace(Id, Origin, Type, true);

/// <summary>
/// A null literal materialized in its selected raw-pointer type.
/// </summary>
internal sealed record HirRawNull(HirOperationId Id, HirOrigin Origin, TypeIdentity Type) : HirValue(Id, Origin, Type);

/// <summary>
/// Kind of non-owning representation conversion performed by a raw cast.
/// </summary>
internal enum HirRawCastKind
{
	/// <summary>
	/// Reinterprets the operand bits in another pointer or scalar type.
	/// </summary>
	Reinterpret,

	/// <summary>
	/// Converts a raw pointer address to an integer value.
	/// </summary>
	PointerToInteger,

	/// <summary>
	/// Converts an integer value to a raw pointer address.
	/// </summary>
	IntegerToPointer,

	/// <summary>
	/// Converts a managed handle to a raw pointer value.
	/// </summary>
	HandleToPointer
}

/// <summary>
/// A selected non-owning representation conversion. It does not extract
/// a heap handle, construct a loan or establish pointer provenance.
/// </summary>
internal sealed record HirRawCast(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity SourceType, HirOperationId Operand, HirRawCastKind Kind) : HirValue(Id, Origin, Type);

/// <summary>
/// Raw pointer stepping or comparison, retaining the source operand order
/// and actual index type. Unlike numeric binary operations, operand types
/// need not be identical and there is no integer-edge guard plan.
/// </summary>
internal sealed record HirRawBinary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity PointerType, string Operator, BuiltinBinaryOperatorKind Builtin,
	HirOperationId Left, HirOperationId Right) : HirValue(Id, Origin, Type);

/// <summary>
/// Loads the current value stored in a place.
/// </summary>
internal sealed record HirLoad(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirOperationId Place) : HirValue(Id, Origin, Type);

/// <summary>
/// Forms a safe reference to an existing place. Its access capability is
/// independent of whether the reference's own storage can be reassigned.
/// Loan validity and lifetime remain flow-analysis obligations.
/// </summary>
internal sealed record HirBorrow(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Place, bool IsMutable) : HirValue(Id, Origin, Type)
{
	/// <summary>
	/// Identifies a loan whose logical index is captured at formation.
	/// Earlier conflicting loans are proof references, not child evaluations.
	/// </summary>
	internal bool CapturesIndex { get; init; }

	/// <summary>
	/// Earlier conflicting loans that must be checked by flow proof.
	/// </summary>
	internal ImmutableArray<HirOperationId> ConflictingLoans { get; init; } = [];
}

/// <summary>
/// Weakens refvar access to ref without changing the referent or forming
/// a new mutable loan. The selected call conversion owns this adjustment.
/// </summary>
internal sealed record HirReferenceQualification(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity SourceType, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// Accesses the referent of a safe reference value, without interpreting
/// the storage slot containing the reference as the referent itself.
/// </summary>
internal sealed record HirDereferencePlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool IsWritable,
	HirOperationId Reference) : HirPlace(Id, Origin, Type, IsWritable);

/// <summary>
/// One field initialization operand paired with its logical field ordinal.
/// </summary>
internal readonly record struct HirFieldInitializer(int FieldOrdinal, HirOperationId Value);

/// <summary>
/// Field operands are in source evaluation order, independently of their
/// logical declaration slots and eventual physical layout.
/// </summary>
internal sealed record HirStructValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ImmutableArray<HirFieldInitializer> Fields) : HirValue(Id, Origin, Type);

/// <summary>
/// Constructs an array value by evaluating each element operand in index order.
/// </summary>
internal sealed record HirArrayValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ImmutableArray<HirOperationId> Elements) : HirValue(Id, Origin, Type);

/// <summary>
/// Evaluates the element expression separately for each element, in index
/// order. The extent is fixed by binding and is not an executable operand.
/// </summary>
internal sealed record HirArrayReplication(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Element, int Extent) : HirValue(Id, Origin, Type);

/// <summary>
/// A direct Result step consumes the already selected invocation once.
/// Raw destinations receive the whole value; checked destinations receive
/// Ok only. Err transfers control to the enclosing try dispatch before
/// evaluating the destination place or introducing the success local.
/// </summary>
internal sealed record HirTryStep(HirOperationId Id, HirOrigin Origin, HirResultStep Selection,
	HirOperationId Call, HirLocalId? Local, HirOperationId? Place) : HirOperation(Id, Origin)
{
	/// <summary>
	/// Registered actions of the exited success region, in LIFO order.
	/// These are non-consuming references to registration operations; raw
	/// Result transport has no Err edge and therefore no exit actions.
	/// </summary>
	internal ImmutableArray<HirOperationId> ErrorDefers { get; init; } = [];
}

/// <summary>
/// A selected error pattern and its lexical handler. A binding, if present,
/// is initialized from the matched Err payload on handler entry.
/// </summary>
internal sealed record HirCatchRegion(HirCatchPattern Pattern, HirLocalId? Binding, HirRegion Body);

/// <summary>
/// Structured Result dispatch, not exception unwinding. The body stops on
/// the first checked Err; catches run in source order and an unmatched value
/// exits the try. ErrorAlternatives names only errors that can reach
/// dispatch after the success region's exit actions. Finally is a cleanup
/// region on every exit, elaborated using the same machinery as defer.
/// The control scope encloses the success region, dispatch, handlers and
/// finally, retaining the pending finally obligation until the actual exit.
/// </summary>
internal sealed record HirTry(HirOperationId Id, HirOrigin Origin, HirRegionId ControlScope, HirRegion Body,
	ImmutableArray<HirCatchRegion> Catches, HirRegion? Finally, ImmutableArray<TypeIdentity> ErrorAlternatives) : HirOperation(Id, Origin);

/// <summary>
/// Stores a value into a writable place selected by binding.
/// </summary>
internal sealed record HirAssignment(HirOperationId Id, HirOrigin Origin, HirOperationId Place, HirOperationId Value) : HirOperation(Id, Origin)
{
	/// <summary>
	/// The selected store changes the reference slot, not its referent.
	/// </summary>
	internal bool RebindsReference { get; init; }
}

/// <summary>
/// Installs an owned value into a stable local, field or selected array element.
/// The destination is evaluated first, then the new value is materialized.
/// The selected cleanup obligation applies before installing that value.
/// </summary>
internal sealed record HirOwnedReplace(HirOperationId Id, HirOrigin Origin, HirOperationId Place, HirOperationId Value,
	DestinationOwnershipState PreviousState, DestinationCleanupPlan Cleanup, TypeIdentity? Destructor) : HirOperation(Id, Origin)
{
	/// <summary>
	/// Indicates that the destination element is selected by a runtime index.
	/// </summary>
	internal bool RuntimeSelected { get; init; }
}

/// <summary>
/// Transfers an owned value into writable storage reached through a borrowed
/// reference. The caller-owned referent becomes responsible for the stored
/// value; the source owner moves and is unavailable for cleanup at its old
/// location. Replacing a previously initialized external value is not admitted
/// by this operation.
/// </summary>
internal sealed record HirOwnedExternalStore(HirOperationId Id, HirOrigin Origin, HirOperationId Place, HirOperationId Value)
	: HirOperation(Id, Origin);

/// <summary>
/// Establishes the selected logical variant. A resource-owning receiver
/// requires tag-aware cleanup of the previously active variant.
/// </summary>
internal sealed record HirUnionStore(HirOperationId Id, HirOrigin Origin, HirOperationId Place, HirOperationId Value) : HirOperation(Id, Origin)
{
	/// <summary>
	/// Indicates that the previous active variant requires tag-aware cleanup.
	/// </summary>
	internal bool TagAwareCleanup { get; init; }
}

/// <summary>
/// Evaluates the destination and loads its old value once, then evaluates
/// the right operand, applies the selected primitive operation and writes
/// back to the same place. Numeric writeback uses the place's storage type.
/// </summary>
internal sealed record HirCompoundAssignment(HirOperationId Id, HirOrigin Origin, HirOperationId Place, HirOperationId Right,
	TypeIdentity OperationType, string Operator, BuiltinBinaryOperatorKind Builtin, BinaryNumericConversionKind LeftConversion,
	HirIntegerEdgeChecks EdgeChecks, bool UseUnsignedIntegerSemantics) : HirOperation(Id, Origin);

/// <summary>
/// Executes one ordered lexical region, optionally serving as a break target.
/// </summary>
internal sealed record HirBlock(HirOperationId Id, HirOrigin Origin, HirRegion Body, bool IsBreakTarget, bool IsUnsafe = false) : HirOperation(Id, Origin)
{
	/// <summary>
	/// A streaming interpolation retains an ordered region of individually selected
	/// calls or formatter writes. No intermediate string is formed by this region.
	/// </summary>
	internal int? StreamInterpolationSegmentCount { get; init; }
}

/// <summary>
/// Registers a deferred action on the executed path. Captures identify
/// immutable snapshots initialized at this site; the action is a distinct
/// lexical region invoked by exit elaboration in reverse registration order.
/// </summary>
internal sealed record HirDefer(HirOperationId Id, HirOrigin Origin, HirRegionId Scope,
	ImmutableArray<HirLocalId> Captures, HirRegion Action) : HirOperation(Id, Origin)
{
	/// <summary>
	/// A targeted registration belongs to an enclosing labeled control
	/// region, not necessarily the region that executes the registration.
	/// </summary>
	internal bool IsTargeted { get; init; }

	/// <summary>
	/// A moved capture becomes a distinct local of each cleanup invocation.
	/// Its registering local is no longer the owner after activation.
	/// </summary>
	internal ImmutableArray<HirDeferOwnerCapture> OwnerCaptures { get; init; } = [];
}

/// <summary>
/// Associates a registration-time owner with its invocation-local owner.
/// </summary>
internal sealed record HirDeferOwnerCapture(HirLocalId Source, HirLocalId Destination)
{
	/// <summary>
	/// Admits ownership transport that is already represented by whole
	/// value moves or the direct-array element-state plan. Tagged values
	/// retain their selected discriminator; their resource payloads have
	/// no independently movable fields. Every admitted shape consists of
	/// scalar/enum data and finite resource leaves, so its transported
	/// value cannot retain an independently allocated reference backing.
	/// </summary>
	internal static bool SupportsTransport(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (IsWholeResource(type) || GetFieldStateCount(type, shapes) > 0)
			return true;

		return shapes.GetValueOrDefault(type) switch
		{
			HirArrayShape { Extent: > 0 } array => IsWholeResource(array.Element),
			HirOptionShape { IsNpo: false } option => IsWholeResource(option.Payload),
			HirResultShape result => IsWholeResult(result.Ok.Payload, result.Err.Payload),
			HirUnionShape union => IsWholeUnion(union),
			_ => false
		};

		// <summary>
		// Checks whether a candidate is a destructor-owning struct whose fields are all scalars.
		// </summary>
		bool IsWholeResource(TypeIdentity candidate)
		{
			if (shapes.GetValueOrDefault(candidate) is not HirStructShape { Destructor: not null } structure)
			{
				return false;
			}

			return structure.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type));
		}

		// <summary>
		// Checks whether a variant payload can be transported without independent backing.
		// </summary>
		bool SupportsVariant(TypeIdentity candidate)
		{
			if (candidate.Equals(TypeSymbol.Void.Identity))
			{
				return true;
			}

			if (ScalarPrimitiveFacts.IsScalar(candidate))
			{
				return true;
			}

			if (shapes.GetValueOrDefault(candidate) is HirEnumShape)
			{
				return true;
			}

			return IsWholeResource(candidate);
		}

		// <summary>
		// Checks that both Result payloads are supported and at least one is a whole resource.
		// </summary>
		bool IsWholeResult(TypeIdentity okPayload, TypeIdentity errPayload)
		{
			if (!SupportsVariant(okPayload))
			{
				return false;
			}

			if (!SupportsVariant(errPayload))
			{
				return false;
			}

			if (IsWholeResource(okPayload))
			{
				return true;
			}

			return IsWholeResource(errPayload);
		}

		// <summary>
		// Checks that every union variant is supported and at least one is a whole resource.
		// </summary>
		bool IsWholeUnion(HirUnionShape union)
		{
			if (!union.Variants.All(variant => SupportsVariant(variant.Type)))
			{
				return false;
			}

			return union.Variants.Any(variant => IsWholeResource(variant.Type));
		}
	}

	/// <summary>
	/// Counts independently tracked owning fields in declaration preorder.
	/// Only finite scalar/resource struct trees are admitted. A custom
	/// destructor is a whole-resource leaf, not a source of child flags.
	/// </summary>
	internal static int GetFieldStateCount(TypeIdentity type, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return OwnershipStructStatePlan.Create(type, shapes).Length;
	}
}

/// <summary>
/// Evaluates a condition and selects one of two lexical regions.
/// </summary>
internal sealed record HirIf(HirOperationId Id, HirOrigin Origin, HirOperationId Condition, HirRegion Then, HirRegion? Else) : HirOperation(Id, Origin)
{
	/// <summary>
	/// A direct variant condition introduces its selected payload on the
	/// matched edge only. No second evaluation of the subject is required.
	/// </summary>
	internal HirLocalId? PatternBinding { get; init; }
}

/// <summary>
/// An ordered dispatch arm. A null variant is the default; the payload
/// local, if present, is initialized only when this arm is entered.
/// </summary>
internal sealed record HirSwitchArm(HirOrigin Origin, int? VariantOrdinal, HirLocalId? Binding, HirRegion Body);

/// <summary>
/// Evaluates the subject once and selects the first matching arm.
/// SubjectType names the nominal owner; Subject may be a reference to it.
/// A promoted reference borrows the active payload of that same subject.
/// Break targets the dispatch exit. Unmatched enum values trap unless a default
/// handles them; tagged-union dispatch otherwise exits normally.
/// </summary>
internal sealed record HirSwitch(HirOperationId Id, HirOrigin Origin, TypeIdentity SubjectType, HirOperationId Subject,
	HirRegionId Exit, ImmutableArray<HirSwitchArm> Arms, bool TrapUnmatched) : HirOperation(Id, Origin);

/// <summary>
/// Re-evaluates a condition before each loop body iteration.
/// </summary>
internal sealed record HirWhile(HirOperationId Id, HirOrigin Origin, HirOperationId Condition, HirRegion Body) : HirOperation(Id, Origin);

/// <summary>
/// The initializer introduces a local in the loop scope. The increment runs
/// after normal body completion or a continue targeting this loop, not a break.
/// </summary>
internal sealed record HirFor(HirOperationId Id, HirOrigin Origin, HirRegionId InitializerScope, HirOperationId Initializer, HirOperationId Condition,
	HirRegion Body, HirOperationId Increment) : HirOperation(Id, Origin);

/// <summary>
/// Iterates collection storage without copying it. Arrays and slices advance
/// an index; structural iteration creates the selected iterator once, calls
/// MoveNext before Current, and evaluates Current only on a successful step.
/// Each iteration introduces a detached value or selected reference visible
/// only in the body. Continue returns to the appropriate next step.
/// </summary>
internal sealed record HirForeach(HirOperationId Id, HirOrigin Origin, HirRegionId LoopScope, HirForeachPlan Selection,
	HirOperationId Collection, HirLocalId Item, HirRegion Body) : HirOperation(Id, Origin)
{
	/// <summary>
	/// Hidden loop-lifetime storage initialized by GetEnumerator exactly once.
	/// It is not a source-visible local or a per-iteration item.
	/// </summary>
	internal HirLocalId? Iterator { get; init; }

	/// <summary>
	/// The iterator owner must be cleaned up on leaving the loop, including
	/// outward control exits, but not on a continue of this loop.
	/// MIR supplies the actual cleanup edges using the captured storage shape.
	/// </summary>
	internal bool RequiresIteratorCleanup { get; init; }

	/// <summary>
	/// The collection operand is a borrowed view value rather than stored
	/// collection place. The view descriptor is materialized once before the
	/// loop and reused for every iteration.
	/// </summary>
	internal bool CollectionIsValue { get; init; }

	/// <summary>
	/// The collection operand is the immutable string source whose decoded
	/// character view is iterated sequentially. The view itself has no slice
	/// backing because UTF-8 scalars are decoded from variable-width bytes.
	/// </summary>
	internal bool CollectionIsStringChars { get; init; }
}

/// <summary>
/// A control exit names the enclosing region identity, never a source label.
/// Continue targets a loop body; the loop operation determines whether
/// its increment must execute before reevaluating the condition.
/// </summary>
internal sealed record HirJump(HirOperationId Id, HirOrigin Origin, HirRegionId Target, bool IsContinue) : HirOperation(Id, Origin);

/// <summary>
/// A declaration without an initializer introduces storage without a value.
/// Definite assignment is a downstream flow obligation, not a default value.
/// </summary>
internal sealed record HirDeclaration(HirOperationId Id, HirOrigin Origin, HirLocalId Local, HirOperationId? Initializer) : HirOperation(Id, Origin);

/// <summary>
/// Kind of unmanaged heap allocation performed by a heap declaration.
/// </summary>
internal enum HirHeapKind
{
	/// <summary>
	/// The declaration allocates one unmanaged object.
	/// </summary>
	Object,

	/// <summary>
	/// The declaration allocates uninitialized element storage for an array.
	/// </summary>
	Array
}

/// <summary>
/// The current unmanaged heap contract, not the future allocator API.
/// Object formation takes place in the allocation; array formation evaluates
/// the count once and allocates uninitialized element storage. Sizing uses
/// the target layout, with the existing unchecked allocation/failure policy.
/// A successful declaration registers the backing owner for lexical release.
/// </summary>
internal sealed record HirHeapDeclaration(HirOperationId Id, HirOrigin Origin, HirLocalId Local,
	HirHeapKind Kind, TypeIdentity AllocatedType, HirOperationId Operand,
	long ElementSize = 0, long ElementAlignment = 0, long AllocationStride = 0, string? LayoutProvenance = null) : HirOperation(Id, Origin);

/// <summary>
/// Returns an optional value from the enclosing callable.
/// </summary>
internal sealed record HirReturn(HirOperationId Id, HirOrigin Origin, HirOperationId? Value) : HirOperation(Id, Origin)
{
	/// <summary>
	/// The distinct heap owners whose allocation responsibilities leave
	/// this function with the returned reference or aggregate.
	/// </summary>
	internal ImmutableArray<HirLocalId> TransferredBackings { get; init; } = [];

	/// <summary>
	/// The source selected an exact disposition even when no backing
	/// leaves on this edge. An empty set is not missing escape evidence.
	/// </summary>
	internal bool HasExactBackingSelection { get; init; }
}

/// <summary>
/// A console formatting statement evaluates its value once and formats
/// the selected active payload. The context controls the newline, not a
/// synthesized string or a second source invocation.
/// </summary>
internal sealed record HirConsoleFormat(HirOperationId Id, HirOrigin Origin, HirOperationId Value,
	FormattingContextKind Context, HirFormattingPlan Selection) : HirOperation(Id, Origin);

/// <summary>
/// One segment of an ordered formatter write or string interpolation.
/// </summary>
internal abstract record HirFormatterSegment;

/// <summary>
/// A literal text segment written without evaluating a value.
/// </summary>
internal sealed record HirFormatterText(string Text) : HirFormatterSegment;

/// <summary>
/// A value segment formatted through its selected formatting plan.
/// </summary>
internal sealed record HirFormatterValue(HirOperationId Value, HirFormattingPlan Selection) : HirFormatterSegment;

/// <summary>
/// Writes directly to the selected lexical formatter. Resolve the receiver
/// once, then evaluate and write each segment in source order. No aggregate
/// load of the sink or intermediate interpolated string is implied.
/// </summary>
internal sealed record HirFormatterWrite(HirOperationId Id, HirOrigin Origin, HirLocalId Receiver,
	ImmutableArray<HirFormatterSegment> Segments) : HirOperation(Id, Origin);

/// <summary>
/// Evaluates one expression whose value is consumed only for its effects.
/// </summary>
internal sealed record HirExpressionStatement(HirOperationId Id, HirOrigin Origin, HirOperationId Value) : HirOperation(Id, Origin);

/// <summary>
/// Explicitly discards an evaluated value without creating a destination
/// or changing the selected result type. Owned results need a cleanup plan.
/// </summary>
internal sealed record HirDiscard(HirOperationId Id, HirOrigin Origin, HirOperationId Value) : HirOperation(Id, Origin);

/// <summary>
/// A body-local lexical region. Statement order is independent of postorder
/// storage; loop conditions are evaluated again on each iteration.
/// </summary>
internal sealed record HirRegion(HirRegionId Id, HirOrigin Origin, ImmutableArray<HirOperationId> Statements)
{
	/// <summary>
	/// Whole-local and heap backing owners registered by successful
	/// declarations, in reverse declaration order, followed by owned
	/// parameters on the root region. Exit elaboration destroys live
	/// values and releases live heap storage according to the declaration.
	/// </summary>
	internal ImmutableArray<HirLocalId> OwnedCleanup { get; init; } = [];
}

/// <summary>
/// Immutable binding product for a completely represented body. It establishes
/// selected semantics, not flow safety or permission to emit executable code.
/// Unsupported or erroneous bodies are not published as concrete HIR.
/// </summary>
internal sealed record HirBody(HirBodyRevision Revision, HirSignature Signature, ImmutableArray<HirLocal> Locals,
	HirRegion Root, ImmutableArray<HirOperation> Operations)
{
	/// <summary>
	/// Explicit publication identity allocated for this exact frozen body
	/// product. It is independent of the syntax declaration and display name.
	/// </summary>
	internal HirBodyInstanceId BodyInstanceId { get; init; } = new(new HirSnapshotRevision(new object()), -1);

	/// <summary>
	/// Exact resolution and substitution environment used to produce this body.
	/// </summary>
	internal HirEnvironmentId? EnvironmentId { get; init; }

	/// <summary>
	/// Frozen declaration environment summary retained for provenance checks.
	/// </summary>
	internal HirDeclarationEnvironment? DeclarationEnvironment { get; init; }

	/// <summary>
	/// Active structured generic substitution captured for this body product.
	/// </summary>
	internal GenericSubstitutionIdentity Substitution { get; init; } = GenericSubstitutionIdentity.Empty;

	/// <summary>
	/// Ordered signature parameter local identities at the body root.
	/// Captures and forwarding context slots remain marked parameter-like
	/// locals but are not source signature parameters.
	/// </summary>
	internal ImmutableArray<HirLocalId> Parameters { get; init; } = [];

	/// <summary>
	/// Frozen directed lexical ownership tree for all body scopes.
	/// </summary>
	internal ImmutableArray<HirScope> ScopeTree { get; init; } = [];

	/// <summary>
	/// Canonical source-to-operation index aligned with operation ordinals.
	/// </summary>
	internal ImmutableArray<HirSourceMapEntry> SourceMap { get; init; } = [];

	/// <summary>
	/// Publication status of this body product. Concrete bodies are always
	/// <see cref="HirBodyStatus.ValidConcrete"/>.
	/// </summary>
	internal HirBodyStatus Status { get; init; } = HirBodyStatus.Recovery;

	/// <summary>
	/// Non-executable diagnostics retained on a body product. Concrete bodies
	/// carry none; unavailable results retain their diagnostic list separately.
	/// </summary>
	internal ImmutableArray<HirRecoveryDiagnostic> DiagnosticReferences { get; init; } = [];

	/// <summary>
	/// Generated nested body requests retained by this body publication.
	/// </summary>
	internal ImmutableArray<HirGeneratedBodyRequest> GeneratedBodyRequests { get; init; } = [];

	/// <summary>
	/// Primary origin chain of this body product, projected from the root region.
	/// </summary>
	internal HirOrigin BodyOrigin
	{
		get => Root.Origin;
	}

	/// <summary>
	/// The written declaration extent that owns primary source origins in this
	/// body. Related origins for a default parameter or specialization demand
	/// may reference another source location in the same snapshot revision.
	/// </summary>
	internal HirWrittenOrigin? SourceExtent { get; init; }

	/// <summary>
	/// Native export entry contract selected from the registered callable.
	/// The source body retains its ordinary callable identity.
	/// </summary>
	internal HirNativeExport? NativeExport { get; init; }

	/// <summary>
	/// Frozen logical storage contracts for the finite aggregate domain.
	/// No mutable declaration or physical layout is retained in the body.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, HirStorageShape> StorageShapes { get; init; } =
		ImmutableDictionary<TypeIdentity, HirStorageShape>.Empty;

	/// <summary>
	/// Global storage contracts referenced by this body, not initializer
	/// expressions or backend linkage handles.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, HirGlobalStorage> GlobalStorage { get; init; } =
		ImmutableDictionary<TypeIdentity, HirGlobalStorage>.Empty;

	/// <summary>
	/// The synthetic receiver parameter of an instance body, if present.
	/// It is reference storage, not a copied owner value.
	/// </summary>
	internal HirLocalId? Receiver { get; init; }

	/// <summary>
	/// Generated closure bodies have environment bindings after their source
	/// parameters, but these are not additional source ABI arguments.
	/// </summary>
	internal HirOrigin? LambdaOrigin { get; init; }
	internal ImmutableArray<HirCaptureSlot> CaptureSlots { get; init; } = [];

	/// <summary>
	/// A generated forwarding body consumes the uniform delegate context.
	/// A bound method has one read-only reference slot after the source
	/// parameters; a free function ignores its null context.
	/// </summary>
	internal HirForwardingThunk? ForwardingThunk { get; init; }

	/// <summary>
	/// Body-wide permission comes from the checked callable modifier or
	/// attribute. Lexical unsafe regions are represented separately.
	/// </summary>
	internal bool AllowsUnsafe { get; init; }

	/// <summary>
	/// Native integer width from the selected target, not the compiler host.
	/// </summary>
	internal int NativeIntegerBits { get; init; }

	/// <summary>
	/// Constructor bodies write caller-owned storage and return void.
	/// A delegating body begins with the recorded initializer statement.
	/// </summary>
	internal TypeIdentity? ConstructorOwner { get; init; }

	/// <summary>
	/// Existing resource consumed by the registered destructor lifecycle entry.
	/// This does not establish cleanup scheduling or prove ownership at a call site.
	/// </summary>
	internal TypeIdentity? DestructorOwner { get; init; }
	internal HirOperationId? Delegation { get; init; }

	/// <summary>
	/// Canonical generic-kernel specialization key, including constraint
	/// evidence when part of that key. Ordinary bodies have no such key.
	/// </summary>
	internal TypeIdentity? Specialization { get; init; }

	/// <summary>
	/// Abstract storage origin of one body local. Parameters remain distinct
	/// from ordinary local storage even when their types and ordinals match.
	/// </summary>
	internal StorageId StorageIdentity(HirLocal local)
	{
		return local.IsParameter
			? StorageId.Parameter(local.Id, local.Type)
			: StorageId.Local(local.Id, local.Type);
	}

	/// <summary>
	/// Canonical root place of one body local, preserving exact local or
	/// parameter identity and its declared storage capability.
	/// </summary>
	internal PlaceKey PlaceOf(HirLocal local)
	{
		return local.IsParameter
			? PlaceKey.Parameter(local.Id, local.Type)
			: PlaceKey.Local(local.Id, local.Type);
	}

	/// <summary>
	/// Canonical root place of an internal global storage declaration.
	/// Global storage is never conflated with a same-typed local.
	/// </summary>
	internal PlaceKey GlobalPlace(TypeIdentity global, TypeIdentity type, bool isWritable = true)
	{
		var capability = isWritable
			? PlaceCapability.Read | PlaceCapability.Write | PlaceCapability.Borrow
			: PlaceCapability.Read | PlaceCapability.Borrow;

		return PlaceKey.Global(global, type, capability);
	}

	/// <summary>
	/// Builds the canonical member identity for a frozen storage shape.
	/// </summary>
	internal PlaceMemberId MemberIdentity(TypeIdentity owner, int ordinal)
	{
		return StorageShapes.GetValueOrDefault(owner)?.MemberIdentity(ordinal)
			?? new PlaceMemberId(owner, ordinal);
	}

	/// <summary>
	/// Returns the operation addressed by an id belonging to this body revision.
	/// </summary>
	/// <exception cref="ArgumentException">
	/// The id belongs to another revision or addresses an ordinal outside this body.
	/// </exception>
	internal HirOperation GetOperation(HirOperationId id)
	{
		if (!IsWithinBody(id))
		{
			throw new ArgumentException("Operation belongs to a different body revision or is outside the body.", nameof(id));
		}

		return Operations[id.Ordinal];

		// <summary>
		// Checks that the operation id belongs to this revision and an existing ordinal.
		// </summary>
		bool IsWithinBody(HirOperationId candidate)
		{
			if (!ReferenceEquals(candidate.Revision, Revision))
			{
				return false;
			}

			return candidate.Ordinal >= 0 && candidate.Ordinal < Operations.Length;
		}
	}
}
