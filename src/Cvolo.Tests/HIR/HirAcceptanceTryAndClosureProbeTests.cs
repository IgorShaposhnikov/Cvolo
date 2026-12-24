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

public sealed class HirAcceptanceTryAndClosureProbeTests : HirAcceptanceScenarioTestBase
{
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

}

