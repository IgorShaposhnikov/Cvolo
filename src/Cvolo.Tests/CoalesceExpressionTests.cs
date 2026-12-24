using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

/// <summary>
/// Regressions for the Option fallback (coalescing) operator <c>??</c>. The INC requires the
/// operator to require an <c>Option&lt;T&gt;</c> left operand with no implicit lifting; to prefer a
/// bare payload over an <c>Option</c> fallback and so yield either <c>T</c> or <c>Option&lt;T&gt;</c>;
/// to handle exactly one Option layer; to right-associate; to semantically check both operands
/// while emitting the right one only on the runtime <c>None</c> path; and to stay available under
/// <c>--strict-option</c>, which disables only the <c>T?</c> type sugar. Every runtime case is
/// pinned at both -O0 and -O3.
/// </summary>
public abstract class CoalesceExpressionTestBase : CompilerTestBase
{
	protected const string Category = "Coalesce";
	protected const string LeftMessage = "Coalescing operator requires Option<T> on the left operand; found '";
	protected const string RightMessage = "Right operand is not compatible with coalescing payload type '";
	protected const string AssignMessage = "The fallback assignment operator '??=' is not supported.";

	protected static (IReadOnlyList<Diagnostic> Diagnostics, CompilationUnitSyntax Unit) Parse(string source)
	{
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(new CompilationContext(source, "Coalesce.cvl"));
		Assert.NotNull(unit);
		return (parser.Diagnostics.Diagnostics, unit!);
	}

	protected static List<Diagnostic> ParseDiagnostics(string source) => Parse(source).Diagnostics.ToList();

	protected static CoalesceExpressionSyntax? ParseFirstCoalesce(string source) => FindCoalesce(Parse(source).Unit);

	/// <summary>
	/// Binds a fixture through the full project pipeline so the base library is loaded and
	/// <c>Option&lt;T&gt;</c> resolves, then returns its diagnostics alongside the cached descriptors
	/// in source order.
	/// </summary>
	protected (List<Diagnostic> Diagnostics, List<ResolvedCoalesceExpression> Descriptors) AnalyzeCase(string sourcePath)
	{
		var (_, context) = AnalyzeProject($"{Category}/{sourcePath}");

		var descriptors = context.ResolvedCoalesceExpressions.Values
			.OrderBy(d => d.Syntax.Span.Start)
			.ToList();

		return (context.Diagnostics.Diagnostics.ToList(), descriptors);
	}

	protected List<ResolvedCoalesceExpression> AnalyzeDescriptors(string sourcePath)
	{
		var (diagnostics, descriptors) = AnalyzeCase(sourcePath);

		Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));

		return descriptors;
	}

	protected static bool IsOption(TypeSymbol? type) => type is UnionTypeSymbol { IsOption: true };

	/// <summary>Returns the outermost fallback expression in pre-order, which is the chain root.</summary>
	protected static CoalesceExpressionSyntax? FindCoalesce(SyntaxNode root)
	{
		foreach (var node in Descendants(root))
		{
			if (node is CoalesceExpressionSyntax coalesce)
				return coalesce;
		}

		return null;
	}

	protected static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		foreach (var child in node.GetChildren())
		{
			yield return child;
			foreach (var grandchild in Descendants(child))
				yield return grandchild;
		}
	}

	protected static List<string> SplitLines(string text) =>
		text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

	protected (int ExitCode, string StdOut) ExecuteBinaryAfterCompile(string binaryName, string caseName, string optimization)
	{
		var folder = $"{Category}/{caseName}";
		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
		return ExecuteBinary(binaryName, folder);
	}

	protected void AssertRunsAndPrints(string caseName, string expected, string optimization)
	{
		var folder = $"{Category}/{caseName}";
		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);

		var (runCode, runStdout) = ExecuteBinary(caseName, folder);
		Assert.Equal(0, runCode);
		Assert.Contains(expected, runStdout.Replace("\r\n", "\n"));
	}
}


public sealed class CoalesceExpressionTests : CoalesceExpressionTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Chain_IsRightAssociative(string optimization)
	{
		// The fixture only compiles under right-associativity: `a ?? (b ?? c)` keeps the inner
		// result an Option<int>, whereas `(a ?? b) ?? c` would make it a bare int and trip CVL4185.
		AssertRunsAndPrints("AssociativityChain", "chained=99", optimization);
	}


	/// <summary>
	/// Local NPO conditionals and fallback preserve the actual reference
	/// and do not change the existing flat-pointer representation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NpoLocalJoinsPreservePresence(string optimization)
	{
		var (exitCode, output) = ExecuteBinaryAfterCompile("BoundNpoFallback", "BoundNpoFallback", optimization);
		Assert.Equal(0, exitCode);
		Assert.Equal(string.Empty, output);
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void LeftOperand_IsEvaluatedExactlyOnce(string optimization)
	{
		// The left value is needed both to test the discriminant and to read the payload; a call
		// with a visible side effect must therefore print its marker exactly once per coalesce.
		var (_, stdout) = ExecuteBinaryAfterCompile("LeftEvaluatedOnce", "LeftEvaluatedOnce", optimization);
		var lines = SplitLines(stdout);

		Assert.Equal(new[] { "COUNTED", "a=5", "COUNTED-NONE", "b=7" }, lines);
	}


	[Fact]
	public void AssignOperator_IsRejectedWithAnExplicitDiagnostic()
	{
		var fileName = $"{Category}/AssignOperatorFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.CoalesceAssignIsNotSupported, stderr);
		Assert.Contains(AssignMessage, stderr);
	}


	/// <summary>
	/// <c>Option&lt;ref T&gt;</c> is lowered as a bare pointer, so the descriptor has to mark the
	/// fallback as using the NPO representation rather than a loaded discriminant.
	/// </summary>
	[Fact]
	public void Descriptor_ReferencePayloadUsesNpoRepresentation()
	{
		var descriptors = AnalyzeDescriptors("NpoReferencePayload");

		Assert.NotEmpty(descriptors);
		Assert.All(descriptors, d =>
		{
			Assert.True(d.IsSuccess);
			Assert.True(d.UsesNpoRepresentation);
		});
	}

}
