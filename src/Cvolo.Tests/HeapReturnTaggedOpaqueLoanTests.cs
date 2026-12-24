using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

public sealed class HeapReturnTaggedOpaqueLoanTests : CompilerTestBase
{
	[Theory]
	[InlineData("InferredTaggedHeapReturnCleanup", "-O3", "90\n10\n90\n0\n70\n7")]
	[InlineData("PartialOpaqueOwnerDeferHeapCleanup", "-O3", "10\n90\n11\n10\n12\n2\n11\n1\n90\n11\n20\n80\n72\n71\n70\n60\n91\n21\n20\n80\n72\n71\n70\n60\n91\n21\n40\n80\n72\n70\n60\n92\n41\n40\n80\n72\n70\n60\n92\n41\n10\n2\n13\n12\n11\n3\n1\n90\n11\n20\n21\n31\n32\n33\n22\n23\n90\n21\n30\n53\n52\n51\n43\n42\n41\n90\n31")]
	[InlineData("PartialOpaqueHeapCleanup", "-O3", "10\n90\n11\n20\n91\n21\n20\n81\n91\n21")]
	[InlineData("DisjointOpaqueHeapCleanup", "-O3", "10\n90\n11")]
	[InlineData("NestedHeapScalarCleanup", "-O3", "10\n11\n20\n30\n31")]
	[InlineData("GenericHeapReturnCleanup", "-O3", "90\n10\n80\n20")]
	[InlineData("ConsoleHeapReturnCleanup", "-O3", "100\n90\n10\n30\n80\n30")]
	[InlineData("InferredDeferHeapReturnCleanup", "-O3", "80\n70\n90\n10")]
	[InlineData("PartialOpaqueCallbackHeapCleanup", "-O3", "10\n90\n20\n20\n80\n30\n30\n39\n70\n40")]
	[InlineData("ExternalOpaqueHeapCleanup", "-O3", "20\n90\n10\n20\n80\n21\n21\n70\n30\n40\n21\n60\n41")]
	[InlineData("PrivateScalarArrayCleanup", "-O3", "40\n10\n63\n90\n11\n91\n20\n91\n30")]
	[InlineData("PrivateScalarLoanAccessCleanup", "-O3", "10\n111\n11\n41\n30\n81\n31")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "-O0", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("PrivateEmptyScopeReleaseCleanup", "-O3", "40\n10\n90\n11")]
	[InlineData("PrivateConditionalDispositionCleanup", "-O3", "10\n20\n90\n11\n10\n20\n90\n21")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "-O3", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "-O3", "90\n10\n90\n0")]
	[InlineData("MutableDescriptorHeapReturnCleanup", "-O3", "90\n20\n90\n10\n90\n20\n90\n20\n90\n20\n90\n10\n90\n20\n90\n0\n90\n0")]
	[InlineData("LoopRecoveredHeapReturnCleanup", "-O3", "90\n10\n70\n70\n90\n10\n90\n20\n80\n80\n90\n20\n60\n90\n10\n60\n60\n90\n20")]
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

