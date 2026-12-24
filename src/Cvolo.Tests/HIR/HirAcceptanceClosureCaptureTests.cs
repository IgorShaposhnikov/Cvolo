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

public sealed class HirAcceptanceClosureCaptureTests : HirAcceptanceScenarioTestBase
{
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

}

