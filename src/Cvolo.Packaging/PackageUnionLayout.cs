using Cvolo.Analysis.Layout;
using Cvolo.Core.Layout;

namespace Cvolo.Packaging;

/// <summary>
/// One producer-authored physical union layout carried in target layout metadata.
/// The consumer validates these facts against the published API shape and uses
/// the persisted representation instead of recomputing a potentially different layout.
/// </summary>
public sealed class PackageUnionLayout
{
	/// <summary>
	/// Canonical type name of the persisted layout.
	/// </summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Digest of the canonical declaration shape this plan belongs to.
	/// </summary>
	public string CanonicalIdentity { get; init; } = string.Empty;

	/// <summary>
	/// Target triple the layout was computed for.
	/// </summary>
	public string Target { get; init; } = string.Empty;

	/// <summary>
	/// Pointer width in bytes for the target ABI.
	/// </summary>
	public int PointerBytes { get; init; }

	/// <summary>
	/// Name of the representation strategy selected by the producer.
	/// </summary>
	public string Representation { get; init; } = nameof(UnionRepresentation.Raw);

	/// <summary>
	/// Total size of the union in bytes.
	/// </summary>
	public long Size { get; init; }

	/// <summary>
	/// Required alignment of the union in bytes.
	/// </summary>
	public long Alignment { get; init; }

	/// <summary>
	/// Size of the union payload extent in bytes.
	/// </summary>
	public long PayloadExtent { get; init; }

	/// <summary>
	/// Offset of the tag within the union when a tagged representation is used.
	/// </summary>
	public long? TagOffset { get; init; }

	/// <summary>
	/// Physical field index used to carry the union alignment when required.
	/// </summary>
	public int? AlignmentCarrierIndex { get; init; }

	/// <summary>
	/// Digest of the persisted physical layout facts.
	/// </summary>
	public string Fingerprint { get; init; } = string.Empty;

	/// <summary>
	/// Physical field entries in declaration order.
	/// </summary>
	public IReadOnlyList<PackageUnionLayoutField> Fields { get; init; } = [];

	/// <summary>
	/// Captures the producer's physical union layout plan as a serializable package fact.
	/// </summary>
	/// <param name="canonicalName">
	/// Canonical type name assigned to the persisted layout.
	/// </param>
	/// <param name="canonicalIdentity">
	/// Digest of the canonical declaration shape.
	/// </param>
	/// <param name="plan">
	/// Producer layout plan whose physical facts are persisted without recomputation.
	/// </param>
	/// <returns>
	/// The persisted layout representation of <paramref name="plan"/>.
	/// </returns>
	public static PackageUnionLayout From(string canonicalName, string canonicalIdentity, UnionLayoutPlan plan)
	{
		var fields = plan.Fields
			.Select(field => new PackageUnionLayoutField(
				field.Name,
				field.TypeDisplay,
				field.DeclarationIndex,
				field.Size,
				field.Alignment))
			.ToArray();

		var fingerprint = UnionLayoutPlan.ComputeFingerprint(
			canonicalIdentity,
			plan.Target.Triple,
			plan.Target.PointerBytes,
			plan.Representation,
			plan.Size,
			plan.Alignment,
			plan.PayloadExtent,
			plan.TagOffset,
			plan.AlignmentCarrierIndex,
			plan.Fields);

		return new PackageUnionLayout
		{
			Name = canonicalName,
			CanonicalIdentity = canonicalIdentity,
			Target = plan.Target.Triple,
			PointerBytes = plan.Target.PointerBytes,
			Representation = plan.Representation.ToString(),
			Size = plan.Size,
			Alignment = plan.Alignment,
			PayloadExtent = plan.PayloadExtent,
			TagOffset = plan.TagOffset,
			AlignmentCarrierIndex = plan.AlignmentCarrierIndex,
			Fingerprint = fingerprint,
			Fields = fields,
		};
	}

