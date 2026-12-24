using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class InterfacesHierarchyAndDispatchTests : InterfacesTestBase
{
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

}

