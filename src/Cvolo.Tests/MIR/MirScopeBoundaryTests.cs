using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Static exclusion boundary: excluded source and runtime features have no
/// activation hooks in analysis or emission code, the permission seam for
/// shared borrowing remains disabled, and the typed retirement ledger is
/// complete with deferred compatibility cutover ownership.
/// </summary>
public sealed class MirScopeBoundaryTests
{
	private static readonly string[] ExcludedFeatureMarkers =
	[
		"PackageAliasSyntax",
		"SharedRefvar",
		"SharedRefVar",
		"ReferenceCounted",
		"GarbageCollector",
		"CompileTimeExecut",
		"ConstGeneric"
	];

	[Fact]
	public void ExcludedFeaturesHaveNoActivationHooks()
	{
		var root = FindRepositoryRoot();
		var roots = new[]
		{
			Path.Combine(root, "src", "Cvolo.Analysis"),
			Path.Combine(root, "src", "Cvolo.Emitter.LLVM"),
			Path.Combine(root, "src", "Cvolo", "Drivers")
		};

		var files = roots.Where(Directory.Exists)
			.SelectMany(directory => Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			.ToArray();

		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			foreach (var marker in ExcludedFeatureMarkers)
			{
				Assert.DoesNotContain(marker, source, StringComparison.Ordinal);
			}
		}
	}

	[Fact]
	public void ClosedPolicyAndRetirementBoundaryAreComplete()
	{
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.RetiredAuthoritiesAwaitCutover());
		Assert.All(MirRetirementLedger.Entries, entry =>
		{
			Assert.False(string.IsNullOrWhiteSpace(entry.Helper));
			Assert.False(string.IsNullOrWhiteSpace(entry.Owner));
			Assert.False(string.IsNullOrWhiteSpace(entry.Contract));
			Assert.False(string.IsNullOrWhiteSpace(entry.Replacement));
			Assert.True(Enum.IsDefined(entry.Disposition));
			Assert.True(Enum.IsDefined(entry.Gate));
			Assert.True(Enum.IsDefined(entry.CutoverOwner));
		});
	}

	[Fact]
	public void NoPostClosureSourceSyntaxWasAdded()
	{
		Assert.NotEmpty(HirSyntaxCoverageManifest.SyntaxKinds);
		Assert.All(HirSyntaxCoverageManifest.SyntaxKinds, row =>
		{
			Assert.True(Enum.IsDefined(row.Kind));
			Assert.False(string.IsNullOrWhiteSpace(row.MirLowering));
			Assert.False(string.IsNullOrWhiteSpace(row.VerifierRule));
		});
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}
}
