using System.Reflection;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Guards the consumer cutover boundary: executable emission must not mutate
/// legacy binding maps or re-resolve calls/operators from source syntax, and
/// editor type resolution must not fabricate fallback types for recovery.
/// </summary>
public sealed class HirConsumerBoundaryTests
{
	private static readonly Regex LegacyMapMutation = new(
		@"\bResolved[A-Za-z0-9_]*\s*(?:\[[^\]]+\]\s*=|\.(?:Remove|Clear|Add)\s*\()",
		RegexOptions.Compiled);

	[Fact]
	public void LlvmEmitterHasNoLegacyCallOrMapAuthority()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var files = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			.ToArray();
		Assert.NotEmpty(files);
		var resolvedToken = new Regex(@"\bResolved[A-Za-z0-9_]*\b", RegexOptions.CultureInvariant);

		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			var match = resolvedToken.Match(source);
			Assert.False(match.Success,
				$"Emitter still reads source-resolved authority '{match.Value}' in {Path.GetRelativePath(root, file)}.");
			Assert.DoesNotContain("GetCallSelection", source, StringComparison.Ordinal);
			Assert.DoesNotContain("DeclarationIndex.ResultTypes", source, StringComparison.Ordinal);
			Assert.DoesNotContain("TryGetEmitterCallTarget", source, StringComparison.Ordinal);
			Assert.DoesNotContain("TryGetEmitterDelegateCallTarget", source, StringComparison.Ordinal);
			Assert.DoesNotContain("GetEffectiveCallArguments", source, StringComparison.Ordinal);
			Assert.DoesNotContain("RequireFormatterReceiver", source, StringComparison.Ordinal);
			Assert.DoesNotContain("RegisterSynthesizedCall", source, StringComparison.Ordinal);
			Assert.DoesNotContain("TryGetCallTarget", source, StringComparison.Ordinal);
			Assert.DoesNotContain("BindingContext", source, StringComparison.Ordinal);
			Assert.DoesNotContain("PreparedExecutableCompilation", source, StringComparison.Ordinal);
		}

		var callSource = File.ReadAllText(Path.Combine(emitterRoot, "Codegen", "Emitters", "CallEmitter.cs"));
		Assert.Contains("EmitSelectedIntrinsic", callSource, StringComparison.Ordinal);
		var mirBodySource = File.ReadAllText(Path.Combine(emitterRoot, "Codegen", "Emitters", "MirScalarBodyEmitter.cs"));
		Assert.Contains("PhysicalContracts", mirBodySource, StringComparison.Ordinal);
	}

	[Fact]
	public void EmitterTypeResolverHasNoSyntaxOrIntegerFallbacks()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var files = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			.ToArray();
		Assert.NotEmpty(files);
		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("?? TypeSymbol.Int", source, StringComparison.Ordinal);
			Assert.DoesNotContain("_ => TypeSymbol.Int", source, StringComparison.Ordinal);
			Assert.DoesNotContain("FindOperatorOverload", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolveFunctionName", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolvedStructTypeName", source, StringComparison.Ordinal);
			Assert.DoesNotContain("FunctionReturnTypes.TryGetValue", source, StringComparison.Ordinal);
		}

		Assert.False(File.Exists(Path.Combine(emitterRoot, "Codegen", "Values", "ExpressionTypeResolver.cs")));
		Assert.Contains("TryGetAbi", File.ReadAllText(Path.Combine(emitterRoot, "Codegen", "CodegenContext.cs")), StringComparison.Ordinal);
	}

	[Fact]
	public void CompletionTypeResolverHasNoRecoveryTypeFabrication()
	{
		var root = FindRepositoryRoot();
		var source = File.ReadAllText(Path.Combine(
			root, "src", "Cvolo.Analysis", "Completion", "ExpressionTypeResolver.cs"));

		Assert.DoesNotContain("?? TypeSymbol.Int", source, StringComparison.Ordinal);
		Assert.DoesNotContain("_ => TypeSymbol.Int", source, StringComparison.Ordinal);
		Assert.DoesNotContain("ResolvedCalls", source, StringComparison.Ordinal);
		Assert.DoesNotContain("ResolvedDelegateCalls", source, StringComparison.Ordinal);
		Assert.DoesNotContain("GetCallSelection", source, StringComparison.Ordinal);
		Assert.Contains("GetHirCall", source, StringComparison.Ordinal);
	}

	[Fact]
	public void ToolingInspectionServicesUseSharedPublicationFactsOnly()
	{
		var root = FindRepositoryRoot();
		var toolingRoot = Path.Combine(root, "src", "Cvolo.Compiler.Tooling");
		var hir = File.ReadAllText(Path.Combine(toolingRoot, "Internal", "HirDumpService.cs"));
		var mir = File.ReadAllText(Path.Combine(toolingRoot, "Internal", "MirDumpService.cs"));
		var binderAdapter = File.ReadAllText(Path.Combine(toolingRoot, "Internal", "BinderAdapter.cs"));
		var workspaceInputs = File.ReadAllText(Path.Combine(toolingRoot, "Internal", "WorkspaceSemanticInputs.cs"));
		Assert.Contains("SemanticSnapshot", hir, StringComparison.Ordinal);
		Assert.Contains("GetBoundBody", hir, StringComparison.Ordinal);
		Assert.Contains("SemanticSnapshot", mir, StringComparison.Ordinal);
		Assert.Contains("GetInspectionMir", mir, StringComparison.Ordinal);
		Assert.DoesNotContain("BinderContext", hir, StringComparison.Ordinal);
		Assert.DoesNotContain("BinderContext", mir, StringComparison.Ordinal);
		Assert.DoesNotContain("MirLowerer", mir, StringComparison.Ordinal);
		Assert.DoesNotContain("MirCallEffects.Analyze", mir, StringComparison.Ordinal);
		Assert.DoesNotContain("new Binder(", binderAdapter, StringComparison.Ordinal);
		Assert.Contains("RegisterWorkspacePackages", binderAdapter, StringComparison.Ordinal);
		Assert.Contains("CompilationSession.CaptureWorkspaceRevision", workspaceInputs, StringComparison.Ordinal);
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("new Binder(", source, StringComparison.Ordinal);
			Assert.DoesNotContain("new Binder (", source, StringComparison.Ordinal);
			Assert.DoesNotContain("CompilationInputDomain.CreateSnapshot", source, StringComparison.Ordinal);
		}
	}

	[Fact]
	public void ToolingServicesUsePublishedHirSelectionsOnly()
	{
		var root = FindRepositoryRoot();
		var toolingRoot = Path.Combine(root, "src", "Cvolo.Compiler.Tooling");
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("GetCallSelection", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolvedCalls", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolvedDelegateCalls", source, StringComparison.Ordinal);
		}

		var inlay = File.ReadAllText(Path.Combine(toolingRoot, "Internal", "InlayHintService.cs"));
		var signature = File.ReadAllText(Path.Combine(toolingRoot, "Internal", "SignatureHelpService.cs"));
		Assert.Contains("GetHirCall", inlay, StringComparison.Ordinal);
		Assert.Contains("GetHirCall", signature, StringComparison.Ordinal);
	}

	[Fact]
	public void AnalysisAssemblyDoesNotDependOnEmitterAssemblies()
	{
		var referenced = typeof(BindingContext).Assembly.GetReferencedAssemblies()
			.Select(assembly => assembly.Name ?? string.Empty)
			.ToArray();
		Assert.DoesNotContain(referenced, name => name.Contains("Emitter", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void EmitterResolvedMapReadsAreInventoriedForRetirement()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
		var bindingMapNames = typeof(BindingContext).GetProperties(flags)
			.Where(property => property.Name.StartsWith("Resolved", StringComparison.Ordinal)
				&& property.GetIndexParameters().Length == 0)
			.Select(property => property.Name)
			.Concat(typeof(BindingContext).GetFields(flags)
				.Where(field => field.Name.StartsWith("Resolved", StringComparison.Ordinal))
				.Select(field => field.Name))
			.ToHashSet(StringComparer.Ordinal);
		var ledgerNames = MirRetirementLedger.Entries
			.Select(entry => entry.Helper)
			.ToHashSet(StringComparer.Ordinal);
		var manifestNames = HirResolvedMapLedger.Entries
			.Select(entry => entry.Name)
			.ToHashSet(StringComparer.Ordinal);
		var resolvedToken = new Regex(@"\bResolved[A-Za-z0-9_]*\b", RegexOptions.CultureInvariant);
		var foundMapNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories))
		{
			if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				|| file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			{
				continue;
			}

			var source = File.ReadAllText(file);
			foreach (Match match in resolvedToken.Matches(source))
			{
				if (bindingMapNames.Contains(match.Value) || manifestNames.Contains(match.Value))
				{
					foundMapNames.Add(match.Value);
				}
			}
		}

		Assert.Empty(foundMapNames);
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
