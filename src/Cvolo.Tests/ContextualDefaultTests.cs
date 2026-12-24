using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ContextualDefaultTests : CompilerTestBase
{
	[Theory]
	[InlineData("DefaultVoidFail", "CVL4194")]
	[InlineData("DefaultRefFail", "CVL4195")]
	[InlineData("DefaultRawPtrStandaloneFail", "CVL4198")]
	[InlineData("DefaultUnsafeUnionFail", "CVL4196")]
	[InlineData("DefaultStringFail", "CVL4196")]
	[InlineData("UserUnionDefaultFail", "CVL4196")]
	[InlineData("RawArrayDefaultFail", "CVL4196")]
	[InlineData("NonOptionUnionDefaultFail", "CVL4196")]
	[InlineData("UnboundRawDefaultFail", "CVL4198")]
	[InlineData("ErrorUnionReferenceDefaultFail", "CVL4196")]
	[InlineData("ErrorUnionRawPayloadDefaultFail", "CVL4196")]
	[InlineData("UnionFieldRawPointerDefaultFail", "CVL4198")]
	[InlineData("GenericDefaultIneligibleFail", "CVL4196")]
	[InlineData("DefaultArgumentRawPtrFail", "CVL4198")]
	[InlineData("GenericExtensionDefaultFail", "CVL4196")]
	[InlineData("DefaultReturnStringFail", "CVL4196")]
	[InlineData("DefaultReturnRawPtrFail", "CVL4198")]
	[InlineData("DefaultArgumentStringFail", "CVL4196")]
	[InlineData("DefaultOptionalVoidFail", "CVL4019")]
	[InlineData("DefaultMissingFieldFail", "CVL4081")]
	[InlineData("GlobalDelegateFieldDefaultFail", "CVL4196")]
	[InlineData("GlobalDelegateFieldOmittedFail", "CVL4196")]
	[InlineData("GlobalDelegateArrayDefaultFail", "CVL4196")]
	[InlineData("GlobalExplicitReferenceDefaultFail", "CVL4196")]
	[InlineData("GlobalReferenceAndDelegateStorageFail", "CVL4196")]
	[InlineData("DefaultNoneToRawPtrFail", "CVL4188")]
	public void Semantic_Rejections(string caseName, string expectedError)
	{
		var fileName = $"ContextualDefault/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}

}
