using System.Reflection;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

// Regression coverage for canonical compile-time constant expressions, primarily
// static-array extents. These fixtures lock in that extents use ordinary
// expression precedence, parentheses, `%`, layout operators and enum metadata,
// and that the evaluated extent (not the source spelling) defines array type
// identity. Add a case here whenever the constant evaluator changes.
public sealed class ConstantExpressionTests : CompilerTestBase
{
	private const string Category = "ConstantExpressions";

	[Theory]
	[InlineData("CanonicalPrecedence", "global=14\narray-bytes=56")]
	[InlineData("LayoutTermPrecedence", "bytes=11")]
	[InlineData("ParenthesizedPrecedence", "bytes=20")]
	[InlineData("ModuloConstant", "bytes=3")]
	[InlineData("UnaryAndIntermediate", "a=8\nb=28")]
	[InlineData("EnumMetadataComposes", "a=4")]
	[InlineData("EquivalentSpellings", "ok=56")]
	[InlineData("CheckedExtentIntermediates", "a=1\nb=1\nc=1")]
	public void ExtentUsesOrdinaryExpressionSemantics(string caseName, string expectedStdout)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expectedStdout, runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("CanonicalPrecedence")]
	[InlineData("LayoutTermPrecedence")]
	[InlineData("ParenthesizedPrecedence")]
	[InlineData("ModuloConstant")]
	[InlineData("UnaryAndIntermediate")]
	[InlineData("EnumMetadataComposes")]
	[InlineData("EquivalentSpellings")]
	[InlineData("CheckedExtentIntermediates")]
	public void Extent_DoesNotChangeBetweenOptimizationLevels(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var results = new Dictionary<string, (int Code, string Stdout)>();

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

			var (runCode, runStdout) = ExecuteBinary(caseName, Category);
			results[optimization] = (runCode, runStdout.Replace("\r\n", "\n").Trim());
		}

		Assert.Equal(results["-O0"].Code, results["-O3"].Code);
		Assert.Equal(results["-O0"].Stdout, results["-O3"].Stdout);
	}

	/// <summary>
	/// Array extents combine layout terms with ordinary precedence and reject
	/// checked extent overflow with the extent-specific diagnostic.
	/// </summary>
	[Fact]
	public void NamedScenario_ArrayExtentPrecedence_UsesLayoutTermsAndRejectsOverflow()
	{
		const string precedenceFile = $"{Category}/LayoutTermPrecedence.cvl";
		var (precedenceExit, precedenceStdout, precedenceStderr) = RunCompiler(precedenceFile);
		AssertCompilationSucceeded(precedenceExit, precedenceStdout, precedenceStderr, precedenceFile);
		var (precedenceRun, precedenceRunStdout) = ExecuteBinary("LayoutTermPrecedence", Category);
		Assert.Equal(0, precedenceRun);
		Assert.Equal("bytes=11", precedenceRunStdout.Replace("\r\n", "\n").Trim());

		const string overflowFile = $"{Category}/ExtentAdditionOverflowReject.cvl";
		var (overflowExit, _, overflowStderr) = RunCompiler(overflowFile);
		Assert.NotEqual(0, overflowExit);
		Assert.Contains("CVL4023", overflowStderr, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("DivisionByZeroReject")]
	[InlineData("RemainderByZeroReject")]
	[InlineData("NegativeExtentReject")]
	[InlineData("NonConstantVariableReject")]
	[InlineData("ExtentAdditionOverflowReject")]
	[InlineData("ExtentMultiplicationOverflowReject")]
	[InlineData("ExtentUnsignedMagnitudeReject")]
	[InlineData("ExtentNegationOverflowReject")]
	public void InvalidExtent_IsRejected(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4023", stderr);
	}

	/// <summary>
	/// Compatibility projections keep their documented failure defaults while
	/// the shared evaluator result remains explicit about the failure cause.
	/// </summary>
	[Fact]
	public void ProjectionFailures_AreExplicitAndNeverInventSuccessfulZero()
	{
		var context = new BindingContext();
		var runtimeValue = new IdentifierExpressionSyntax(default, "value");
		var zero = new IntegerLiteralExpressionSyntax(default, 0);
		var divisionByZero = new BinaryExpressionSyntax(default,
			new IntegerLiteralExpressionSyntax(default, 1),
			"/",
			new IntegerLiteralExpressionSyntax(default, 0));

		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(zero, context, out var validZero, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(0L, validZero);
		Assert.False(ConstantExpressionEvaluator.TryEvaluateInteger(runtimeValue, context, out var failedInteger, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(0L, failedInteger);
		Assert.False(ConstantExpressionEvaluator.TryEvaluateInteger(divisionByZero, context, out var failedDivision, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(0L, failedDivision);

		var invalid = Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.Evaluate(divisionByZero, context, IntegerConstantPolicy.CheckedExtent, TestContext.Current.CancellationToken).Value);
		Assert.Equal(DiagnosticIds.DivisionByZeroConstant, invalid.DiagnosticId);
		Assert.IsType<ConstantNotConstant>(ConstantExpressionEvaluator.Evaluate(runtimeValue, context, IntegerConstantPolicy.CheckedExtent, TestContext.Current.CancellationToken).Value);

		Assert.False(NumericConversionSemantics.TryEvaluateIntegerConstant(runtimeValue, context, out var projectedInteger, out var projectedType));
		Assert.Equal(System.Numerics.BigInteger.Zero, projectedInteger);
		Assert.Null(projectedType);
		Assert.False(NumericConversionSemantics.TryGetBooleanConstant(runtimeValue, context, out var projectedBoolean));
		Assert.False(projectedBoolean);
		Assert.False(NumericConversionSemantics.TryGetFloatingConstant(runtimeValue, TypeSymbol.Double, context, out var projectedFloating));
		Assert.Equal(0d, projectedFloating);
	}

	/// <summary>
	/// Guards retirement of duplicate projections and keeps constant, conversion,
	/// edge and emitter production code free of host native-width fallbacks or a
	/// second evaluator call site.
	/// </summary>
	[Fact]
	public void RemovedLegacyProjection_HasNoCallersOrFailsExplicitly()
	{
		const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
		Assert.Null(typeof(ConstantExpressionEvaluator).GetMethod("TryEvaluateTypedInteger", members));
		Assert.Null(typeof(ConstantExpressionEvaluator).GetMethod("TryEvaluateFloating", members));
		Assert.Null(typeof(ConstantExpressionEvaluator).GetMethod("TryEvaluateLayout", members));
		Assert.Null(typeof(IntegerEdgeSemantics).GetMethod("TryEvaluateIntegerConstant", members));
		Assert.DoesNotContain(
			typeof(ResolvedBinaryExpression).GetMethods(members),
			method => method.Name == nameof(ResolvedBinaryExpression.GetIntegerEdgeValueBitWidth) && method.GetParameters().Length == 0);
		Assert.NotNull(typeof(ResolvedBinaryExpression).GetMethod(
			nameof(ResolvedBinaryExpression.GetIntegerEdgeValueBitWidth), members, [typeof(TargetContext)]));

		var sourceRoot = FindSourceRoot();
		var emitterRoot = Path.Combine(sourceRoot, "Cvolo.Emitter.LLVM");
		var fixedWidthFiles = new List<string>(Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories));
		fixedWidthFiles.AddRange(Directory.EnumerateFiles(Path.Combine(sourceRoot, "Cvolo.Analysis", "Constants"), "*.cs"));
		fixedWidthFiles.Add(Path.Combine(sourceRoot, "Cvolo.Analysis", "Semantics", "NumericConversionSemantics.cs"));
		fixedWidthFiles.Add(Path.Combine(sourceRoot, "Cvolo.Analysis", "Semantics", "IntegerEdgeSemantics.cs"));
		fixedWidthFiles.Add(Path.Combine(sourceRoot, "Cvolo.Analysis", "Semantics", "ResolvedBinaryExpression.cs"));
		fixedWidthFiles.Add(Path.Combine(sourceRoot, "Cvolo.Analysis", "Semantics", "BinaryExpressionBinder.cs"));
		fixedWidthFiles.Add(Path.Combine(sourceRoot, "Cvolo.Analysis", "Passes", "Declaration", "GlobalVariableRegistrar.cs"));

		var hostWidthOffenders = fixedWidthFiles
			.Where(file => File.ReadAllText(file).Contains("IntPtr.Size", StringComparison.Ordinal))
			.Select(file => Path.GetRelativePath(sourceRoot, file))
			.ToArray();
		Assert.Empty(hostWidthOffenders);

		var evaluatorOffenders = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => File.ReadAllText(file).Contains("ConstantExpressionEvaluator", StringComparison.Ordinal))
			.Select(file => Path.GetRelativePath(sourceRoot, file))
			.ToArray();
		Assert.Empty(evaluatorOffenders);
	}

	private static string FindSourceRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
		{
			directory = directory.Parent;
		}

		Assert.NotNull(directory);
		return Path.Combine(directory!.FullName, "src");
	}
}
