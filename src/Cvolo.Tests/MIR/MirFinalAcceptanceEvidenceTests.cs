using System.Text.RegularExpressions;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies that the final acceptance record contains executable evidence for
/// every required integration scenario and every retained delegate corpus
/// entry, and records the full seven-project gates without closing INC 08.
/// </summary>
public sealed class MirFinalAcceptanceEvidenceTests
{
	private const string ExecutionSha = "edb1d1800a2d73018b09ea62c5efc6531e4d45db";

	private static readonly string[] IntegrationScenarios =
	[
		"CheckAndCompileSemanticParity",
		"SourceAndInstalledPackageDefault",
		"PackageTemplatePrivateEnvironment",
		"TargetPlanMismatch",
		"ToolingSelectedCallableParity",
		"ToolingSnapshotRecovery",
		"ToolingManagedOnly",
		"DelegatePackageIdentity",
		"GeneratedBodyVerification",
		"VerifiedModuleWrongRevision",
		"EmitterCannotAcceptSyntax",
		"LegacyAdapterRetirement",
		"DeterministicNormalizedDumps",
		"NativeAbiFixtureParity",
		"FullCiDiscovery",
		"ObservabilityNeutrality"
	];

	/// <summary>
	/// Every required integration scenario is listed by the acceptance record
	/// and mapped to an executable test method present in the test sources.
	/// </summary>
	[Fact]
	public void EveryRequiredIntegrationScenarioHasExecutableEvidence()
	{
		var document = ReadAcceptanceRecord();
		var closureSource = ReadText("src/Cvolo.Tests/MIR/MirAcceptanceClosureGuardTests.cs");
		var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var line in document.Split('\n'))
		{
			if (!line.StartsWith("| `", StringComparison.Ordinal))
			{
				continue;
			}

			var cells = line.Split('|');
			if (cells.Length < 5)
			{
				continue;
			}

			var scenario = cells[1].Trim().Trim('`');
			if (!IntegrationScenarios.Contains(scenario, StringComparer.Ordinal))
			{
				continue;
			}

			var match = Regex.Match(cells[2], "`([^`]+)`");
			Assert.True(match.Success, $"Missing executable evidence for {scenario}.");
			mapping[scenario] = match.Groups[1].Value;
		}

