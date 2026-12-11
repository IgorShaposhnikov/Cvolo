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
		var observed = new HashSet<string>();

		foreach (var block in graph.Blocks)
		{
			foreach (var call in block.Instructions.OfType<MirInvoke>())
			{
				var name = call.Selection.Signature.DisplayName;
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

	private static MirBody Lower(BindingContext context, string name)
	{
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
