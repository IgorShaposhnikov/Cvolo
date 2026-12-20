using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Layout;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Selects the physical representation of a concrete union.
/// </summary>
public enum UnionRepresentation
{
	Raw,
	Tagged,
	NullPointer
}

/// <summary>
/// One source-visible non-void union field in a producer-authored plan. The field facts
/// are independent of target recomputation on the consumer. The optional canonical type key
/// distinguishes field types with equal display spellings without changing persisted fingerprints.
/// </summary>
public sealed record UnionLayoutField(
	string Name,
	string TypeDisplay,
	int DeclarationIndex,
	long Size,
	long Alignment,
	string? CanonicalTypeKey = null);

/// <summary>
/// The target-bound storage decision for a union. PayloadExtent excludes the tag and
/// tail padding; AlignmentCarrier identifies a variant whose alignment the storage
/// must preserve without changing the payload extent.
/// </summary>
public sealed record UnionLayoutPlan(
	TargetContext Target,
	UnionRepresentation Representation,
	long Size,
	long Alignment,
	long PayloadExtent,
	long? TagOffset,
	TypeSymbol? AlignmentCarrier)
{
	internal string? ImportedName { get; init; }
	public string? CanonicalIdentity { get; init; }
	internal string? Fingerprint { get; init; }
	internal int? AlignmentCarrierIndex { get; init; }
	internal IReadOnlyList<UnionLayoutField> Fields { get; init; } = [];

	public static string ComputeFingerprint(
		string canonicalIdentity,
		string targetDisplay,
		int pointerBytes,
		UnionRepresentation representation,
		long size,
		long alignment,
		long payloadExtent,
		long? tagOffset,
		int? alignmentCarrierIndex,
		IReadOnlyList<UnionLayoutField> fields)
	{
		var text = new StringBuilder();

		void Add(string value)
		{
			text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
		}

		Add("union-layout-v1");
		Add(canonicalIdentity);
		Add(targetDisplay);
		Add(pointerBytes.ToString(CultureInfo.InvariantCulture));
		Add(representation.ToString());
		Add(size.ToString(CultureInfo.InvariantCulture));
		Add(alignment.ToString(CultureInfo.InvariantCulture));
		Add(payloadExtent.ToString(CultureInfo.InvariantCulture));
		Add(tagOffset?.ToString(CultureInfo.InvariantCulture) ?? "-");
		Add(alignmentCarrierIndex?.ToString(CultureInfo.InvariantCulture) ?? "-");
		Add(fields.Count.ToString(CultureInfo.InvariantCulture));

		foreach (var field in fields)
		{
			Add(field.Name);
			Add(field.TypeDisplay);
			Add(field.DeclarationIndex.ToString(CultureInfo.InvariantCulture));
			Add(field.Size.ToString(CultureInfo.InvariantCulture));
			Add(field.Alignment.ToString(CultureInfo.InvariantCulture));
		}

		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
	}

	internal void ValidateSelf()
	{
		if (Target is null)
			throw new LayoutPlanConflictException(ImportedName ?? "union", "missing target");
		if (string.IsNullOrWhiteSpace(ImportedName) || string.IsNullOrWhiteSpace(CanonicalIdentity))
			throw new LayoutPlanConflictException(ImportedName ?? "union", "missing imported union identity");
		if (Target.PointerBytes <= 0 || string.IsNullOrWhiteSpace(Target.Triple))
			throw new LayoutPlanConflictException(ImportedName!, "invalid imported union target");
		if (Alignment <= 0 || (Alignment & (Alignment - 1)) != 0 || Size < 0 || PayloadExtent < 0 || Size % Alignment != 0)
			throw new LayoutPlanConflictException(ImportedName!, "invalid imported union size or alignment");
		if (Representation == UnionRepresentation.Tagged)
		{
			if (TagOffset is not { } tag || tag != PayloadExtent || Size < checked(PayloadExtent + 1))
				throw new LayoutPlanConflictException(ImportedName!, "invalid imported tagged union discriminator");
		}
		else if (TagOffset is not null)
		{
			throw new LayoutPlanConflictException(ImportedName!, "only tagged unions may carry a discriminator offset");
		}

		if (AlignmentCarrierIndex is { } carrier && (carrier < 0 || !Fields.Any(field => field.DeclarationIndex == carrier)))
			throw new LayoutPlanConflictException(ImportedName!, "invalid imported union alignment carrier");
		if (Fields.Any(field => string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.TypeDisplay)
			|| field.DeclarationIndex < 0 || field.Size < 0 || field.Alignment <= 0 || (field.Alignment & (field.Alignment - 1)) != 0))
			throw new LayoutPlanConflictException(ImportedName!, "invalid imported union field facts");
		if (Fields.Select(field => field.DeclarationIndex).Distinct().Count() != Fields.Count || Fields.Any(field => field.Size > PayloadExtent))
			throw new LayoutPlanConflictException(ImportedName!, "imported union fields overlap the discriminator or duplicate declaration indices");
		if (Fingerprint is not null && !string.Equals(Fingerprint,
			ComputeFingerprint(CanonicalIdentity, Target.Triple, Target.PointerBytes, Representation, Size, Alignment,
				PayloadExtent, TagOffset, AlignmentCarrierIndex, Fields), StringComparison.Ordinal))
			throw new LayoutPlanConflictException(ImportedName!, "union layout fingerprint does not match the persisted facts");
	}
}
