using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class PreparedDependencyTests(ITestOutputHelper output) : CompilerTestBase
{
	/// <summary>
	/// A locally resolved call retains its selected transport independently
	/// of the target identity. The final coverage inspection cannot accept
	/// a mismatched receipt merely because the graph itself was issued.
	/// </summary>
	[Theory]
	[InlineData("DefaultFunctionParameters/ScalarBoundBody.cvl", "Calculate", "Read", false)]
	[InlineData("Objects/BoundExtensionBodies.cvl", "ReadViaSibling", "Read", true)]
	[InlineData("Objects/BoundExtensionBodies.cvl", "UpdateViaSibling", "Update", true)]
	public void LocalDependenciesRetainSelectedTransport(string file, string caller, string callee, bool hasReceiver)
	{
		var (units, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var definitions = context.PrepareFunctionBodies(units!);
		var signatures = context.PrepareFunctionSignatures(units!);
		var inspection = new PreparedMirInspection(context);
		var inventory = definitions.Select(definition =>
		{
			var hir = context.GetHirBodyResult(definition.Source);
			var mir = hir is HirConcreteBody concrete ? inspection.Lower(concrete.Body).Result : null;
			return new PreparedBodyEntry(definition.Source, PreparedBodyKind.Source, definition.Unit, definition.Unit, null, true, hir, mir);
		}).ToImmutableArray();

		var dependencies = context.InspectExecutableDependencies(definitions, signatures, inventory, context.PrepareGlobalStorage());
		var root = Assert.Single(dependencies.Roots, candidate => candidate.Definition.Body.Name == caller);
		var target = Assert.Single(dependencies.Roots, candidate => candidate.Definition.Body.Name == callee);
		var node = Assert.Single(dependencies.Nodes, candidate => ReferenceEquals(candidate.Graph, root.Graph));
		var edge = Assert.Single(node.Dependencies, candidate => candidate.Kind == PreparedDependencyKind.Call
			&& candidate.Target.Equals(target.Definition.CallableIdentity));

		Assert.Equal(PreparedDependencyResolution.LocalMir, edge.Resolution);
		Assert.NotNull(edge.Signature);
		Assert.Equal(hasReceiver, edge.Receiver is not null);
		Assert.Same(target.Graph, edge.Body);
		Assert.True(edge.MatchesLocalSignature(edge.Body!.Signature));

		var selected = edge.Signature!;
		var wrongReturn = selected with { ReturnType = selected.ReturnType.Equals(TypeSymbol.Void.Identity) ? TypeSymbol.Int.Identity : TypeSymbol.Void.Identity };
		var changed = edge with { Signature = wrongReturn };
		Assert.False(changed.MatchesLocalSignature(edge.Body.Signature));

		var parameter = selected.Parameters[0];
		var wrongMode = parameter.PassingMode == HirPassingMode.Value ? HirPassingMode.MutableReference : HirPassingMode.Value;
		Assert.False((edge with { Signature = selected with { Parameters = selected.Parameters.SetItem(0, parameter with { PassingMode = wrongMode }) } })
			.MatchesLocalSignature(edge.Body.Signature));

		if (edge.Receiver is { } receiver)
		{
			var mode = receiver.PassingMode == HirPassingMode.MutableReference ? HirPassingMode.ReadOnlyReference : HirPassingMode.MutableReference;
			Assert.False((edge with { Receiver = receiver with { PassingMode = mode } }).MatchesLocalSignature(edge.Body.Signature));
			Assert.False((edge with { Receiver = null }).MatchesLocalSignature(edge.Body.Signature));
		}

		var alteredNode = node with { Dependencies = node.Dependencies.Select(candidate => ReferenceEquals(candidate, edge) ? changed : candidate).ToImmutableArray() };
		var altered = new PreparedDependencyGraph(dependencies.Roots,
			dependencies.Nodes.Select(candidate => ReferenceEquals(candidate, node) ? alteredNode : candidate).ToImmutableArray(), dependencies.StaticRelocations);
		var coverage = PreparedModuleCoverage.Inspect(altered, signatures, inspection, context.Target);
		Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.CallableMismatch && ReferenceEquals(gap.Dependency, changed));
	}
}
