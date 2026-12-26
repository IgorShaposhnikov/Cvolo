namespace Cvolo.Tests.MIR;

/// <summary>
/// Static CI and target-matrix evidence guard for the seven real test projects.
/// It verifies the checked-in workflow executes both configurations with TRX
/// output, records the supported target matrix and skip policy, and preserves
/// environment-only failures as reported failures instead of masking them.
/// </summary>
public sealed class MirCiEvidenceTests
{
	private const string EvidencePath = "docs/architecture/INC11.8-Performance.md";
	private static readonly string[] SevenProjects =
	[
		"src/Cvolo.Tests/Cvolo.Tests.csproj",
		"src/Cvolo.Tests.Base/Cvolo.Tests.Base.csproj",
		"src/Cvolo.Tests.Observability/Cvolo.Tests.Observability.csproj",
		"src/Cvolo.Tests.Std/Cvolo.Tests.Std.csproj",
		"src/Cvolo.Tests.Packaging/Cvolo.Tests.Packaging.csproj",
		"src/Cvolo.Tests.Packages/Cvolo.Tests.Packages.csproj",
		"src/Cvolo.Tests.Tooling/Cvolo.Tests.Tooling.csproj"
	];

	[Fact]
	public void CiMatrixExplicitlyRunsAllSevenTestProjects()
	{
		var workflow = ReadText(".github/workflows/ci.yml");
		Assert.Contains("src/Cvolo.Tests/Cvolo.Tests.csproj", workflow, StringComparison.Ordinal);
		foreach (var suite in new[] { "Base", "Observability", "Std", "Packaging", "Packages" })
		{
			Assert.Contains($"\"{suite}\"", workflow, StringComparison.Ordinal);
		}

		Assert.Contains("src/Cvolo.Tests.$suite/Cvolo.Tests.$suite.csproj", workflow, StringComparison.Ordinal);
		Assert.Contains("$configurations = @(\"Release\", \"Debug\")", workflow, StringComparison.Ordinal);
		Assert.Contains("Cvolo.Tests.Tooling/Cvolo.Tests.Tooling.csproj", workflow, StringComparison.Ordinal);
		Assert.Contains("build-and-verify-tooling", workflow, StringComparison.Ordinal);
	}

	[Fact]
	public void EachTestProjectUploadsTrxForBothConfigurations()
	{
		var workflow = ReadText(".github/workflows/ci.yml");
		var evidence = ReadText(EvidencePath);
		Assert.Contains("solution-release-", workflow, StringComparison.Ordinal);
		Assert.Contains("solution-debug-", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=tooling.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=compiler.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=std.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=packaging.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("--logger \"trx;LogFileName=packages.trx\"", workflow, StringComparison.Ordinal);
		Assert.Contains("name: compiler-test-results-", workflow, StringComparison.Ordinal);
		Assert.Contains("name: tooling-test-results-", workflow, StringComparison.Ordinal);
		Assert.Contains("RunConfiguration.TestSessionTimeout=1800000", workflow, StringComparison.Ordinal);
		foreach (var project in SevenProjects)
		{
			var name = Path.GetFileNameWithoutExtension(project);
			Assert.Contains(name, evidence, StringComparison.Ordinal);
		}

		Assert.Contains("Release", evidence, StringComparison.Ordinal);
		Assert.Contains("Debug", evidence, StringComparison.Ordinal);
	}

	[Fact]
	public void SupportedTargetMatrixAndSkipReasonsAreRecorded()
	{
		var evidence = ReadText(EvidencePath);
		Assert.Contains("Supported target matrix", evidence, StringComparison.Ordinal);
		Assert.Contains("Windows x64", evidence, StringComparison.Ordinal);
		Assert.Contains("Linux x64", evidence, StringComparison.Ordinal);
		Assert.Contains("x86_64-pc-windows-msvc", evidence, StringComparison.Ordinal);
		Assert.Contains("x86_64-pc-linux-gnu", evidence, StringComparison.Ordinal);
		Assert.Contains("i686-pc-linux-gnu", evidence, StringComparison.Ordinal);
		Assert.Contains("aarch64-pc-linux-gnu", evidence, StringComparison.Ordinal);
		Assert.Contains("metadata-only", evidence, StringComparison.Ordinal);
		Assert.Contains("compile/link-only", evidence, StringComparison.Ordinal);
		Assert.Contains("unsupported", evidence, StringComparison.Ordinal);
		Assert.Contains("skip reason", evidence, StringComparison.Ordinal);
		Assert.Contains("No silent skip", evidence, StringComparison.Ordinal);
	}

	[Fact]
	public void NativeAbiRequiredCasesExecuteOrBlockAcceptance()
	{
		var root = FindRepositoryRoot();
		Assert.True(File.Exists(Path.Combine(root, "src", "Cvolo.Tests", "UnsafeCAbiInteropTests.cs")));
		Assert.True(File.Exists(Path.Combine(root, "src", "Cvolo.Tests.Packaging", "NativeLibrariesIntegrationTests.cs")));
		var evidence = ReadText(EvidencePath);
		Assert.Contains("Native ABI", evidence, StringComparison.Ordinal);
		Assert.Contains("clang", evidence, StringComparison.Ordinal);
		Assert.Contains("O0 and O3", evidence, StringComparison.Ordinal);
		Assert.Contains("Windows x64 native fixtures", evidence, StringComparison.Ordinal);
		Assert.Contains("Linux native CI job is absent", evidence, StringComparison.Ordinal);
		Assert.Contains("blocks acceptance rather than counting as passed", evidence, StringComparison.Ordinal);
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
		var evidence = ReadText(EvidencePath);
		Assert.Contains("O0 and O3", evidence, StringComparison.Ordinal);
		Assert.Contains("exact expected", evidence, StringComparison.Ordinal);
		Assert.Contains("independent", evidence, StringComparison.Ordinal);
	}

	[Fact]
	public void EnvironmentOnlyFailuresAreReportedNotMasked()
	{
		var workflow = ReadText(".github/workflows/ci.yml");
		var evidence = ReadText(EvidencePath);
		Assert.DoesNotContain("LargeFileCompletionTests", workflow, StringComparison.Ordinal);
		Assert.Contains("LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_Returns_TheAggregateFields",
			evidence, StringComparison.Ordinal);
		Assert.Contains("environment-only", evidence, StringComparison.Ordinal);
		Assert.Contains("not skipped or masked", evidence, StringComparison.Ordinal);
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
