using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ForEachRejectionTests : CompilerTestBase
{
	[Theory]
	[InlineData("NoGetEnumeratorFail", "CVL1080", "'GetEnumerator()' method is missing")]
	[InlineData("InvalidEnumeratorFail", "CVL1081", "missing a 'bool MoveNext()' method signature")]
	[InlineData("MissingCurrentFail", "CVL1082", "missing a 'Current' property or method getter")]
	[InlineData("MoveNextNotBoolFail", "CVL1083", "must return a logical 'bool' type scalar")]
	[InlineData("ReadOnlyItemFail", "CVL1084", "read-only and cannot be reassigned inside the execution block")]
	[InlineData("TypeMismatchFail", "CVL1085", "Explicit loop item type 'double' does not match the iterator's underlying 'Current' yield type 'int'")]
	[InlineData("RefVarByValueFail", "CVL1086", "returns by value, yielding no reference address")]
	[InlineData("RefVarReadOnlyRefFail", "CVL1087", "returns a read-only 'ref T'")]
	[InlineData("RefVarEscapeGlobalFail", "CVL1088", "Escape Boundary Violation")]
	[InlineData("RefVarReturnEscapeFail", "CVL1088", "Escape Boundary Violation")]
	[InlineData("CVL1090Visibility/", "CVL1090", "method is inaccessible due to its protection level")]
	public void ForEachRejections(string caseName, string expectedId, string expectedMessage)
	{
		var path = caseName.Contains('/') ? $"ForEach/{caseName.TrimEnd('/')}" : $"ForEach/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(path);
		Assert.Equal(1, exitCode);
		Assert.Contains(expectedId, stderr);
		Assert.Contains(expectedMessage, stderr);
	}

}

