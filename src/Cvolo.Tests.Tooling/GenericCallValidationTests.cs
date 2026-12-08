using Cvolo.Compiler.Tooling;
using Xunit;

namespace Cvolo.Tests.Tooling;

public sealed class GenericCallValidationTests
{
	private static IReadOnlyList<Diagnostic> Diagnose(string member)
	{
		var source = "int main() { val layout = " + member + "; return 0; }\n";
		var fixture = TempProject.Create(("Main.cvl", source));
		using (fixture)
		{
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
			return document.GetDiagnostics();
		}
	}

	[Fact]
	public void GenericAssociatedCall_WithTypeArgument_IsValid()
	{
		Assert.Empty(Diagnose("Layout.FromType<int>()"));
	}

	[Fact]
	public void GenericAssociatedCall_WithoutTypeArgument_IsDiagnosed()
	{
		var diagnostics = Diagnose("Layout.FromType()");

		Assert.Contains(diagnostics, d => d.Id == "CVL4063");
		Assert.DoesNotContain(diagnostics, d => d.Id == "CVL0000");
		Assert.DoesNotContain(diagnostics, d => d.Id == "CVL4084");
	}

	[Fact]
	public void GenericAssociatedCall_WithEmptyTypeArgumentList_IsDiagnosed()
	{
		// An empty angle list is a syntax error, not an inference failure: the
		// parser reports it locally at the '<>' and no type argument is resolved.
		var diagnostics = Diagnose("Layout.FromType<>()");

		Assert.Contains(diagnostics, d => d.Id == "CVL4173");
		Assert.DoesNotContain(diagnostics, d => d.Id == "CVL0000");
	}
	/// <summary>
	/// Missing imports in a generic definition are diagnosed in the defining
	/// unit even when the caller can resolve the written type.
	/// </summary>
	[Theory]
	[InlineData("void QueryRead<T>(QueryPayload<T> item) { }", "QueryRead<int>(item);")]
	[InlineData("QueryPayload<T> QueryRead<T>(T item) { return QueryPayload<T> { Value = item }; }", "val result = QueryRead<int>(1);")]
	public void UnresolvedGenericSignatureDoesNotPublishSpecialization(string declaration, string invocation)
	{
		using var fixture = TempProject.Create(
			("Payload.cvl", "namespace Payloads; public struct QueryPayload<T> { public T Value; }"),
			("Definition.cvl", "namespace Definitions; public " + declaration),
			("Main.cvl", "using Payloads; using Definitions; int main() { val item = QueryPayload<int> { Value = 1 }; " + invocation + " return 0; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var context = snapshot.GetAnalysis().BinderContext!;
		var diagnostics = snapshot.GetDocument(project.GetDocumentId("Definition.cvl")).GetDiagnostics();
		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == Cvolo.Core.Diagnostics.DiagnosticIds.CannotResolveType);
		Assert.DoesNotContain(context.MonomorphizedFunctions.Keys, name => name.StartsWith("Definitions.QueryRead<", StringComparison.Ordinal));
	}

}
