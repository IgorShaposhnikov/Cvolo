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

public sealed class HirAcceptanceArgumentsAndSourceMapTests : HirAcceptanceScenarioTestBase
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

}

