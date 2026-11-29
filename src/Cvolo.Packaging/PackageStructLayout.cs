using Cvolo.Analysis.Layout;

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
		if (!Enum.TryParse<StructLayoutPolicy>(Policy, ignoreCase: false, out var policy) || !Enum.IsDefined(policy))
			throw Invalid($"unknown layout policy '{Policy}'");
		if (Alignment <= 0 || !IsPowerOfTwo(Alignment) || Size < 0 || Size % Alignment != 0)
			throw Invalid($"invalid size {Size}/alignment {Alignment}");

		var declarationIndices = new HashSet<int>();
		var physicalIndices = new HashSet<int>();
		var names = new HashSet<string>(StringComparer.Ordinal);
		long payload = 0;
		foreach (var field in Fields)
		{
			if (string.IsNullOrWhiteSpace(field.Name) || !names.Add(field.Name))
				throw Invalid($"duplicate or empty field name '{field.Name}'");
			if (field.DeclarationIndex < 0 || field.DeclarationIndex >= Fields.Count || !declarationIndices.Add(field.DeclarationIndex))
				throw Invalid($"invalid declaration index {field.DeclarationIndex}");
			if (field.PhysicalIndex < 0 || field.PhysicalIndex >= Fields.Count || !physicalIndices.Add(field.PhysicalIndex))
				throw Invalid($"invalid physical index {field.PhysicalIndex}");
			if (field.Offset < 0 || field.Size < 0 || field.Alignment <= 0 || !IsPowerOfTwo(field.Alignment))
				throw Invalid($"invalid field layout for '{field.Name}'");

			payload += field.Size;
		}

		if (payload != PayloadSize)
		{
			throw Invalid($"payload size {PayloadSize} does not match field sizes {payload}");
		}

		var expectedPadding = ComputePadding(Fields, Size, Alignment);
		var actualPadding = Padding
			.OrderBy(region => region.Offset)
			.ThenBy(region => region.Kind, StringComparer.Ordinal)
			.ToArray();

		if (expectedPadding.Count != actualPadding.Length)
		{
			throw Invalid($"expected {expectedPadding.Count} padding region(s), found {actualPadding.Length}");
		}

		for (var i = 0; i < expectedPadding.Count; i++)
		{
			var expected = expectedPadding[i];
			if (!Enum.TryParse<TypeLayoutPaddingKind>(actualPadding[i].Kind, ignoreCase: false, out var kind)
				|| !Enum.IsDefined(kind)
				|| expected.Offset != actualPadding[i].Offset
				|| expected.Size != actualPadding[i].Size
				|| expected.Kind != kind)
			{
				throw Invalid("padding regions do not match the physical field map");
			}
		}

		var plan = ToPlan();
		if (!string.Equals(plan.Fingerprint, Fingerprint, StringComparison.Ordinal))
		{
			throw Invalid("layout fingerprint does not match the persisted facts");
		}
	}

	private static IReadOnlyList<TypeLayoutPaddingInfo> ComputePadding(
		IReadOnlyList<PackageStructLayoutField> fields,
		long size,
		long alignment)
	{
		var result = new List<TypeLayoutPaddingInfo>();
		long offset = 0;
		foreach (var field in fields.OrderBy(field => field.PhysicalIndex))
		{
			var aligned = AlignUp(offset, field.Alignment);

			if (aligned > offset)
			{
				result.Add(new TypeLayoutPaddingInfo(offset, aligned - offset, TypeLayoutPaddingKind.Internal));
			}

			offset = aligned + field.Size;
		}

		if (size > offset)
		{
			result.Add(new TypeLayoutPaddingInfo(offset, size - offset, TypeLayoutPaddingKind.Tail));
		}

		return result;
	}

	private static long AlignUp(long value, long alignment)
	{
		return alignment <= 1 ? value : ((value + alignment - 1) / alignment) * alignment;
	}

	private static bool IsPowerOfTwo(long value)
	{
		return value > 0 && (value & (value - 1)) == 0;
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
