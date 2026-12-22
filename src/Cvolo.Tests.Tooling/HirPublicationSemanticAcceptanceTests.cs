using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Tooling acceptance coverage for immutable HIR body identity across
/// ordinary, generated and package template publications and snapshot edits.
/// </summary>
public sealed class HirPublicationSemanticAcceptanceTests
{
	[Fact]
	public void SnapshotEditRetainsOrdinaryAndGeneratedBodyIdentityIsolation()
	{
		const string source = """
			delegate int UnaryInt(int value);
			int NoCapture()
			{
			    UnaryInt operation = (x) => x + 1;
			    return operation(2);
			}
			int main() { return NoCapture(); }
			""";
		const string editedSource = """
			delegate int UnaryInt(int value);
			int NoCapture()
			{
			    UnaryInt operation = (x) => x + 2;
			    return operation(3);
			}
			int main() { return NoCapture() + 1; }
			""";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var context = original.GetAnalysis().BinderContext!;
		var mainDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var noCaptureDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "NoCapture");
		var mainBody = Assert.IsType<HirBody>(context.GetHirBody(mainDeclaration));
		var noCaptureBody = Assert.IsType<HirBody>(context.GetHirBody(noCaptureDeclaration));
		Assert.True(HirVerifier.IsValid(mainBody));
		Assert.True(HirVerifier.IsValid(noCaptureBody));
		Assert.Equal(HirBodyStatus.ValidConcrete, mainBody.Status);
		Assert.Equal(HirBodyStatus.ValidConcrete, noCaptureBody.Status);
		Assert.True(mainBody.BodyInstanceId.Snapshot.IsSame(context.SnapshotRevision));
		Assert.NotNull(mainBody.EnvironmentId);
		Assert.NotNull(mainBody.DeclarationEnvironment);
		Assert.Equal(mainBody.Substitution.Key, mainBody.EnvironmentId!.SubstitutionKey);
		Assert.Equal(mainBody.Signature.Parameters.Length, mainBody.Parameters.Length);
		Assert.NotEmpty(mainBody.ScopeTree);
		Assert.Equal(mainBody.Operations.Length, mainBody.SourceMap.Length);
		Assert.True(context.HirPublicationState.TryGetPublished(mainDeclaration, out var publishedMain));
		Assert.Same(mainBody, publishedMain.Body);

		var lambda = Assert.Single(noCaptureBody.Operations.OfType<HirLambda>());
		var implementation = lambda.Implementation;
		Assert.True(HirVerifier.IsValid(implementation));
		var request = Assert.Single(noCaptureBody.GeneratedBodyRequests);
		Assert.Equal(implementation.BodyInstanceId, request.InstanceId);
		Assert.NotEqual(noCaptureBody.BodyInstanceId, implementation.BodyInstanceId);
		Assert.Equal(implementation.Signature.Callable, request.Callable);
		Assert.Equal(noCaptureBody.EnvironmentId, implementation.EnvironmentId);
		Assert.NotSame(noCaptureBody.Revision, implementation.Revision);

		var originalDump = original.GetHirDump(documentId);
		Assert.NotEmpty(originalDump);
		Assert.Contains("status=ValidConcrete", originalDump[0].Text, StringComparison.Ordinal);
		Assert.Contains("scope-tree", originalDump[0].Text, StringComparison.Ordinal);
		Assert.Contains("source-map", originalDump[0].Text, StringComparison.Ordinal);
		Assert.Equal(originalDump, original.GetHirDump(documentId));

		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var editedContext = edited.GetAnalysis().BinderContext!;
		var editedMainDeclaration = Assert.Single(editedContext.DeclaredFunctionSymbols.Keys,
			candidate => candidate.Name == "main");
		var editedMainBody = Assert.IsType<HirBody>(editedContext.GetHirBody(editedMainDeclaration));
		Assert.True(HirVerifier.IsValid(editedMainBody));
		Assert.False(context.SnapshotRevision.IsSame(editedContext.SnapshotRevision));
		Assert.NotEqual(mainBody.BodyInstanceId, editedMainBody.BodyInstanceId);
		Assert.NotEqual(mainBody.EnvironmentId, editedMainBody.EnvironmentId);
		Assert.NotSame(mainBody.Revision, editedMainBody.Revision);
		Assert.Same(mainBody, context.GetHirBody(mainDeclaration));
		Assert.Same(publishedMain, context.HirPublicationState.PublishedBodies.Single(published =>
			ReferenceEquals(published.Body, mainBody)));

