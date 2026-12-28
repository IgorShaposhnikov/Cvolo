using System.Security.Cryptography;
using System.Text;
using Cvolo.Core.Layout;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Which authoritative layout policy produced a struct plan.
/// </summary>
public enum StructLayoutPolicy
{
	/// <summary>
	/// Preserves source declaration order with natural alignment (also selected by [SequentialLayout]).
	/// </summary>
	Sequential,

	/// <summary>
	/// Uses a stable decreasing-alignment sort, kept only when it strictly reduces size.
	/// </summary>
	Optimized,
}

/// <summary>
/// One source-visible field in an authoritative struct plan. <see cref="DeclarationIndex"/> is the
/// stable semantic identity; <see cref="PhysicalIndex"/> and <see cref="Offset"/> are physical facts
/// that may differ after optimization. <see cref="CanonicalTypeKey"/> distinguishes field types
/// whose display spellings match; it is excluded from the persisted revision-1 fingerprint.
/// </summary>
public readonly record struct StructLayoutField(
	string Name,
	string TypeDisplay,
	int DeclarationIndex,
	int PhysicalIndex,
	long Offset,
	long Size,
	long Alignment,
	string? CanonicalTypeKey = null);

/// <summary>
/// The authoritative physical layout of one concrete struct on one target. This is the single
/// object every consumer (sizeof/offsetof, LLVM type bodies and GEPs, TBAA, debug info, tooling
/// and package validation) reads. It is computed once by <see cref="TypeLayoutService"/>; nothing
/// downstream re-derives field order or offsets.
/// </summary>
public sealed class StructLayoutPlan
{
	/// <summary>
	/// Creates an authoritative struct plan with fields normalized into declaration and physical
	/// order and computes the fingerprint unless the producer supplied one.
	/// </summary>
	public StructLayoutPlan(
		string typeName,
		string targetDisplay,
		int pointerBytes,
		StructLayoutPolicy policy,
		IReadOnlyList<StructLayoutField> fields,
		long size,
		long alignment,
		long payloadSize,
		IReadOnlyList<TypeLayoutPaddingInfo> padding,
		string? fingerprint = null,
		string? canonicalIdentity = null)
	{
		TypeName = typeName;
		TargetDisplay = targetDisplay;
		PointerBytes = pointerBytes;
		Policy = policy;
		var declarationOrderedFields = fields
			.OrderBy(field => field.DeclarationIndex)
			.ToArray();
		var physicalOrderedFields = fields
			.OrderBy(field => field.PhysicalIndex)
			.ToArray();
		Fields = Array.AsReadOnly(declarationOrderedFields);
		PhysicalFields = Array.AsReadOnly(physicalOrderedFields);
		Size = size;
		Alignment = alignment;
		PayloadSize = payloadSize;
		Padding = Array.AsReadOnly(padding.ToArray());
		CanonicalIdentity = canonicalIdentity;
		Fingerprint = fingerprint ?? ComputeFingerprint(
			typeName,
			targetDisplay,
			pointerBytes,
			policy,
			PhysicalFields,
			size,
			alignment,
			payloadSize,
			Padding);
	}

	public string TypeName { get; }

	public string TargetDisplay { get; }

	public int PointerBytes { get; }

	public StructLayoutPolicy Policy { get; }

	/// <summary>
	/// Fields in source declaration order (semantic order).
	/// </summary>
	public IReadOnlyList<StructLayoutField> Fields { get; }

	/// <summary>
	/// Fields in physical order, suitable for LLVM struct body construction and GEP indices.
	/// </summary>
	public IReadOnlyList<StructLayoutField> PhysicalFields { get; }

	public long Size { get; }

	public long Alignment { get; }

	public long PayloadSize { get; }

	public long PaddingSize => Size - PayloadSize;

	public IReadOnlyList<TypeLayoutPaddingInfo> Padding { get; }

	/// <summary>
	/// Stable identity of the complete plan, including its target and layout revision.
	/// </summary>
	public string Fingerprint { get; }

	/// <summary>
	/// Optional producer-side canonical declaration shape. It is carried for conflict detection and
	/// deliberately excluded from the revision-1 fingerprint so existing digests stay stable.
	/// </summary>
	public string? CanonicalIdentity { get; }

