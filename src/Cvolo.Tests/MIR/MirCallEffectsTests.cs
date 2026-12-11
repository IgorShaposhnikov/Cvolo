using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirCallEffectsTests : CompilerTestBase
{
	/// <summary>
	/// A proved scalar source call preserves caller facts, including
	/// transitive calls and recursion. Opaque leaves remain barriers.
	/// The same transfer without the body evidence is conservative.
	/// </summary>
	[Fact]
	public void VerifiedCallClosurePreservesOnlyProvedFacts()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declarations = context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name is
			"Leaf" or "Relay" or "Recurse" or "ExternalEffect" or "RelayEffect" or "Calculate").ToArray();
		Assert.Equal(6, declarations.Length);
		var effects = MirCallEffects.Analyze(context, declarations);
		var missingLeaf = MirCallEffects.Analyze(context, declarations.Where(declaration => declaration.Name != "Leaf"));
		var graph = Lower(context, "Calculate");
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		var local = Assert.Single(graph.Locals).Id;
		var initial = MirArrayStateFlow.Snapshot.Empty;
		initial = initial with
		{
			Locals = initial.Locals.Add(local, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(local)
		};
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var proved = new MirArrayStateFlow(graph, scopes, effects: effects);
		var opaque = new MirArrayStateFlow(graph, scopes);
		var targets = new[] { "Relay", "Recurse", "RelayEffect" }
			.ToDictionary(name => Lower(context, name).Signature.Callable, name => name);
		var observed = new HashSet<string>();

		foreach (var block in graph.Blocks)
		{
			foreach (var call in block.Instructions.OfType<MirInvoke>())
			{
				var name = targets[call.Selection.Signature.Callable];
				observed.Add(name);
				var preserves = name is "Relay" or "Recurse";
				Assert.Equal(preserves, effects.PreservesLocalFacts(graph, call));
				Assert.Equal(name == "Recurse", missingLeaf.PreservesLocalFacts(graph, call));
				var ordinal = block.Instructions.IndexOf(call);
				var state = initial;
				Assert.True(proved.Apply(block, ordinal, [], ref state, true));
				Assert.Equal(preserves ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown, state.Locals[local].At(0));
				state = initial;
				Assert.True(opaque.Apply(block, ordinal, [], ref state, true));
				Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[local].At(0));
			}
		}

		Assert.True(observed.SetEquals(new[] { "Relay", "Recurse", "RelayEffect" }));
	}

	/// <summary>
	/// Equal source spelling in another binding universe cannot reuse
	/// the earlier body's effect evidence.
	/// </summary>
	[Fact]
	public void EffectEvidenceDoesNotCrossBindingUniverses()
	{
		var (_, first) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		var (_, second) = AnalyzeProject("DefiniteAssignment/BoundCallEffects.cvl");
		var effects = MirCallEffects.Analyze(first, first.DeclaredFunctionSymbols.Keys);
		var graph = Lower(second, "Calculate");
		Assert.All(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			call => Assert.False(effects.PreservesLocalFacts(graph, call)));
	}

	/// <summary>
	/// The transitive summary follows the selected argument ordinal.
	/// Complete origins preserve unrelated facts; incomplete origins
	/// invalidate all possible exposed targets.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void BorrowedCallEffectsFollowActualArgument(bool complete)
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundBorrowedCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys);
		var graph = Lower(context, "Calculate");
		var block = Assert.Single(graph.Blocks);
		var call = Assert.Single(block.Instructions.OfType<MirInvoke>());
		var written = effects.WrittenParameters(graph, call);
		Assert.NotNull(written);
		Assert.Equal(1, Assert.Single(written));
		var roots = call.Arguments.Select(argument =>
		{
			var borrow = Assert.IsType<MirBorrow>(graph.Blocks[argument.Block.Ordinal].Instructions[argument.Ordinal]);
			return Assert.IsType<MirLocalAddress>(graph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]).Local;
		}).ToArray();
		Assert.NotEqual(roots[0], roots[1]);
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var first = new MirOriginFact(ImmutableHashSet.Create(roots[0]));
		var second = new MirOriginFact(ImmutableHashSet.Create(roots[1]), complete);
		var state = empty with
		{
			Locals = empty.Locals.Add(roots[0], MirArrayStateFlow.Mask.Live).Add(roots[1], MirArrayStateFlow.Mask.Live),
			Exposed = roots.ToImmutableHashSet(),
			Origins = empty.Origins with
			{
				Values = empty.Origins.Values.Add(call.Arguments[0], first).Add(call.Arguments[1], second),
				Locals = empty.Origins.Locals.Add(roots[0], first).Add(roots[1], second),
				ExposedStorage = roots.ToImmutableHashSet()
			}
		};
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(call), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[roots[1]].At(0));
		Assert.Equal(complete ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown, state.Locals[roots[0]].At(0));
		Assert.False(state.Origins.Locals.ContainsKey(roots[1]));
		Assert.Equal(complete, state.Origins.Locals.ContainsKey(roots[0]));
		Assert.True(state.Origins.Values[call.Arguments[1]].Equivalent(second));
	}

	/// <summary>
	/// Receiver writes use the callee's synthetic parameter slot zero,
	/// not the first declared argument. Forwarding a receiver through
	/// a borrowed parameter retains the original source ordinal.
	/// </summary>
	[Fact]
	public void SelectedReceiverEffectsMapToActualStorage()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundBorrowedCallEffects.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);
		var graph = Lower(context, "CalculateReceiver");
		var block = Assert.Single(graph.Blocks);
		var calls = block.Instructions.OfType<MirInvoke>().ToArray();
		Assert.Equal(3, calls.Length);
		var read = Assert.Single(calls, call => call.Selection.Receiver?.PassingMode == HirPassingMode.ReadOnlyReference);
		var write = Assert.Single(calls, call => call.Selection.Receiver?.PassingMode == HirPassingMode.MutableReference);
		var forward = Assert.Single(calls, call => call.Receiver is null);

		Assert.Empty(effects.WrittenParameters(graph, read)!);
		Assert.Equal(0, Assert.Single(effects.WrittenParameters(graph, write)!));
		Assert.Equal(1, Assert.Single(effects.WrittenParameters(graph, forward)!));

		var firstPlace = read.Receiver!.Value;
		var secondPlace = write.Receiver!.Value;
		var first = Assert.IsType<MirLocalAddress>(graph.Blocks[firstPlace.Block.Ordinal].Instructions[firstPlace.Ordinal]).Local;
		var second = Assert.IsType<MirLocalAddress>(graph.Blocks[secondPlace.Block.Ordinal].Instructions[secondPlace.Ordinal]).Local;
		Assert.NotEqual(first, second);

		var empty = MirArrayStateFlow.Snapshot.Empty;
		var initial = empty with
		{
			Locals = empty.Locals.Add(first, MirArrayStateFlow.Mask.Live).Add(second, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(first, second)
		};
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), effects: effects);
		var state = initial;
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(read), [], ref state, true));
		Assert.True(initial.Equivalent(state));

		Assert.True(flow.Apply(block, block.Instructions.IndexOf(write), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[second].At(0));

		var opaque = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		state = initial;
		Assert.True(opaque.Apply(block, block.Instructions.IndexOf(write), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[second].At(0));
	}

	private static MirBody Lower(BindingContext context, string name)
	{
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
