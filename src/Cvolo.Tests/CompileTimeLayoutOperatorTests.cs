using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Core.AST.Expressions;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class CompileTimeLayoutOperatorTests : CompilerTestBase
{
	[Fact]
	public void FreestandingLayoutOperators_AreAvailable()
	{
		var fileName = "Memory/LayoutOperatorsFreestanding.cvl";
		var (exitCode, stdout, stderr) = RunCompilerCheck(fileName, "--freestanding");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
	}

	[Fact]
	public void GenericLayoutQuery_FoldsAfterSubstitution()
	{
		var fileName = "Memory/LayoutOperatorsGeneric.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary("LayoutOperatorsGeneric", "Memory");
		Assert.Equal(0, runCode);
		Assert.Contains("Int: 4 Long: 8", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Open generic layout operands produce a dependent result before
	/// substitution and an exact native-pointer-width value afterward.
	/// </summary>
	[Fact]
	public void NamedScenario_OpenGenericLayoutConstant_IsDependentBeforeSubstitution()
	{
		var typeParameter = new TypeParameterSymbol("T");
		var context = new BindingContext();
		var open = ConstantExpressionEvaluator.EvaluateLayout(new SizeofExpressionSyntax(default, "T"), context, typeParameter, TestContext.Current.CancellationToken);
		var dependent = Assert.IsType<ConstantDependent>(open.Value);
		Assert.Equal(typeParameter.Identity, dependent.Type);

		var concrete = ConstantExpressionEvaluator.EvaluateLayout(new SizeofExpressionSyntax(default, "T"), context, TypeSymbol.Int, TestContext.Current.CancellationToken);
		var integer = Assert.IsType<IntegerConstant>(concrete.Value);
		Assert.Equal(TypeSymbol.NUInt.Identity, integer.Type.Identity);
		Assert.Equal(4, integer.Value);
		Assert.Equal(64, integer.Width);
	}

	/// <summary>
	/// Checked array layout rejects element stride and total-size overflow on
	/// both 32-bit and 64-bit pointer targets instead of wrapping a size.
	/// </summary>
	[Fact]
	public void NamedScenario_CheckedLayoutSizeAndStrideOverflow_IsRejected()
	{
		var context = new BindingContext();
		var inner = new ArrayTypeSymbol(TypeSymbol.Long, int.MaxValue);
		var overflowing = new ArrayTypeSymbol(inner, int.MaxValue);
		Assert.False(context.LayoutService.TryGetLayout(overflowing, out _));
		Assert.True(context.LayoutService.TryGetLayout(inner, out var wideLayout));
		Assert.Equal(8L * int.MaxValue, wideLayout.Size);

		var narrowContext = new BindingContext();
		narrowContext.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4));
		Assert.False(narrowContext.LayoutService.TryGetLayout(inner, out _));
		Assert.False(narrowContext.LayoutService.TryGetLayout(overflowing, out _));
	}

	/// <summary>
	/// A valid zero field offset stays distinct from an unknown layout field,
	/// which is rejected by the layout diagnostic.
	/// </summary>
	[Fact]
	public void NamedScenario_MissingLayoutField_DistinguishesZeroOffsetFromDiagnostic()
	{
		const string validFile = "Memory/LayoutZeroOffsetValid.cvl";
		var (validExit, validStdout, validStderr) = RunCompiler(validFile);
		AssertCompilationSucceeded(validExit, validStdout, validStderr, validFile);
		var (runCode, runStdout) = ExecuteBinary("LayoutZeroOffsetValid", "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("0", runStdout.Replace("\r\n", "\n").Trim());

		const string missingFile = "Memory/LayoutMissingFieldFail.cvl";
		var (missingExit, _, missingStderr) = RunCompiler(missingFile);
		Assert.Equal(1, missingExit);
		Assert.Contains("CVL2107", missingStderr, StringComparison.Ordinal);
	}

	[Fact]
	public void ValidZeroOffsetIsNotConfusedWithMissingLayoutField()
	{
		const string validFile = "Memory/LayoutZeroOffsetValid.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(validFile);
		AssertCompilationSucceeded(exitCode, stdout, stderr, validFile);
		var (runCode, runStdout) = ExecuteBinary("LayoutZeroOffsetValid", "Memory");
		Assert.Equal(0, runCode);
		Assert.Contains("0", runStdout);

		const string missingFile = "Memory/LayoutMissingFieldFail.cvl";
		var (missingExitCode, _, missingStderr) = RunCompiler(missingFile);
		Assert.Equal(1, missingExitCode);
		Assert.Contains("CVL2107", missingStderr);
	}

	[Theory]
	[InlineData("x86_64-pc-linux-gnu", 8)]
	[InlineData("i686-pc-linux-gnu", 4)]
	public void TargetFactsExposePrimitiveAndPointerWidthsInLayoutOperators(string triple, int pointerBytes)
	{
		var target = CompilationTargetProfile.Resolve(triple, pointerBytes);
		Assert.True(target.IsLayoutSupported);
		Assert.Equal(pointerBytes * 8, target.NativeIntegerBitWidth);
		Assert.Equal(pointerBytes, target.FunctionPointerBytes);
		Assert.Equal(pointerBytes, target.FunctionPointerAlignment);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Int, out var intFacts));
		Assert.Equal(32, intFacts.ValueBits);
		Assert.Equal(4, intFacts.StorageBytes);
		Assert.True(target.TryGetPrimitiveFacts(TypeSymbol.Bool, out var boolFacts));
		Assert.Equal(1, boolFacts.StorageBytes);
		Assert.Equal(1, boolFacts.ValueBits);

		var context = new BindingContext();
		context.ConfigureTarget(target);
		var size = ConstantExpressionEvaluator.EvaluateLayout(new SizeofExpressionSyntax(default, "nuint"),
			context, TypeSymbol.NUInt, TestContext.Current.CancellationToken);
		var integer = Assert.IsType<IntegerConstant>(size.Value);
		Assert.Equal(pointerBytes, integer.Value);
		Assert.Equal(pointerBytes * 8, integer.Width);
		var align = ConstantExpressionEvaluator.EvaluateLayout(new AlignofExpressionSyntax(default, "long"),
			context, TypeSymbol.Long, TestContext.Current.CancellationToken);
		Assert.True(Assert.IsType<IntegerConstant>(align.Value).Value > 0);
	}

	[Theory]
	[InlineData("unknown-pc-linux-gnu", 8)]
	[InlineData("x86_64-pc-linux-gnu", 8)]
	public void UnsupportedAndBigEndianTargetsRejectLayoutOperators(string triple, int pointerBytes)
	{
		var target = triple.StartsWith("unknown", StringComparison.Ordinal)
			? TargetContext.Create(triple, pointerBytes)
			: TargetContext.Create(triple, pointerBytes, "E-m:e-p:64:64-i64:64");
		Assert.False(target.IsLayoutSupported);
		var context = new BindingContext();
		context.ConfigureTarget(target);
		var size = ConstantExpressionEvaluator.EvaluateLayout(new SizeofExpressionSyntax(default, "int"),
			context, TypeSymbol.Int, TestContext.Current.CancellationToken);
		Assert.IsType<ConstantInvalid>(size.Value);
		var align = ConstantExpressionEvaluator.EvaluateLayout(new AlignofExpressionSyntax(default, "long"),
			context, TypeSymbol.Long, TestContext.Current.CancellationToken);
		Assert.IsType<ConstantInvalid>(align.Value);
	}
}
