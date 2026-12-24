using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnPhysicalBackingVerifiedTests : MemoryTestBase
{
	[Theory]
	[InlineData("BoundHeapBody", "alloc 1\nalloc 2\nfree 2\nfree 1")]
	[InlineData("VerifiedProtectedHeapCleanup", "alloc 1\nalloc 2\nalloc 3\n30\nfree 3\n20\nfree 2\nalloc 4\n40\nfree 4\n10\nfree 1\n1\nalloc 5\nalloc 6\nalloc 7\n30\nfree 7\n20\nfree 6\nalloc 8\n40\nfree 8\n10\nfree 5\n2\nalloc 9\nalloc 10\n60\nfree 10\nalloc 11\n70\nfree 11\n50\nfree 9\n4\nalloc 12\nalloc 13\n60\nfree 13\nalloc 14\n70\nfree 14\n50\nfree 12\n3\nalloc 15\nalloc 16\n90\nfree 16\n80\nfree 15")]
	[InlineData("DirectHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\n90\nfree 3\nfree 2\n10\nalloc 4\nalloc 5\nalloc 6\n90\nfree 6\nfree 4\n20")]
	[InlineData("PartialOpaqueForeachHeapCleanup", "alloc 1\nalloc 2\n10\nalloc 3\n61\nfree 3\nalloc 4\n62\nfree 4\nalloc 5\n63\nfree 5\n90\nfree 2\n11\nalloc 6\nalloc 7\n10\nalloc 8\n61\nfree 8\nalloc 9\n62\nfree 9\n90\nfree 7\n11\nalloc 10\nalloc 11\n20\nalloc 12\n71\nfree 12\nalloc 13\n72\nfree 13\nalloc 14\n73\nfree 14\n91\nfree 11\n21\nalloc 15\nalloc 16\n20\nalloc 17\n71\nfree 17\nalloc 18\n72\nfree 18\n91\nfree 16\n21")]
	[InlineData("PartialOpaqueCallbackHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n20\nalloc 3\nalloc 4\n20\n80\nfree 4\n30\nalloc 5\nalloc 6\n30\n39\n70\nfree 6\n40")]
	[InlineData("IsolatedOpaqueHeapReturnCleanup", "10\nalloc 1\nalloc 2\n90\nfree 2\n11\nalloc 3\n80\nfree 3\n20\nalloc 4\nalloc 5\n70\nfree 5\n21\nalloc 6\nalloc 7\n30\n60\nfree 7\n31\nalloc 8\nalloc 9\n40\n41\n50\nfree 9\n42")]
	[InlineData("ExactStructuralForeachCleanup", "alloc 1\nalloc 2\nalloc 3\n61\nfree 3\nalloc 4\n62\nfree 4\nalloc 5\n63\nfree 5\n90\nfree 2\n12\nalloc 6\nalloc 7\nalloc 8\n61\nfree 8\nalloc 9\n62\nfree 9\n90\nfree 7\n11\nalloc 10\nalloc 11\nalloc 12\n61\nfree 12\nalloc 13\n62\nfree 13\n90\nfree 11\n12\nalloc 14\nalloc 15\n90\nfree 15\n12")]
	[InlineData("ScalarReferenceLocalCleanup", "alloc 1\nalloc 2\n10\n81\nfree 2\n11")]
	[InlineData("PrivateWholeObjectLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n111\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n61\n30\n141\nfree 8\nfree 6\nfree 5\n31\nalloc 9\nalloc 10\nalloc 11\nalloc 12\n91\n70\n100\nfree 12\nfree 10\n71")]
	[InlineData("PrivateReceiverLoanCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n120\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n51\n40\n161\nfree 8\nfree 7\n41")]
	[InlineData("PrivateNullableLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateJumpDispositionCleanup", "alloc 1\nalloc 2\nalloc 3\n40\nalloc 4\n70\nfree 4\nalloc 5\n41\nalloc 6\n71\nfree 6\n10\n90\nfree 2\n11")]
	[InlineData("PrivatePredecessorDispositionCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n20\n90\nfree 3\n21\nalloc 4\nalloc 5\nalloc 6\n10\n20\n90\nfree 6\n11")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n142\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n40\n30\n164\nfree 8\nfree 6\n31")]
	[InlineData("PrivateErrorDispositionCleanup", "alloc 1\n10\nalloc 2\n40\nalloc 3\n72\nfree 3\n11\nalloc 4\n10\nalloc 5\n40\nalloc 6\nalloc 7\n73\nfree 7\n72\nfree 6\n11\nalloc 8\n10\nalloc 9\n40\nalloc 10\nalloc 11\n73\nfree 11\n72\nfree 10\n11")]
	public void HeapReturnReleasesPhysicalBackingExactlyOnce(string name, string expected)
	{
		AssertPhysicalBackingTrace(name, expected, "-O0");
	}
}

