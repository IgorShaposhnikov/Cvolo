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
	/// <summary>
	/// The union stores all variants in overlapping storage without a discriminator.
	/// </summary>
	Raw,

	/// <summary>
	/// The union stores a discriminator tag after the payload storage.
	/// </summary>
	Tagged,

	/// <summary>
	/// An Option-shaped union whose empty variant is represented by a null pointer.
	/// </summary>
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

	/// <summary>
	/// Computes the deterministic fingerprint of a union layout from its canonical identity,
	/// target, representation, byte facts, and ordered non-void fields.
	/// </summary>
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

		// <summary>
		// Appends one length-prefixed value so adjacent fingerprint fields cannot run together.
		// </summary>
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

	/// <summary>
	/// Verifies that an imported union plan carries complete target identity and byte facts
	/// consistent with its recomputed fingerprint. Used before an imported plan becomes authoritative.
	/// </summary>
	internal void ValidateSelf()
	{
		if (Target is null)
			throw new LayoutPlanConflictException(ImportedName ?? "union", "missing target");

		if (string.IsNullOrWhiteSpace(ImportedName) || string.IsNullOrWhiteSpace(CanonicalIdentity))
			throw new LayoutPlanConflictException(ImportedName ?? "union", "missing imported union identity");

		if (Target.PointerBytes <= 0 || string.IsNullOrWhiteSpace(Target.Triple))
			throw Invalid("invalid imported union target");

		if (Alignment <= 0 || (Alignment & (Alignment - 1)) != 0)
			throw Invalid("invalid imported union size or alignment");

		if (Size < 0 || PayloadExtent < 0)
			throw Invalid("invalid imported union size or alignment");

		if (Size % Alignment != 0)
			throw Invalid("invalid imported union size or alignment");

		if (Representation == UnionRepresentation.Tagged)
		{
			if (TagOffset is not { } tag)
				throw Invalid("invalid imported tagged union discriminator");

			if (tag != PayloadExtent)
				throw Invalid("invalid imported tagged union discriminator");

			if (Size < checked(PayloadExtent + 1))
				throw Invalid("invalid imported tagged union discriminator");
		}
		else if (TagOffset is not null)
		{
			throw Invalid("only tagged unions may carry a discriminator offset");
		}

		if (AlignmentCarrierIndex is { } carrier)
		{
			if (carrier < 0 || !Fields.Any(field => field.DeclarationIndex == carrier))
				throw Invalid("invalid imported union alignment carrier");
		}

		if (Fields.Any(HasInvalidFieldFacts))
			throw Invalid("invalid imported union field facts");

		if (HasDuplicateDeclarationIndices() || Fields.Any(field => field.Size > PayloadExtent))
			throw Invalid("imported union fields overlap the discriminator or duplicate declaration indices");

		if (Fingerprint is not null)
		{
			var expectedFingerprint = ComputeFingerprint(
				CanonicalIdentity,
				Target.Triple,
				Target.PointerBytes,
				Representation,
				Size,
				Alignment,
				PayloadExtent,
				TagOffset,
				AlignmentCarrierIndex,
				Fields);

			if (!string.Equals(Fingerprint, expectedFingerprint, StringComparison.Ordinal))
				throw Invalid("union layout fingerprint does not match the persisted facts");
		}

		// <summary>
		// Creates the conflict exception for one failed validation invariant after the imported name is known.
		// </summary>
		LayoutPlanConflictException Invalid(string detail)
		{
			return new LayoutPlanConflictException(ImportedName!, detail);
		}

		// <summary>
		// Checks that an imported field carries a non-blank name and type, a non-negative declaration
		// index and size, and a positive power-of-two alignment.
		// </summary>
		bool HasInvalidFieldFacts(UnionLayoutField field)
		{
			if (string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.TypeDisplay))
				return true;

			if (field.DeclarationIndex < 0 || field.Size < 0)
				return true;

			if (field.Alignment <= 0 || (field.Alignment & (field.Alignment - 1)) != 0)
				return true;

			return false;
		}

		// <summary>
		// Checks whether imported fields reuse a declaration index, which would make source identity ambiguous.
		// </summary>
		bool HasDuplicateDeclarationIndices()
		{
			var distinctIndexCount = Fields
				.Select(field => field.DeclarationIndex)
				.Distinct()
				.Count();

			return distinctIndexCount != Fields.Count;
		}
	}
}
