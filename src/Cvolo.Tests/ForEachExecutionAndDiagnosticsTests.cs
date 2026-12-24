using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ForEachExecutionAndDiagnosticsTests : CompilerTestBase
{
	/// <summary>
	/// The shared executable expansion uses the already selected array
	/// iteration and registers new index-loop operations. Source and
	/// export membership follow the new unit, while external units keep
	/// their identity and original registrations.
	/// </summary>
	[Fact]
	public void SharedExecutableExpansionPreservesBindingAndMembership()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var context = new CompilationContext("int Calculate() { int[3] values = { 1, 2, 3 }; var int sum = 0; foreach (val item in values) { sum = sum + item; } return sum; }", "iteration.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
		binder.Context.FileContexts.Add(unit, context);
		var externalContext = new CompilationContext("int External() { return 1; }", "external.cvl");
		var external = Assert.IsType<CompilationUnitSyntax>(parser.Parse(externalContext));
		binder.Context.ExternalPackageUnits.Add(external);
		binder.Context.FileContexts.Add(external, externalContext);
		var prepared = binder.PrepareExecutableSources([unit, external], parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));

		var original = prepared[0];
		Assert.Single(Descendants(original).OfType<ForEachStatementSyntax>());
		Assert.Same(external, prepared[1]);
		var tracked = new HashSet<CompilationUnitSyntax> { original };
		binder.Context.PackageTemplateUnits.Add(original);

		var lowered = binder.LowerExecutableSources([original, external], tracked);
		var expanded = lowered[0];
		Assert.NotSame(original, expanded);
		Assert.Empty(Descendants(expanded).OfType<ForEachStatementSyntax>());
		var loop = Assert.Single(Descendants(expanded).OfType<ForStatementSyntax>());
		Assert.True(binder.Context.ResolvedBinaryExpressions.ContainsKey(Assert.IsType<BinaryExpressionSyntax>(loop.Condition)));
		Assert.True(binder.Context.ResolvedBinaryExpressions.ContainsKey(Assert.IsType<BinaryExpressionSyntax>(loop.Increment)));
		Assert.Same(context, binder.Context.FileContexts[expanded]);
		Assert.Same(context, binder.Context.FileContexts[original]);
		Assert.Same(expanded, Assert.Single(tracked));
		Assert.Same(expanded, Assert.Single(binder.Context.PackageTemplateUnits));
		Assert.Same(external, lowered[1]);
		Assert.Same(externalContext, binder.Context.FileContexts[external]);

		var executable = binder.PrepareEmission(lowered);
		Assert.Same(binder.Context, executable.Context);
		Assert.Equal(lowered, executable.Units.ToArray());
		Assert.Empty(executable.HeapCleanupPlans);
		var importedSignature = Assert.Single(executable.Signatures, signature => signature.Unit == external);
		Assert.True(importedSignature.IsExternalDeclaration);
		Assert.DoesNotContain(executable.Functions, body => body.Unit == external);
		executable.ValidateForEmission();
		Assert.Throws<InvalidOperationException>(() => binder.PrepareEmission([original, external]));
		Assert.Throws<InvalidOperationException>(() => binder.PrepareEmission([external, expanded]));
		Assert.Throws<InvalidOperationException>(() => new Binder().PrepareEmission(lowered));
		lowered.Clear();
		Assert.Equal(2, executable.Units.Length);
		binder.Context.FileContexts.Remove(expanded);
		Assert.Throws<InvalidOperationException>(executable.ValidateForEmission);

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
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


	/// <summary>
	/// The check client and the actual executable build both traverse
	/// generated index-loop preparation and managed cleanup selection.
	/// The CLI still performs artifact-specific checks only for builds.
	/// </summary>
	[Theory]
	[InlineData("ForEach/ArrayBasic.cvl")]
	[InlineData("Memory/BoundHeapLoops.cvl")]
	[InlineData("Memory/VerifiedIndexedForeachCleanup.cvl")]
	public void CheckAndBuildShareExecutablePreparation(string file)
	{
		var (checkCode, checkOutput, checkErrors) = RunCompilerCheck(file);
		AssertCompilationSucceeded(checkCode, checkOutput, checkErrors, file);
		var (buildCode, buildOutput, buildErrors) = RunCompiler(file);
		AssertCompilationSucceeded(buildCode, buildOutput, buildErrors, file);
	}


	/// <summary>
	/// Owning iteration cleans the hidden iterator on normal and
	/// nonlocal exits at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwnedEnumeratorLifetime(string optimization)
	{
		const string name = "BoundOwnedEnumerator";
		var file = $"ForEach/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "ForEach");
		Assert.Equal(0, runCode);
		Assert.Equal(string.Empty, output);
	}


	[Theory]
	[InlineData("RefVarExplicitTypeFail", "cannot be combined with an explicit item type")]
	[InlineData("ImmutableBorrowCallFail", "mutating method calls are not allowed")]
	[InlineData("ImmutableBorrowAssignFail", "structural mutation is not allowed")]
	public void ForEachMessageOnlyRejections(string caseName, string expectedMessage)
	{
		// These cases emit an error without a stable diagnostic id: the parser-level
		// refvar+explicit-type rejection and the Section 4.D immutable borrow contract
		// (the spec deliberately assigns no id). Assert the message only.
		var (exitCode, _, stderr) = RunCompiler($"ForEach/{caseName}.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains(expectedMessage, stderr);
	}
}

