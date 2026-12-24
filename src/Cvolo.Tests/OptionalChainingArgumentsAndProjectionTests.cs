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

public sealed class OptionalChainingArgumentsAndProjectionTests : OptionalChainingTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Arguments_AreCheckedAlwaysButEvaluatedOnlyOnSome(string optimization)
	{
		// The argument has a visible side effect. It runs once (the Some path) and never for None,
		// even though it is semantically checked for both.
		var (_, stdout) = RunAndCapture("NoneSkipsArguments", optimization);
		var lines = SplitLines(stdout);
		Assert.Equal(new[] { "ARG-EVALUATED", "some=6", "none=None" }, lines);
		Assert.Single(lines.Where(l => l == "ARG-EVALUATED"));
	}


	/// <summary>
	/// Value and void delegates both skip all arguments on None and
	/// invoke the selected callable once on Some.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OptionalDelegateArgumentsRemainLazy(string optimization)
	{
		var (_, stdout) = RunAndCapture("BoundDelegateChain", optimization);
		Assert.Equal(new[] { "1", "2", "3", "0", "3", "4", "7" }, SplitLines(stdout));
	}


	/// <summary>
	/// Every chain in the basic fixture binds successfully, and each result is an <c>Option</c> of the
	/// bare member type - a field and an extension method, each on Some and None.
	/// </summary>
	[Fact]
	public void Descriptor_SuccessfulChainsLiftIntoSingleOption()
	{
		var (_, descriptors) = AnalyzeCase("Basic");

		Assert.Equal(4, descriptors.Count);
		Assert.All(descriptors, d =>
		{
			Assert.True(d.IsSuccess);
			Assert.True(IsOption(d.ResultType));
			Assert.Equal("Option<int>", d.ResultType!.Name);
			Assert.False(d.UsesNpoRepresentation);
		});

		Assert.Equal(OptionalChainMemberKind.Field, descriptors[0].MemberKind);
		Assert.Equal(OptionalChainMemberKind.Method, descriptors[1].MemberKind);
		Assert.Equal("id", descriptors[0].Syntax.MemberName);
		Assert.Equal("GetId", descriptors[1].Syntax.MemberName);
		Assert.NotNull(descriptors[1].Method);
	}


	/// <summary>
	/// The parser produces a field form for <c>x?.field</c> and a call form for <c>x?.M()</c> and
	/// <c>x?.M(a, b)</c>; a zero-argument call is still a call, not a field read.
	/// </summary>
	[Fact]
	public void Parser_DistinguishesFieldAndInvocationForms()
	{
		var field = ParseFirstOptionalChain(ReadTestCaseSource($"{Category}/Syntax/Field.cvl"));
		Assert.NotNull(field);
		Assert.Equal("value", field!.MemberName);
		Assert.False(field.IsInvocation);
		Assert.Null(field.Arguments);

		var empty = ParseFirstOptionalChain(ReadTestCaseSource($"{Category}/Syntax/EmptyInvocation.cvl"));
		Assert.NotNull(empty);
		Assert.True(empty!.IsInvocation);
		Assert.Empty(empty.Arguments!);

		var withArgs = ParseFirstOptionalChain(ReadTestCaseSource($"{Category}/Syntax/InvocationArgs.cvl"));
		Assert.NotNull(withArgs);
		Assert.True(withArgs!.IsInvocation);
		Assert.Equal(2, withArgs.Arguments!.Count);
	}

}

