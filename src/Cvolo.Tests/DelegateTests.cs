using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DelegateTests : CompilerTestBase
{
	private const string Category = "Delegates";

	[Theory]
	[InlineData("DelegatesBasic.cvl")]
	public void Parser_Delegates_Should_Parse(string caseName)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(DelegateTests).Assembly.Location)!;
		var fullPath = Path.Combine(assemblyDir, "TestCases", $"{Category}/{caseName}");

		var project = CompilationProject.Load(fullPath);
		var parser = new AntlrSyntaxParser();

		foreach (var file in project.SourceFiles)
		{
			var sourceCode = File.ReadAllText(file);
			var context = new CompilationContext(sourceCode, file);
			var ast = parser.Parse(context);

			Assert.NotNull(ast);
			Assert.False(parser.Diagnostics.HasErrors, $"Expected parser to successfully parse '{caseName}'.");
		}
	}

	[Theory]
	[InlineData("DelegatesBasic", "11\n105\n17\n-8\n6\n")]
	public void Delegates_BasicFlow(string caseName, string expected)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Safe aggregate arguments and results use the existing thunk ABI
	/// at either optimization level.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void AggregateDelegatesExecute(string optimization)
	{
		const string name = "BoundAggregateDelegates";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("7\n5\n1", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Generated function, bound-method and lambda contexts retain their
	/// selected values and borrows in the production calling convention.
	/// </summary>
	[Theory]
	[InlineData("BoundDelegateCalls", "-O0")]
	[InlineData("BoundDelegateCalls", "-O3")]
	[InlineData("BoundMethodHir", "-O0")]
	[InlineData("BoundMethodHir", "-O3")]
	[InlineData("BoundLambdaBodies", "-O0")]
	[InlineData("BoundLambdaBodies", "-O3")]
	[InlineData("BoundLambdaCaptureIdentity", "-O0")]
	[InlineData("BoundLambdaCaptureIdentity", "-O3")]
	public void KnownCallbackContextsExecute(string name, string optimization)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
	}

	// A bound-method delegate stores a context pointer to its receiver, which would need an
	// exclusive mutable borrow-lock for the delegate's whole live range. That contract is not
	// defined yet, so conversion must fail with CVL1322 whenever the selected method's effective
	// receiver is mutable. Add cases here when the receiver-contract rules change.
	[Theory]
	[InlineData("RefvarThisBoundMethodReject")]
	[InlineData("AutoInferredMutatingBoundMethodReject")]
	public void BoundMethodWithMutableReceiver_IsRejected(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL1322", stderr);
	}

	// Negative control: the mutable-receiver rejection must not over-reach and break
	// non-mutating bound-method delegates (here a read-only `ref this` receiver).
	[Theory]
	[InlineData("ReadOnlyRefBoundMethod", "42")]
	public void ReadOnlyReceiverBoundMethod_StillCompilesAndRuns(string caseName, string expected)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Global function-group initializers retain the selected overload and
	/// are encoded as a nonnull static thunk, at either optimization level.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StaticDelegateRelocationInvokesSelectedFunction(string optimization)
	{
		const string caseName = "StaticDelegateRelocation";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Invalid static groups fail during semantic binding, never with a null
	/// initializer or a missing LLVM function declaration.
	/// </summary>
	[Theory]
	[InlineData("StaticDelegateUnknownGroup")]
	[InlineData("StaticDelegateUnsafeGroup")]
	public void InvalidStaticDelegateRelocationIsRejected(string caseName)
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/{caseName}.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL1302", stderr);
	}

	/// <summary>
	/// Scalar and scalar-aggregate return shapes satisfy the provenance-independent
	/// delegate return rule.
	/// </summary>
	[Fact]
	public void ProvenanceFreeDelegateReturnsAreAccepted()
	{
		var fileName = $"{Category}/DelegateReturnProvenanceFreeAccepted.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
	}

	/// <summary>
	/// Provenance-bearing delegate returns fail at declaration or instantiation,
	/// with the specific rejection stage reflected by the diagnostic.
	/// </summary>
	[Theory]
	[InlineData("DelegateReturnSliceRejected", "CVL1329")]
	[InlineData("DelegateReturnReferenceRejected", "CVL1328")]
	[InlineData("DelegateReturnNestedDelegateRejected", "CVL1330")]
	[InlineData("DelegateGenericReturnSubstitutionRejected", "CVL1331")]
	public void ProvenanceBearingDelegateReturnsAreRejected(string caseName, string diagnosticId)
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/{caseName}.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnosticId, stderr);
	}

	/// <summary>
	/// Generic delegate return validation stays valid for dependent scalar
	/// definitions, then rejects provenance-bearing slice and wrapper substitutions.
	/// </summary>
	[Fact]
	public void GenericDelegateReturnValidation()
	{
		const string validFile = $"{Category}/GenericDelegateReturnValidation.cvl";
		var (validExit, validOut, validErr) = RunCompiler(validFile);
		AssertCompilationSucceeded(validExit, validOut, validErr, validFile);

		foreach (var caseName in new[] { "DelegateGenericReturnSubstitutionRejected", "GenericDelegateReturnWrapperRejected" })
		{
			var (exitCode, _, stderr) = RunCompiler($"{Category}/{caseName}.cvl");
			Assert.Equal(1, exitCode);
			Assert.Contains("CVL1331", stderr);
		}
	}

	/// <summary>
	/// Two distinct generic delegate declarations retain distinct nominal identities
	/// after construction to the same signature.
	/// </summary>
	[Fact]
	public void NominalGenericDelegate()
	{
		const string file = $"{Category}/NominalGenericDelegate.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var first = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("First<int>"));
		var second = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("Second<int>"));
		Assert.NotEqual(first.Identity, second.Identity);
		Assert.NotEqual(first.Identity.ConstructedDefinition, second.Identity.ConstructedDefinition);
		Assert.Equal(first.ReturnType.Identity, second.ReturnType.Identity);
		Assert.Equal(Assert.Single(first.Parameters).Type.Identity, Assert.Single(second.Parameters).Type.Identity);

		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
	}
}
