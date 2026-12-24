using System.Reflection;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests.BinaryBinding;

public sealed class BinaryBindingIntegerEdgeStabilityTests : BinaryBindingIntegerEdgeTestBase
{
	[Theory]
	[MemberData(nameof(ParityCases))]
	public void IntegerEdgeBehavior_DoesNotChangeBetweenOptimizationLevels(string caseName)
	{
		var fileName = Fixture(Group, caseName);
		var results = new Dictionary<string, (int Code, string Out)>();

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

			var (runCode, runStdout) = ExecuteBinary(caseName, $"{Root}/{Group}");
			results[optimization] = (runCode, runStdout);
		}

		Assert.Equal(results["-O0"].Code, results["-O3"].Code);
		Assert.Equal(results["-O0"].Out, results["-O3"].Out);
	}


	[Fact]
	public void ShiftWidth_IsDerivedFromLeftOperandSemanticWidth()
	{
		var (_, context) = AnalyzeProject(Fixture(Group, "Bindings"));
		AssertNoSemanticErrors(context);

		var byteShift = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == "<<"
				&& candidate.LeftType == TypeSymbol.Byte
				&& candidate.RightType == TypeSymbol.Int);
		Assert.True(byteShift.IntegerEdgeCheckShiftCountDomain);
		Assert.Equal(8, byteShift.GetIntegerEdgeValueBitWidth(context.Target));

		var longShift = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == ">>"
				&& candidate.LeftType == TypeSymbol.Long
				&& candidate.RightType == TypeSymbol.Long);
		Assert.True(longShift.IntegerEdgeCheckShiftCountDomain);
		Assert.Equal(64, longShift.GetIntegerEdgeValueBitWidth(context.Target));

		var uintLogicalShift = Assert.Single(
			context.ResolvedBinaryExpressions.Values,
			candidate => candidate.Operator == ">>>"
				&& candidate.LeftType == TypeSymbol.UInt
				&& candidate.RightType == TypeSymbol.Int);
		Assert.True(uintLogicalShift.IntegerEdgeCheckShiftCountDomain);
		Assert.Equal(32, uintLogicalShift.GetIntegerEdgeValueBitWidth(context.Target));
		Assert.Equal(TypeSymbol.UInt, uintLogicalShift.LeftConversion!.ValueType);
	}

}

