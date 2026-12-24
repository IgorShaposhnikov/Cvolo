using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class GenericsSpecializationAndConstructorTests : CompilerTestBase
{
	/// <summary>
	/// Checks exact stdout for specialization cases at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("FunctionGenericDefaultCall", "42\n42")]
	[InlineData("NestedGenericSpecialization", "42")]
	[InlineData("GenericSubstitutionIdentity", "42")]
	[InlineData("GenericOwnerMethodSubstitution", "42:42")]
	public void Specialization_ExactOutput(string caseName, string expected)
	{
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var fileName = $"Generics/{caseName}.cvl";
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

			var (runCode, runStdout) = ExecuteBinary(caseName, "Generics");
			Assert.Equal(0, runCode);
			Assert.Equal(expected, runStdout.Replace("\r\n", "\n").Trim());
		}
	}


	[Fact]
	public void ConstructorChaining_NonEmptyBody_Emits_Warning_CVL1044()
	{
		var fileName = "Generics/ConstructorChainingNonEmptyBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.Contains("Analysis Warning CVL1044", stderr);
		Assert.Contains("Constructor body is not empty after `this(...)`; consider moving logic to the target constructor.", stderr);
	}


	[Fact]
	public void ConstructorChaining_InaccessibleTarget_Emits_Error_CVL1043()
	{
		var fileName = "Generics/ConstructorChainingAccess";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("Constructor 'Pair' is not accessible from the current constructor.", stderr);
	}


	[Fact]
	public void AnalyzeProject_DefaultGenericParams_FillsInDefaultType()
	{
		var (asts, context) = AnalyzeProject("Generics/DefaultGenericParams.cvl");

		var listType = context.ResolveType("List<int>");
		Assert.NotNull(listType);

		var listStruct = Assert.IsType<StructTypeSymbol>(listType);
		Assert.Contains("MallocAllocator", listStruct.Name);

		var allocatorField = listStruct.Fields.FirstOrDefault(f => f.Name == "Allocator");
		Assert.NotNull(allocatorField);
		Assert.Equal("MallocAllocator", allocatorField!.Type.Name);
	}


	/// <summary>
	/// Explicit generic arguments must not bypass the ordinary reference-capability
	/// compatibility check. A readonly reference cannot satisfy a refvar parameter.
	/// </summary>
	[Fact]
	public void ExplicitGenericCallRejectsReadonlyReference()
	{
		var (_, context) = AnalyzeProject("Generics/ReadonlyReferenceGenericCallFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.NoOverloadOfFunctionMatchesArgumentTypes);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Write<", StringComparison.Ordinal));
	}


	/// <summary>
	/// Alias-equivalent, explicit and defaulted type arguments converge on one canonical
	/// generic type identity and one callable specialization without duplicate emission.
	/// </summary>
	[Fact]
	public void CanonicalInstanceReuse()
	{
		var (_, context) = AnalyzeProject("Generics/CanonicalInstanceReuse.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var explicitBox = context.ResolveType("Box<int>");
		var aliasBox = context.ResolveType("IntBox");
		Assert.NotNull(explicitBox);
		Assert.NotNull(aliasBox);
		Assert.Equal(explicitBox!.Identity, aliasBox!.Identity);

		var identityKeys = context.MonomorphizedFunctions.Keys.Where(key => key.StartsWith("Identity<", StringComparison.Ordinal)).ToList();
		Assert.Single(identityKeys);
		Assert.Contains("MallocAllocator", identityKeys[0], StringComparison.Ordinal);
		Assert.Equal(Cvolo.Analysis.MonomorphizationState.Ready, context.MonomorphizationStates[identityKeys[0]]);

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler("Generics/CanonicalInstanceReuse.cvl", optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, "Generics/CanonicalInstanceReuse.cvl");
			var (runCode, output) = ExecuteBinary("CanonicalInstanceReuse", "Generics");
			Assert.Equal(0, runCode);
			Assert.Equal("42:7:42:42:42", output.Trim());
		}
	}


	/// <summary>
	/// Same-spelled owner and method type parameters substitute independently in a generic
	/// extension receiver, method signature, default expression and body.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericReceiverAndMethodSubstitution(string optimization)
	{
		const string file = "Generics/GenericReceiverAndMethodSubstitution.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var specialization = context.MonomorphizedFunctions.Values
			.Single(symbol => symbol.Name.StartsWith("Outer<int>.Map<", StringComparison.Ordinal));
		Assert.Equal("long", specialization.ReturnType.Name);
		Assert.Equal("long", Assert.Single(specialization.Parameters.Where(parameter => parameter.Name != "this")).Type.Name);
		Assert.Equal(Cvolo.Analysis.MonomorphizationState.Ready, context.GetMonomorphizationState(specialization));

		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("GenericReceiverAndMethodSubstitution", "Generics");
		Assert.Equal(0, runCode);
		Assert.Equal("42:7:0", output.Trim());
	}


	[Fact]
	public void DependentGenericDefaultsResolveEarlierParameterIdentities()
	{
		const string file = "Generics/StructuredDefaults.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var box = Assert.IsType<StructTypeSymbol>(context.ResolveType("Box<Counter>"));
		Assert.Equal("Counter", Assert.Single(box.Fields.Where(field => field.Name == "Second")).Type.Name);
		Assert.Contains(context.MonomorphizedFunctions.Values, symbol => symbol.Name.StartsWith("ReadDefault<Counter", StringComparison.Ordinal));
	}


	/// <summary>
	/// A dependent concrete argument records concrete obligations instead of
	/// pretending the constraint is already satisfied.
	/// </summary>
	[Fact]
	public void DependentGenericConstraintCarriesConcreteObligations()
	{
		var (units, context) = AnalyzeProject("Generics/StructuredDefaults.cvl");
		Assert.NotNull(units);
		var template = Assert.Single(context.GenericStructTemplates.Values, candidate => candidate.Name == "Box");
		var dependent = new TypeParameterSymbol("U");
		var substitution = context.CreateGenericSubstitution(template, template.GenericParameters, [dependent, dependent]);
		var evaluations = context.ProbeGenericConstraints(template.GenericParameters, template.GenericParameterConstraints,
			[dependent, dependent], substitution, units![0]);
		var evaluation = Assert.Single(evaluations);
		Assert.Equal(ConstraintResultKind.Dependent, evaluation.Result.Kind);
		Assert.True(evaluation.Result.IsDependent);
		Assert.False(evaluation.Result.IsSatisfied);
		Assert.Null(evaluation.ConstraintEvidence);
		var obligation = Assert.Single(evaluation.Result.Obligations);
		Assert.Equal("T", obligation.ParameterName);
		Assert.Equal(dependent.Identity, obligation.Subject);
		Assert.NotNull(obligation.Requirement);
		Assert.NotEmpty(obligation.SubstitutionKey);
		Assert.NotEmpty(obligation.EnvironmentKey);
	}


	/// <summary>
	/// A nested constrained parameter still reports the constraint failure for a
	/// concrete subject without a selected witness.
	/// </summary>
	[Fact]
	public void NestedConstraintParameterMismatchReportsDiagnostic()
	{
		var (_, context) = AnalyzeProject("Generics/NestedConstraintParameterEvidenceFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics,
			diagnostic => diagnostic.Id == DiagnosticIds.TypeDoesNotSatisfyConstraintOfGenericParameter);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys,
			name => name.StartsWith("ReadBox<Other>", StringComparison.Ordinal));
	}

}

