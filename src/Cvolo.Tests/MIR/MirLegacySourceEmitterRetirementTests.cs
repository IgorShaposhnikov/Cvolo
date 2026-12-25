using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.MIR;
using Cvolo.Emitter.LLVM;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Guards deletion of the legacy AST/prepared emitter entry, the legacy
/// source-resolution compatibility gate and the legacy inference opt-in from
/// all production consumers and tests.
/// </summary>
public sealed class MirLegacySourceEmitterRetirementTests
{
	private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>
	/// No public emitter entry accepts syntax or a mutable prepared
	/// compilation; only the verified capability is specific enough to emit.
	/// </summary>
	[Fact]
	public void LegacyAstEmitterEntryIsRemovedFromProductionAPI()
	{
		Assert.Empty(typeof(CodeGenerator).GetMethods(AllInstance).Where(method =>
			method.Name == "Emit"
			&& method.GetParameters().Length > 0
			&& method.GetParameters()[0].ParameterType != typeof(VerifiedModule)));
		Assert.Empty(typeof(CodeGenerator).GetMethods(AllInstance).Where(method =>
			method.Name is "EmitCore" or "EmitScalarMirForParity" or "EmitPrepared" or "EmitSyntax"));
		Assert.Null(typeof(CodeGenerator).GetMethod("Emit",
			AllInstance, null, [typeof(PreparedExecutableCompilation), typeof(Cvolo.Core.Diagnostics.CompilationContext)], null));

		var emit = Assert.Single(typeof(IEmitter).GetMethods());
		Assert.Equal("Emit", emit.Name);
		Assert.Equal(typeof(VerifiedModule), emit.GetParameters()[0].ParameterType);
	}

	/// <summary>
	/// The legacy source-resolution gate is deleted rather than left defaulted
	/// open, and no binding context member can toggle it.
	/// </summary>
	[Fact]
	public void LegacyResolutionOptInDefaultIsFailClosedOrRemoved()
	{
		Assert.Null(typeof(BindingContext).GetMethod("RequireLegacySourceResolution", AllInstance | AllStatic));
		Assert.Null(typeof(BindingContext).GetMethod("DisableLegacySourceResolution", AllInstance | AllStatic));
		Assert.Null(typeof(BindingContext).GetMethod("EnableLegacySourceResolution", AllInstance | AllStatic));
		Assert.Null(typeof(BindingContext).GetProperty("LegacySourceResolutionEnabled", AllInstance | AllStatic));
		Assert.Empty(typeof(BindingContext).GetFields(AllInstance | AllStatic).Where(field =>
			field.Name.Contains("legacySourceResolution", StringComparison.OrdinalIgnoreCase)));
		Assert.True(MirRetirementLedger.IsRetired("RequireLegacySourceResolution"));
		Assert.True(MirRetirementLedger.IsRetired("MirLegacyInferenceOptIn"));
	}

	/// <summary>
	/// Production binder and analysis code never references the removed
	/// legacy inference token or compatibility entry points.
	/// </summary>
	[Fact]
	public void LegacyInferenceIsNotReachableFromProductionBinder()
	{
		Assert.Null(typeof(MirLowerer).Assembly.GetType("Cvolo.Analysis.MIR.MirLegacyInferenceOptIn"));
		Assert.Empty(typeof(MirLowerer).GetMethods(AllStatic | AllInstance).Where(method =>
			method.Name is "InferBackingTransfers" or "InferPrivateBackingReleases"));

		var root = FindRepositoryRoot();
		var forbidden = new Regex(
			@"\b(?:MirLegacyInferenceOptIn|InferBackingTransfers|InferPrivateBackingReleases|RequireLegacySourceResolution|DisableLegacySourceResolution|EnableLegacySourceResolution|LegacySourceResolutionEnabled)\b",
			RegexOptions.CultureInvariant);
		var ledger = Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Verification", "MirEffectRevisionBoundary.cs");
		foreach (var file in EnumerateProductionSources(root))
		{
			if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(ledger), StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			var match = forbidden.Match(File.ReadAllText(file));
			Assert.False(match.Success, $"Legacy inference/source-resolution symbol '{match.Value}' remains in {Path.GetRelativePath(root, file)}.");
		}
	}

