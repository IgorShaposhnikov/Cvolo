using Cvolo.Analysis;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Verifies the 0.0.21 specialization boundary through actual binding and LLVM emission.
/// A qualified call must retain the selected declaration rather than resolving its short
/// name again, and a transparent alias must not create a second concrete specialization.
/// </summary>
public sealed class CallableSpecializationIdentityTests : CompilerTestBase
{
	private const string Folder = "Generics/QualifiedSpecializationIdentity";
	private const string CaseName = "QualifiedSpecializationIdentity";

	[Fact]
	public void QualifiedDefinitionsAndAliasesPreserveSelectedSpecialization()
	{
		var (_, context) = AnalyzeProject(Folder);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var first = context.MonomorphizedFunctions["Alpha.Read<int>"];
		var second = context.MonomorphizedFunctions["Beta.Read<int>"];

		Assert.NotSame(first, second);
		Assert.Equal("Alpha", first.DeclaringUnit!.NamespaceDeclaration!.Name);
		Assert.Equal("Beta", second.DeclaringUnit!.NamespaceDeclaration!.Name);
		Assert.Equal(2, context.MonomorphizedFunctions.Keys.Count(name => name.StartsWith("Alpha.Read<", StringComparison.Ordinal) || name.StartsWith("Beta.Read<", StringComparison.Ordinal)));
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates[first.Name]);
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates[second.Name]);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void QualifiedSpecializationsExecuteSelectedBodies(string optimization)
	{
		var (exitCode, stdout, stderr) = RunCompiler(Folder, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, Folder);

		var (runCode, output) = ExecuteBinary(CaseName, Folder);
		Assert.Equal(0, runCode);
		Assert.Equal("11:22:22", output.Trim());
	}
}
