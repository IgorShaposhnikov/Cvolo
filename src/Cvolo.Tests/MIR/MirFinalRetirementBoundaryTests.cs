using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Emitter.LLVM;
using Binder = Cvolo.Analysis.Binder;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Final strict retirement, dependency and API boundary guards proving one
/// production executable pipeline through VerifiedModule and the shared
/// managed compilation/query session.
/// </summary>
public sealed class MirFinalRetirementBoundaryTests
{
	private static readonly string[] ExcludedFeatureMarkers =
	[
		"PackageAliasSyntax",
		"PackageAliasGrammar",
		"SharedRefvar",
		"SharedRefVar",
		"ReferenceCounted",
		"GarbageCollector",
		"CompileTimeExecut",
		"ConstGeneric",
		"ConstPackGeneric",
		"PackGeneric",
		"ReflectionFeature",
		"ReflectionSyntax",
		"TheoremProver",
		"NewEra",
		"RuntimeLock"
	];

	private static readonly string[] OwnershipMapNames =
	[
		"ResolvedAssignments",
		"ResolvedWholeOwnerMoves",
		"ResolvedConditionalArrayResults",
		"ResolvedOwnedProjectionMoves",
		"ResolvedIsLiveQueries",
		"ResolvedCapturedIndexLoans",
		"ResolvedDynamicMoves",
		"ResolvedReferenceRebinds",
		"ResolvedDeclarationMoves"
	];