		foreach (var scenario in IntegrationScenarios)
		{
			Assert.Contains(scenario, closureSource, StringComparison.Ordinal);
			Assert.True(mapping.TryGetValue(scenario, out var method), $"Missing integration scenario row: {scenario}.");
			Assert.Contains("Passed", FindRow(document, scenario), StringComparison.Ordinal);
			Assert.Contains($"`{method}`", document, StringComparison.Ordinal);
		}
	}

	/// <summary>
	/// Every retained delegate diagnostics, corpus, verification and invariant
	/// entry is mapped to a concrete semantic owner and executable evidence.
	/// </summary>
	[Fact]
	public void EveryRetainedDelegateCorpusEntryIsMapped()
	{
		var document = ReadAcceptanceRecord();
		var ids = new Dictionary<string, List<int>>(StringComparer.Ordinal)
		{
			["SD-D"] = [],
			["SD-T"] = [],
			["SD-V"] = [],
			["SD-I"] = []
		};
		var rows = 0;
		foreach (var line in document.Split('\n'))
		{
			var match = Regex.Match(line, @"^\|\s*(SD-(?:D|T|V|I)(\d+))\s*\|");
			if (!match.Success)
			{
				continue;
			}

			rows++;
			var prefix = match.Groups[1].Value[..4];
			ids[prefix].Add(int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
			var cells = line.Split('|');
			Assert.True(cells.Length >= 10, $"Incomplete delegate corpus row: {match.Groups[1].Value}.");
			for (var index = 2; index < 9; index++)
			{
				Assert.False(string.IsNullOrWhiteSpace(cells[index]), $"Empty delegate corpus cell for {match.Groups[1].Value}.");
			}

			Assert.Contains("Passed", cells[8], StringComparison.Ordinal);
		}

		Assert.Equal(56, ids["SD-D"].Count);
		Assert.Equal(202, ids["SD-T"].Count);
		Assert.Equal(54, ids["SD-V"].Count);
		Assert.Equal(101, ids["SD-I"].Count);
		Assert.Equal(413, rows);
		Assert.Equal(Enumerable.Range(1, 56), ids["SD-D"].Order());
		Assert.Equal(Enumerable.Range(1, 202), ids["SD-T"].Order());
		Assert.Equal(Enumerable.Range(1, 54), ids["SD-V"].Order());
		Assert.Equal(Enumerable.Range(1, 101), ids["SD-I"].Order());
	}

	/// <summary>
	/// The acceptance record includes INC 08 architecture evidence without
	/// closing INC 08 before INC 09 and INC 10 are implemented and verified.
	/// </summary>
	[Fact]
	public void Inc08ArchitectureEvidenceRecordedWithoutClosingInc08()
	{
		var document = ReadAcceptanceRecord();
		for (var number = 1; number <= 24; number++)
		{
			Assert.Contains($"DP{number:00}", document, StringComparison.Ordinal);
		}

		Assert.Contains("INC 08 remains open until final acceptance after INC 09 and INC 10", document, StringComparison.Ordinal);
		Assert.Contains("Architecture evidence only at INC 11.8/M6", document, StringComparison.Ordinal);
		Assert.Contains("final INC 08 closure deferred", document, StringComparison.Ordinal);
		Assert.Contains("rerun DP01–DP24", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// The acceptance record contains the full seven-project Debug and Release
	/// results with explicit skip and baseline-fixture disposition.
	/// </summary>
	[Fact]
	public void FullSevenProjectGateRecordedWithSkips()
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

		Assert.Contains("| Debug |", document, StringComparison.Ordinal);
		Assert.Contains("| Release |", document, StringComparison.Ordinal);
		Assert.Contains("Debug passed", document, StringComparison.Ordinal);
		Assert.Contains("Release passed", document, StringComparison.Ordinal);
		Assert.Contains("Skip reasons", document, StringComparison.Ordinal);
		Assert.Contains("Linux x64 native CI job is absent", document, StringComparison.Ordinal);
		Assert.Contains("metadata-only", document, StringComparison.Ordinal);
		Assert.Contains("LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_Returns_TheAggregateFields", document, StringComparison.Ordinal);
		Assert.Contains("environment-only", document, StringComparison.Ordinal);
		Assert.Contains("not skipped or masked", document, StringComparison.Ordinal);
		Assert.Contains("Optionals/OptionalRefNpo.cvl", document, StringComparison.Ordinal);
		Assert.Contains("Optionals/OptionalIsPattern.cvl", document, StringComparison.Ordinal);
		Assert.Contains("RunConfiguration.TestSessionTimeout=1800000", document, StringComparison.Ordinal);
		Assert.Contains("trx", document, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// The acceptance record and migration record pin the exact execution SHA
	/// and disclose that the I9 evidence remains uncommitted on top of it.
	/// </summary>
	[Fact]
	public void FinalAcceptanceRecordMatchesExactTestedSha()
	{
		var document = ReadAcceptanceRecord();
		var migration = ReadText("docs/architecture/INC11.8-LegacyAuthorityMigration.md");
		Assert.Contains(ExecutionSha, document, StringComparison.Ordinal);
		Assert.Contains(ExecutionSha, migration, StringComparison.Ordinal);
		Assert.Contains("Execution SHA (committed HEAD)", document, StringComparison.Ordinal);
		Assert.Contains("I9 evidence", document, StringComparison.Ordinal);
		Assert.Contains("uncommitted", document, StringComparison.OrdinalIgnoreCase);
	}

	private static string FindRow(string document, string token)
	{
		return document.Split('\n').First(line => line.Contains(token, StringComparison.Ordinal));
	}

	private static string ReadAcceptanceRecord()
	{
		return ReadText("docs/architecture/INC11.8-Acceptance.md");
	}

	private static string ReadText(string relativePath)
	{
		return File.ReadAllText(Path.Combine(FindRepositoryRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar)));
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
