using System.Text.Json;
using Cvolo.Analysis.Layout;
using Cvolo.Core.Layout;
using Cvolo.Packaging;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// Verifies that package target metadata persists the target character
/// representation and immutable string ABI contract and rejects stale or
/// tampered representation facts before any imported declaration consumes them.
/// </summary>
public sealed class PackageStringRepresentationMetadataTests
{
	[Fact]
	public void TargetLayout_PersistsAndValidatesCharacterAndStringRepresentation()
	{
		var target = TargetTriple.HostTriple();
		var pointerBytes = CompilationTargetProfile.ResolvePointerBytes(target);
		var source = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = pointerBytes,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision,
			AbiContracts = new Dictionary<string, string>(StringComparer.Ordinal),
			NCharSignedness = TargetCharSignedness.Signed.ToString(),
			CharStorageBytes = PackageApiTargetLayout.CurrentCharStorageBytes,
			NCharStorageBytes = PackageApiTargetLayout.CurrentNCharStorageBytes,
			StringAbi = PackageApiTargetLayout.CurrentStringAbi,
		};

		var published = PackageApiTargetLayout.FromProducer([], source);
		Assert.Equal(TargetCharSignedness.Signed.ToString(), published.NCharSignedness);
		Assert.Equal(4, published.CharStorageBytes);
		Assert.Equal(1, published.NCharStorageBytes);
		Assert.Equal(PackageApiTargetLayout.CurrentStringAbi, published.StringAbi);

		var json = JsonSerializer.Serialize(published);
		Assert.Contains(PackageApiTargetLayout.CurrentStringAbi, json, StringComparison.Ordinal);
		Assert.Contains(TargetCharSignedness.Signed.ToString(), json, StringComparison.Ordinal);

		var roundTrip = JsonSerializer.Deserialize<PackageApiTargetLayout>(json);
		Assert.NotNull(roundTrip);
		var resolved = roundTrip!.Resolve([], target, pointerBytes);
		Assert.Empty(resolved);

		var tamperedJson = json.Replace(PackageApiTargetLayout.CurrentStringAbi, "legacy-string-abi", StringComparison.Ordinal);
		var tampered = JsonSerializer.Deserialize<PackageApiTargetLayout>(tamperedJson);
		Assert.NotNull(tampered);
		Assert.Throws<PackageException>(() => tampered!.Resolve([], target, pointerBytes));
	}

	[Fact]
	public void TargetLayout_RejectsInvalidSignednessAndFormatRevision()
	{
		var target = TargetTriple.HostTriple();
		var pointerBytes = CompilationTargetProfile.ResolvePointerBytes(target);
		var source = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = pointerBytes,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision,
			AbiContracts = new Dictionary<string, string>(StringComparer.Ordinal),
			NCharSignedness = "sideways",
		};

		Assert.Throws<PackageException>(() => PackageApiTargetLayout.FromProducer([], source));
		Assert.Equal("cvolo.package-api.v10", PackageApiMetadata.FormatId);
	}
}
