using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DeferRejectionTests : CompilerTestBase
{
	[Theory]
	[InlineData("DeferLabelNotFound", "CVL1061", "`defer Nope { ... }` refers to a label `Nope` not in scope")]
	[InlineData("BreakLabelNotFound", "CVL1061", "`break Nope;` refers to a label `Nope` not in scope")]
	[InlineData("DuplicateLabelError", "CVL1062", "Label 'L' redeclared in the same enclosing scope")]
	[InlineData("DeferReturnLeak", "CVL1063", "Control flow cannot leave a `defer` body")]
	[InlineData("DeferBreakLeak", "CVL1063", "Control flow cannot leave a `defer` body")]
	[InlineData("DeferContinueLeak", "CVL1063", "Control flow cannot leave a `defer` body")]
	[InlineData("DeferNested", "CVL1064", "`defer` cannot be nested inside another `defer`")]
	[InlineData("DeferEmpty", "CVL1065", "`defer` requires a statement or block body")]
	[InlineData("BareBreak", "CVL1066", "`break` requires a label in this version")]
	public void DeferRejections(string caseName, string expectedId, string expectedMessage)
	{
		var (exitCode, _, stderr) = RunCompiler($"Defer/{caseName}.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains(expectedId, stderr);
		Assert.Contains(expectedMessage, stderr);
	}
}

