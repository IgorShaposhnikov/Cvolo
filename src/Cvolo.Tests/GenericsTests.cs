using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class GenericsTests : CompilerTestBase
{
	[Theory]
	[InlineData("GenericStruct.cvl")]
	[InlineData("GenericFunction.cvl")]
	[InlineData("GenericComplex.cvl")]
	[InlineData("GenericExtension.cvl")]
	[InlineData("GenericConstructor.cvl")]
	[InlineData("GenericExtensionComplex.cvl")]
	[InlineData("GenericConstructorComplex.cvl")]
	[InlineData("DefaultGenericParams.cvl")]
	[InlineData("DefaultOperator.cvl")]
	[InlineData("DefaultGenericParamsExtension.cvl")]
	[InlineData("ConstructorChaining.cvl")]
	[InlineData("ConstructorChainingGeneric.cvl")]
	public void Parser_Generics_Should_Parse(string caseName)
	{
		var assemblyDir = Path.GetDirectoryName(typeof(GenericsTests).Assembly.Location)!;
		var fullPath = Path.Combine(assemblyDir, "TestCases", $"Generics/{caseName}");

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


	/// <summary>
	/// Explicit and defaulted trailing generic arguments share the same specialization.
	/// </summary>
	[Fact]
	public void FunctionGenericDefaults_ProduceOneCanonicalSpecialization()
	{
		var (_, context) = AnalyzeProject("Generics/FunctionGenericDefaultCall.cvl");
		var identityKeys = context.MonomorphizedFunctions.Keys.Where(k => k.StartsWith("Identity<")).ToList();

		Assert.Single(identityKeys);
		Assert.Contains("MallocAllocator", identityKeys[0]);
		Assert.Equal(Cvolo.Analysis.MonomorphizationState.Ready, context.MonomorphizationStates[identityKeys[0]]);
	}


	[Fact]
	public void AnalyzeProject_DefaultOperator_ResolvesTrivialCopyType()
	{
		var (asts, context) = AnalyzeProject("Generics/DefaultOperator.cvl");

		var diagnostics = context.Diagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
		var defaultErrors = diagnostics.Where(d => d.Message.Contains("must be a Trivial Copy Type") && d.Message.Contains("default")).ToList();
		Assert.Empty(defaultErrors);
	}


	/// <summary>
	/// An inferred generic signature competes with an ordinary overload before a body
	/// is demanded. Only the selected generic instance enters the specialization cache.
	/// </summary>
	[Fact]
	public void GenericCandidateRankingDemandsOnlySelectedBody()
	{
		var (_, context) = AnalyzeProject("Generics/EffectiveCandidateRanking.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name == "Read<int>"));
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Skip<", StringComparison.Ordinal));
	}

}
