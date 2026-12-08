using System.Runtime.CompilerServices;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Layout;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Natural object layout of a semantic type: the complete object size (including
/// internal and trailing padding) and the required storage alignment.
/// </summary>
public readonly record struct TypeLayout(long Size, long Alignment);

/// <summary>
/// Availability of a physical layout in the current binding snapshot.
/// Dependent types require substitution; invalid types cannot supply concrete storage.
/// </summary>
public enum TypeLayoutStatus
{
	Concrete,
	Dependent,
	Invalid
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
	{
		Target = target;
	}

	public TargetContext Target { get; }
	private int PointerSize => Target.PointerBytes;
	private int PointerAlignment => Target.PointerAlignment;
	private readonly Dictionary<(PackageDeclarationKey? Declaration, string? LocalName), StructLayoutPlan> _importedPlans = [];
	private readonly ConditionalWeakTable<StructTypeSymbol, PlanCacheEntry> _planCache = new();

	private sealed class PlanCacheEntry(
		StructLayoutPlan plan,
		int generation,
		IReadOnlyList<(StructTypeSymbol Symbol, int Generation)> dependencies)
	{
		public StructLayoutPlan Plan { get; } = plan;
		public int Generation { get; } = generation;
		public IReadOnlyList<(StructTypeSymbol Symbol, int Generation)> Dependencies { get; } = dependencies;

		public bool IsValid(StructTypeSymbol symbol)
		{
			if (!symbol.IsLayoutComplete || Generation != symbol.LayoutGeneration)
				return false;
			foreach (var (dependency, generation) in Dependencies)
			{
				if (!dependency.IsLayoutComplete || dependency.LayoutGeneration != generation)
					return false;
			}
			return true;
		}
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
		_planCache.Clear();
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

	public bool TryGetImportedPlan(string typeName, out StructLayoutPlan plan)
	{
		return _importedPlans.TryGetValue(ImportedPlanKey(null, typeName), out plan!);
	}

	/// <summary>
	/// The authoritative physical plan for one concrete struct. Imported plans are final: when
	/// one exists it is either compatible and returned verbatim, or the compilation fails. Locally
	/// computed plans are cached by symbol identity and invalidated when any by-value dependency
	/// changes generation.
	/// </summary>
	public StructLayoutPlan GetStructPlan(StructTypeSymbol type)
	{
		if (!Target.IsLayoutSupported || type.OpenApplication is not null)
			throw new InvalidOperationException($"No concrete struct plan is available for '{type.Name}'.");

		var plan = GetStructPlan(type, [type], out var isUnknown);
		if (isUnknown || !IsRepresentable(plan.Size, plan.Alignment))
		{
			throw new InvalidOperationException($"No concrete struct plan is available for '{type.Name}'.");
		}

		return plan;
	}

	/// <summary>
	/// Shares the existing generation-checked plan cache with layout inspection and copy classification.
	/// Recovery plans for unresolved shapes are never cached as completed physical facts.
	/// </summary>
	private StructLayoutPlan GetStructPlan(StructTypeSymbol type, HashSet<TypeSymbol> active, out bool isUnknown)
	{
		isUnknown = !type.IsLayoutComplete;

		// Imported representations are final and must pass the producer compatibility check.
		var key = type.Identity.DeclarationKey is { } declaration ? (declaration, (string?)null) : ImportedPlanKey(null, type.Name);
		if (_importedPlans.TryGetValue(key, out var imported))
		{
			RequireImportedPlanMatches(imported, type, active);
			return imported;
		}

		if (type.RequiresProducerLayout && !isUnknown)
		{
			throw new LayoutPlanConflictException(type.Name, "the verified producer layout is missing; rebuild the package");
		}

		if (!isUnknown && _planCache.TryGetValue(type, out var cached) && cached.IsValid(type))
			return cached.Plan;

		var plan = ComputeStructPlan(type, active, out isUnknown);
		if (!isUnknown && TryCollectPlanDependencies(type, out var dependencies))
		{
			_planCache.Remove(type);
			_planCache.Add(type, new PlanCacheEntry(plan, type.LayoutGeneration, dependencies));
		}

		return plan;
	}

	/// <summary>
	/// Selects the existing physical layout policy while tracking unresolved inline members.
	/// </summary>
	private StructLayoutPlan ComputeStructPlan(StructTypeSymbol type, HashSet<TypeSymbol> active, out bool isUnknown)
	{
		isUnknown = !type.IsLayoutComplete;
		active.Add(type);

		try
		{
			var storageFields = type.StorageFields;
			var ordered = new List<(StructFieldSymbol Field, Node Layout, int DeclarationIndex)>(storageFields.Count);
			for (var index = 0; index < storageFields.Count; index++)
			{
				var field = storageFields[index];
				var layout = Compute(field.Type, active);
				isUnknown |= layout.IsUnknown;
				ordered.Add((field, layout, index));
			}

			var baseline = BuildDraft(ordered);
			var sequential = type.IsCanonicalFormatter || type.IsSequentialLayout || ordered.Count == 0;
			if (sequential)
				return baseline.Materialize(type, this, StructLayoutPolicy.Sequential);

			// Eligibility: every field must have a fully known size/alignment. Opaque or recursive
			// fields cannot be reordered because there is no proven-safe physical representation.
			if (ordered.Any(entry => entry.Layout.IsUnknown || entry.Layout.Size <= 0 || entry.Layout.Alignment <= 0))
				return baseline.Materialize(type, this, StructLayoutPolicy.Sequential);

			var candidateOrder = ordered
				.OrderByDescending(entry => entry.Layout.Alignment)
				.ThenBy(entry => entry.DeclarationIndex)
				.ToArray();
			var candidate = BuildDraft(candidateOrder);

			// Reordering is an implementation detail: only a strict size win is worth the churn.
			// Exactly one final plan is materialized, so one SHA-256 digest is computed per struct.
			return (candidate.Size < baseline.Size ? candidate : baseline)
				.Materialize(type, this, candidate.Size < baseline.Size ? StructLayoutPolicy.Optimized : StructLayoutPolicy.Sequential);
		}
		finally
		{
			active.Remove(type);
		}
	}

	private void RequireImportedPlanMatches(StructLayoutPlan plan, StructTypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (string.Equals(plan.TargetDisplay, TargetDisplay, StringComparison.Ordinal) && plan.PointerBytes == PointerSize && ImportedPlanMatches(plan, type, active))
			return;

		throw new LayoutPlanConflictException(
			type.Name,
			"the imported producer layout does not describe this declaration under the current target",
			plan.Fingerprint,
			plan.Fingerprint);
	}

	private bool ImportedPlanMatches(StructLayoutPlan plan, StructTypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (!string.Equals(plan.TypeName, type.Name, StringComparison.Ordinal))
			return false;
		if (!Enum.IsDefined(plan.Policy))
			return false;
		if ((type.IsCanonicalFormatter || type.IsSequentialLayout) && plan.Policy != StructLayoutPolicy.Sequential)
			return false;
		if (plan.Fields.Count != type.StorageFields.Count)
			return false;

		var declarationIndices = new HashSet<int>();
		var physicalIndices = new HashSet<int>();
		foreach (var field in plan.Fields)
		{
			if (field.DeclarationIndex < 0 || field.DeclarationIndex >= type.StorageFields.Count || !declarationIndices.Add(field.DeclarationIndex))
				return false;
			if (field.PhysicalIndex < 0 || field.PhysicalIndex >= plan.Fields.Count || !physicalIndices.Add(field.PhysicalIndex))
				return false;
			if (!string.Equals(field.Name, type.StorageFields[field.DeclarationIndex].Name, StringComparison.Ordinal))
				return false;
			if (!string.Equals(field.TypeDisplay, type.StorageFields[field.DeclarationIndex].Type.Name, StringComparison.Ordinal))
			{
				return false;
			}

			var layout = Compute(type.StorageFields[field.DeclarationIndex].Type, active);
			if (layout.IsUnknown || field.Size != layout.Size || field.Alignment != layout.Alignment)
			{
				return false;
			}
		}

		return declarationIndices.Count == type.StorageFields.Count && physicalIndices.Count == plan.Fields.Count;
	}

	private static bool TryCollectPlanDependencies(StructTypeSymbol type, out IReadOnlyList<(StructTypeSymbol Symbol, int Generation)> dependencies)
	{
		var active = new HashSet<StructTypeSymbol>(ReferenceEqualityComparer.Instance);
		var collected = new List<(StructTypeSymbol Symbol, int Generation)>();
		if (!CollectPlanDependencies(type, active, collected))
		{
			dependencies = [];
			return false;
		}

		dependencies = collected;
		return true;
	}

	private static bool CollectPlanDependencies(
		StructTypeSymbol type,
		HashSet<StructTypeSymbol> active,
		List<(StructTypeSymbol Symbol, int Generation)> collected)
	{
		if (!type.IsLayoutComplete || !active.Add(type))
			return false;

		foreach (var field in type.Fields)
		{
			if (!CollectPlanDependencies(field.Type, active, collected))
			{
				active.Remove(type);
				return false;
			}
		}

		if (type.EmbeddedType is not null && !CollectPlanDependencies(type.EmbeddedType, active, collected))
		{
			active.Remove(type);
			return false;
		}

		active.Remove(type);
		collected.Add((type, type.LayoutGeneration));
		return true;
	}

	private static bool CollectPlanDependencies(TypeSymbol type, HashSet<StructTypeSymbol> active, List<(StructTypeSymbol Symbol, int Generation)> collected)
	{
		return type switch
		{
			TypeParameterSymbol => false,
			StructTypeSymbol nested => CollectPlanDependencies(nested, active, collected),
			ArrayTypeSymbol array => CollectPlanDependencies(array.ElementType, active, collected),
			// Union placeholders can change their variants and storage representation. Until
			// they expose a layout generation, do not cache plans that contain them by value.
			UnionTypeSymbol => false,
			_ => true,
		};
	}

	private sealed record PlanDraft(
		IReadOnlyList<StructLayoutField> Fields,
		long Size,
		long Alignment,
		long PayloadSize,
		IReadOnlyList<TypeLayoutPaddingInfo> Padding)
	{
		public StructLayoutPlan Materialize(
			StructTypeSymbol type,
			TypeLayoutService service,
			StructLayoutPolicy policy) =>
			new(type.Name, service.TargetDisplay, service.PointerSize, policy, Fields, Size, Alignment, PayloadSize, Padding);
	}

	private static PlanDraft BuildDraft(IReadOnlyList<(StructFieldSymbol Field, Node Layout, int DeclarationIndex)> ordered)
	{
		long offset = 0;
		long alignment = 1;
		long payload = 0;
		var fields = new List<StructLayoutField>(ordered.Count);
		var padding = new List<TypeLayoutPaddingInfo>();

		for (var physical = 0; physical < ordered.Count; physical++)
		{
			var (field, layout, declarationIndex) = ordered[physical];
			var aligned = AlignUp(offset, layout.Alignment);

			if (aligned > offset)
			{
				padding.Add(new TypeLayoutPaddingInfo(offset, aligned - offset, TypeLayoutPaddingKind.Internal));
			}

			fields.Add(new StructLayoutField(field.Name, field.Type.Name, declarationIndex, physical, aligned, layout.Size, layout.Alignment));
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
		if (!TryComputeConcreteNode(type, out var node) || node.UnionPlan is not { } plan)
		{
			throw new InvalidOperationException($"No concrete union plan is available for '{type.Name}'.");
		}

		return plan;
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
	/// Distinguishes substitution-dependent layout from an invalid concrete representation.
	/// Uses the same physical computation as inspection and emission.
	/// </summary>
	public TypeLayoutResult QueryLayout(TypeSymbol type)
	{
		if (TryComputeConcreteNode(type, out var node))
			return new TypeLayoutResult(TypeLayoutStatus.Concrete, new TypeLayout(node.Size, node.Alignment));

		if (Target.IsLayoutSupported && (type.Identity.IsDependent || type.OpenApplication is not null))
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
			var computed = Compute(type, new HashSet<TypeSymbol>());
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
		if (type is ArrayTypeSymbol array && array.Size > 0)
		{
			var element = Compute(array.ElementType, new HashSet<TypeSymbol>());
			stride = node.Size / array.Size;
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
		if (memberPath.Count == 0 || !TryGetLayout(aggregate, out _))
			return null;

		long offset = 0;
		var current = aggregate;
		foreach (var member in memberPath)
		{
			switch (current)
			{
				case StructTypeSymbol structType:
					{
						var plan = GetStructPlan(structType);
						if (structType.FindField(member) is null || !plan.TryGetField(member, out var field))
							return null;

						offset = checked(offset + field.Offset);
						current = structType.Fields[field.DeclarationIndex].Type;
						break;
					}
				case UnionTypeSymbol unionType when unionType.IsUnsafe:
					{
						var field = unionType.FindField(member);
						if (field is null)
							return null;

						current = field.Type;
						break;
					}
				default:
					return null;
			}
		}

		return offset;
	}

	private Node Compute(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type is null || type.OpenApplication is not null)
			return Node.Unknown();

		if (!active.Add(type))
			return Node.Unknown();

		try
		{
			if (type.Equals(TypeSymbol.String) || type is PointerTypeSymbol or RawPointerTypeSymbol)
				return Node.Opaque(AlignUp(PointerSize, PointerAlignment), PointerAlignment);

			if (type is SliceTypeSymbol)
			{
				var length = ScalarLayout('i', 32);
				var alignment = Math.Max(PointerAlignment, length.Alignment);
				var pointerStride = AlignUp(PointerSize, PointerAlignment);
				var offset = AlignUp(pointerStride, length.Alignment);
				return Node.Opaque(AlignUp(checked(offset + length.Size), alignment), alignment);
			}

			if (type is DelegateTypeSymbol delegateType)
			{
				var words = delegateType.IsNative ? 1 : DelegateTypeSymbol.SafeDelegateWordCount;
				return Node.Opaque(checked(words * AlignUp(PointerSize, PointerAlignment)), PointerAlignment);
			}

			if (type is EnumTypeSymbol enumType)
			{
				var storage = Compute(enumType.StorageType, active);
				return new Node(storage.Size, storage.Alignment, storage.Size, [], [], storage.IsUnknown);
			}

			if (type is ArrayTypeSymbol arrayType)
			{
				if (arrayType.Size < 0)
					return Node.Unknown();

				var element = Compute(arrayType.ElementType, active);
				return Node.Opaque(checked(element.Size * arrayType.Size), element.Alignment) with { IsUnknown = element.IsUnknown };
			}

			if (type is StructTypeSymbol structType)
			{
				var plan = GetStructPlan(structType, active, out var isUnknown);
				var members = plan.PhysicalFields
					.Select(field => new TypeLayoutMemberInfo(field.Name, field.TypeDisplay, field.Offset, field.Size, field.Alignment))
					.ToArray();
				return new Node(plan.Size, plan.Alignment, plan.PayloadSize, members, plan.Padding, isUnknown);
			}

			if (type is UnionTypeSymbol unionType)
			{
				if (!unionType.IsLayoutComplete)
					return Node.Unknown();

				if (unionType.IsNpoEligible)
				{
					var pointerExtent = AlignUp(PointerSize, PointerAlignment);
					return Node.Opaque(pointerExtent, PointerAlignment) with
					{
						UnionPlan = new UnionLayoutPlan(Target, UnionRepresentation.NullPointer, pointerExtent, PointerAlignment, pointerExtent, null, null)
					};
				}

				var isUnknown = false;
				long maxSize = 0;
				long maxAlignment = 1;
				TypeSymbol? alignmentCarrier = null;
				long payload = 0;
				var members = new List<TypeLayoutMemberInfo>();
				var padding = new List<TypeLayoutPaddingInfo>();

				foreach (var field in unionType.Fields)
				{
					if (field.IsVoidVariant)
						continue;

					var fieldLayout = Compute(field.Type, active);
					isUnknown |= fieldLayout.IsUnknown;
					members.Add(new TypeLayoutMemberInfo(field.Name, field.Type.Name, 0, fieldLayout.Size, fieldLayout.Alignment));
					maxSize = Math.Max(maxSize, fieldLayout.Size);
					if (fieldLayout.Alignment > maxAlignment)
					{
						maxAlignment = fieldLayout.Alignment;
						alignmentCarrier = field.Type;
					}
				}

				if (unionType.IsUnsafe)
				{
					// Every variant starts at offset zero, so the only unused bytes are the tail
					// of the largest variant.
					payload = maxSize;
					var size = AlignUp(maxSize, maxAlignment);
					if (size > payload)
						padding.Add(new TypeLayoutPaddingInfo(payload, size - payload, TypeLayoutPaddingKind.Tail));

					return new Node(size, maxAlignment, payload, members, padding, isUnknown, new UnionLayoutPlan(Target, UnionRepresentation.Raw, size, maxAlignment, maxSize, null, alignmentCarrier));
				}

				// The overlapping payload starts at offset zero, and the discriminator
				// immediately follows its largest variant. Round only the complete object
				// to its maximum alignment, preserving alignment across array elements.
				var tagOffset = maxSize;
				payload = checked(tagOffset + 1);
				var objectSize = AlignUp(payload, maxAlignment);

				if (objectSize > payload)
				{
					padding.Add(new TypeLayoutPaddingInfo(payload, objectSize - payload, TypeLayoutPaddingKind.Tail));
				}

				var safeMembers = new List<TypeLayoutMemberInfo>(members.Count + 1)
				{
					new("tag", "byte", tagOffset, 1, 1),
				};
				safeMembers.AddRange(members);

				return new Node(objectSize, maxAlignment, payload, safeMembers, padding, isUnknown, new UnionLayoutPlan(Target, UnionRepresentation.Tagged, objectSize, maxAlignment, maxSize, tagOffset, alignmentCarrier));
			}

			if (type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.UInt))
			{
				return ScalarLayout('i', 32);
			}

			if (type.Equals(TypeSymbol.Float))
			{
				return ScalarLayout('f', 32);
			}

			if (type.Equals(TypeSymbol.Long) || type.Equals(TypeSymbol.ULong))
			{
				return ScalarLayout('i', 64);
			}

			if (type.Equals(TypeSymbol.Double))
			{
				return ScalarLayout('f', 64);
			}
			if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt)) return ScalarLayout('i', PointerSize * 8);
			if (type.Equals(TypeSymbol.Short) || type.Equals(TypeSymbol.UShort))
			{
				return ScalarLayout('i', 16);
			}
			if (type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Byte) || type.Equals(TypeSymbol.Bool) || type.Equals(TypeSymbol.Char)) return Node.Opaque(1, 1);

			return Node.Unknown();
		}
		finally
		{
			active.Remove(type);
		}
	}

	/// <summary>
	/// Materializes scalar storage from the immutable target's ABI alignment facts.
	/// </summary>
	private Node ScalarLayout(char kind, int bits)
	{
		var alignment = Target.ScalarAlignment(kind, bits);
		return Node.Opaque(AlignUp(bits / 8, alignment), alignment);
	}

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
		UnionLayoutPlan? UnionPlan = null)
	{
		private static readonly IReadOnlyList<TypeLayoutMemberInfo> NoMembers = [];
		private static readonly IReadOnlyList<TypeLayoutPaddingInfo> NoPadding = [];

		/// <summary>
		/// A type whose bytes are not decomposed into source-visible members: a primitive, a
		/// pointer, a slice, a delegate, an unresolved template or a null type. All of its bytes
		/// count as payload because there is no member boundary that introduces padding.
		/// </summary>
		public static Node Opaque(long size, long alignment) => new(size, alignment, size, NoMembers, NoPadding);

		/// <summary>A null, recursive or otherwise unresolvable type: no proven layout for reordering.</summary>
		public static Node Unknown()
		{
			return new(4, 4, 4, NoMembers, NoPadding, true);
		}
	}
}
