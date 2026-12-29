using System.Collections.Immutable;
using System.Diagnostics;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

/// <summary>
/// Verifies that integration process timeouts fail the actual case and
/// preserve ordinary exit codes and both redirected output streams.
/// </summary>
public sealed class CompilerHarnessTests
{
	/// <summary>
	/// Executable preparation retains the source registration and export
	/// membership of rewritten units while external API units remain
	/// untouched. The raw source view is not added to executable membership.
	/// </summary>
	[Fact]
	public void ExecutablePreparationPreservesUnitIdentityAndMembership()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var project = Parse("int Calculate() { return 1; }", "project.cvl");
		var template = Parse("int Template() { return 2; }", "template.cvl");
		var external = Parse("int External() { return 3; }", "external.cvl");
		binder.Context.PackageTemplateUnits.Add(template);
		binder.Context.ExternalPackageUnits.Add(external);
		var tracked = new HashSet<CompilationUnitSyntax> { project };

		var prepared = binder.PrepareExecutableSources([project, template, external], parser, false, tracked);

		Assert.True(binder.Context.EnableBoundTryExecution);
		Assert.Equal(3, prepared.Count);
		Assert.NotSame(project, prepared[0]);
		Assert.NotSame(template, prepared[1]);
		Assert.Same(external, prepared[2]);
		Assert.Same(project.Context, binder.Context.FileContexts[prepared[0]]);
		Assert.Same(template.Context, binder.Context.FileContexts[prepared[1]]);
		Assert.Same(external.Context, binder.Context.FileContexts[external]);
		Assert.False(binder.Context.FileContexts.ContainsKey(project));
		Assert.False(binder.Context.FileContexts.ContainsKey(template));
		Assert.Same(prepared[0], Assert.Single(tracked));
		Assert.Same(prepared[1], Assert.Single(binder.Context.PackageTemplateUnits));
		Assert.Same(external, Assert.Single(binder.Context.ExternalPackageUnits));
		Assert.False(binder.Diagnostics.HasErrors);

