using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirAcceptanceGeneratedAndIntrinsicTests : MirAcceptanceMatrixTestBase
{
	/// <summary>
	/// Generated thunks, closures, globals and intrinsics stay within bounded
	/// verified graphs with deterministic dumps and native execution parity.
	/// </summary>
	[Fact]
	public void Mir7GeneratedAndIntrinsicCoverage()
	{
		const string delegateFile = "Delegates/BoundMethodHir.cvl";
		var (_, fromLocal) = Lower(delegateFile, "FromLocal");
		var method = Assert.Single(fromLocal.Blocks.SelectMany(block => block.Instructions).OfType<MirBoundMethodDelegate>());
		Assert.True(MirStructuralVerifier.IsValid(method.Thunk));
		Assert.NotNull(method.Thunk.ForwardingThunk!.ContextReceiver);

		var (_, lambdaGraph) = Lower("Delegates/BoundLambdaBodies.cvl", "Snapshot");
		var lambda = Assert.Single(lambdaGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirLambda>());
		Assert.True(MirStructuralVerifier.IsValid(lambda.Implementation));
		Assert.NotSame(lambdaGraph.Revision, lambda.Implementation.Revision);

		var (_, intrinsicGraph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		Assert.Equal(3, intrinsicGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirIntrinsic>().Count());
		Assert.Single(intrinsicGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>());

		var (_, globalGraph) = Lower("TryCatch/BoundResultNestedFinally.cvl", "main");
		Assert.NotEmpty(globalGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirGlobalAddress>());

		var (_, firstDumpGraph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		var (_, secondDumpGraph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		Assert.Equal(MirDump.Write(firstDumpGraph), MirDump.Write(secondDumpGraph));
		Assert.Contains("state=Verified", MirDump.Write(firstDumpGraph), StringComparison.Ordinal);

		foreach (var graph in new[] { fromLocal, lambdaGraph, intrinsicGraph, globalGraph })
		{
			Assert.True(MirStructuralVerifier.IsValid(graph));
			Assert.InRange(graph.Blocks.Length, 1, 128);
			Assert.InRange(graph.Blocks.Sum(block => block.Instructions.Length), 0, 512);
		}

		AssertRuntime(delegateFile, string.Empty);
		AssertRuntime("CompileTimeOps/BoundIntrinsicCalls.cvl", string.Empty);
	}

}

