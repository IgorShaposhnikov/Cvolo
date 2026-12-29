namespace Cvolo.Packaging;

/// <summary>
/// A retained producer runtime hook requirement serialized with a target slice.
/// It records demand only and never contains a selected application provider.
/// </summary>
/// <param name="Family">
/// Runtime hook family name recorded by the producer.
/// </param>
/// <param name="ContractRevision">
/// Revision of the hook contract shape.
/// </param>
/// <param name="SignatureAbiKey">
/// Canonical ABI signature key of the hook contract.
/// </param>
/// <param name="TargetCompatibility">
/// Target triple and pointer width the requirement was recorded for.
/// </param>
/// <param name="OriginBodyOrArtifact">
/// Origin body or artifact that retained the requirement.
/// </param>
/// <param name="RequiredSymbolIdentity">
/// Canonical symbol identity the final binding must resolve.
/// </param>
public sealed record PackageRuntimeRequirement(
	string Family,
	int ContractRevision,
	string SignatureAbiKey,
	string TargetCompatibility,
	string OriginBodyOrArtifact,
	string RequiredSymbolIdentity)
{
	/// <summary>
	/// Version of the serialized requirement record schema.
	/// </summary>
	public int RecordVersion { get; init; } = 1;

	/// <summary>
	/// Canonical runtime hook symbols that final binding must resolve.
	/// </summary>
	public IReadOnlyList<string>? RequiredHookImports { get; init; }

	/// <summary>
	/// Canonical parameter and return type identities of the hook contract.
	/// </summary>
	public IReadOnlyList<string>? RequiredTypeIdentities { get; init; }

	/// <summary>
	/// Target layout revision against which the hook contract was admitted.
	/// </summary>
	public int LayoutRevision { get; init; } = Cvolo.Core.Layout.LayoutCompatibility.CurrentRevision;

	/// <summary>
	/// Compares all persisted fields including the canonical hook imports
	/// and type identity lists by sequence.
	/// </summary>
	/// <param name="other">
	/// Requirement record to compare against this instance.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when every persisted field and list sequence matches; otherwise <see langword="false"/>.
	/// </returns>
	public bool Equals(PackageRuntimeRequirement? other)
	{
		if (other is null)
			return false;

		if (RecordVersion != other.RecordVersion)
			return false;

		if (LayoutRevision != other.LayoutRevision)
			return false;

		if (!string.Equals(Family, other.Family, StringComparison.Ordinal))
			return false;

		if (ContractRevision != other.ContractRevision)
			return false;

		if (!string.Equals(SignatureAbiKey, other.SignatureAbiKey, StringComparison.Ordinal))
			return false;

		if (!string.Equals(TargetCompatibility, other.TargetCompatibility, StringComparison.Ordinal))
			return false;

		if (!string.Equals(OriginBodyOrArtifact, other.OriginBodyOrArtifact, StringComparison.Ordinal))
			return false;

		if (!string.Equals(RequiredSymbolIdentity, other.RequiredSymbolIdentity, StringComparison.Ordinal))
			return false;

		if (!AreSequencesEqual(RequiredHookImports, other.RequiredHookImports))
			return false;

		return AreSequencesEqual(RequiredTypeIdentities, other.RequiredTypeIdentities);
	}

	/// <summary>
	/// Hashes the canonical requirement fields consistently with equality.
	/// </summary>
	/// <returns>
	/// A hash code derived from the persisted requirement fields.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(RecordVersion);
		hash.Add(LayoutRevision);
		hash.Add(Family, StringComparer.Ordinal);
		hash.Add(ContractRevision);
		hash.Add(SignatureAbiKey, StringComparer.Ordinal);
		hash.Add(TargetCompatibility, StringComparer.Ordinal);
		hash.Add(OriginBodyOrArtifact, StringComparer.Ordinal);
		hash.Add(RequiredSymbolIdentity, StringComparer.Ordinal);
		hash.Add(RequiredHookImports is null ? 0 : RequiredHookImports.Count);
		hash.Add(RequiredTypeIdentities is null ? 0 : RequiredTypeIdentities.Count);

		return hash.ToHashCode();
	}

	/// <summary>
	/// Checks the versioned shape against the containing target slice.
	/// </summary>
	/// <param name="targetTriple">
	/// Target triple that contains the serialized requirement.
	/// </param>
	/// <param name="pointerBytes">
	/// Pointer width in bytes for the containing target slice.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the requirement is canonical and closed for the target; otherwise <see langword="false"/>.
	/// </returns>
	public bool IsClosedFor(string targetTriple, int pointerBytes)
	{
		if (string.IsNullOrWhiteSpace(targetTriple) || pointerBytes is not (4 or 8))
			return false;

		var expectedSignature = Family switch
		{
			"DefaultAllocator" => "fn(runtime.allocator.v1,usize,usize)->ptr",
			"DefaultDeallocator" => "fn(runtime.deallocator.v1,ptr,usize,usize)->void",
			"PanicHandler" => "fn(runtime.panic.v1,i32,ptr,usize,ptr,usize)->noreturn",
			_ => string.Empty
		};
		var expectedSymbol = Family switch
		{
			"DefaultAllocator" => "cvolo_rt_alloc_v1",
			"DefaultDeallocator" => "cvolo_rt_dealloc_v1",
			"PanicHandler" => "cvolo_rt_panic_v1",
			_ => string.Empty
		};
		var expectedHookImports = Family switch
		{
			"DefaultAllocator" => new[] { "cvolo_rt_alloc_v1" },
			"DefaultDeallocator" => new[] { "cvolo_rt_dealloc_v1" },
			"PanicHandler" => new[] { "cvolo_rt_panic_v1" },
			_ => Array.Empty<string>()
		};
		var expectedTypeIdentities = Family switch
		{
			"DefaultAllocator" => new[] { "runtime.allocator.v1", "usize", "usize", "ptr" },
			"DefaultDeallocator" => new[] { "runtime.deallocator.v1", "ptr", "usize", "usize", "void" },
			"PanicHandler" => new[] { "runtime.panic.v1", "i32", "ptr", "usize", "ptr", "usize", "noreturn" },
			_ => Array.Empty<string>()
		};

		if (expectedSignature.Length == 0 || ContractRevision != 1 || RecordVersion != 1)
			return false;

		var layoutMatches = LayoutRevision == Cvolo.Core.Layout.LayoutCompatibility.CurrentRevision;
		var importsMatch = RequiredHookImports is not null
			&& RequiredHookImports.SequenceEqual(expectedHookImports, StringComparer.Ordinal);
		var typesMatch = RequiredTypeIdentities is not null
			&& RequiredTypeIdentities.SequenceEqual(expectedTypeIdentities, StringComparer.Ordinal);
		var expectedTarget = targetTriple + "/" + pointerBytes;

		if (!layoutMatches)
			return false;

		if (!importsMatch)
			return false;

		if (!typesMatch)
			return false;

		if (!string.Equals(SignatureAbiKey, expectedSignature, StringComparison.Ordinal))
			return false;

		if (!string.Equals(RequiredSymbolIdentity, expectedSymbol, StringComparison.Ordinal))
			return false;

		if (!string.Equals(TargetCompatibility, expectedTarget, StringComparison.Ordinal))
			return false;

		return !string.IsNullOrWhiteSpace(OriginBodyOrArtifact);
	}

	/// <summary>
	/// Creates the canonical serialized record for a retained hook family.
	/// </summary>
	/// <param name="requirement">
	/// Retained runtime hook requirement to serialize.
	/// </param>
	/// <param name="targetTriple">
	/// Target triple containing the requirement.
	/// </param>
	/// <param name="pointerBytes">
	/// Pointer width in bytes for the containing target slice.
	/// </param>
	/// <returns>
	/// The canonical serialized requirement record.
	/// </returns>
	internal static PackageRuntimeRequirement FromRequirement(
		Cvolo.Analysis.Link.RuntimeRequirement requirement,
		string targetTriple,
		int pointerBytes)
	{
		return new PackageRuntimeRequirement(
			requirement.Family.ToString(),
			requirement.ContractRevision,
			requirement.SignatureAbiKey,
			targetTriple + "/" + pointerBytes,
			requirement.OriginBodyOrArtifact,
			requirement.RequiredSymbolIdentity)
		{
			RequiredHookImports = requirement.RequiredHookImports.ToArray(),
			RequiredTypeIdentities = requirement.RequiredTypeIdentities.ToArray()
		};
	}

	/// <summary>
	/// Compares two optional string sequences by ordinal value while treating two absent lists as equal.
	/// </summary>
	/// <param name="left">
	/// Left sequence to compare, or <see langword="null"/> when absent.
	/// </param>
	/// <param name="right">
	/// Right sequence to compare, or <see langword="null"/> when absent.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sequences are absent or have equal ordinal elements; otherwise <see langword="false"/>.
	/// </returns>
	private static bool AreSequencesEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
	{
		if (left is null)
			return right is null;

		if (right is null)
			return false;

		return left.SequenceEqual(right, StringComparer.Ordinal);
	}
}