		var remapped = Assert.IsType<HirWrittenOrigin>(mainBody.SourceExtent!.Remap(
			context.SnapshotRevision, editedContext.SnapshotRevision));
		Assert.True(remapped.Revision.IsSame(editedContext.SnapshotRevision));
		Assert.Equal(mainBody.BodyInstanceId, mainBody.BodyInstanceId);
		Assert.Equal(originalDump, original.GetHirDump(documentId));
		Assert.NotEmpty(edited.GetHirDump(documentId));
	}

	[Fact]
	public void PackageTemplateBodyRetainsExactIdentityAndRevisionIsolation()
	{
		const string consumerSource = """
			using Pkg;
			int main() { return Add(1, 2); }
			""";
		const string packageSource = "namespace Pkg;\npublic int Add(int a, int b) { return a + b; }\n";
		var session = Guid.NewGuid();
		var projectId = new ProjectId(session, 0);
		var documentId = new DocumentId(session, 0);
		var document = new DocumentSnapshot(documentId, Path.Combine(Path.GetTempPath(), $"cvolo-identity-{Guid.NewGuid():N}.cvl"),
			SourceText.From(consumerSource), null);
		var parser = new AntlrSyntaxParser();
		var packageContext = new CompilationContext(packageSource, Path.Combine(Path.GetTempPath(), "cvolo-package-Add.cvl"))
		{
			Origin = SourceOrigin.Package
		};
		var packageUnit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(packageContext));
		var template = new ExternalSemanticUnit(packageUnit, ExternalSemanticUnitKind.PackageTemplate, "Pkg", "1.0.0",
			ArtifactFingerprint: "package-template-fingerprint");
		var snapshot = ProjectSnapshot.CreateOwned(projectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [documentId] = document }, [template]);
		var context = snapshot.GetAnalysis().BinderContext!;
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var packageDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Add");
		Assert.NotEmpty(context.PackageTemplateUnits);
		var packageBody = Assert.IsType<HirBody>(context.GetHirBody(packageDeclaration));
		Assert.True(HirVerifier.IsValid(packageBody));
		Assert.Equal(HirBodyStatus.ValidConcrete, packageBody.Status);
		Assert.NotNull(packageBody.EnvironmentId);
		Assert.NotNull(packageBody.DeclarationEnvironment);
		Assert.True(packageBody.BodyInstanceId.Snapshot.IsSame(context.SnapshotRevision));
		Assert.Equal(packageBody.Signature.Parameters.Length, packageBody.Parameters.Length);
		Assert.Equal(2, packageBody.Parameters.Length);
		Assert.Equal(packageBody.Operations.Length, packageBody.SourceMap.Length);
		Assert.True(context.HirPublicationState.TryGetPublished(packageDeclaration, out var published));
		Assert.Same(packageBody, published.Body);
		Assert.Equal(packageBody.EnvironmentId, published.Identity.Environment);
		Assert.Same(packageBody.Revision, published.Identity.Revision);

		var mainDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var mainBody = Assert.IsType<HirBody>(context.GetHirBody(mainDeclaration));
		Assert.True(HirVerifier.IsValid(mainBody));
		Assert.NotEqual(packageBody.BodyInstanceId, mainBody.BodyInstanceId);
		Assert.NotEqual(packageBody.EnvironmentId, mainBody.EnvironmentId);
		Assert.NotSame(packageBody.Revision, mainBody.Revision);
		Assert.Equal(packageBody.BodyInstanceId, packageBody.BodyInstanceId);
		Assert.Equal(packageBody.SourceMap.Length, packageBody.Operations.Length);
	}
}
