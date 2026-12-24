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

public sealed class HirAcceptanceConstructorAndVerifierTests : HirAcceptanceScenarioTestBase
{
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

}