	/// <summary>
	/// Converts the persisted facts back into a physical union layout plan.
	/// </summary>
	/// <returns>
	/// The rebuilt union layout plan using the persisted fingerprint when present.
	/// </returns>
	public UnionLayoutPlan ToPlan()
	{
		if (!Enum.TryParse<UnionRepresentation>(Representation, ignoreCase: false, out var representation))
			throw Invalid($"unknown union representation '{Representation}'");

		if (!Enum.IsDefined(representation))
			throw Invalid($"unknown union representation '{Representation}'");

		var fields = Fields
			.Select(field => new UnionLayoutField(field.Name, field.Type, field.DeclarationIndex, field.Size, field.Alignment))
			.ToArray();

		var expected = UnionLayoutPlan.ComputeFingerprint(
			CanonicalIdentity,
			Target,
			PointerBytes,
			representation,
			Size,
			Alignment,
			PayloadExtent,
			TagOffset,
			AlignmentCarrierIndex,
			fields);

		return new UnionLayoutPlan(
			TargetContext.Create(Target, PointerBytes),
			representation,
			Size,
			Alignment,
			PayloadExtent,
			TagOffset,
			null)
		{
			ImportedName = Name,
			CanonicalIdentity = CanonicalIdentity,
			Fingerprint = string.IsNullOrWhiteSpace(Fingerprint) ? expected : Fingerprint,
			AlignmentCarrierIndex = AlignmentCarrierIndex,
			Fields = fields,
		};
	}

	/// <summary>
	/// Verifies that the persisted facts are internally consistent and that the fingerprint really
	/// describes them. Called before the plan is trusted for ABI-facing codegen.
	/// </summary>
	public void ValidateSelf()
	{
		if (string.IsNullOrWhiteSpace(Name))
			throw Invalid("missing type name");

		if (string.IsNullOrWhiteSpace(CanonicalIdentity))
			throw Invalid("missing canonical identity");

		if (string.IsNullOrWhiteSpace(Target))
			throw Invalid("missing target triple");

		if (PointerBytes <= 0)
			throw Invalid("invalid pointer width");

		if (string.IsNullOrWhiteSpace(Fingerprint))
			throw Invalid("missing layout fingerprint");

		try
		{
			var plan = ToPlan();
			plan.ValidateSelf();
			var recomputed = UnionLayoutPlan.ComputeFingerprint(
				CanonicalIdentity,
				Target,
				PointerBytes,
				plan.Representation,
				plan.Size,
				plan.Alignment,
				plan.PayloadExtent,
				plan.TagOffset,
				plan.AlignmentCarrierIndex,
				plan.Fields);
			if (!string.Equals(recomputed, Fingerprint, StringComparison.Ordinal))
				throw Invalid("layout fingerprint does not match the persisted facts");
		}
		catch (LayoutPlanConflictException ex)
		{
			throw Invalid(ex.Message);
		}
		catch (OverflowException)
		{
			throw Invalid("layout size or offset overflows the supported range");
		}
	}

	/// <summary>
	/// Creates the diagnostic raised when persisted union layout metadata is invalid.
	/// </summary>
	/// <param name="detail">
	/// Specific inconsistency to include as the diagnostic detail.
	/// </param>
	/// <returns>
	/// A package exception carrying the union-layout metadata diagnostic.
	/// </returns>
	private PackageException Invalid(string detail)
	{
		var message = $"Union layout metadata for '{Name}' is invalid.";

		return new(PackageDiagnosticIds.LayoutMetadataInvalid, message, detail);
	}
}

/// <summary>
/// Persisted physical field entry of a package union layout.
/// </summary>
/// <param name="Name">
/// Canonical field name.
/// </param>
/// <param name="Type">
/// Canonical field type identity.
/// </param>
/// <param name="DeclarationIndex">
/// Index of the field in declaration order.
/// </param>
/// <param name="Size">
/// Size of the field in bytes.
/// </param>
/// <param name="Alignment">
/// Required alignment of the field in bytes.
/// </param>
public sealed record PackageUnionLayoutField(
	string Name,
	string Type,
	int DeclarationIndex,
	long Size,
	long Alignment);
