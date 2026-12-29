using Cvolo.Tests.Shared;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies the documented managed inspection CLI flags emit deterministic
/// shared-publication HIR, MIR and CFG facts without LLVM demand or mutation.
/// </summary>
public sealed class MirInspectionCliTests : CompilerTestBase
{
	private const string ValidFixture = "MIR/InspectionCli.cvl";
	private const string RecoveryFixture = "MIR/InspectionRecovery.cvl";

	[Fact]
	public void EmitHirPrintsSelectedOperationsAndOrigins()
	{
		var (exitCode, stdout, stderr) = RunCompiler(ValidFixture, "--emit-hir");
		AssertCompilationSucceeded(exitCode, stdout, stderr, ValidFixture);
		Assert.Contains("HIR body ", stdout, StringComparison.Ordinal);
		Assert.Contains("status=concrete concrete=true", stdout, StringComparison.Ordinal);
		Assert.Contains("operations [", stdout, StringComparison.Ordinal);
		Assert.Contains("origin(", stdout, StringComparison.Ordinal);
		Assert.Contains("default=1", stdout, StringComparison.Ordinal);
		Assert.Contains("target=", stdout, StringComparison.Ordinal);
		Assert.Contains("policy-revision=", stdout, StringComparison.Ordinal);
		Assert.Contains("revision=", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("CFG body ", stdout, StringComparison.Ordinal);
	}

	[Fact]
	public void EmitMirPrintsVerifiedAndRecoveryStatus()
	{
		var (exitCode, stdout, stderr) = RunCompiler(ValidFixture, "--emit-mir");
		AssertCompilationSucceeded(exitCode, stdout, stderr, ValidFixture);
		Assert.Contains("MIR body ", stdout, StringComparison.Ordinal);
		Assert.Contains("status=verified concrete=true verified=true", stdout, StringComparison.Ordinal);
		Assert.Contains("state=Verified", stdout, StringComparison.Ordinal);
		Assert.Contains("blocks [", stdout, StringComparison.Ordinal);
		Assert.Contains("origin(", stdout, StringComparison.Ordinal);
		Assert.Contains("WrittenArgumentCount=1", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("HIR body ", stdout, StringComparison.Ordinal);

		var (recoveryCode, recoveryOut, _) = RunCompiler(RecoveryFixture, "--emit-mir");
		Assert.NotEqual(0, recoveryCode);
		Assert.Contains("MIR unavailable kind=UnavailableHir status=recovery concrete=false verified=false", recoveryOut, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", recoveryOut, StringComparison.Ordinal);
		Assert.DoesNotContain("status=verified", recoveryOut, StringComparison.Ordinal);
	}

	[Fact]
	public void EmitCfgPrintsBlocksEdgesEffectsAndRevisions()
	{
		var (exitCode, stdout, stderr) = RunCompiler(ValidFixture, "--emit-cfg");
		AssertCompilationSucceeded(exitCode, stdout, stderr, ValidFixture);
		Assert.Contains("CFG body ", stdout, StringComparison.Ordinal);
		Assert.Contains("status=verified concrete=true verified=true", stdout, StringComparison.Ordinal);
		Assert.Contains("blocks [", stdout, StringComparison.Ordinal);
		Assert.Contains("block B", stdout, StringComparison.Ordinal);
		Assert.Contains("edges [", stdout, StringComparison.Ordinal);
		Assert.Contains("edge \"true\" target=B", stdout, StringComparison.Ordinal);
		Assert.Contains("edge \"false\" target=B", stdout, StringComparison.Ordinal);
		Assert.Contains("written-arguments=1 effective-arguments=2 defaults=1", stdout, StringComparison.Ordinal);
		Assert.Contains("obligations [", stdout, StringComparison.Ordinal);
		Assert.Contains("cleanup-plans [", stdout, StringComparison.Ordinal);
		Assert.Contains("target=", stdout, StringComparison.Ordinal);
		Assert.Contains("abi-revision=", stdout, StringComparison.Ordinal);
		Assert.Contains("policy-revision=", stdout, StringComparison.Ordinal);
		Assert.Contains("ownership-policy=", stdout, StringComparison.Ordinal);
		Assert.Contains("cleanup-revision=", stdout, StringComparison.Ordinal);
		Assert.Contains("effect-revision=", stdout, StringComparison.Ordinal);
		Assert.Contains("origin(", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("System.Object", stdout, StringComparison.Ordinal);

		var (recoveryCode, recoveryOut, _) = RunCompiler(RecoveryFixture, "--emit-cfg");
		Assert.NotEqual(0, recoveryCode);
		Assert.Contains("CFG unavailable kind=UnavailableHir status=recovery concrete=false verified=false", recoveryOut, StringComparison.Ordinal);
		Assert.DoesNotContain("CFG body ", recoveryOut, StringComparison.Ordinal);
		Assert.DoesNotContain("verified=true", recoveryOut, StringComparison.Ordinal);
	}

	[Fact]
	public void EmitLoweredRetainsDocumentedOutput()
	{
		const string fixture = "DefaultFunctionParameters/DelegatingConstructorDefaultRanking.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture, "--emit-lowered");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		Assert.Contains("Point(5, 7)", stdout, StringComparison.Ordinal);
		Assert.Contains("Point() : Point(5, 7)", stdout, StringComparison.Ordinal);
	}

	[Fact]
	public void InspectionFlagsDoNotMutateDemandOrSemantics()
	{
		foreach (var flag in new[] { "--emit-hir", "--emit-mir", "--emit-cfg" })
		{
			var (inspectCode, inspectOut, inspectErr) = RunCompiler(ValidFixture, flag);
			AssertCompilationSucceeded(inspectCode, inspectOut, inspectErr, ValidFixture + " " + flag);
			Assert.DoesNotContain("LLVM", inspectOut, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("link", inspectOut, StringComparison.OrdinalIgnoreCase);
		}

		var (checkCode, checkOut, checkErr) = RunCompilerCheck(ValidFixture);
		Assert.Equal(0, checkCode);
		Assert.DoesNotContain("error", checkErr, StringComparison.OrdinalIgnoreCase);
		Assert.True(string.IsNullOrWhiteSpace(checkOut) || !checkOut.Contains("error", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void ManagedInspectionFlagsDoNotRequireLlmAvailability()
	{
		foreach (var flag in new[] { "--emit-hir", "--emit-mir", "--emit-cfg" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(ValidFixture, flag);
			AssertCompilationSucceeded(exitCode, stdout, stderr, ValidFixture + " " + flag);
			Assert.DoesNotContain("LLVM", stderr, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("clang", stderr, StringComparison.OrdinalIgnoreCase);
			Assert.NotEmpty(stdout);
		}
	}

	[Fact]
	public void DumpOutputIsDeterministicAcrossRepeatedRuns()
	{
		foreach (var flag in new[] { "--emit-hir", "--emit-mir", "--emit-cfg" })
		{
			var first = RunCompiler(ValidFixture, flag);
			var second = RunCompiler(ValidFixture, flag);
			AssertCompilationSucceeded(first.ExitCode, first.StdOut, first.StdErr, ValidFixture);
			Assert.Equal(first.ExitCode, second.ExitCode);
			Assert.Equal(first.StdOut, second.StdOut);
		}
	}

	[Fact]
	public void DumpOutputStableUnderDemandOrder()
	{
		var (firstCode, firstOut, firstErr) = RunCompiler(ValidFixture, "--emit-cfg", "-O0");
		var (secondCode, secondOut, secondErr) = RunCompiler(ValidFixture, "--emit-cfg", "-O3");
		AssertCompilationSucceeded(firstCode, firstOut, firstErr, ValidFixture);
		AssertCompilationSucceeded(secondCode, secondOut, secondErr, ValidFixture);
		Assert.Equal(firstOut, secondOut);
	}

	[Fact]
	public void RecoveryDumpNeverLooksVerified()
	{
		var (hirCode, hirOut, _) = RunCompiler(RecoveryFixture, "--emit-hir");
		Assert.NotEqual(0, hirCode);
		Assert.Contains("HIR unavailable kind=Recovery status=recovery concrete=false verified=false", hirOut, StringComparison.Ordinal);
		Assert.DoesNotContain("HIR body ", hirOut, StringComparison.Ordinal);
		Assert.DoesNotContain("status=concrete", hirOut, StringComparison.Ordinal);

		var (mirCode, mirOut, _) = RunCompiler(RecoveryFixture, "--emit-mir");
		Assert.NotEqual(0, mirCode);
		Assert.DoesNotContain("MIR body ", mirOut, StringComparison.Ordinal);
		Assert.DoesNotContain("state=Verified", mirOut, StringComparison.Ordinal);

		var (cfgCode, cfgOut, _) = RunCompiler(RecoveryFixture, "--emit-cfg");
		Assert.NotEqual(0, cfgCode);
		Assert.DoesNotContain("CFG body ", cfgOut, StringComparison.Ordinal);
		Assert.DoesNotContain("verified=true", cfgOut, StringComparison.Ordinal);
	}
}
