using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ForEachTests : CompilerTestBase
{
	[Theory]
	[InlineData("ArrayBasic", "10,20,30,40,50,")]
	[InlineData("SliceBasic", "7,8,9,10,")]
	[InlineData("SliceParam", "26")]
	[InlineData("UserDefinedBasic", "0,1,2,3,")]
	[InlineData("VarMutableItem", "10,20,30,40,50,")]
	[InlineData("ExplicitItemType", "0,1,2,")]
	[InlineData("BreakContinue", "1,2,4,")]
	[InlineData("EnumeratorBreakContinue", "1,2,4,")]
	[InlineData("EnumeratorDefer", "get-enum;1,dtor;done")]
	[InlineData("LabeledForeach", "10:102020:102030:102040:1020")]
	[InlineData("NestedForeach", "13,14,23,24,")]
	[InlineData("RefVarArray", "10,20,30,40,50,")]
	[InlineData("ValRefCurrent", "10,20,30,")]
	[InlineData("VarRefCurrent", "1000,2000,3000,|10,20,30")]
	[InlineData("RefVarEnumerator", "100,200,300")]
	[InlineData("AmbiguousOverloadsOk", "0123")]
	[InlineData("BoundAggregateForeach", "5")]
	public void ForEachBehavior(string caseName, string expected)
	{
		var fileName = $"ForEach/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "ForEach");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, runStdout);
	}

}

public class NoGenericList
{
	public object[] arr;

	public void Add(object item)
	{
		arr[0] = item;
	}

	public object Get(int i)
	{
		return arr[i];
	}
}

public class Num
{
	public Num(NoGenericList list)
	{
		//list.Add(1);
		//list.Add(2);
		//list.Add(3);

		var sum = 0;
		for (var i = 0; i < 10; i++)
		{
			sum += (int)list.Get(i);
		}
	}

	public int CompareTo(Num? obj)
	{
		if (obj.GetType() != typeof(Num))
			return -1;

		throw new NotImplementedException();
	}
}
