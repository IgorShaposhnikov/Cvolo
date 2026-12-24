using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnTaggedBasicsTests : CompilerTestBase
{
	[Theory]
	[InlineData("NormalScopeHeapReturnCleanup", "-O3", "80\n70\n90\n10\n60\n90\n10")]
	[InlineData("InferredTryHeapReturnCleanup", "-O3", "70\n80\n90\n10\n70\n80\n90\n20")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "-O3", "90\n20\n80\n30\n70\n30")]
	[InlineData("PartialOpaqueDescriptorHeapCleanup", "-O3", "10\n90\n41\n20\n80\n21\n7\n20\n80\n0")]
	[InlineData("DetachedSnapshotHeapCleanup", "-O3", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("PartialStructuralForeachCleanup", "-O3", "12\n61\n62\n63\n90\n13\n12\n61\n62\n90\n13\n12\n61\n62\n90\n13\n12\n90\n13")]
	[InlineData("DirectCallbackHeapReturnCleanup", "-O3", "90\n10")]
	[InlineData("RoutedOuterOwnerCleanup", "-O3", "80\n70\n60\n90\n10\n80\n70\n60\n90\n10\n40\n50\n60\n40\n50\n60\n90\n20")]
	[InlineData("PartialOpaqueTargetedDeferHeapCleanup", "-O3", "10\n90\n11\n10\n60\n60\n90\n11\n20\n90\n21\n20\n71\n80\n70\n90\n21")]
	[InlineData("PartialOpaqueReceiverHeapCleanup", "-O3", "10\n90\n10\n20\n80\n21\n30\n31\n70\n30")]
	[InlineData("ExtensionHeapReturnCleanup", "-O3", "90\n11\n21\n80\n22\n11\n70\n50")]
	[InlineData("PrivateWholeObjectLoanCleanup", "-O3", "10\n111\n11\n61\n30\n141\n31\n91\n70\n100\n71")]
	[InlineData("PrivateReceiverLoanCleanup", "-O3", "10\n120\n11\n51\n40\n161\n41")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateNullableLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateRoutedDispositionCleanup", "-O3", "10\n40\n80\n70\n60\n90\n11\n10\n40\n80\n70\n60\n90\n11")]
	[InlineData("PrivateUnresolvedOnlyCleanup", "-O3", "10\n11")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "-O3", "10\n162\n11\n40\n30\n199\n31")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "-O3", "90\n20\n90\n10\n90\n20\n90\n10\n90\n30\n90\n40")]
	[InlineData("LoopInvariantHeapReturnCleanup", "-O3", "90\n10\n70\n70\n70\n90\n10\n80\n80\n90\n10\n60\n60\n10\n60\n20\n10")]
	public void TaggedHeapReturnDischargesUnrelatedOwners(string name, string optimization, string expected)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}
}

