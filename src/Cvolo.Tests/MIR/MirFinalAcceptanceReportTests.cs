namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies the final acceptance report records the exact execution revision,
/// required matrices and gates, full seven-project results, measured budgets,
/// explicit exclusions, and the approved release-order handoff.
/// </summary>
public sealed class MirFinalAcceptanceReportTests
{
	private const string ExecutionSha = "edb1d1800a2d73018b09ea62c5efc6531e4d45db";

	/// <summary>
	/// The acceptance record pins the exact committed execution SHA and
	/// identifies the uncommitted evidence working tree.
	/// </summary>
	[Fact]
	public void AcceptanceRecordPinsExactExecutionSha()
	{
		var document = ReadAcceptanceRecord();
		Assert.Contains(ExecutionSha, document, StringComparison.Ordinal);
		Assert.Contains("git rev-parse HEAD", document, StringComparison.Ordinal);
		Assert.Contains("uncommitted", document, StringComparison.OrdinalIgnoreCase);
		Assert.Matches(new System.Text.RegularExpressions.Regex("[0-9a-f]{40}"), document);
	}

	/// <summary>
	/// The report lists every required matrix section, decision, gate and
	/// retained corpus prefix.
	/// </summary>
	[Fact]
	public void AcceptanceRecordListsAllRequiredMatrixRowsAndGates()
	{
		var document = ReadAcceptanceRecord();
		foreach (var section in new[] { "§13.1", "§20.2", "§22", "§16.4", "§17", "§23", "§24.1", "§24.2" })
		{
			Assert.Contains(section, document, StringComparison.Ordinal);
		}

		foreach (var decision in Enumerable.Range(1, 14).Select(number => $"D{number:00}"))
		{
			Assert.Contains(decision, document, StringComparison.Ordinal);
		}

		foreach (var policy in Enumerable.Range(1, 5).Select(number => $"P{number:00}"))
		{
			Assert.Contains(policy, document, StringComparison.Ordinal);
		}

		foreach (var gate in new[] { "G-TARGET", "G-PERF", "G-OWN", "G-FLOW", "G-COPY", "G-SHARED", "D01a", "G-GENERIC", "G-PROOF", "G-PACKAGE", "G-TOOLING" })
		{
			Assert.Contains(gate, document, StringComparison.Ordinal);
		}

		foreach (var gate in Enumerable.Range(1, 16).Select(number => $"A{number}"))
		{
			Assert.Contains($"| {gate} |", document, StringComparison.Ordinal);
		}

		foreach (var row in Enumerable.Range(1, 22).Select(number => $"OR{number:00}"))
		{
			Assert.Contains($"| {row} |", document, StringComparison.Ordinal);
		}

		foreach (var row in Enumerable.Range(1, 24).Select(number => $"DP{number:00}"))
		{
			Assert.Contains($"| {row} |", document, StringComparison.Ordinal);
		}

		Assert.Contains("| SD-D01 |", document, StringComparison.Ordinal);
		Assert.Contains("| SD-T001 |", document, StringComparison.Ordinal);
		Assert.Contains("| SD-V01 |", document, StringComparison.Ordinal);
		Assert.Contains("| SD-I001 |", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// The report records the full Debug/Release seven-project gate tables,
	/// skip reasons, and known baseline fixture status without masking.
	/// </summary>
	[Fact]
	public void AcceptanceRecordRecordsFullSevenProjectResultsAndSkips()
	{
		var document = ReadAcceptanceRecord();
		foreach (var project in new[]
		{
			"Cvolo.Tests.Base",
			"Cvolo.Tests.Observability",
			"Cvolo.Tests.Std",
			"Cvolo.Tests.Packaging",
			"Cvolo.Tests.Packages",
			"Cvolo.Tests",
			"Cvolo.Tests.Tooling"
		})
		{
			Assert.Contains(project, document, StringComparison.Ordinal);
		}

		Assert.Contains("Debug passed", document, StringComparison.Ordinal);
		Assert.Contains("Release passed", document, StringComparison.Ordinal);
		Assert.Contains("Debug failed", document, StringComparison.Ordinal);
		Assert.Contains("Release failed", document, StringComparison.Ordinal);
		Assert.Contains("Debug skipped", document, StringComparison.Ordinal);
		Assert.Contains("Release skipped", document, StringComparison.Ordinal);
		Assert.Contains("TestSessionTimeout=1800000", document, StringComparison.Ordinal);
		Assert.Contains("trx", document, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("Skip reasons", document, StringComparison.Ordinal);
		Assert.Contains("LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_Returns_TheAggregateFields", document, StringComparison.Ordinal);
		Assert.Contains("environment-only", document, StringComparison.Ordinal);
		Assert.Contains("Optionals/OptionalRefNpo.cvl", document, StringComparison.Ordinal);
		Assert.Contains("Optionals/OptionalIsPattern.cvl", document, StringComparison.Ordinal);
		Assert.Contains("not skipped or masked", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// The report records measured performance numbers and budgets, explicit
	/// exclusions, and truthful accepted compatibility debt.
	/// </summary>
	[Fact]
	public void AcceptanceRecordListsPerformanceBudgetsAndExclusions()
	{
		var document = ReadAcceptanceRecord();
		foreach (var token in new[]
		{
			"35.302", "8.748", "1000", "500", "3025.81", "174.83", "2458.60", "168.90", "10000", "Answer: 805032704"
		})
		{
			Assert.Contains(token, document, StringComparison.Ordinal);
		}

		Assert.Contains("INC11.8-Performance.md", document, StringComparison.Ordinal);
		foreach (var exclusion in new[]
		{
			"package alias grammar", "reflection", "const generics", "pack generics", "CTFE",
			"general theorem proving", "New Era feature activation", "new public source syntax",
			"Shared refvar activation", "runtime locks", "reference counting", "garbage collection"
		})
		{
			Assert.Contains(exclusion, document, StringComparison.OrdinalIgnoreCase);
		}

		foreach (var debt in new[] { "DefiniteAssignmentAnalyzer", "OwnershipAnalyzer", "SafetyPass", "FunctionSafetyAnalyzer" })
		{
			Assert.Contains(debt, document, StringComparison.Ordinal);
		}

		Assert.Contains("INC11.8-LegacyAuthorityMigration.md", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// INC 08 stays open and its final DP01-DP24 rerun is deferred until after
	/// INC 09 Memory and INC 10 Unicode architecture evidence is incorporated.
	/// </summary>
	[Fact]
	public void AcceptanceRecordDefersInc08UntilAfterInc09AndInc10()
	{
		var document = ReadAcceptanceRecord();
		Assert.Contains("INC 08 remains open until final acceptance after INC 09 and INC 10", document, StringComparison.Ordinal);
		Assert.Contains("INC 09 Memory", document, StringComparison.Ordinal);
		Assert.Contains("INC 10 Unicode", document, StringComparison.Ordinal);
		Assert.Contains("rerun DP01–DP24", document, StringComparison.Ordinal);
		Assert.Contains("Architecture evidence only at INC 11.8/M6", document, StringComparison.Ordinal);
		Assert.Contains("does not close INC 08", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// The handoff names the INC 07 final release gate as last and keeps
	/// stable alpha release conditional on that gate.
	/// </summary>
	[Fact]
	public void AcceptanceRecordNamesInc07FinalGate()
	{
		var document = ReadAcceptanceRecord();
		Assert.Contains("INC 07 release gate runs last", document, StringComparison.Ordinal);
		Assert.Contains("after INC 03, INC 11, INC 09, INC 10 and final INC 08", document, StringComparison.Ordinal);
		Assert.Contains("stable alpha release is only possible after that gate", document, StringComparison.Ordinal);
	}

	private static string ReadAcceptanceRecord()
	{
		var root = FindRepositoryRoot();
		return File.ReadAllText(Path.Combine(root, "docs", "architecture", "INC11.8-Acceptance.md"));
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo")))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Cannot locate repository root.");
	}
}
