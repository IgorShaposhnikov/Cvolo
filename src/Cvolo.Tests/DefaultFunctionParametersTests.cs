using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DefaultFunctionParametersTests : CompilerTestBase
{
	[Theory]
	[InlineData("FreeFunctionDefaults", "sum=6\nsum=14\nsum=111\nint:7:default\ndouble:2.500000:default")]
	[InlineData("TryCatchOverloadDefaults", "100\n1")]
	[InlineData("AggregateDefaults", "ctor:10:12\nmode:1:0\nbox:0:7")]
	[InlineData("GenericAndRanking", "5:omitted\n6:explicit\n7:omitted\nchoose:2")]
	[InlineData("IndependentGenericOverloadDefaults", "2:5:17:15")]
	public void DeclaredDefaults_AreInsertedAtCallSites_AndPreserveOverloadRanking(string caseName, string expectedOutput)
	{
		var fileName = $"DefaultFunctionParameters/{caseName}.cvl";

		// Compile with the default optimization level and execute the produced binary.
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "DefaultFunctionParameters");
		Assert.Equal(0, runCode);

		var normalizedExpected = expectedOutput.Replace("\r\n", "\n").Trim();
		var normalizedActual = runStdout.Replace("\r\n", "\n").Trim();
		Assert.Contains(normalizedExpected, normalizedActual);
	}

	[Theory]
	[InlineData("ExplicitGenericSpecializationDefaults", "CVL4230")]
	[InlineData("NonTrailingDefaultFail", "CVL4225")]
	[InlineData("UnusedGenericNonTrailingDefaultFail", "CVL4225")]
	[InlineData("DelegatingConstructorAmbiguousDefaultsFail", "CVL1303")]
	[InlineData("DelegatingConstructorIncomparableConversionsFail", "CVL1303")]
	[InlineData("ExternDefaultFail", "CVL4223")]
	[InlineData("OperatorDefaultFail", "CVL4223")]
	[InlineData("RestrictedKindDefaultFail", "CVL4226")]
	[InlineData("RuntimeExpressionDefaultFail", "CVL4224")]
	[InlineData("DefaultConstantDivisionByZeroFail", "CVL4224")]
	public void InvalidDefaultDeclarations_ProduceStableDiagnostics(string caseName, string diagnosticId)
	{
		var fileName = $"DefaultFunctionParameters/{caseName}.cvl";

		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnosticId, stderr, StringComparison.Ordinal);
	}
	/// <summary>Direct and delegating constructor calls share conversion-first ranking.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DelegatingConstructorDefaults_PreserveConversionRanking(string optimization)
	{
		const string fileName = "DefaultFunctionParameters/DelegatingConstructorDefaultRanking.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("DelegatingConstructorDefaultRanking", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("12:12", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>Canonical defaults must behave like the same explicitly supplied integer expressions.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NumericDefaults_MatchExplicitWrappingExpressions(string optimization)
	{
		const string file = "DefaultFunctionParameters/DefaultConstantArithmeticSemantics.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("DefaultConstantArithmeticSemantics", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Dependent layout defaults are evaluated after substitution in the
	/// declaring signature, not once using an open type or caller scope.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericLayoutDefaultsUseConcreteSubstitution(string optimization)
	{
		const string file = "DefaultFunctionParameters/GenericLayoutDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("GenericLayoutDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// The lowered source view retains the effective initializer and ordinary
	/// call arguments after default values stop mutating parser syntax.
	/// </summary>
	[Fact]
	public void LoweredInspectionShowsBoundDefaults()
	{
		const string file = "DefaultFunctionParameters/DelegatingConstructorDefaultRanking.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "--emit-lowered");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		Assert.Contains("Point(5, 7)", stdout, StringComparison.Ordinal);
		Assert.Contains("Point() : Point(5, 7)", stdout, StringComparison.Ordinal);
	}

	/// <summary>
	/// Delegation retains the source initializer and the selected float
	/// parameter and default, just like the direct constructor call.
	/// </summary>
	[Fact]
	public void DelegatingConstructorPublishesEffectiveArgumentsWithoutChangingSyntax()
	{
		const string file = "DefaultFunctionParameters/DelegatingConstructorConstantConversionParity.cvl";
		var (asts, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var extension = Assert.Single(asts!.SelectMany(unit => unit.Members).OfType<ExtensionDeclarationSyntax>(),
			declaration => declaration.ExtendedTypeName == "ValueBox");
		var constructor = Assert.Single(extension.Constructors, declaration => declaration.HasConstructorInitializer);
		Assert.Single(constructor.ConstructorArguments!);
		Assert.Equal(1, constructor.WrittenConstructorArgumentCount);
		var arguments = context.GetEffectiveConstructorArguments(constructor);
		Assert.NotNull(arguments);
		Assert.Equal(2, arguments.Count);

		var binding = Assert.Single(context.ConstructorDelegationTargets, pair => pair.Key.StartsWith("ValueBox", StringComparison.Ordinal));
		var chain = Assert.IsType<Cvolo.Core.AST.Expressions.CallExpressionSyntax>(context.GetConstructorDelegationCall(binding.Key));
		Assert.Same(binding.Value, context.ResolvedCalls[chain]);
		Assert.Equal(TypeSymbol.Float, binding.Value.DeclaredParameters[0].Type);
		Assert.Equal("7", Assert.Single(context.GetSelectedCallDefaults(chain)).Value);
		var selection = Assert.IsType<HirCallSelection>(context.GetCallSelection(chain));
		Assert.True(selection.IsValid());
		Assert.Equal(1, selection.ReceiverParameterCount);
		var receiver = Assert.IsType<HirReceiver>(selection.Receiver);
		Assert.Equal(HirReceiverKind.DelegatingDestination, receiver.Source.Kind);
		Assert.Equal(HirPassingMode.MutableReference, receiver.PassingMode);
		Assert.True(receiver.Source.IsMutable);
		Assert.Equal(binding.Value.Parameters[0].Type.Identity, receiver.ParameterType);
		Assert.Equal(1, selection.Arguments[0].ParameterOrdinal);
		Assert.Equal(2, selection.Arguments[1].ParameterOrdinal);
		Assert.Equal(2, selection.Arguments[1].Origin.DefaultParameter);
		Assert.Equal(TypeSymbol.Float.Identity, selection.Arguments[0].ParameterType);
		var conversion = Assert.IsType<HirArgumentConversion>(selection.Arguments[0].Conversion);
		Assert.Equal(Cvolo.Analysis.Semantics.CallArgumentConversionKind.IntegerToFloating, conversion.Kind);
		Assert.Equal(TypeSymbol.Int.Identity, conversion.Source);
		Assert.Equal(TypeSymbol.Float.Identity, conversion.Target);
		Assert.Equal(Cvolo.Analysis.Semantics.CallArgumentConversionKind.DefaultMaterialization, selection.Arguments[1].Conversion!.Kind);
		Assert.Equal(TypeSymbol.Int.Identity, selection.Arguments[1].ParameterType);
		Assert.Equal("7", selection.Arguments[1].Default!.Value);

		var direct = Assert.Single(context.ResolvedCalls.Keys, call => !ReferenceEquals(call, chain)
			&& context.ResolvedCalls[call] == binding.Value && call.WrittenArgumentCount == 1);
		var directSelection = Assert.IsType<HirCallSelection>(context.GetCallSelection(direct));
		Assert.Equal(selection.Signature.Callable, directSelection.Signature.Callable);
		Assert.Equal(selection.ReceiverParameterCount, directSelection.ReceiverParameterCount);
		Assert.Equal(HirReceiverKind.ConstructorDestination, directSelection.Receiver!.Source.Kind);
		Assert.Equal(receiver.ParameterType, directSelection.Receiver.ParameterType);
		Assert.False((directSelection with { Receiver = null }).IsValid());
		Assert.Equal(selection.Arguments.Select(argument => argument.ParameterOrdinal), directSelection.Arguments.Select(argument => argument.ParameterOrdinal));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DelegatingConstructorConstantConversionMatchesDirectCall(string optimization)
	{
		const string file = "DefaultFunctionParameters/DelegatingConstructorConstantConversionParity.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("DelegatingConstructorConstantConversionParity", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Named scenario defaults match canonical values and explicit calls at
	/// both optimization levels without sharing an evaluator helper.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NamedScenario_DefaultsMatchCanonicalValues(string optimization)
	{
		const string file = "DefaultFunctionParameters/NamedScenarioDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("NamedScenarioDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Caller locals cannot shadow or alter declaration-scoped default values.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DefaultsIgnoreCallerLocalShadowing(string optimization)
	{
		const string file = "DefaultFunctionParameters/CallerShadowingDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("CallerShadowingDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void SafeDelegateDefaultIsNotZeroInitializableWhileOptionalNoneIsDefaultable()
	{
		var safe = new DelegateTypeSymbol("Handler", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], isNative: false, callingConvention: null);
		var option = new UnionTypeSymbol("Option<Handler>", [new UnionFieldSymbol("None", TypeSymbol.Void, true), new UnionFieldSymbol("Some", safe, false)]);
		option.IsCanonicalOption = true;
		var analyzer = new DefaultabilityAnalyzer();

		var delegatePlan = analyzer.GetDefaultPlan(safe, GeneralFormationContext.Instance, SafetyTier.Safe);
		Assert.False(delegatePlan.IsEligible);
		Assert.Equal(DefaultabilityState.Ineligible, delegatePlan.State);
		Assert.Contains("non-null", delegatePlan.Reason!, StringComparison.OrdinalIgnoreCase);

		var optionPlan = analyzer.GetDefaultPlan(option, GeneralFormationContext.Instance, SafetyTier.Safe);
		Assert.True(optionPlan.IsEligible);
	}

}