	/// <summary>
	/// The production emitter accepts only VerifiedModule on its sole entry
	/// point, and driver/package production call it with verified values only.
	/// </summary>
	[Fact]
	public void ProductionEmitterAcceptsOnlyVerifiedModule()
	{
		var emit = typeof(CodeGenerator)
			.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(method => method.Name == "Emit")
			.ToArray();
		var single = Assert.Single(emit);
		Assert.Equal(typeof(VerifiedModule), single.GetParameters()[0].ParameterType);
		var interfaceEmit = Assert.Single(typeof(IEmitter).GetMethods(BindingFlags.Instance | BindingFlags.Public));
		Assert.Equal(typeof(VerifiedModule), interfaceEmit.GetParameters()[0].ParameterType);

		var root = FindRepositoryRoot();
		var driver = ReadText("src/Cvolo/Drivers/CompilerDriver.cs");
		var pack = ReadText("src/Cvolo.Packaging/PackCompilation.cs");
		Assert.Contains("emitter.Emit(verifiedEmission,", driver, StringComparison.Ordinal);
		Assert.Contains("emitter.Emit(verifiedModule,", pack, StringComparison.Ordinal);
		Assert.DoesNotContain("emitter.Emit(executable", driver, StringComparison.Ordinal);
		Assert.DoesNotContain("emitter.Emit(executable", pack, StringComparison.Ordinal);
		var document = ReadAcceptanceRecord();
		Assert.Contains("VerifiedModule", document, StringComparison.Ordinal);
		Assert.Contains("only production executable emission input", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// Legacy emitter overloads, resolution opt-ins and inference compatibility
	/// wrappers are absent from production APIs and production source.
	/// </summary>
	[Fact]
	public void LegacyEmitterAndResolutionOptInAreAbsentFromProduction()
	{
		const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitCore", all));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity", all));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitPrepared", all));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitSyntax", all));
		Assert.Null(typeof(BindingContext).GetMethod("RequireLegacySourceResolution", all));
		Assert.Null(typeof(BindingContext).GetMethod("DisableLegacySourceResolution", all));
		Assert.Null(typeof(BindingContext).GetMethod("EnableLegacySourceResolution", all));
		Assert.Null(typeof(BindingContext).GetProperty("LegacySourceResolutionEnabled", all));

		var pattern = new Regex(
			@"\b(?:EmitCore|EmitScalarMirForParity|EmitPrepared|EmitSyntax|RequireLegacySourceResolution|DisableLegacySourceResolution|EnableLegacySourceResolution|LegacySourceResolutionEnabled|MirLegacyInferenceOptIn|InferBackingTransfers|InferPrivateBackingReleases)\b",
			RegexOptions.CultureInvariant);
		foreach (var file in ProductionSources())
		{
			if (Path.GetFileName(file).Equals("MirEffectRevisionBoundary.cs", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			var match = pattern.Match(File.ReadAllText(file));
			Assert.False(match.Success, $"Legacy production symbol '{match.Value}' remains in {file}.");
		}
	}

	/// <summary>
	/// Every resolved map name is explicitly ledgered and no mutable
	/// BindingContext resolved map or emitter/tooling/package semantic consumer
	/// remains in production.
	/// </summary>
	[Fact]
	public void EveryResolvedMapHasNoSemanticConsumer()
	{
		var manifest = ReadText("src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs");
		var names = Regex.Matches(manifest, "Entry\\(\"(Resolved\\w+)\"")
			.Select(match => match.Groups[1].Value)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
		Assert.NotEmpty(names);
		var ledger = ReadText("src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs");
		foreach (var name in names)
		{
			Assert.Contains(name, ledger, StringComparison.Ordinal);
		}

		var members = typeof(BindingContext)
			.GetMembers(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
			.Where(member => member.Name.StartsWith("Resolved", StringComparison.Ordinal))
			.ToArray();
		Assert.Empty(members);

		foreach (var file in Directory.EnumerateFiles(Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM"), "*.cs", SearchOption.AllDirectories)
			.Where(file => !IsBuildOutput(file)))
		{
			var source = File.ReadAllText(file);
			foreach (var name in OwnershipMapNames)
			{
				Assert.DoesNotContain(name, source, StringComparison.Ordinal);
			}
		}
	}

	/// <summary>
	/// Source analyses are not production ownership authority; the only
	/// accepted compatibility debt is syntax diagnostic projection for the
	/// listed analyzers, consuming verified facts and failing closed.
	/// </summary>
	[Fact]
	public void SourceAnalysesAreNotProductionOwnershipAuthority()
	{
		var debt = MirRetirementLedger.Entries
			.Where(entry => entry.Milestone == MirRetirementMilestone.FinalAcceptance)
			.ToArray();
		Assert.NotEmpty(debt);
		foreach (var entry in debt)
		{
			Assert.Equal(MirRetirementDisposition.AdapterTemporary, entry.Disposition);
			Assert.True(entry.ReplacementRequired);
			Assert.Equal(MirRetirementCutoverOwner.DeferredCompatibilityCutover, entry.CutoverOwner);
		}

		var joined = string.Join(" ", debt.Select(entry => $"{entry.Helper} {entry.Owner} {entry.Contract}"));
		foreach (var analyzer in new[] { "DefiniteAssignmentAnalyzer", "OwnershipAnalyzer", "SafetyPass" })
		{
			Assert.Contains(analyzer, joined, StringComparison.Ordinal);
			Assert.Contains(analyzer, ReadAcceptanceRecord(), StringComparison.Ordinal);
		}

		Assert.Contains("FunctionSafetyAnalyzer", ReadAcceptanceRecord(), StringComparison.Ordinal);
		var emitterRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM");
		var escaping = new Regex(@"\b(?:FindEscapingReturnOwners|EscapingReturnOwners|EscapingHeapOwners|CarriesHeapReference)\b", RegexOptions.CultureInvariant);
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).Where(file => !IsBuildOutput(file)))
		{
			Assert.False(escaping.IsMatch(File.ReadAllText(file)), $"Legacy escaping authority remains in {file}.");
		}
	}

	/// <summary>
	/// Project-reference and assembly dependency directions keep analysis and
	/// tooling free of emitter/native/packaging dependencies.
	/// </summary>
	[Fact]
	public void ToolingAndAnalysisDependencyDirectionsAreEnforced()
	{
		var tooling = ReadText("src/Cvolo.Compiler.Tooling/Cvolo.Compiler.Tooling.csproj");
		Assert.Contains("Cvolo.Analysis", tooling, StringComparison.Ordinal);
		Assert.DoesNotContain("Cvolo.Emitter.LLVM", tooling, StringComparison.Ordinal);
		Assert.DoesNotContain("Cvolo.Packaging", tooling, StringComparison.Ordinal);
		Assert.DoesNotContain("Cvolo.CLI.Packages", tooling, StringComparison.Ordinal);
		var analysis = ReadText("src/Cvolo.Analysis/Cvolo.Analysis.csproj");
		var analysisReferences = ProjectReferences(analysis);
		Assert.Equal(
			new[] { "..\\Cvolo.Core\\Cvolo.Core.csproj", "..\\Cvolo.Observability.Abstractions\\Cvolo.Observability.Abstractions.csproj", "..\\Cvolo.Syntax\\Cvolo.Syntax.csproj" },
			analysisReferences.Order(StringComparer.Ordinal).ToArray());
		var emitter = ReadText("src/Cvolo.Emitter.LLVM/Cvolo.Emitter.LLVM.csproj");
		var emitterReferences = ProjectReferences(emitter);
		Assert.All(emitterReferences, reference =>
		{
			Assert.DoesNotContain("Packaging", reference, StringComparison.Ordinal);
			Assert.DoesNotContain("Tooling", reference, StringComparison.Ordinal);
			Assert.DoesNotContain("CLI.Packages", reference, StringComparison.Ordinal);
		});
		var references = typeof(Binder).Assembly.GetReferencedAssemblies().Select(name => name.Name ?? string.Empty).ToArray();
		foreach (var forbidden in new[] { "Cvolo.Emitter.LLVM", "Cvolo.Packaging", "Cvolo.Compiler.Tooling", "Cvolo" })
		{
			Assert.DoesNotContain(forbidden, references, StringComparer.OrdinalIgnoreCase);
		}
	}

	/// <summary>
	/// Semantic correctness does not require a process-wide lock: binding
	/// context has no resolution gate or lock block, and the old observed
	/// binder lock has no production references outside its declaration.
	/// </summary>
	[Fact]
	public void NoGlobalSemanticLockIsRequired()
	{
		var analysisRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Analysis");
		foreach (var file in Directory.EnumerateFiles(analysisRoot, "BindingContext*.cs", SearchOption.AllDirectories))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("ResolutionGate", source, StringComparison.Ordinal);
			Assert.False(Regex.IsMatch(source, @"\block\s*\("), $"BindingContext retains a lock block in {file}.");
		}

		var toolingRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Compiler.Tooling");
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories).Where(file => !IsBuildOutput(file)))
		{
			if (Path.GetFileName(file).Equals("ObservedBinderLock.cs", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			Assert.DoesNotContain("ObservedBinderLock", File.ReadAllText(file), StringComparison.Ordinal);
		}

		Assert.Contains("Process-wide semantic lock is not required", ReadText("docs/architecture/INC11.8-LegacyAuthorityMigration.md"), StringComparison.Ordinal);
	}

	/// <summary>
	/// Generated, imported, source-backed template and global entry paths all
	/// pass through the shared verified publication boundary; package/source
	/// emission cannot run before verified admission.
	/// </summary>
	[Fact]
	public void GeneratedImportedAndTemplatePathsCannotBypassVerification()
	{
		var driver = ReadText("src/Cvolo/Drivers/CompilerDriver.cs");
		var pack = ReadText("src/Cvolo.Packaging/PackCompilation.cs");
		foreach (var source in new[] { driver, pack })
		{
			Assert.Contains("UsesVerifiedModule", source, StringComparison.Ordinal);
			Assert.Contains("Verification.IsAvailable", source, StringComparison.Ordinal);
			Assert.DoesNotContain("emitter.Emit(executable", source, StringComparison.Ordinal);
		}

		Assert.Contains("emitter.Emit(verifiedEmission,", driver, StringComparison.Ordinal);
		Assert.Contains("emitter.Emit(verifiedModule,", pack, StringComparison.Ordinal);
		Assert.DoesNotContain("RequireVerifiedModule", ReadText("src/Cvolo.CLI.Packages/PackCommand.cs"), StringComparison.Ordinal);
		var document = ReadAcceptanceRecord();
		Assert.Contains("SourceAndInstalledPackageDefaultSemanticParity", document, StringComparison.Ordinal);
		Assert.Contains("PackageTemplatePrivateEnvironmentDoesNotCaptureCallerScope", document, StringComparison.Ordinal);
		Assert.Contains("GeneratedBodyVerification", document, StringComparison.Ordinal);
	}

	/// <summary>
	/// Excluded features and Shared/thread/lock/refcount/GC policy seams remain
	/// inactive after the final cutover.
	/// </summary>
	[Fact]
	public void ExcludedFeaturesRemainInactiveAfterCutover()
	{
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		foreach (var file in ProductionSources())
		{
			var source = File.ReadAllText(file);
			foreach (var marker in ExcludedFeatureMarkers)
			{
				Assert.DoesNotContain(marker, source, StringComparison.Ordinal);
			}
		}

		var document = ReadAcceptanceRecord();
		foreach (var exclusion in new[] { "package alias grammar", "reflection", "const generics", "pack generics", "CTFE", "general theorem proving", "New Era feature activation", "new public source syntax", "Shared refvar activation", "runtime locks", "reference counting", "garbage collection" })
		{
			Assert.Contains(exclusion, document, StringComparison.OrdinalIgnoreCase);
		}
	}

	/// <summary>
	/// The final call-site search after deletion finds no legacy emitter,
	/// resolution opt-in, inference adapter or escaping ownership helper in
	/// production sources outside the retirement ledger.
	/// </summary>
	[Fact]
	public void LegacyCallSiteSearchAfterDeletionIsEmpty()
	{
		var pattern = new Regex(
			@"\b(?:EmitCore|EmitScalarMirForParity|EmitPrepared|EmitSyntax|RequireLegacySourceResolution|MirLegacyInferenceOptIn|InferBackingTransfers|InferPrivateBackingReleases|OwnershipTransferFunction|skipHeapFree|ResolvedAssignments|ResolvedWholeOwnerMoves|ResolvedConditionalArrayResults|ResolvedOwnedProjectionMoves|ResolvedIsLiveQueries|ResolvedCapturedIndexLoans|ResolvedDynamicMoves|ResolvedReferenceRebinds|ResolvedDeclarationMoves)\b",
			RegexOptions.CultureInvariant);
		foreach (var file in ProductionSources())
		{
			var fileName = Path.GetFileName(file);
			if (fileName.Equals("MirEffectRevisionBoundary.cs", StringComparison.OrdinalIgnoreCase)
				|| fileName.Equals("HirSyntaxCoverageManifest.cs", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			var match = pattern.Match(File.ReadAllText(file));
			Assert.False(match.Success, $"Legacy call site '{match.Value}' remains in {file}.");
		}

		var document = ReadAcceptanceRecord();
		Assert.Contains("legacy call-site", document, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("have no production semantic consumer", document, StringComparison.Ordinal);
	}

	private static string[] ProjectReferences(string projectFile)
	{
		return Regex.Matches(projectFile, @"ProjectReference\s+Include=""([^""]+)""")
			.Select(match => match.Groups[1].Value)
			.ToArray();
	}

	private static IEnumerable<string> ProductionSources()
	{
		var root = FindRepositoryRoot();
		foreach (var directory in Directory.EnumerateDirectories(Path.Combine(root, "src"), "Cvolo*", SearchOption.TopDirectoryOnly))
		{
			var name = Path.GetFileName(directory);
			if (name.Contains("Tests", StringComparison.OrdinalIgnoreCase)
				|| name.Contains("Benchmarks", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
			{
				if (!IsBuildOutput(file))
				{
					yield return file;
				}
			}
		}
	}

	private static bool IsBuildOutput(string file)
	{
		return file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
			|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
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
