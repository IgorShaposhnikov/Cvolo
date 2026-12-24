using System.Reflection;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests.BinaryBinding;

public sealed class BinaryBindingIntegerEdgeGuardEmissionTests : BinaryBindingIntegerEdgeTestBase
{
	/// <summary>
	/// The count wraps at int width before the shift guard sees it.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void WrappedConstantShiftCount_IsAccepted(string optimization)
	{
		const string caseName = "ConstantWrappedShiftCount";
		var fileName = Fixture(Group, caseName);
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, $"{Root}/{Group}");
		Assert.Equal(0, runCode);
	}


	[Fact]
	public void DynamicIntegerEdges_EmitLlvmTrapGuardsInIr()
	{
		var fileName = Fixture(Group, "RuntimeTrapSinks");
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		Assert.Contains("llvm.trap", stdout);
		Assert.Contains("icmp eq", stdout);
		Assert.Contains("icmp uge", stdout);
	}


	[Fact]
	public void SignedIntegerDivision_RecordsDivisorAndMinusOneGuards()
	{
		var (_, context) = AnalyzeProject(Fixture(Group, "Bindings"));
		AssertNoSemanticErrors(context);

		var binding = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == "/"
				&& candidate.LeftType == TypeSymbol.Int
				&& candidate.RightType == TypeSymbol.Int);

		Assert.True(binding.IntegerEdgeCheckDivisorNonZero);
		Assert.True(binding.IntegerEdgeCheckSignedMinMinusOne);
		Assert.Equal(32, binding.GetIntegerEdgeValueBitWidth(context.Target));
		Assert.True(binding.HasIntegerEdgeGuards);
	}


	/// <summary>
	/// Targetful edge descriptors resolve native widths from the selected target,
	/// while context-free probes return no descriptor instead of a host width.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, 32)]
	[InlineData("x86_64-pc-linux-gnu", 8, 64)]
	public void TargetfulNativeEdgeDescriptorsUseSelectedWidth(string triple, int pointerBytes, int expectedWidth)
	{
		var target = TargetContext.Create(triple, pointerBytes);
		var binary = new BinaryExpressionSyntax(default,
			new IntegerLiteralExpressionSyntax(default, 1, "nint"),
			"<<",
			new IntegerLiteralExpressionSyntax(default, 1, "int"));
		var conversion = new BinaryOperandConversion(TypeSymbol.NInt, TypeSymbol.NInt, TypeSymbol.NInt, false, BinaryNumericConversionKind.None);
		var shift = new ResolvedBinaryExpression(binary, BinaryBindingState.Success,
			TypeSymbol.NInt, TypeSymbol.Int, conversion, conversion, TypeSymbol.NInt, TypeSymbol.NInt,
			BuiltinBinaryOperatorKind.ShiftLeft);
		Assert.Equal(expectedWidth, shift.GetIntegerEdgeValueBitWidth(target));

		var divisionBinary = new BinaryExpressionSyntax(default,
			new IntegerLiteralExpressionSyntax(default, 1, "nint"),
			"/",
			new IntegerLiteralExpressionSyntax(default, 1, "nint"));
		var division = new ResolvedBinaryExpression(divisionBinary, BinaryBindingState.Success,
			TypeSymbol.NInt, TypeSymbol.NInt, conversion, conversion, TypeSymbol.NInt, TypeSymbol.NInt,
			BuiltinBinaryOperatorKind.IntegerArithmetic,
			useUnsignedIntegerSemantics: false);
		Assert.Equal(expectedWidth, division.GetIntegerEdgeValueBitWidth(target));
		Assert.Throws<ArgumentNullException>(() => division.GetIntegerEdgeValueBitWidth(null!));
	}


	[Fact]
	public void ContextFreeNativeEdgeWidth_HasNoHostFallback()
	{
		var binary = new BinaryExpressionSyntax(default,
			new IntegerLiteralExpressionSyntax(default, 1, "nint"),
			"+",
			new IntegerLiteralExpressionSyntax(default, 1, "nint"));

		Assert.Null(BinaryExpressionBinder.BindNumericBuiltin(binary, TypeSymbol.NInt, TypeSymbol.NInt));
		Assert.Null(BinaryExpressionBinder.BindScalarBuiltin(binary, TypeSymbol.NInt));
		var result = ConstantExpressionEvaluator.Evaluate(binary, null, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken);
		Assert.True(result.Value is ConstantUnsupported or ConstantDependent, $"Unexpected result {result.Value.GetType().Name}.");
	}


	/// <summary>
	/// Verifies that context-free native edge and evaluation projections were
	/// retired rather than retained as a legacy overload.
	/// </summary>
	[Fact]
	public void RemovedContextlessNativeProjectionsAreAbsent()
	{
		const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
		Assert.NotNull(typeof(ResolvedBinaryExpression).GetMethod(
			nameof(ResolvedBinaryExpression.GetIntegerEdgeValueBitWidth), members, [typeof(TargetContext)]));
		Assert.DoesNotContain(
			typeof(ResolvedBinaryExpression).GetMethods(members),
			method => method.Name == nameof(ResolvedBinaryExpression.GetIntegerEdgeValueBitWidth) && method.GetParameters().Length == 0);
		Assert.DoesNotContain(
			typeof(IntegerEdgeSemantics).GetMethods(members),
			method => method.Name == "TryEvaluateIntegerConstant");
	}


	[Fact]
	public void UserDefinedOperators_AreExemptFromIntegerEdgeGuards()
	{
		var (_, context) = AnalyzeProject(Fixture(Group, "Bindings"));
		AssertNoSemanticErrors(context);

		var binding = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.IsUserDefined);
		Assert.False(binding.HasIntegerEdgeGuards);
	}


	/// <summary>
	/// Right shift sign extension follows the shifted operand. Independent
	/// expected values must hold for both constant and executable forms.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void RightShiftUsesOperandSignedness(string optimization)
	{
		const string caseName = "RightShiftSignedness";
		var fileName = Fixture(Group, caseName);
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, $"{Root}/{Group}");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Constant and runtime mixed-signedness descriptors select the same
	/// operation type, signedness, conversions and integer-edge policy.
	/// </summary>
	[Fact]
	public void ConstantAndRuntimeDescriptors_AgreeForMixedSignednessAndShifts()
	{
		var (_, context) = AnalyzeProject(Fixture(Group, "MixedSignednessDescriptors"));
		AssertNoSemanticErrors(context);

		var bindings = context.ResolvedBinaryExpressions.Values;

		ResolvedBinaryExpression Runtime(string leftName, string op)
		{
			return Assert.Single(bindings, candidate => candidate.Operator == op
				&& candidate.Syntax.Left is IdentifierExpressionSyntax identifier
				&& identifier.Name == leftName);
		}

		ResolvedBinaryExpression Constant(string op, TypeSymbol left, TypeSymbol right)
		{
			return Assert.Single(bindings, candidate => candidate.Operator == op
				&& candidate.Syntax.Left is not IdentifierExpressionSyntax
				&& candidate.LeftType?.Equals(left) == true
				&& candidate.RightType?.Equals(right) == true);
		}

		void AssertPair(ResolvedBinaryExpression runtime, ResolvedBinaryExpression constant,
			TypeSymbol operation, BuiltinBinaryOperatorKind kind, bool unsignedComparison, bool unsignedSemantics)
		{
			Assert.Equal(constant.OperationType, runtime.OperationType);
			Assert.Equal(operation, runtime.OperationType);
			Assert.Equal(constant.ResultType, runtime.ResultType);
			Assert.Equal(constant.BuiltinOperatorKind, runtime.BuiltinOperatorKind);
			Assert.Equal(kind, runtime.BuiltinOperatorKind);
			Assert.Equal(constant.LeftConversion, runtime.LeftConversion);
			Assert.Equal(constant.RightConversion, runtime.RightConversion);
			Assert.Equal(constant.LeftConversion?.TargetType, operation);
			Assert.Equal(constant.RightConversion?.TargetType, operation);
			Assert.Equal(unsignedComparison, runtime.IsUnsignedIntegerComparison);
			Assert.Equal(constant.IsUnsignedIntegerComparison, runtime.IsUnsignedIntegerComparison);
			Assert.Equal(unsignedSemantics, runtime.UseUnsignedIntegerSemantics);
			Assert.Equal(constant.UseUnsignedIntegerSemantics, runtime.UseUnsignedIntegerSemantics);
			Assert.Equal(constant.IntegerEdgeCheckDivisorNonZero, runtime.IntegerEdgeCheckDivisorNonZero);
			Assert.Equal(constant.IntegerEdgeCheckSignedMinMinusOne, runtime.IntegerEdgeCheckSignedMinMinusOne);
			Assert.Equal(constant.IntegerEdgeCheckShiftCountDomain, runtime.IntegerEdgeCheckShiftCountDomain);
		}

		AssertPair(Runtime("signedValue", "<"), Constant("<", TypeSymbol.Int, TypeSymbol.UInt),
			TypeSymbol.Int, BuiltinBinaryOperatorKind.IntegerComparison, false, true);
		AssertPair(Runtime("unsignedValue", ">"), Constant(">", TypeSymbol.UInt, TypeSymbol.Int),
			TypeSymbol.UInt, BuiltinBinaryOperatorKind.IntegerComparison, true, true);
		AssertPair(Runtime("signedValue", "/"), Constant("/", TypeSymbol.Int, TypeSymbol.UInt),
			TypeSymbol.Int, BuiltinBinaryOperatorKind.IntegerArithmetic, false, true);
		AssertPair(Runtime("wideSigned", "/"), Constant("/", TypeSymbol.Long, TypeSymbol.UInt),
			TypeSymbol.Long, BuiltinBinaryOperatorKind.IntegerArithmetic, false, true);
		AssertPair(Runtime("wideSigned", ">>"), Constant(">>", TypeSymbol.Long, TypeSymbol.Int),
			TypeSymbol.Long, BuiltinBinaryOperatorKind.ShiftRightArithmetic, false, false);
		AssertPair(Runtime("unsignedValue", ">>>"), Constant(">>>", TypeSymbol.UInt, TypeSymbol.Int),
			TypeSymbol.UInt, BuiltinBinaryOperatorKind.ShiftRightLogical, false, true);
		AssertPair(Runtime("signedValue", "<<"), Constant("<<", TypeSymbol.Int, TypeSymbol.UInt),
			TypeSymbol.Int, BuiltinBinaryOperatorKind.ShiftLeft, false, true);
		AssertPair(Runtime("small", ">>"), Constant(">>", TypeSymbol.Byte, TypeSymbol.UInt),
			TypeSymbol.UInt, BuiltinBinaryOperatorKind.ShiftRightLogical, false, true);
	}
}

