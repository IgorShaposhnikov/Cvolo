using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Emitter.LLVM;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionGuardsAndCleanupRoutesTests : MirScalarEmissionTestBase
{
	/// <summary>
	/// Detached fixed arrays use checked local storage; enum values cross the internal ABI.
	/// Independently specified results cover wide flags, switch dispatch,
	/// dynamic indexing and the array induction edge.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/DetachedEnumArrayTransport.cvl", "-O0")]
	[InlineData("MirEmission/DetachedEnumArrayTransport.cvl", "-O3")]
	public void ScalarMirModuleRealizesEnumAndArrayTransport(string fixture, string optimization)
	{
		var mir = Emit(fixture, true);
		Assert.Contains("switch i8", mir);
		Assert.Contains("getelementptr", mir);
		Assert.Contains("icmp ult", mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-array-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Empty(result.StdOut);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// A physical edge inventory belongs to its exact graph revision,
	/// not to another graph with an equal signature and case values.
	/// </summary>
	[Fact]
	public void PhysicalControlPlanRejectsCopiedGraph()
	{
		using var generator = new CodeGenerator("verified-control-identity", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var body = module.Plan.Bodies.First(candidate => !candidate.Control.Edges.IsEmpty);
		var copy = body.Graph with { };

		Assert.NotSame(body.Graph, copy);
		Assert.True(body.Control.MatchesGraph(body.Graph));
		Assert.False(body.Control.MatchesGraph(copy));
	}

	/// <summary>
	/// Verified heap backing cleanup is edge-specific, and cleanup
	/// actions retain staged results across ordinary and counted routes.
	/// </summary>
	[Theory]
	[InlineData("Memory/BoundHeapBody.cvl", "-O0", "mir_release_backing")]
	[InlineData("Memory/BoundHeapBody.cvl", "-O3", "mir_release_backing")]
	[InlineData("Memory/BoundHeapLoops.cvl", "-O0", "mir_release_backing")]
	[InlineData("Memory/BoundHeapLoops.cvl", "-O3", "mir_release_backing")]
	[InlineData("MirEmission/CleanupRoutesAndSnapshots.cvl", "-O0", "mir_cleanup_staged")]
	[InlineData("MirEmission/CleanupRoutesAndSnapshots.cvl", "-O3", "mir_cleanup_staged")]
	[InlineData("MirEmission/FinallyStagedReturn.cvl", "-O0", "mir_cleanup_staged", true)]
	[InlineData("MirEmission/FinallyStagedReturn.cvl", "-O3", "mir_cleanup_staged", true)]
	public void ScalarMirModuleRealizesCleanupRoutes(string fixture, string optimization, string opcode, bool includeTaggedBase = false)
	{
		var mir = Emit(fixture, true, includeTaggedBase);
		Assert.Contains(opcode, mir);
		if (fixture.StartsWith("Memory/", StringComparison.Ordinal))
			Assert.Contains("call void @free", mir);

		var legacy = Emit(fixture, false, includeTaggedBase);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-cleanup-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Empty(result.StdOut);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Numeric domain and bounds failures must terminate in the native process,
	/// not execute an invalid divide or return a manufactured value.
	/// Short-circuit success is covered by the normal control fixture.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/CapturedZeroSizeConflict.cvl", "-O0")]
	[InlineData("MirEmission/CapturedZeroSizeConflict.cvl", "-O3")]
	[InlineData("MirEmission/SliceWideBoundsTrap.cvl", "-O0")]
	[InlineData("MirEmission/SliceWideBoundsTrap.cvl", "-O3")]
	[InlineData("MirEmission/DetachedArrayBoundsTrap.cvl", "-O0")]
	[InlineData("MirEmission/DetachedArrayBoundsTrap.cvl", "-O3")]
	[InlineData("MirEmission/ScalarDivisionTrap.cvl", "-O0")]
	[InlineData("MirEmission/ScalarDivisionTrap.cvl", "-O3")]
	[InlineData("MirEmission/ScalarShiftTrap.cvl", "-O0")]
	[InlineData("MirEmission/ScalarShiftTrap.cvl", "-O3")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeNaN.cvl", "-O0")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeNaN.cvl", "-O3")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeOverflow.cvl", "-O0")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeOverflow.cvl", "-O3")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeUnsignedReject.cvl", "-O0")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeUnsignedReject.cvl", "-O3")]
	public void ScalarMirModuleRetainsFatalNumericGuards(string fixture, string optimization)
	{
		var mir = Emit(fixture, true);
		Assert.Contains("call void @llvm.trap()", mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-trap-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.NotEqual(0, baseline.ExitCode);
			Assert.Equal(baseline.ExitCode, result.ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// The strict route retains the exact generated aggregate capture
	/// environments, including value snapshots and readonly borrowing.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleExecutesDetachedAggregateLambdaCaptures(string optimization)
	{
		using var generator = new CodeGenerator("verified-aggregate-captures", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedAggregateLambdaCaptures.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var captures = module.Plan.Bodies.Where(body => !body.Graph.CaptureSlots.IsEmpty).ToArray();
		Assert.Equal(3, captures.Length);
		Assert.All(captures, body =>
		{
			var slot = Assert.Single(body.Graph.CaptureSlots);
			Assert.True(module.Plan.Structures.ContainsKey(slot.Type));
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_lambda_environment", ir);
		Assert.Contains("mir_capture_reference", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-aggregate-captures-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// A cancelled verification cannot publish a capability; cancellation
	/// at consumption also leaves the destination module unchanged.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsCancellationBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-cancelled", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var original = generator.Module.PrintToString();
		Assert.Throws<OperationCanceledException>(() => executable.GetVerifiedModule(cancellation.Token));
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Throws<OperationCanceledException>(() => generator.Emit(module, file, cancellation.Token));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// A callable revision snapshot cannot be invalidated through frozen bound
	/// facts after binding; the verified route retains its issued revision.
	/// </summary>
	[Fact]
	public void FrozenCallableFactsRejectStaleRevisionBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-stale", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();

		Assert.NotEmpty(executable.Context.Facts.Calls);
		Assert.True(executable.Context.Facts.IsFrozen);
		Assert.Throws<InvalidOperationException>(() => executable.Context.FactsWriter.Calls.Clear());
		Assert.Same(module, executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
	}

	/// <summary>
	/// A safe delegate occupies the same two words after a signature
	/// change. Its frozen invocation contract must not change with it.
	/// </summary>
	[Theory]
	[InlineData("return")]
	[InlineData("parameter")]
	[InlineData("noalias")]
	public void VerifiedModuleRejectsChangedDelegateSignature(string mutation)
	{
		using var generator = new CodeGenerator("verified-logical-delegate", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/StaticAndAggregateDelegateTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		var callable = module.Plan.Types.Values.OfType<DelegateTypeSymbol>().First(type => !type.IsNative && type.Parameters.Count > 0);
		Assert.True(module.PhysicalContracts.TryGetTypeRevision(callable, out var revision));
		var before = revision.DelegateParameters;
		var result = revision.DelegateReturn;

		switch (mutation)
		{
			case "return":
				callable.CompleteSignature(callable.ReturnType == TypeSymbol.Int ? TypeSymbol.UInt : TypeSymbol.Int, callable.Parameters);
				break;

			case "parameter":
				var parameter = callable.Parameters[0];
				var replacement = new ParameterSymbol(parameter.Name, parameter.Type == TypeSymbol.Int ? TypeSymbol.UInt : TypeSymbol.Int);
				callable.CompleteSignature(callable.ReturnType, [replacement, .. callable.Parameters.Skip(1)]);
				break;

			case "noalias":
				callable.Parameters[0].IsNoAlias = !callable.Parameters[0].IsNoAlias;
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(mutation));
		}

		Assert.Equal(result, revision.DelegateReturn);
		Assert.Equal(before.ToArray(), revision.DelegateParameters.ToArray());
		Assert.False(revision.Matches(callable));
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
	}

}

