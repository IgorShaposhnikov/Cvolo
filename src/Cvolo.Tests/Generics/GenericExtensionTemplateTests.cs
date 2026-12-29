using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Regression coverage for binding open generic extension templates before any concrete
/// specialization exists. The extension declaration's own type parameters must be in scope
/// while its member signatures and bodies are validated.
/// </summary>
public sealed class GenericExtensionTemplateTests : CompilerTestBase
{
	[Fact]
	public void OpenAssociatedFunction_BindsWithExtensionGenericScope()
	{
		const string fileName = "Generics/Templates/OpenAssociatedExtensionScope.cvl";
		var (exitCode, stdout, stderr) = RunCompilerCheck(fileName);

		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.DoesNotContain("Undefined variable 'value'", stderr);
		Assert.DoesNotContain("No overload of function 'Result'", stderr);
	}
	/// <summary>
	/// Before 0.0.21, open generic applications returned the definition and the declaration
	/// cycle walk saw Holder's single dependent field. With distinct open keys and projected
	/// fields, a finite Holder of another Holder must still be accepted. Only concrete storage
	/// cycles or recursive declaration dependencies justify a recursive-layout diagnostic.
	/// </summary>
	[Fact]
	public void NestedOpenApplication_DoesNotIntroduceADeclarationCycle()
	{
		const string fileName = "Generics/Templates/NestedOpenApplication.cvl";
		var (exitCode, stdout, stderr) = RunCompilerCheck(fileName);

		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
	}

}
