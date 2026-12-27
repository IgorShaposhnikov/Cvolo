using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Passes;

public enum CopyKind
{
	TrivialCopy,
	LargeCopy,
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

	private enum CopyPermission
	{
		Copyable,
		ResourceMove,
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
		var permission = context.SemanticQueries.Get(CopyQuery, shape);
		var storage = permission == CopyPermission.Copyable && type is (StructTypeSymbol or UnionTypeSymbol)
			? context.LayoutService.CaptureStorageQuery(type)
			: null;

		var result = context.SemanticQueries.Get(ClassificationQuery, new ClassificationKey(shape, storage));
		physicalSize = result.PhysicalSize;
		return result.Kind;
	}

	private static readonly QueryDefinition<ClassificationKey, ClassificationFact> ClassificationQuery = new("copy.classification", EvaluateClassification, revisionIndependent: true);

	private sealed record ClassificationKey(PermissionShape Permission, TypeLayoutService.StorageQueryKey? Storage);
	private readonly record struct ClassificationFact(CopyKind Kind, long? PhysicalSize);

	/// <summary>
	/// Copy permission is independent of storage. Only copyable aggregate classifications
	/// require concrete physical layout; resource and dependent types do not demand it.
	/// </summary>
	private static ClassificationFact EvaluateClassification(QueryContext query, ClassificationKey key)
	{
		var permission = query.Require(CopyQuery, key.Permission);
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

	public CopyKind ClassifyStruct(StructTypeSymbol structType)
	{
		return Classify(structType);
	}

	public CopyKind ClassifyUnion(UnionTypeSymbol unionType)
	{
		return Classify(unionType);
	}

	/// <summary>
	/// Answers the existing move-only ownership question without demanding a layout.
	/// </summary>
	public bool IsResourceMove(TypeSymbol type)
	{
		return context.SemanticQueries.Get(CopyQuery, CapturePermission(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance))) == CopyPermission.ResourceMove;
	}

	private static readonly QueryDefinition<PermissionShape, CopyPermission> CopyQuery = new("copy.permission", EvaluatePermission, revisionIndependent: true);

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

		if (!active.Add(type))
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

			return CaptureFields(union.Fields.Where(field => !field.IsVoidVariant).Select(field => field.Type), active);
		}
		finally
		{
			active.Remove(type);
		}
	}

	private PermissionShape CaptureFields(IEnumerable<TypeSymbol> fields, HashSet<TypeSymbol> active)
	{
		PermissionShape result = new LeafPermission(CopyPermission.Copyable);
		foreach (var field in fields.Reverse())
		{
			var child = field is PointerTypeSymbol
				? new LeafPermission(CopyPermission.ResourceMove)
				: CapturePermission(field, active);
			result = new FieldPermission(child, result);
		}

		return result;
	}

	private static CopyPermission EvaluatePermission(QueryContext query, PermissionShape shape)
	{
		var permission = CopyPermission.Copyable;
		while (shape is FieldPermission field)
		{
			var child = query.Require(CopyQuery, field.Child);
			if (child == CopyPermission.ResourceMove)
				return child;

			if (child == CopyPermission.Unavailable)
				permission = child;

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
			StructTypeSymbol s => s.Fields.Sum(f => CalculateValuePassingSize(f.Type)),
			UnionTypeSymbol u => u.IsNpoEligible
				? 8
				: 1 + u.Fields.Where(f => !f.IsVoidVariant).Select(f => CalculateValuePassingSize(f.Type)).DefaultIfEmpty(0).Max(),
			EnumTypeSymbol e => CalculateValuePassingSize(e.StorageType),
			ArrayTypeSymbol a => CalculateValuePassingSize(a.ElementType) * a.Size,
			SliceTypeSymbol => 16,
			PointerTypeSymbol => 8,
			DelegateTypeSymbol d => d.IsNative ? 8 : DelegateTypeSymbol.SafeDelegateWordCount * 8,
			_ => HistoricalPrimitiveValuePassingSize(type)
		};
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