		CompilationUnitSyntax Parse(string source, string path)
		{
			var context = new CompilationContext(source, path);
			var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
			binder.Context.FileContexts.Add(unit, context);
			return unit;
		}
	}

	/// <summary>
	/// Executable preparation retains original HIR and graph identities
	/// and rejects a changed external membership before emission.
	/// </summary>
	[Fact]
	public void ExecutableInventoryRetainsExactBodyProducts()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Calculate(int value) { return value + 1; } int main() { return Calculate(1); }", "inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);
		Assert.Same(file, binder.Context.FileContexts[prepared[0]]);
		Assert.Same(file, binder.Context.FileContexts[lowered[0]]);
		Assert.Single(executable.Units);

		var declaration = Assert.Single(binder.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Calculate");
		var entry = Assert.Single(executable.Bodies, body => ReferenceEquals(body.Declaration, declaration));
		Assert.True(entry.Selected);
		Assert.Equal(PreparedBodyKind.Source, entry.Kind);
		Assert.Same(prepared[0], entry.SourceUnit);
		Assert.Same(lowered[0], entry.ExecutionUnit);
		var hir = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(entry.Hir).Body;
		var mir = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(entry.Mir).Body;
		Assert.Same(hir.Revision, mir.SourceRevision);
		Assert.True(entry.MatchesCurrentPublication(binder.Context));
		var definition = Assert.Single(executable.Functions, body => ReferenceEquals(body.Source, declaration));
		Assert.Same(lowered[0], definition.Unit);
		Assert.Equal("Calculate", definition.Body.Name);
		Assert.NotSame(declaration, definition.Body);
		Assert.Equal(2, executable.Functions.Length);
		Assert.Equal(executable.Functions.Select(body => body.EmissionName), executable.Signatures.Select(signature => signature.EmissionName));
		var signature = Assert.Single(executable.Signatures, item => item.EmissionName == definition.EmissionName);
		Assert.Same(definition.Body, signature.Declaration);
		Assert.Same(definition.Unit, signature.Unit);
		Assert.False(signature.IsExternalDeclaration);
		Assert.Equal(hir.Signature.Callable, definition.CallableIdentity);
		Assert.Equal(definition.CallableIdentity, signature.CallableIdentity);

		var inspection = new PreparedMirInspection(binder.Context);
		Assert.Same(inspection.Lower(hir), inspection.Lower(hir));
		executable.ValidateForEmission();

		binder.Context.ExternalPackageUnits.Add(lowered[0]);
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// A materialized generic body has its own exact identity and state.
	/// The dependent template never supplies an executable graph, even
	/// when one of its instances has been independently verified.
	/// </summary>
	[Fact]
	public void ExecutableInventoryDistinguishesTemplateAndSpecialization()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Identity<T>(T value) { return value; } int main() { return Identity<int>(1); }", "generic-inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);

		var template = Assert.Single(executable.Bodies, body => body.Declaration is Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax { Name: "Identity" });
		Assert.Equal(PreparedBodyKind.Source, template.Kind);
		Assert.False(template.Selected);
		Assert.Equal(Cvolo.Analysis.HIR.HirUnavailableBodyKind.Dependent, Assert.IsType<Cvolo.Analysis.HIR.HirUnavailableBody>(template.Hir).Kind);
		Assert.Null(template.Mir);

		var declaration = Assert.Single(binder.Context.MonomorphizedFunctionDecls, function => function.Name.StartsWith("Identity<", StringComparison.Ordinal));
		var instance = Assert.Single(executable.Bodies, body => ReferenceEquals(body.Declaration, declaration));
		Assert.Equal(PreparedBodyKind.Generated, instance.Kind);
		Assert.True(instance.Selected);
		Assert.Equal((MonomorphizationState?)MonomorphizationState.Ready, instance.Specialization);
		Assert.NotSame(template.Declaration, instance.Declaration);
		Assert.Same(template.SourceUnit, instance.SourceUnit);
		Assert.Same(template.ExecutionUnit, instance.ExecutionUnit);
		Assert.True(instance.MatchesCurrentPublication(binder.Context));
		Assert.DoesNotContain(executable.Functions, body => ReferenceEquals(body.Source, template.Declaration));
		var definition = Assert.Single(executable.Functions, body => ReferenceEquals(body.Source, declaration));
		Assert.Same(declaration, definition.Body);
		Assert.Same(binder.Context.GetGeneratedFunctionSymbol(declaration), definition.SelectedSymbol);
		var signature = Assert.Single(executable.Signatures, item => ReferenceEquals(item.Declaration, declaration));
		Assert.Same(definition.SelectedSymbol, signature.SelectedSymbol);
		Assert.Equal(definition.EmissionName, signature.EmissionName);
		Assert.NotNull(definition.CallableIdentity);
		Assert.Equal(definition.CallableIdentity, signature.CallableIdentity);
		Assert.DoesNotContain(executable.Signatures, item => item.Declaration is Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax { Name: "Identity" });

		// A generated declaration cannot disappear from an already
		// prepared emission product without invalidating that product.
		binder.Context.MonomorphizedFunctionDecls.Remove(declaration);
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// A checked global plan is shared with emission, while package
	/// declaration-only demand does not require an initializer. Changing
	/// the captured initializer or definition filter invalidates emission.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ExecutableGlobalStoragePreservesDefinitionDemand(bool package)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("public global int Answer = 42; global int Other = 7; int main() { return Answer; }", "global-inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var demand = package ? new HashSet<string>(StringComparer.Ordinal) { "Answer" } : null;
		var executable = binder.PrepareEmission(lowered, demand);

		Assert.Same(binder.Context.Target, executable.Target);
		var answer = Assert.Single(executable.Globals, global => global.QualifiedName == "Answer");
		var other = Assert.Single(executable.Globals, global => global.QualifiedName == "Other");
		Assert.True(answer.DefinesStorage);
		Assert.True(answer.IsConstant);
		Assert.Equal(package, answer.ExternalLinkage);
		Assert.NotNull(answer.Initializer);
		Assert.Equal(!package, other.DefinesStorage);
		Assert.Equal(package, other.ExternalLinkage);
		Assert.Equal(package, other.Initializer is null);
		var main = Assert.Single(executable.Dependencies.Roots, root => root.Definition.Body.Name == "main");
		var node = Assert.Single(executable.Dependencies.Nodes, item => ReferenceEquals(item.Graph, main.Graph));
		var storage = Assert.Single(node.Dependencies, edge => edge.Kind == PreparedDependencyKind.GlobalStorage);
		Assert.Equal(answer.Storage.Identity, storage.Target);
		Assert.Equal(PreparedDependencyResolution.GlobalDefinition, storage.Resolution);
		executable.ValidateDefinitionFilter(demand);
		Assert.Throws<InvalidOperationException>(() => executable.ValidateDefinitionFilter(package ? null : new HashSet<string>()));
		executable.ValidateForEmission();

		var symbol = Assert.Single(binder.Context.GlobalVariables, entry => entry.Symbol.Name == "Answer").Symbol;
		symbol.BoundStaticInitializer = null;
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// Source expansion is not authority to add a never-bound unit to
	/// an already checked compilation, even if a file context exists.
	/// </summary>
	[Fact]
	public void ExecutablePreparationRejectsUnboundUnit()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int main() { return 0; }", "bound.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors);
		var externalFile = new CompilationContext("int Extra() { return 1; }", "unbound.cvl");
		var external = Assert.IsType<CompilationUnitSyntax>(parser.Parse(externalFile));
		binder.Context.FileContexts.Add(external, externalFile);
		binder.Context.ExternalPackageUnits.Add(external);

		var lowered = binder.LowerExecutableSources([prepared[0], external]);
		Assert.Throws<InvalidOperationException>(() => binder.PrepareEmission(lowered));
	}

	/// <summary>
	/// Lifecycle bodies use temporary source wrappers, but the managed
	/// demand retains the original semantic declaration for inspection.
	/// </summary>
	[Fact]
	public void ExecutableDefinitionDemandRetainsLifecycleOrigins()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			struct Resource
			{
				int Value;
			}

			extension Resource
			{
				~Resource()
				{
				}
			}

			int main()
			{
				return 0;
			}
			""", "lifecycle-inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);

		var original = Assert.Single(prepared[0].Members.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>()).Destructors.Single();
		var definition = Assert.Single(executable.Functions, body => ReferenceEquals(body.Source, original));
		Assert.True(definition.Body.HasBody);
		Assert.Same(lowered[0], definition.Unit);
		Assert.Contains(executable.Bodies, entry => ReferenceEquals(entry.Declaration, definition.Source));
		Assert.Equal(executable.Functions.Length, executable.Functions.Select(body => body.EmissionName).Distinct().Count());
		var signature = Assert.Single(executable.Signatures, item => item.EmissionName == definition.EmissionName);
		Assert.Same(definition.Unit, signature.Unit);
		Assert.IsType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>(signature.Declaration);
		Assert.NotNull(definition.CallableIdentity);
		Assert.Equal(definition.CallableIdentity, signature.CallableIdentity);
	}

	/// <summary>
	/// Destructor lookup and receiver child authority are independent of
	/// the pointer signature. Changing either the selected definition or
	/// its owner storage invalidates an otherwise prepared executable.
	/// </summary>
	[Theory]
	[InlineData("remove")]
	[InlineData("replace")]
	[InlineData("layout")]
	[InlineData("ownership")]
	[InlineData("policy")]
	public void ExecutablePreparationRejectsChangedDestructorAuthority(string mutation)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			struct Child
			{
				int Id;
			}

			extension Child
			{
				~Child()
				{
				}
			}

			struct Parent
			{
				Child First;
				Child Second;
			}

			extension Parent
			{
				~Parent()
				{
				}
			}

			int main()
			{
				Parent owner = Parent { First = Child { Id = 1 }, Second = Child { Id = 2 } };
				return 0;
			}
			""", "destructor-revision.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		executable.ValidateForEmission();

		var extension = Assert.Single(prepared[0].Members.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>(),
			item => item.ExtendedTypeName == "Parent");
		var declaration = Assert.Single(extension.Destructors);
		var destructor = binder.Context.FindDeclaredDestructor(declaration)!;
		Assert.True(binder.Context.HasAutomaticDestructorChildren(destructor));
		var children = binder.Context.GetDestructorChildPlan(destructor);
		Assert.NotNull(children);
		Assert.Equal(new[] { 0, 1 }, children.Select(child => child.Ordinal));
		var receiver = Assert.IsType<Cvolo.Analysis.Symbols.Structs.PointerTypeSymbol>(destructor.Parameters[0].Type);
		var owner = Assert.IsType<Cvolo.Analysis.Symbols.Structs.StructTypeSymbol>(receiver.ReferencedType);

		switch (mutation)
		{
			case "remove":
				Assert.True(binder.Context.Destructors.Remove(owner.Identity));
				break;

			case "replace":
				var childExtension = Assert.Single(prepared[0].Members.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>(),
					item => item.ExtendedTypeName == "Child");
				var other = binder.Context.FindDeclaredDestructor(Assert.Single(childExtension.Destructors))!;
				binder.Context.Destructors[owner.Identity] = other;
				break;

			case "layout":
				owner.IsSequentialLayout = !owner.IsSequentialLayout;
				break;

			case "ownership":
				owner.HasDestructor = !owner.HasDestructor;
				break;

			case "policy":
				destructor.IsUnsafeBody = !destructor.IsUnsafeBody;
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(mutation));
		}

		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// Prepared closures use selected outer bindings, while represented
	/// forwarding thunks retain their independent HIR and MIR revisions.
	/// </summary>
	[Fact]
	public void ExecutableDelegateDemandRetainsBoundCaptureAndForwardingBody()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			delegate int UnaryInt(int value);

			int Increment(int value)
			{
				return value + 1;
			}

			int main()
			{
				int offset = 5;
				UnaryInt snapshot = (value) => value + offset;
				UnaryInt group = Increment;
				return snapshot(2) + group(2) - 10;
			}
			""", "delegate-inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);

		var lambda = Assert.Single(executable.Delegates.Lambdas);
		Assert.Equal("offset", Assert.Single(lambda.Value.Captures).Name);
		Assert.Equal("value", Assert.Single(lambda.Value.Parameters).Name);
		Assert.Contains(executable.Bodies, body => ReferenceEquals(body.Declaration, lambda.Key) && body.Selected);
		var group = Assert.Single(executable.Delegates.Groups);
		Assert.False(group.Value.IsBound);
		Assert.Same(binder.Context.Facts.FunctionConversions[group.Key], group.Value.Target);
		Assert.Equal("value", Assert.Single(group.Value.Parameters).Name);
		var forwarding = Assert.Single(executable.Delegates.ForwardingBodies);
		Assert.NotSame(forwarding.Owner.Revision, forwarding.Body.Revision);
		var mir = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(forwarding.Result);
		Assert.Same(forwarding.Body.Revision, mir.Body.SourceRevision);
		var main = Assert.Single(executable.Dependencies.Roots, root => root.Definition.Body.Name == "main");
		var node = Assert.Single(executable.Dependencies.Nodes, item => ReferenceEquals(item.Graph, main.Graph));
		var generated = node.Dependencies.Where(edge => edge.Kind == PreparedDependencyKind.GeneratedBody).ToArray();
		Assert.Equal(2, generated.Length);
		Assert.All(generated, edge => Assert.Contains(executable.Dependencies.Nodes, item => ReferenceEquals(item.Graph, edge.Body)));
		Assert.Contains(generated, edge => ReferenceEquals(edge.Body, mir.Body));
		var lambdaEntry = Assert.Single(executable.Bodies, body => ReferenceEquals(body.Declaration, lambda.Key));
		var lambdaGraph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(lambdaEntry.Mir).Body;
		Assert.Contains(generated, edge => ReferenceEquals(edge.Body, lambdaGraph));
		Assert.Contains(executable.Coverage.CheckedGraphs, graph => ReferenceEquals(graph, lambdaGraph));
		Assert.Contains(executable.Coverage.CheckedGraphs, graph => ReferenceEquals(graph, mir.Body));
		Assert.DoesNotContain(executable.Coverage.Gaps, gap => gap.Kind is PreparedModuleGapKind.UnissuedGraph or PreparedModuleGapKind.ConflictingGraph);
		Assert.Contains(executable.Coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.IndirectBoundary);
		Assert.Contains(node.Dependencies, edge => edge.Resolution == PreparedDependencyResolution.Indirect);
		executable.ValidateForEmission();

		Assert.True(binder.Context.Facts.IsFrozen);
		Assert.Throws<InvalidOperationException>(() => binder.Context.FactsWriter);
		Assert.Contains(group.Key, binder.Context.Facts.FunctionConversions.Keys);
		executable.ValidateForEmission();
	}

	/// <summary>
	/// The represented closure follows the actual prepared definitions,
	/// including a recursive edge, and retains the exact target MIR.
	/// Removing a callee graph cannot turn it into an external proof.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	public void ExecutableDependenciesRetainExactRecursiveTargets(int missingProduct)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			int Leaf(int value)
			{
				return value + 1;
			}

			int Recur(int value)
			{
				if (value == 0)
				{
					return Leaf(value);
				}

				return Recur(value - 1);
			}

			int main()
			{
				return Recur(2) - 1;
			}
			""", "dependency-inventory.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var lowered = binder.LowerExecutableSources(prepared);
		var executable = binder.PrepareEmission(lowered);

		var dependencies = executable.Dependencies;
		Assert.Equal(3, dependencies.Roots.Length);
		Assert.Equal(3, dependencies.Nodes.Length);
		Assert.Equal(3, executable.Coverage.CheckedGraphs.Length);
		Assert.Empty(executable.Coverage.Gaps);
		var leaf = Assert.Single(dependencies.Roots, root => root.Definition.Body.Name == "Leaf");
		var recur = Assert.Single(dependencies.Roots, root => root.Definition.Body.Name == "Recur");
		var main = Assert.Single(dependencies.Roots, root => root.Definition.Body.Name == "main");
		Assert.All(dependencies.Roots, root => Assert.NotNull(root.Graph));
		var entry = Assert.Single(dependencies.Nodes, node => ReferenceEquals(node.Graph, main.Graph));
		var call = Assert.Single(entry.Dependencies);
		Assert.Equal(PreparedDependencyResolution.LocalMir, call.Resolution);
		Assert.Same(recur.Graph, call.Body);
		var recursive = Assert.Single(dependencies.Nodes, node => ReferenceEquals(node.Graph, recur.Graph));
		Assert.Equal(2, recursive.Dependencies.Length);
		Assert.Contains(recursive.Dependencies, edge => ReferenceEquals(edge.Body, recur.Graph));
		Assert.Contains(recursive.Dependencies, edge => ReferenceEquals(edge.Body, leaf.Graph));

		var incomplete = executable.Bodies.Where(body => missingProduct != 2 || !ReferenceEquals(body.Declaration, leaf.Definition.Source))
			.Select(body =>
			{
				if (!ReferenceEquals(body.Declaration, leaf.Definition.Source))
					return body;

				return missingProduct switch
				{
					0 => body with { Mir = null },
					1 => body with { Hir = null, Mir = null },
					3 => body with { Hir = new Cvolo.Analysis.HIR.HirConcreteBody(recur.Hir!), Mir = recur.Mir },
					4 => body with { Mir = recur.Mir },
					_ => body
				};
			}).ToImmutableArray();
		var observed = binder.Context.InspectExecutableDependencies(executable.Functions, executable.Signatures, incomplete, executable.Globals, new PreparedMirInspection(binder.Context));
		var unavailable = Assert.Single(observed.Roots, root => ReferenceEquals(root.Definition, leaf.Definition));
		Assert.Null(unavailable.Graph);
		Assert.Equal(leaf.Hir!.Signature.Callable, unavailable.Definition.CallableIdentity);
		Assert.DoesNotContain(observed.Nodes, node => ReferenceEquals(node.Graph, leaf.Graph));
		var unresolved = Assert.Single(observed.Nodes, node => ReferenceEquals(node.Graph, recur.Graph));
		var edge = Assert.Single(unresolved.Dependencies, edge => edge.Target.Equals(leaf.Hir.Signature.Callable));
		var expected = missingProduct is 3 or 4 ? PreparedDependencyResolution.CallableMismatch : PreparedDependencyResolution.LocalUnavailable;
		Assert.Equal(expected, edge.Resolution);
		Assert.Null(edge.Body);
	}

	/// <summary>
	/// An equal graph record and the same revision labels do not carry
	/// the exact producer receipt. Missing roots and dependencies remain
	/// visible instead of becoming an apparently closed module.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ExecutableCoverageRejectsUnissuedOrMissingGraph(bool missing)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Leaf() { return 1; } int main() { return Leaf() - 1; }", "module-coverage.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		Assert.Empty(executable.Coverage.Gaps);

		var inspection = new PreparedMirInspection(binder.Context);
		var leaf = Assert.Single(executable.Functions, function => function.Body.Name == "Leaf");
		var entries = executable.Bodies.Select(entry =>
		{
			if (entry.Hir is not Cvolo.Analysis.HIR.HirConcreteBody concrete)
				return entry;

			var result = inspection.Lower(concrete.Body).Result;
			if (!ReferenceEquals(entry.Declaration, leaf.Source))
				return entry with { Mir = result };

			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(result).Body;
			var copy = graph with { };
			Assert.Same(graph.Revision, copy.Revision);
			Assert.Same(concrete.Body, inspection.FindCheckedSource(graph));
			Assert.Null(inspection.FindCheckedSource(copy));
			return entry with { Mir = missing ? null : new Cvolo.Analysis.MIR.MirLoweredBody(copy) };
		}).ToImmutableArray();

		var dependencies = binder.Context.InspectExecutableDependencies(executable.Functions, executable.Signatures, entries, executable.Globals, inspection);
		var coverage = PreparedModuleCoverage.Inspect(dependencies, executable.Functions, executable.Signatures, entries, executable.Globals, inspection, executable.Target);
		Assert.Single(coverage.CheckedGraphs);
		var expected = missing ? PreparedModuleGapKind.MissingBody : PreparedModuleGapKind.UnissuedGraph;
		Assert.Contains(coverage.Gaps, gap => gap.Kind == expected && ReferenceEquals(gap.Definition, leaf));
		var dependency = missing ? PreparedModuleGapKind.UnresolvedDependency : PreparedModuleGapKind.MissingDependencyGraph;
		Assert.Contains(coverage.Gaps, gap => gap.Kind == dependency && Equals(gap.Target, leaf.CallableIdentity));
	}

	/// <summary>
	/// A strict producer may inspect another immutable HIR object with
	/// the same callable and signature. Its successful graph does not
	/// replace the exact source publication selected for this module.
	/// </summary>
	[Theory]
	[InlineData("copy")]
	[InlineData("missing")]
	[InlineData("omitted-root")]
	public void ExecutableCoverageRequiresExactSelectedRootPublication(string fault)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Leaf() { return 1; } int main() { return Leaf() - 1; }", "module-root-publication.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		Assert.Empty(executable.Coverage.Gaps);

		var inspection = new PreparedMirInspection(binder.Context);
		var inventory = executable.Bodies.Select(entry => entry.Hir is Cvolo.Analysis.HIR.HirConcreteBody concrete
			? entry with { Mir = inspection.Lower(concrete.Body).Result } : entry).ToImmutableArray();
		var original = binder.Context.InspectExecutableDependencies(executable.Functions, executable.Signatures, inventory, executable.Globals, inspection);
		var baseline = PreparedModuleCoverage.Inspect(original, executable.Functions, executable.Signatures, inventory, executable.Globals, inspection, executable.Target);
		Assert.Empty(baseline.Gaps);
		Assert.Equal(2, baseline.CheckedGraphs.Length);

		var leaf = Assert.Single(original.Roots, root => root.Definition.Body.Name == "Leaf");
		var source = leaf.Hir!;
		var graph = leaf.Graph!;
		PreparedDependencyGraph changed;
		Cvolo.Analysis.MIR.MirBody? replacement = null;
		if (fault == "omitted-root")
		{
			changed = new PreparedDependencyGraph(original.Roots.Remove(leaf), original.Nodes, original.StaticRelocations);
		}
		else
		{
			var entries = inventory.Select(entry =>
			{
				if (!ReferenceEquals(entry.Declaration, leaf.Definition.Source))
					return entry;

				if (fault == "missing")
					return entry with { Mir = null };

				var copy = source with { };
				var lowered = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(inspection.Lower(copy).Result);
				Assert.Same(source.Signature, copy.Signature);
				Assert.Same(source.Revision, copy.Revision);
				Assert.NotSame(graph, lowered.Body);
				Assert.Same(copy, inspection.FindCheckedSource(lowered.Body));
				replacement = lowered.Body;
				return entry with { Hir = new Cvolo.Analysis.HIR.HirConcreteBody(copy), Mir = lowered };
			}).ToImmutableArray();
			changed = binder.Context.InspectExecutableDependencies(executable.Functions, executable.Signatures, entries, executable.Globals, inspection);
		}

		var coverage = PreparedModuleCoverage.Inspect(changed, executable.Functions, executable.Signatures, inventory, executable.Globals, inspection, executable.Target);
		if (fault == "omitted-root")
		{
			Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.RootInventoryMismatch);
		}
		else
		{
			Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.RootPublicationMismatch && ReferenceEquals(gap.Definition, leaf.Definition));
			Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.UnissuedGraph && ReferenceEquals(gap.Owner, graph));
			Assert.DoesNotContain(coverage.CheckedGraphs, checkedGraph => ReferenceEquals(checkedGraph, graph));
		}

		if (replacement is not null)
		{
			Assert.Contains(coverage.Gaps, gap => gap.Kind == PreparedModuleGapKind.UnreachableGraph && ReferenceEquals(gap.Owner, replacement));
			Assert.DoesNotContain(coverage.CheckedGraphs, checkedGraph => ReferenceEquals(checkedGraph, replacement));
		}
	}

	/// <summary>
	/// Equal linkage or a previously verified body cannot authorize a
	/// changed callable contract at the prepared emission boundary.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	[InlineData(5)]
	[InlineData(6)]
	[InlineData(7)]
	public void ExecutablePreparationRejectsChangedCallableInputs(int mutation)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("int Calculate(int value) { return value + 1; } int main() { return Calculate(1); }", "callable-revision.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		executable.ValidateForEmission();

		var binding = Assert.Single(binder.Context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Calculate");
		var symbol = binding.Value;
		var replacement = new Cvolo.Analysis.Symbols.FunctionSymbol(symbol.Name, symbol.ReturnType, symbol.Parameters)
		{
			DeclaringUnit = symbol.DeclaringUnit
		};
		switch (mutation)
		{
			case 0:
				symbol.Parameters[0].Type = Cvolo.Analysis.Symbols.Base.TypeSymbol.Long;
				break;
			case 1:
				symbol.SafetyTier = SafetyTier.Unsafe;
				break;
			case 2:
				symbol.Parameters[0].HasProvenNoAlias = true;
				break;
			case 3:
				binder.Context.DeclaredFunctionSymbols[binding.Key] = replacement;
				break;
			case 4:
				binder.Context.Globals.Declare(replacement);
				break;
			case 5:
				var call = Assert.Single(binder.Context.Facts.Calls, pair => ReferenceEquals(pair.Value, symbol));
				Assert.True(binder.Context.Facts.IsFrozen);
				Assert.Throws<InvalidOperationException>(() => binder.Context.FactsWriter.Calls[call.Key] = replacement);
				Assert.Same(symbol, binder.Context.Facts.Calls[call.Key]);
				executable.ValidateForEmission();
				return;
			case 6:
				symbol.CallingConvention = "system";
				break;
			case 7:
				symbol.IsNoAlias = true;
				break;
		}

		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// A changed storage dependency invalidates preparation even when
	/// the logical type identity and scalar ABI width are unchanged.
	/// </summary>
	[Fact]
	public void ExecutablePreparationRejectsChangedSignatureLayout()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			struct Payload
			{
				int Value;
			}

			int Read(Payload value)
			{
				return 0;
			}

			int main()
			{
				return 0;
			}
			""", "callable-layout-revision.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		executable.ValidateForEmission();

		var function = Assert.Single(binder.Context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Read").Value;
		var structure = Assert.IsType<Cvolo.Analysis.Symbols.Structs.StructTypeSymbol>(function.Parameters[0].Type);
		structure.IsSequentialLayout = !structure.IsSequentialLayout;

		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// Physical demand includes local-only aggregates, static storage and
	/// generated thunk signatures independently of declared callable ABI.
	/// A same-size policy change cannot reuse the original storage receipt.
	/// </summary>
	[Theory]
	[InlineData("Local")]
	[InlineData("StaticValue")]
	public void ExecutablePhysicalContractsCoverLocalAndStaticStorage(string changedType)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			struct Local
			{
				int Value;
			}

			struct StaticValue
			{
				int Value;
			}

			delegate int Transform(int value);
			global Transform Callback = Add;
			global StaticValue Data = StaticValue { Value: 7 };

			int Add(int value)
			{
				return value + 1;
			}

			int main()
			{
				Local local = Local { Value: 3 };
				return local.Value + Data.Value;
			}
			""", "physical-contracts.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		var contracts = executable.PhysicalContracts;
		Assert.Same(executable.Target, contracts.Target);

		foreach (var name in new[] { "Local", "StaticValue" })
		{
			var type = binder.Context.StructTypes[name];
			var receipt = contracts.Storage[type.Identity];
			Assert.Same(type, receipt.Symbol);
			Assert.Equal(binder.Context.LayoutService.GetLayout(type), receipt.Layout);
			Assert.NotNull(receipt.Structure);
			Assert.Equal(binder.Context.LayoutService.CaptureStorageQuery(type), receipt.Query);
			Assert.True(executable.TryGetPreparedLayout(type, out var layout));
			Assert.Equal(receipt.Layout, layout);
			Assert.True(executable.TryGetPreparedStructPlan(type, out var structure));
			Assert.Same(receipt.Structure, structure);
		}

		var thunk = Assert.Single(contracts.GeneratedAbi);
		var abi = Assert.IsType<Cvolo.Analysis.ABI.AbiSignaturePlan>(thunk.Value);
		Assert.NotNull(thunk.Key.ForwardingThunk);
		Assert.True(abi.HasHiddenContext);
		Assert.Equal(2, abi.PhysicalParameterCount);
		Assert.Same(executable.Target, abi.Target);
		var callback = Assert.Single(executable.Globals, global => global.QualifiedName == "Callback");
		var data = Assert.Single(executable.Globals, global => global.QualifiedName == "Data");
		Assert.True(executable.TryGetStaticForwarderAbi(callback, out var forwarding));
		Assert.Same(abi, forwarding);
		Assert.True(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.SafeDelegateThunk, null, false, out var shared));
		Assert.Same(abi, shared);
		Assert.True(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Internal, null, false, out var ordinary));
		Assert.False(ordinary.HasHiddenContext);
		Assert.False(executable.TryGetStaticForwarderAbi(data, out _));
		var unrelated = Assert.Single(binder.Context.PrepareGlobalStorage(), global => global.QualifiedName == "Callback");
		Assert.False(executable.TryGetStaticForwarderAbi(unrelated, out _));
		executable.ValidateForEmission();

		var changed = binder.Context.StructTypes[changedType];
		var before = binder.Context.LayoutService.GetLayout(changed);
		changed.IsSequentialLayout = !changed.IsSequentialLayout;
		Assert.Equal(before, binder.Context.LayoutService.GetLayout(changed));
		Assert.False(contracts.MatchesCurrent(binder.Context));
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	/// <summary>
	/// Fixed and variadic native requests and ordinary internal requests
	/// cannot borrow one another's physical transport. Repeated lookup
	/// returns the already captured managed plan rather than a new plan.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ExecutableAbiTransportRetainsNativePolicy(bool variadic)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var tail = variadic ? ", ..." : "";
		var file = new CompilationContext($"extern int Native(int value{tail}); int Read(int value) {{ return value; }} int main() {{ return Read(1); }}", "abi-transport.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		executable.ValidateForEmission();

		Assert.True(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Native, null, variadic, out var native));
		Assert.True(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Native, "C", variadic, out var repeated));
		Assert.Same(native, repeated);
		Assert.Same(executable.Target, native.Target);
		Assert.Equal(variadic, native.IsVariadic);
		Assert.False(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Native, null, !variadic, out _));
		Assert.False(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Native, "unknown-convention", variadic, out _));
		Assert.False(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Long], AbiSignatureKind.Native, null, variadic, out _));
		Assert.True(executable.TryGetPreparedAbi(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Internal, null, false, out var managed));
		Assert.NotEqual(native.Identity, managed.Identity);
	}

	/// <summary>
	/// Two functions with identical ABI can have different inferred alias
	/// evidence. A declaration or a substituted symbol must not acquire
	/// another implementation's attribute from the shared transport.
	/// </summary>
	[Fact]
	public void ExecutableNoAliasReceiptsRemainDefinitionSpecific()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var file = new CompilationContext("""
			void Write(refvar int value)
			{
				value = 42;
			}

			void Ignore(refvar int value)
			{
			}

			int main()
			{
				var int value = 0;
				Write(refvar value);
				Ignore(refvar value);
				return value - 42;
			}
			""", "alias-receipts.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources([unit], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		executable.ValidateForEmission();

		var writer = Assert.Single(binder.Context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Write").Value;
		var ignored = Assert.Single(binder.Context.DeclaredFunctionSymbols, pair => pair.Key.Name == "Ignore").Value;
		Assert.True(executable.TryGetPreparedNoAlias(writer, null, true, out var definition));
		Assert.Equal(new AbiNoAliasPlan(1, Cvolo.Analysis.Symbols.NoAliasEvidence.ProvenDefinition), Assert.Single(definition));
		Assert.True(executable.TryGetPreparedNoAlias(writer, null, false, out var declaration));
		Assert.Empty(declaration);
		Assert.True(executable.TryGetPreparedNoAlias(ignored, null, true, out var other));
		Assert.Empty(other);
		var replacement = new Cvolo.Analysis.Symbols.FunctionSymbol(writer.Name, writer.ReturnType, writer.Parameters);
		Assert.False(executable.TryGetPreparedNoAlias(replacement, null, true, out _));
		writer.Parameters[0].HasProvenNoAlias = false;
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);
	}

	[Fact]
	public void ProcessResultPreservesExitCodeAndOutput()
	{
		using var process = StartShell("echo ready& echo problem 1>&2& exit /b 7", "printf 'ready\\n'; printf 'problem\\n' >&2; exit 7");
		var result = CompilerHarness.ReadProcessResult(process, "ordinary process", TimeSpan.FromSeconds(15));

		Assert.Equal(7, result.ExitCode);
		Assert.Equal("ready", result.StdOut.Trim());
		Assert.Equal("problem", result.StdErr.Trim());
	}

	[Fact]
	public void TimedOutProcessFailsWithCaseIdentityAndTerminates()
	{
		using var process = StartShell("ping -n 30 127.0.0.1 >nul", "sleep 30");
		var error = Assert.Throws<TimeoutException>(() =>
			CompilerHarness.ReadProcessResult(process, "stalled test case", TimeSpan.FromSeconds(1)));

		Assert.Contains("stalled test case", error.Message);
		Assert.True(process.HasExited);
	}

	/// <summary>
	/// Uses a platform shell to exercise both ordinary output and a
	/// subprocess that cannot finish inside the supplied timeout.
	/// </summary>
	private static Process StartShell(string windowsCommand, string unixCommand)
	{
		var windows = OperatingSystem.IsWindows();
		var start = new ProcessStartInfo
		{
			FileName = windows ? "cmd.exe" : "/bin/sh",
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};

		if (windows)
			start.ArgumentList.Add("/d");

		start.ArgumentList.Add(windows ? "/c" : "-c");
		start.ArgumentList.Add(windows ? windowsCommand : unixCommand);
		return Process.Start(start) ?? throw new InvalidOperationException("Cannot start process test shell.");
	}
}
