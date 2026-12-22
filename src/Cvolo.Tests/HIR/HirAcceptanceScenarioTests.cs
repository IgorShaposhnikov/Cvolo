using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Named acceptance scenarios for canonical bound HIR coverage across defaults,
/// checked Result regions, closures, generated thunks, recovery and verifier boundaries.
/// </summary>
public sealed class HirAcceptanceScenarioTests : CompilerTestBase
{
	[Fact]
	public void WrittenAndEffectiveArguments()
	{
		const string file = "DefaultFunctionParameters/ScalarBoundBody.cvl";
		var (units, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var unit = Assert.Single(units!, candidate => Path.GetFileName(candidate.Context.FilePath) == "ScalarBoundBody.cvl");
		var callSyntax = Assert.Single(Descendants(unit).OfType<CallExpressionSyntax>(), call => call.FunctionName == "Read");
		Assert.Single(callSyntax.Arguments);
		Assert.Equal(1, callSyntax.WrittenArgumentCount);

		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.Same(context.GetHirCall(callSyntax), call);
		Assert.Equal(1, call.WrittenArgumentCount);
		Assert.Equal(2, call.Arguments.Length);
		Assert.Equal(2, context.GetEffectiveCallArguments(callSyntax).Count);
		Assert.Single(callSyntax.Arguments);
		Assert.Equal(1, callSyntax.WrittenArgumentCount);
		var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
		Assert.Equal("5", omitted.Value.Value);
		Assert.Equal(call.Selection.Arguments[1].Origin, omitted.Origin);
		Assert.IsType<HirDefaultedOrigin>(omitted.Origin);
		Assert.Equal(CallArgumentConversionKind.DefaultMaterialization, call.Selection.Arguments[1].Conversion!.Kind);
	}

	[Fact]
	public void DelegatingConstructorConstantConversion()
	{
		const string parity = "DefaultFunctionParameters/DelegatingConstructorConstantConversionParity.cvl";
		var (_, context) = AnalyzeProject(parity);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var binding = Assert.Single(context.ConstructorDelegationTargets, pair => pair.Key.StartsWith("ValueBox", StringComparison.Ordinal));
		Assert.Equal(TypeSymbol.Float, binding.Value.DeclaredParameters[0].Type);
		var chain = Assert.IsType<CallExpressionSyntax>(context.GetConstructorDelegationCall(binding.Key));
		var selection = Assert.IsType<HirCallSelection>(context.GetCallSelection(chain));
		Assert.True(selection.IsValid());
		Assert.Equal(1, selection.WrittenArgumentCount);
		Assert.Equal(2, selection.Arguments.Length);
		Assert.Equal("7", selection.Arguments[1].Default!.Value);
		Assert.Equal(CallArgumentConversionKind.IntegerToFloating, selection.Arguments[0].Conversion!.Kind);
		Assert.Equal(TypeSymbol.Int.Identity, selection.Arguments[0].Conversion!.Source);
		Assert.Equal(TypeSymbol.Float.Identity, selection.Arguments[0].Conversion!.Target);

		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(parity, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, parity);
			var (runCode, _) = ExecuteBinary("DelegatingConstructorConstantConversionParity", "DefaultFunctionParameters");
			Assert.Equal(0, runCode);
		}

		foreach (var fixture in new[] { "DelegatingConstructorAmbiguousDefaultsFail", "DelegatingConstructorIncomparableConversionsFail" })
		{
			var file = $"DefaultFunctionParameters/{fixture}.cvl";
			var (exitCode, _, stderr) = RunCompiler(file);
			Assert.NotEqual(0, exitCode);
			Assert.Contains("CVL1303", stderr);
			var (negativeUnits, negative) = AnalyzeProject(file);
			Assert.True(negative.Diagnostics.HasErrors);
			Assert.Contains(negative.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL1303");
			var negativeUnit = Assert.Single(negativeUnits!, unit => Path.GetFileName(unit.Context.FilePath) == file.Split('/')[1]);
			var extension = Assert.Single(negativeUnit.Members.OfType<ExtensionDeclarationSyntax>(),
				declaration => declaration.ExtendedTypeName == "Point");
			var delegating = Assert.Single(extension.Constructors, constructor => constructor.HasConstructorInitializer);
			Assert.Null(negative.GetHirBody(delegating));
			Assert.IsType<HirUnavailableBody>(negative.GetHirBodyResult(delegating));
		}
	}

	[Fact]
	public void TryBetterConversionWithDefault()
	{
		const string file = "TryCatch/TryCatchPrefersBetterConversionOverFewerDefaults.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		var plan = Assert.IsType<HirTryPlan>(context.GetTryPlan(syntax));
		var step = Assert.Single(plan.Steps);
		Assert.Equal(context.EnumTypes["FirstError"].Identity, Assert.Single(plan.ErrorAlternatives));
		Assert.Equal(context.EnumTypes["FirstError"].Identity, step.Shape.Err.Payload);
		Assert.NotEqual(context.EnumTypes["SecondError"].Identity, step.Shape.Err.Payload);
		Assert.Equal(1, step.WrittenArgumentCount);
		Assert.Equal("5", Assert.Single(step.Defaults).Value);
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Single(body.Operations.OfType<HirTry>());
		Assert.Contains("HirTry", HirDump.Write(context.GetHirBodyResult(main)), StringComparison.Ordinal);

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, output) = ExecuteBinary("TryCatchPrefersBetterConversionOverFewerDefaults", "TryCatch");
			Assert.Equal(0, runCode);
			Assert.Equal("10", output.Replace("\r\n", "\n").Trim());
		}
	}

	[Fact]
	public void TrySequentialGenericStep()
	{
		const string file = "TryCatch/TryCatchSequentialGenericStep.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<TryStatementSyntax>());
		var plan = Assert.IsType<HirTryPlan>(context.GetTryPlan(syntax));
		Assert.Equal(2, plan.Steps.Length);
		Assert.Equal(TypeSymbol.Int.Identity, plan.Steps[0].Shape.Ok.Payload);
		Assert.Equal(plan.Steps[0].Shape.Ok.Payload, Assert.Single(plan.Steps[1].Selection.Arguments).ParameterType);
		var first = Assert.Single(context.VariableSymbols, pair => pair.Key.Name == "first");
		Assert.Equal(plan.Steps[0].Shape.Ok.Payload, first.Value.Type.Identity);
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(2, body.Operations.OfType<HirTryStep>().Count());
		Assert.Contains("Step", HirDump.Write(context.GetHirBodyResult(main)), StringComparison.Ordinal);

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, output) = ExecuteBinary("TryCatchSequentialGenericStep", "TryCatch");
			Assert.Equal(0, runCode);
			Assert.Equal("42", output.Replace("\r\n", "\n").Trim());
		}
	}

	[Fact]
	public void OptionalReceiverArgumentLaziness()
	{
		const string folder = "OptionalChaining/NoneSkipsArguments";
		const string file = "OptionalChaining/NoneSkipsArguments/NoneSkipsArguments.cvl";
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		var chains = body.Operations.OfType<HirOptionalChain>().ToArray();
		Assert.Equal(2, chains.Length);
		foreach (var chain in chains)
		{
			var argument = Assert.Single(chain.Arguments);
			var argumentCall = Assert.IsType<HirCall>(body.GetOperation(argument));
			Assert.StartsWith("SideEffect", argumentCall.Signature.DisplayName, StringComparison.Ordinal);
			Assert.True(chain.Receiver.Ordinal < argument.Ordinal);
		}

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(folder, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, folder);
			var (runCode, output) = ExecuteBinary("NoneSkipsArguments", folder);
			Assert.Equal(0, runCode);
			var lines = output.Replace("\r\n", "\n").Trim().Split('\n').Select(line => line.Trim()).ToArray();
			Assert.Equal(["ARG-EVALUATED", "some=6", "none=None"], lines);
		}
	}

	[Fact]
	public void ClosureCandidateProbe()
	{
		const string file = "DefaultFunctionParameters/ContextualLambdaCandidateIsolation.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var call = Assert.Single(context.ResolvedCalls.Keys.OfType<CallExpressionSyntax>(), candidate => candidate.FunctionName == "Apply");
		var selection = Assert.IsType<HirCallSelection>(context.GetCallSelection(call));
		Assert.True(selection.IsValid());
		Assert.DoesNotContain("<", selection.Signature.DisplayName, StringComparison.Ordinal);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, key => key.StartsWith("Apply<", StringComparison.Ordinal));
		var lambdaSyntax = Assert.Single(context.ResolvedLambdas.Keys);
		var binding = context.ResolvedLambdas[lambdaSyntax];
		Assert.Equal("Handler", binding.Delegate.Name);
		Assert.Empty(binding.CaptureSources);
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		var lambda = Assert.Single(body.Operations.OfType<HirLambda>());
		var apply = Assert.Single(body.Operations.OfType<HirCall>(), candidate =>
			candidate.Signature.DisplayName.StartsWith("Apply", StringComparison.Ordinal) && candidate.Arguments.Contains(lambda.Id));
		Assert.Equal(2, apply.Arguments.Length);
	}

	[Fact]
	public void SafeDelegateNominalTarget()
	{
		const string file = "Delegates/BoundDelegateCalls.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var delegateType = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("UnaryInt"));
		var creation = Assert.Single(body.Operations.OfType<HirFunctionDelegate>());
		Assert.Equal(delegateType.Identity, creation.Type);
		Assert.Equal(delegateType.ReturnType.Identity, creation.Target.ReturnType);
		Assert.Single(creation.Target.Parameters);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.Single(creation.Target.Parameters).Type);
		var invocation = Assert.Single(body.Operations.OfType<HirCall>(), call => call.Selection.IsDelegate);
		Assert.True(invocation.Selection.IsDelegate);
		Assert.Equal(delegateType.Identity, invocation.Signature.Callable);

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, _) = ExecuteBinary("BoundDelegateCalls", "Delegates");
			Assert.Equal(0, runCode);
		}

		var (negativeExitCode, _, negativeStderr) = RunCompiler("Delegates/NominalDelegateConversionFail.cvl");
		Assert.NotEqual(0, negativeExitCode);
		Assert.Contains("CVL1327", negativeStderr);
	}

	[Fact]
	public void ClosureCaptureSourceMatrix()
	{
		var (_, positive) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(positive.Diagnostics.HasErrors, string.Join(Environment.NewLine, positive.Diagnostics.Diagnostics));
		var cases = new (string Name, LambdaCaptureMode Mode, int Count)[]
		{
			("NoCapture", LambdaCaptureMode.Default, 0),
			("Snapshot", LambdaCaptureMode.Default, 1),
			("MovedScalar", LambdaCaptureMode.Move, 1),
			("Borrowed", LambdaCaptureMode.Ref, 1),
			("BlockBody", LambdaCaptureMode.Default, 1),
			("ContextualArgument", LambdaCaptureMode.Default, 1)
		};
		foreach (var (name, mode, count) in cases)
		{
			var declaration = Assert.Single(positive.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
			var body = Assert.IsType<HirBody>(positive.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			var lambda = Assert.Single(body.Operations.OfType<HirLambda>());
			Assert.True(HirVerifier.IsValid(lambda.Implementation));
			Assert.Equal(count, lambda.Captures.Length);
			Assert.Equal(count, lambda.Implementation.CaptureSlots.Length);
			Assert.All(lambda.Implementation.CaptureSlots, slot => Assert.Equal(mode, slot.Mode));
			if (count > 0)
			{
				var operand = body.GetOperation(Assert.Single(lambda.Captures));
				if (mode == LambdaCaptureMode.Ref)
				{
					Assert.False(Assert.IsType<HirBorrow>(operand).IsMutable);
				}
				else
				{
					Assert.IsType<HirLocalReference>(operand);
				}
			}
		}

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var file = "Delegates/BoundLambdaBodies.cvl";
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, _) = ExecuteBinary("BoundLambdaBodies", "Delegates");
			Assert.Equal(0, runCode);
		}

		var (_, refModes) = AnalyzeProject("Delegates/ClosureCaptureRefBindingModesFail.cvl");
		Assert.True(refModes.Diagnostics.HasErrors);
		Assert.Equal(3, refModes.Diagnostics.Diagnostics.Count(diagnostic =>
			diagnostic.Severity == Cvolo.Core.Diagnostics.DiagnosticSeverity.Error && diagnostic.Id == "CVL1310"));
		AssertFailure("Delegates/ClosureCaptureRefvarBindingFail.cvl", "CVL1310");
		AssertFailure("Delegates/ClosureCaptureDefaultMoveOnlyFail.cvl", "CVL1306");
		AssertFailure("Delegates/ClosureCaptureMutableSliceFail.cvl", "CVL1307");
		AssertFailure("Delegates/ClosureCaptureRefvarThisFieldFail.cvl", "CVL1323");
		AssertFailure("Delegates/RefvarLambdaModeFail.cvl", "CVL1311");
		AssertFailure("Delegates/RefvarThisBoundMethodReject.cvl", "CVL1322");

		const string receiverFile = "Delegates/ClosureReceiverFieldCapture.cvl";
		var (receiverUnits, receiverContext) = AnalyzeProject(receiverFile);
		Assert.False(receiverContext.Diagnostics.HasErrors, string.Join(Environment.NewLine, receiverContext.Diagnostics.Diagnostics));
		var receiverUnit = Assert.Single(receiverUnits!, unit => Path.GetFileName(unit.Context.FilePath) == "ClosureReceiverFieldCapture.cvl");
		var receiverExtension = Assert.Single(receiverUnit.Members.OfType<ExtensionDeclarationSyntax>(),
			declaration => declaration.ExtendedTypeName == "Counter");
		var capture = Assert.Single(receiverExtension.Methods, method => method.Name == "Capture");
		var captureBody = Assert.IsType<HirBody>(receiverContext.GetHirBody(capture));
		Assert.True(HirVerifier.IsValid(captureBody));
		var receiverLambda = Assert.Single(captureBody.Operations.OfType<HirLambda>());
		Assert.Single(receiverLambda.Implementation.CaptureSlots);
		Assert.Equal(LambdaCaptureMode.Default, receiverLambda.Implementation.CaptureSlots[0].Mode);
		Assert.NotEmpty(receiverUnits!);
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(receiverFile, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, receiverFile);
			var (runCode, _) = ExecuteBinary("ClosureReceiverFieldCapture", "Delegates");
			Assert.Equal(0, runCode);
		}
	}

	[Fact]
	public void ClosureNestedDelegateProvenance()
	{
		const string file = "Delegates/ClosureNestedDelegateCapture.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Run");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var lambdas = body.Operations.OfType<HirLambda>().ToArray();
		Assert.Equal(2, lambdas.Length);
		var innerType = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("Inner"));
		var outerType = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("Outer"));
		var innerLambda = Assert.Single(lambdas, lambda => lambda.Type.Equals(innerType.Identity));
		var outerLambda = Assert.Single(lambdas, lambda => lambda.Type.Equals(outerType.Identity));
		Assert.Equal(LambdaCaptureMode.Default, Assert.Single(innerLambda.Implementation.CaptureSlots).Mode);
		var capturedSlot = Assert.Single(outerLambda.Implementation.CaptureSlots);
		Assert.Equal(innerType.Identity, capturedSlot.Type);
		Assert.Equal(LambdaCaptureMode.Default, capturedSlot.Mode);
		var capturedValue = Assert.IsType<HirLocalReference>(body.GetOperation(Assert.Single(outerLambda.Captures)));
		Assert.Equal(innerType.Identity, capturedValue.Type);

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, output) = ExecuteBinary("ClosureNestedDelegateCapture", "Delegates");
			Assert.Equal(0, runCode);
			Assert.Equal("7", output.Replace("\r\n", "\n").Trim());
		}
	}

	[Fact]
	public void ClosureArgumentOwnerScope()
	{
		var (_, context) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "ContextualArgument");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var lambda = Assert.Single(body.Operations.OfType<HirLambda>());
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		Assert.Equal("Apply", call.Signature.DisplayName.Split('_')[0]);
		Assert.Contains(lambda.Id, call.Arguments);
		Assert.True(lambda.Id.Ordinal < call.Id.Ordinal);
		Assert.Equal(LambdaCaptureMode.Default, Assert.Single(lambda.Implementation.CaptureSlots).Mode);
		Assert.Equal(1, lambda.Implementation.Signature.Parameters.Length);
		var lambdaWritten = Assert.IsType<HirWrittenOrigin>(lambda.Origin);
		var callWritten = Assert.IsType<HirWrittenOrigin>(call.Origin);
		Assert.True(callWritten.Span.Start <= lambdaWritten.Span.Start && lambdaWritten.Span.End <= callWritten.Span.End);
		Assert.DoesNotContain(body.Operations.Take(call.Id.Ordinal), operation =>
			operation.GetType().Name.Contains("Cleanup", StringComparison.Ordinal)
			|| operation.GetType().Name.Contains("Defer", StringComparison.Ordinal));
	}

	[Fact]
	public void SafeDelegateUnsafeTarget()
	{
		AssertFailure("Delegates/StaticDelegateUnsafeGroup.cvl", "CVL1302");
		AssertFailure("Delegates/StaticDelegateUnknownGroup.cvl", "CVL1302");
		AssertFailure("UnsafeCAbi/SafeToNativeImplicitFail.cvl", "CVL1332");
		AssertFailure("UnsafeCAbi/NativeToSafeImplicitFail.cvl", "CVL1332");

		const string file = "Delegates/SafeDelegateUnsafeBodyTarget.cvl";
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, _) = ExecuteBinary("SafeDelegateUnsafeBodyTarget", "Delegates");
			Assert.Equal(0, runCode);
		}
	}

	[Fact]
	public void GeneratedThunkCompleteHir()
	{
		var (_, delegateContext) = AnalyzeProject("Delegates/BoundDelegateCalls.cvl");
		var delegateDeclaration = Assert.Single(delegateContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var delegateBody = Assert.IsType<HirBody>(delegateContext.GetHirBody(delegateDeclaration));
		Assert.True(HirVerifier.IsValid(delegateBody));
		var creation = Assert.Single(delegateBody.Operations.OfType<HirFunctionDelegate>());
		Assert.True(HirVerifier.IsValid(creation.Thunk));
		var forwarding = creation.Thunk.ForwardingThunk;
		Assert.NotNull(forwarding);
		Assert.Null(forwarding!.ContextReceiver);
		Assert.Equal(creation.Type, forwarding.DelegateType);
		Assert.Equal(creation.Target.Callable, forwarding.Target.Callable);
		Assert.Equal(creation.Target.Parameters.Length, creation.Thunk.Signature.Parameters.Length);
		Assert.True(HirOrigin.IsGeneratedFrom(creation.Thunk.Root.Origin, creation.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));
		Assert.DoesNotContain(creation.Thunk.Signature.Parameters, parameter => parameter.Type.Equals(creation.Type));

		var (_, methodContext) = AnalyzeProject("Delegates/BoundMethodHir.cvl");
		var methodDeclaration = Assert.Single(methodContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "FromLocal");
		var methodBody = Assert.IsType<HirBody>(methodContext.GetHirBody(methodDeclaration));
		Assert.True(HirVerifier.IsValid(methodBody));
		var bound = Assert.Single(methodBody.Operations.OfType<HirBoundMethodDelegate>());
		Assert.True(HirVerifier.IsValid(bound.Thunk));
		Assert.NotNull(bound.Thunk.ForwardingThunk!.ContextReceiver);
		Assert.Equal(bound.Target.Parameters.Length - 1, bound.Thunk.Signature.Parameters.Length);
		Assert.False(Assert.IsType<HirBorrow>(methodBody.GetOperation(bound.ReceiverBorrow)).IsMutable);
		Assert.True(HirOrigin.IsGeneratedFrom(bound.Thunk.Root.Origin, bound.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));
	}

	[Fact]
	public void DelegateParameterEscapingProjection()
	{
		AssertFailure("Delegates/GenericDelegateParameterEscape.cvl", "CVL1319");
		AssertFailure("Delegates/GenericDelegateParameterEscapeReadOnly.cvl", "CVL1319");
		AssertFailure("Delegates/DelegateParameterEscapingProjectionFail.cvl", "CVL1319");
		AssertFailure("Delegates/DelegateParameterReturnFail.cvl", "CVL1320");
		AssertFailure("Delegates/ClosureEnvironmentEscapeFail.cvl", "CVL1318");
		AssertFailure("Delegates/RefLambdaEnvironmentEscapeFail.cvl", "CVL1316");
		AssertFailure("Delegates/BoundReceiverEscapeFail.cvl", "CVL1321");

		var (_, context) = AnalyzeProject("Delegates/GenericDelegateParameterEscape.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		var install = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Install");
		Assert.Null(context.GetHirBody(install));
		Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(install));
	}

	[Fact]
	public void NoImplicitDelegateDefault()
	{
		AssertFailure("Delegates/NoImplicitDelegateDefaultFail.cvl", "CVL1324");

		const string file = "Delegates/OptionDelegateNoneFormation.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.NotEmpty(body.Operations.OfType<HirOptionalChain>());
		Assert.All(body.Operations.OfType<HirOptionValue>(), value => Assert.False(value.Type.Equals(TypeSymbol.Void.Identity)));

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, file);
			var (runCode, _) = ExecuteBinary("OptionDelegateNoneFormation", "Delegates");
			Assert.Equal(0, runCode);
		}
	}

	[Fact]
	public void SourceMappingRecovery()
	{
		var cases = new (string File, string Diagnostic)[]
		{
			("TryCatch/UncoveredErrorType.cvl", "CVL1057"),
			("TryCatch/LambdaMissingReturn.cvl", "CVL1058"),
			("OptionalChaining/PlainReceiverFail/PlainReceiverFail.cvl", "CVL4189")
		};
		foreach (var (file, diagnostic) in cases)
		{
			var (exitCode, _, stderr) = RunCompiler(file);
			Assert.NotEqual(0, exitCode);
			var (_, context) = AnalyzeProject(file);
			Assert.True(context.Diagnostics.HasErrors);
			var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
			Assert.Null(context.GetHirBody(main));
			var unavailable = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(main));
			Assert.Equal(HirUnavailableBodyKind.Recovery, unavailable.Kind);
			Assert.NotEmpty(unavailable.Diagnostics);
			Assert.DoesNotContain("\"operations\"", HirDump.Write(unavailable), StringComparison.Ordinal);
			Assert.True(stderr.Contains(diagnostic, StringComparison.Ordinal), stderr);
		}
	}

	[Fact]
	public void HirVerifierRejectsInvalidOperations()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var (_, foreignContext) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var foreignDeclaration = Assert.Single(foreignContext.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var foreignBody = Assert.IsType<HirBody>(foreignContext.GetHirBody(foreignDeclaration));
		var foreignCall = Assert.Single(foreignBody.Operations.OfType<HirCall>());

		var wrongType = ReplaceOperation(body, call with { Type = TypeSymbol.Bool.Identity });
		var wrongTarget = ReplaceOperation(body, call with
		{
			Selection = call.Selection with { IsDelegate = true }
		});
		var wrongConversion = ReplaceOperation(body, call with
		{
			Selection = call.Selection with
			{
				Arguments = call.Selection.Arguments.SetItem(0, call.Selection.Arguments[0] with
				{
					Conversion = call.Selection.Arguments[0].Conversion! with { Target = TypeSymbol.Bool.Identity }
				})
			}
		});
		var wrongBody = body with { SourceMap = [] };
		var wrongOrigin = ReplaceOperation(body, call with { Origin = foreignCall.Origin });
		var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
		var defaultOrigin = Assert.IsType<HirDefaultedOrigin>(omitted.Origin);
		var wrongDefaultOrigin = ReplaceOperation(body, omitted with
		{
			Origin = HirOrigin.Defaulted(defaultOrigin.ParameterOrigin, defaultOrigin.CallOrigin, defaultOrigin.ParameterOrdinal + 1)
		});

		var invalidBodies = new (string Name, HirBody Body)[]
		{
			("type", wrongType),
			("target", wrongTarget),
			("conversion", wrongConversion),
			("body", wrongBody),
			("origin", wrongOrigin),
			("default-origin", wrongDefaultOrigin)
		};
		foreach (var (name, invalid) in invalidBodies)
		{
			Assert.False(HirVerifier.TryValidate(invalid, inferBackingTransfers: false, out var failure), name);
			Assert.NotNull(failure);
			Assert.Contains("HIR verification failed", failure!.ToString(), StringComparison.Ordinal);
			Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(new HirConcreteBody(invalid)));
		}
		Assert.True(HirVerifier.IsValid(body));
	}

	private static HirBody ReplaceOperation(HirBody body, HirOperation operation)
	{
		return body with { Operations = body.Operations.SetItem(operation.Id.Ordinal, operation) };
	}

	private void AssertFailure(string file, string diagnosticId)
	{
		var (exitCode, _, stderr) = RunCompiler(file);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnosticId, stderr, StringComparison.Ordinal);
	}

	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		yield return node;
		foreach (var child in node.GetChildren())
		{
			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
