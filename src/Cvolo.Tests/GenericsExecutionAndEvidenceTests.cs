using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class GenericsExecutionAndEvidenceTests : CompilerTestBase
{
	[Theory]
	[InlineData("GenericStruct", "First: 42, Second: 3.140000")]
	[InlineData("GenericFunction", "X: 200, Y: 100")]
	[InlineData("GenericComplex", "X: 20, Y: 10")]
	[InlineData("GenericExtension", "First: 7, Second: 2.5")]
	[InlineData("GenericConstructor", "X: 30, Y: 40")]
	[InlineData("GenericExtensionComplex", "[Pair] First is active, Second is active\np1: 42, 3.140000\n[Pair] First is active, Second is active\np2: C, 1")]
	[InlineData("GenericConstructorComplex", "Id: 101\nValue: 99.9")]
	[InlineData("DefaultGenericParamsExtension", "b0: 10\nb1: 20\nb2: 30\nb3: 40")]
	[InlineData("ConstructorChaining", "First=5, Second=0")]
	[InlineData("ConstructorChainingGeneric", "b0: 10\nb1: 20\nb2: 30\nb3: 40")]
	public void Generics_Execution(string caseName, string expected)
	{
		var fileName = $"Generics/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Generics");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The first argument must not be rewritten by the second parameter's substitution.
	/// Verify both the aggregate member and the specialized callable's nested parameter.
	/// </summary>
	[Fact]
	public void GenericSubstitution_PreservesNominalArgumentIdentity()
	{
		var (_, context) = AnalyzeProject("Generics/GenericSubstitutionIdentity.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var nominal = context.StructTypes["U"];
		var pair = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<U, int>"));
		Assert.Same(nominal, pair.FindField("First")!.Type);
		Assert.Same(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, pair.FindField("Second")!.Type);
		var function = Assert.Single(context.MonomorphizedFunctions.Values.Where(symbol => symbol.Name.StartsWith("Read<", StringComparison.Ordinal)));
		var reference = Assert.IsType<PointerTypeSymbol>(Assert.Single(function.Parameters).Type);
		Assert.Same(pair, reference.ReferencedType);
	}


	/// <summary>
	/// An ordinary overload's default cannot make an explicit generic call applicable.
	/// Rejection precedes the demand for the generic body.
	/// </summary>
	[Fact]
	public void ExplicitGenericCandidateCannotBorrowOrdinaryDefaults()
	{
		var (_, context) = AnalyzeProject("Generics/ExplicitCandidateMissingArgumentFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == DiagnosticIds.FunctionExpectsArgumentsButReceived);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Read<", StringComparison.Ordinal));
	}


	/// <summary>
	/// A constrained constructed parameter binds selected witnesses to the concrete
	/// nested subject on the parameter symbol and preserves them in HIR receiver evidence.
	/// </summary>
	[Fact]
	public void NestedConstraintParameterEvidenceBindsConstructedSubjectAndHir()
	{
		var (_, context) = AnalyzeProject("Generics/NestedParameterForwardEvidence.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.MonomorphizedFunctions.Values, symbol => symbol.Name.StartsWith("ReadBox<Counter>", StringComparison.Ordinal));
		var parameter = Assert.Single(function.Parameters);
		var boxType = Assert.IsType<StructTypeSymbol>(parameter.Type);
		Assert.Equal(context.ResolveType("Box<Counter>")!.Identity, boxType.Identity);
		var proof = Assert.Single(parameter.ProtocolProofs);
		var expectedSubject = context.StructTypes["Counter"];
		Assert.Equal(expectedSubject.Identity, proof.Subject);
		var witness = Assert.Single(parameter.ProtocolWitnesses);
		Assert.Equal("Read", witness.Member);
		Assert.StartsWith("Counter.Read", witness.Implementation.Name, StringComparison.Ordinal);
		var declaration = Assert.Single(context.MonomorphizedFunctionDecls,
			candidate => ReferenceEquals(context.GetGeneratedFunctionSymbol(candidate), function));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(boxType.Identity, Assert.Single(body.Signature.Parameters).Type);
	}


	/// <summary>
	/// A dependent generic capture defers, while substitution with a mutable
	/// slice-bearing value rejects the capture; a readonly aggregate remains valid.
	/// </summary>
	[Fact]
	public void GenericCaptureCapability()
	{
		var (_, positive) = AnalyzeProject("Generics/GenericCaptureCapability.cvl");
		Assert.False(positive.Diagnostics.HasErrors, string.Join(Environment.NewLine, positive.Diagnostics.Diagnostics));

		var (exitCode, _, stderr) = RunCompiler("Generics/GenericCaptureCapabilityFail.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1307", stderr);
	}
}

