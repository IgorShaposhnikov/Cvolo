using Cvolo.Analysis;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Verifies the 0.0.21 specialization boundary through actual binding and LLVM emission.
/// A qualified call must retain the selected declaration rather than resolving its short
/// name again, and a transparent alias must not create a second concrete specialization.
/// </summary>
public sealed class CallableSpecializationIdentityTests : CompilerTestBase
{
	private const string Folder = "Generics/QualifiedSpecializationIdentity";
	private const string CaseName = "QualifiedSpecializationIdentity";

	[Fact]
	public void QualifiedDefinitionsAndAliasesPreserveSelectedSpecialization()
	{
		var (_, context) = AnalyzeProject(Folder);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var first = context.MonomorphizedFunctions["Alpha.Read<int>"];
		var second = context.MonomorphizedFunctions["Beta.Read<int>"];

		Assert.NotSame(first, second);
		Assert.Equal("Alpha", first.DeclaringUnit!.NamespaceDeclaration!.Name);
		Assert.Equal("Beta", second.DeclaringUnit!.NamespaceDeclaration!.Name);
		Assert.Equal(2, context.MonomorphizedFunctions.Keys.Count(name => name.StartsWith("Alpha.Read<", StringComparison.Ordinal) || name.StartsWith("Beta.Read<", StringComparison.Ordinal)));
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates[first.Name]);
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates[second.Name]);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void QualifiedSpecializationsExecuteSelectedBodies(string optimization)
	{
		var (exitCode, stdout, stderr) = RunCompiler(Folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, Folder);

		var (runCode, output) = ExecuteBinary(CaseName, Folder);
		Assert.Equal(0, runCode);
		Assert.Equal("11:22:22", output.Trim());
	}

	/// <summary>
	/// Repeated concrete calls demand the readiness of the same specialization,
	/// including recursive provisional state, through the revision-local ledger.
	/// </summary>
	[Fact]
	public void SpecializationCacheHitsObserveCurrentReadiness()
	{
		var (_, context) = AnalyzeProject(Folder);
		var template = context.GenericFunctionTemplates["Alpha.Read"];
		var key = context.GetFunctionSpecializationKey(template, [Cvolo.Analysis.Symbols.Base.TypeSymbol.Int]);
		var symbol = context.MonomorphizedFunctions["Alpha.Read<int>"];
		using var capture = context.SemanticQueries.BeginReadCapture();
		Assert.True(context.TryGetFunctionSpecialization(key, symbol.Name, template, out var selected));
		Assert.Same(symbol, selected);
		var reads = capture.Complete();
		Assert.Contains(reads, read => read.Key is Cvolo.Analysis.Queries.QueryRequest { Name: "specialization.state" });
	}

	/// <summary>
	/// Template lookup observes both the absence of a definition and replacement
	/// by a distinct declaration under the same spelling.
	/// </summary>
	[Fact]
	public void TemplateLookupTracksRemovalAndReplacement()
	{
		var (_, context) = AnalyzeProject(Folder);
		const string name = "Alpha.Read";
		var kind = BindingContext.CallableTemplateKind.Generic;
		var original = context.GenericFunctionTemplates[name];
		Assert.Equal(name, context.ResolveCallableTemplate(name, kind));
		var before = context.SemanticQueries.GetFamilyStatistics("lookup.callable.template");
		context.GenericFunctionTemplates.Remove(name);
		Assert.Null(context.ResolveCallableTemplate(name, kind));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("lookup.callable.template").Computations > before.Computations);

		context.GenericFunctionTemplates[name] = context.GenericFunctionTemplates["Beta.Read"];
		Assert.Equal(name, context.ResolveCallableTemplate(name, kind));
		var replaced = context.SemanticQueries.GetFamilyStatistics("lookup.callable.template");
		context.GenericFunctionTemplates[name] = original;
		Assert.Equal(name, context.ResolveCallableTemplate(name, kind));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("lookup.callable.template").Computations > replaced.Computations);
	}
}
