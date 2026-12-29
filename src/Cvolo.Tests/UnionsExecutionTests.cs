using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnionsExecutionTests : CompilerTestBase
{
	/// <summary>
	/// Runs union fixtures that must compile and produce the expected output.
	/// </summary>
	[Theory]
	[InlineData("UnionDecl", "Integer: 42")]
	[InlineData("UnionFieldAccess", "Ok: 42")]
	[InlineData("UnionExtension", "Some: 100, IsSome: 1\nEmpty option created.")]
	[InlineData("OptionSwitchPromotion", "Some: 99")]
	[InlineData("NullOption", "Safe Option null initialized successfully.\nRaw pointer is null as expected.")]
	[InlineData("ResultConstructorTag", "0")]
	[InlineData("VariantSelectionWriteSuccess", "2")]
	[InlineData("ContextualUnionInitSuccess", "42\nHello\nNone\n5,10")]
	[InlineData("ActiveVariantFlowSuccess", "1\ntwo\n3\n4\n4\n4")]
	[InlineData("ContextualGenericUnionInitSuccess", "42\n7")]
	[InlineData("ContextualOwnedUnionInitSuccess", "some=7\nDone\nDropping: 7")]
	public void Execution_Success(string caseName, string expected)
	{
		var fileName = $"Unions/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Unions");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

}

