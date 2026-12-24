using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnPhysicalBackingLoanTests : MemoryTestBase
{
	[Theory]
	[InlineData("VerifiedDetachedResultHeapCleanup", "alloc 1\n10\nfree 1\n11\nalloc 2\n20\nfree 2\n21\nalloc 3\n20\nfree 3\n30")]
	[InlineData("VerifiedStructuralForeachCleanup", "alloc 1\nalloc 2\n61\nfree 2\nalloc 3\n62\nfree 3\nalloc 4\n63\nfree 4\n80\n90\nfree 1\n12\nalloc 5\nalloc 6\n61\nfree 6\nalloc 7\n62\nfree 7\n80\n90\nfree 5\n11\nalloc 8\nalloc 9\n61\nfree 9\nalloc 10\n62\nfree 10\n80\n90\nfree 8\n12\nalloc 11\n80\n90\nfree 11\n12")]
	[InlineData("PartialOpaqueHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n11\nalloc 3\nalloc 4\n20\n91\nfree 4\n21\nalloc 5\nalloc 6\n20\nalloc 7\n81\nfree 7\n91\nfree 6\n21")]
	[InlineData("NullableHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\n90\nfree 3\n80\nfree 2\n10\nalloc 4\nalloc 5\nalloc 6\n90\nfree 6\n80\nfree 5\nfree 4\n0\nalloc 7\n70\nfree 7\n0")]
	[InlineData("PartialOpaqueReceiverHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n10\nalloc 3\nalloc 4\n20\n80\nfree 4\n21\nalloc 5\nalloc 6\n30\n31\n70\nfree 6\n30")]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n11\nalloc 3\nalloc 4\n20\n30\n91\nfree 4\n31")]
	[InlineData("ExternalOpaqueHeapCleanup", "alloc 1\nalloc 2\n20\n90\nfree 2\n10\nalloc 3\n20\n80\nfree 3\n21\nalloc 4\nalloc 5\n21\n70\nfree 5\n30\nalloc 6\nalloc 7\n40\n21\n60\nfree 7\n41")]
	[InlineData("GenericExtensionHeapReturnCleanup", "alloc 1\nalloc 2\n90\nfree 2\n10\nalloc 3\nalloc 4\n80\nfree 4\n20\nalloc 5\nalloc 6\n70\nfree 6\n30\nalloc 7\nalloc 8\n60\nfree 8\n40")]
	[InlineData("PrivateScalarLoanAccessCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n111\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n41\n30\n81\nfree 6\n31")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateUnresolvedRoutedCleanup", "alloc 1\nalloc 2\n10\nalloc 3\n40\nalloc 4\n80\nfree 4\nalloc 5\n60\nfree 5\n90\nfree 2\n11\nalloc 6\nalloc 7\n10\nalloc 8\n40\nalloc 9\n80\nfree 9\nalloc 10\n60\nfree 10\n90\nfree 7\n11")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n117\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n129\nfree 6\n31")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n162\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n40\n30\n199\nfree 8\nfree 6\n31")]
	public void HeapReturnReleasesPhysicalBackingExactlyOnce(string name, string expected)
	{
		AssertPhysicalBackingTrace(name, expected, "-O0");
	}
}

