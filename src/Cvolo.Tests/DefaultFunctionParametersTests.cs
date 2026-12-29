using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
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
	[InlineData("GenericInterfaceDefaults", "17\n111\n8\n10\n2\n4\n9")]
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
	[InlineData("UnusedInvalidGenericDefaultFail", "CVL1040")]
	[InlineData("DelegatingConstructorAmbiguousDefaultsFail", "CVL1303")]
	[InlineData("DelegatingConstructorIncomparableConversionsFail", "CVL1303")]
	[InlineData("ExternDefaultFail", "CVL4223")]
	[InlineData("OperatorDefaultFail", "CVL4223")]
	[InlineData("RestrictedKindDefaultFail", "CVL4226")]
	[InlineData("RuntimeExpressionDefaultFail", "CVL4224")]
	[InlineData("DefaultConstantDivisionByZeroFail", "CVL4224")]
	[InlineData("MissingRequiredArgumentFail", "CVL1078")]
	[InlineData("ExcessDefaultArgumentFail", "CVL1078")]
	[InlineData("DuplicateDefaultSignatureFail", "CVL4045")]
	[InlineData("UnsupportedDependentGenericDefaultFail", "CVL4228")]
	[InlineData("InterfaceDefaultParameterFail", "CVL4223")]
	[InlineData("DelegateDefaultSignatureFail", "CVL4223")]
	[InlineData("GenericInterfaceDefaultsConstraintFail", "CVL4105")]
	[InlineData("DelegateMissingArgumentFail", "CVL4040")]
	[InlineData("DelegateInvokeMissingArgumentFail", "CVL4040")]
	[InlineData("DelegateOptionalInvokeMissingArgumentFail", "CVL4040")]
	[InlineData("DelegateMethodGroupArityFail", "CVL1302")]
	[InlineData("ImmutableReceiverDefaultFail", "CVL4084")]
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
		Assert.Same(binding.Value, context.Facts.Calls[chain]);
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

		var direct = Assert.Single(context.Facts.Calls.Keys, call => !ReferenceEquals(call, chain)
			&& context.Facts.Calls[call] == binding.Value && call.WrittenArgumentCount == 1);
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

		var delegatePlan = analyzer.GetDefaultPlan(safe, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.False(delegatePlan.IsEligible);
		Assert.Equal(DefaultabilityState.Ineligible, delegatePlan.State);
		Assert.Contains("non-null", delegatePlan.Reason!, StringComparison.OrdinalIgnoreCase);

		var optionPlan = analyzer.GetDefaultPlan(option, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);
		Assert.True(optionPlan.IsEligible);
	}

	/// <summary>
	/// Ordinary and generic declarations retain their own selected defaults, and the
	/// effective-callable query exposes that metadata without demanding a body.
	/// </summary>
	[Fact]
	public void SelectedDeclarationDefaults()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/IndependentGenericOverloadDefaults.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var readCalls = context.Facts.Calls
			.Where(entry => entry.Key is CallExpressionSyntax call && call.FunctionName == "Read")
			.Select(entry => entry.Key as CallExpressionSyntax)
			.OfType<CallExpressionSyntax>()
			.ToArray();
		Assert.Equal(4, readCalls.Length);
		var selections = readCalls.Select(call => Assert.IsType<HirCallSelection>(context.GetCallSelection(call))).ToArray();
		Assert.Equal(2, selections.Count(selection => selection.Signature.Parameters[1].Default?.Value == "2"));
		Assert.Equal(2, selections.Count(selection => selection.Signature.Parameters[1].Default?.Value == "7"));

		var template = context.GenericFunctionTemplates.Values.Single(declaration => declaration.Name == "Read");
		var interfaces = new InterfaceConformance(context);
		var instantiator = new GenericFunctionInstantiator(
			context,
			interfaces,
			new ProtocolConformance(context, interfaces),
			new ProtocolDefaultMaterializer(context),
			(_, _, _) => { });
		var effective = instantiator.QueryEffectiveCallable(template, [TypeSymbol.Int], context.CurrentResolution, "policy-r1");
		Assert.NotNull(effective);
		Assert.Same(template, effective.Declaration);
		Assert.Equal(1, effective.RequiredOrdinaryArity);
		Assert.Equal(3, effective.TotalOrdinaryArity);
		Assert.Equal([GenericArgumentOrigin.Explicit], effective.GenericArgumentOrigins);
		Assert.Equal(2, effective.Defaults.Count);
		Assert.Equal(["2", "0"], effective.Defaults.Select(item => item.Value?.Value ?? string.Empty).ToArray());
		Assert.All(effective.Defaults, item => Assert.StartsWith("Read#", item.DeclarationOrigin, StringComparison.Ordinal));
		Assert.Equal("policy-r1", effective.PolicyRevision);
		Assert.All(effective.DeclarationUnit.Members, member => Assert.NotNull(member));
		Assert.Equal(TypeSymbol.Int.Identity, effective.Parameters[0].Type.Identity);
	}

	/// <summary>
	/// A declaration-scoped enum default is bound in the producer environment and
	/// cannot be redirected by a caller-local type with the same spelling.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericDefaultDeclarationScope(string optimization)
	{
		const string folder = "DefaultFunctionParameters/GenericDefaultDeclarationScope";
		var (asts, context) = AnalyzeProject(folder);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		CallExpressionSyntax? call = null;
		foreach (var unit in asts!)
		{
			var pending = new Stack<SyntaxNode>();
			pending.Push(unit);
			while (pending.TryPop(out var node))
			{
				if (node is CallExpressionSyntax candidate && candidate.FunctionName.Contains("Pick", StringComparison.Ordinal))
					call = candidate;

				foreach (var child in node.GetChildren())
					pending.Push(child);
			}
		}

		Assert.NotNull(call);
		Assert.Equal("On", Assert.Single(context.GetSelectedCallDefaults(call!)).Value);

		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
		var (runCode, output) = ExecuteBinary("GenericDefaultDeclarationScope", folder);
		Assert.Equal(0, runCode);
		Assert.Equal("5", output.Trim());
	}

	/// <summary>
	/// An unused generic declaration with a non-trivial type default is rejected
	/// during declaration validation, without requiring a call site.
	/// </summary>
	[Fact]
	public void UnusedInvalidGenericDefault()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/UnusedInvalidGenericDefaultFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL1040");
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys,
			key => key.StartsWith("Read<", StringComparison.Ordinal));
	}

	/// <summary>
	/// A losing generic candidate cannot leak diagnostics, body demand, or generated
	/// lambda thunks; only the selected ordinary overload contextually binds the lambda.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ContextualLambdaCandidateIsolation(string optimization)
	{
		const string file = "DefaultFunctionParameters/ContextualLambdaCandidateIsolation.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var call = Assert.Single(context.Facts.Calls.Keys.OfType<CallExpressionSyntax>(),
			candidate => candidate.FunctionName == "Apply");
		var selected = context.Facts.Calls[call];
		Assert.DoesNotContain("<", selected.Name, StringComparison.Ordinal);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys,
			key => key.StartsWith("Apply<", StringComparison.Ordinal));
		var selection = Assert.IsType<HirCallSelection>(context.GetCallSelection(call));
		Assert.True(selection.IsValid());
		Assert.Equal(2, selection.WrittenArgumentCount);

		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("ContextualLambdaCandidateIsolation", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("6", output.Trim());
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DelegatingConstructorConversionRankingParityUsesApplicabilityAndRanking(string optimization)
	{
		const string file = "DefaultFunctionParameters/DelegatingConstructorConversionRankingParity.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var binding = Assert.Single(context.ConstructorDelegationTargets,
			pair => pair.Key.StartsWith("ValueBox", StringComparison.Ordinal));
		var chain = Assert.IsType<CallExpressionSyntax>(context.GetConstructorDelegationCall(binding.Key));
		Assert.Same(binding.Value, context.Facts.Calls[chain]);
		Assert.Equal(TypeSymbol.Int, binding.Value.DeclaredParameters[0].Type);
		Assert.Equal(TypeSymbol.Int, binding.Value.DeclaredParameters[1].Type);
		var selection = Assert.IsType<HirCallSelection>(context.GetCallSelection(chain));
		Assert.True(selection.IsValid());
		Assert.Equal(1, selection.WrittenArgumentCount);
		Assert.Equal(2, selection.Arguments.Length);
		Assert.Equal("7", Assert.Single(context.GetSelectedCallDefaults(chain)).Value);

		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("DelegatingConstructorConversionRankingParity", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Constructor defaults and mutable receiver extension defaults preserve
	/// receiver capability and populate the correct fields.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ExtensionReceiverDefaults_PreserveCapabilityAndFieldValues(string optimization)
	{
		const string file = "DefaultFunctionParameters/ExtensionReceiverDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("ExtensionReceiverDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("105:10:57:10:50:20", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A trailing scalar default remains part of the full effective argument list
	/// of a NoAlias unbound call and keeps the explicit unsafe caller contract.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAliasFullArityDefaults_PreserveContractAndBehavior(string optimization)
	{
		const string file = "DefaultFunctionParameters/NoAliasUnsafeDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("NoAliasUnsafeDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("46\n42", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Generic interface dispatch inserts trailing defaults for each concrete owner
	/// while keeping owner specializations and direct extension calls independent.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericInterfaceDefaults_PreserveOwnersAndApplyDefaults(string optimization)
	{
		const string file = "DefaultFunctionParameters/GenericInterfaceDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("GenericInterfaceDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("17\n111\n8\n10\n2\n4\n9", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Direct delegate calls, Invoke, optional Invoke, and full-arity method groups
	/// keep the delegate signature while defaults remain declaration-side metadata.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DelegateDefaults_DoNotPropagateThroughDelegateValues(string optimization)
	{
		const string file = "DefaultFunctionParameters/DelegateDefaultsInvocation.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var conversion = Assert.Single(context.Facts.FunctionConversions.Values.Distinct());
		Assert.Equal(2, conversion.DeclaredParameters.Count);
		Assert.NotNull(conversion.DeclaredParameters[1].DefaultArgument);

		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("DelegateDefaultsInvocation", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("5\n5\n5\n12\nsome=5\nARG-EVALUATED\nside=9", output.Replace("\r\n", "\n").Trim());
	}

}
