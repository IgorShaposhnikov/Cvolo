using Cvolo.Tests.Core;

namespace Cvolo.Tests;

/// <summary>
/// Verifies Option and Result contract corners: same-type Result alternatives, current void-success
/// support, nested options, reference options, resource ownership queries, and predicate proof boundaries.
/// </summary>
public sealed class OptionResultContractTests : CompilerTestBase
{
	/// <summary>
	/// Named initializers select the requested tag on a Result whose success and error types are equal.
	/// </summary>
	[Fact]
	public void SameTypeResult_NamedVariantsKeepDistinctTagsAndPayloads()
	{
		const string file = "OptionContracts/ResultSameTypeVariants.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("ResultSameTypeVariants", "OptionContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("okTag=1 okErr=0 errTag=1 errOk=0\nok=7\nerr=7", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A direct constructor call remains ambiguous when both constructor parameters have the same type.
	/// </summary>
	[Fact]
	public void SameTypeResult_AmbiguousConstructorIsRejected()
	{
		const string file = "OptionContracts/ResultSameTypeConstructorFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(file);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1078", stderr);
		Assert.Contains("No overload of function 'Result' matches argument types (int)", stderr);
	}

	/// <summary>
	/// Records current support for a Result whose success payload is void.
	/// </summary>
	[Fact]
	public void VoidSuccessResult_CurrentSupportHonorsBothTags()
	{
		const string file = "OptionContracts/ResultVoidSupport.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("ResultVoidSupport", "OptionContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("ok=1 err=1", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Nested options keep the outer tag independent from the inner option's tag.
	/// </summary>
	[Fact]
	public void NestedOption_OuterAndInnerStatesRemainDistinguished()
	{
		const string file = "OptionContracts/OptionNestedStates.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("OptionNestedStates", "OptionContracts");
		Assert.Equal(0, runCode);
		Assert.Equal(
			"outerNone=0 innerNoneSome=1 innerSome=1\ninnerNone=0\ninnerSome=1\nvalue=0",
			runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Predicates and patterns on reference options preserve shared and mutable access to the referent.
	/// </summary>
	[Fact]
	public void ReferenceOption_PredicatesPreserveReferentAccess()
	{
		const string file = "OptionContracts/OptionRefPredicate.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("OptionRefPredicate", "OptionContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("ref 1 0 mut 1 0\nb=7\nnode=9", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Reference options keep the flat pointer representation without a tag or union payload wrapper.
	/// </summary>
	[Fact]
	public void ReferenceOption_PredicatesKeepFlatPointerLayout()
	{
		const string file = "OptionContracts/OptionRefPredicate.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "-O0", "--emit-ir");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		Assert.Contains("%borrowed = alloca ptr, align 8", stdout);
		Assert.Contains("%borrowedNone = alloca ptr, align 8", stdout);
		Assert.Contains("%mutable = alloca ptr, align 8", stdout);
		Assert.Contains("%mutableNone = alloca ptr, align 8", stdout);
		Assert.DoesNotContain("union_tag_ptr", stdout);
		Assert.DoesNotContain("union_payload_ptr", stdout);
	}

	/// <summary>
	/// Returning a reference option that borrows a local variable is rejected as dangling.
	/// </summary>
	[Fact]
	public void ReferenceOption_EscapingLocalBorrowIsRejected()
	{
		const string file = "OptionContracts/OptionRefEscapeFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(file);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL4027", stderr);
		Assert.Contains("targets local variable 'local' (dangling reference)", stderr);
	}

	/// <summary>
	/// Repeated predicate queries leave the owning payload intact until it is moved to a consumer.
	/// </summary>
	[Fact]
	public void OwningOption_PredicateQueriesDoNotConsumeOrCopy()
	{
		const string file = "OptionContracts/OptionResourcePredicate.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("OptionResourcePredicate", "OptionContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("q1=1 q2=1\nconsumed 7\nDROP 7\nDone", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Querying an owning option after its payload was moved is rejected.
	/// </summary>
	[Fact]
	public void OwningOption_QueryAfterMoveIsRejected()
	{
		const string file = "OptionContracts/OptionResourceMovedRootFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(file);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL4138", stderr);
		Assert.Contains("Use of moved variable 'value'", stderr);
	}

	/// <summary>
	/// Querying an option that is not initialized on every path is rejected.
	/// </summary>
	[Fact]
	public void OwningOption_QueryBeforeDefiniteInitializationIsRejected()
	{
		const string file = "OptionContracts/OptionResourceUninitializedFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(file);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL4139", stderr);
		Assert.Contains("Variable 'value' may be uninitialized on this path.", stderr);
	}

	/// <summary>
	/// A predicate result does not prove the active variant for direct payload access.
	/// </summary>
	[Fact]
	public void OptionPredicate_DoesNotProvePayloadAccess()
	{
		const string file = "OptionContracts/OptionPredicateNotProofFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(file);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1607", stderr);
		Assert.Contains("Cannot read variant 'Some' of union 'Option<int>'", stderr);
	}

	/// <summary>
	/// A successful type pattern establishes the payload binding that predicate calls cannot.
	/// </summary>
	[Fact]
	public void OptionPattern_ProvesPayloadAccess()
	{
		const string file = "OptionContracts/OptionPatternProof.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("OptionPatternProof", "OptionContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("7\n-1", runStdout.Replace("\r\n", "\n").Trim());
	}
}
