using System.Reflection;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests.BinaryBinding;

public sealed class BinaryBindingIntegerEdgeDynamicTrapTests : BinaryBindingIntegerEdgeTestBase
{
	[Theory]
	[MemberData(nameof(DynamicTrapCaseData))]
	public void DynamicInvalidIntegerEdges_CompileAndTrapAtEveryOptimization(string caseName, string optimization)
	{
		var fileName = Fixture(Group, caseName);
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

		var (runCode, _) = ExecuteBinary(caseName, $"{Root}/{Group}");
		Assert.True(runCode != 0, $"{fileName} should have trapped at runtime at {optimization}.");
	}


	[Fact]
	public void MixedSignednessDivision_LowersViaUnsignedSemanticsSoNoMinusOneGuard()
	{
		var (_, context) = AnalyzeProject(Fixture(Group, "Bindings"));
		AssertNoSemanticErrors(context);

		var longDiv = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == "/"
				&& candidate.LeftType == TypeSymbol.Long
				&& candidate.RightType == TypeSymbol.UInt);
		Assert.Equal(TypeSymbol.Long, longDiv.OperationType);
		Assert.True(longDiv.IntegerEdgeCheckDivisorNonZero);
		Assert.False(longDiv.IntegerEdgeCheckSignedMinMinusOne);
		Assert.Equal(64, longDiv.GetIntegerEdgeValueBitWidth(context.Target));

		var smallDiv = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == "/"
				&& candidate.LeftType == TypeSymbol.Byte
				&& candidate.RightType == TypeSymbol.UShort);
		Assert.Equal(TypeSymbol.UShort, smallDiv.OperationType);
		Assert.False(smallDiv.IntegerEdgeCheckSignedMinMinusOne);
		Assert.Equal(16, smallDiv.GetIntegerEdgeValueBitWidth(context.Target));
	}

}

