using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DefiniteAssignmentRejectionTests : DefiniteAssignmentTestBase
{
	[Theory]
	[InlineData("IfThenOnlyReject")]
	[InlineData("IfElseMissingPathReject")]
	[InlineData("PartialStructInitializationReject")]
	[InlineData("RefvarDoesNotInitializeReject")]
	[InlineData("LazyAndConditionReject")]
	[InlineData("LabeledBlockMissingAssignmentReject")]
	[InlineData("LabeledBreakAcrossLoopReject")]
	[InlineData("ForContinueMissingAssignmentReject")]
	[InlineData("ForNamedContinueMissingAssignmentReject")]
	public void ReadsWithoutDefiniteInitialization_AreRejected(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4139", stderr);
	}

}

