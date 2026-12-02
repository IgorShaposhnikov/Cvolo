using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Checks semantic owner selection and specialization reuse for generic extension members.
/// </summary>
public sealed class GenericExtensionIdentityTests : CompilerTestBase
{
	private const string FileName = "Generics/Templates/GenericExtensionIdentity.cvl";

	/// <summary>
	/// Lookup must not treat a different nominal declaration with the same display name as
	/// the registered extension owner. Transparent aliases retain the original owner identity.
	/// </summary>
	[Fact]
	public void GenericExtensionLookupRequiresTheRegisteredOwnerIdentity()
	{
		var (_, context) = AnalyzeProject(FileName);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var owner = context.StructTypes["ScaleBox"];
		var sameSpelling = new StructTypeSymbol(owner.Name, []);
		var unit = context.SymbolUnits[owner.Name];

		Assert.Single(context.GetGenericExtensionMethodTemplates(owner, unit, "Scale"));
		Assert.Empty(context.GetGenericExtensionMethodTemplates(sameSpelling, unit, "Scale"));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name.StartsWith("ScaleBox.Scale<", StringComparison.Ordinal)));
		Assert.Single(context.MonomorphizedFunctions.Keys.Where(name => name.StartsWith("OtherBox.Scale<", StringComparison.Ordinal)));
	}

	/// <summary>
	/// Identical type arguments on distinct owners select their respective bodies, while
	/// spelling an argument through an alias reuses the same specialization.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericExtensionSpecializationsExecuteSelectedBodies(string optimization)
	{
		var (exitCode, stdout, stderr) = RunCompiler(FileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, FileName);

		var (runCode, output) = ExecuteBinary("GenericExtensionIdentity", "Generics/Templates");
		Assert.Equal(0, runCode);
		Assert.Equal("14:14:27", output.Trim());
	}
}
