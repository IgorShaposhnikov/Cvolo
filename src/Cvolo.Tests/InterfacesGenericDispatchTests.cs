using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class InterfacesGenericDispatchTests : InterfacesTestBase
{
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

