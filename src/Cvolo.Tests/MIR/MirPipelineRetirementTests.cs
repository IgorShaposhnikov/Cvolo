using System.Text.RegularExpressions;
using Cvolo.Analysis;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies the test-support compatibility inventory: every deferred authority
/// names a cutover row with live production consumers, temporary adapters name
/// a retirement milestone, pure syntax navigation stays non-competing, and the
/// retirement ledger types remain out of the production assembly.
/// </summary>
public sealed class MirPipelineRetirementTests
{
	private static readonly Regex EscapingIdentifierPattern = new(
		@"\b[A-Za-z0-9_]*(?:Escap|HeapOwner|HeapReference|ReturnOwner|ReturnOwners|CarriesHeap|ReturnEscape)[A-Za-z0-9_]*\b",
		RegexOptions.Compiled | RegexOptions.CultureInvariant);

	[Fact]
	public void EveryDeferredAuthorityHasCutoverRow()
	{
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.DeferredAuthoritiesAwaitCutover());
		var rowsAwaitingRetirement = MirRetirementLedger.Entries
			.Where(entry => RequiresDeferredCutover(entry.Disposition))
			.ToArray();
		Assert.NotEmpty(rowsAwaitingRetirement);
		Assert.All(rowsAwaitingRetirement, entry =>
		{
			Assert.True(entry.ReplacementRequired, entry.Helper);
			Assert.Equal(MirRetirementCutoverOwner.DeferredCompatibilityCutover, entry.CutoverOwner);
			Assert.NotEqual(MirRetirementMilestone.None, entry.Milestone);
			Assert.False(string.IsNullOrWhiteSpace(entry.Replacement), entry.Helper);
			Assert.False(string.IsNullOrWhiteSpace(entry.RemainingCallSites), entry.Helper);
			Assert.NotEmpty(entry.Consumers);
		});
	}

	[Fact]
	public void EveryProductionConsumerMatchesLedger()
	{
		var root = FindRepositoryRoot();
		var sourceCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in MirRetirementLedger.Entries)
		{
			Assert.False(string.IsNullOrWhiteSpace(entry.Producer), entry.Helper);
			Assert.NotEmpty(entry.Consumers);
			Assert.NotEmpty(entry.RelatedSymbols);
			Assert.All(entry.Consumers, consumer =>
			{
				Assert.StartsWith("src/", consumer, StringComparison.Ordinal);
				Assert.DoesNotContain("/Tests", consumer, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("/Benchmarks", consumer, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("/bin/", consumer, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("/obj/", consumer, StringComparison.OrdinalIgnoreCase);
				var path = Path.Combine(root, consumer.Replace('/', Path.DirectorySeparatorChar));
				Assert.True(File.Exists(path), $"Ledger {entry.Helper} consumer does not exist: {consumer}");
			});

			var matched = entry.Consumers.Any(consumer =>
			{
				if (!sourceCache.TryGetValue(consumer, out var source))
				{
					var path = Path.Combine(root, consumer.Replace('/', Path.DirectorySeparatorChar));
					source = File.ReadAllText(path);
					sourceCache[consumer] = source;
				}

				return entry.RelatedSymbols.Any(symbol => source.Contains(symbol, StringComparison.Ordinal));
			});
			Assert.True(matched, $"No listed consumer contains a tracked symbol for ledger row {entry.Helper}.");
		}
	}

	[Fact]
	public void NoDispositionAppearsInRetiredAndRetainedSets()
	{
		Assert.True(MirRetirementLedger.IsComplete());
		var retiredSet = MirRetirementLedger.Entries
			.Where(entry => RequiresDeferredCutover(entry.Disposition))
			.Select(entry => entry.Helper)
			.ToHashSet(StringComparer.Ordinal);
		var retainedSet = MirRetirementLedger.Entries
			.Where(entry => !RequiresDeferredCutover(entry.Disposition))
			.Select(entry => entry.Helper)
			.ToHashSet(StringComparer.Ordinal);
		Assert.Empty(retiredSet.Intersect(retainedSet, StringComparer.Ordinal));
		Assert.Equal(MirRetirementLedger.Entries.Length, retiredSet.Count + retainedSet.Count);
		Assert.All(MirRetirementLedger.Entries, entry => Assert.True(Enum.IsDefined(entry.Disposition)));
	}

	[Fact]
	public void RetirementLedgerTypesAreAbsentFromProduction()
	{
		var production = typeof(BindingContext).Assembly;
		foreach (var typeName in new[]
		{
			"Cvolo.Analysis.MIR.MirRetirementLedger",
			"Cvolo.Analysis.MIR.MirRetirementLedgerEntry",
			"Cvolo.Analysis.MIR.MirRetirementDisposition",
			"Cvolo.Analysis.MIR.MirRetirementGate",
			"Cvolo.Analysis.MIR.MirRetirementCutoverOwner",
			"Cvolo.Analysis.MIR.MirRetirementMilestone"
		})
		{
			Assert.Null(production.GetType(typeName));
		}
	}

	[Fact]
	public void TemporaryAdaptersHaveRetirementMilestone()
	{
		var temporary = MirRetirementLedger.Entries
			.Where(entry => RequiresDeferredCutover(entry.Disposition))
			.ToArray();
		Assert.NotEmpty(temporary);
		Assert.All(temporary, entry =>
		{
			Assert.True(entry.Milestone is MirRetirementMilestone.SharedSession
				or MirRetirementMilestone.VerifiedBoundary
				or MirRetirementMilestone.LegacySourceRetirement
				or MirRetirementMilestone.FinalAcceptance, entry.Helper);
			Assert.False(string.IsNullOrWhiteSpace(entry.RemainingCallSites), entry.Helper);
			Assert.False(string.IsNullOrWhiteSpace(entry.VerificationBoundary), entry.Helper);
			Assert.False(string.IsNullOrWhiteSpace(entry.TestsAndResults), entry.Helper);
		});
	}

	[Fact]
	public void PureSyntaxIndexesAreDocumentedAsNonCompeting()
	{
		var pureRows = MirRetirementLedger.Entries
			.Where(entry => entry.Disposition == MirRetirementDisposition.RetainedNonCompeting)
			.ToArray();
		Assert.NotEmpty(pureRows);
		var declarationIndex = Assert.Single(pureRows, entry => entry.Helper == "DeclarationIndex");
		Assert.Equal(MirRetirementCutoverOwner.RetainedEngine, declarationIndex.CutoverOwner);
		Assert.False(declarationIndex.ReplacementRequired);
		Assert.Equal(MirRetirementMilestone.None, declarationIndex.Milestone);
		Assert.Contains("syntax", declarationIndex.Contract, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("no callable", declarationIndex.Contract, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("non-competing", declarationIndex.HirMirMapping, StringComparison.OrdinalIgnoreCase);
		Assert.All(pureRows, row =>
		{
			Assert.False(row.ReplacementRequired, row.Helper);
			Assert.Equal(MirRetirementCutoverOwner.RetainedEngine, row.CutoverOwner);
			Assert.Equal(MirRetirementMilestone.None, row.Milestone);
			Assert.False(string.IsNullOrWhiteSpace(row.Contract), row.Helper);
			Assert.False(string.IsNullOrWhiteSpace(row.HirMirMapping), row.Helper);
		});
	}

	[Fact]
	public void EscapingEmitterIdentifiersAreAbsent()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var found = new HashSet<string>(StringComparer.Ordinal);
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories))
		{
			if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			{
				continue;
			}

			var source = File.ReadAllText(file);
			foreach (Match match in EscapingIdentifierPattern.Matches(source))
			{
				found.Add(match.Value);
			}
		}

		Assert.Empty(found);
	}

	private static bool RequiresDeferredCutover(MirRetirementDisposition disposition)
	{
		return disposition is MirRetirementDisposition.Retired
			or MirRetirementDisposition.AdapterTemporary
			or MirRetirementDisposition.NotMigrated;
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
