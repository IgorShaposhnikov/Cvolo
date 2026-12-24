using System.Reflection;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests.BinaryBinding;

public abstract class BinaryBindingIntegerEdgeTestBase : BinaryBindingTestBase
{
	protected const string Group = "IntegerEdgeSemantics";

	protected static readonly string[] DynamicTrapCases =
	{
		"SignedDivideByZero",
		"UnsignedDivideByZero",
		"SignedRemainderByZero",
		"UnsignedRemainderByZero",
		"SignedMinDivMinusOne",
		"SignedMinRemMinusOne",
		"ShiftByWidth",
		"ShiftAboveWidth",
		"NegativeShiftCount",
		"ByteShiftByWidth",
		"CompoundDivideByZero",
		"CompoundShiftInvalid",
	};

	protected static readonly string[] ValidCases =
	{
		"ValidBoundaries",
		"CompoundShiftSideEffects",
	};

	public static IEnumerable<object[]> DynamicTrapCaseData()
	{
		foreach (var caseName in DynamicTrapCases)
		{
			yield return new object[] { caseName, "-O0" };
			yield return new object[] { caseName, "-O3" };
		}
	}

	public static IEnumerable<object[]> ParityCases()
	{
		foreach (var caseName in DynamicTrapCases.Concat(ValidCases))
			yield return new object[] { caseName };
	}

	public static IEnumerable<object[]> ConstantFailCases()
	{
		yield return new object[] { "ConstantDivisionByZeroFail", "CVL4210" };
		yield return new object[] { "ConstantRemainderByZeroFail", "CVL4210" };
		yield return new object[] { "ConstantMinDivMinusOneFail", "CVL4211" };
		yield return new object[] { "ConstantShiftInvalidFail", "CVL4212" };
		yield return new object[] { "ConstantByteShiftInvalidFail", "CVL4212" };
		yield return new object[] { "ConstantNegativeShiftFail", "CVL4212" };
		yield return new object[] { "ConstantWrappedDivisorFail", "CVL4210" };
		yield return new object[] { "ConstantWrappedNegativeShiftFail", "CVL4212" };
		yield return new object[] { "ConstantIntMinRemainderFail", "CVL4211" };
	}

}


public sealed class BinaryBindingIntegerEdgeTests : BinaryBindingIntegerEdgeTestBase
{
	[Theory]
	[MemberData(nameof(ConstantFailCases))]
	public void ConstantInvalidIntegerEdges_AreRejectedAtCompileTime(string caseName, string expectedCode)
	{
		var fileName = Fixture(Group, caseName);
		var (exitCode, _, stderr) = RunCompiler(fileName, "-O0");

		Assert.True(exitCode != 0, $"{fileName} should be rejected at compile time.");
		Assert.Contains(expectedCode, stderr);
	}


	[Fact]
	public void UnsignedIntegerDivision_RecordsDivisorButNoMinusOneGuard()
	{
		var (_, context) = AnalyzeProject(Fixture(Group, "Bindings"));
		AssertNoSemanticErrors(context);

		var binding = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == "/"
				&& candidate.LeftType == TypeSymbol.UInt
				&& candidate.RightType == TypeSymbol.UInt);

		Assert.True(binding.IntegerEdgeCheckDivisorNonZero);
		Assert.False(binding.IntegerEdgeCheckSignedMinMinusOne);
		Assert.Equal(32, binding.GetIntegerEdgeValueBitWidth(context.Target));
		Assert.True(binding.HasIntegerEdgeGuards);
	}

}
