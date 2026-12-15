using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;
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

		var globals = context.PrepareGlobalStorage();
		var dependencies = context.InspectExecutableDependencies(definitions, signatures, inventory, globals, inspection);
		var root = Assert.Single(dependencies.Roots, candidate => candidate.Definition.Body.Name == caller
			&& Path.GetFileName(candidate.Definition.Unit.Context.FilePath) == Path.GetFileName(file));
		var target = Assert.Single(dependencies.Roots, candidate => candidate.Definition.Body.Name == callee
			&& Path.GetFileName(candidate.Definition.Unit.Context.FilePath) == Path.GetFileName(file));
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

		var coverage = Inspect(node.Dependencies.Select(candidate => ReferenceEquals(candidate, edge) ? changed : candidate).ToImmutableArray());
		Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.CallableMismatch && ReferenceEquals(gap.Dependency, changed));
		AssertInventoryMismatch(coverage);

		var original = PreparedModuleCoverage.Inspect(dependencies, definitions, signatures, inventory, globals, inspection, context.Target);
		Assert.DoesNotContain(original.Gaps, gap => gap.Kind is PreparedModuleGapKind.DependencyInventoryMismatch or PreparedModuleGapKind.BackingReceiptMismatch);
		Assert.All(original.Proofs, proof =>
		{
			Assert.Same(proof, inspection.FindCheckedProof(proof.Graph));
			Assert.True(proof.MatchesGraph());
		});

		// An omitted request, duplicated request or stripped signature
		// cannot become successful merely because all other edges exist.
		AssertInventoryMismatch(Inspect(node.Dependencies.Remove(edge)));
		AssertInventoryMismatch(Inspect(node.Dependencies.Add(edge)));
		var stripped = edge with { Signature = null, Receiver = null };
		AssertInventoryMismatch(Inspect(node.Dependencies.Select(candidate => ReferenceEquals(candidate, edge) ? stripped : candidate).ToImmutableArray()));
		var forgedStorage = edge with { Resolution = PreparedDependencyResolution.GlobalDefinition, Body = null };
		AssertInventoryMismatch(Inspect(node.Dependencies.Select(candidate => ReferenceEquals(candidate, edge) ? forgedStorage : candidate).ToImmutableArray()));

		PreparedModuleCoverage Inspect(ImmutableArray<PreparedDependency> edges)
		{
			var alteredNode = node with { Dependencies = edges };
			var altered = new PreparedDependencyGraph(dependencies.Roots,
				dependencies.Nodes.Select(candidate => ReferenceEquals(candidate, node) ? alteredNode : candidate).ToImmutableArray(), dependencies.StaticRelocations);
			return PreparedModuleCoverage.Inspect(altered, definitions, signatures, inventory, globals, inspection, context.Target);
		}

		void AssertInventoryMismatch(PreparedModuleCoverage inspected)
		{
			Assert.Contains(inspected.Gaps, gap => gap.Kind == PreparedModuleGapKind.DependencyInventoryMismatch && ReferenceEquals(gap.Owner, node.Graph));
		}
	}

	/// <summary>
	/// Construction, delegation and replacement all use the selected
	/// nominal destination contract rather than a regular return value.
	/// </summary>
	[Theory]
	[InlineData("Objects/BoundConstructorCalls.cvl")]
	[InlineData("Objects/BoundMirConstructorReplacement.cvl")]
	public void ConstructorDependenciesRetainDestinationContract(string file)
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

		var globals = context.PrepareGlobalStorage();
		var dependencies = context.InspectExecutableDependencies(definitions, signatures, inventory, globals, inspection);
		var constructors = dependencies.Roots.Where(root => root.Definition.Source is ConstructorDeclarationSyntax
			&& Path.GetFileName(root.Definition.Unit.Context.FilePath) == Path.GetFileName(file)).ToArray();
		Assert.NotEmpty(constructors);
		Assert.All(constructors, root => Assert.NotNull(root.Graph));

		var edges = dependencies.Nodes.SelectMany(node => node.Dependencies)
			.Where(edge => edge.Kind == PreparedDependencyKind.Constructor
				&& constructors.Any(root => edge.Target.Equals(root.Definition.CallableIdentity))).ToArray();
		Assert.True(edges.Length >= 3);
		Assert.Contains(edges, edge => edge.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination);
		if (file.EndsWith("BoundConstructorCalls.cvl", StringComparison.Ordinal))
			Assert.Contains(edges, edge => edge.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination);

		foreach (var edge in edges)
		{
			Assert.Equal(PreparedDependencyResolution.LocalMir, edge.Resolution);
			var target = Assert.Single(constructors, root => edge.Target.Equals(root.Definition.CallableIdentity));
			Assert.Same(target.Graph, edge.Body);
			var graph = edge.Body!;
			Assert.Equal(TypeSymbol.Void.Identity, graph.Signature.ReturnType);
			Assert.NotNull(graph.ConstructorOwner);
			Assert.Equal(graph.ConstructorOwner, edge.Signature!.ReturnType);
			Assert.True(edge.MatchesLocalSignature(graph.Signature, graph.ConstructorOwner));
			Assert.False(edge.MatchesLocalSignature(graph.Signature));
			Assert.False(edge.MatchesLocalSignature(graph.Signature, TypeSymbol.Int.Identity));
			Assert.False((edge with { Kind = PreparedDependencyKind.Call }).MatchesLocalSignature(graph.Signature, graph.ConstructorOwner));
		}
	}

	/// <summary>
	/// Both static slots select the same overload, but each has its own
	/// initializer obligation. Neither a forged resolution nor a missing
	/// root or relocation may pass the represented closure inspection.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void StaticRelocationsRetainExactDefinitionDemand(bool filtered)
	{
		var (units, context) = AnalyzeProject("Delegates/StaticDelegateRelocation.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var definitions = context.PrepareFunctionBodies(units!);
		var signatures = context.PrepareFunctionSignatures(units!);
		var globals = context.PrepareGlobalStorage(filtered ? new HashSet<string>(StringComparer.Ordinal) { "First" } : null);
		var inspection = new PreparedMirInspection(context);
		var inventory = definitions.Select(definition =>
		{
			var hir = context.GetHirBodyResult(definition.Source);
			var mir = hir is HirConcreteBody concrete ? inspection.Lower(concrete.Body).Result : null;
			return new PreparedBodyEntry(definition.Source, PreparedBodyKind.Source, definition.Unit, definition.Unit, null, true, hir, mir);
		}).ToImmutableArray();

		var dependencies = context.InspectExecutableDependencies(definitions, signatures, inventory, globals, inspection);
		var first = Assert.Single(globals, global => global.QualifiedName == "First");
		var second = Assert.Single(globals, global => global.QualifiedName == "Second");
		var relocation = Assert.Single(dependencies.StaticRelocations, edge => edge.Kind == PreparedDependencyKind.StaticRelocation
			&& ReferenceEquals(edge.StaticInitializer, first.BoundInitializer));
		Assert.Equal(PreparedDependencyResolution.LocalMir, relocation.Resolution);
		Assert.NotNull(relocation.Body);
		if (filtered)
		{
			Assert.DoesNotContain(dependencies.StaticRelocations, edge => ReferenceEquals(edge.StaticInitializer, second.BoundInitializer));
		}
		else
		{
			var other = Assert.Single(dependencies.StaticRelocations, edge => edge.Kind == PreparedDependencyKind.StaticRelocation
				&& ReferenceEquals(edge.StaticInitializer, second.BoundInitializer));
			Assert.Same(relocation.Body, other.Body);
			Assert.NotSame(relocation.StaticInitializer, other.StaticInitializer);
		}

		var forwarders = dependencies.StaticRelocations.Where(edge => edge.Kind == PreparedDependencyKind.StaticForwarder).ToArray();
		Assert.Equal(filtered ? 1 : 2, forwarders.Length);
		foreach (var forwarder in forwarders)
		{
			Assert.Equal(PreparedDependencyResolution.LocalMir, forwarder.Resolution);
			var source = Assert.IsType<HirBody>(forwarder.StaticInitializer!.ForwardingBody);
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirBody>(forwarder.Body);
			Assert.Same(source, inspection.FindCheckedSource(graph));
			Assert.Same(graph, inspection.FindCheckedGraph(source));
			Assert.Equal(relocation.Target, source.ForwardingThunk!.Target.Callable);
			Assert.Null(source.ForwardingThunk.ContextReceiver);
			var node = Assert.Single(dependencies.Nodes, candidate => ReferenceEquals(candidate.Graph, graph));
			var call = Assert.Single(node.Dependencies, edge => edge.Kind == PreparedDependencyKind.Call);
			Assert.Equal(relocation.Target, call.Target);
			Assert.Same(relocation.Body, call.Body);
		}

		var missingForwarder = Inspect(dependencies.Roots, dependencies.StaticRelocations.Remove(forwarders[0]));
		Assert.Contains(missingForwarder.Gaps, gap => gap.Kind == PreparedModuleGapKind.StaticInventoryMismatch);
		var forgedForwarder = forwarders[0] with { Body = forwarders[0].Body! with { } };
		var alteredForwarder = Inspect(dependencies.Roots, dependencies.StaticRelocations.Select(edge =>
			ReferenceEquals(edge, forwarders[0]) ? forgedForwarder : edge).ToImmutableArray());
		Assert.Contains(alteredForwarder.Gaps, gap => gap.Kind == PreparedModuleGapKind.DependencyResolutionMismatch);
		Assert.Contains(alteredForwarder.Gaps, gap => gap.Kind == PreparedModuleGapKind.MissingDependencyGraph);

		var original = Inspect(dependencies.Roots, dependencies.StaticRelocations);
		Assert.All(forwarders, forwarder => Assert.Contains(original.CheckedGraphs, graph => ReferenceEquals(graph, forwarder.Body)));
		Assert.DoesNotContain(original.Gaps, gap => gap.Kind == PreparedModuleGapKind.UnreachableGraph);

		var otherTarget = Cvolo.Analysis.Layout.TargetContext.Create(context.Target.Triple, context.Target.PointerBytes,
			context.Target.DataLayout, context.Target.SupportsNativeAggregateAbi);
		var wrongTarget = PreparedModuleCoverage.Inspect(dependencies, definitions, signatures, inventory, globals, inspection, otherTarget);
		Assert.Empty(wrongTarget.CheckedGraphs);
		Assert.Contains(wrongTarget.Gaps, gap => gap.Kind == PreparedModuleGapKind.WrongTarget);

		if (filtered)
		{
			var orphanSource = Assert.IsType<HirBody>(second.BoundInitializer!.ForwardingBody);
			var orphan = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(inspection.Lower(orphanSource).Result).Body;
			var resolver = new PreparedDependencyResolver(dependencies.Roots, signatures, globals);
			var node = new PreparedDependencyNode(orphan, PreparedDependencyGraph.CaptureRequests(orphan).Select(resolver.Resolve).ToImmutableArray());
			var altered = new PreparedDependencyGraph(dependencies.Roots, dependencies.Nodes.Add(node), dependencies.StaticRelocations);
			var coverage = PreparedModuleCoverage.Inspect(altered, definitions, signatures, inventory, globals, inspection, context.Target);
			Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.UnreachableGraph && ReferenceEquals(gap.Owner, orphan));
			Assert.DoesNotContain(coverage.CheckedGraphs, graph => ReferenceEquals(graph, orphan));
		}

		Assert.DoesNotContain(original.Gaps, gap => gap.Kind is PreparedModuleGapKind.RootInventoryMismatch
			or PreparedModuleGapKind.StaticInventoryMismatch or PreparedModuleGapKind.DependencyResolutionMismatch);

		var missing = Inspect(dependencies.Roots, dependencies.StaticRelocations.Remove(relocation));
		Assert.Contains(missing.Gaps, gap => gap.Kind == PreparedModuleGapKind.StaticInventoryMismatch);
		var duplicate = Inspect(dependencies.Roots, dependencies.StaticRelocations.Add(relocation));
		Assert.Contains(duplicate.Gaps, gap => gap.Kind == PreparedModuleGapKind.StaticInventoryMismatch);
		var forged = relocation with { Resolution = PreparedDependencyResolution.ExternalDeclaration, Body = null };
		var changed = Inspect(dependencies.Roots, dependencies.StaticRelocations.Select(edge => ReferenceEquals(edge, relocation) ? forged : edge).ToImmutableArray());
		Assert.Contains(changed.Gaps, gap => gap.Kind == PreparedModuleGapKind.DependencyResolutionMismatch && ReferenceEquals(gap.Dependency, forged));

		var root = Assert.Single(dependencies.Roots, candidate => ReferenceEquals(candidate.Graph, relocation.Body));
		var missingRoot = Inspect(dependencies.Roots.Remove(root), dependencies.StaticRelocations);
		Assert.Contains(missingRoot.Gaps, gap => gap.Kind == PreparedModuleGapKind.RootInventoryMismatch);

		PreparedModuleCoverage Inspect(ImmutableArray<PreparedDependencyRoot> roots, ImmutableArray<PreparedDependency> relocations)
		{
			var altered = new PreparedDependencyGraph(roots, dependencies.Nodes, relocations);
			return PreparedModuleCoverage.Inspect(altered, definitions, signatures, inventory, globals, inspection, context.Target);
		}
	}

}
