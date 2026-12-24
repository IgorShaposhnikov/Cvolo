using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ContextualDefaultExecutionTests : CompilerTestBase
{
	[Theory]
	[InlineData("DefaultStructFieldSafe", "0 0")]
	[InlineData("DefaultEmbeddedPtrAccept", "5")]
	[InlineData("DefaultBigStruct", "0 0")]
	[InlineData("DefaultOptionRefNpo", "none")]
	[InlineData("DefaultArrayEmbedded", "ok")]
	[InlineData("DefaultEnumAccept", "red")]
	[InlineData("GlobalDefaultStruct", "0 0")]
	[InlineData("BareFieldDefaults", "0")]
	[InlineData("GlobalBareFieldDefaults", "0")]
	[InlineData("GlobalTaggedDefaults", "NNN 0")]
	[InlineData("DefaultArrayOfTaggedOption", "NNN 0")]
	[InlineData("BoundAggregateArray", "7\n1")]
	[InlineData("DefaultNestedStructOption", "none 0")]
	[InlineData("DefaultEmptyArrayInit", "NN")]
	[InlineData("GenericDefaultEligible", "0 0")]
	[InlineData("GenericDefaultOption", "none")]
	[InlineData("GenericBoxIntDefault", "0")]
	[InlineData("GenericBoxVoidPtrDefault", "ok")]
	[InlineData("GenericExtensionDefaultOk", "0")]
	[InlineData("DefaultPrivateCtorStruct", "0")]
	[InlineData("DefaultPrivateRawField", "0")]
	public void Execution_Success(string caseName, string expected)
	{
		var fileName = $"ContextualDefault/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "ContextualDefault");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

}

