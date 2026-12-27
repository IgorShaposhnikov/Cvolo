using System.Collections.Immutable;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Layout;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Natural object layout of a semantic type: the complete object size (including
/// internal and trailing padding) and the required storage alignment.
/// </summary>
public readonly record struct TypeLayout(long Size, long Alignment, long? StoreSize = null, long? AllocationStride = null)
{
	/// <summary>
	/// Physical store size used by LLVM stores when it differs from the
	/// allocation stride. By default it is the shared object size.
	/// </summary>
	public long LLVMStoreSize => StoreSize ?? Size;

	/// <summary>
	/// Authoritative ABI allocation stride for one element or object.
	/// </summary>
	public long AuthoritativeAllocationStride => AllocationStride ?? Size;
}

/// <summary>
/// Result classification for allocation byte-size computation before any
/// provider call or narrowing into a target-sized value.
/// </summary>
public enum AllocationLayoutStatus
{
	Valid,
	NegativeCount,
	CountOutOfRange,
	UnavailableLayout,
	InvalidAlignment,
	Overflow
}

/// <summary>
/// Authoritative allocation facts derived from one element layout and a
/// logical count. Byte length is allocation stride times count, never a
/// member-size sum or store-size shortcut.
/// </summary>
public readonly record struct AllocationLayoutFacts(
	long ElementSize,
	long StoreSize,
	long AllocationStride,
	long Alignment,
	long Count,
	long ByteLength,
	bool IsZeroByte);

/// <summary>
/// Availability of a physical layout in the current binding snapshot.
/// Dependent types require substitution, invalid types cannot supply concrete storage, and
/// unsupported targets have no verified representation rather than a host fallback.
/// </summary>
public enum TypeLayoutStatus
{
	Concrete,
	Dependent,
	Invalid,
	Unsupported
}

/// <summary>
/// A layout query never publishes a size for an unavailable representation.
/// An empty concrete object is distinct from either unavailable state.
/// </summary>
public readonly record struct TypeLayoutResult(TypeLayoutStatus Status, TypeLayout? Layout);

/// <summary>Where a padding region sits inside a laid-out aggregate.</summary>
public enum TypeLayoutPaddingKind
{
	/// <summary>Alignment padding introduced before a stored member.</summary>
	Internal,

	/// <summary>Padding after the last stored member, up to the aggregate's rounded-up size.</summary>
	Tail,
}

/// <summary>One stored member of a laid-out aggregate.</summary>
public readonly record struct TypeLayoutMemberInfo(
	string Name,
	string TypeDisplay,
	long Offset,
	long Size,
	long Alignment);

/// <summary>One contiguous run of padding inside a laid-out aggregate.</summary>
public readonly record struct TypeLayoutPaddingInfo(long Offset, long Size, TypeLayoutPaddingKind Kind);

/// <summary>
/// The complete, target-aware natural object layout of a concrete type. This is the single
/// authoritative description of storage layout: it is the same computation behind
/// <c>sizeof</c>, <c>alignof</c>, <c>offsetof</c> and LLVM emission, exposed with the member and
/// padding detail that editors and tooling present. Nothing downstream re-derives sizes,
/// alignments, offsets or padding.
/// </summary>
public sealed record TypeLayoutInspection(
	string TypeDisplay,
	string TargetDisplay,
	long Size,
	long Alignment,
	long PayloadSize,
	long PaddingSize,
	long? Stride,
	long? ElementCount,
	long? ElementSize,
	long? ElementAlignment,
	IReadOnlyList<TypeLayoutMemberInfo> Members,
	IReadOnlyList<TypeLayoutPaddingInfo> Padding);

/// <summary>
/// The shared, target-aware semantic layout service. It owns the natural object-layout
/// rules used by <c>sizeof</c>, <c>alignof</c>, <c>offsetof</c> and by LLVM emission,
/// well before codegen. Layout is parameterized by the active native pointer width so it
/// never assumes the host process width implicitly.
/// </summary>
public sealed class TypeLayoutService
{
	/// <summary>
	/// Creates a standalone explicit-width inspection service. Binding snapshots use the
	/// production constructor that accepts their resolved target context.
	/// </summary>
	public TypeLayoutService(int nativePointerBytes, string? targetDisplay = null, string? nativeDataLayout = null)
		: this(TargetContext.CreateLayoutProbe(targetDisplay, nativePointerBytes, nativeDataLayout))
	{
	}

	public TypeLayoutService(TargetContext target)
		: this(target, CompilationInputDomain.CreateTargetSnapshot(target))
	{
	}

	internal TypeLayoutService(TargetContext target, QuerySnapshot queries)
	{
		Target = target;
		_queries = queries;
	}

	public TargetContext Target { get; }
	private int PointerSize => Target.PointerBytes;
	private int PointerAlignment => Target.PointerAlignment;
	private readonly Dictionary<(PackageDeclarationKey? Declaration, string? LocalName), StructLayoutPlan> _importedPlans = [];
	private readonly Dictionary<(PackageDeclarationKey? Declaration, string? LocalName), UnionLayoutPlan> _importedUnionPlans = [];
	private readonly QuerySnapshot _queries;
	private static readonly QueryDefinition<LayoutShape, Node> PhysicalLayout = new("layout", EvaluateLayout, revisionIndependent: true);

	/// <summary>
	/// Captures the physical dependency of a copyable aggregate without computing its layout.
	/// Representability is target-specific even when the underlying storage shape is identical.
	/// </summary>
	internal StorageQueryKey CaptureStorageQuery(TypeSymbol type)
	{
		try
		{
			return new StorageQueryKey(Target.IsLayoutSupported ? CaptureShape(type, new HashSet<TypeSymbol>()) : new UnknownShape(), PointerSize);
		}
		catch (OverflowException)
		{
			return new StorageQueryKey(new UnknownShape(), PointerSize);
		}
	}

	internal static readonly QueryDefinition<StorageQueryKey, TypeLayout?> ConcreteStorage = new("layout.concrete", EvaluateConcreteStorage, revisionIndependent: true);

	internal sealed record StorageQueryKey(LayoutShape Shape, int PointerBytes);

	private static TypeLayout? EvaluateConcreteStorage(QueryContext context, StorageQueryKey key)
	{
		try
		{
			var node = context.Require(PhysicalLayout, key.Shape);
			if (node.IsUnknown || node.Size < 0 || node.Alignment <= 0 || (key.PointerBytes == 4 && node.Size > uint.MaxValue))
				return null;

			return new TypeLayout(node.Size, node.Alignment);
		}
		catch (OverflowException)
		{
			return null;
		}
	}


	internal QuerySnapshot SemanticQueries => _queries;
	internal QueryStatistics QueryStatistics => _queries.Statistics;

	/// <summary>
	/// Returns the direct dependencies of the current physical shape, without demanding
	/// a new result or exposing a mutable symbol as a query key.
	/// </summary>
	internal IReadOnlyList<QueryDependency> InspectLayoutDependencies(TypeSymbol type)
	{
		return _queries.InspectDependencies(PhysicalLayout, CaptureShape(type, new HashSet<TypeSymbol>()));
	}

	/// <summary>
	/// The identity of the compilation target this service computes layout for. Layout results
	/// carry it so a consumer can tell which target a number belongs to; a target change replaces
	/// the service and therefore invalidates every prior result.
	/// </summary>
	public string TargetDisplay => Target.Triple;

	/// <summary>
	/// Width of the native word for this immutable layout service instance.
	/// </summary>
	public int PointerBytes => PointerSize;

	/// <summary>
	/// Registers a producer-authored plan for a type imported from a precompiled package. The
	/// consumer never recomputes an imported ABI representation differently from its producer:
	/// once identity and target agree, the persisted plan becomes authoritative for this type.
	/// </summary>
	public void RegisterImportedPlan(StructLayoutPlan plan, PackageModuleKey? module = null)
	{
		ArgumentNullException.ThrowIfNull(plan);
		plan.ValidateSelf();

		if (!Target.IsLayoutSupported || !string.Equals(plan.TargetDisplay, TargetDisplay, StringComparison.Ordinal) || plan.PointerBytes != PointerSize)
		{
			throw new LayoutPlanConflictException(
				plan.TypeName,
				$"plan targets '{plan.TargetDisplay}' with {plan.PointerBytes}-byte pointers; this compilation targets '{TargetDisplay}' with {PointerSize}-byte pointers",
				newFingerprint: plan.Fingerprint);
		}

		var key = ImportedPlanKey(module, plan.TypeName);
		if (_importedPlans.TryGetValue(key, out var existing))
		{
			if (!SamePlan(existing, plan))
			{
				throw new LayoutPlanConflictException(
					plan.TypeName,
					"two different producer layouts were registered for the same type",
					existing.Fingerprint,
					plan.Fingerprint);
			}

			return;
		}

		_importedPlans.Add(key, plan);
	}

	public void RegisterImportedUnionPlan(UnionLayoutPlan plan, PackageModuleKey? module = null)
	{
		ArgumentNullException.ThrowIfNull(plan);
		plan.ValidateSelf();
		if (!Target.IsLayoutSupported || !string.Equals(plan.Target.Triple, TargetDisplay, StringComparison.Ordinal) || plan.Target.PointerBytes != PointerSize)
		{
			throw new LayoutPlanConflictException(plan.ImportedName ?? "union", $"union plan targets '{plan.Target.Triple}' with {plan.Target.PointerBytes}-byte pointers; this compilation targets '{TargetDisplay}' with {PointerSize}-byte pointers", newFingerprint: plan.Fingerprint);
		}

		var name = string.IsNullOrWhiteSpace(plan.ImportedName) ? throw new InvalidOperationException("Imported union plan has no persisted type name.") : plan.ImportedName;

		var key = ImportedUnionPlanKey(module, name);
		if (_importedUnionPlans.TryGetValue(key, out var existing))
		{
			if (!string.Equals(existing.CanonicalIdentity, plan.CanonicalIdentity, StringComparison.Ordinal) || !string.Equals(existing.Fingerprint, plan.Fingerprint, StringComparison.Ordinal))
				throw new LayoutPlanConflictException(name, "two different producer union layouts were registered for the same type", existing.Fingerprint, plan.Fingerprint);
			return;
		}

		_importedUnionPlans.Add(key, plan);
	}

	private static (PackageDeclarationKey? Declaration, string? LocalName) ImportedUnionPlanKey(PackageModuleKey? module, string name)
	{
		if (module is null)
			return (null, name);
		return (new PackageDeclarationKey(module, NominalDeclarationKind.Union, name), null);
	}

	private static bool SamePlan(StructLayoutPlan left, StructLayoutPlan right)
	{
		return string.Equals(left.CanonicalIdentity, right.CanonicalIdentity, StringComparison.Ordinal)
			&& string.Equals(left.Fingerprint, right.Fingerprint, StringComparison.Ordinal)
			&& left.TargetDisplay == right.TargetDisplay
			&& left.PointerBytes == right.PointerBytes
			&& left.Policy == right.Policy
			&& left.Size == right.Size
			&& left.Alignment == right.Alignment
			&& left.PayloadSize == right.PayloadSize
			&& left.Fields.SequenceEqual(right.Fields)
			&& left.Padding.SequenceEqual(right.Padding);
	}

	/// <summary>
	/// The producer key is supplied by the verified package graph, not by the name stored in
	/// another producer's plan. The unscoped form is retained for standalone layout fixtures;
	/// package declarations never consult it.
	/// </summary>
	private static (PackageDeclarationKey? Declaration, string? LocalName) ImportedPlanKey(PackageModuleKey? module, string name)
	{
		if (module is null)
			return (null, name);

		return (new PackageDeclarationKey(module, NominalDeclarationKind.Struct, name), null);
	}

	/// <summary>
	/// Captures the complete registered producer plans, including their scoped
	/// declaration keys. Used at the common binder input boundary before any
	/// semantic body demand; the mutable registration table never escapes.
	/// </summary>
	internal string CaptureImportedPlans()
	{
		return System.Text.Json.JsonSerializer.Serialize(CaptureImportedPlanFacts());
	}

	/// <summary>Captures one full serialized producer-plan fact per registered layout entry.</summary>
	internal ImmutableArray<string> CaptureImportedPlanFacts()
	{
		return _importedPlans
			.OrderBy(pair => pair.Key.Declaration?.Module.PackageId, StringComparer.Ordinal)
			.ThenBy(pair => pair.Key.Declaration?.Module.Version, StringComparer.Ordinal)
			.ThenBy(pair => pair.Key.Declaration?.QualifiedName, StringComparer.Ordinal)
			.ThenBy(pair => pair.Key.LocalName, StringComparer.Ordinal)
			.Select(pair => System.Text.Json.JsonSerializer.Serialize(new { pair.Key.Declaration, pair.Key.LocalName, Plan = pair.Value }))
			.ToImmutableArray();
	}

	public bool TryGetImportedPlan(string typeName, out StructLayoutPlan plan)
	{
		return _importedPlans.TryGetValue(ImportedPlanKey(null, typeName), out plan!);
	}

	/// <summary>
	/// Reports whether the verified producer supplied the authoritative layout
	/// plan for this exact package-scoped struct identity.
	/// </summary>
	internal bool HasImportedPlan(StructTypeSymbol type)
	{
		var key = type.Identity.DeclarationKey is { } declaration
			? (declaration, (string?)null)
			: ImportedPlanKey(null, type.Name);
		return _importedPlans.ContainsKey(key);
	}

	/// <summary>
	/// Returns the authoritative plan for the current completed storage shape.
	/// Imported plans remain final, and unresolved storage cannot publish a concrete plan.
	/// </summary>
	public StructLayoutPlan GetStructPlan(StructTypeSymbol type)
	{
		if (!Target.IsLayoutSupported || type.OpenApplication is not null)
			throw new InvalidOperationException($"No concrete struct plan is available for '{type.Name}'.");

		var node = Compute(type);
		if (node.IsUnknown || !IsRepresentable(node.Size, node.Alignment) || node.StructPlan is not { } plan)
		{
			throw new InvalidOperationException($"No concrete struct plan is available for '{type.Name}'.");
		}

		return plan;
	}

	/// <summary>
	/// Evaluates a complete struct plan from immutable storage facts. Only the layout query
	/// owns computed plans; there is no separate generation-based cache.
	/// </summary>
	private static Node EvaluateStruct(QueryContext context, StructShape shape)
	{
		if (shape.Imported is null && shape.RequiresProducerLayout && shape.IsComplete)
		{
			throw new LayoutPlanConflictException(shape.Name, "the verified producer layout is missing; rebuild the package");
		}

		var ordered = new List<(LayoutField Field, Node Layout)>(shape.Fields.Count);
		foreach (var field in shape.Fields.Items)
		{
			ordered.Add((field, context.Require(PhysicalLayout, field.Shape)));
		}

		if (shape.Imported is { } imported)
		{
			RequireImportedPlanMatches(imported, shape, ordered);
			return shape.IsComplete ? StructNode(imported) : Node.Unknown();
		}

		if (!shape.IsComplete || ordered.Any(entry => entry.Layout.IsUnknown))
			return Node.Unknown();

		var baseline = BuildDraft(ordered);
		var sequential = shape.Sequential || ordered.Count == 0;
		if (sequential || ordered.Any(entry => entry.Layout.Size <= 0 || entry.Layout.Alignment <= 0))
			return StructNode(baseline.Materialize(shape, StructLayoutPolicy.Sequential));

		var candidateOrder = ordered
			.OrderByDescending(entry => entry.Layout.Alignment)
			.ThenBy(entry => entry.Field.DeclarationIndex)
			.ToArray();
		var candidate = BuildDraft(candidateOrder);

		// Keep the established policy: optimize only for a strict reduction in object size.
		var plan = candidate.Size < baseline.Size
			? candidate.Materialize(shape, StructLayoutPolicy.Optimized)
			: baseline.Materialize(shape, StructLayoutPolicy.Sequential);

		return StructNode(plan);
	}

	private static Node StructNode(StructLayoutPlan plan)
	{
		var members = plan.PhysicalFields
			.Select(field => new TypeLayoutMemberInfo(field.Name, field.TypeDisplay, field.Offset, field.Size, field.Alignment))
			.ToArray();

		return new Node(plan.Size, plan.Alignment, plan.PayloadSize, Array.AsReadOnly(members), plan.Padding, StructPlan: plan);
	}

	/// <summary>
	/// A verified producer plan must describe the exact storage fields and target of the
	/// currently captured declaration. Reuse never authorizes a conflicting producer plan.
	/// </summary>
	private static void RequireImportedPlanMatches(StructLayoutPlan plan, StructShape shape, IReadOnlyList<(LayoutField Field, Node Layout)> ordered)
	{
		if (plan.TargetDisplay == shape.TargetDisplay && plan.PointerBytes == shape.PointerBytes && ImportedPlanMatches(plan, shape, ordered))
			return;

		throw new LayoutPlanConflictException(
			shape.Name,
			"the imported producer layout does not describe this declaration under the current target",
			plan.Fingerprint,
			plan.Fingerprint);
	}

	private static bool ImportedPlanMatches(StructLayoutPlan plan, StructShape shape, IReadOnlyList<(LayoutField Field, Node Layout)> ordered)
	{
		if (!string.Equals(plan.TypeName, shape.Name, StringComparison.Ordinal) || !Enum.IsDefined(plan.Policy))
			return false;

		if (shape.Sequential && plan.Policy != StructLayoutPolicy.Sequential)
			return false;

		if (plan.Fields.Count != ordered.Count)
			return false;

		var declarationIndices = new HashSet<int>();
		var physicalIndices = new HashSet<int>();
		foreach (var field in plan.Fields)
		{
			if (field.DeclarationIndex < 0 || field.DeclarationIndex >= ordered.Count || !declarationIndices.Add(field.DeclarationIndex))
				return false;

			if (field.PhysicalIndex < 0 || field.PhysicalIndex >= ordered.Count || !physicalIndices.Add(field.PhysicalIndex))
				return false;

			var (source, layout) = ordered[field.DeclarationIndex];
			if (!string.Equals(field.Name, source.Name, StringComparison.Ordinal) || !string.Equals(field.TypeDisplay, source.TypeDisplay, StringComparison.Ordinal))
				return false;

			if (field.CanonicalTypeKey is { } canonicalKey && !string.Equals(canonicalKey, source.CanonicalTypeKey, StringComparison.Ordinal))
			{
				return false;
			}

			if (layout.IsUnknown || field.Size != layout.Size || field.Alignment != layout.Alignment)
				return false;
		}

		return declarationIndices.Count == ordered.Count && physicalIndices.Count == ordered.Count;
	}

	private sealed record PlanDraft(
		IReadOnlyList<StructLayoutField> Fields,
		long Size,
		long Alignment,
		long PayloadSize,
		IReadOnlyList<TypeLayoutPaddingInfo> Padding)
	{
		public StructLayoutPlan Materialize(StructShape shape, StructLayoutPolicy policy)
		{
			return new StructLayoutPlan(shape.Name, shape.TargetDisplay, shape.PointerBytes, policy, Fields, Size, Alignment, PayloadSize, Padding);
		}
	}

	private static PlanDraft BuildDraft(IReadOnlyList<(LayoutField Field, Node Layout)> ordered)
	{
		long offset = 0;
		long alignment = 1;
		long payload = 0;
		var fields = new List<StructLayoutField>(ordered.Count);
		var padding = new List<TypeLayoutPaddingInfo>();

		for (var physical = 0; physical < ordered.Count; physical++)
		{
			var (field, layout) = ordered[physical];
			var aligned = AlignUp(offset, layout.Alignment);

			if (aligned > offset)
			{
				padding.Add(new TypeLayoutPaddingInfo(offset, aligned - offset, TypeLayoutPaddingKind.Internal));
			}

			fields.Add(new StructLayoutField(field.Name, field.TypeDisplay, field.DeclarationIndex, physical, aligned, layout.Size, layout.Alignment, field.CanonicalTypeKey));
			offset = checked(aligned + layout.Size);
			payload = checked(payload + layout.Size);
			alignment = Math.Max(alignment, layout.Alignment);
		}

		var size = AlignUp(offset, alignment);
		if (size > offset)
		{
			padding.Add(new TypeLayoutPaddingInfo(offset, size - offset, TypeLayoutPaddingKind.Tail));
		}

		return new PlanDraft(fields, size, alignment, payload, padding);
	}

	/// <summary>
	/// Exposes the union representation selected by the same computation as size and offsets.
	/// An unfinished or unrepresentable union cannot reach physical lowering.
	/// </summary>
	public UnionLayoutPlan GetUnionPlan(UnionTypeSymbol type)
	{
		if (!TryComputeConcreteNode(type, out var node) || node.UnionFacts is not { } facts)
		{
			throw new InvalidOperationException($"No concrete union plan is available for '{type.Name}'.");
		}

		var carrier = facts.AlignmentCarrierIndex is { } index ? type.Fields[index].Type : null;
		var unionKey = type.Identity.DeclarationKey is { } declaration
			? (declaration, (string?)null)
			: ImportedUnionPlanKey(null, type.Name);

		if (_importedUnionPlans.TryGetValue(unionKey, out var importedPlan))
		{
			return importedPlan with { Target = Target, AlignmentCarrier = carrier };
		}

		var planFields = type.Fields.Select((field, fieldIndex) => (field, fieldIndex))
			.Where(entry => !entry.field.IsVoidVariant)
			.Select(entry =>
			{
				var layout = GetLayout(entry.field.Type);
				return new UnionLayoutField(entry.field.Name, entry.field.Type.Name, entry.fieldIndex, layout.Size, layout.Alignment, CanonicalFieldTypeKey(entry.field.Type));
			})
			.ToArray();

		return new UnionLayoutPlan(Target, facts.Representation, node.Size, node.Alignment, facts.PayloadExtent, facts.TagOffset, carrier)
		{
			AlignmentCarrierIndex = facts.AlignmentCarrierIndex,
			Fields = planFields
		};
	}

	public TypeLayout GetLayout(TypeSymbol type)
	{
		if (!TryGetLayout(type, out var layout))
			throw new InvalidOperationException($"No concrete layout is available for '{type.Name}'.");

		return layout;
	}

	/// <summary>
	/// Obtains a concrete object layout from the same physical plans as the existing layout queries.
	/// Unresolved shapes, inline recursion and unrepresentable sizes do not produce a successful
	/// result. A genuinely empty object remains a successful zero-sized layout.
	/// </summary>
	public bool TryGetLayout(TypeSymbol type, out TypeLayout layout)
	{
		var result = QueryLayout(type);
		layout = result.Layout.GetValueOrDefault();
		return result.Status == TypeLayoutStatus.Concrete;
	}

	/// <summary>
	/// Computes checked allocation byte length from the shared element layout,
	/// its authoritative allocation stride and logical count. Negative and
	/// unrepresentable counts, invalid alignments and overflows are rejected
	/// before any provider call or emission.
	/// </summary>
	public bool TryComputeAllocationLayout(TypeSymbol elementType, long count,
		out AllocationLayoutFacts facts, out AllocationLayoutStatus status)
	{
		if (!TryGetLayout(elementType, out var layout))
		{
			facts = default;
			status = AllocationLayoutStatus.UnavailableLayout;
			return false;
		}

		return TryComputeAllocationLayout(layout, count, out facts, out status);
	}

	/// <summary>
	/// Computes allocation facts from an already resolved shared element layout
	/// while keeping the target pointer width as the byte-length ceiling.
	/// </summary>
	public bool TryComputeAllocationLayout(TypeLayout elementLayout, long count,
		out AllocationLayoutFacts facts, out AllocationLayoutStatus status)
	{
		facts = default;
		if (count < 0)
		{
			status = AllocationLayoutStatus.NegativeCount;
			return false;
		}

		if (count > int.MaxValue)
		{
			status = AllocationLayoutStatus.CountOutOfRange;
			return false;
		}

		if (elementLayout.Size < 0 || elementLayout.Alignment <= 0
			|| !IsPowerOfTwo(elementLayout.Alignment) || elementLayout.Alignment > MaxSupportedAlignment)
		{
			status = AllocationLayoutStatus.InvalidAlignment;
			return false;
		}

		var stride = elementLayout.AuthoritativeAllocationStride;
		if (stride < elementLayout.Size || stride < 0)
		{
			status = AllocationLayoutStatus.UnavailableLayout;
			return false;
		}

		if (elementLayout.Size == 0 && stride != 0
			|| elementLayout.Size > 0 && (stride == 0 || stride % elementLayout.Alignment != 0))
		{
			status = AllocationLayoutStatus.UnavailableLayout;
			return false;
		}

		long byteLength;
		try
		{
			byteLength = checked(stride * count);
		}
		catch (OverflowException)
		{
			status = AllocationLayoutStatus.Overflow;
			return false;
		}

		var maxTargetSize = PointerSize == 4 ? uint.MaxValue : long.MaxValue;
		if (byteLength < 0 || byteLength > maxTargetSize)
		{
			status = AllocationLayoutStatus.Overflow;
			return false;
		}

		facts = new AllocationLayoutFacts(elementLayout.Size, elementLayout.LLVMStoreSize, stride,
			elementLayout.Alignment, count, byteLength, byteLength == 0);
		status = AllocationLayoutStatus.Valid;
		return true;
	}

	/// <summary>
	/// Reports whether the concrete physical extent can distinguish distinct
	/// logical values by address. Zero-sized aggregates never satisfy this,
	/// so size zero cannot justify disjointness or noalias conclusions.
	/// </summary>
	public bool ImpliesDisjointAddresses(TypeSymbol type)
	{
		return TryGetLayout(type, out var layout) && layout.Size > 0 && layout.Alignment > 0;
	}

	private const long MaxSupportedAlignment = 1L << 28;

	private static bool IsPowerOfTwo(long value)
	{
		return value > 0 && (value & (value - 1)) == 0;
	}

	/// <summary>
	/// Distinguishes an unsupported target, substitution-dependent layout and an invalid
	/// concrete representation. Uses the same physical computation as inspection and emission.
	/// </summary>
	public TypeLayoutResult QueryLayout(TypeSymbol type)
	{
		if (TryComputeConcreteNode(type, out var node))
			return new TypeLayoutResult(TypeLayoutStatus.Concrete, new TypeLayout(node.Size, node.Alignment));

		if (!Target.IsLayoutSupported)
			return new TypeLayoutResult(TypeLayoutStatus.Unsupported, null);

		if (type.Identity.IsDependent || type.OpenApplication is not null)
			return new TypeLayoutResult(TypeLayoutStatus.Dependent, null);

		return new TypeLayoutResult(TypeLayoutStatus.Invalid, null);
	}

	/// <summary>
	/// The compact, detailed and executable layout APIs share one availability check.
	/// Incomplete, cyclic or overflowing facts cannot escape as concrete storage sizes.
	/// </summary>
	private bool TryComputeConcreteNode(TypeSymbol type, out Node node)
	{
		node = default;
		if (!Target.IsLayoutSupported)
			return false;

		try
		{
			var computed = Compute(type);
			if (computed.IsUnknown || !IsRepresentable(computed.Size, computed.Alignment))
				return false;

			node = computed;
			return true;
		}
		catch (OverflowException)
		{
			return false;
		}
	}

	private bool IsRepresentable(long size, long alignment)
	{
		return size >= 0 && alignment > 0 && (PointerSize != 4 || size <= uint.MaxValue);
	}

	/// <summary>
	/// The full inspection of <paramref name="type"/>: the compact size/alignment facts plus the
	/// member offsets, member sizes, member alignments and padding regions they imply. The
	/// numeric facts are produced by the same computation as <see cref="GetLayout"/>, so the
	/// inspection can never disagree with <c>sizeof</c>/<c>alignof</c>/<c>offsetof</c> or codegen.
	/// </summary>
	public TypeLayoutInspection Inspect(TypeSymbol type)
	{
		if (!TryInspect(type, out var inspection))
			throw new InvalidOperationException($"No concrete layout is available for '{type.Name}'.");

		return inspection;
	}

	/// <summary>
	/// Returns detailed layout only when the same concrete fact is available to code generation.
	/// Tooling may omit unavailable layout without manufacturing size, padding or member offsets.
	/// </summary>
	public bool TryInspect(TypeSymbol type, out TypeLayoutInspection inspection)
	{
		inspection = null!;
		if (!TryComputeConcreteNode(type, out var node))
			return false;

		long? stride = null;
		long? elementSize = null;
		long? elementAlignment = null;

		// An array has no stored members of its own, so its element facts are reported separately:
		// the editor's detailed view shows element size/alignment next to the stride and the count
		// instead of pretending the first element is a member at offset zero.
		if (type is ArrayTypeSymbol array && array.Size > 0 && node.ElementLayout is { } element)
		{
			stride = element.AuthoritativeAllocationStride;
			elementSize = element.Size;
			elementAlignment = element.Alignment;
		}

		inspection = new TypeLayoutInspection(
			type?.Name ?? "void",
			TargetDisplay,
			node.Size,
			node.Alignment,
			node.PayloadSize,
			node.Size - node.PayloadSize,
			stride,
			type is ArrayTypeSymbol counted ? counted.Size : null,
			elementSize,
			elementAlignment,
			node.Members,
			node.Padding);
		return true;
	}

	/// <summary>
	/// Resolves the byte offset of a nested stored-member designator starting at
	/// <paramref name="aggregate"/>, or <c>null</c> when the path is not a valid stored layout.
	/// Each raw/unsafe union component contributes offset zero.
	/// </summary>
	public long? TryGetFieldOffset(TypeSymbol aggregate, IReadOnlyList<string> memberPath)
	{
		return TryGetFieldOffset(aggregate, memberPath, default);
	}

	/// <summary>
	/// Resolves the same field offset while honoring the constant request's cancellation.
	/// </summary>
	internal long? TryGetFieldOffset(TypeSymbol aggregate, IReadOnlyList<string> memberPath, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();
		if (memberPath.Count == 0)
			return null;

		var root = CaptureStorageQuery(aggregate);
		var steps = new List<OffsetStep>();
		var current = aggregate;
		var valid = true;

		foreach (var member in memberPath)
		{
			cancellation.ThrowIfCancellationRequested();
			switch (current)
			{
				case StructTypeSymbol structure when structure.FindField(member) is { } field:
					steps.Add(new OffsetStep(CaptureStorageQuery(structure).Shape, member));
					current = field.Type;
					break;
				case UnionTypeSymbol { IsUnsafe: true } union when union.FindField(member) is { } field:
					current = field.Type;
					break;
				default:
					valid = false;
					break;
			}

			if (!valid)
				break;
		}

		return _queries.Get(FieldOffset, new OffsetKey(root, new OffsetPath(steps), valid), cancellation);
	}

	private readonly record struct OffsetStep(LayoutShape Shape, string Member);

	private sealed class OffsetPath(IEnumerable<OffsetStep> steps) : IEquatable<OffsetPath>
	{
		private readonly OffsetStep[] _steps = steps.ToArray();

		public IEnumerable<OffsetStep> Steps => _steps;

		public bool Equals(OffsetPath? other)
		{
			return other is not null && _steps.SequenceEqual(other._steps);
		}

		public override bool Equals(object? obj)
		{
			return obj is OffsetPath other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var step in _steps)
				hash.Add(step);

			return hash.ToHashCode();
		}
	}

	private sealed record OffsetKey(StorageQueryKey Root, OffsetPath Path, bool Valid);

	/// <summary>
	/// Resolves offsets from the same physical plans consumed by layout and emission.
	/// The source-visible path is captured before evaluation; synthetic storage fields
	/// are not exposed and raw union projections contribute no additional offset.
	/// </summary>
	private static readonly QueryDefinition<OffsetKey, long?> FieldOffset = new("layout.offset", (query, key) =>
	{
		if (query.Require(ConcreteStorage, key.Root) is null || !key.Valid)
			return null;

		long offset = 0;
		foreach (var step in key.Path.Steps)
		{
			var layout = query.Require(PhysicalLayout, step.Shape);
			if (layout.StructPlan is not { } plan || !plan.TryGetField(step.Member, out var field))
				return null;

			if (field.Offset < 0 || offset > long.MaxValue - field.Offset)
				return null;

			offset += field.Offset;
		}

		return offset;
	}, revisionIndependent: true);

	/// <summary>
	/// Captures a value-only description at the mutable binding boundary. Inline recursion
	/// has no concrete storage; references do not demand their pointee's shape.
	/// No query callback reads the binding builder, symbol fields or ambient target state.
	/// </summary>
	private LayoutShape CaptureShape(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type is null || type.OpenApplication is not null || !active.Add(type))
			return new UnknownShape();

		try
		{
			if (type.Equals(TypeSymbol.String) || type is PointerTypeSymbol or RawPointerTypeSymbol)
				return new OpaqueShape(AlignUp(PointerSize, PointerAlignment), PointerAlignment);

			if (type is SliceTypeSymbol)
			{
				var length = ScalarShape('i', 32);
				var alignment = Math.Max(PointerAlignment, length.Alignment);
				var pointerStride = AlignUp(PointerSize, PointerAlignment);
				var offset = AlignUp(pointerStride, length.Alignment);
				return new OpaqueShape(AlignUp(checked(offset + length.Size), alignment), alignment);
			}

			if (type is DelegateTypeSymbol delegateType)
			{
				var words = delegateType.IsNative ? 1 : DelegateTypeSymbol.SafeDelegateWordCount;
				return new OpaqueShape(checked(words * AlignUp(PointerSize, PointerAlignment)), PointerAlignment);
			}

			if (type is EnumTypeSymbol enumType)
				return new EnumShape(CaptureShape(enumType.StorageType, active));

			if (type is ArrayTypeSymbol array)
				return array.Size < 0 ? new UnknownShape() : new ArrayShape(array.Size, CaptureShape(array.ElementType, active));

			if (type is StructTypeSymbol structType)
			{
				var key = structType.Identity.DeclarationKey is { } declaration
					? (declaration, (string?)null)
					: ImportedPlanKey(null, structType.Name);
				_importedPlans.TryGetValue(key, out var imported);

				var fields = structType.StorageFields.Select((field, index) =>
					new LayoutField(field.Name, field.Type.Name, index, CanonicalFieldTypeKey(field.Type), CaptureShape(field.Type, active)));

				return new StructShape(structType.Name, TargetDisplay, PointerSize, structType.IsLayoutComplete,
					structType.IsSequentialLayout, structType.RequiresProducerLayout,
					structType.Identity.DeclarationKey, imported, new LayoutFields(fields));
			}

			if (type is UnionTypeSymbol union)
			{
				if (!union.IsLayoutComplete)
					return new UnknownShape();

				var unionKey = union.Identity.DeclarationKey is { } unionDeclaration
					? (unionDeclaration, (string?)null)
					: ImportedUnionPlanKey(null, union.Name);
				_importedUnionPlans.TryGetValue(unionKey, out var importedUnion);

				if (union.IsNpoEligible)
					return new NpoShape(AlignUp(PointerSize, PointerAlignment), PointerAlignment, importedUnion);

				var fields = union.Fields.Select((field, index) => (field, index))
					.Where(entry => !entry.field.IsVoidVariant)
					.Select(entry => new LayoutField(entry.field.Name, entry.field.Type.Name, entry.index, CanonicalFieldTypeKey(entry.field.Type), CaptureShape(entry.field.Type, active)));

				return new UnionShape(union.IsUnsafe, new LayoutFields(fields), importedUnion);
			}

			if (type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.UInt))
				return ScalarShape('i', 32);

			if (type.Equals(TypeSymbol.Float))
				return ScalarShape('f', 32);

			if (type.Equals(TypeSymbol.Long) || type.Equals(TypeSymbol.ULong))
				return ScalarShape('i', 64);

			if (type.Equals(TypeSymbol.Double))
				return ScalarShape('f', 64);

			if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt))
				return ScalarShape('i', PointerSize * 8);

			if (type.Equals(TypeSymbol.Short) || type.Equals(TypeSymbol.UShort))
				return ScalarShape('i', 16);

			if (type.Equals(TypeSymbol.Char))
				return ScalarShape('i', 32);

			if (type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Byte) || type.Equals(TypeSymbol.Bool) || type.Equals(TypeSymbol.NChar))
				return new OpaqueShape(1, 1);

			return new UnknownShape();
		}
		finally
		{
			active.Remove(type);
		}
	}

	private OpaqueShape ScalarShape(char kind, int bits)
	{
		var alignment = Target.ScalarAlignment(kind, bits);
		return new OpaqueShape(AlignUp(bits / 8, alignment), alignment);
	}

	/// <summary>
	/// Records a field type's semantic identity alongside its display spelling so imported
	/// plans cannot be reused by a distinct declaration or qualifier with equal display text.
	/// Producer types use durable external keys and universe declarations use their stable
	/// snapshot ordinal; manually detached fixture symbols remain display-validated only.
	/// </summary>
	private static string? CanonicalFieldTypeKey(TypeSymbol type)
	{
		if (type.Identity.TryGetExternalKey(out var key))
			return key;

		if (type.Identity.Universe is not null)
			return "local:" + type.Identity.ToDebugString();

		return null;
	}

	private Node Compute(TypeSymbol type)
	{
		var shape = CaptureShape(type, new HashSet<TypeSymbol>());
		return _queries.Get(PhysicalLayout, shape);
	}

	/// <summary>
	/// Evaluates only captured physical facts. Nested storage reads use Require so cache hits
	/// and ancestor reuse record the same dependency edges as fresh computations.
	/// </summary>
	private static Node EvaluateLayout(QueryContext context, LayoutShape shape)
	{
		switch (shape)
		{
			case OpaqueShape opaque:
				return Node.Opaque(opaque.Size, opaque.Alignment);
			case NpoShape npo:
				if (npo.Imported is { } importedNpo)
				{
					if (importedNpo.Representation != UnionRepresentation.NullPointer)
						return Node.Unknown();

					return Node.Opaque(importedNpo.Size, importedNpo.Alignment) with
					{
						UnionFacts = new UnionLayoutFacts(importedNpo.Representation, importedNpo.PayloadExtent, importedNpo.TagOffset, importedNpo.AlignmentCarrierIndex)
					};
				}
				return Node.Opaque(npo.Size, npo.Alignment) with
				{
					UnionFacts = new UnionLayoutFacts(UnionRepresentation.NullPointer, npo.Size, null, null)
				};
			case EnumShape enumeration:
				{
					var storage = context.Require(PhysicalLayout, enumeration.Storage);
					return storage.IsUnknown ? Node.Unknown() : Node.Opaque(storage.Size, storage.Alignment);
				}
			case ArrayShape array:
				{
					var element = context.Require(PhysicalLayout, array.Element);
					if (element.IsUnknown)
						return Node.Unknown();

					return Node.Opaque(checked(element.Size * array.Count), element.Alignment) with
					{
						ElementLayout = new TypeLayout(element.Size, element.Alignment)
					};
				}
			case StructShape structure:
				return EvaluateStruct(context, structure);
			case UnionShape union:
				return EvaluateUnion(context, union);
			default:
				return Node.Unknown();
		}
	}

	private static Node EvaluateUnion(QueryContext context, UnionShape shape)
	{
		if (shape.Imported is { } imported)
		{
			var expected = shape.Fields.Items.ToArray();
			if (imported.Representation != (shape.IsUnsafe ? UnionRepresentation.Raw : UnionRepresentation.Tagged)
				|| imported.Fields is null || imported.Fields.Count != expected.Length)
				return Node.Unknown();

			var importedMembers = new List<TypeLayoutMemberInfo>(expected.Length + 1);
			for (var index = 0; index < expected.Length; index++)
			{
				var field = imported.Fields[index];
				if (field.Name != expected[index].Name || field.TypeDisplay != expected[index].TypeDisplay || field.DeclarationIndex != expected[index].DeclarationIndex)
				{
					return Node.Unknown();
				}

				if (field.CanonicalTypeKey is { } canonicalKey
					&& !string.Equals(canonicalKey, expected[index].CanonicalTypeKey, StringComparison.Ordinal))
				{
					return Node.Unknown();
				}

				importedMembers.Add(new TypeLayoutMemberInfo(field.Name, field.TypeDisplay, 0, field.Size, field.Alignment));
			}

			var importedPayloadSize = imported.Representation == UnionRepresentation.Tagged ? checked(imported.PayloadExtent + 1) : imported.PayloadExtent;
			var importedPadding = new List<TypeLayoutPaddingInfo>();

			if (imported.Size > importedPayloadSize)
			{
				importedPadding.Add(new TypeLayoutPaddingInfo(importedPayloadSize, imported.Size - importedPayloadSize, TypeLayoutPaddingKind.Tail));
			}

			if (imported.Representation == UnionRepresentation.Tagged)
			{
				importedMembers.Insert(0, new TypeLayoutMemberInfo("tag", "byte", imported.PayloadExtent, 1, 1));
			}

			var importedFacts = new UnionLayoutFacts(imported.Representation, imported.PayloadExtent, imported.TagOffset, imported.AlignmentCarrierIndex);
			return new Node(imported.Size, imported.Alignment, importedPayloadSize, importedMembers.AsReadOnly(), importedPadding.AsReadOnly(), UnionFacts: importedFacts);
		}

		long maxSize = 0;
		long maxAlignment = 1;
		int? alignmentCarrier = null;
		var isUnknown = false;
		var members = new List<TypeLayoutMemberInfo>();
		foreach (var field in shape.Fields.Items)
		{
			var layout = context.Require(PhysicalLayout, field.Shape);
			isUnknown |= layout.IsUnknown;
			members.Add(new TypeLayoutMemberInfo(field.Name, field.TypeDisplay, 0, layout.Size, layout.Alignment));
			maxSize = Math.Max(maxSize, layout.Size);
			if (layout.Alignment > maxAlignment)
			{
				maxAlignment = layout.Alignment;
				alignmentCarrier = field.DeclarationIndex;
			}
		}

		if (isUnknown)
			return Node.Unknown();

		var padding = new List<TypeLayoutPaddingInfo>();
		if (shape.IsUnsafe)
		{
			var size = AlignUp(maxSize, maxAlignment);
			if (size > maxSize)
			{
				padding.Add(new TypeLayoutPaddingInfo(maxSize, size - maxSize, TypeLayoutPaddingKind.Tail));
			}

			var facts = new UnionLayoutFacts(UnionRepresentation.Raw, maxSize, null, alignmentCarrier);
			return new Node(size, maxAlignment, maxSize, members.AsReadOnly(), padding.AsReadOnly(), UnionFacts: facts);
		}

		// The discriminator immediately follows the largest payload, then the entire object
		// is rounded to its maximum alignment.
		var tagOffset = maxSize;
		var payload = checked(tagOffset + 1);
		var objectSize = AlignUp(payload, maxAlignment);
		if (objectSize > payload)
		{
			padding.Add(new TypeLayoutPaddingInfo(payload, objectSize - payload, TypeLayoutPaddingKind.Tail));
		}

		members.Insert(0, new TypeLayoutMemberInfo("tag", "byte", tagOffset, 1, 1));
		var taggedFacts = new UnionLayoutFacts(UnionRepresentation.Tagged, maxSize, tagOffset, alignmentCarrier);
		return new Node(objectSize, maxAlignment, payload, members.AsReadOnly(), padding.AsReadOnly(), UnionFacts: taggedFacts);
	}

	/// <summary>
	/// Physical shapes have structural equality and contain no universe-local handles.
	/// They describe a computation, not nominal type identity. Imported plan identity is
	/// retained separately, so independent producers are never substituted for one another.
	/// </summary>
	internal abstract record LayoutShape;
	private sealed record UnknownShape : LayoutShape;
	private sealed record OpaqueShape(long Size, long Alignment) : LayoutShape;
	private sealed record NpoShape(long Size, long Alignment, UnionLayoutPlan? Imported = null) : LayoutShape;
	private sealed record EnumShape(LayoutShape Storage) : LayoutShape;
	private sealed record ArrayShape(int Count, LayoutShape Element) : LayoutShape;
	private sealed record StructShape(string Name, string TargetDisplay, int PointerBytes, bool IsComplete,
		bool Sequential, bool RequiresProducerLayout, PackageDeclarationKey? Producer, StructLayoutPlan? Imported, LayoutFields Fields) : LayoutShape;
	private sealed record UnionShape(bool IsUnsafe, LayoutFields Fields, UnionLayoutPlan? Imported = null) : LayoutShape;
	private readonly record struct LayoutField(string Name, string TypeDisplay, int DeclarationIndex, string? CanonicalTypeKey, LayoutShape Shape);

	/// <summary>
	/// Ordered immutable field shapes compare complete values rather than collection identity
	/// or a fingerprint. A hash collision is resolved by comparing every field.
	/// </summary>
	private sealed class LayoutFields : IEquatable<LayoutFields>
	{
		private readonly LayoutField[] _items;
		private readonly int _hashCode;

		public LayoutFields(IEnumerable<LayoutField> fields)
		{
			_items = fields.ToArray();
			var hash = new HashCode();
			foreach (var field in _items)
			{
				hash.Add(field);
			}

			_hashCode = hash.ToHashCode();
		}

		public int Count => _items.Length;
		public IEnumerable<LayoutField> Items => _items;

		public bool Equals(LayoutFields? other)
		{
			return ReferenceEquals(this, other) || (other is not null && _hashCode == other._hashCode && _items.SequenceEqual(other._items));
		}

		public override bool Equals(object? obj)
		{
			return obj is LayoutFields other && Equals(other);
		}

		public override int GetHashCode()
		{
			return _hashCode;
		}
	}

	/// <summary>
	/// Stores the carrier's declaration index, not a symbol from the producer revision.
	/// GetUnionPlan reattaches the current target and variant symbol at the consumer boundary.
	/// </summary>
	private sealed record UnionLayoutFacts(UnionRepresentation Representation, long PayloadExtent, long? TagOffset, int? AlignmentCarrierIndex);

	private static long AlignUp(long value, long alignment)
	{
		var divisor = Math.Max(1, alignment);
		var remainder = value % divisor;
		return remainder == 0 ? value : checked(value + (divisor - remainder));
	}

	/// <summary>
	/// The one internal layout result. <see cref="Size"/> and <see cref="Alignment"/> are the
	/// numbers every consumer of layout agrees on; the remaining members describe where those
	/// bytes come from so the same computation can answer "what is at this offset" without a
	/// second, divergent calculation.
	/// </summary>
	private readonly record struct Node(
		long Size,
		long Alignment,
		long PayloadSize,
		IReadOnlyList<TypeLayoutMemberInfo> Members,
		IReadOnlyList<TypeLayoutPaddingInfo> Padding,
		bool IsUnknown = false,
		StructLayoutPlan? StructPlan = null,
		UnionLayoutFacts? UnionFacts = null,
		TypeLayout? ElementLayout = null)
	{
		private static readonly IReadOnlyList<TypeLayoutMemberInfo> NoMembers = [];
		private static readonly IReadOnlyList<TypeLayoutPaddingInfo> NoPadding = [];

		/// <summary>
		/// A type whose bytes are not decomposed into source-visible members: a primitive, a
		/// pointer, a slice, a delegate, an unresolved template or a null type. All of its bytes
		/// count as payload because there is no member boundary that introduces padding.
		/// </summary>
		public static Node Opaque(long size, long alignment) => new(size, alignment, size, NoMembers, NoPadding);

		/// <summary>
		/// An unavailable shape has no concrete plan and cannot escape as successful storage.
		/// </summary>
		public static Node Unknown()
		{
			return new Node(0, 1, 0, NoMembers, NoPadding, true);
		}
	}
}
