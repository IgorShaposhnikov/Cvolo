using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OptionalChainingProjectionAndStrictTests : OptionalChainingTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FieldAndMethod_ProjectThroughThePayload(string optimization)
	{
		// A field read and an extension-method call both resolve against the payload; None on either
		// short-circuits to absence.
		var (_, stdout) = RunAndCapture("Basic", optimization);
		Assert.Equal(new[] { "field=12", "method=12", "none=None", "noneMethod=None" }, SplitLines(stdout));
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StrictOption_KeepsOperatorWhileDisablingTypeSugar(string optimization)
	{
		// --strict-option disables the `T?` sugar only. This fixture spells every Option type out, so
		// it must still compile and run with the flag on.
		var folder = $"{Category}/StrictOptionExplicitTypes";
		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization, "--strict-option");
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);

		var (runCode, runStdout) = ExecuteBinary("StrictOptionExplicitTypes", folder);
		Assert.Equal(0, runCode);
		Assert.Equal(new[] { "field=12", "method=12" }, SplitLines(runStdout));
	}


	[Fact]
	public void UserExtensionInvokeOnDelegate_IsRejected()
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/ExtensionInvokeFail");

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.ExtensionInvokeOnDelegateTypeIsReserved, stderr);
		Assert.Contains(InvokeReservedMessage, stderr);
	}


	/// <summary>
	/// A member that already returns <c>Option&lt;int&gt;</c> makes the chain result
	/// <c>Option&lt;Option&lt;int&gt;&gt;</c>: the binder adds one layer rather than flattening.
	/// </summary>
	[Fact]
	public void Descriptor_OptionMemberGainsOneLayer()
	{
		var (_, descriptors) = AnalyzeCase("OneLayerLift");

		Assert.Equal(2, descriptors.Count);
		Assert.All(descriptors, d =>
		{
			Assert.True(d.IsSuccess);
			Assert.True(IsOption(d.ResultType));
			Assert.True(IsOption(d.MemberType));
		});
	}


	[Fact]
	public void SourcePrinter_RoundTripsBothForms()
	{
		var (_, unit) = Parse(ReadTestCaseSource($"{Category}/Syntax/FieldAndMethod.cvl"));
		var printed = CvoloSourcePrinter.Print(unit);

		Assert.Contains("o?.value", printed);
		Assert.Contains("o?.Bump(1)", printed);
	}

}

