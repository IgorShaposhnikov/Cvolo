using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Guards the retirement of legacy source-map authority from HIR binding,
/// validation, lowering and emission. Selected bound facts remain revision
/// local and are never replaced by an emitter-side source-map fallback.
/// </summary>
public sealed class HirSourceMapRetirementTests
{
	private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>
	/// Scalar HIR binding consumes published plans and bound selections rather
	/// than re-entering legacy source-resolution gates or emitter lookups.
	/// </summary>
	[Fact]
	public void ScalarHirBuilderConsumesNoResolvedMaps()
	{
		var root = FindRepositoryRoot();
		var builder = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "HIR", "ScalarHirBuilder.cs"));
		foreach (var forbidden in new[]
		{
			"RequireLegacySourceResolution",
			"DisableLegacySourceResolution",
			"EnableLegacySourceResolution",
			"TryGetEmitterCallTarget",
			"TryGetEmitterDelegateCallTarget",
			"TryGetEmitterBinaryExpression",
			"TryGetEmitterAssignment",
			"GetEffectiveConstructorArguments"
		})
		{
			Assert.DoesNotContain(forbidden, builder, StringComparison.Ordinal);
		}

		var resolution = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "BindingContext.HirResolution.cs"));
		foreach (var forbidden in new[]
		{
			"TryGetEmitterCallTarget",
			"TryGetEmitterDelegateCallTarget",
			"TryGetEmitterBinaryExpression",
			"TryGetEmitterAssignment",
			"RequireLegacySourceResolution",
			"ResolvedCalls.TryGetValue",
			"ResolvedDelegateCalls.TryGetValue"
		})
		{
			Assert.DoesNotContain(forbidden, resolution, StringComparison.Ordinal);
		}
	}

	/// <summary>
	/// Removed compatibility gates stay absent from the binding context, no
	/// mutable resolved map remains on the context, and every retired map entry
	/// keeps an explicit typed HIR/MIR replacement gate.
	/// </summary>
	[Fact]
	public void ResolvedMapsAreRemovedOrSyntacticOnly()
	{
		Assert.Null(typeof(BindingContext).GetMethod("DisableLegacySourceResolution", AllInstance));
		Assert.Null(typeof(BindingContext).GetMethod("EnableLegacySourceResolution", AllInstance));
		Assert.Null(typeof(BindingContext).GetMethod("RequireLegacySourceResolution", AllInstance));
		Assert.Null(typeof(BindingContext).GetProperty("LegacySourceResolutionEnabled", AllInstance));
		Assert.DoesNotContain(typeof(BindingContext).GetMethods(AllInstance), method => method.Name.StartsWith("TryGetCompatibility", StringComparison.Ordinal));

		var remaining = typeof(BindingContext).GetProperties(AllInstance)
			.Where(property => property.Name.StartsWith("Resolved", StringComparison.Ordinal) && property.GetIndexParameters().Length == 0)
			.Select(property => property.Name)
			.ToArray();
		Assert.Empty(remaining);
		Assert.Empty(typeof(BindingContext).GetFields(AllInstance)
			.Where(field => field.Name.StartsWith("Resolved", StringComparison.Ordinal)));
		Assert.NotEmpty(HirResolvedMapLedger.Entries);
		Assert.All(HirResolvedMapLedger.Entries, entry => Assert.True(HirResolvedMapLedger.IsOwnershipMapRetirementGated(entry) || !HirResolvedMapLedger.OwnershipMapNames.Contains(entry.Name)));
	}

	/// <summary>
	/// Missing HIR call selection is an explicit failure and never falls back
	/// to a legacy source call map.
	/// </summary>
	[Fact]
	public void MissingHirSelectionDoesNotFallbackToSourceMap()
	{
		var root = FindRepositoryRoot();
		var resolution = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "BindingContext.HirResolution.cs"));
		Assert.DoesNotContain("ResolvedCalls", resolution, StringComparison.Ordinal);
		Assert.DoesNotContain("ResolvedDelegateCalls", resolution, StringComparison.Ordinal);
		Assert.DoesNotContain("TryGetEmitter", resolution, StringComparison.Ordinal);

		var arguments = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "BindingContext.CallArguments.cs"));
		Assert.Contains("GetSelectedInvocation", arguments, StringComparison.Ordinal);
		Assert.Contains("HirCallSelection", arguments, StringComparison.Ordinal);
		Assert.Contains("GetCallSelection", arguments, StringComparison.Ordinal);
		Assert.Contains("GetEffectiveCallArguments", arguments, StringComparison.Ordinal);
	}

	/// <summary>
	/// Effective argument lists come from the same selected invocation query
	/// that publishes HIR call selection and edits only changed targets cause
	/// the prior selection to be withdrawn.
	/// </summary>
	[Fact]
	public void EffectiveArgumentsComeFromBoundQuery()
	{
		var root = FindRepositoryRoot();
		var arguments = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "BindingContext.CallArguments.cs"));
		Assert.Contains("_selectedInvocations", arguments, StringComparison.Ordinal);
		Assert.Contains("public IReadOnlyList<ExpressionSyntax> GetEffectiveCallArguments(CallExpressionSyntax call)", arguments, StringComparison.Ordinal);
		Assert.Contains("return invocation.Arguments;", arguments, StringComparison.Ordinal);
		Assert.Contains("SelectedInvocation? GetSelectedInvocation(CallExpressionSyntax call)", arguments, StringComparison.Ordinal);
		Assert.Contains("GetCallSelection", arguments, StringComparison.Ordinal);

		var driver = File.ReadAllText(Path.Combine(root, "src", "Cvolo", "Drivers", "CompilerDriver.cs"));
		Assert.Contains("GetEffectiveCallArguments", driver, StringComparison.Ordinal);
		Assert.Contains("GetEffectiveConstructorArguments", driver, StringComparison.Ordinal);
	}

	/// <summary>
	/// Validation and selected try planning keep one authority per rule and
	/// no longer predict Result payloads from declaration names or syntax.
	/// </summary>
	[Fact]
	public void ValidationRulesRemainSingleAuthority()
	{
		var root = FindRepositoryRoot();
		var validator = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "Passes", "Validation", "StatementValidator.cs"));
		var binder = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "BindingContext.cs"));
		var rewriter = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Syntax", "Rewriters", "TryCatchRewriter.cs"));
		foreach (var source in new[] { validator, binder, rewriter })
		{
			Assert.DoesNotContain("DeclarationIndex.ResultTypes", source, StringComparison.Ordinal);
			Assert.DoesNotContain(".ResultTypes(", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResultErrorType", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResultOkType", source, StringComparison.Ordinal);
		}

		Assert.Contains("new ResultTryBinder(context, tryStmt)", validator, StringComparison.Ordinal);
		Assert.Contains("context.PublishTryPlan", validator, StringComparison.Ordinal);
		Assert.Contains("GetTryPlan", File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "HIR", "ScalarHirBuilder.cs")), StringComparison.Ordinal);
	}

	/// <summary>
	/// Generic templates retain their nondependent obligations before any
	/// concrete substitution is checked and both acceptance guards stay wired.
	/// </summary>
	[Fact]
	public void GenericTemplateNondependentChecksSurviveConcreteChecks()
	{
		var root = FindRepositoryRoot();
		var ownership = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Tests", "MIR", "MirOwnershipRetirementTests.cs"));
		Assert.Contains("GenericTemplateKeepsNondependentObligations", ownership, StringComparison.Ordinal);
		Assert.Contains("ConcreteSubstitutionChecksOwnership", ownership, StringComparison.Ordinal);

		var safety = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "Passes", "SafetyPass.cs"));
		Assert.Contains("GenericParameters.Count == 0", safety, StringComparison.Ordinal);
		Assert.Contains("MonomorphizedFunctionDecls", safety, StringComparison.Ordinal);
	}

	/// <summary>
	/// Production emitters and syntax printers contain no source-map reads and
	/// no legacy binding-context, prepared-compilation or resolved-map aliases.
	/// </summary>
	[Fact]
	public void SourceMapLedgerHasNoExecutableConsumer()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var resolvedPattern = new Regex(@"\bResolved[A-Za-z0-9_]*\b", RegexOptions.CultureInvariant);
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !IsBuildOutput(file)))
		{
			var source = File.ReadAllText(file);
			Assert.False(resolvedPattern.IsMatch(source), $"Resolved* identifier remains in {Path.GetRelativePath(root, file)}.");
			Assert.DoesNotContain("RequireLegacySourceResolution", source, StringComparison.Ordinal);
			Assert.DoesNotContain("TryGetEmitter", source, StringComparison.Ordinal);
		}

		var printer = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Core", "AST", "CvoloSourcePrinter.cs"));
		Assert.Contains("PrintLowered", printer, StringComparison.Ordinal);
		Assert.DoesNotContain("RegisterCompilerGeneratedBinaryExpression", printer, StringComparison.Ordinal);
	}

	private static bool IsBuildOutput(string file)
	{
		return file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
			|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Analysis")))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}
}
