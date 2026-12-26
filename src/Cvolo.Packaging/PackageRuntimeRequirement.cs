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
		if (expectedSignature.Length == 0 || ContractRevision != 1)
			return false;

		var expectedTarget = targetTriple + "/" + pointerBytes;
		return string.Equals(SignatureAbiKey, expectedSignature, StringComparison.Ordinal)
			&& string.Equals(RequiredSymbolIdentity, expectedSymbol, StringComparison.Ordinal)
			&& string.Equals(TargetCompatibility, expectedTarget, StringComparison.Ordinal)
			&& !string.IsNullOrWhiteSpace(OriginBodyOrArtifact);
	}
}
