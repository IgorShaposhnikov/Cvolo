using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class GenericsDefaultsAndRankingTests : CompilerTestBase
{
	/// <summary>
	/// Explicit and defaulted trailing generic arguments must share one canonical key.
	/// </summary>
	[Fact]
	public void FunctionGenericDefaults_UseDefiningNamespace()
	{
		var (_, context) = AnalyzeProject("Generics/DefinitionDefaults");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("Producer.Read<", StringComparison.Ordinal)));
		Assert.Equal("Producer.Read<int,Producer.Choice>", function.Name);
		var aggregate = Assert.IsType<StructTypeSymbol>(context.ResolveType("Producer.Box<int>"));
		Assert.Same(context.StructTypes["Producer.Choice"], aggregate.FindField("Other")!.Type);
	}


	/// <summary>
	/// A rejected expanding demand must not poison a later valid generic specialization.
	/// </summary>
	[Fact]
	public void GenericDemandBudget_FailureDoesNotPoisonLaterSpecializations()
	{
		var (_, context) = AnalyzeProject("Generics/GenericDemandRecovery.cvl");
		var errors = context.Diagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

		Assert.Contains(errors, d => d.Id == DiagnosticIds.GenericSpecializationBudgetExceeded);
		var identityKey = Assert.Single(context.MonomorphizedFunctions.Keys.Where(k => k.StartsWith("Identity<")));
		Assert.Equal(Cvolo.Analysis.MonomorphizationState.Ready, context.MonomorphizationStates[identityKey]);
	}


	[Theory]
	[InlineData("GenericConstructorDefensiveFail", "does not initialize field 'Weight'")]
	[InlineData("DefaultGenericParamsBadDefault", "Default value for generic parameter 'A' must be a Trivial Copy Type")]
	[InlineData("DefaultGenericParamsMissingDefault", "Generic parameter 'A' does not have a default value and must be specified")]
	[InlineData("CombinedConstraintDispatchFail", "does not satisfy required constraint 'IRequired<int>' for type parameter 'T'")]
	[InlineData("ExpandingGenericDemandFail", "CVL4200")]
	[InlineData("ConstructorChainingCycleFail", "cannot call itself (cyclic delegation)")]
	public void Generics_Rejections(string caseName, string expectedError)
	{
		var fileName = $"Generics/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}


	[Fact]
	public void AnalyzeProject_DefaultGenericParams_BadDefault_ReportsCVL1040()
	{
		var (asts, context) = AnalyzeProject("Generics/DefaultGenericParamsBadDefault.cvl");

		var diagnostics = context.Diagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
		Assert.Contains(diagnostics, d => d.Id == DiagnosticIds.DefaultMustBeTrivialCopy);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericCandidateRankingUsesEffectiveDefaults(string optimization)
	{
		const string file = "Generics/EffectiveCandidateRanking.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("EffectiveCandidateRanking", "Generics");
		Assert.Equal(0, runCode);
		Assert.Equal("42:22", output.Trim());
	}


	/// <summary>
	/// The materialized bodies of two closed specializations must not share identifier
	/// nodes, which are keys for specialization-local semantic facts.
	/// </summary>
	[Fact]
	public void GenericBodyIdentifiersAreInstanceLocal()
	{
		var (_, context) = AnalyzeProject("Generics/InstanceLocalIdentifiers.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var bodies = context.MonomorphizedFunctionDecls.Where(declaration => declaration.Name.StartsWith("Identity<", StringComparison.Ordinal)).ToArray();
		Assert.Equal(2, bodies.Length);
		var first = Assert.IsType<Cvolo.Core.AST.Statements.ReturnStatementSyntax>(Assert.Single(bodies[0].Body.Statements));
		var second = Assert.IsType<Cvolo.Core.AST.Statements.ReturnStatementSyntax>(Assert.Single(bodies[1].Body.Statements));
		Assert.NotSame(first.Expression, second.Expression);
	}


	[Fact]
	public void ConstructedConstraintArityIsReportedAtDeclaration()
	{
		var (_, context) = AnalyzeProject("Generics/ConstructedConstraintArityFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.UnknownContractInConstraintForParameter);
	}


	/// <summary>
	/// A nested constrained parameter retains the selected inherited protocol
	/// default and materializes it for the concrete nested subject.
	/// </summary>
	[Fact]
	public void NestedConstraintParameterDefaultWitnessMaterializes()
	{
		const string file = "Generics/NestedDefaultConstraintEvidence.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.MonomorphizedFunctions.Values, symbol => symbol.Name.StartsWith("ReadBox<Counter>", StringComparison.Ordinal));
		var parameter = Assert.Single(function.Parameters);
		var proof = Assert.Single(parameter.ProtocolProofs);
		Assert.Equal(context.StructTypes["Counter"].Identity, proof.Subject);
		var member = Assert.Single(proof.Members);
		Assert.NotNull(member.Default);
		var implementation = Assert.Single(parameter.ProtocolWitnesses);
		Assert.Equal("Read", implementation.Member);
		Assert.NotNull(implementation.Implementation);

		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("NestedDefaultConstraintEvidence", "Generics");
		Assert.Equal(0, runCode);
	}

}

