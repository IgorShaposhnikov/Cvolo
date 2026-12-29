using Cvolo.Analysis.Layout;
using Cvolo.Core.Layout;

namespace Cvolo.Packaging;

/// <summary>
/// One producer-authored physical struct layout carried in Sector 1 layout metadata. The DTO is
/// intentionally a plain data record: canonical identity, target ABI and internal consistency are
/// validated once at package load, then converted into the same <see cref="StructLayoutPlan"/> the
/// producer used so no consumer recomputes an imported ABI representation.
/// </summary>
public sealed class PackageStructLayout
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
	/// Name of the layout policy applied to the struct.
	/// </summary>
	public string Policy { get; init; } = nameof(StructLayoutPolicy.Sequential);

	/// <summary>
	/// Total size of the struct in bytes.
	/// </summary>
	public long Size { get; init; }

	/// <summary>
	/// Required alignment of the struct in bytes.
	/// </summary>
	public long Alignment { get; init; }

	/// <summary>
	/// Size of the struct payload without trailing padding.
	/// </summary>
	public long PayloadSize { get; init; }

	/// <summary>
	/// Digest of the persisted physical layout facts.
	/// </summary>
	public string Fingerprint { get; init; } = string.Empty;

	/// <summary>
	/// Physical field entries in declaration order.
	/// </summary>
	public IReadOnlyList<PackageStructLayoutField> Fields { get; init; } = [];

	/// <summary>
	/// Padding regions recorded in the physical layout.
	/// </summary>
	public IReadOnlyList<PackageStructLayoutPadding> Padding { get; init; } = [];

	/// <summary>
	/// Captures the producer's physical layout plan as a serializable package fact.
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
	public static PackageStructLayout From(string canonicalName, string canonicalIdentity, StructLayoutPlan plan)
	{
		var fields = plan.Fields
			.Select(field => new PackageStructLayoutField(
				field.Name,
				field.TypeDisplay,
				field.DeclarationIndex,
				field.PhysicalIndex,
				field.Offset,
				field.Size,
				field.Alignment))
			.ToArray();
		var padding = plan.Padding
			.Select(region => new PackageStructLayoutPadding(region.Offset, region.Size, region.Kind.ToString()))
			.ToList();

		return new PackageStructLayout
		{
			Name = canonicalName,
			CanonicalIdentity = canonicalIdentity,
			Target = plan.TargetDisplay,
			PointerBytes = plan.PointerBytes,
			Policy = plan.Policy.ToString(),
			Size = plan.Size,
			Alignment = plan.Alignment,
			PayloadSize = plan.PayloadSize,
			Fingerprint = plan.Fingerprint,
			Fields = fields,
			Padding = padding,
		};
	}

	/// <summary>
	/// Converts the persisted facts back into a validated physical layout plan.
	/// </summary>
	/// <returns>
	/// The rebuilt layout plan without trusting the stored fingerprint.
	/// </returns>
	public StructLayoutPlan ToPlan()
	{
		if (!Enum.TryParse<StructLayoutPolicy>(Policy, ignoreCase: false, out var policy))
			throw Invalid($"unknown layout policy '{Policy}'");

		if (!Enum.IsDefined(policy))
			throw Invalid($"unknown layout policy '{Policy}'");

		var fields = Fields
			.Select(field => new StructLayoutField(
				field.Name,
				field.Type,
				field.DeclarationIndex,
				field.PhysicalIndex,
				field.Offset,
				field.Size,
				field.Alignment))
			.ToArray();
		var padding = Padding
			.Select(CreatePaddingInfo)
			.ToArray();

		// Recompute the digest from the persisted facts. Passing the stored fingerprint here
		// would make ValidateSelf's equality check tautological.
		return new StructLayoutPlan(
			Name,
			Target,
			PointerBytes,
			policy,
			fields,
			Size,
			Alignment,
			PayloadSize,
			padding,
			canonicalIdentity: CanonicalIdentity);

		// <summary>
		// Converts one persisted padding entry into its producer layout representation, rejecting unknown kinds.
		// </summary>
		TypeLayoutPaddingInfo CreatePaddingInfo(PackageStructLayoutPadding region)
		{
			if (!Enum.TryParse<TypeLayoutPaddingKind>(region.Kind, ignoreCase: false, out var kind))
				throw Invalid($"unknown padding kind '{region.Kind}'");

			if (!Enum.IsDefined(kind))
				throw Invalid($"unknown padding kind '{region.Kind}'");

			return new TypeLayoutPaddingInfo(region.Offset, region.Size, kind);
		}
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

			if (!string.Equals(plan.Fingerprint, Fingerprint, StringComparison.Ordinal))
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
	/// Creates the diagnostic raised when persisted struct layout metadata is invalid.
	/// </summary>
	/// <param name="detail">
	/// Specific inconsistency to include as the diagnostic detail.
	/// </param>
	/// <returns>
	/// A package exception carrying the struct-layout metadata diagnostic.
	/// </returns>
	private PackageException Invalid(string detail)
	{
		var message = $"Struct layout metadata for '{Name}' is invalid.";

		return new(PackageDiagnosticIds.LayoutMetadataInvalid, message, detail);
	}
}

/// <summary>
/// Persisted physical field entry of a package struct layout.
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
/// <param name="PhysicalIndex">
/// Index of the field in physical order.
/// </param>
/// <param name="Offset">
/// Byte offset of the field from the start of the layout.
/// </param>
/// <param name="Size">
/// Size of the field in bytes.
/// </param>
/// <param name="Alignment">
/// Required alignment of the field in bytes.
/// </param>
public sealed record PackageStructLayoutField(
	string Name,
	string Type,
	int DeclarationIndex,
	int PhysicalIndex,
	long Offset,
	long Size,
	long Alignment);

/// <summary>
/// Persisted padding region of a package struct layout.
/// </summary>
/// <param name="Offset">
/// Byte offset of the padding region from the start of the layout.
/// </param>
/// <param name="Size">
/// Size of the padding region in bytes.
/// </param>
/// <param name="Kind">
/// Name of the padding kind recorded by the producer.
/// </param>
public sealed record PackageStructLayoutPadding(long Offset, long Size, string Kind);
