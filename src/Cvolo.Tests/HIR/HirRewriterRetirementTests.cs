using System.Reflection;
using Cvolo.Analysis;
using Cvolo.Emitter.LLVM;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Guards the syntax-rewriter retirement boundary: post-binding expansion is
/// presentation only, semantic selections come from typed HIR/MIR facts, and
/// synthetic syntax nodes cannot enter verified module emission.
/// </summary>
public sealed class HirRewriterRetirementTests
{
	private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>
	/// The post-binding executable projection only transfers already selected
	/// callable, constructor and try-plan facts into presentation syntax.
	/// </summary>
	[Fact]
	public void PostBindingAstExpansionContainsNoSemanticDecisions()
	{
		var root = FindRepositoryRoot();
		var projection = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "Execution", "ExecutableSourceProjection.cs"));
		foreach (var forbidden in new[]
		{
			"DeclarationIndex",
			"OverloadResolver",
			"ResolveType(",
			"GetCallSelection",
			"ResolvedCalls",
			"ResolvedDelegateCalls",
			"DeferRewriter",
			"StringInterpolationRewriter",
			"OptionalSyntaxRewriter",
			"ForeachLoweringRewriter",
			"TryCatchRewriter",
			"SelectedTryLowering",
			"GetExecutableTry",
			"GetExecutableCatchStatements",
			"RegisterCompilerGeneratedBinaryExpression",
			"RecordExecutionDeclaration",
			"ResultTryBinder"
		})
		{
			Assert.DoesNotContain(forbidden, projection, StringComparison.Ordinal);
		}

		Assert.Contains("InterpolatedStringSyntaxNormalizer", projection, StringComparison.Ordinal);
		Assert.Contains("ValidateFinallyBodies", projection, StringComparison.Ordinal);
		Assert.False(File.Exists(Path.Combine(root, "src", "Cvolo.Analysis", "Passes", "Validation", "SelectedExecutionProjector.cs")));
		foreach (var path in new[]
		{
			Path.Combine("src", "Cvolo.Analysis", "Passes", "Validation", "StatementValidator.cs"),
			Path.Combine("src", "Cvolo.Analysis", "Passes", "Validation", "ResultTryBinder.cs"),
			Path.Combine("src", "Cvolo.Analysis", "BindingContext.TryBinding.cs")
		})
		{
			var source = File.ReadAllText(Path.Combine(root, path));
			foreach (var forbidden in new[] { "DeferRewriter", "StringInterpolationRewriter", "OptionalSyntaxRewriter", "ForeachLoweringRewriter", "TryCatchRewriter", "SelectedTryLowering", "SelectedExecutionProjector" })
			{
				Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
			}
		}
	}

	/// <summary>
	/// Semantic try, defer, foreach and interpolation facts are bound and
	/// lowered through HIR/MIR; source rewriters are confined to the shared
	/// executable projection and selected plan materialization.
	/// </summary>
	[Fact]
	public void TryDeferOptionalForeachInterpolationLowerOnlyThroughHirMir()
	{
		var root = FindRepositoryRoot();
		var rewriterNames = new[]
		{
			"DeferRewriter",
			"StringInterpolationRewriter",
			"OptionalSyntaxRewriter",
			"ForeachLoweringRewriter",
			"TryCatchRewriter",
			"SelectedTryLowering"
		};
		var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"DeferRewriter.cs",
			"StringInterpolationRewriter.cs",
			"OptionalSyntaxRewriter.cs",
			"ForeachLoweringRewriter.cs",
			"TryCatchRewriter.cs",
			"SelectedTryLowering.cs",
			"MirEffectRevisionBoundary.cs"
		};
		foreach (var file in EnumerateProductionSources(root))
		{
			if (allowed.Contains(Path.GetFileName(file)))
			{
				continue;
			}

			var source = File.ReadAllText(file);
			foreach (var name in rewriterNames)
			{
				Assert.DoesNotContain(name, source, StringComparison.Ordinal);
			}
		}

		var builder = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "HIR", "ScalarHirBuilder.cs"));
		foreach (var binding in new[] { "BindTry(", "BindDefer(", "BindForeach(", "BindFormatterInterpolation(", "BindConsoleFormat(" })
		{
			Assert.Contains(binding, builder, StringComparison.Ordinal);
		}

		var lowering = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Lowering", "ControlFlowLowerer.cs"));
		foreach (var operation in new[] { "LowerTry", "LowerForeach", "RegisterDefer", "LowerConsoleFormat", "LowerFormatterWrite" })
		{
			Assert.Contains(operation, lowering, StringComparison.Ordinal);
		}
	}

	/// <summary>
	/// Generated operations retain explicit generated origins through binding
	/// and MIR lowering instead of losing provenance in synthetic syntax.
	/// </summary>
	[Fact]
	public void GeneratedOriginsSurviveAllLowering()
	{
		var root = FindRepositoryRoot();
		var builder = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "HIR", "ScalarHirBuilder.cs"));
		Assert.Contains("GeneratedOrigin(syntax, HirGeneratedPurpose.ForeachLowering", builder, StringComparison.Ordinal);
		Assert.Contains("GeneratedOrigin(call, HirGeneratedPurpose.FormattingLowering", builder, StringComparison.Ordinal);
		Assert.Contains("HirOrigin.Generated", builder, StringComparison.Ordinal);

		var origin = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "HIR", "HirBody.cs"));
		Assert.Contains("Generated(", origin, StringComparison.Ordinal);

		var verifier = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "MIR", "Verification", "MirStructuralVerifier.cs"));
		Assert.Contains("Origin", verifier, StringComparison.Ordinal);
	}

	/// <summary>
	/// Verified emission accepts only the opaque verified capability and no
	/// source syntax tree or synthetic AST node.
	/// </summary>
	[Fact]
	public void SyntheticAstNodeCannotReachVerifiedModule()
	{
		Assert.Empty(typeof(VerifiedModule).GetConstructors(BindingFlags.Instance | BindingFlags.Public));
		Assert.All(typeof(CodeGenerator).GetMethods(BindingFlags.Instance | BindingFlags.Public)
			.Where(method => method.Name == "Emit"), method =>
		{
			var parameters = method.GetParameters();
			Assert.NotEmpty(parameters);
			Assert.Equal(typeof(VerifiedModule), parameters[0].ParameterType);
			Assert.DoesNotContain(parameters, parameter => parameter.ParameterType.Name.EndsWith("Syntax", StringComparison.Ordinal));
		});

		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).Where(file => !IsBuildOutput(file)))
		{
			var source = File.ReadAllText(file);
			foreach (var forbidden in new[]
			{
				"CompilationUnitSyntax",
				"FunctionDeclarationSyntax",
				"StatementSyntax",
				"TryCatchRewriter",
				"ForeachLoweringRewriter",
				"SplicedStatementListSyntax",
				"EmitCore",
				"EmitScalarMirForParity"
			})
			{
				Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
			}
		}
	}

	/// <summary>
	/// The bound Result try plan is the single authority; production
	/// validation and HIR consume it directly without a projector or legacy
	/// parallel lowering plan.
	/// </summary>
	[Fact]
	public void SelectedTryHasSingleAuthority()
	{
		var root = FindRepositoryRoot();
		var rewriter = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Syntax", "Rewriters", "TryCatchRewriter.cs"));
		Assert.DoesNotContain("DeclarationIndex", rewriter, StringComparison.Ordinal);
		Assert.DoesNotContain("OverloadResolver", rewriter, StringComparison.Ordinal);
		Assert.DoesNotContain("ResolveType(", rewriter, StringComparison.Ordinal);

		Assert.False(File.Exists(Path.Combine(root, "src", "Cvolo.Analysis", "Passes", "Validation", "SelectedExecutionProjector.cs")));
		var binder = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "Passes", "Validation", "ResultTryBinder.cs"));
		Assert.Contains("PublishTryPlan", binder, StringComparison.Ordinal);
		Assert.DoesNotContain("DeclarationIndex", binder, StringComparison.Ordinal);
		Assert.DoesNotContain("SelectedTryLowering", binder, StringComparison.Ordinal);
		Assert.DoesNotContain("SelectedTryExecution", binder, StringComparison.Ordinal);

		var validator = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Analysis", "Passes", "Validation", "StatementValidator.cs"));
		Assert.Contains("BindCatchExpression", validator, StringComparison.Ordinal);
		Assert.DoesNotContain("SelectedExecutionProjector", validator, StringComparison.Ordinal);
		Assert.DoesNotContain("TryCatchRewriter", validator, StringComparison.Ordinal);
		Assert.DoesNotContain("BindTryExecution", validator, StringComparison.Ordinal);
	}

	/// <summary>
	/// The lowered dump reads selected call and constructor arguments without
	/// writing resolved maps or synthesizing semantic bindings.
	/// </summary>
	[Fact]
	public void LoweredDumpUsesSelectedFactsWithoutWrites()
	{
		var root = FindRepositoryRoot();
		var printer = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Core", "AST", "CvoloSourcePrinter.cs"));
		Assert.Contains("PrintLowered(SyntaxNode node, Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>> callArguments", printer, StringComparison.Ordinal);
		Assert.DoesNotContain("BindingContext", printer, StringComparison.Ordinal);
		Assert.DoesNotContain("Resolved", printer, StringComparison.Ordinal);
		Assert.DoesNotContain("RegisterCompilerGeneratedBinaryExpression", printer, StringComparison.Ordinal);

		var driver = File.ReadAllText(Path.Combine(root, "src", "Cvolo", "Drivers", "CompilerDriver.cs"));
		Assert.Contains("CvoloSourcePrinter.PrintLowered(ast, binder.Context.GetEffectiveCallArguments, binder.Context.GetEffectiveConstructorArguments)", driver, StringComparison.Ordinal);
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
