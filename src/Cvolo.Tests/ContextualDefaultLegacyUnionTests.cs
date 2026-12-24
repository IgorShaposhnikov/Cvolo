using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ContextualDefaultLegacyUnionTests : CompilerTestBase
{
	[Fact]
	public void GenericErrorUnion_PreservesLegacyIntegerDefault()
	{
		// Match the supported non-generic integer error-union case after substitution.
		const string fileName = "ContextualDefault/GenericErrorUnionDefault.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
	}

}

