using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnionsTests : CompilerTestBase
{
	/// <summary>
	/// Verifies that invalid union usage is rejected with the expected diagnostic.
	/// </summary>
	[Theory]
	[InlineData("UnionDuplicateFieldFail", "Duplicate field 'Active'")]
	[InlineData("UnionFieldAccessFail", "does not contain variant 'Missing'")]
	[InlineData("UnionSwitchBorrowLockFail", "Cannot reassign 'opt' while a field borrow is still active")]
	[InlineData("UnionSwitchExhaustiveFail", "Switch statement is not exhaustive. Missing case for variant 'B'")]
	[InlineData("InactiveVariantReadFail", "Cannot read variant 'B' of union 'Choice': its active variant is 'A'.")]
	[InlineData("UnknownVariantReadFail", "Cannot read variant 'A' of union 'Choice': the active variant is not known at this point.")]
	[InlineData("NestedInactiveWriteFail", "Cannot read variant 'B' of union 'Box': its active variant is 'A'.")]
	[InlineData("InactiveVariantCompoundAssignFail", "Cannot read variant 'B' of union 'Choice': its active variant is 'A'.")]
	[InlineData("InactiveVariantRefFail", "Cannot read variant 'B' of union 'Choice': its active variant is 'A'.")]
	[InlineData("UnknownVariantAfterJoinFail", "Cannot read variant 'A' of union 'Flow': the active variant is not known at this point.")]
	[InlineData("UnknownVariantAfterCallFail", "Cannot read variant 'A' of union 'Flow': the active variant is not known at this point.")]
	[InlineData("GenericFunctionInactiveVariantReadFail", "Cannot read variant 'A' of union 'Flow': the active variant is not known at this point.")]
	[InlineData("LambdaInactiveVariantReadFail", "Cannot read variant 'A' of union 'Flow': its active variant is 'B'.")]
	[InlineData("ContextualUnionUnknownVariantFail", "Union 'Choice' does not contain variant 'Missing'")]
	[InlineData("ContextualUnionPayloadTypeFail", "Cannot initialize field 'Number' of type 'int' with value of type 'string'")]
	[InlineData("ContextualUnionMultipleVariantsFail", "Union initialization of 'Choice' must specify exactly one variant.")]
	[InlineData("ContextualUnionNoExpectedTypeFail", "Contextual initializer '(Member: value)' requires an expected struct or union type.")]
	public void Semantic_Rejections(string caseName, string expectedError)
	{
		var fileName = $"Unions/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

}
