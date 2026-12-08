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
		physicalSize = null;
		var permission = QueryCopyPermission(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance));
		if (permission == CopyPermission.ResourceMove)
			return CopyKind.ResourceMove;

		if (permission == CopyPermission.Unavailable)
			return CopyKind.Unavailable;

		// Existing non-aggregate families (including safe/native delegate handles) retain
		// their fixed classification; the size threshold applies only to structs and unions.
		if (type is not (StructTypeSymbol or UnionTypeSymbol))
			return CopyKind.TrivialCopy;

		if (!context.LayoutService.TryGetLayout(type, out var layout))
			return CopyKind.Unavailable;

		physicalSize = layout.Size;
		return layout.Size <= LargeCopyThreshold ? CopyKind.TrivialCopy : CopyKind.LargeCopy;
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
		return QueryCopyPermission(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance)) == CopyPermission.ResourceMove;
	}

	/// <summary>
	/// Traverses only the by-value edges covered by the existing copy policy. A reference member
	/// and a declared destructor keep their existing move-only classification regardless of size.
	/// The active set detects recursion within the current declaration graph, not semantic equality.
	/// </summary>
	private CopyPermission QueryCopyPermission(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type.Identity.IsDependent || type.OpenApplication is not null || type.Equals(TypeSymbol.Null))
			return CopyPermission.Unavailable;

		if (type.GetType() == typeof(TypeSymbol) && type.Identity.Primitive == PrimitiveKind.None)
			return CopyPermission.Unavailable;

		if (type is not (StructTypeSymbol or UnionTypeSymbol))
			return CopyPermission.Copyable;

		if (!active.Add(type))
			return CopyPermission.Unavailable;

		try
		{
			var permission = CopyPermission.Copyable;
			if (type is StructTypeSymbol structType)
			{
				if (context.Destructors.ContainsKey(structType.Identity))
					return CopyPermission.ResourceMove;

				if (!structType.IsLayoutComplete)
					return CopyPermission.Unavailable;

				foreach (var field in structType.Fields)
				{
					var fieldPermission = QueryFieldPermission(field.Type, active);
					if (fieldPermission == CopyPermission.ResourceMove)
						return CopyPermission.ResourceMove;

					if (fieldPermission == CopyPermission.Unavailable)
					{
						permission = CopyPermission.Unavailable;
					}
				}
			}
			else if (type is UnionTypeSymbol unionType)
			{
				if (!unionType.IsLayoutComplete)
					return CopyPermission.Unavailable;

				foreach (var field in unionType.Fields)
				{
					if (field.IsVoidVariant)
						continue;

					var fieldPermission = QueryFieldPermission(field.Type, active);
					if (fieldPermission == CopyPermission.ResourceMove)
						return CopyPermission.ResourceMove;

					if (fieldPermission == CopyPermission.Unavailable)
					{
						permission = CopyPermission.Unavailable;
					}
				}
			}

			return permission;
		}
		finally
		{
			active.Remove(type);
		}
	}

	private CopyPermission QueryFieldPermission(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type is PointerTypeSymbol)
			return CopyPermission.ResourceMove;

		return QueryCopyPermission(type, active);
	}

	/// <summary>
	/// Preserves the existing language-level union value-passing limit. This historical
	/// payload-based metric is not a physical layout or the D01 copy-classification metric.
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
			_ => TypeSymbol.PrimitiveByteSize(type)
		};
	}
}
