using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class BoundRecoveryTests : CompilerTestBase
{
	/// <summary>
	/// A failed body preserves source diagnostics but cannot expose a
	/// concrete HIR. Other declarations in the same file remain independent.
	/// </summary>
	[Fact]
	public void SourceBodiesDistinguishRecoveryDependentAndConcrete()
	{
		var (units, context) = AnalyzeProject("Generics/BoundRecoveryBodies.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		var unit = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<Cvolo.Core.AST.Base.CompilationUnitSyntax>>(units), candidate => Path.GetFileName(candidate.Context.FilePath) == "BoundRecoveryBodies.cvl");
		var declarations = unit.Members.OfType<FunctionDeclarationSyntax>().ToDictionary(function => function.Name);

		foreach (var name in new[] { "InvalidBoundBody", "UninitializedBoundBody" })
		{
			var declaration = declarations[name];
			var recovery = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(HirUnavailableBodyKind.Recovery, recovery.Kind);
			Assert.NotEmpty(recovery.Diagnostics);
			Assert.Null(context.GetHirBody(declaration));
			Assert.All(recovery.Diagnostics, diagnostic => Assert.Contains(context.Diagnostics.Diagnostics, original =>
				original.Severity == DiagnosticSeverity.Error && original.Id == diagnostic.Id
				&& original.Span.Equals(diagnostic.Origin.Span) && original.Context.FilePath == diagnostic.Origin.FilePath));
		}

		var template = declarations["BoundRecoveryIdentity"];
		var dependent = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(template));
		Assert.Equal(HirUnavailableBodyKind.Dependent, dependent.Kind);
		Assert.Empty(dependent.Diagnostics);
		Assert.Null(context.GetHirBody(template));

		var valid = declarations["ValidBoundBody"];
		var concrete = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(valid));
		Assert.Same(concrete.Body, context.GetHirBody(valid));
		Assert.True(HirVerifier.IsValid(concrete.Body));

		var rejectedCall = Assert.Single(context.ResolvedCalls.Keys, call =>
			call.Span.Start >= declarations["UninitializedBoundBody"].Span.Start
			&& call.Span.End <= declarations["UninitializedBoundBody"].Span.End
			&& call.FunctionName == "ValidBoundBody");
		Assert.Null(context.GetHirCall(rejectedCall));

		var main = declarations["main"];
		var mainBody = Assert.IsType<HirBody>(context.GetHirBody(main));
		var validCall = Assert.Single(context.ResolvedCalls.Keys, call =>
			call.Span.Start >= main.Span.Start && call.Span.End <= main.Span.End
			&& call.FunctionName == "ValidBoundBody");
		Assert.Same(Assert.Single(mainBody.Operations.OfType<HirCall>()), context.GetHirCall(validCall));
	}
}
