namespace Cvolo.Packaging;

/// <summary>
/// A retained producer runtime hook requirement serialized with a target slice.
/// It records demand only and never contains a selected application provider.
/// </summary>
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
	public bool Equals(PackageRuntimeRequirement? other)
	{
		if (other is null)
			return false;
		return RecordVersion == other.RecordVersion
			&& LayoutRevision == other.LayoutRevision
			&& string.Equals(Family, other.Family, StringComparison.Ordinal)
			&& ContractRevision == other.ContractRevision
			&& string.Equals(SignatureAbiKey, other.SignatureAbiKey, StringComparison.Ordinal)
			&& string.Equals(TargetCompatibility, other.TargetCompatibility, StringComparison.Ordinal)
			&& string.Equals(OriginBodyOrArtifact, other.OriginBodyOrArtifact, StringComparison.Ordinal)
			&& string.Equals(RequiredSymbolIdentity, other.RequiredSymbolIdentity, StringComparison.Ordinal)
			&& (RequiredHookImports is null ? other.RequiredHookImports is null
				: other.RequiredHookImports is not null && RequiredHookImports.SequenceEqual(other.RequiredHookImports, StringComparer.Ordinal))
			&& (RequiredTypeIdentities is null ? other.RequiredTypeIdentities is null
				: other.RequiredTypeIdentities is not null && RequiredTypeIdentities.SequenceEqual(other.RequiredTypeIdentities, StringComparer.Ordinal));
	}

	/// <summary>
	/// Hashes the canonical requirement fields consistently with equality.
	/// </summary>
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
		return layoutMatches
			&& importsMatch
			&& typesMatch
			&& string.Equals(SignatureAbiKey, expectedSignature, StringComparison.Ordinal)
			&& string.Equals(RequiredSymbolIdentity, expectedSymbol, StringComparison.Ordinal)
			&& string.Equals(TargetCompatibility, expectedTarget, StringComparison.Ordinal)
			&& !string.IsNullOrWhiteSpace(OriginBodyOrArtifact);
	}

	/// <summary>
	/// Creates the canonical serialized record for a retained hook family.
	/// </summary>
	internal static PackageRuntimeRequirement FromRequirement(Cvolo.Analysis.Link.RuntimeRequirement requirement,
		string targetTriple, int pointerBytes)
	{
		return new PackageRuntimeRequirement(requirement.Family.ToString(), requirement.ContractRevision,
			requirement.SignatureAbiKey, targetTriple + "/" + pointerBytes, requirement.OriginBodyOrArtifact,
			requirement.RequiredSymbolIdentity)
		{
			RequiredHookImports = requirement.RequiredHookImports.ToArray(),
			RequiredTypeIdentities = requirement.RequiredTypeIdentities.ToArray()
		};
	}
}
