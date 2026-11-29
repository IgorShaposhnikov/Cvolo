using System.Security.Cryptography;
using System.Text;
using Cvolo.Core.Layout;

namespace Cvolo.Analysis.Layout;

/// <summary>Which authoritative layout policy produced a struct plan.</summary>
public enum StructLayoutPolicy
{
	/// <summary>Source declaration order with natural alignment (also selected by [SequentialLayout]).</summary>
	Sequential,

	/// <summary>Stable decreasing-alignment sort, kept only when it strictly reduces size.</summary>
	Optimized,
}

/// <summary>
/// One source-visible field in an authoritative struct plan. <see cref="DeclarationIndex"/> is the
/// stable semantic identity; <see cref="PhysicalIndex"/> and <see cref="Offset"/> are physical facts
/// that may differ after optimization.
/// </summary>
public readonly record struct StructLayoutField(
	string Name,
	string TypeDisplay,
	int DeclarationIndex,
	int PhysicalIndex,
	long Offset,
	long Size,
	long Alignment);

/// <summary>
/// The authoritative physical layout of one concrete struct on one target. This is the single
/// object every consumer (sizeof/offsetof, LLVM type bodies and GEPs, TBAA, debug info, tooling
/// and package validation) reads. It is computed once by <see cref="TypeLayoutService"/>; nothing
/// downstream re-derives field order or offsets.
/// </summary>
public sealed class StructLayoutPlan
{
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
		string? fingerprint = null)
	{
		TypeName = typeName;
		TargetDisplay = targetDisplay;
		PointerBytes = pointerBytes;
		Policy = policy;
		Fields = [.. fields.OrderBy(field => field.DeclarationIndex)];
		PhysicalFields = [.. fields.OrderBy(field => field.PhysicalIndex)];
		Size = size;
		Alignment = alignment;
		PayloadSize = payloadSize;
		Padding = padding;
		Fingerprint = fingerprint ?? ComputeFingerprint(
			typeName, targetDisplay, pointerBytes, policy, PhysicalFields, size, alignment, payloadSize, padding);
	}

	public string TypeName { get; }
	public string TargetDisplay { get; }
	public int PointerBytes { get; }
	public StructLayoutPolicy Policy { get; }

	/// <summary>Fields in source declaration order (semantic order).</summary>
	public IReadOnlyList<StructLayoutField> Fields { get; }

	/// <summary>Fields in physical order, suitable for LLVM struct body construction and GEP indices.</summary>
	public IReadOnlyList<StructLayoutField> PhysicalFields { get; }

	public long Size { get; }
	public long Alignment { get; }
	public long PayloadSize { get; }
	public long PaddingSize => Size - PayloadSize;
	public IReadOnlyList<TypeLayoutPaddingInfo> Padding { get; }

	/// <summary>Stable identity of the complete plan, including its target and layout revision.</summary>
	public string Fingerprint { get; }

	public StructLayoutField Field(string name)
	{
		foreach (var field in Fields)
			if (string.Equals(field.Name, name, StringComparison.Ordinal))
				return field;

		throw new KeyNotFoundException($"Field '{name}' not found in struct layout '{TypeName}'.");
	}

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

	public int PhysicalIndex(string name) => Field(name).PhysicalIndex;

	public long Offset(string name) => Field(name).Offset;

	public StructLayoutField FieldAtPhysicalIndex(int physicalIndex)
	{
		foreach (var field in PhysicalFields)
			if (field.PhysicalIndex == physicalIndex)
				return field;

		throw new IndexOutOfRangeException($"Physical field index {physicalIndex} is outside struct layout '{TypeName}'.");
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
			builder.Append(region.Offset).Append(':').Append(region.Size).Append(':').Append(region.Kind).Append(';');

		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
	}
}
