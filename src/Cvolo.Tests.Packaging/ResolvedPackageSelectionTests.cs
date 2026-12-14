using Cvolo.Packaging;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// A producer is selected by package ID and version with a verified artifact binding, never by path.
/// </summary>
public sealed class ResolvedPackageSelectionTests
{
	private static ResolvedPackageArtifacts Artifact(string packageId, string version, string fingerprint, string path)
	{
		return new ResolvedPackageArtifacts(packageId, version, null, path, new PackageApiMetadata(), [], [], [], false, ArtifactFingerprint: fingerprint);
	}

	[Fact]
	public void SameVerifiedProducerThroughDifferentPathsIsSelectedOnce()
	{
		var first = Artifact("Physics", "1.0.0", "abc", "first.bc");
		var second = Artifact("PHYSICS", "1.0.0", "abc", "second.bc");
		Assert.Same(first, Assert.Single(ResolvedPackageSelection.Select([first, second])));
	}

	[Fact]
	public void SameArchiveWithDifferentImplementationModeIsRejected()
	{
		var first = Artifact("Physics", "1.0.0", "abc", "first.bc");
		var second = first with { BitcodePath = null, UsesSourceFallback = true };
		Assert.Throws<InvalidOperationException>(() => ResolvedPackageSelection.Select([first, second]));
	}

	[Theory]
	[InlineData("1.0.1", "abc")]
	[InlineData("1.0.0", "def")]
	public void ConflictingProducerBindingIsRejected(string version, string fingerprint)
	{
		var first = Artifact("Physics", "1.0.0", "abc", "first.bc");
		var second = Artifact("Physics", version, fingerprint, "second.bc");
		Assert.Throws<InvalidOperationException>(() => ResolvedPackageSelection.Select([first, second]));
	}
}
