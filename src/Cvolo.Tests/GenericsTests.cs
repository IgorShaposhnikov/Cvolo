using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class GenericsTests : CompilerTestBase
{
	[Theory]
	[InlineData("GenericStruct.cvl")]
	[InlineData("GenericFunction.cvl")]
	[InlineData("GenericComplex.cvl")]
	[InlineData("GenericExtension.cvl")]
	[InlineData("GenericConstructor.cvl")]
	[InlineData("GenericExtensionComplex.cvl")]
	[InlineData("GenericConstructorComplex.cvl")]
	[InlineData("DefaultGenericParams.cvl")]
	[InlineData("DefaultOperator.cvl")]
	[InlineData("DefaultGenericParamsExtension.cvl")]
	[InlineData("ConstructorChaining.cvl")]
	[InlineData("ConstructorChainingGeneric.cvl")]
	public void Parser_Generics_Should_Parse(string caseName)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(GenericsTests).Assembly.Location)!;
		var fullPath = Path.Combine(assemblyDir, "TestCases", $"Generics/{caseName}");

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
	[InlineData("GenericStruct", "First: 42, Second: 3.140000")]
	[InlineData("GenericFunction", "X: 200, Y: 100")]
	[InlineData("GenericComplex", "X: 20, Y: 10")]
	[InlineData("GenericExtension", "First: 7, Second: 2.5")]
	[InlineData("GenericConstructor", "X: 30, Y: 40")]
	[InlineData("GenericExtensionComplex", "[Pair] First is active, Second is active\np1: 42, 3.140000\n[Pair] First is active, Second is active\np2: C, 1")]
	[InlineData("GenericConstructorComplex", "Id: 101\nValue: 99.9")]
	[InlineData("DefaultGenericParamsExtension", "b0: 10\nb1: 20\nb2: 30\nb3: 40")]
	[InlineData("ConstructorChaining", "First=5, Second=0")]
	[InlineData("ConstructorChainingGeneric", "b0: 10\nb1: 20\nb2: 30\nb3: 40")]
	public void Generics_Execution(string caseName, string expected)
	{
		var fileName = $"Generics/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Generics");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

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

	/// <summary>
	/// The first argument must not be rewritten by the second parameter's substitution.
	/// Verify both the aggregate member and the specialized callable's nested parameter.
	/// </summary>
	[Fact]
	public void GenericSubstitution_PreservesNominalArgumentIdentity()
	{
		var (_, context) = AnalyzeProject("Generics/GenericSubstitutionIdentity.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var nominal = context.StructTypes["U"];
		var pair = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<U, int>"));
		Assert.Same(nominal, pair.FindField("First")!.Type);
		Assert.Same(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, pair.FindField("Second")!.Type);
		var function = Assert.Single(context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("Read<", StringComparison.Ordinal)));
		var reference = Assert.IsType<PointerTypeSymbol>(Assert.Single(function.Parameters).Type);
		Assert.Same(pair, reference.ReferencedType);
	}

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
	/// Explicit and defaulted trailing generic arguments share the same specialization.
	/// </summary>
	[Fact]
	public void FunctionGenericDefaults_ProduceOneCanonicalSpecialization()
	{
		var (_, context) = AnalyzeProject("Generics/FunctionGenericDefaultCall.cvl");
		var identityKeys = context.MonomorphizedFunctions.Keys.Where(k => k.StartsWith("Identity<")).ToList();

		Assert.Single(identityKeys);
		Assert.Contains("MallocAllocator", identityKeys[0]);
		Assert.Equal(Cvolo.Analysis.MonomorphizationState.Ready, context.MonomorphizationStates[identityKeys[0]]);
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

	[Fact]
	public void AnalyzeProject_DefaultOperator_ResolvesTrivialCopyType()
	{
		var (asts, context) = AnalyzeProject("Generics/DefaultOperator.cvl");

		var diagnostics = context.Diagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
		var defaultErrors = diagnostics.Where(d => d.Message.Contains("must be a Trivial Copy Type") && d.Message.Contains("default")).ToList();
		Assert.Empty(defaultErrors);
	}

	[Fact]
	public void AnalyzeProject_DefaultGenericParams_BadDefault_ReportsCVL1040()
	{
		var (asts, context) = AnalyzeProject("Generics/DefaultGenericParamsBadDefault.cvl");

		var diagnostics = context.Diagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
		Assert.Contains(diagnostics, d => d.Id == DiagnosticIds.DefaultMustBeTrivialCopy);
	}
	/// <summary>
	/// An inferred generic signature competes with an ordinary overload before a body
	/// is demanded. Only the selected generic instance enters the specialization cache.
	/// </summary>
	[Fact]
	public void GenericCandidateRankingDemandsOnlySelectedBody()
	{
		var (_, context) = AnalyzeProject("Generics/EffectiveCandidateRanking.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name == "Read<int>"));
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Skip<", StringComparison.Ordinal));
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
	/// An ordinary overload's default cannot make an explicit generic call applicable.
	/// Rejection precedes the demand for the generic body.
	/// </summary>
	[Fact]
	public void ExplicitGenericCandidateCannotBorrowOrdinaryDefaults()
	{
		var (_, context) = AnalyzeProject("Generics/ExplicitCandidateMissingArgumentFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.FunctionExpectsArgumentsButReceived);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Read<", StringComparison.Ordinal));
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

	[Fact]
	public void ConstructedConstraintArityIsReportedAtDeclaration()
	{
		var (_, context) = AnalyzeProject("Generics/ConstructedConstraintArityFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.UnknownContractInConstraintForParameter);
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
	/// A constrained constructed parameter binds selected witnesses to the concrete
	/// nested subject on the parameter symbol and preserves them in HIR receiver evidence.
	/// </summary>
	[Fact]
	public void NestedConstraintParameterEvidenceBindsConstructedSubjectAndHir()
	{
		var (_, context) = AnalyzeProject("Generics/NestedParameterForwardEvidence.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.MonomorphizedFunctions.Values, symbol => symbol.Name.StartsWith("ReadBox<Counter>", StringComparison.Ordinal));
		var parameter = Assert.Single(function.Parameters);
		var boxType = Assert.IsType<StructTypeSymbol>(parameter.Type);
		Assert.Equal(context.ResolveType("Box<Counter>")!.Identity, boxType.Identity);
		var proof = Assert.Single(parameter.ProtocolProofs);
		var expectedSubject = context.StructTypes["Counter"];
		Assert.Equal(expectedSubject.Identity, proof.Subject);
		var witness = Assert.Single(parameter.ProtocolWitnesses);
		Assert.Equal("Read", witness.Member);
		Assert.StartsWith("Counter.Read", witness.Implementation.Name, StringComparison.Ordinal);
		var declaration = Assert.Single(context.MonomorphizedFunctionDecls,
			candidate => ReferenceEquals(context.GetGeneratedFunctionSymbol(candidate), function));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(boxType.Identity, Assert.Single(body.Signature.Parameters).Type);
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

	/// <summary>
	/// A dependent generic capture defers, while substitution with a mutable
	/// slice-bearing value rejects the capture; a readonly aggregate remains valid.
	/// </summary>
	[Fact]
	public void GenericCaptureCapability()
	{
		var (_, positive) = AnalyzeProject("Generics/GenericCaptureCapability.cvl");
		Assert.False(positive.Diagnostics.HasErrors, string.Join(Environment.NewLine, positive.Diagnostics.Diagnostics));

		var (exitCode, _, stderr) = RunCompiler("Generics/GenericCaptureCapabilityFail.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1307", stderr);
	}
}
