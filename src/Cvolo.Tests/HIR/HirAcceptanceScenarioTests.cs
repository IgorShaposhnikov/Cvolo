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
public abstract class HirAcceptanceScenarioTestBase : CompilerTestBase
{
	internal static HirBody ReplaceOperation(HirBody body, HirOperation operation)
	{
		return body with { Operations = body.Operations.SetItem(operation.Id.Ordinal, operation) };
	}

	protected void AssertFailure(string file, string diagnosticId)
	{
		var (exitCode, _, stderr) = RunCompiler(file);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnosticId, stderr, StringComparison.Ordinal);
	}

	protected static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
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


public sealed class HirAcceptanceScenarioTests : HirAcceptanceScenarioTestBase
{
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

}
