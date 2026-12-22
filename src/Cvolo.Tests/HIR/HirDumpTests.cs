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
	public void DumpRendersTypedOriginChainsDeterministically()
	{
		var generated = DumpConcrete("Delegates/BoundDelegateCalls.cvl", "Calculate");
		Assert.Equal(generated, DumpConcrete("Delegates/BoundDelegateCalls.cvl", "Calculate"));
		Assert.Contains("generated=ForwardingThunk/ForwardingAdapter", generated, StringComparison.Ordinal);
		Assert.Contains("trigger=origin(", generated, StringComparison.Ordinal);

		var defaulted = DumpConcrete("DefaultFunctionParameters/ScalarBoundBody.cvl", "Calculate");
		Assert.Equal(defaulted, DumpConcrete("DefaultFunctionParameters/ScalarBoundBody.cvl", "Calculate"));
		Assert.Contains("default=1", defaulted, StringComparison.Ordinal);
		Assert.Contains("parameter=origin(", defaulted, StringComparison.Ordinal);
		Assert.Contains("call=origin(", defaulted, StringComparison.Ordinal);

		var instantiated = DumpSpecialized("Generics/BoundGenericBodies.cvl", "Calculate");
		Assert.Equal(instantiated, DumpSpecialized("Generics/BoundGenericBodies.cvl", "Calculate"));
		Assert.Contains("instantiated=", instantiated, StringComparison.Ordinal);
		Assert.Contains("definition=origin(", instantiated, StringComparison.Ordinal);
		Assert.Contains("demand=origin(", instantiated, StringComparison.Ordinal);
		Assert.DoesNotContain("rev=", generated + defaulted + instantiated, StringComparison.Ordinal);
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

	private string DumpSpecialized(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var caller = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var call = caller.Operations.OfType<HirCall>().First();
		var generated = Assert.Single(context.MonomorphizedFunctionDecls, candidate =>
			context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(candidate))
				.Equals(call.Signature.Callable));
		var specialized = Assert.IsType<HirBody>(context.GetHirBody(generated));
		Assert.True(HirVerifier.IsValid(specialized));
		return HirDump.Write(new HirConcreteBody(specialized));
	}
}
