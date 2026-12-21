using Cvolo.Analysis.Contracts;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ProtocolsTests : CompilerTestBase
{
	[Theory]
	[InlineData("ValueDispatch.cvl")]
	[InlineData("ValueDispatchMultiple.cvl")]
	[InlineData("NonConformingFail.cvl")]
	[InlineData("RefDispatch.cvl")]
	[InlineData("RefvarDispatch.cvl")]
	[InlineData("SelfDispatch.cvl")]
	[InlineData("SelfConformingFail.cvl")]
	[InlineData("GenericDispatch.cvl")]
	[InlineData("WidthLockFail.cvl")]
	// P6: protocol default implementations (extension block on the protocol).
	[InlineData("DefaultDispatch.cvl")]
	[InlineData("DefaultOverride.cvl")]
	// P7: colon inheritance, inherited defaults, collision rule, requires-clause
	// (ok+fail) and multi-file ambiguity — all must PARSE (or the compiler can't reach its checks).
	[InlineData("ProtocolInheritance.cvl")]
	[InlineData("ProtocolInheritedDefault.cvl")]
	[InlineData("ProtocolCollisionFail.cvl")]
	[InlineData("ProtocolRequires.cvl")]
	[InlineData("ProtocolRequiresFail.cvl")]
	[InlineData("ProtocolAmbiguityFail")]
	[InlineData("GenericReorderedBase.cvl")]
	[InlineData("GenericReorderedBaseWrongFail.cvl")]
	[InlineData("GenericProtocolRequiresSpecializedInterface.cvl")]
	[InlineData("GenericProtocolRequiresWrongSpecializationFail.cvl")]
	public void Parser_Protocols_Should_Parse(string caseName)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(ProtocolsTests).Assembly.Location)!;
		var fullPath = Path.Combine(assemblyDir, "TestCases", $"Protocols/{caseName}");

		var project = CompilationProject.Load(fullPath);
		var parser = new AntlrSyntaxParser();

		foreach (var file in project.SourceFiles)
		{
			var sourceCode = File.ReadAllText(file);
			var context = new CompilationContext(sourceCode, file);
			var ast = parser.Parse(context);

			Assert.NotNull(ast);
			Assert.False(parser.Diagnostics.HasErrors, $"Expected parser to successfully parse '{caseName}'.");
		}
	}

	[Theory]
	[InlineData("NonConformingFail", "Type 'Foo' does not structurally conform to protocol 'IWidget' for parameter 'w'")]
	// P7: collision — same method twice on one type is rejected.
	[InlineData("ProtocolCollisionFail", "Duplicate symbol 'DoWork' on type 'Thing' in extension blocks.")]
	// P7: requires-clause — a type without the required capability can't satisfy the protocol.
	[InlineData("ProtocolRequiresFail", "does not satisfy the requires-clause 'IRecordId' of protocol 'ISorter'")]
	// P7: ambiguity — two matching extension methods make dispatch non-deterministic.
	[InlineData("ProtocolAmbiguityFail", "Ambiguous implementation of 'DoWork' for protocol 'IWorker' on type 'Point'")]
	[InlineData("ProtocolAmbiguityFailReversed", "Ambiguous implementation of 'DoWork' for protocol 'IWorker' on type 'Point'")]
	public void Protocols_Rejections(string caseName, string expectedError)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(ProtocolsTests).Assembly.Location)!;
		var fileName = File.Exists(Path.Combine(assemblyDir, "TestCases", $"Protocols/{caseName}.cvl"))
			? $"Protocols/{caseName}.cvl"
			: $"Protocols/{caseName}";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

	[Theory]
	[InlineData("ValueDispatch", "Point(3,4)\nValue: 7\nContains4: 1\nContains7: 0")]
	[InlineData("ValueDispatchMultiple", "Point(3,4)\nValue: 7\nCircle(r=5)\nValue: 10")]
	public void Protocols_ValueDispatch(string caseName, string expected)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Protocols");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("RefDispatch", "Point(3,4)\nValue: 7")]
	[InlineData("RefvarDispatch", "Area: 48")]
	public void Protocols_RefDispatch(string caseName, string expected)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Protocols");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("SelfConformingFail", "does not structurally conform to protocol 'IEquatable' for parameter 'e'")]
	[InlineData("WidthLockFail", "Type 'IntBag' does not structurally conform to protocol 'IContainer<int>' for parameter 'c'")]
	[InlineData("GenericReorderedBaseWrongFail", "Type 'ReversedPair<int, bool>' does not structurally conform to protocol 'IReversed<int, bool>' for parameter 'pair'")]
	[InlineData("GenericProtocolRequiresWrongSpecializationFail", "does not satisfy the requires-clause")]
	public void Protocols_RejectionsGeneric(string caseName, string expectedError)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

	[Theory]
	[InlineData("GenericDispatch", "stored=13\nfinal=13\npoint=ok")]
	[InlineData("GenericReorderedBase", "42")]
	[InlineData("NestedArgumentWidthLock", "42")]
	[InlineData("GenericProtocolRequiresSpecializedInterface", "42")]
	public void Protocols_GenericDispatch(string caseName, string expected)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Protocols");
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("SelfDispatch", "cmp1=1\ncmp2=0\nclone=(7,8)")]
	public void Protocols_SelfDispatch(string caseName, string expected)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Protocols");
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	// P6 defaults: DefaultDispatch exercises the inherited body; DefaultOverride
	// proves a conformer's own method shadows the default. Both dispatch through a
	// protocol-typed parameter, so codegen must land on the right LLVM function.
	[Theory]
	[InlineData("DefaultDispatch", "Document(pages=12)\nDefault Info Output")]
	[InlineData("DefaultOverride", "Document(pages=12)\nDocument Info Override")]
	public void Protocols_DefaultDispatch(string caseName, string expected)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Protocols");
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	// P7 hierarchy: ProtocolInheritance tests multi-base aggregation; 
	// ProtocolInheritedDefault tests defaults surviving protocol inheritance; 
	// ProtocolRequires tests a satisfied requires-clause end to end.
	[Theory]
	[InlineData("ProtocolInheritance", "File read at 3\nFile write\nFile flush")]
	[InlineData("ProtocolInheritedDefault", "device go 7\nBase Info default\nBase Extra default")]
	[InlineData("ProtocolRequires", "sorted")]
	public void Protocols_Hierarchy(string caseName, string expected)
	{
		var fileName = $"Protocols/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Protocols");
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A default of a closed generic protocol is selected in the declaration
	/// environment even when the consumer defines a conflicting type alias.
	/// </summary>
	[Fact]
	public void GenericProtocolDefaultUsesDeclarationSignature()
	{
		const string folder = "Protocols/DefaultDefinitionScope";
		var (exitCode, stdout, stderr) = RunCompiler(folder);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);

		var (runCode, _) = ExecuteBinary("DefaultDefinitionScope", folder);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// The production structural matcher observes current protocol signatures and
	/// visible extension methods. Removing a required method must reject conformance
	/// even after successful semantic member queries.
	/// </summary>
	[Fact]
	public void StructuralConformanceTracksRemovedRequiredMember()
	{
		var (_, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		var owner = context.StructTypes["Point"];
		var protocol = context.ProtocolTypes["IWidget"];
		var contracts = new Cvolo.Analysis.Contracts.ContractService(context);
		Assert.True(contracts.ConformsToProtocol(owner, protocol));
		var before = context.SemanticQueries.GetFamilyStatistics("conformance.protocol.member");
		Assert.True(contracts.ConformsToProtocol(owner, protocol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("conformance.protocol.member").Hits > before.Hits);

		var key = Assert.Single(context.OverloadedFunctions.Keys.Where(key => key == "Point.Contains"));
		var original = context.OverloadedFunctions[key];
		var selected = Assert.Single(original);
		var incompatible = new Cvolo.Analysis.Symbols.FunctionSymbol(selected.Name, Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, selected.Parameters)
		{
			DeclaringUnit = selected.DeclaringUnit,
			CallableKind = selected.CallableKind,
			Visibility = selected.Visibility
		};
		var beforeMismatch = context.SemanticQueries.GetFamilyStatistics("conformance.protocol.member");
		context.OverloadedFunctions[key] = [incompatible];
		Assert.False(contracts.ConformsToProtocol(owner, protocol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("conformance.protocol.member").Computations > beforeMismatch.Computations);

		var beforeRemoval = context.SemanticQueries.GetFamilyStatistics("conformance.protocol");
		context.OverloadedFunctions.Remove(key);
		Assert.False(contracts.ConformsToProtocol(owner, protocol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("conformance.protocol").Computations > beforeRemoval.Computations);
		var missing = context.SemanticQueries.GetFamilyStatistics("conformance.protocol.default");
		Assert.False(contracts.ConformsToProtocol(owner, protocol));
		// The requirement and complete conformance now own the cached negative result.
		Assert.Equal(missing.Computations, context.SemanticQueries.GetFamilyStatistics("conformance.protocol.default").Computations);

		context.OverloadedFunctions[key] = original;
		Assert.True(contracts.ConformsToProtocol(owner, protocol));
		var beforeHit = context.SemanticQueries.GetFamilyStatistics("conformance.protocol");
		Assert.True(contracts.ConformsToProtocol(owner, protocol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("conformance.protocol").Hits > beforeHit.Hits);
	}

	/// <summary>
	/// Simple protocol generic bounds preserve their existing name-presence
	/// policy and observe removal and restoration of receiver-backed members.
	/// </summary>
	[Fact]
	public void SimpleProtocolConstraintTracksMemberPresence()
	{
		var (_, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		var owner = context.StructTypes["Point"];
		var protocol = context.ProtocolTypes["IWidget"];
		Assert.True(context.SatisfiesConstraintConformance(owner, protocol));

		const string key = "Point.Contains";
		var original = context.OverloadedFunctions[key];
		var before = context.SemanticQueries.GetFamilyStatistics("constraint.protocol.presence");
		context.OverloadedFunctions.Remove(key);
		Assert.False(context.SatisfiesConstraintConformance(owner, protocol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("constraint.protocol.presence").Computations > before.Computations);

		context.OverloadedFunctions[key] = original;
		Assert.True(context.SatisfiesConstraintConformance(owner, protocol));
		var restored = context.SemanticQueries.GetFamilyStatistics("constraint.protocol.presence");
		Assert.True(context.SatisfiesConstraintConformance(owner, protocol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("constraint.protocol.presence").Hits > restored.Hits);
	}
	/// <summary>
	/// Evidence attaches to current member symbols and refuses a second matching
	/// implementation instead of selecting by registration order.
	/// </summary>
	[Fact]
	public void StructuralEvidenceRetainsSelectedMemberAndRejectsAmbiguity()
	{
		var (_, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		var owner = context.StructTypes["Point"];
		var protocol = context.ProtocolTypes["IWidget"];
		var contracts = new Cvolo.Analysis.Contracts.ContractService(context);
		Assert.True(contracts.TryResolveProtocolEvidence(owner, protocol, out var evidence));
		Assert.NotNull(evidence);
		var selected = Assert.Single(evidence.Members.Where(member => member.Requirement.Name == "Contains"));
		var bucket = context.OverloadedFunctions["Point.Contains"];
		var original = Assert.Single(bucket);
		Assert.Same(original, selected.Implementation);

		var replacement = new Cvolo.Analysis.Symbols.FunctionSymbol(original.Name, original.ReturnType, original.Parameters)
		{
			DeclaringUnit = original.DeclaringUnit,
			CallableKind = original.CallableKind,
			Visibility = original.Visibility
		};
		context.OverloadedFunctions["Point.Contains"] = [replacement];
		Assert.True(contracts.TryResolveProtocolEvidence(owner, protocol, out var updated));
		Assert.Same(replacement, Assert.Single(updated!.Members.Where(member => member.Requirement.Name == "Contains")).Implementation);

		context.OverloadedFunctions["Point.Contains"] = [original, replacement];
		Assert.False(contracts.TryResolveProtocolEvidence(owner, protocol, out var ambiguous));
		Assert.True(ambiguous!.IsAmbiguous);

		context.OverloadedFunctions.Remove("Point.Contains");
		Assert.False(contracts.TryResolveProtocolEvidence(owner, protocol, out var missing));
		Assert.Null(missing);
	}

	/// <summary>
	/// Different use-site extensions of the same concrete type produce different effective
	/// bodies. An irrelevant import does not produce another specialization.
	/// </summary>
	[Fact]
	public void ProtocolDispatchSpecializationIdentityIncludesSelectedWitnesses()
	{
		var (_, context) = AnalyzeProject("Protocols/SelectedWitnessIdentity");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var instances = context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("Use<Point>", StringComparison.Ordinal)).ToArray();
		Assert.Equal(2, instances.Length);
		var forwarded = context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("Forward<Point>", StringComparison.Ordinal)).ToArray();
		var generic = context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("ForwardGeneric<Point>", StringComparison.Ordinal)).ToArray();
		Assert.Equal(2, forwarded.Length);
		Assert.Equal(2, generic.Length);

		// Each forwarding stage keeps its own concrete evidence on the immutable copy.
		foreach (var localName in new[] { "localDispatch", "localForward", "localWorker" })
		{
			var locals = context.VariableSymbols.Values.Where(symbol => symbol.Name == localName && symbol.ProtocolProofs.Count != 0).ToArray();
			Assert.Equal(2, locals.Length);
			var witnesses = locals.Select(symbol => Assert.Single(symbol.ProtocolWitnesses).Implementation.Name)
				.OrderBy(name => name, StringComparer.Ordinal).ToArray();
			Assert.All(locals, symbol => Assert.Single(symbol.ProtocolProofs));
			Assert.StartsWith("Alpha.", witnesses[0]);
			Assert.StartsWith("Beta.", witnesses[1]);
		}

		var targets = context.MonomorphizedFunctionDecls.Where(declaration => generic.Contains(context.GetGeneratedFunctionSymbol(declaration)))
			.Select(declaration => Assert.Single(context.ResolvedCalls.Where(call => declaration.Body.Statements
				.OfType<Cvolo.Core.AST.Statements.ReturnStatementSyntax>().Any(statement => ReferenceEquals(statement.Expression, call.Key)))).Value.Name)
			.OrderBy(name => name, StringComparer.Ordinal).ToArray();
		Assert.StartsWith("Alpha.", targets[0]);
		Assert.StartsWith("Beta.", targets[1]);
	}

	/// <summary>
	/// The emitter consumes the witness selected at binding, rather than looking up the
	/// extension again in the definition or the last consumer's namespace.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ProtocolDispatchExecutesSelectedWitnesses(string optimization)
	{
		const string folder = "Protocols/SelectedWitnessIdentity";
		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);

		var (runCode, output) = ExecuteBinary("SelectedWitnessIdentity", folder);
		Assert.Equal(0, runCode);
		Assert.Equal("11:22:11", output.Trim());
	}

	/// <summary>
	/// A satisfied structural constraint carries typed evidence with selected member
	/// bindings, exact requirement signature, environment identity and dependencies.
	/// </summary>
	[Fact]
	public void ProtocolConstraintEvidenceRetainsSelectedMembers()
	{
		var (units, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		Assert.NotNull(units);
		var point = context.StructTypes["Point"];
		var protocol = context.ProtocolTypes["IWidget"];
		var evaluation = context.EvaluateConstraint("T", "IWidget", point, null, units![0]);

		Assert.Equal(ConstraintResultKind.Satisfied, evaluation.Result.Kind);
		var evidence = evaluation.ConstraintEvidence;
		Assert.NotNull(evidence);
		Assert.Equal(protocol.Identity, evidence!.Requirement);
		Assert.Equal(point.Identity, evidence.Subject);
		Assert.NotNull(evidence.Protocol);
		Assert.Contains(evidence.Protocol!.Members, witness => witness.Requirement.Name == "Contains" && witness.Implementation is not null);
		Assert.NotEmpty(evidence.CanonicalRequirementId);
		Assert.Equal(evidence.CanonicalRequirementId, evidence.ExactConstructedSignature);
		Assert.NotEmpty(evidence.EnvironmentKey);
		Assert.Contains(evidence.Dependencies, dependency => dependency.Kind == ConstraintDependencyKind.ResolutionEnvironment);
		Assert.Contains(evidence.Dependencies, dependency => dependency.Kind == ConstraintDependencyKind.SelectedImplementation && dependency.Positive);
	}

	/// <summary>
	/// Two matching structural implementations make the constraint unsatisfied,
	/// never success by registration order.
	/// </summary>
	[Fact]
	public void GenericConstraintAmbiguity()
	{
		var (units, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		Assert.NotNull(units);
		var point = context.StructTypes["Point"];
		var original = Assert.Single(context.OverloadedFunctions["Point.Contains"]);
		var duplicate = new Cvolo.Analysis.Symbols.FunctionSymbol(original.Name, original.ReturnType, original.Parameters)
		{
			DeclaringUnit = original.DeclaringUnit,
			CallableKind = original.CallableKind,
			Visibility = original.Visibility
		};
		context.OverloadedFunctions["Point.Contains"] = [original, duplicate];

		var evaluation = context.EvaluateConstraint("T", "IWidget", point, null, units![0]);
		Assert.Equal(ConstraintResultKind.Unsatisfied, evaluation.Result.Kind);
		Assert.Contains("Ambiguous", evaluation.Result.Reason, StringComparison.Ordinal);
		Assert.Null(evaluation.ConstraintEvidence);
		Assert.False(evaluation.Result.IsSatisfied);
	}

	/// <summary>
	/// Removing and restoring a visible implementation invalidates the typed
	/// constraint result and its selected evidence.
	/// </summary>
	[Fact]
	public void ConstraintVisibilityInvalidation()
	{
		var (units, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		Assert.NotNull(units);
		var point = context.StructTypes["Point"];
		var before = context.EvaluateConstraint("T", "IWidget", point, null, units![0]);
		Assert.Equal(ConstraintResultKind.Satisfied, before.Result.Kind);
		var original = context.OverloadedFunctions["Point.Contains"];
		context.OverloadedFunctions.Remove("Point.Contains");

		var missing = context.EvaluateConstraint("T", "IWidget", point, null, units[0]);
		Assert.Equal(ConstraintResultKind.Unsatisfied, missing.Result.Kind);
		Assert.Null(missing.ConstraintEvidence);

		context.OverloadedFunctions["Point.Contains"] = original;
		var restored = context.EvaluateConstraint("T", "IWidget", point, null, units[0]);
		Assert.Equal(ConstraintResultKind.Satisfied, restored.Result.Kind);
		Assert.NotNull(restored.ConstraintEvidence);
		Assert.Equal(before.ConstraintEvidence!.ExactConstructedSignature, restored.ConstraintEvidence!.ExactConstructedSignature);
	}

	/// <summary>
	/// Forwarded witness proofs retain their exact environment and dependencies across
	/// forwarding stages and separate different selected implementations.
	/// </summary>
	[Fact]
	public void ForwardedEvidenceRetainsEnvironmentAndDependencies()
	{
		var (_, context) = AnalyzeProject("Protocols/SelectedWitnessIdentity");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var locals = context.VariableSymbols.Values.Where(symbol => symbol.Name == "localForward" && symbol.ProtocolProofs.Count != 0).ToArray();
		Assert.Equal(2, locals.Length);
		var proofs = locals.Select(symbol => Assert.Single(symbol.ProtocolProofs)).ToArray();
		Assert.All(proofs, proof =>
		{
			Assert.NotEmpty(proof.EnvironmentKey);
			Assert.Contains("IWorker", proof.RequirementSignature, StringComparison.Ordinal);
			Assert.Contains(proof.Dependencies!, dependency => dependency.Kind == ConstraintDependencyKind.SelectedImplementation && dependency.Positive);
			Assert.Contains(proof.Dependencies!, dependency => dependency.Kind == ConstraintDependencyKind.ResolutionEnvironment);
		});
		var implementationKeys = proofs
			.SelectMany(proof => proof.Dependencies!)
			.Where(dependency => dependency.Kind == ConstraintDependencyKind.SelectedImplementation)
			.Select(dependency => dependency.Key)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
		Assert.Equal(2, implementationKeys.Length);
	}

	/// <summary>
	/// Replacing the selected implementation produces different evidence and a
	/// different specialization identity while keeping the requirement stable.
	/// </summary>
	[Fact]
	public void TransitiveImplementationRevisionInvalidatesEvidence()
	{
		var (units, context) = AnalyzeProject("Protocols/ValueDispatch.cvl");
		Assert.NotNull(units);
		var point = context.StructTypes["Point"];
		var declaration = context.ProtocolFunctionTemplates.Values.First(function => function.Name == "Draw");
		var before = context.EvaluateConstraint("T", "IWidget", point, null, units![0]);
		Assert.Equal(ConstraintResultKind.Satisfied, before.Result.Kind);
		var beforeKey = context.GetFunctionSpecializationKey(declaration, [point], [before.ConstraintEvidence!]);
		var original = Assert.Single(context.OverloadedFunctions["Point.Contains"]);
		var replacement = new Cvolo.Analysis.Symbols.FunctionSymbol(original.Name, original.ReturnType, original.Parameters)
		{
			DeclaringUnit = original.DeclaringUnit,
			CallableKind = original.CallableKind,
			Visibility = original.Visibility
		};
		context.OverloadedFunctions["Point.Contains"] = [replacement];

		var after = context.EvaluateConstraint("T", "IWidget", point, null, units[0]);
		Assert.Equal(ConstraintResultKind.Satisfied, after.Result.Kind);
		var afterKey = context.GetFunctionSpecializationKey(declaration, [point], [after.ConstraintEvidence!]);
		Assert.NotEqual(before.ConstraintEvidence!.ExactConstructedSignature, string.Empty);
		Assert.NotEqual(beforeKey, afterKey);
		Assert.NotEqual(
			context.GetSelectedCallableIdentity(original),
			context.GetSelectedCallableIdentity(replacement));
	}

}
