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
	public string Name { get; init; } = string.Empty;

	/// <summary>
	/// Digest of the canonical declaration shape this plan belongs to.
	/// </summary>
	public string CanonicalIdentity { get; init; } = string.Empty;

	public string Target { get; init; } = string.Empty;
	public int PointerBytes { get; init; }
	public string Policy { get; init; } = nameof(StructLayoutPolicy.Sequential);
	public long Size { get; init; }
	public long Alignment { get; init; }
	public long PayloadSize { get; init; }
	public string Fingerprint { get; init; } = string.Empty;
	public IReadOnlyList<PackageStructLayoutField> Fields { get; init; } = [];
	public IReadOnlyList<PackageStructLayoutPadding> Padding { get; init; } = [];

	public static PackageStructLayout From(string canonicalName, string canonicalIdentity, StructLayoutPlan plan) => new()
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
		Fields = plan.Fields
			.Select(field => new PackageStructLayoutField(
				field.Name,
				field.TypeDisplay,
				field.DeclarationIndex,
				field.PhysicalIndex,
				field.Offset,
				field.Size,
				field.Alignment))
			.ToArray(),
		Padding = [.. plan.Padding.Select(region => new PackageStructLayoutPadding(region.Offset, region.Size, region.Kind.ToString()))]
	};

	public StructLayoutPlan ToPlan()
	{
		if (!Enum.TryParse<StructLayoutPolicy>(Policy, ignoreCase: false, out var policy) || !Enum.IsDefined(policy))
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
			.Select(region =>
			{
				if (!Enum.TryParse<TypeLayoutPaddingKind>(region.Kind, ignoreCase: false, out var kind) || !Enum.IsDefined(kind))
				{
					throw Invalid($"unknown padding kind '{region.Kind}'");
				}

				return new TypeLayoutPaddingInfo(region.Offset, region.Size, kind);
			})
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
			{
				throw Invalid("layout fingerprint does not match the persisted facts");
			}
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
		return new(PackageDiagnosticIds.LayoutMetadataInvalid, $"Struct layout metadata for '{Name}' is invalid.", detail);
	}
}

public sealed record PackageStructLayoutField(
	string Name,
	string Type,
	int DeclarationIndex,
	int PhysicalIndex,
	long Offset,
	long Size,
	long Alignment);

public sealed record PackageStructLayoutPadding(long Offset, long Size, string Kind);
