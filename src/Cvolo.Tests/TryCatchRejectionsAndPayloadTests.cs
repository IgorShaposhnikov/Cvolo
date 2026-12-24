using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class TryCatchRejectionsAndPayloadTests : TryCatchTestBase
{
	[Theory]
	[InlineData("DuplicateCatchClause", "Duplicate `catch` block clause detected")]
	[InlineData("UnreachableClause", "is unreachable")]
	[InlineData("UncoveredErrorType", "has no matching `catch` clause")]
	[InlineData("LambdaMissingReturn", "must end with a `return` statement")]
	[InlineData("PatternNotErrorAttribute", "not marked `[Error]`")]
	[InlineData("ValuePatternOnStruct", "to be an `enum`")]
	[InlineData("NestedCatch", "requires a valid left-hand expression")]
	[InlineData("UntypedDeclCatch", "requires a valid left-hand expression")]
	public void Semantic_Rejections(string caseName, string expectedError)
	{
		var fileName = $"TryCatch/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedResultExecutionSupportsNonDefaultablePayloads(string optimization)
	{
		const string file = "TryCatch/BoundResultNonDefaultable.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultNonDefaultable", "TryCatch");
		Assert.Equal(0, runCode);
	}


	[Fact]
	public void CatchExpressionRejectsAnUnattributedResultLookalike()
	{
		var (exitCode, _, stderr) = RunCompiler("TryCatch/BoundCatchLookalikeFail.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL1051", stderr);
	}

}

