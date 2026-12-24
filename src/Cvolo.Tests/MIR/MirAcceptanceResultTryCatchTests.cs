using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirAcceptanceResultTryCatchTests : MirAcceptanceMatrixTestBase
{
	/// <summary>
	/// Checked Result steps dispatch active variants once, preserve nested
	/// catch and finally regions and never fabricate payload defaults.
	/// </summary>
	[Fact]
	public void Mir3ResultTryCatchFinallyDispatch()
	{
		const string executionFile = "TryCatch/BoundResultExecution.cvl";
		var (_, execution) = Lower(executionFile, "main");
		var branches = execution.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.NotEmpty(branches);
		var invokes = execution.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>().ToArray();
		Assert.NotEmpty(invokes);

		const string nonDefaultableFile = "TryCatch/BoundResultNonDefaultable.cvl";
		var (_, nonDefaultable) = Lower(nonDefaultableFile, "main");
		Assert.DoesNotContain(nonDefaultable.Blocks.SelectMany(block => block.Instructions),
			instruction => instruction is MirDefaultConstant or MirFormDefault);
		Assert.NotEmpty(nonDefaultable.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());

		const string nestedFile = "TryCatch/BoundResultNestedFinally.cvl";
		var (_, nested) = Lower(nestedFile, "main");
		Assert.True(nested.Blocks.Count(block => block.Terminator is MirResultBranch) >= 2);
		Assert.NotEmpty(nested.CleanupActions);

		AssertRuntime(executionFile, string.Empty);
		AssertRuntime(nonDefaultableFile, string.Empty);
		AssertRuntime(nestedFile, string.Empty);
	}

}

