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
	public string Name { get; init; } = string.Empty;
	public string CanonicalIdentity { get; init; } = string.Empty;
	public string Target { get; init; } = string.Empty;
	public int PointerBytes { get; init; }
	public string Representation { get; init; } = nameof(UnionRepresentation.Raw);
	public long Size { get; init; }
	public long Alignment { get; init; }
	public long PayloadExtent { get; init; }
	public long? TagOffset { get; init; }
	public int? AlignmentCarrierIndex { get; init; }
	public string Fingerprint { get; init; } = string.Empty;
	public IReadOnlyList<PackageUnionLayoutField> Fields { get; init; } = [];

	public static PackageUnionLayout From(string canonicalName, string canonicalIdentity, UnionLayoutPlan plan)
	{
		var fields = plan.Fields
			.Select(field => new PackageUnionLayoutField(field.Name, field.TypeDisplay, field.DeclarationIndex, field.Size, field.Alignment))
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

	public UnionLayoutPlan ToPlan()
	{
		if (!Enum.TryParse<UnionRepresentation>(Representation, ignoreCase: false, out var representation) || !Enum.IsDefined(representation))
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

	private PackageException Invalid(string detail)
	{
		return new(PackageDiagnosticIds.LayoutMetadataInvalid, $"Union layout metadata for '{Name}' is invalid.", detail);
	}
}

public sealed record PackageUnionLayoutField(
	string Name,
	string Type,
	int DeclarationIndex,
	long Size,
	long Alignment);