	/// <summary>
	/// Resolves a source-named field from the declaration-ordered field list.
	/// </summary>
	public StructLayoutField Field(string name)
	{
		foreach (var field in Fields)
		{
			if (string.Equals(field.Name, name, StringComparison.Ordinal))
				return field;
		}

		throw new KeyNotFoundException($"Field '{name}' not found in struct layout '{TypeName}'.");
	}

	/// <summary>
	/// Looks up a source-named field without throwing when the name is absent.
	/// </summary>
	public bool TryGetField(string name, out StructLayoutField field)
	{
		foreach (var candidate in Fields)
		{
			if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
			{
				field = candidate;

				return true;
			}
		}

		field = default;

		return false;
	}

	/// <summary>
	/// Resolves the physical position of a field selected by its source name.
	/// </summary>
	public int PhysicalIndex(string name)
	{
		return Field(name).PhysicalIndex;
	}

	/// <summary>
	/// Resolves the byte offset of a field selected by its source name.
	/// </summary>
	public long Offset(string name)
	{
		return Field(name).Offset;
	}

	/// <summary>
	/// Resolves the field stored at a physical index, rejecting indices outside the layout.
	/// </summary>
	public StructLayoutField FieldAtPhysicalIndex(int physicalIndex)
	{
		foreach (var field in PhysicalFields)
		{
			if (field.PhysicalIndex == physicalIndex)
				return field;
		}

		throw new IndexOutOfRangeException($"Physical field index {physicalIndex} is outside struct layout '{TypeName}'.");
	}

	/// <summary>
	/// Verifies that every stored byte fact is internally consistent and that the fingerprint
	/// really describes those facts. Used before an imported plan becomes authoritative.
	/// </summary>
	public void ValidateSelf()
	{
		if (string.IsNullOrWhiteSpace(TypeName))
			throw Invalid("missing type name");

		if (string.IsNullOrWhiteSpace(TargetDisplay))
			throw Invalid("missing target triple");

		if (PointerBytes <= 0)
			throw Invalid("invalid pointer width");

		if (!Enum.IsDefined(Policy))
			throw Invalid($"unknown layout policy '{Policy}'");

		if (Alignment <= 0 || !IsPowerOfTwo(Alignment))
			throw Invalid($"invalid size {Size}/alignment {Alignment}");

		if (Size < 0 || Size % Alignment != 0)
			throw Invalid($"invalid size {Size}/alignment {Alignment}");

		if (string.IsNullOrWhiteSpace(Fingerprint))
			throw Invalid("missing layout fingerprint");

		if (Fields.Count != PhysicalFields.Count)
			throw Invalid("field counts disagree");

		var declarationIndices = new HashSet<int>();
		var physicalIndices = new HashSet<int>();
		var names = new HashSet<string>(StringComparer.Ordinal);
		long payload = 0;

		foreach (var field in Fields)
		{
			if (string.IsNullOrWhiteSpace(field.Name))
				throw Invalid($"duplicate or empty field name '{field.Name}'");

			if (!names.Add(field.Name))
				throw Invalid($"duplicate or empty field name '{field.Name}'");

			if (field.DeclarationIndex < 0 || field.DeclarationIndex >= Fields.Count)
				throw Invalid($"invalid declaration index {field.DeclarationIndex}");

			if (!declarationIndices.Add(field.DeclarationIndex))
				throw Invalid($"invalid declaration index {field.DeclarationIndex}");

			if (field.PhysicalIndex < 0 || field.PhysicalIndex >= Fields.Count)
				throw Invalid($"invalid physical index {field.PhysicalIndex}");

			if (!physicalIndices.Add(field.PhysicalIndex))
				throw Invalid($"invalid physical index {field.PhysicalIndex}");

			if (Policy == StructLayoutPolicy.Sequential && field.DeclarationIndex != field.PhysicalIndex)
				throw Invalid($"sequential layout changes the order of field '{field.Name}'");

			if (field.Alignment <= 0 || !IsPowerOfTwo(field.Alignment))
				throw Invalid($"invalid field layout for '{field.Name}'");

			if (field.Size < 0 || field.Offset < 0)
				throw Invalid($"invalid field layout for '{field.Name}'");

			checked
			{
				if (field.Offset + field.Size > Size)
					throw Invalid($"field '{field.Name}' is outside the object bounds");

				payload += field.Size;
			}
		}

		if (payload != PayloadSize)
			throw Invalid($"payload size {PayloadSize} does not match field sizes {payload}");

		var expectedAlignment = Fields
			.Select(field => field.Alignment)
			.DefaultIfEmpty(1)
			.Max();
		if (Alignment != expectedAlignment)
			throw Invalid($"aggregate alignment {Alignment} does not match field alignment {expectedAlignment}");

		var expectedPadding = new List<TypeLayoutPaddingInfo>();
		long offset = 0;

		foreach (var field in PhysicalFields)
		{
			var aligned = AlignUp(offset, field.Alignment);
			if (aligned > offset)
			{
				expectedPadding.Add(new TypeLayoutPaddingInfo(offset, aligned - offset, TypeLayoutPaddingKind.Internal));
			}

			if (aligned != field.Offset)
				throw Invalid($"field '{field.Name}' offset does not follow its physical order");

			offset = checked(aligned + field.Size);
		}

		if (Size != AlignUp(offset, Alignment))
			throw Invalid("object size does not match the naturally aligned physical field map");

		if (Size > offset)
		{
			expectedPadding.Add(new TypeLayoutPaddingInfo(offset, Size - offset, TypeLayoutPaddingKind.Tail));
		}

		if (Padding.Count != expectedPadding.Count)
			throw Invalid("padding regions do not match the physical field map");

		for (var index = 0; index < Padding.Count; index++)
		{
			if (Padding[index] != expectedPadding[index])
				throw Invalid("padding regions do not match the physical field map");
		}

		var actual = ComputeFingerprint(
			TypeName,
			TargetDisplay,
			PointerBytes,
			Policy,
			PhysicalFields,
			Size,
			Alignment,
			PayloadSize,
			Padding);
		if (!string.Equals(actual, Fingerprint, StringComparison.Ordinal))
			throw Invalid("layout fingerprint does not match the persisted facts");
	}

