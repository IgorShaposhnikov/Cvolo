using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class InterfacesTests : CompilerTestBase
{
	[Theory]
	[InlineData("Conformance.cvl")]
	[InlineData("ConformanceMissingMember.cvl")]
	[InlineData("ConformanceUnknownInterface.cvl")]
	[InlineData("ValueDispatch.cvl")]
	[InlineData("ValueDispatchMultiple.cvl")]
	[InlineData("ValueDispatchNotConforming.cvl")]
	[InlineData("RefDispatch.cvl")]
	[InlineData("RefvarDispatch.cvl")]
	[InlineData("Integration.cvl")]
	[InlineData("UnresolvedConcreteFail.cvl")]
	// P7: colon inheritance, protocol-as-base, requires-clause (ok+fail) — must PARSE.
	[InlineData("InterfaceInheritance.cvl")]
	[InlineData("InterfaceProtocolBase.cvl")]
	[InlineData("InterfaceRequires.cvl")]
	[InlineData("InterfaceRequiresFail.cvl")]
	[InlineData("GenericConformanceDispatch.cvl")]
	[InlineData("GenericInterfaceHierarchy.cvl")]
	[InlineData("GenericInterfaceDispatchOwners.cvl")]
	[InlineData("GenericConformanceWrongSpecializationFail.cvl")]
	[InlineData("GenericInterfaceRequiresFail.cvl")]
	[InlineData("GenericConstraintWrongSpecializationFail.cvl")]
	[InlineData("GenericConformanceMissingMemberFail.cvl")]
	[InlineData("GenericInterfaceDispatchConstraintPass.cvl")]
	[InlineData("GenericInterfaceDispatchConstraintFail.cvl")]
	[InlineData("GenericInterfaceRequiresWrongSignatureFail.cvl")]
	[InlineData("GenericOwnerNonGenericInterface.cvl")]
	[InlineData("GenericInterfaceRequiresIndependentBindings.cvl")]
	[InlineData("CombinedGenericInterfaceAnnotation.cvl")]
	public void Parser_Interfaces_Should_Parse(string caseName)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(InterfacesTests).Assembly.Location)!;
		var fullPath = Path.Combine(assemblyDir, "TestCases", $"Interfaces/{caseName}");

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
	[InlineData("ConformanceMissingMember", "Type 'Point' does not implement member 'int Value()' required by interface 'IWidget'.")]
	[InlineData("ConformanceUnknownInterface", "Unknown interface 'IMissingInterface' in conformance declaration. Only an interface can be named here.")]
	[InlineData("ConformanceProtocolTarget", "Extension block cannot implement protocol 'IProtocolOnly': protocols are satisfied structurally, so only an interface can be named in a conformance declaration.")]
	[InlineData("ConformanceNonInterfaceTarget", "'Widget' is not an interface; only an interface can be named in a conformance declaration.")]
	[InlineData("ValueDispatchNotConforming", "Type 'Foo' does not conform to interface 'IWidget' for parameter 'w'")]
	[InlineData("UnresolvedConcreteFail", "Interface parameter 'w' of function 'Draw' cannot be resolved to a concrete conforming type; argument is abstract interface type 'IWidget'")]
	// P7: requires-clause rejection — enforced eagerly when Btn registers IButton
	// without also conforming to IWidget.
	[InlineData("InterfaceRequiresFail", "does not satisfy the requires-clause 'IWidget' of interface 'IButton'")]
	[InlineData("GenericConformanceWrongSpecializationFail", "Type 'Storage<int>' does not conform to interface 'IStorage<long>' for parameter 'storage'")]
	[InlineData("GenericInterfaceRequiresFail", "Type 'Novel' does not satisfy the requires-clause 'ITagged<int>' of interface 'IBook<int>'")]
	[InlineData("GenericConstraintWrongSpecializationFail", "Type 'Novel' does not satisfy required constraint 'IBook<int>' for type parameter 'B'")]
	[InlineData("GenericConformanceMissingMemberFail", "Type 'Storage<int>' does not implement member 'void Set(int)' required by interface 'IStorage<int>'")]
	[InlineData("GenericInterfaceDispatchConstraintFail", "Type 'Other' does not satisfy required constraint 'IValue<int>' for type parameter 'B'")]
	[InlineData("GenericInterfaceRequiresWrongSignatureFail", "Type 'Novel' does not satisfy the requires-clause 'ITagged<int>' of interface 'IBook<int>'")]
	public void Interfaces_Rejections(string caseName, string expectedError)
	{
		var fileName = $"Interfaces/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

	[Theory]
	[InlineData("RefDispatch", "Point(3,4)\nValue: 7")]
	[InlineData("RefvarDispatch", "Area: 48")]
	[InlineData("Integration", "Player(h=10)\nId: 20\nEnemy(h=4)\nId: 12\nPlayer(h=10)")]
	public void Interfaces_RefDispatch(string caseName, string expected)
	{
		var fileName = $"Interfaces/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Interfaces");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	// P7 hierarchy: InterfaceInheritance tests interface->interface inheritance;
	// InterfaceProtocolBase tests interface->protocol inheritance (structural members
	// through a nominally-dispatchable interface); InterfaceRequires tests a satisfied
	// requires-clause end to end.
	[Theory]
	[InlineData("InterfaceInheritance", "Button Print\nValue: 5\nbutton clicked")]
	[InlineData("InterfaceProtocolBase", "key=42\nentry described")]
	[InlineData("InterfaceRequires", "labeled")]
	public void Interfaces_Hierarchy(string caseName, string expected)
	{
		var fileName = $"Interfaces/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Interfaces");
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Executes the fixed-arity generic-interface acceptance programs: closed conformance,
	/// substituted inherited members and combined scalar/owner dispatch cache identity.
	/// </summary>
	[Theory]
	[InlineData("GenericConformanceDispatch", "42\n1")]
	[InlineData("GenericInterfaceHierarchy", "42\n142")]
	[InlineData("GenericInterfaceDispatchOwners", "7\n107\n7")]
	[InlineData("GenericInterfaceDispatchConstraintPass", "42")]
	[InlineData("GenericOwnerNonGenericInterface", "42")]
	[InlineData("GenericInterfaceRequiresIndependentBindings", "42")]
	[InlineData("CombinedGenericInterfaceAnnotation", "11\n21")]
	public void Interfaces_GenericContracts(string caseName, string expected)
	{
		var fileName = $"Interfaces/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Interfaces");
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Sixty-four independent dispatch specializations and one repeated request must all
	/// bind and produce the exact expected owner values at both optimization levels.
	/// </summary>
	[Fact]
	public void GenericDispatchStress_SixtyFourIndependentSpecializations()
	{
		var expected = string.Join("\n", Enumerable.Range(0, 64).Select(i => i.ToString()).Append("0"));
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var fileName = "Interfaces/GenericDispatchStress.cvl";
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

			var (runCode, runStdout) = ExecuteBinary("GenericDispatchStress", "Interfaces");
			Assert.Equal(0, runCode);
			Assert.Equal(expected, runStdout.Replace("\r\n", "\n").Trim());
			Assert.Equal(expected, runStdout.Replace("\r\n", "\n").Trim());
		}

		var (_, context) = AnalyzeProject("Interfaces/GenericDispatchStress.cvl");
		var dispatchKeys = context.MonomorphizedFunctions.Keys.Where(k => k.StartsWith("Read<")).ToList();
		Assert.Equal(64, dispatchKeys.Count);
		Assert.All(dispatchKeys, key => Assert.Equal(Cvolo.Analysis.MonomorphizationState.Ready, context.MonomorphizationStates[key]));
	}

	/// <summary>
	/// Qualified names in base and requires clauses cannot be captured by an
	/// identically spelled generic parameter.
	/// </summary>
	[Fact]
	public void ClosedInterfaceEdgesPreserveQualifiedTypeIdentity()
	{
		const string folder = "Interfaces/QualifiedContractArguments";
		var (_, context) = AnalyzeProject(folder);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var owner = context.StructTypes["Reader"];
		var required = Assert.IsType<Cvolo.Analysis.Symbols.Structs.InterfaceTypeSymbol>(context.ResolveType("IBase<Types.T>"));
		var unrelated = Assert.IsType<Cvolo.Analysis.Symbols.Structs.InterfaceTypeSymbol>(context.ResolveType("IBase<Types.Other>"));
		Assert.True(context.HasInterfaceConformance(owner, required));
		Assert.False(context.HasInterfaceConformance(owner, unrelated));

		var (exitCode, stdout, stderr) = RunCompiler(folder);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
		var (runCode, _) = ExecuteBinary("QualifiedContractArguments", folder);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// An unsatisfied scalar constraint in mixed interface dispatch rejects the
	/// signature without publishing a specialization or demanding its body.
	/// </summary>
	[Fact]
	public void FailedMixedDispatchConstraintDoesNotDemandBody()
	{
		var (_, context) = AnalyzeProject("Interfaces/GenericInterfaceDispatchConstraintFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.TypeDoesNotSatisfyConstraintOfGenericParameter);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Read<", StringComparison.Ordinal));
		Assert.DoesNotContain(context.MonomorphizedFunctionDecls, declaration => declaration.Name.StartsWith("Read<", StringComparison.Ordinal));
	}

	/// <summary>
	/// Scalar type arguments cannot capture qualified contract arguments, including
	/// those nested in another constructed parameter type.
	/// </summary>
	[Fact]
	public void CombinedDispatchBindsWrittenQualifiedSignature()
	{
		const string folder = "Interfaces/CombinedQualifiedSignature";
		var (_, context) = AnalyzeProject(folder);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var instance = Assert.Single(context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("Read<", StringComparison.Ordinal)));
		var expected = context.ResolveType("Pair<Types.T,int>");
		Assert.NotNull(expected);
		Assert.Equal(expected.Identity, instance.Parameters[1].Type.Identity);

		var (exitCode, stdout, stderr) = RunCompiler(folder);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
		var (runCode, _) = ExecuteBinary("CombinedQualifiedSignature", folder);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Combined scalar and contract dispatch arguments retain declaration order, and
	/// different orders produce distinct order-sensitive semantic keys.
	/// </summary>
	[Fact]
	public void DispatchIdentityArgumentsAreOrderedByDeclarationSlot()
	{
		const string folder = "Interfaces/CombinedQualifiedSignature";
		var (_, context) = AnalyzeProject(folder);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var template = Assert.Single(context.InterfaceFunctionTemplates.Values, declaration => declaration.Name == "Read");
		var reader = context.StructTypes["Reader"];
		var forward = context.GetFunctionSpecializationKey(template, [TypeSymbol.Int, reader]);
		var reversed = context.GetFunctionSpecializationKey(template, [reader, TypeSymbol.Int]);
		Assert.NotEqual(forward, reversed);
		Assert.True(forward.TryGetExternalKey(out var forwardKey));
		Assert.True(reversed.TryGetExternalKey(out var reversedKey));
		Assert.NotEqual(forwardKey, reversedKey);
		Assert.StartsWith("Read<", context.MonomorphizedFunctions.Keys.Single(name => name.StartsWith("Read<", StringComparison.Ordinal)));
	}

	/// <summary>
	/// Equal alias referents conform, while equal source spelling in different
	/// declaration environments does not establish nominal evidence.
	/// </summary>
	[Theory]
	[InlineData("MemberAliasIdentity", true)]
	[InlineData("MemberAliasMismatchFail", false)]
	public void InterfaceMembersCompareDeclarationBoundTypes(string caseName, bool valid)
	{
		var folder = $"Interfaces/{caseName}";
		var (_, context) = AnalyzeProject(folder);
		var owner = context.StructTypes["Implementation.Reader"];
		var contract = context.InterfaceTypes["Contracts.IReader"];
		Assert.Equal(valid, context.HasInterfaceConformance(owner, contract));

		if (!valid)
		{
			Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.ConformanceMissingMember);
			return;
		}

		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var (exitCode, stdout, stderr) = RunCompiler(folder);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
		var (runCode, _) = ExecuteBinary(caseName, folder);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Real published nominal evidence is queried by exact type identities, not names.
	/// Unregistered declarations with the same spelling cannot acquire that evidence.
	/// </summary>
	[Fact]
	public void NominalConformanceUsesPublishedIdentity()
	{
		var (_, context) = AnalyzeProject("Interfaces/Conformance.cvl");
		var owner = context.StructTypes["Point"];
		var contract = context.InterfaceTypes["IWidget"];
		Assert.True(context.HasInterfaceConformance(owner, contract));
		var before = context.SemanticQueries.GetFamilyStatistics("conformance.nominal");
		Assert.True(context.HasInterfaceConformance(owner, contract));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("conformance.nominal").Hits > before.Hits);
		var unrelated = new Cvolo.Analysis.Symbols.Structs.StructTypeSymbol(owner.Name, []);
		Assert.False(context.HasInterfaceConformance(unrelated, contract));
	}

	/// <summary>
	/// Closed nominal interface constraints carry exact ordered requirement identities
	/// and selected member bindings; a wrong specialization is never satisfied.
	/// </summary>
	[Fact]
	public void InterfaceConstraintEvidenceRetainsOrderedRequirementAndSelectedMembers()
	{
		var (units, context) = AnalyzeProject("Interfaces/ConstraintEvidence.cvl");
		Assert.NotNull(units);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var intParser = context.StructTypes["IntParser"];
		var textParser = context.StructTypes["TextParser"];
		var intRequirement = Assert.IsType<Cvolo.Analysis.Symbols.Structs.InterfaceTypeSymbol>(context.ResolveType("IParser<int, bool>"));
		var stringRequirement = Assert.IsType<Cvolo.Analysis.Symbols.Structs.InterfaceTypeSymbol>(context.ResolveType("IParser<string, bool>"));
		Assert.NotEqual(intRequirement.Identity, stringRequirement.Identity);

		var intEvaluation = context.EvaluateConstraint("T", "IParser<int, bool>", intParser, null, units![0]);
		Assert.Equal(ConstraintResultKind.Satisfied, intEvaluation.Result.Kind);
		var intEvidence = intEvaluation.ConstraintEvidence;
		Assert.NotNull(intEvidence);
		Assert.NotNull(intEvidence!.Interface);
		var selected = Assert.Single(intEvidence.Interface!.Members);
		Assert.Equal("Accept", selected.Requirement.Name);
		Assert.Equal("Accept", selected.Implementation.Name);
		Assert.Contains("int", intEvidence.ExactConstructedSignature, StringComparison.Ordinal);

		var stringEvaluation = context.EvaluateConstraint("T", "IParser<string, bool>", textParser, null, units[0]);
		Assert.Equal(ConstraintResultKind.Satisfied, stringEvaluation.Result.Kind);
		var stringEvidence = stringEvaluation.ConstraintEvidence!;
		Assert.NotEqual(intEvidence.CanonicalRequirementId, stringEvidence.CanonicalRequirementId);
		Assert.NotEqual(intEvidence.Requirement, stringEvidence.Requirement);

		var mismatch = context.EvaluateConstraint("T", "IParser<int, bool>", textParser, null, units[0]);
		Assert.Equal(ConstraintResultKind.Unsatisfied, mismatch.Result.Kind);
		Assert.Null(mismatch.ConstraintEvidence);
	}

	/// <summary>
	/// An interface member's selected implementation identity is retained and replacing
	/// that implementation changes dependent proof and specialization identity.
	/// </summary>
	[Fact]
	public void InterfaceEvidenceSelectedMemberIdentityChangesProof()
	{
		var (units, context) = AnalyzeProject("Interfaces/ConstraintEvidence.cvl");
		Assert.NotNull(units);
		var parser = context.StructTypes["IntParser"];
		var declaration = context.GenericFunctionTemplates.Values.First(function => function.Name == "ReadInt");
		var before = context.EvaluateConstraint("T", "IParser<int, bool>", parser, null, units![0]);
		Assert.Equal(ConstraintResultKind.Satisfied, before.Result.Kind);
		var beforeMember = Assert.Single(before.InterfaceEvidence!.Members);
		var beforeKey = context.GetFunctionSpecializationKey(declaration, [parser], [before.ConstraintEvidence!]);
		var original = Assert.Single(context.OverloadedFunctions["IntParser.Accept"]);
		var replacement = new Cvolo.Analysis.Symbols.FunctionSymbol(original.Name, original.ReturnType, original.Parameters)
		{
			DeclaringUnit = original.DeclaringUnit,
			CallableKind = original.CallableKind,
			Visibility = original.Visibility
		};
		context.OverloadedFunctions["IntParser.Accept"] = [replacement];

		var after = context.EvaluateConstraint("T", "IParser<int, bool>", parser, null, units[0]);
		Assert.Equal(ConstraintResultKind.Satisfied, after.Result.Kind);
		var afterMember = Assert.Single(after.InterfaceEvidence!.Members);
		Assert.NotEqual(beforeMember.ImplementationIdentity, afterMember.ImplementationIdentity);
		var afterKey = context.GetFunctionSpecializationKey(declaration, [parser], [after.ConstraintEvidence!]);
		Assert.NotEqual(beforeKey, afterKey);
	}

	/// <summary>
	/// Scalar, protocol and interface bounds for one parameter aggregate into one
	/// combined evidence object instead of independent boolean verdicts.
	/// </summary>
	[Fact]
	public void CombinedScalarProtocolInterfaceEvidenceAggregates()
	{
		var (units, context) = AnalyzeProject("Generics/CombinedConstraintEvidence.cvl");
		Assert.NotNull(units);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var template = Assert.Single(context.GenericStructTemplates.Values, candidate => candidate.Name == "Combined");
		var counter = context.StructTypes["Counter"];
		var substitution = context.CreateGenericSubstitution(template, template.GenericParameters, [counter]);
		var evaluations = context.ProbeGenericConstraints(template.GenericParameters, template.GenericParameterConstraints,
			[counter], substitution, units![0]);
		Assert.Equal(3, evaluations.Count);
		Assert.All(evaluations, evaluation => Assert.Equal(ConstraintResultKind.Satisfied, evaluation.Result.Kind));
		Assert.Contains(evaluations, evaluation => evaluation.InterfaceEvidence is not null);
		Assert.Contains(evaluations, evaluation => evaluation.ProtocolEvidence is not null);
		Assert.Contains(evaluations, evaluation => evaluation.ConstraintEvidence!.ProofFacts.Any(fact => fact.Kind == "scalar.identity"));

		var combined = context.AggregateConstraintResults(evaluations);
		Assert.Equal(ConstraintResultKind.Satisfied, combined.Kind);
		Assert.NotNull(combined.Evidence);
		Assert.Equal(3, combined.Evidence!.Nested.Count);
		Assert.Contains(combined.Evidence.ProofFacts, fact => fact.Kind == "scalar.identity");
		Assert.Contains(combined.Evidence.ProofFacts, fact => fact.Kind == "protocol.member");
		Assert.Contains(combined.Evidence.ProofFacts, fact => fact.Kind == "interface.member");
		Assert.Contains(combined.Dependencies, dependency => dependency.Kind == ConstraintDependencyKind.InterfaceConformance);
	}

	/// <summary>
	/// A constraint naming a contract that is not visible from the declaration
	/// never becomes a satisfied constraint.
	/// </summary>
	[Fact]
	public void InterfaceConstraintVisibilityMismatchNeverSatisfies()
	{
		var (units, context) = AnalyzeProject("Interfaces/ConstraintEvidence.cvl");
		Assert.NotNull(units);
		var parser = context.StructTypes["IntParser"];
		var before = context.EvaluateConstraint("T", "IParser<int, bool>", parser, null, units![0]);
		Assert.Equal(ConstraintResultKind.Satisfied, before.Result.Kind);
		var original = Assert.Single(context.OverloadedFunctions["IntParser.Accept"]);
		var hidden = new Cvolo.Analysis.Symbols.FunctionSymbol(original.Name, original.ReturnType, original.Parameters)
		{
			DeclaringUnit = original.DeclaringUnit,
			CallableKind = original.CallableKind,
			Visibility = Cvolo.Core.AST.Base.Visibility.Private
		};
		context.OverloadedFunctions["IntParser.Accept"] = [hidden];

		var evaluation = context.EvaluateConstraint("T", "IParser<int, bool>", parser, null, units[0]);
		Assert.Equal(ConstraintResultKind.Unsatisfied, evaluation.Result.Kind);
		Assert.Null(evaluation.ConstraintEvidence);
	}

	/// <summary>
	/// Constructed interface bounds match every ordered argument, not only the head
	/// name. A mismatched second argument remains unsatisfied and supplies no evidence.
	/// </summary>
	[Fact]
	public void ConstructedInterfaceBoundsRequireExactArguments()
	{
		var (units, context) = AnalyzeProject("Interfaces/ConstraintEvidence.cvl");
		Assert.NotNull(units);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var intParser = context.StructTypes["IntParser"];
		var textParser = context.StructTypes["TextParser"];

		var positive = context.EvaluateConstraint("T", "IParser<int, bool>", intParser, null, units![0]);
		Assert.Equal(ConstraintResultKind.Satisfied, positive.Result.Kind);
		Assert.NotNull(positive.ConstraintEvidence);

		var wrongSecond = context.EvaluateConstraint("T", "IParser<int, string>", intParser, null, units[0]);
		Assert.Equal(ConstraintResultKind.Unsatisfied, wrongSecond.Result.Kind);
		Assert.Null(wrongSecond.ConstraintEvidence);

		var crossed = context.EvaluateConstraint("T", "IParser<int, bool>", textParser, null, units[0]);
		Assert.Equal(ConstraintResultKind.Unsatisfied, crossed.Result.Kind);
		Assert.Null(crossed.ConstraintEvidence);
	}
}
