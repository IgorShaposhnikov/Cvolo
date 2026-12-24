using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnTaggedResultDescriptorTests : CompilerTestBase
{
	[Theory]
	[InlineData("InferredResultHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0")]
	[InlineData("ExternalHeapReturnCleanup", "-O3", "90\n10\n90\n20\n80\n30")]
	[InlineData("PartialOpaqueLexicalHeapCleanup", "-O3", "30\n61\n60\n31\n30\n61\n60\n70\n70\n70\n31\n40\n80\n41\n40\n80\n41")]
	[InlineData("IsolatedOpaqueHeapReturnCleanup", "-O3", "10\n90\n11\n80\n20\n70\n21\n30\n60\n31\n40\n41\n50\n42")]
	[InlineData("ExactStructuralForeachCleanup", "-O3", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n90\n12")]
	[InlineData("CapturedCallbackHeapReturnCleanup", "-O3", "90\n10\n80\n20\n70\n30\n60\n40")]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "-O3", "90\n10\n2\n13\n12\n11\n3\n1\n90\n10\n21\n31\n32\n33\n22\n23\n90\n20\n53\n52\n51\n43\n42\n41\n90\n30")]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "-O3", "90\n10\n60\n60\n90\n10\n90\n20\n71\n80\n70\n90\n20")]
	[InlineData("IndependentHeapReleaseCleanup", "-O3", "10\n90\n11\n10\n90\n20\n61\n62\n63\n91\n30\n40\n71\n72\n73\n92\n41\n40\n71\n72\n92\n41\n50\n81\n82\n93\n50")]
	[InlineData("ScalarReferenceLocalCleanup", "-O3", "10\n81\n11")]
	[InlineData("PrivateBackingAccessCleanup", "-O3", "10\n90\n11\n20\n60\n71\n21\n30\n90\n31\n40\n50\n60\n41\n60\n82\n61\n70\n91\n100\n71")]
	[InlineData("PrivateReturnedLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31\n50\n160\n51\n50\n170\n51\n100\n80\n210\n81")]
	[InlineData("PrivateNullableLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "-O0", "10\n162\n11\n40\n30\n199\n31")]
	[InlineData("PrivateJumpDispositionCleanup", "-O3", "40\n70\n41\n71\n10\n90\n11")]
	[InlineData("PrivatePredecessorDispositionCleanup", "-O3", "10\n20\n90\n21\n10\n20\n90\n11")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "-O3", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("InferredConditionalHeapReturnCleanup", "-O3", "90\n10\n90\n20\n90\n10\n90\n0")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "-O3", "90\n40\n90\n30\n90\n20\n90\n30\n90\n20\n90\n30\n90\n40")]
	[InlineData("EmptyHeapReturnCleanup", "-O3", "90\n10\n8\n90\n0\n70\n0")]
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

