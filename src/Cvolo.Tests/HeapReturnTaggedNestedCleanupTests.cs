using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnTaggedNestedCleanupTests : CompilerTestBase
{
	[Theory]
	[InlineData("TaggedHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0")]
	[InlineData("InferredOwnerDeferHeapReturnCleanup", "-O3", "90\n10\n12\n2\n11\n1\n90\n10")]
	[InlineData("HeapSliceReturnCleanup", "-O3", "70\n80")]
	[InlineData("PartialOpaqueProtectedHeapCleanup", "-O3", "10\n80\n70\n60\n90\n11\n10\n80\n70\n60\n90\n11\n20\n71\n81\n91\n21\n20\n81\n91\n21\n30\n72\n31\n30\n73\n72\n31\n30\n73\n72\n31")]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "-O3", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("TerminalHeapReleaseOrder", "-O3", "60\n70\n80\n90\n10\n70\n80\n90\n10")]
	[InlineData("ReceiverHeapReturnCleanup", "-O3", "90\n20\n80\n10")]
	[InlineData("RoutedActionHeapCleanup", "-O3", "80\n70\n90\n10\n80\n70\n90\n10")]
	[InlineData("PartialOpaqueForeachHeapCleanup", "-O3", "10\n61\n62\n63\n90\n11\n10\n61\n62\n90\n11\n20\n71\n72\n73\n91\n21\n20\n71\n72\n91\n21")]
	[InlineData("PartialOpaqueLambdaHeapCleanup", "-O3", "9\n90\n10\n19\n80\n20\n29\n70\n30\n39\n60\n40")]
	[InlineData("GenericExtensionHeapReturnCleanup", "-O3", "90\n10\n80\n20\n70\n30\n60\n40")]
	[InlineData("PrivateReboundLoanCleanup", "-O3", "10\n90\n11\n10\n90\n11\n60\n40\n100\n41\n130\n110\n150\n111\n171\n160\n200\n161")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "-O0", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateUnresolvedRoutedCleanup", "-O3", "10\n40\n80\n60\n90\n11\n10\n40\n80\n60\n90\n11")]
	[InlineData("PrivateErrorDispositionCleanup", "-O3", "10\n40\n72\n11\n10\n40\n73\n72\n11\n10\n40\n73\n72\n11")]
	[InlineData("NullableHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0\n70\n0")]
	[InlineData("DefaultHeapReturnCleanup", "-O3", "90\n10\n90\n0\n70\n0")]
	[InlineData("ForInvariantHeapReturnCleanup", "-O3", "80\n90\n10\n70\n70\n70\n80\n90\n10\n60\n60\n10\n60\n20\n40\n50\n70\n40\n50\n70\n80\n90\n10")]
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

