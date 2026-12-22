using System.Text.RegularExpressions;
using Cvolo.Analysis;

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
		var files = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).ToArray();
		Assert.NotEmpty(files);

		foreach (var file in files)
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("ResolvedCalls", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolvedDelegateCalls", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolvedBinaryExpressions", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResolvedAssignments", source, StringComparison.Ordinal);
			Assert.DoesNotContain("GetCallSelection", source, StringComparison.Ordinal);
			Assert.DoesNotContain("DeclarationIndex.ResultTypes", source, StringComparison.Ordinal);
			Assert.False(
				LegacyMapMutation.IsMatch(source),
				$"Legacy resolved map mutation remains in {Path.GetRelativePath(root, file)}.");
		}

		var optionalChainSource = File.ReadAllText(Path.Combine(
			emitterRoot, "Codegen", "Emitters", "ExpressionEmitter.cs"));
		Assert.Contains("RegisterSynthesizedCall", optionalChainSource, StringComparison.Ordinal);
		Assert.Contains("RegisterSynthesizedDelegateCall", optionalChainSource, StringComparison.Ordinal);
		Assert.Contains("UnregisterSynthesizedCall", optionalChainSource, StringComparison.Ordinal);
	}

	[Fact]
	public void EmitterTypeResolverHasNoSyntaxOrIntegerFallbacks()
	{
		var root = FindRepositoryRoot();
		var source = File.ReadAllText(Path.Combine(
			root, "src", "Cvolo.Emitter.LLVM", "Codegen", "Values", "ExpressionTypeResolver.cs"));

		Assert.DoesNotContain("?? TypeSymbol.Int", source, StringComparison.Ordinal);
		Assert.DoesNotContain("_ => TypeSymbol.Int", source, StringComparison.Ordinal);
		Assert.DoesNotContain("FindOperatorOverload", source, StringComparison.Ordinal);
		Assert.DoesNotContain("ResolveFunctionName", source, StringComparison.Ordinal);
		Assert.DoesNotContain("FunctionReturnTypes.TryGetValue", source, StringComparison.Ordinal);
		Assert.Contains("GetHirCall", source, StringComparison.Ordinal);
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
