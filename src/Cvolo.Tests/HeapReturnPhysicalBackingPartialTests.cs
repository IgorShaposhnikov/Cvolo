using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnPhysicalBackingPartialTests : MemoryTestBase
{
	[Theory]
	[InlineData("BoundHeapDestructor", "alloc 1\n42\nfree 1\n42")]
	[InlineData("VerifiedIndexedForeachCleanup", "alloc 1\nalloc 2\n61\nfree 2\nalloc 3\n62\nfree 3\nalloc 4\n63\nfree 4\n90\nfree 1\n12\nalloc 5\nalloc 6\n61\nfree 6\nalloc 7\n62\nfree 7\n90\nfree 5\n11\nalloc 8\nalloc 9\n61\nfree 9\nalloc 10\n62\nfree 10\n90\nfree 8\n12\nalloc 11\nalloc 12\n71\nfree 12\nalloc 13\n72\nfree 13\nalloc 14\n73\nfree 14\n91\nfree 11\n22\nalloc 15\nalloc 16\n71\nfree 16\nalloc 17\n72\nfree 17\n91\nfree 15\n21\nalloc 18\nalloc 19\n71\nfree 19\nalloc 20\n72\nfree 20\n91\nfree 18\n22")]
	[InlineData("InferredTryHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n70\nfree 4\nalloc 5\n80\nfree 5\n90\nfree 3\nfree 2\n10\nalloc 6\nalloc 7\nalloc 8\nalloc 9\n70\nfree 9\nalloc 10\n80\nfree 10\n90\nfree 8\nfree 6\n20")]
	[InlineData("PartialOpaqueProtectedHeapCleanup", "alloc 1\nalloc 2\n10\nalloc 3\nalloc 4\n80\nfree 4\n70\nfree 3\nalloc 5\n60\nfree 5\n90\nfree 2\n11\nalloc 6\nalloc 7\n10\nalloc 8\nalloc 9\n80\nfree 9\n70\nfree 8\nalloc 10\n60\nfree 10\n90\nfree 7\n11\nalloc 11\nalloc 12\n20\nalloc 13\n71\nfree 13\nalloc 14\n81\nfree 14\n91\nfree 12\n21\nalloc 15\nalloc 16\n20\nalloc 17\n81\nfree 17\n91\nfree 16\n21\nalloc 18\n30\nalloc 19\n72\nfree 19\n31\nalloc 20\n30\nalloc 21\nalloc 22\n73\nfree 22\n72\nfree 21\n31\nalloc 23\n30\nalloc 24\nalloc 25\n73\nfree 25\n72\nfree 24\n31")]
	[InlineData("IndependentHeapReleaseCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n90\nfree 3\n11\nalloc 4\nalloc 5\nalloc 6\n10\n90\nfree 6\n20\nalloc 7\nalloc 8\nalloc 9\n61\nfree 9\nalloc 10\n62\nfree 10\nalloc 11\n63\nfree 11\n91\nfree 8\n30\nalloc 12\nalloc 13\n40\nalloc 14\n71\nfree 14\nalloc 15\n72\nfree 15\nalloc 16\n73\nfree 16\n92\nfree 13\n41\nalloc 17\nalloc 18\n40\nalloc 19\n71\nfree 19\nalloc 20\n72\nfree 20\n92\nfree 18\n41\nalloc 21\nalloc 22\n50\nalloc 23\n81\nfree 23\nalloc 24\n82\nfree 24\n93\nfree 22\n50")]
	[InlineData("DetachedSnapshotHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n11\nalloc 3\nalloc 4\n20\n30\n91\nfree 4\n31")]
	[InlineData("PartialStructuralForeachCleanup", "alloc 1\nalloc 2\n12\nalloc 3\n61\nfree 3\nalloc 4\n62\nfree 4\nalloc 5\n63\nfree 5\n90\nfree 2\n13\nalloc 6\nalloc 7\n12\nalloc 8\n61\nfree 8\nalloc 9\n62\nfree 9\n90\nfree 7\n13\nalloc 10\nalloc 11\n12\nalloc 12\n61\nfree 12\nalloc 13\n62\nfree 13\n90\nfree 11\n13\nalloc 14\nalloc 15\n12\n90\nfree 15\n13")]
	[InlineData("ExtensionHeapReturnCleanup", "alloc 1\nalloc 2\n90\nfree 2\n11\nalloc 3\nalloc 4\n21\n80\nfree 4\n22\n11\nalloc 5\nalloc 6\n70\nfree 6\n50")]
	[InlineData("PrivateReboundLoanCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n90\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n10\n90\nfree 8\nfree 7\nfree 6\n11\nalloc 9\nalloc 10\nalloc 11\nalloc 12\nalloc 13\n60\n40\n100\nfree 13\nfree 12\nfree 10\n41\nalloc 14\nalloc 15\nalloc 16\nalloc 17\nalloc 18\n130\n110\n150\nfree 18\nfree 17\nfree 15\n111\nalloc 19\nalloc 20\nalloc 21\nalloc 22\nalloc 23\n171\n160\n200\nfree 23\nfree 22\n161")]
	[InlineData("PrivateFieldReborrowCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateUnionLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateRoutedDispositionCleanup", "alloc 1\nalloc 2\n10\nalloc 3\n40\nalloc 4\nalloc 5\n80\nfree 5\n70\nfree 4\nalloc 6\n60\nfree 6\n90\nfree 2\n11\nalloc 7\nalloc 8\n10\nalloc 9\n40\nalloc 10\nalloc 11\n80\nfree 11\n70\nfree 10\nalloc 12\n60\nfree 12\n90\nfree 8\n11")]
	[InlineData("PrivateResultLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateDescriptorReplacementCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n142\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n40\n30\n164\nfree 8\nfree 6\n31")]
	public void HeapReturnReleasesPhysicalBackingExactlyOnce(string name, string expected)
	{
		AssertPhysicalBackingTrace(name, expected, "-O0");
	}
}

