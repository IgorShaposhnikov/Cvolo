using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Classifies values by how their storage is copied or transferred between locations.
/// </summary>
public enum CopyKind
{
	/// <summary>
	/// Classifies values copied bitwise without ownership transfer.
	/// </summary>
	TrivialCopy,

	/// <summary>
	/// Classifies copyable aggregates whose physical storage exceeds the small-copy threshold.
	/// </summary>
	LargeCopy,

	/// <summary>
	/// Classifies values transferred as owned resources instead of copied.
	/// </summary>
	ResourceMove,

	/// <summary>
	/// The required semantic or physical type facts are not available for a concrete copy classification.
	/// </summary>
	Unavailable
}

/// <summary>
/// Classifies existing copy families without deriving ownership from physical storage size.
/// </summary>
public sealed class ClassificationAnalyzer(BindingContext context)
{
	private const int LargeCopyThreshold = 16;

	/// <summary>
	/// Captures whether a type can be copied, requires a resource move, or has
	/// insufficient semantic facts.
	/// </summary>
	private enum CopyPermission
	{
		/// <summary>
		/// Allows the normal trivial or large copy classification based on layout.
		/// </summary>
		Copyable,

		/// <summary>
		/// Requires ownership transfer because the type manages a resource.
		/// </summary>
		ResourceMove,

		/// <summary>
		/// Indicates that the semantic facts needed for a copy decision are absent.
		/// </summary>
		Unavailable
	}

	/// <summary>
	/// Returns the copy classification for the current target and completed declaration shape.
	/// </summary>
	public CopyKind Classify(TypeSymbol type)
	{
		return Classify(type, out _);
	}

	/// <summary>
	/// Returns the selected physical size alongside the classification for size-classified copyable
	/// aggregates. A fixed-classification family or unavailable fact has no size result.
	/// </summary>
	public CopyKind Classify(TypeSymbol type, out long? physicalSize)
	{
		var shape = CapturePermission(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance));
		var permission = context.SemanticQueries.Get(_copyQuery, shape);
		var storage = permission == CopyPermission.Copyable
			&& type is (StructTypeSymbol or UnionTypeSymbol)
			? context.LayoutService.CaptureStorageQuery(type)
			: null;

		var classification = context.SemanticQueries.Get(
			_classificationQuery,
			new ClassificationKey(shape, storage));
		physicalSize = classification.PhysicalSize;

