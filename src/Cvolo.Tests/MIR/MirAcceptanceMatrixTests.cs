using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Records the executable acceptance matrix for typed lowering, control flow,
/// checked Result flow, ownership, invalid injection, cleanup elaboration and
/// generated or intrinsic operation coverage.
/// </summary>
public abstract class MirAcceptanceMatrixTestBase : CompilerTestBase
{
	internal (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		Assert.True(HirVerifier.IsValid(input.Body));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	internal static List<MirInstruction> Trace(MirBody graph)
	{
		var trace = new List<MirInstruction>();
		var visited = new HashSet<int>();
		var current = graph.Blocks[graph.Entry.Ordinal];
		while (visited.Add(current.Id.Ordinal))
		{
			trace.AddRange(current.Instructions);
			var next = MirControlFlow.Successors(current.Terminator)
				.Select(edge => graph.Blocks[edge.Target.Ordinal])
				.FirstOrDefault(block => block.Terminator is not MirTrap);
			if (next is null)
				break;

			current = next;
		}

		return trace;
	}

	internal static int IndexOf(List<MirInstruction> trace, MirInstruction instruction)
	{
		for (var index = 0; index < trace.Count; index++)
		{
			if (ReferenceEquals(trace[index], instruction))
				return index;
		}

		return -1;
	}

	protected void AssertRuntime(string fixture, string expected)
	{
		var name = Path.GetFileNameWithoutExtension(fixture);
		var folder = Path.GetDirectoryName(fixture)!.Replace('\\', '/');
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(fixture, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
			var (runCode, output) = ExecuteBinary(name, folder);
			Assert.Equal(0, runCode);
			Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
		}
	}
}


public sealed class MirAcceptanceMatrixTests : MirAcceptanceMatrixTestBase
{
	/// <summary>
	/// Invalid injected targets, result types, edge arity, inactive payload
	/// reads and stale cleanup receipts are rejected by the verifier layers.
	/// </summary>
	[Fact]
	public void Mir5InvalidInjectionRejected()
	{
		var callGraph = Lower("OwnershipMovePaths/BoundOwnedTransfer.cvl", "Calculate").Mir;
		var callBlock = callGraph.Blocks.First(block => block.Instructions.OfType<MirInvoke>().Any());
		var call = callBlock.Instructions.OfType<MirInvoke>().First();
		var wrongType = call.Type.Equals(callGraph.Signature.ReturnType)
			? TypeSymbol.Int.Identity
			: callGraph.Signature.ReturnType;
		var wrongResult = call with { Type = wrongType };
		var invalidCall = callGraph with
		{
			Blocks = callGraph.Blocks.SetItem(callBlock.Id.Ordinal,
				callBlock with { Instructions = callBlock.Instructions.SetItem(callBlock.Instructions.IndexOf(call), wrongResult) })
		};
		Assert.False(MirStructuralVerifier.IsStructurallyValid(invalidCall));
		Assert.False(MirStructuralVerifier.IsValid(invalidCall));

		var cleanupGraph = Lower("OwnershipMovePaths/BoundExitStorageCleanup.cvl", "Calculate").Mir;
		var site = cleanupGraph.ExitCleanup.Keys.First();
		var missingCleanup = cleanupGraph with { ExitCleanup = cleanupGraph.ExitCleanup.Remove(site) };
		Assert.True(MirStructuralVerifier.IsStructurallyValid(missingCleanup));
		Assert.False(MirSemanticVerifier.IsValid(missingCleanup));
		Assert.False(MirStructuralVerifier.IsValid(missingCleanup));

		var joinGraph = Lower("Flow/BoundConditionalValues.cvl", "ChoosePoint").Mir;
		var branch = Assert.Single(joinGraph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var thenBlock = joinGraph.Blocks[branch.WhenTrue.Target.Ordinal];
		var thenEdge = Assert.IsType<MirGoto>(thenBlock.Terminator).Edge;
		var missingJoinArg = thenBlock with
		{
			Terminator = new MirGoto(thenBlock.Terminator.Origin, thenEdge with { Arguments = [] })
		};
		Assert.False(MirStructuralVerifier.IsValid(joinGraph with
		{
			Blocks = joinGraph.Blocks.SetItem(thenBlock.Id.Ordinal, missingJoinArg)
		}));

		var optionalGraph = Lower("OptionalChaining/BoundAggregateChain/BoundAggregateChain.cvl", "ReadOptionalBox").Mir;
		var optionBranch = Assert.Single(optionalGraph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = optionalGraph.Blocks[optionBranch.Some.Target.Ordinal];
		var none = optionalGraph.Blocks[optionBranch.None.Target.Ordinal];
		var payload = Assert.Single(some.Instructions.OfType<MirOptionPayload>());
		var injectedPayload = new MirOptionPayload(payload.Origin, payload.Type, payload.Option);
		var invalidNone = none with { Instructions = none.Instructions.Add(injectedPayload) };
		var inactivePayload = optionalGraph with
		{
			Blocks = optionalGraph.Blocks.SetItem(none.Id.Ordinal, invalidNone)
		};
		Assert.True(MirStructuralVerifier.IsStructurallyValid(inactivePayload));
		Assert.False(MirSemanticVerifier.IsValid(inactivePayload));
		Assert.False(MirStructuralVerifier.IsValid(inactivePayload));

		var scopeGraph = Lower("DefiniteAssignment/ScalarMirBranch.cvl", "Choose").Mir;
		var scopeBranch = Assert.Single(scopeGraph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var alternative = scopeGraph.Blocks[scopeBranch.WhenFalse.Target.Ordinal];
		var returned = Assert.IsType<MirReturn>(alternative.Terminator);
		var missingReturnExit = scopeGraph with
		{
			Blocks = scopeGraph.Blocks.SetItem(alternative.Id.Ordinal,
				alternative with { Terminator = returned with { ExitedScopes = [] } })
		};
		Assert.False(MirStructuralVerifier.IsStructurallyValid(missingReturnExit));

		var staleGraph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate").Mir;
		var stale = staleGraph with
		{
			CleanupReceipt = staleGraph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() }
		};
		Assert.True(MirStructuralVerifier.IsStructurallyValid(stale));
		Assert.False(MirSemanticVerifier.IsValid(stale));
		Assert.False(MirStructuralVerifier.IsValid(stale));
	}

}