	/// <summary>
	/// Rounds a byte value up to the next multiple of the requested alignment using checked arithmetic.
	/// </summary>
	private static long AlignUp(long value, long alignment)
	{
		checked
		{
			return alignment <= 1 ? value : ((value + alignment - 1) / alignment) * alignment;
		}
	}

	/// <summary>
	/// Checks whether a positive alignment value is an exact power of two.
	/// </summary>
	private static bool IsPowerOfTwo(long value)
	{
		if (value <= 0)
			return false;

		return (value & (value - 1)) == 0;
	}

	/// <summary>
	/// Creates the conflict exception that reports a failed self-validation invariant for this plan.
	/// </summary>
	private LayoutPlanConflictException Invalid(string detail)
	{
		return new LayoutPlanConflictException(TypeName, detail, Fingerprint);
	}

	/// <summary>
	/// Deterministic digest of the plan. Includes the layout revision, target identity, policy,
	/// semantic field identities, physical order and every byte-level fact.
	/// </summary>
	public static string ComputeFingerprint(
		string typeName,
		string targetDisplay,
		int pointerBytes,
		StructLayoutPolicy policy,
		IReadOnlyList<StructLayoutField> physicalFields,
		long size,
		long alignment,
		long payloadSize,
		IReadOnlyList<TypeLayoutPaddingInfo> padding)
	{
		var builder = new StringBuilder();
		builder.Append("INC06-layout-rev").Append(LayoutCompatibility.CurrentRevision).Append('|');
		builder.Append(typeName).Append('|').Append(targetDisplay).Append('|').Append(pointerBytes).Append('|');
		builder.Append(policy).Append('|').Append(size).Append('|').Append(alignment).Append('|').Append(payloadSize).Append('|');

		foreach (var field in physicalFields)
		{
			builder.Append(field.DeclarationIndex).Append(':').Append(field.Name).Append(':').Append(field.TypeDisplay)
				.Append(':').Append(field.PhysicalIndex).Append(':').Append(field.Offset).Append(':')
				.Append(field.Size).Append(':').Append(field.Alignment).Append(';');
		}

		builder.Append("|padding|");

		foreach (var region in padding)
		{
			builder.Append(region.Offset).Append(':').Append(region.Size).Append(':').Append(region.Kind).Append(';');
		}

		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
	}
}
