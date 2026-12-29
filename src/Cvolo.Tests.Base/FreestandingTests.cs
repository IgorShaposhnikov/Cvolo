using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Base;

/// <summary>
/// Verifies the boundary of the Base-only compilation mode itself: Base programs are accepted,
/// while importing System is rejected before a System module can leak into the test suite.
/// </summary>
public sealed class FreestandingTests : CompilerTestBase
{
	[Fact]
	public void SystemImport_IsRejectedInBaseOnlyCompilation()
	{
		const string fixture = "Freestanding/SystemImportFail.cvl";
		var (exitCode, _, stderr) = RunCompilerCheck(fixture, "--freestanding");

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1097", stderr);
	}

	[Fact]
	public void FreestandingCompilationWithoutHooksSucceeds()
	{
		const string fixture = "Freestanding/BaseOnlyMain.cvl";
		var (exitCode, _, stderr) = RunCompilerCheck(fixture, "--freestanding");

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("malloc", stderr, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void FreestandingTrapPathCompilesWithoutHostedHooks()
	{
		const string fixture = "Freestanding/PanicTrapMain.cvl";
		var (exitCode, _, stderr) = RunCompilerCheck(fixture, "--freestanding");

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("malloc", stderr, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain("puts", stderr, StringComparison.OrdinalIgnoreCase);
	}
}
