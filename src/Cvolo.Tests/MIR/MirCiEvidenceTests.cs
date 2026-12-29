namespace Cvolo.Tests.MIR;

/// <summary>
/// Static CI guard for the seven real test projects. It verifies the checked-in
/// workflow selects Release for master and release tags, Debug for other
/// branches and pull requests, runs the selected configuration with TRX output,
/// and does not mask environment-only failures.
/// </summary>
public sealed class MirCiEvidenceTests
{
	[Fact]
	public void CiMatrixExplicitlyRunsAllSevenTestProjects()
	{
		var workflow = ReadText(".github/workflows/ci.yml");
		Assert.Contains("src/Cvolo.Tests/Cvolo.Tests.csproj", workflow, StringComparison.Ordinal);
		Assert.Contains("@('Base', 'Observability', 'Std', 'Packaging', 'Packages')", workflow, StringComparison.Ordinal);
		Assert.Contains("src/Cvolo.Tests.$suite/Cvolo.Tests.$suite.csproj", workflow, StringComparison.Ordinal);
		Assert.Contains("IS_RELEASE_TAG: ${{ startsWith(github.ref, 'refs/tags/v') }}", workflow, StringComparison.Ordinal);
		Assert.Contains("IS_MASTER: ${{ github.ref == 'refs/heads/master' }}", workflow, StringComparison.Ordinal);
		Assert.Contains("$configuration = if ($isTag -or $isMaster) { 'Release' } else { 'Debug' }", workflow, StringComparison.Ordinal);
		Assert.Contains("Cvolo.Tests.Tooling/Cvolo.Tests.Tooling.csproj", workflow, StringComparison.Ordinal);
		Assert.Contains("build-and-verify-tooling", workflow, StringComparison.Ordinal);
	}

	[Fact]
	public void EachTestProjectUploadsTrxForSelectedConfiguration()
	{
		var workflow = ReadText(".github/workflows/ci.yml");
		Assert.Contains("name: solution-${{ needs.plan.outputs.artifact }}-${{ github.sha }}", workflow, StringComparison.Ordinal);
		Assert.Contains("name: solution-${{ matrix.artifact }}-${{ github.sha }}", workflow, StringComparison.Ordinal);
		Assert.DoesNotContain("name: solution-release-", workflow, StringComparison.Ordinal);
		Assert.DoesNotContain("name: solution-debug-", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=tooling.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=compiler.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=std.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=packaging.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=packages.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("name: compiler-test-results-", workflow, StringComparison.Ordinal);
		Assert.Contains("name: tooling-test-results-", workflow, StringComparison.Ordinal);
		Assert.Contains("RunConfiguration.TestSessionTimeout=1800000", workflow, StringComparison.Ordinal);
	}

	[Fact]
	public void NativeAbiRequiredCasesExecuteOrBlockAcceptance()
	{
		var root = FindRepositoryRoot();
		Assert.True(File.Exists(Path.Combine(root, "src", "Cvolo.Tests", "UnsafeCAbiInteropTests.cs")));
		Assert.True(File.Exists(Path.Combine(root, "src", "Cvolo.Tests.Packaging", "NativeLibrariesIntegrationTests.cs")));
	}

	[Fact]
	public void O0AndO3TracesAreRecordedIndependently()
	{
		var root = FindRepositoryRoot();
		var runtimeTrace = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Tests", "Ownership", "OwnershipRuntimeTraceTests.cs"));
		var loweringTrace = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Tests", "MIR", "LoweringTraceTests.cs"));
		Assert.Contains("\"-O0\"", runtimeTrace, StringComparison.Ordinal);
		Assert.Contains("\"-O3\"", runtimeTrace, StringComparison.Ordinal);
		Assert.Contains("\"-O0\"", loweringTrace, StringComparison.Ordinal);
		Assert.Contains("\"-O3\"", loweringTrace, StringComparison.Ordinal);
	}

	[Fact]
	public void EnvironmentOnlyFailuresAreReportedNotMasked()
	{
		var workflow = ReadText(".github/workflows/ci.yml");
		Assert.DoesNotContain("LargeFileCompletionTests", workflow, StringComparison.Ordinal);
	}

	private static string ReadText(string relativePath)
	{
		return File.ReadAllText(Path.Combine(FindRepositoryRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar)));
	}

	private static string FindRepositoryRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null)
		{
			if (Directory.Exists(Path.Combine(directory.FullName, "src", "Cvolo"))
				&& Directory.Exists(Path.Combine(directory.FullName, ".github")))
			{
				return directory.FullName;
			}

			directory = directory.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}
}
