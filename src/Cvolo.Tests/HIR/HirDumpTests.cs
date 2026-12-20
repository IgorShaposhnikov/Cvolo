using Cvolo.Analysis.HIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// The shared deterministic HIR inspection validates developer observation of
/// actual bound bodies without timings, process hashes or backend references.
/// </summary>
public sealed class HirDumpTests : CompilerTestBase
{
	[Theory]
	[InlineData("Finally/BoundResultCleanupOnExit.cvl", "Compute")]
	[InlineData("NPO/NpoIsPattern.cvl", "main")]
	[InlineData("OptionalChaining/BoundChain/BoundChain.cvl", "main")]
	public void DumpIsDeterministicAcrossIndependentAnalyses(string file, string function)
	{
		var first = DumpConcrete(file, function);
		var second = DumpConcrete(file, function);
		Assert.Equal(first, second);
		Assert.Contains("HIR body ", first, StringComparison.Ordinal);
		Assert.Contains("origin(", first, StringComparison.Ordinal);
		Assert.Contains("operations [", first, StringComparison.Ordinal);
		Assert.DoesNotContain("rev=", first, StringComparison.Ordinal);
	}

	[Fact]
	public void RecoveryDumpRetainsDiagnosticsWithoutExecutableOperations()
	{
		var (_, context) = AnalyzeProject("Generics/BoundRecoveryBodies.cvl");
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "InvalidBoundBody");
		var result = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declaration));
		var dump = HirDump.Write(result);
		Assert.StartsWith("HIR unavailable kind=Recovery", dump, StringComparison.Ordinal);
		Assert.Contains("  diagnostic ", dump, StringComparison.Ordinal);
		Assert.DoesNotContain("HIR body", dump, StringComparison.Ordinal);
		Assert.DoesNotContain("operations [", dump, StringComparison.Ordinal);
	}

	[Fact]
	public void AnalysisAssemblyHasNoBackendDependency()
	{
		var references = typeof(HirDump).Assembly.GetReferencedAssemblies();
		Assert.DoesNotContain(references, reference =>
			reference.Name is not null && reference.Name.Contains("LLVM", StringComparison.OrdinalIgnoreCase));
	}

	private string DumpConcrete(string file, string function)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var concrete = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		Assert.True(HirVerifier.IsValid(concrete.Body));
		return HirDump.Write(concrete);
	}
}
