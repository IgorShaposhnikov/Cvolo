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
/// Regressions for optional chaining <c>?.</c> and the synthesized delegate <c>Invoke</c> member.
/// The INC requires <c>?.</c> to be scoped to <c>Option&lt;T&gt;</c> with no implicit lifting; to
/// evaluate the receiver exactly once and emit the member and its arguments only on the runtime
/// <c>Some</c> path; to lift the member result into exactly one synthetic <c>Option</c> layer
/// (never flattening an already-Option member); to keep a <c>void</c> member <c>void</c>; to expose
/// <c>Delegate.Invoke</c> as a compiler-owned member that normalizes to the same call; and to stay
/// available under <c>--strict-option</c>, which disables only the <c>T?</c> type sugar. Runtime
/// cases are pinned at both -O0 and -O3.
/// </summary>
public abstract class OptionalChainingTestBase : CompilerTestBase
{
	protected const string Category = "OptionalChaining";
	protected const string ReceiverMessage = "Optional chaining requires Option<T> as the receiver; found '";
	protected const string WritebackMessage = "An optional-chained member is not an assignment target;";
	protected const string InvokeReservedMessage = "'Invoke' is the compiler-owned delegate invocation member.";

	/// <summary>
	/// Binds a fixture through the full project pipeline so the base library and <c>Option&lt;T&gt;</c>
	/// resolve, then returns its diagnostics alongside the cached descriptors in source order.
	/// </summary>
	protected (List<Diagnostic> Diagnostics, List<ResolvedOptionalChainExpression> Descriptors) AnalyzeCase(string caseName)
	{
		var (_, context) = AnalyzeProject($"{Category}/{caseName}");

		var descriptors = context.Facts.OptionalChains.Values
			.OrderBy(d => d.Syntax.Span.Start)
			.ToList();

		return (context.Diagnostics.Diagnostics.ToList(), descriptors);
	}

	protected static (IReadOnlyList<Diagnostic> Diagnostics, CompilationUnitSyntax Unit) Parse(string source)
	{
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(new CompilationContext(source, "OptionalChaining.cvl"));
		Assert.NotNull(unit);
		return (parser.Diagnostics.Diagnostics, unit!);
	}

	protected static OptionalChainExpressionSyntax? ParseFirstOptionalChain(string source) => FindOptionalChain(Parse(source).Unit);

	protected static bool IsOption(TypeSymbol? type) => type is UnionTypeSymbol { IsOption: true };

	protected static OptionalChainExpressionSyntax? FindOptionalChain(SyntaxNode root)
	{
		foreach (var node in Descendants(root))
		{
			if (node is OptionalChainExpressionSyntax chain)
				return chain;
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

	protected (int ExitCode, string StdOut) RunAndCapture(string caseName, string optimization)
	{
		var folder = $"{Category}/{caseName}";
		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
		return ExecuteBinary(caseName, folder);
	}
}


public sealed class OptionalChainingTests : OptionalChainingTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Receiver_IsEvaluatedExactlyOnce(string optimization)
	{
		// The receiver call needs to both test the discriminant and project the payload; a call with a
		// visible side effect must therefore print its marker exactly once.
		var (_, stdout) = RunAndCapture("ReceiverEvaluatedOnce", optimization);
		var lines = SplitLines(stdout);
		Assert.Equal(new[] { "RECEIVER-CALLED", "read=7" }, lines);
		Assert.Single(lines.Where(l => l == "RECEIVER-CALLED"));
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VoidMember_StaysVoidAndRunsOnlyOnSome(string optimization)
	{
		// A void member produces no value: the Some path runs its side effect and no Option is built;
		// None skips the call entirely.
		var (_, stdout) = RunAndCapture("VoidMember", optimization);
		Assert.Equal(new[] { "fire 3 value=7", "done" }, SplitLines(stdout));
	}


	/// <summary>
	/// Aggregate arguments are evaluated once and left-to-right on Some,
	/// with no argument construction on None.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void AggregateArgumentsRemainLazy(string optimization)
	{
		var (_, stdout) = RunAndCapture("BoundAggregateChain", optimization);
		Assert.Equal(new[] { "1", "2", "15", "0" }, SplitLines(stdout));
	}


	[Fact]
	public void PlainReceiver_IsRejectedWithOptionRequired()
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/PlainReceiverFail");

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.OptionalChainReceiverMustBeOptionFound, stderr);
		Assert.Contains(ReceiverMessage, stderr);

		// No implicit lifting, so the reported type is the plain receiver.
		Assert.Contains("found 'int'", stderr);
	}

	/// <summary>
	/// Default-bearing extension members apply their defaults only on Some,
	/// preserve lazy side-effectful arguments, evaluate the receiver once,
	/// and keep void and Option-returning result shapes unchanged.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DefaultMemberChain_AppliesDefaultsOnlyOnSome(string optimization)
	{
		var (runCode, stdout) = RunAndCapture("DefaultMemberChain", optimization);
		Assert.Equal(0, runCode);
		var lines = SplitLines(stdout);
		Assert.Equal(new[]
		{
			"present-default=6",
			"absent-default=None",
			"ARG-EVALUATED",
			"present-explicit=10",
			"absent-explicit=None",
			"RECEIVER-CALLED",
			"receiver=6",
			"fire 5 value=1",
			"maybe=1:-1:-2"
		}, lines);
		Assert.Single(lines.Where(line => line == "ARG-EVALUATED"));
		Assert.Single(lines.Where(line => line == "RECEIVER-CALLED"));
	}

	/// <summary>
	/// A missing required argument is rejected during binding even when the
	/// optional receiver expression is statically known to be None.
	/// </summary>
	[Fact]
	public void DefaultMissingRequiredArgument_IsRejectedAtBinding()
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/DefaultMissingRequiredArgumentFail");
		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.NoOverloadOfFunctionMatchesArgumentTypes, stderr);
	}

}