	/// <summary>
	/// Production consumers call only the verified inference methods and never
	/// the retired compatibility wrappers.
	/// </summary>
	[Fact]
	public void NoProductionConsumerCallsInferBackingTransfersOrPrivateRelease()
	{
		var root = FindRepositoryRoot();
		var legacyCall = new Regex(
			@"(?:\.|\b)Infer(?:BackingTransfers|PrivateBackingReleases)\s*\(",
			RegexOptions.CultureInvariant);
		foreach (var file in EnumerateProductionSources(root))
		{
			if (Path.GetFileName(file).Equals("MirEffectRevisionBoundary.cs", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			var match = legacyCall.Match(File.ReadAllText(file));
			Assert.False(match.Success, $"Legacy inference call remains in {Path.GetRelativePath(root, file)}.");
		}

		var bodyAnalysis = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "BindingContext.BodyAnalysis.cs"));
		Assert.Contains("InferVerifiedBackingTransfers", bodyAnalysis, StringComparison.Ordinal);
		Assert.Contains("InferVerifiedPrivateBackingReleases", bodyAnalysis, StringComparison.Ordinal);
	}

	/// <summary>
	/// VerifiedModule is the only executable emitter input on every production
	/// emission path.
	/// </summary>
	[Fact]
	public void VerifiedModuleIsTheOnlyExecutableEmitterInput()
	{
		var root = FindRepositoryRoot();
		var driver = File.ReadAllText(Path.Combine(root, "src", "Cvolo", "Drivers", "CompilerDriver.cs"));
		var pack = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Packaging", "PackCompilation.cs"));
		Assert.Contains("emitter.Emit(verifiedEmission,", driver, StringComparison.Ordinal);
		Assert.Contains("emitter.Emit(verifiedModule,", pack, StringComparison.Ordinal);
		Assert.DoesNotContain("emitter.Emit(executable", driver, StringComparison.Ordinal);
		Assert.DoesNotContain("emitter.Emit(executable", pack, StringComparison.Ordinal);
		Assert.DoesNotContain("EmitCore", driver, StringComparison.Ordinal);
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitCore", AllInstance | AllStatic));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity", AllInstance | AllStatic));
	}

	/// <summary>
	/// No differential legacy harness can be selected by production
	/// configuration; the emitter source contains only verified physical paths.
	/// </summary>
	[Fact]
	public void DifferentialLegacyHarnessIsNotProductionSelectable()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var forbidden = new Regex(
			@"\b(?:EmitCore|EmitScalarMirForParity|EmitPrepared|EmitSyntax|LegacySourceResolutionEnabled|OwnershipTransferFunction|skipHeapFree)\b",
			RegexOptions.CultureInvariant);
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).Where(file => !IsBuildOutput(file)))
		{
			var match = forbidden.Match(File.ReadAllText(file));
			Assert.False(match.Success, $"Legacy emitter path '{match.Value}' remains in {Path.GetRelativePath(root, file)}.");
		}

		Assert.Contains("IEmitter", File.ReadAllText(Path.Combine(emitterRoot, "CodeGenerator.cs")), StringComparison.Ordinal);
		Assert.DoesNotContain("BindingContext", File.ReadAllText(Path.Combine(emitterRoot, "CodeGenerator.cs")), StringComparison.Ordinal);
	}

	private static IEnumerable<string> EnumerateProductionSources(string root)
	{
		var sourceRoot = Path.Combine(root, "src");
		foreach (var directory in Directory.EnumerateDirectories(sourceRoot, "Cvolo*", SearchOption.TopDirectoryOnly))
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
