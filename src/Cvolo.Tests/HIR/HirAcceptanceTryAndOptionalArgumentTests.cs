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

public sealed class HirAcceptanceTryAndOptionalArgumentTests : HirAcceptanceScenarioTestBase
{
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

}