		return classification.Kind;
	}

	private static readonly QueryDefinition<ClassificationKey, ClassificationFact> _classificationQuery =
		new("copy.classification", EvaluateClassification, revisionIndependent: true);

	private sealed record ClassificationKey(PermissionShape Permission, TypeLayoutService.StorageQueryKey? Storage);

	private readonly record struct ClassificationFact(CopyKind Kind, long? PhysicalSize);

	/// <summary>
	/// Copy permission is independent of storage. Only copyable aggregate classifications
	/// require concrete physical layout; resource and dependent types do not demand it.
	/// </summary>
	private static ClassificationFact EvaluateClassification(QueryContext query, ClassificationKey key)
	{
		var permission = query.Require(_copyQuery, key.Permission);
		if (permission == CopyPermission.ResourceMove)
			return new ClassificationFact(CopyKind.ResourceMove, null);

		if (permission == CopyPermission.Unavailable)
			return new ClassificationFact(CopyKind.Unavailable, null);

		if (key.Storage is null)
			return new ClassificationFact(CopyKind.TrivialCopy, null);

		var layout = query.Require(TypeLayoutService.ConcreteStorage, key.Storage);
		if (layout is null)
			return new ClassificationFact(CopyKind.Unavailable, null);

		var size = layout.Value.Size;

		return new ClassificationFact(size <= LargeCopyThreshold ? CopyKind.TrivialCopy : CopyKind.LargeCopy, size);
	}

	/// <summary>
	/// Classifies a struct type through the same cached copy-classification query
	/// used by the general type entry point.
	/// </summary>
	public CopyKind ClassifyStruct(StructTypeSymbol structType)
	{
		return Classify(structType);
	}

	/// <summary>
	/// Classifies a union type through the same cached copy-classification query
	/// used by the general type entry point.
	/// </summary>
	public CopyKind ClassifyUnion(UnionTypeSymbol unionType)
	{
		return Classify(unionType);
	}

	/// <summary>
	/// Answers the existing move-only ownership question without demanding a layout.
	/// </summary>
	public bool IsResourceMove(TypeSymbol type)
	{
		var shape = CapturePermission(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance));
		var permission = context.SemanticQueries.Get(_copyQuery, shape);

		return permission == CopyPermission.ResourceMove;
	}

	private static readonly QueryDefinition<PermissionShape, CopyPermission> _copyQuery =
		new("copy.permission", EvaluatePermission, revisionIndependent: true);

	/// <summary>
	/// Captures ownership facts without reading physical layout. Destructor presence is
	/// checked at the binding boundary, including the absence of a registered destructor.
	/// </summary>
	private PermissionShape CapturePermission(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type.Identity.IsDependent || type.OpenApplication is not null || type.Equals(TypeSymbol.Null))
			return new LeafPermission(CopyPermission.Unavailable);

		if (type.GetType() == typeof(TypeSymbol) && type.Identity.Primitive == PrimitiveKind.None)
			return new LeafPermission(CopyPermission.Unavailable);

		if (type is not (StructTypeSymbol or UnionTypeSymbol))
			return new LeafPermission(CopyPermission.Copyable);

		var isNewlyActive = active.Add(type);
		if (!isNewlyActive)
			return new LeafPermission(CopyPermission.Unavailable);

		try
		{
			if (type is StructTypeSymbol structure)
			{
				if (context.Destructors.ContainsKey(structure.Identity))
					return new LeafPermission(CopyPermission.ResourceMove);

				if (!structure.IsLayoutComplete)
					return new LeafPermission(CopyPermission.Unavailable);

				return CaptureFields(structure.Fields.Select(field => field.Type), active);
			}

			var union = (UnionTypeSymbol)type;
			if (!union.IsLayoutComplete)
				return new LeafPermission(CopyPermission.Unavailable);

			var fieldTypes = union.Fields
				.Where(field => !field.IsVoidVariant)
				.Select(field => field.Type);

			return CaptureFields(fieldTypes, active);
		}
		finally
		{
			active.Remove(type);
		}
	}

	/// <summary>
	/// Prepends field permissions in reverse order so the resulting chain preserves
	/// declaration order when evaluated from the outside in.
	/// </summary>
	private PermissionShape CaptureFields(IEnumerable<TypeSymbol> fields, HashSet<TypeSymbol> active)
	{
		PermissionShape permission = new LeafPermission(CopyPermission.Copyable);

		foreach (var field in fields.Reverse())
		{
			var child = field is PointerTypeSymbol
				? new LeafPermission(CopyPermission.ResourceMove)
				: CapturePermission(field, active);
			permission = new FieldPermission(child, permission);
		}

		return permission;
	}

	/// <summary>
	/// Evaluates field permissions from the outside in, keeping the first resource
	/// move while degrading copyable storage to unavailable when any field is unknown.
	/// </summary>
	private static CopyPermission EvaluatePermission(QueryContext query, PermissionShape shape)
	{
		var permission = CopyPermission.Copyable;

		while (shape is FieldPermission field)
		{
			var child = query.Require(_copyQuery, field.Child);
			if (child == CopyPermission.ResourceMove)
				return child;

			if (child == CopyPermission.Unavailable)
			{
				permission = child;
			}

			shape = field.Next;
		}

		var leaf = ((LeafPermission)shape).Value;

		return leaf == CopyPermission.Copyable ? permission : leaf;
	}

	private abstract record PermissionShape;

	private sealed record LeafPermission(CopyPermission Value) : PermissionShape;

	private sealed record FieldPermission(PermissionShape Child, PermissionShape Next) : PermissionShape;

	/// <summary>
	/// Preserves the existing language-level union value-passing limit. This historical
	/// payload-based metric is intentionally distinct from physical layout and from the
	/// D01 copy-classification metric; oversized union argument and return diagnostics
	/// must not treat it as an authoritative layout size.
	/// </summary>
	public int CalculateValuePassingSize(TypeSymbol type)
	{
		return type switch
		{
			StructTypeSymbol structure => structure.Fields.Sum(field => CalculateValuePassingSize(field.Type)),
			UnionTypeSymbol union => CalculateUnionValuePassingSize(union),
			EnumTypeSymbol enumeration => CalculateValuePassingSize(enumeration.StorageType),
			ArrayTypeSymbol array => CalculateValuePassingSize(array.ElementType) * array.Size,
			SliceTypeSymbol => 16,
			PointerTypeSymbol => 8,
			DelegateTypeSymbol delegateType => delegateType.IsNative
				? 8
				: DelegateTypeSymbol.SafeDelegateWordCount * 8,
			_ => HistoricalPrimitiveValuePassingSize(type)
		};
	}

	/// <summary>
	/// Computes the historical union value-passing contribution, preferring the
	/// NPO word count and otherwise the largest non-void payload plus its tag.
	/// </summary>
	private int CalculateUnionValuePassingSize(UnionTypeSymbol union)
	{
		if (union.IsNpoEligible)
			return 8;

		var payloadSizes = union.Fields
			.Where(field => !field.IsVoidVariant)
			.Select(field => CalculateValuePassingSize(field.Type))
			.DefaultIfEmpty(0);

		return 1 + payloadSizes.Max();
	}

	/// <summary>
	/// Returns the historical fixed width contribution for primitive leaves in the union
	/// value-passing limit. These values are deliberately independent of the selected
	/// target and are not used for layout, ABI, ownership, or copy classification.
	/// </summary>
	private static int HistoricalPrimitiveValuePassingSize(TypeSymbol type)
	{
		return type.Identity.Primitive switch
		{
			PrimitiveKind.Bool or PrimitiveKind.SByte or PrimitiveKind.Byte or PrimitiveKind.Char or PrimitiveKind.NChar => 1,
			PrimitiveKind.Short or PrimitiveKind.UShort => 2,
			PrimitiveKind.Int or PrimitiveKind.UInt or PrimitiveKind.Float => 4,
			PrimitiveKind.Long or PrimitiveKind.ULong or PrimitiveKind.NInt or PrimitiveKind.NUInt or PrimitiveKind.Double or PrimitiveKind.String => 8,
			_ => 0,
		};
	}
}
