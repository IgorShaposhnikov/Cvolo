using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Core.AST.Expressions;
using Cvolo.Observability.Abstractions;
using Cvolo.Projects;

namespace Cvolo.Tests.Tooling;

public sealed class SnapshotTests
{
	private const string OriginalText = "int main() {\n    return 0;\n}\n";
	private const string EditedText = "int main() {\n    val int x = 10;\n    return x;\n}\n";

	[Fact]
	public void WithDocument_HirOriginRevisionsRemainIsolatedAndRecoverable()
	{
		const string source = "int main() { return 1; }\n";
		const string editedSource = "int main() { return 2; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var originalContext = original.GetAnalysis().BinderContext!;
		var originalMain = Assert.Single(originalContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var originalBody = Assert.IsType<HirBody>(originalContext.GetHirBody(originalMain));
		Assert.True(HirVerifier.IsValid(originalBody));
		var originalWritten = Assert.IsType<HirWrittenOrigin>(originalBody.SourceExtent);
		var originalDump = original.GetHirDump(documentId);
		Assert.NotEmpty(originalDump);

		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		var editedContext = edited.GetAnalysis().BinderContext!;
		var editedMain = Assert.Single(editedContext.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var editedBody = Assert.IsType<HirBody>(editedContext.GetHirBody(editedMain));
		Assert.True(HirVerifier.IsValid(editedBody));
		var editedWritten = Assert.IsType<HirWrittenOrigin>(editedBody.SourceExtent);
		Assert.False(originalContext.SnapshotRevision.IsSame(editedContext.SnapshotRevision));
		Assert.False(originalWritten.Revision.IsSame(editedWritten.Revision));

		var remapped = Assert.IsType<HirWrittenOrigin>(originalWritten.Remap(
			originalContext.SnapshotRevision, editedContext.SnapshotRevision));
		Assert.Equal(originalWritten.DocumentId, remapped.DocumentId);
		Assert.Equal(originalWritten.Span, remapped.Span);
		Assert.True(remapped.Revision.IsSame(editedContext.SnapshotRevision));
		Assert.True(originalWritten.Revision.IsSame(originalContext.SnapshotRevision));
		Assert.False(HirVerifier.IsValid(editedBody with
		{
			Root = editedBody.Root with { Origin = originalBody.Root.Origin }
		}));
		Assert.NotEmpty(original.GetHirDump(documentId));
		Assert.NotEmpty(edited.GetHirDump(documentId));
		GC.KeepAlive(original);
	}

	[Fact]
	public void WithDocument_DoesNotMutateBaseSnapshot()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText), ("Lib.cvl", "int Helper() { return 42; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var baseSnapshot = project.InitialSnapshot;
		var docId = project.GetDocumentId("Main.cvl");

		var derived = baseSnapshot.WithDocument(docId, SourceText.From(EditedText));

		Assert.Equal(OriginalText, baseSnapshot.GetDocument(docId).Text.ToString());
		Assert.Equal(EditedText, derived.GetDocument(docId).Text.ToString());
	}

	[Fact]
	public void WithDocument_PreservesProjectIdAndDocumentIds()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText), ("Lib.cvl", "int Helper() { return 42; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var baseSnapshot = project.InitialSnapshot;
		var docId = baseSnapshot.DocumentIds[0];

		var derived = baseSnapshot.WithDocument(docId, SourceText.From(EditedText));

		Assert.Equal(baseSnapshot.ProjectId, derived.ProjectId);
		Assert.Equal(baseSnapshot.DocumentIds, derived.DocumentIds);
		Assert.Equal(docId, derived.GetDocument(docId).Id);
	}

	[Fact]
	public void WithDocument_UnchangedDocuments_KeepTheirText()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText), ("Lib.cvl", "int Helper() { return 42; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var baseSnapshot = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");
		var libId = project.GetDocumentId("Lib.cvl");

		var derived = baseSnapshot.WithDocument(mainId, SourceText.From(EditedText));

		Assert.Equal(baseSnapshot.GetDocument(libId).Text.ToString(),
			derived.GetDocument(libId).Text.ToString());
	}

	[Fact]
	public void WithDocument_UnknownOrForeignId_ThrowsKeyNotFoundException()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var otherWorkspaceProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var foreignId = otherWorkspaceProject.InitialSnapshot.DocumentIds[0];

		var unknownId = default(DocumentId);

		Assert.Throws<KeyNotFoundException>(() => snapshot.WithDocument(unknownId, SourceText.From(EditedText)));
		Assert.Throws<KeyNotFoundException>(() => snapshot.WithDocument(foreignId, SourceText.From(EditedText)));
	}

	[Fact]
	public void WithDocument_NullSource_ThrowsArgumentNullException()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var docId = snapshot.DocumentIds[0];

		Assert.Throws<ArgumentNullException>(() => snapshot.WithDocument(docId, null!));
	}

	[Fact]
	public void GetDocument_UnknownOrForeignId_ThrowsKeyNotFoundException()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var otherWorkspaceProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var foreignId = otherWorkspaceProject.InitialSnapshot.DocumentIds[0];

		Assert.Throws<KeyNotFoundException>(() => snapshot.GetDocument(default));
		Assert.Throws<KeyNotFoundException>(() => snapshot.GetDocument(foreignId));
	}

	[Fact]
	public void TryGetDocument_UnknownOrForeignId_ReturnsFalse()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var otherWorkspaceProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var foreignId = otherWorkspaceProject.InitialSnapshot.DocumentIds[0];

		Assert.False(snapshot.TryGetDocument(default, out _));
		Assert.False(snapshot.TryGetDocument(foreignId, out _));
	}

	[Fact]
	public void GetDocument_AndTryGetDocument_ReturnContainedDocuments()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText), ("Lib.cvl", "int Helper() { return 42; }\n"));
		var snapshot = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath).InitialSnapshot;

		foreach (var docId in snapshot.DocumentIds)
		{
			Assert.NotNull(snapshot.GetDocument(docId));
			Assert.True(snapshot.TryGetDocument(docId, out var document));
			Assert.Equal(docId, document.Id);
		}
	}

	[Fact]
	public void SequentialEdits_ProduceIndependentSnapshots()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var s0 = project.InitialSnapshot;
		var docId = project.GetDocumentId("Main.cvl");

		var s1 = s0.WithDocument(docId, SourceText.From(EditedText));
		var s2 = s1.WithDocument(docId, SourceText.From("int main() { return 123; }\n"));

		Assert.Equal(OriginalText, s0.GetDocument(docId).Text.ToString());
		Assert.Equal(EditedText, s1.GetDocument(docId).Text.ToString());
		Assert.Equal("int main() { return 123; }\n", s2.GetDocument(docId).Text.ToString());
	}

	[Fact]
	public void ProjectSnapshotsAreDisposableOwnersWhileDocumentSnapshotsRemainValues()
	{
		var snapshotType = typeof(ProjectSnapshot);
		Assert.True(typeof(IDisposable).IsAssignableFrom(snapshotType));
		Assert.False(typeof(IAsyncDisposable).IsAssignableFrom(snapshotType));

		var documentType = typeof(DocumentSnapshot);
		Assert.False(typeof(IDisposable).IsAssignableFrom(documentType));
		Assert.False(typeof(IAsyncDisposable).IsAssignableFrom(documentType));
	}

	/// <summary>
	/// A live pin holds a snapshot's retained semantic query entries across owner disposal and
	/// releases them only when the consumer returns the lease. New pins after disposal fail.
	/// </summary>
	[Fact]
	public void ProjectSnapshotPinDefersRetentionReleaseAcrossOwnerDisposal()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		Assert.Empty(snapshot.GetDocument(documentId).GetDiagnostics());
		var retainedBeforeDispose = snapshot.SemanticQueries.Statistics.Entries;
		Assert.True(retainedBeforeDispose > 0);
		Assert.Equal(OriginalText, snapshot.GetDocument(documentId).Text.ToString());

		var pin = snapshot.Pin();
		Assert.True(snapshot.IsPinned);
		project.Dispose();
		Assert.True(project.IsDisposed);
		Assert.True(snapshot.IsDisposed);
		Assert.Equal(retainedBeforeDispose, snapshot.SemanticQueries.Statistics.Entries);
		Assert.Equal(0, snapshot.SemanticQueries.Statistics.ReleasedEntries);
		Assert.Empty(snapshot.GetDocument(documentId).GetDiagnostics());
		Assert.Throws<ObjectDisposedException>(() => snapshot.Pin());

		pin.Dispose();
		pin.Dispose();
		Assert.False(snapshot.IsPinned);
		Assert.Equal(0, snapshot.SemanticQueries.Statistics.Entries);
		Assert.True(snapshot.SemanticQueries.Statistics.ReleasedEntries >= retainedBeforeDispose);
		Assert.Equal(OriginalText, snapshot.GetDocument(documentId).Text.ToString());
	}

	/// <summary>
	/// Snapshot ownership is per creator: disposing a project releases only its initial snapshot,
	/// while an edited branch or advanced project keeps its own independently owned snapshot.
	/// </summary>
	[Fact]
	public void SnapshotDisposalOwnershipIsPerOwner()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var branch = original.WithDocument(documentId, SourceText.From(EditedText));
		Assert.Empty(branch.GetDocument(documentId).GetDiagnostics());

		project.Dispose();
		Assert.True(original.IsDisposed);
		Assert.False(branch.IsDisposed);
		Assert.Equal(EditedText, branch.GetDocument(documentId).Text.ToString());
		Assert.Empty(branch.GetDocument(documentId).GetDiagnostics());
		branch.Dispose();
		Assert.True(branch.IsDisposed);

		var advancedProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var advancedDocumentId = advancedProject.GetDocumentId("Main.cvl");
		var originalMainPath = original.GetDocument(documentId).FilePath;
		var advanced = advancedProject.Advance(new Dictionary<string, string>
		{
			[originalMainPath] = EditedText,
		});
		advancedProject.Dispose();
		Assert.True(advancedProject.InitialSnapshot.IsDisposed);
		Assert.False(advanced.InitialSnapshot.IsDisposed);
		Assert.Equal(EditedText, advanced.InitialSnapshot.GetDocument(advancedDocumentId).Text.ToString());
		Assert.Empty(advanced.InitialSnapshot.GetDocument(advancedDocumentId).GetDiagnostics());
		advanced.Dispose();
		Assert.True(advanced.InitialSnapshot.IsDisposed);
	}

	/// <summary>
	/// Unchanged source documents must not share live syntax nodes between binding generations.
	/// </summary>
	[Fact]
	public async Task UnchangedDocumentsHaveIndependentBoundSyntax()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText), ("Lib.cvl", "int Helper() { return 42; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var main = project.GetDocumentId("Main.cvl");
		var library = project.GetDocumentId("Lib.cvl");
		var edited = original.WithDocument(main, SourceText.From(EditedText));

		var results = await Task.WhenAll(Task.Run(original.GetAnalysis), Task.Run(edited.GetAnalysis));
		Assert.NotNull(results[0].BinderContext);
		Assert.NotNull(results[1].BinderContext);
		Assert.NotNull(results[0].UnitsByDocument[library]);
		Assert.NotSame(results[0].UnitsByDocument[library], results[1].UnitsByDocument[library]);
		Assert.NotSame(results[0].BinderContext, results[1].BinderContext);
	}

	/// <summary>
	/// Synthetic package API declarations retain their metadata representation across edits
	/// without sharing mutable syntax with the previous snapshot.
	/// </summary>
	[Fact]
	public void PackageApiSyntaxIsRecreatedAcrossEdits()
	{
		var (original, document) = ExternalPackageToolingFixture.Create(OriginalText, ExternalPackageToolingFixture.NativeSurface());
		var edited = original.WithDocument(document.Id, SourceText.From(EditedText));
		var oldUnit = Assert.Single(original.ExternalUnits);
		var newUnit = Assert.Single(edited.ExternalUnits);
		Assert.NotSame(oldUnit.Unit, newUnit.Unit);
		Assert.NotSame(oldUnit.Unit.Context, newUnit.Unit.Context);
		Assert.Equal(oldUnit.Unit.Context.FilePath, newUnit.Unit.Context.FilePath);
		Assert.Equal(oldUnit.Kind, newUnit.Kind);
		Assert.Equal(oldUnit.Unit.NamespaceDeclaration!.Members.Count, newUnit.Unit.NamespaceDeclaration!.Members.Count);
	}

	/// <summary>
	/// A syntax-only consumer cannot observe mutations made by the semantic binder.
	/// </summary>
	[Fact]
	public void SyntaxOnlyAndBoundTreesAreIndependent()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var document = project.GetDocumentId("Main.cvl");

		Assert.True(snapshot.TryGetParsedUnit(document, out var syntax));
		Assert.NotNull(syntax);
		var analysis = snapshot.GetAnalysis();
		Assert.NotNull(analysis.UnitsByDocument[document]);
		Assert.NotSame(syntax, analysis.UnitsByDocument[document]);
	}

	/// <summary>
	/// Workspace source versions change only for edited documents, and the target
	/// remains an explicit captured input of each independently analyzed revision.
	/// </summary>
	[Fact]
	public void CompilationInputsPreserveUnchangedDocumentVersions()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText), ("Lib.cvl", "int Helper() { return 42; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var main = project.GetDocumentId("Main.cvl");
		var library = project.GetDocumentId("Lib.cvl");
		var edited = original.WithDocument(main, SourceText.From(EditedText));

		var mainKey = WorkspaceSemanticInputs.Document(main);
		var libraryKey = WorkspaceSemanticInputs.Document(library);
		Assert.NotSame(original.CompilationInputs.Read(mainKey).Stamp, edited.CompilationInputs.Read(mainKey).Stamp);
		Assert.Same(original.CompilationInputs.Read(libraryKey).Stamp, edited.CompilationInputs.Read(libraryKey).Stamp);
		Assert.Same(original.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp, edited.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp);
		Assert.Equal(OriginalText, WorkspaceSemanticInputs.ReadDocument(original.CompilationInputs, main).Content);
		Assert.Equal(EditedText, WorkspaceSemanticInputs.ReadDocument(edited.CompilationInputs, main).Content);
		Assert.Equal(EditedText, edited.GetAnalysis().UnitsByDocument[main]!.Context.Source);
	}

	/// <summary>
	/// A package API revision is independent of a consumer body edit. Replacing the
	/// producer artifact under the same package identity changes the captured version.
	/// </summary>
	[Fact]
	public void PackageInputsTrackArtifactRevisionIndependentlyOfConsumerSource()
	{
		var (original, document) = ExternalPackageToolingFixture.Create(OriginalText, ExternalPackageToolingFixture.NativeSurface());
		var edited = original.WithDocument(document.Id, SourceText.From(EditedText));
		var key = WorkspaceSemanticInputs.Package(0);
		Assert.Same(original.CompilationInputs.Read(key).Stamp, edited.CompilationInputs.Read(key).Stamp);

		var package = Assert.Single(edited.ExternalUnits);
		var replaced = ProjectSnapshot.CreateOwned(edited.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot>(), [package with { ArtifactFingerprint = "new-artifact" }], previous: edited);
		Assert.NotSame(edited.CompilationInputs.Read(key).Stamp, replaced.CompilationInputs.Read(key).Stamp);
		Assert.Equal("new-artifact", WorkspaceSemanticInputs.ReadPackage(replaced.CompilationInputs, 0).ArtifactFingerprint);
	}

	/// <summary>
	/// A real body demand consumes the captured producer contracts, not just
	/// the reconstructed API names. Package replacement and removal must not
	/// reuse a result from the previous producer closure.
	/// </summary>
	[Fact]
	public void BodyQueriesTrackPackageProducerClosure()
	{
		var (original, document) = ExternalPackageToolingFixture.Create(OriginalText, ExternalPackageToolingFixture.NativeSurface());
		var package = Assert.Single(original.ExternalUnits);

		(QueryDependency Binding, QueryDependency Flow) Read(ProjectSnapshot snapshot, bool hasPackage)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var binding = context.GetBodyBindingReads(function);
			var flow = context.GetBodyFlowAnalysis(function)!.Reads;
			var packageKeys = Assert.IsAssignableFrom<IEnumerable<string>>(snapshot.CompilationInputs.Read(CompilationSession.PackageKeysKey).Value);
			foreach (var reads in new[] { binding, flow })
			{
				Assert.Contains(reads, read => Equals(read.Key, BodyEnvironmentInputs.PackageCount));
				Assert.Contains(reads, read => read.Key is QueryInput<BodyEnvironmentInputs.BodyTargetEnvironment> { Name: "compilation.body-target-sdk" });
				Assert.Contains(reads, read => Equals(read.Key, CompilationSession.TargetKey));
				Assert.Contains(reads, read => Equals(read.Key, CompilationSession.PolicyKey));
				Assert.Contains(reads, read => Equals(read.Key, CompilationSession.SourceKeysKey));
				Assert.Contains(reads, read => Equals(read.Key, CompilationSession.PackageKeysKey));
				Assert.Equal(hasPackage, reads.Any(read => Equals(read.Key, WorkspaceSemanticInputs.Package(0))));
				Assert.Equal(hasPackage, reads.Any(read => read.Key is QueryInput<CompilationPackageInput>));
				foreach (var packageKey in packageKeys)
				{
					Assert.Contains(reads, read => read.Key is QueryInput<CompilationPackageInput> input && input.Name == packageKey);
				}
			}

			Assert.Empty(snapshot.GetDocument(document.Id).GetDiagnostics());
			return (Assert.Single(binding, read => read.Key is QueryRequest { Name: "body.bind.scalar" }),
				Assert.Single(flow, read => read.Key is QueryRequest { Name: "body.flow.complete" }));
		}

		ProjectSnapshot Replace(IReadOnlyList<ExternalSemanticUnit> units, ProjectSnapshot previous, QueryCacheMode mode)
		{
			var current = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
			return ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = current }, units,
				previous: previous, queryMode: mode);
		}

		var first = Read(original, true);
		var unchanged = original.WithDocument(document.Id, document.Text);
		var reused = Read(unchanged, true);
		Assert.Same(first.Binding.Stamp, reused.Binding.Stamp);
		Assert.Same(first.Flow.Stamp, reused.Flow.Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var changed = Replace([package.CreateIndependentUnit() with { ArtifactFingerprint = "replaced-producer" }], original, mode);
			var replacement = Read(changed, true);
			Assert.NotSame(first.Binding.Stamp, replacement.Binding.Stamp);
			Assert.NotSame(first.Flow.Stamp, replacement.Flow.Stamp);

			var removed = Read(Replace([], changed, mode), false);
			Assert.NotSame(replacement.Binding.Stamp, removed.Binding.Stamp);
			Assert.NotSame(replacement.Flow.Stamp, removed.Flow.Stamp);
		}

		Assert.Same(first.Binding.Stamp, Read(original, true).Binding.Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// The callable ledger includes receiver resolution and return checks for
	/// ordinary instance and associated extension bodies.
	/// </summary>
	[Fact]
	public void CallableBindingLedgerIncludesExtensionEntryAndExitReads()
	{
		const string source = "public struct QueryLedgerOwner { public int Size; } public extension QueryLedgerOwner { public int .AlignUp(int value) { return value; } public int Scaled(int factor) { return Size * factor; } } int main() { return 0; }";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var context = snapshot.GetAnalysis().BinderContext!;
		Assert.Empty(snapshot.GetDocument(project.GetDocumentId("Main.cvl")).GetDiagnostics());

		var extension = Assert.Single(context.FileContexts.Keys.SelectMany(unit => unit.Members)
			.OfType<Cvolo.Core.AST.Declarations.ExtensionDeclarationSyntax>(), declaration => declaration.ExtendedTypeName == "QueryLedgerOwner");
		Assert.Equal(2, extension.Methods.Count);
		foreach (var declaration in extension.Methods)
		{
			var observation = context.GetBodyBindingObservation(declaration);
			Assert.NotNull(observation);
			Assert.Equal(BodyBindingMode.Ordinary, observation.Mode);
			Assert.False(observation.HasNewErrors);
			var reads = observation.Reads;
			Assert.Contains(reads, read => read.Key is QueryRequest { Name: "lookup.type.nominal" });
			Assert.Contains(reads, read => read.Key is QueryRequest { Name: "body.return-contract" });
		}
	}

	/// <summary>
	/// Editing only a callee's default must change the already selected caller's
	/// materialized argument, without mutating the old revision's call syntax.
	/// </summary>
	[Fact]
	public void DefaultEditChangesUneditedCallerAcrossCacheModes()
	{
		const string main = "int main() { return Read(); }";
		const string library = "int Read(int value = 5) { return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var libraryId = project.GetDocumentId("Lib.cvl");

		CallExpressionSyntax ReadCall(ProjectSnapshot snapshot, ulong expected)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var entry = Assert.Single(context.Facts.Calls.Where(pair => pair.Key.FunctionName == "Read"));
			Assert.Equal("Read", entry.Key.FunctionName);
			Assert.Equal(0, entry.Key.WrittenArgumentCount);
			Assert.Empty(entry.Key.Arguments);
			Assert.Equal(expected, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(entry.Key))).Value);
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var binding = context.GetBodyBindingReads(function);
			Assert.Contains(binding, read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			Assert.Contains(binding, read => read.Key is QueryRequest { Name: "call.resolve.visible" });
			Assert.Contains(binding, read => read.Key is QueryRequest { Name: "call.defaults" });
			Assert.Contains(binding, read => read.Key is QueryRequest { Name: "body.return-contract" });
			Assert.Same(context.Globals.Lookup(entry.Value.Name), entry.Value);
			var body = Assert.IsType<HirBody>(context.GetHirBody(function));
			Assert.True(HirVerifier.IsValid(body));
			var call = Assert.IsType<HirCall>(context.GetHirCall(entry.Key));
			Assert.Same(call, Assert.Single(body.Operations.OfType<HirCall>()));
			Assert.Equal(context.GetSelectedCallableIdentity(entry.Value), call.Signature.Callable);
			Assert.Equal(0, call.WrittenArgumentCount);
			var omitted = Assert.IsType<HirDefault>(body.GetOperation(Assert.Single(call.Arguments)));
			Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), omitted.Value.Value);
			Assert.Equal(0, omitted.Origin.DefaultParameter);
			Assert.Equal(omitted.Value, Assert.Single(call.Signature.Parameters).Default);
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.call-plans" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.call-effects" });
			return entry.Key;
		}

		var oldCall = ReadCall(original, 5);
		var oldContext = original.GetAnalysis().BinderContext!;
		var oldHir = Assert.IsType<HirCall>(oldContext.GetHirCall(oldCall));
		var unchanged = original.WithDocument(libraryId, SourceText.From(library));
		Assert.NotSame(oldCall, ReadCall(unchanged, 5));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("call.defaults").Reuses > 0);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.bind.scalar").Reuses > 0);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(libraryId, SourceText.From(library.Replace("= 5", "= 7", StringComparison.Ordinal)), mode);
			var editedCall = ReadCall(edited, 7);
			Assert.NotSame(oldCall, editedCall);
			var editedHir = Assert.IsType<HirCall>(edited.GetAnalysis().BinderContext!.GetHirCall(editedCall));
			Assert.NotSame(oldHir.Id.Revision, editedHir.Id.Revision);
			Assert.True(edited.SemanticQueries.GetFamilyStatistics("call.defaults").Computations > 0);
			Assert.True(edited.SemanticQueries.GetFamilyStatistics("body.bind.scalar").Computations > 0);
			Assert.True(edited.SemanticQueries.GetFamilyStatistics("body.flow.call-plans").Computations > 0);
			Assert.True(edited.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations > 0);
		}

		Assert.Empty(oldCall.Arguments);
		Assert.Equal(5UL, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(original.GetAnalysis().BinderContext!.GetEffectiveCallArguments(oldCall))).Value);
		Assert.Same(oldHir, oldContext.GetHirCall(ReadCall(original, 5)));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A real tooling consumer observes both the reused semantic result and the
	/// runtime's reuse/computation events after an unchanged and an edited revision.
	/// </summary>
	[Fact]
	public void SemanticQueryReuseEmitsResultAndObservabilityEvent()
	{
		const string main = "int main() { return Read(); }";
		const string library = "int Read(int value = 5) { return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var libraryId = project.GetDocumentId("Lib.cvl");

		ulong ReadDefault(ProjectSnapshot snapshot)
		{
			Assert.Empty(snapshot.GetDocument(libraryId).GetDiagnostics());
			var context = snapshot.GetAnalysis().BinderContext!;
			var entry = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "Read");
			return Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(entry.Key))).Value;
		}

		Assert.Equal(5UL, ReadDefault(original));
		var callDefaultReuses = observer.Count("call.defaults", "reuse");
		var bindingReuses = observer.Count("body.bind.scalar", "reuse");
		var callDefaultComputations = observer.Count("call.defaults", "computed");

		var unchanged = original.WithDocument(libraryId, SourceText.From(library));
		Assert.Equal(5UL, ReadDefault(unchanged));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("call.defaults").Reuses > 0);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.bind.scalar").Reuses > 0);
		Assert.True(observer.Count("call.defaults", "reuse") > callDefaultReuses);
		Assert.True(observer.Count("body.bind.scalar", "reuse") > bindingReuses);

		var edited = original.WithDocument(libraryId, SourceText.From(library.Replace("= 5", "= 7", StringComparison.Ordinal)));
		Assert.Equal(7UL, ReadDefault(edited));
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("call.defaults").Computations > 0);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("body.bind.scalar").Computations > 0);
		Assert.True(observer.Count("call.defaults", "computed") > callDefaultComputations);
		GC.KeepAlive(original);
	}

	private sealed class SemanticQueryEventObserver : ICompilerObserver
	{
		private readonly List<(string Family, string Outcome)> _completed = [];

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Event != "semantic.query.completed")
				return;

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
				return;

			lock (_completed)
			{
				_completed.Add((family, value.Outcome ?? string.Empty));
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}

		public int Count(string family, string outcome)
		{
			lock (_completed)
			{
				return _completed.Count(item => item.Family == family && item.Outcome == outcome);
			}
		}
	}

	/// <summary>
	/// The return fact can be reused after a source shift, but the reported
	/// diagnostic must refer to the current declaration. Repair removes the error.
	/// </summary>
	[Fact]
	public void ReturnContractDiagnosticTracksEditedBody()
	{
		const string missing = "int Read() { val int value = 1; }\nint main() { return 0; }";
		using var fixture = TempProject.Create(("Main.cvl", missing));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var id = project.GetDocumentId("Main.cvl");
		var original = project.InitialSnapshot;
		var error = Assert.Single(original.GetDocument(id).GetDiagnostics().Where(d => d.Message.Contains("is missing a return statement.", StringComparison.Ordinal)));

		var shifted = original.WithDocument(id, SourceText.From("\n\n" + missing));
		var shiftedError = Assert.Single(shifted.GetDocument(id).GetDiagnostics().Where(d => d.Id == error.Id));
		Assert.NotEqual(error.Location, shiftedError.Location);
		Assert.True(shifted.SemanticQueries.GetFamilyStatistics("body.terminal-return").Reuses > 0);

		var corrected = shifted.WithDocument(id, SourceText.From(missing.Replace("val int value = 1;", "return 1;", StringComparison.Ordinal)));
		Assert.DoesNotContain(corrected.GetDocument(id).GetDiagnostics(), d => d.Id == error.Id);
		Assert.Contains(original.GetDocument(id).GetDiagnostics(), d => d.Id == error.Id);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A complete return-contract error is reused when its immutable diagnostic
	/// origins are unchanged, but not when the declaration span moves.
	/// </summary>
	[Fact]
	public void ReturnContractDiagnosticReusesWhenOriginsAreStable()
	{
		const string missing = "int Read() { val int value = 1; }\nint main() { return 0; }";
		using var fixture = TempProject.Create(("Main.cvl", missing));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var id = project.GetDocumentId("Main.cvl");
		var original = project.InitialSnapshot;
		var error = Assert.Single(original.GetDocument(id).GetDiagnostics().Where(d => d.Message.Contains("is missing a return statement.", StringComparison.Ordinal)));

		var unchanged = original.WithDocument(id, SourceText.From(missing));
		var unchangedError = Assert.Single(unchanged.GetDocument(id).GetDiagnostics().Where(d => d.Id == error.Id));
		Assert.Equal(error.Id, unchangedError.Id);
		Assert.Equal(error.Location.Span, unchangedError.Location.Span);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.return-contract").Reuses > 0);
		Assert.Equal(0L, unchanged.SemanticQueries.GetFamilyStatistics("body.return-contract").Computations);

		var shifted = unchanged.WithDocument(id, SourceText.From("\n\n" + missing));
		var shiftedError = Assert.Single(shifted.GetDocument(id).GetDiagnostics().Where(d => d.Id == error.Id));
		Assert.NotEqual(unchangedError.Location.Span, shiftedError.Location.Span);
		Assert.True(shifted.SemanticQueries.GetFamilyStatistics("body.return-contract").Computations > 0);

		var corrected = shifted.WithDocument(id, SourceText.From(missing.Replace("val int value = 1;", "return 1;", StringComparison.Ordinal)));
		Assert.DoesNotContain(corrected.GetDocument(id).GetDiagnostics(), d => d.Id == error.Id);
		GC.KeepAlive(original);
		GC.KeepAlive(unchanged);
	}

	/// <summary>
	/// The unchanged caller selects a newly introduced better overload and its
	/// default, then returns to the old conversion after removal. All revisions
	/// are independently usable; cold and uncached binding agree.
	/// </summary>
	[Fact]
	public void OverloadAdditionAndRemovalChangesUneditedCaller()
	{
		const string main = "int main() { return Read(1); }";
		const string library = "int Read(long value) { return 1; }";
		const string better = "\nint Read(int value, int mode = 5) { return 2; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var id = project.GetDocumentId("Lib.cvl");
		var original = project.InitialSnapshot;

		void AssertCall(ProjectSnapshot snapshot, bool exact)
		{
			var analysis = snapshot.GetAnalysis();
			var context = analysis.BinderContext!;
			var entry = Assert.Single(context.Facts.Calls.Where(pair => pair.Key.FunctionName == "Read"));
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var reads = context.GetBodyBindingReads(function);
			Assert.Contains(reads, read => read.Key is QueryRequest { Name: "call.resolve.visible" });
			Assert.Contains(reads, read => read.Key is QueryRequest { Name: "lookup.overload.visible" });
			if (exact)
				Assert.Contains(reads, read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			else
				Assert.DoesNotContain(reads, read => read.Key is QueryRequest { Name: "body.bind.scalar" });

			Assert.Single(reads, read => ScalarBodyBindingQueries.IsPlanInput(read.Key));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.call-plans" });
			Assert.Equal(exact ? "int" : "long", entry.Value.Parameters[0].Type.Name);
			Assert.Single(entry.Key.Arguments);
			var effectiveArguments = context.GetEffectiveCallArguments(entry.Key);
			Assert.Equal(exact ? 2 : 1, effectiveArguments.Count);
			if (exact)
				Assert.Equal(5UL, Assert.IsType<IntegerLiteralExpressionSyntax>(effectiveArguments[1]).Value);

			var body = Assert.IsType<HirBody>(context.GetHirBody(function));
			Assert.True(HirVerifier.IsValid(body));
			var call = Assert.IsType<HirCall>(context.GetHirCall(entry.Key));
			Assert.Same(call, Assert.Single(body.Operations.OfType<HirCall>()));
			Assert.Equal(context.GetSelectedCallableIdentity(entry.Value), call.Signature.Callable);
			Assert.Equal(1, call.WrittenArgumentCount);
			Assert.Equal(exact ? 2 : 1, call.Arguments.Length);
			Assert.Equal(exact ? TypeSymbol.Int.Identity : TypeSymbol.Long.Identity, call.Signature.Parameters[0].Type);

			if (exact)
			{
				var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
				Assert.Equal("5", omitted.Value.Value);
				Assert.Equal(1, omitted.Origin.DefaultParameter);
			}
			else
			{
				var converted = Assert.IsType<HirIntegerConversion>(body.GetOperation(call.Arguments[0]));
				Assert.Equal(TypeSymbol.Long.Identity, converted.Type);
				Assert.Empty(body.Operations.OfType<HirDefault>());
			}
		}

		AssertCall(original, false);
		var edited = original.WithDocument(id, SourceText.From(library + better));
		AssertCall(edited, true);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("call.resolve.visible").Computations > 0);
		var restored = edited.WithDocument(id, SourceText.From(library));
		AssertCall(restored, false);
		AssertCall(original, false);
		AssertCall(edited, true);

		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(library + better), mode);
			AssertCall(reference, true);
		}

		GC.KeepAlive(original);
	}

	/// <summary>
	/// The real workspace reuses a completed scalar flow result after an unrelated
	/// edit, and computes a changed body's diagnostics in every retention mode.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowReusesCompleteResultAcrossUnrelatedEdit()
	{
		const string main = "int main() { var int value; if (true) { value = 1; } return value; }";
		const string invalid = "int main() { var int value; if (false) { value = 1; } return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		IReadOnlyList<QueryDiagnostic> FlowDiagnostics(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(function => function.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(declaration);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			return flow.Diagnostics;
		}

		Assert.Empty(FlowDiagnostics(original));
		var edited = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }"));
		Assert.Empty(FlowDiagnostics(edited));
		Assert.True(edited.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);

		var mainId = project.GetDocumentId("Main.cvl");
		var changed = edited.WithDocument(mainId, SourceText.From(invalid));
		var diagnostics = FlowDiagnostics(changed);
		Assert.NotEmpty(diagnostics);
		Assert.True(changed.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations > 0);
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = edited.WithDocument(mainId, SourceText.From(invalid), mode);
			Assert.Equal(diagnostics.ToArray(), FlowDiagnostics(reference).ToArray());
		}

		Assert.Empty(FlowDiagnostics(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A mutable borrow is not an initialization guarantee. The complete
	/// flow query preserves the loop exit rule and diagnostics in all modes.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowPreservesLoopAndMutableBorrowRules()
	{
		const string main = "int main() { var int value; while (true) { value = 1; break; } Observe(refvar value); return value; }";
		const string invalid = "int main() { var int value; while (false) { value = 1; break; } Observe(refvar value); return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "void Observe(refvar int value) { }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		IReadOnlyList<QueryDiagnostic> ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var call = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "Observe");
			Assert.True(Assert.IsType<PointerTypeSymbol>(call.Value.Parameters[0].Type).IsMutable);
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.call-effects" });
			return flow.Diagnostics;
		}

		Assert.Empty(ReadFlow(original));
		var id = project.GetDocumentId("Main.cvl");
		var changed = original.WithDocument(id, SourceText.From(invalid));
		var diagnostics = ReadFlow(changed);
		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CVL4139");
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(invalid), mode);
			Assert.Equal(diagnostics.ToArray(), ReadFlow(reference).ToArray());
		}

		Assert.Empty(ReadFlow(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A complete definite-assignment error is reused across an unchanged
	/// revision only while its captured plan keeps the same diagnostic origins.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowDiagnosticReusesWhenPlanIsStable()
	{
		const string invalid = "int main() { var int value; while (false) { value = 1; break; } Observe(refvar value); return value; }";
		using var fixture = TempProject.Create(("Main.cvl", invalid), ("Lib.cvl", "void Observe(refvar int value) { }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var id = project.GetDocumentId("Main.cvl");
		var original = project.InitialSnapshot;

		QueryDiagnostic Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			return Assert.Single(flow.Diagnostics, diagnostic => diagnostic.Id == "CVL4139");
		}

		var first = Read(original);
		var unchanged = original.WithDocument(id, SourceText.From(invalid));
		var reused = Read(unchanged);
		Assert.Equal(first.Id, reused.Id);
		Assert.Equal(first.Message, reused.Message);
		Assert.Equal(first.Span, reused.Span);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);
		Assert.Equal(0L, unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations);

		var shifted = unchanged.WithDocument(id, SourceText.From("\n\n" + invalid));
		var shiftedDiagnostic = Read(shifted);
		Assert.NotEqual(first.Span, shiftedDiagnostic.Span);
		Assert.True(shifted.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations > 0);

		GC.KeepAlive(original);
		GC.KeepAlive(unchanged);
	}

	/// <summary>
	/// A complete definite-assignment error stays stable for unchanged consumer
	/// source, but a serialized producer replacement changes the body environment
	/// and forces a fresh complete result with the same diagnostic origins.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowDiagnosticTracksSerializedPackageReplacement()
	{
		const string source = "using FlowProducer; int main() { var int value; while (false) { value = 1; break; } Observe(refvar value); return value; }";
		var metadata = new Cvolo.Packaging.PackageApiMetadata
		{
			Units =
			[
				new Cvolo.Packaging.PackageApiUnit
				{
					Namespace = "FlowProducer",
					Functions =
					[
						new Cvolo.Packaging.PackageApiFunction
						{
							Name = "Observe",
							ReturnType = "void",
							Parameters = [new Cvolo.Packaging.PackageApiParameter("refvar int", "value")]
						}
					]
				}
			]
		};
		var (original, document) = ExternalPackageToolingFixture.Create(source, metadata, "FlowProducer");
		var package = Assert.Single(original.ExternalUnits);

		QueryDiagnostic Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			return Assert.Single(flow.Diagnostics, diagnostic => diagnostic.Id == "CVL4139");
		}

		var first = Read(original);
		var unchanged = original.WithDocument(document.Id, document.Text);
		var reused = Read(unchanged);
		Assert.Equal(first.Id, reused.Id);
		Assert.Equal(first.Message, reused.Message);
		Assert.Equal(first.Span, reused.Span);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);
		Assert.Equal(0L, unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations);

		var currentDocument = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
		var replaced = ProjectSnapshot.CreateOwned(original.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = currentDocument },
			[package.CreateIndependentUnit() with { ArtifactFingerprint = "replacement-producer" }],
			previous: unchanged,
			queryMode: QueryCacheMode.Warm);
		var replacement = Read(replaced);
		Assert.Equal(first.Id, replacement.Id);
		Assert.Equal(first.Span, replacement.Span);
		Assert.True(replaced.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations > 0);

		GC.KeepAlive(original);
		GC.KeepAlive(unchanged);
	}

	/// <summary>
	/// A field added to a different document changes the whole-value coverage
	/// of an unchanged caller. The original revision and all cache modes agree
	/// with their respective declaration shape.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowTracksChangedAggregateFields()
	{
		const string main = "int main() { var Pair pair; pair.First = 1; Observe(pair); return 0; }";
		const string library = "struct Pair { int First; } void Observe(Pair value) { }";
		const string expanded = "struct Pair { int First; int Second; } void Observe(Pair value) { }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Lib.cvl");

		IReadOnlyList<QueryDiagnostic> ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.aggregate-coverage" });
			return flow.Diagnostics;
		}

		Assert.Empty(ReadFlow(original));
		var unchanged = original.WithDocument(id, SourceText.From(library));
		Assert.Empty(ReadFlow(unchanged));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);

		var changed = original.WithDocument(id, SourceText.From(expanded));
		var diagnostics = ReadFlow(changed);
		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CVL4139");
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(expanded), mode);
			Assert.Equal(diagnostics.ToArray(), ReadFlow(reference).ToArray());
		}

		Assert.Empty(ReadFlow(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Adding an enum variant invalidates the full flow result of an unchanged
	/// switch. The original snapshot still has the exhaustive coverage fact.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowTracksChangedSwitchVariants()
	{
		const string main = "int Read(Choice choice) { var int value; switch (choice) { case First: value = 1; break; case Second: value = 2; break; } return value; } int main() { return 0; }";
		const string library = "enum Choice : byte { First, Second }";
		const string expanded = "enum Choice : byte { First, Second, Third }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Lib.cvl");

		IReadOnlyList<QueryDiagnostic> ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "Read"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.switch-exhaustiveness" });
			return flow.Diagnostics;
		}

		Assert.Empty(ReadFlow(original));
		var unchanged = original.WithDocument(id, SourceText.From(library));
		Assert.Empty(ReadFlow(unchanged));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);
		var changed = original.WithDocument(id, SourceText.From(expanded));
		var diagnostics = ReadFlow(changed);
		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CVL4139");
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(expanded), mode);
			Assert.Equal(diagnostics.ToArray(), ReadFlow(reference).ToArray());
		}

		Assert.Empty(ReadFlow(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Explicit and contextual union initializers establish the same active
	/// variant. Editing only the selected variant changes the diagnostic while
	/// the original snapshot remains valid.
	/// </summary>
	[Theory]
	[InlineData("Choice { A = 1 }", "Choice { B = 1 }")]
	[InlineData("(A: 1)", "(B: 1)")]
	public void ClosedBodyFlowTracksInitializerVariant(string initializer, string replacement)
	{
		var main = $"int main() {{ var Choice value = {initializer}; return value.A; }}";
		var invalid = $"int main() {{ var Choice value = {replacement}; return value.A; }}";
		const string library = "union Choice { int A; int B; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		IReadOnlyList<QueryDiagnostic> ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.tagged-union" });
			return flow.Diagnostics;
		}

		Assert.Empty(ReadFlow(original));
		var unchanged = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From(library));
		Assert.Empty(ReadFlow(unchanged));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);

		var id = project.GetDocumentId("Main.cvl");
		var changed = original.WithDocument(id, SourceText.From(invalid));
		var diagnostics = ReadFlow(changed);
		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CVL1607");
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(invalid), mode);
			Assert.Equal(diagnostics.ToArray(), ReadFlow(reference).ToArray());
		}

		Assert.Empty(ReadFlow(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A global keeps its spelling but changes its finite semantic type. The
	/// complete flow query must use the new shape, not the old lookup winner.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowTracksGlobalTypeReplacement()
	{
		const string main = "int main() { return Value; }";
		const string library = "global var int Value = 1;";
		const string changedLibrary = "global var byte Value = 1;";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Lib.cvl");

		IReadOnlyList<QueryDiagnostic> ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "lookup.global.visible" });
			return flow.Diagnostics;
		}

		Assert.Empty(ReadFlow(original));
		var unchanged = original.WithDocument(id, SourceText.From(library));
		Assert.Empty(ReadFlow(unchanged));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);

		var changed = original.WithDocument(id, SourceText.From(changedLibrary));
		Assert.Empty(ReadFlow(changed));
		Assert.True(changed.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations > 0);
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(changedLibrary), mode);
			Assert.Equal(ReadFlow(changed).ToArray(), ReadFlow(reference).ToArray());
		}

		Assert.Empty(ReadFlow(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A mutable local reference keeps the original solver's provenance.
	/// The complete result is reusable without retaining the original symbols.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowReusesLocalReferenceAnalysis()
	{
		const string main = "int main() { var int value = 1; refvar current = ref value; current = 2; return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Lib.cvl");

		QueryDependency ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Empty(flow.Diagnostics);
			return Assert.Single(flow.Reads.Where(read => read.Key is QueryRequest { Name: "body.flow.complete" }));
		}

		var first = ReadFlow(original);
		var changed = original.WithDocument(id, SourceText.From("int Helper() { return 2; }"));
		Assert.Same(first.Stamp, ReadFlow(changed).Stamp);
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From("int Helper() { return 2; }"), mode);
			Assert.NotSame(first.Stamp, ReadFlow(reference).Stamp);
		}

		GC.KeepAlive(original);
	}

	/// <summary>
	/// A finite back edge through a pointer must not prevent reuse. Changing
	/// the pointed-to declaration's shape changes the complete body evidence.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowTracksRecursivePointerShape()
	{
		const string main = "int Read(Node node) { return node.Value; } int main() { return 0; }";
		const string library = "struct Node { int Value; Node* Next; }";
		const string changedLibrary = "struct Node { int Value; Node* Next; int Extra; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Lib.cvl");

		(QueryDependency Result, QueryDependency Input) ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "Read"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Empty(flow.Diagnostics);
			var result = Assert.Single(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			var input = Assert.Single(flow.Reads, read => ClosedBodyFlowQueries.IsPlanInput(read.Key));
			return (result, input);
		}

		var first = ReadFlow(original);
		var unchanged = original.WithDocument(id, SourceText.From(library));
		Assert.Same(first.Result.Stamp, ReadFlow(unchanged).Result.Stamp);
		Assert.Same(first.Input.Stamp, ReadFlow(unchanged).Input.Stamp);
		var changed = original.WithDocument(id, SourceText.From(changedLibrary));
		var replacement = ReadFlow(changed);
		Assert.Equal(first.Result.Key, replacement.Result.Key);
		Assert.Equal(first.Input.Key, replacement.Input.Key);
		Assert.NotSame(first.Input.Stamp, replacement.Input.Stamp);
		Assert.NotSame(first.Result.Stamp, replacement.Result.Stamp);
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(changedLibrary), mode);
			Assert.Equal(replacement.Result.Key, ReadFlow(reference).Result.Key);
		}

		Assert.Same(first.Result.Stamp, ReadFlow(original).Result.Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Iteration binding and ternary expressions participate in complete body
	/// reuse. A changed expression must compute a new result in every cache mode.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowReusesIterationAndConditionalExpressions()
	{
		const string main = "int main() { int[2] values = { 1, 2 }; var int sum = 0; foreach (val item in values) { sum = sum + item; } return true ? sum : 0; }";
		const string editedMain = "int main() { int[2] values = { 1, 2 }; var int sum = 0; foreach (val item in values) { sum = sum + item; } return false ? sum : 0; }";
		const string library = "int Helper() { return 1; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		(QueryDependency Result, QueryDependency Input) ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Empty(flow.Diagnostics);
			var result = Assert.Single(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			var input = Assert.Single(flow.Reads, read => ClosedBodyFlowQueries.IsPlanInput(read.Key));
			return (result, input);
		}

		var first = ReadFlow(original);
		var unchanged = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }"));
		Assert.Same(first.Result.Stamp, ReadFlow(unchanged).Result.Stamp);
		Assert.Same(first.Input.Stamp, ReadFlow(unchanged).Input.Stamp);
		var id = project.GetDocumentId("Main.cvl");
		var changed = original.WithDocument(id, SourceText.From(editedMain));
		var current = ReadFlow(changed);
		Assert.Equal(first.Result.Key, current.Result.Key);
		Assert.Equal(first.Input.Key, current.Input.Key);
		Assert.NotSame(first.Input.Stamp, current.Input.Stamp);
		Assert.NotSame(first.Result.Stamp, current.Result.Stamp);
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(editedMain), mode);
			Assert.Equal(current.Result.Key, ReadFlow(reference).Result.Key);
		}

		Assert.Same(first.Result.Stamp, ReadFlow(original).Result.Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// A nested lambda keeps its own active-variant flow. Editing its body
	/// changes the enclosing complete result without changing older snapshots.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowTracksLambdaVariantReads()
	{
		const string main = "int main() { Reader reader = () => { var value = Choice { A = 1 }; return value.A; }; return 0; }";
		const string invalid = "int main() { Reader reader = () => { var value = Choice { B = 1 }; return value.A; }; return 0; }";
		const string library = "delegate int Reader(); union Choice { int A; int B; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		IReadOnlyList<QueryDiagnostic> ReadFlow(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name == "main"));
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			return flow.Diagnostics;
		}

		var first = ReadFlow(original);
		Assert.Empty(first);
		var unchanged = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From(library));
		Assert.Empty(ReadFlow(unchanged));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("body.flow.complete").Reuses > 0);

		var id = project.GetDocumentId("Main.cvl");
		var changed = original.WithDocument(id, SourceText.From(invalid));
		var diagnostics = ReadFlow(changed);
		Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CVL1607");
		foreach (var mode in new[] { QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var reference = original.WithDocument(id, SourceText.From(invalid), mode);
			Assert.Equal(diagnostics.ToArray(), ReadFlow(reference).ToArray());
		}

		Assert.Empty(ReadFlow(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Retention modes alone cannot detect an incorrect immutable adapter.
	/// Compare the actual published result against a fresh binder-local walk,
	/// including error locations and active-variant diagnostics.
	/// </summary>
	[Theory]
	[InlineData("int main() { var int value; if (false) { value = 1; } return value; }", "CVL4139")]
	[InlineData("int main() { var int value; if (true) { value = 1; } return value; }", null)]
	[InlineData("struct Pair { int A; int B; } int main() { var Pair pair; pair.A = 1; return pair.B; }", "CVL4139")]
	[InlineData("union Choice { int A; int B; } int main() { var value = Choice { B = 1 }; return value.A; }", "CVL1607")]
	[InlineData("union Choice { int A; int B; } int main() { var value = Choice { A = 1 }; return value.A; }", null)]
	[InlineData("delegate int Reader(); union Choice { int A; int B; } int main() { Reader reader = () => { var value = Choice { B = 1 }; return value.A; }; return 0; }", "CVL1607")]
	[InlineData("int main() { int[2] values = { 1, 2 }; var int sum = 0; foreach (val item in values) { sum = sum + item; } return true ? sum : 0; }", null)]
	public void ClosedBodyFlowAgreesWithRevisionLocalSolver(string source, string? expectedId)
	{
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var context = snapshot.GetAnalysis().BinderContext!;
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var published = context.GetBodyFlowAnalysis(function);
		Assert.NotNull(published);
		Assert.Contains(published.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });

		var unit = Assert.Single(context.FileContexts, pair => Path.GetFileName(pair.Value.FilePath) == "Main.cvl").Key;
		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		try
		{
			context.CurrentUnit = unit;
			context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
			var local = new DefiniteAssignmentAnalyzer(context).AnalyzeRevisionLocal(function);
			Assert.DoesNotContain(local.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			Assert.Equal(local.Diagnostics.ToArray(), published.Diagnostics.ToArray());
			if (expectedId is null)
				Assert.Empty(published.Diagnostics);
			else
				Assert.Contains(published.Diagnostics, diagnostic => diagnostic.Id == expectedId);
		}
		finally
		{
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}
	}

	/// <summary>
	/// An unresolved call is not a bound call plan. Its existing recovery flow
	/// remains available, and an invalid readonly borrow must not be promoted
	/// to a mutable parameter effect.
	/// </summary>
	[Fact]
	public void UnresolvedBorrowCallRetainsRevisionLocalFlow()
	{
		const string main = "int main() { var int value; Observe(ref value); return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "void Observe(refvar int value) { }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var context = project.InitialSnapshot.GetAnalysis().BinderContext!;
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var flow = context.GetBodyFlowAnalysis(function);
		Assert.NotNull(flow);
		Assert.DoesNotContain(context.Facts.Calls, pair => pair.Key.FunctionName == "Observe");
		Assert.DoesNotContain(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
		Assert.Contains(flow.Diagnostics, diagnostic => diagnostic.Id == "CVL4139");
	}

	/// <summary>
	/// Distinct registered overloads have distinct logical body identities.
	/// Editing one body replaces only its own input and leaves the other result
	/// reusable, even when the two declarations are in the same document.
	/// </summary>
	[Fact]
	public void ClosedBodyFlowSeparatesOverloadInputs()
	{
		const string source = "int Read(int value) { return 1; } int Read(bool value) { return 2; } int main() { return 0; }";
		const string editedSource = "int Read(int value) { return 3; } int Read(bool value) { return 2; } int main() { return 0; }";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		(QueryDependency Result, QueryDependency Input) ReadFlow(ProjectSnapshot snapshot, string parameterType)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys,
				declaration => declaration.Name == "Read" && declaration.Parameters[0].Type == parameterType);
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Empty(flow.Diagnostics);
			return (Assert.Single(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" }),
				Assert.Single(flow.Reads, read => ClosedBodyFlowQueries.IsPlanInput(read.Key)));
		}

		var integer = ReadFlow(original, "int");
		var boolean = ReadFlow(original, "bool");
		Assert.NotEqual(integer.Result.Key, boolean.Result.Key);
		Assert.NotEqual(integer.Input.Key, boolean.Input.Key);

		var changed = original.WithDocument(project.GetDocumentId("Main.cvl"), SourceText.From(editedSource));
		var updated = ReadFlow(changed, "int");
		var retained = ReadFlow(changed, "bool");
		Assert.Equal(integer.Result.Key, updated.Result.Key);
		Assert.Equal(integer.Input.Key, updated.Input.Key);
		Assert.NotSame(integer.Input.Stamp, updated.Input.Stamp);
		Assert.NotSame(integer.Result.Stamp, updated.Result.Stamp);
		Assert.Same(boolean.Input.Stamp, retained.Input.Stamp);
		Assert.Same(boolean.Result.Stamp, retained.Result.Stamp);
		Assert.Same(integer.Result.Stamp, ReadFlow(original, "int").Result.Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// The reused binding result publishes a fresh symbol for the current
	/// declaration. Global shadowing remains legal; duplicate locals do not.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingReusesAndReattachesCurrentLocals()
	{
		const string main = "int main() { val int value = 1; return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Lib.cvl");

		(Cvolo.Core.AST.Declarations.VariableDeclarationSyntax Declaration, Cvolo.Analysis.Symbols.VariableSymbol Symbol, QueryDependency Binding) Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[0]);
			var symbol = context.VariableSymbols[local];
			Assert.True(symbol.IsExplicitVal);
			Assert.True(symbol.IsInitialized);
			Assert.False(symbol.IsMutable);
			Assert.Equal("int", symbol.Type.Name);
			var binding = Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			return (local, symbol, binding);
		}

		var first = Read(original);
		AssertMode(original, BodyBindingMode.PublishedPlan, false);
		var unchanged = original.WithDocument(id, SourceText.From("int Helper() { return 2; }"));
		var reused = Read(unchanged);
		AssertMode(unchanged, BodyBindingMode.ReplayedPlan, false);
		Assert.Equal(first.Binding.Key, reused.Binding.Key);
		Assert.Same(first.Binding.Stamp, reused.Binding.Stamp);
		Assert.NotSame(first.Declaration, reused.Declaration);
		Assert.NotSame(first.Symbol, reused.Symbol);

		var shadowed = original.WithDocument(id, SourceText.From("global var int value = 1;"));
		Assert.Same(first.Binding.Stamp, Read(shadowed).Binding.Stamp);
		Assert.Empty(shadowed.GetDocument(project.GetDocumentId("Main.cvl")).GetDiagnostics());

		var mainId = project.GetDocumentId("Main.cvl");
		var conflict = original.WithDocument(mainId, SourceText.From("int main() { val int value = 1; val int value = 2; return value; }"));
		var conflictContext = conflict.GetAnalysis().BinderContext!;
		var function = Assert.Single(conflictContext.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var rejected = Assert.Single(conflictContext.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		Assert.Equal(first.Binding.Key, rejected.Key);
		Assert.NotSame(first.Binding.Stamp, rejected.Stamp);
		var diagnostics = conflict.GetDocument(project.GetDocumentId("Main.cvl")).GetDiagnostics();
		Assert.Contains(diagnostics, diagnostic => diagnostic.Message.Contains("already declared in this scope", StringComparison.Ordinal));
		AssertMode(conflict, BodyBindingMode.Ordinary, true);
		Assert.Same(first.Symbol, Read(original).Symbol);
		AssertMode(original, BodyBindingMode.PublishedPlan, false);
		GC.KeepAlive(original);

		static void AssertMode(ProjectSnapshot snapshot, BodyBindingMode expected, bool hasErrors)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
			var observation = context.GetBodyBindingObservation(declaration);
			Assert.NotNull(observation);
			Assert.Equal(expected, observation.Mode);
			Assert.Equal(hasErrors, observation.HasNewErrors);
		}
	}

	/// <summary>
	/// Reused body binding restores the canonical operation descriptors on
	/// the current syntax. An illegal assignment uses the ordinary validator.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingRestoresCanonicalBinaryOperations()
	{
		const string main = "int main() { var int value = 1 + 2; value = value * 3; return value - 1; }";
		const string invalid = "int main() { val int value = 1 + 2; value = value * 3; return value - 1; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;

		QueryDependency Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[0]);
			var addition = Assert.IsType<BinaryExpressionSyntax>(local.Initializer);
			var statement = Assert.IsType<Cvolo.Core.AST.Statements.ExpressionStatementSyntax>(function.Body.Statements[1]);
			var assignment = Assert.IsType<BinaryExpressionSyntax>(statement.Expression);
			var multiply = Assert.IsType<BinaryExpressionSyntax>(assignment.Right);
			var result = Assert.IsType<Cvolo.Core.AST.Statements.ReturnStatementSyntax>(function.Body.Statements[2]);
			var subtract = Assert.IsType<BinaryExpressionSyntax>(result.Expression);

			foreach (var binary in new[] { addition, multiply, subtract })
			{
				var operation = context.Facts.BinaryExpressions[binary];
				Assert.Same(binary, operation.Syntax);
				Assert.Equal(BuiltinBinaryOperatorKind.IntegerArithmetic, operation.BuiltinOperatorKind);
				Assert.True(operation.IsSuccess);
				Assert.Equal("int", operation.ResultType!.Name);
			}

			Assert.Equal(BuiltinBinaryOperatorKind.Assignment, context.Facts.BinaryExpressions[assignment].BuiltinOperatorKind);
			return Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		}

		var first = Read(original);
		var unchanged = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }"));
		Assert.Same(first.Stamp, Read(unchanged).Stamp);

		var id = project.GetDocumentId("Main.cvl");
		var changed = original.WithDocument(id, SourceText.From(invalid));
		Assert.NotSame(first.Stamp, Read(changed).Stamp);
		Assert.Contains(changed.GetDocument(id).GetDiagnostics(), diagnostic =>
			diagnostic.Message.Contains("Cannot assign to immutable variable", StringComparison.Ordinal));
		Assert.Same(first.Stamp, Read(original).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Sibling blocks may reuse local names, but a nested declaration cannot
	/// shadow a visible local. Loop initializers have their own lexical scope.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingPreservesNestedLexicalScopes()
	{
		const string main = "int main() { var int total = 0; if (true) { int item = 1; total = total + item; } else { int item = 2; total = total + item; } while (total < 3) { int step = 1; total = total + step; break; } for (var int i = 0; i < 2; i = i + 1) { int item = i; total = total + item; } int i = 5; return total + i; }";
		const string invalid = "int main() { var int total = 0; if (true) { int total = 1; } return total; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Main.cvl");

		QueryDependency Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var locals = context.VariableSymbols.Where(pair => pair.Key.Name == "item").ToArray();
			Assert.Equal(3, locals.Length);
			Assert.All(locals, pair => Assert.Equal("int", pair.Value.Type.Name));
			Assert.Equal(3, locals.Select(pair => pair.Value).Distinct(ReferenceEqualityComparer.Instance).Count());
			Assert.Empty(snapshot.GetDocument(id).GetDiagnostics());
			return Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		}

		var first = Read(original);
		var unchanged = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }"));
		Assert.Same(first.Stamp, Read(unchanged).Stamp);
		var changed = original.WithDocument(id, SourceText.From(invalid));
		var context = changed.GetAnalysis().BinderContext!;
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var rejected = Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		Assert.Equal(first.Key, rejected.Key);
		Assert.NotSame(first.Stamp, rejected.Stamp);
		Assert.Contains(changed.GetDocument(id).GetDiagnostics(), diagnostic =>
			diagnostic.Message.Contains("already declared in this scope", StringComparison.Ordinal));
		Assert.Same(first.Stamp, Read(original).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Scalar argument typing follows lexical scopes and preserves nested call
	/// order. Default changes invalidate an unedited caller in every cache mode.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingReusesComputedCallArguments()
	{
		const string main = "int main() { int value = 1; var int result = 0; { int item = 2; result = Read(Next(value + item)); } return result; }";
		const string library = "int Next(int value) { return value; } int Read(int value, int mode = 5) { return value + mode; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var libraryId = project.GetDocumentId("Lib.cvl");

		QueryDependency Read(ProjectSnapshot snapshot, ulong expected)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var outer = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "Read");
			var inner = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "Next");
			Assert.Same(inner.Key, outer.Key.Arguments[0]);
			Assert.Equal(1, outer.Key.WrittenArgumentCount);
			Assert.Single(outer.Key.Arguments);
			var effectiveArguments = context.GetEffectiveCallArguments(outer.Key);
			Assert.Equal(2, effectiveArguments.Count);
			Assert.Same(inner.Key, effectiveArguments[0]);
			Assert.Equal(expected, Assert.IsType<IntegerLiteralExpressionSyntax>(effectiveArguments[1]).Value);
			var addition = Assert.IsType<BinaryExpressionSyntax>(Assert.Single(inner.Key.Arguments));
			Assert.Equal(BuiltinBinaryOperatorKind.IntegerArithmetic, context.Facts.BinaryExpressions[addition].BuiltinOperatorKind);
			Assert.Same(context.Globals.Lookup(inner.Value.Name), inner.Value);
			Assert.Same(context.Globals.Lookup(outer.Value.Name), outer.Value);
			Assert.Empty(snapshot.GetDocument(project.GetDocumentId("Main.cvl")).GetDiagnostics());
			return Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		}

		var first = Read(original, 5);
		var unrelated = original.WithDocument(libraryId, SourceText.From(library + " int Helper() { return 1; }"));
		Assert.Same(first.Stamp, Read(unrelated, 5).Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(libraryId, SourceText.From(library.Replace("= 5", "= 7", StringComparison.Ordinal)), mode);
			var changed = Read(edited, 7);
			Assert.Equal(first.Key, changed.Key);
			Assert.NotSame(first.Stamp, changed.Stamp);
		}

		Assert.Same(first.Stamp, Read(original, 5).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Completed body warnings are reproduced from the ordinary producer,
	/// reattached to the current source and invalidated by semantic or span edits.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingReplaysWarningsAtCurrentSourceOrigin()
	{
		const string main = "int main() { QueryNotify(); return 0; }";
		const string library = "[MustUse(\"first\")] void QueryNotify() { }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");
		var libId = project.GetDocumentId("Lib.cvl");

		QueryDependency Read(ProjectSnapshot snapshot, string? expected)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
			var diagnostics = snapshot.GetDocument(mainId).GetDiagnostics();
			if (expected is null)
			{
				Assert.Empty(diagnostics);
			}
			else
			{
				var warning = Assert.Single(diagnostics);
				Assert.Equal(Cvolo.Core.Diagnostics.DiagnosticIds.MustUseIgnoredWarning, warning.Id);
				Assert.Contains(expected, warning.Message, StringComparison.Ordinal);
				Assert.Equal(snapshot.GetDocument(mainId).Text.ToString().IndexOf("QueryNotify()", StringComparison.Ordinal), warning.Location.Span.Start);
			}

			return Assert.Single(context.GetBodyBindingReads(declaration), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		}

		var first = Read(original, "first");
		var shifted = original.WithDocument(mainId, SourceText.From("\n" + main));
		Assert.Same(first.Stamp, Read(shifted, "first").Stamp);
		var innerEdit = original.WithDocument(mainId, SourceText.From(main.Replace("{ ", "{  ", StringComparison.Ordinal)));
		Assert.NotSame(first.Stamp, Read(innerEdit, "first").Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var changed = original.WithDocument(libId, SourceText.From(library.Replace("first", "second", StringComparison.Ordinal)), mode);
			Assert.NotSame(first.Stamp, Read(changed, "second").Stamp);
			var removed = changed.WithDocument(libId, SourceText.From("void QueryNotify() { }"), mode);
			Read(removed, null);
		}

		Assert.Same(first.Stamp, Read(original, "first").Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Canonical publication accepts finite signature storage, not just scalar
	/// parameters and results. The body slot remains stable across signature
	/// shape changes that do not change the registered overload name.
	/// </summary>
	[Theory]
	[InlineData("void QueryBody() { return; }", false)]
	[InlineData("void QueryBody(refvar int item) { item = 2; }", false)]
	[InlineData("QueryPayload QueryBody(QueryPayload item) { return item; }", true)]
	[InlineData("int QueryBody(QueryPayload item) { return item.Value; }", true)]
	public void CanonicalBindingReusesFiniteCallableSignatures(string callable, bool usesAggregate)
	{
		const string library = "struct QueryPayload { public int Value; }";
		const string expanded = "struct QueryPayload { public int Value; public int Extra; }";
		using var fixture = TempProject.Create(("Main.cvl", callable + " int main() { return 0; }"), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Main.cvl");
		var libId = project.GetDocumentId("Lib.cvl");

		QueryDependency Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "QueryBody");
			Assert.Empty(snapshot.GetDocument(id).GetDiagnostics());
			var dependency = Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			if (snapshot.SemanticQueries.Mode != QueryCacheMode.Uncached)
			{
				Assert.True(snapshot.SemanticQueries.TryGet(Assert.IsType<QueryRequest>(dependency.Key), out var entry));
				Assert.Equal(QueryResultStatus.Success, entry.Status);
			}

			return dependency;
		}

		var first = Read(original);
		var unrelated = original.WithDocument(libId, SourceText.From(library + " int Helper() { return 1; }"));
		Assert.Same(first.Stamp, Read(unrelated).Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(libId, SourceText.From(expanded), mode);
			var current = Read(edited);
			Assert.Equal(first.Key, current.Key);
			if (usesAggregate || mode != QueryCacheMode.Warm)
				Assert.NotSame(first.Stamp, current.Stamp);
			else
				Assert.Same(first.Stamp, current.Stamp);
		}

		Assert.Same(first.Stamp, Read(original).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Fixed-array binding retains concrete extents and element types, while
	/// current locals and index expressions use the actual revision's syntax.
	/// </summary>
	[Theory]
	[InlineData("int[3] values = { 1, 2, 3 };", "int[4] values = { 1, 2, 3, 4 };")]
	[InlineData("var int[3] values(42);", "var int[4] values(42);")]
	public void ScalarBodyBindingTracksFixedArrayShape(string declaration, string editedDeclaration)
	{
		var main = "int main() { " + declaration + " return values[1] + 1; }";
		var editedMain = "int main() { " + editedDeclaration + " return values[1] + 1; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");

		(QueryDependency Binding, Cvolo.Analysis.Symbols.VariableSymbol Symbol) Read(ProjectSnapshot snapshot, int expectedSize)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[0]);
			var symbol = context.VariableSymbols[local];
			var array = Assert.IsType<Cvolo.Analysis.Symbols.Collections.ArrayTypeSymbol>(symbol.Type);
			Assert.Equal(expectedSize, array.Size);
			Assert.Equal("int", array.ElementType.Name);
			var ret = Assert.IsType<Cvolo.Core.AST.Statements.ReturnStatementSyntax>(function.Body.Statements[1]);
			var operation = context.Facts.BinaryExpressions[Assert.IsType<BinaryExpressionSyntax>(ret.Expression)];
			Assert.Equal(BuiltinBinaryOperatorKind.IntegerArithmetic, operation.BuiltinOperatorKind);
			Assert.Empty(snapshot.GetDocument(mainId).GetDiagnostics());
			return (Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" }), symbol);
		}

		var first = Read(original, 3);
		var unchanged = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }"));
		var reused = Read(unchanged, 3);
		Assert.Same(first.Binding.Stamp, reused.Binding.Stamp);
		Assert.NotSame(first.Symbol, reused.Symbol);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(mainId, SourceText.From(editedMain), mode);
			var replacement = Read(edited, 4);
			Assert.Equal(first.Binding.Key, replacement.Binding.Key);
			Assert.NotSame(first.Binding.Stamp, replacement.Binding.Stamp);
		}

		Assert.Same(first.Symbol, Read(original, 3).Symbol);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Mixed array elements remain on the ordinary diagnostic-producing path.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingRejectsMixedArrayElements()
	{
		const string main = "int main() { int[2] values = { 1, true }; return values[0]; }";
		using var fixture = TempProject.Create(("Main.cvl", main));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		Assert.Contains(snapshot.GetDocument(project.GetDocumentId("Main.cvl")).GetDiagnostics(), diagnostic =>
			diagnostic.Message.Contains("Array elements must have the same type", StringComparison.Ordinal));
	}

	/// <summary>
	/// A reused nominal binding references the current registered structure.
	/// Adding a field invalidates an unchanged caller's complete initializer.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingRemapsCurrentStructureAndTracksFields()
	{
		const string main = "int main() { var point = Point { X = 1, Y = 2 }; return point.X + point.Y; }";
		const string library = "public struct Point { public int X; public int Y; }";
		const string expanded = "public struct Point { public int X; public int Y; public int Z; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");

		(QueryDependency Binding, QueryDependency Input, Cvolo.Analysis.Symbols.Structs.StructTypeSymbol Type) Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[0]);
			var type = Assert.IsType<Cvolo.Analysis.Symbols.Structs.StructTypeSymbol>(context.VariableSymbols[local].Type);
			Assert.Same(context.StructTypes[type.Name], type);
			Assert.Equal(2, type.Fields.Count);
			Assert.Empty(snapshot.GetDocument(mainId).GetDiagnostics());
			var reads = context.GetBodyBindingReads(function);
			return (Assert.Single(reads, read => read.Key is QueryRequest { Name: "body.bind.scalar" }),
				Assert.Single(reads, read => ScalarBodyBindingQueries.IsPlanInput(read.Key)), type);
		}

		var first = Read(original);
		var unrelated = original.WithDocument(libraryId, SourceText.From(library + " int Helper() { return 1; }"));
		var reused = Read(unrelated);
		Assert.Same(first.Binding.Stamp, reused.Binding.Stamp);
		Assert.Same(first.Input.Stamp, reused.Input.Stamp);
		Assert.NotSame(first.Type, reused.Type);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(libraryId, SourceText.From(expanded), mode);
			var context = edited.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var reads = context.GetBodyBindingReads(function);
			Assert.DoesNotContain(reads, read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			var unavailable = Assert.Single(reads, read => ScalarBodyBindingQueries.IsPlanInput(read.Key));
			Assert.Equal(first.Input.Key, unavailable.Key);
			Assert.NotSame(first.Input.Stamp, unavailable.Stamp);
			Assert.Contains(edited.GetDocument(mainId).GetDiagnostics(), diagnostic =>
				diagnostic.Message.Contains("Missing initializer for field 'Z'", StringComparison.Ordinal));

			var repaired = edited.WithDocument(libraryId, SourceText.From(library), mode);
			var recovered = Read(repaired);
			Assert.Equal(first.Binding.Key, recovered.Binding.Key);
			Assert.Equal(first.Input.Key, recovered.Input.Key);
			Assert.NotSame(unavailable.Stamp, recovered.Input.Stamp);
		}

		var retained = Read(original);
		Assert.Same(first.Type, retained.Type);
		Assert.Same(first.Binding.Stamp, retained.Binding.Stamp);
		Assert.Same(first.Input.Stamp, retained.Input.Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Bare typed and var aggregate locals permit projection writes, while
	/// explicit val locals retain the ordinary read-only-path diagnostic.
	/// </summary>
	[Theory]
	[InlineData("Point point = Point { X = 1 };", "val Point point = Point { X = 1 };", "point.X")]
	[InlineData("var Point point = Point { X = 1 };", "val Point point = Point { X = 1 };", "point.X")]
	[InlineData("int[2] values = { 1, 2 };", "val int[2] values = { 1, 2 };", "values[0]")]
	[InlineData("var int[2] values = { 1, 2 };", "val int[2] values = { 1, 2 };", "values[0]")]
	public void ScalarBodyBindingPreservesAggregateWriteCapabilities(string declaration, string immutableDeclaration, string target)
	{
		const string library = "public struct Point { public int X; }";
		var main = "int main() { " + declaration + " " + target + " = 3; return " + target + "; }";
		var invalid = "int main() { " + immutableDeclaration + " " + target + " = 3; return " + target + "; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");

		QueryDependency Read(ProjectSnapshot snapshot, bool writable)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var statement = Assert.IsType<Cvolo.Core.AST.Statements.ExpressionStatementSyntax>(function.Body.Statements[1]);
			var assignment = Assert.IsType<BinaryExpressionSyntax>(statement.Expression);
			var operation = context.Facts.BinaryExpressions[assignment];
			Assert.Same(assignment, operation.Syntax);
			Assert.Equal(BuiltinBinaryOperatorKind.Assignment, operation.BuiltinOperatorKind);
			Assert.Equal("int", operation.ResultType!.Name);

			var diagnostics = snapshot.GetDocument(mainId).GetDiagnostics();
			if (writable)
				Assert.Empty(diagnostics);
			else
				Assert.Contains(diagnostics, diagnostic => diagnostic.Message.Contains("immutable access path", StringComparison.Ordinal));

			return Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		}

		var first = Read(original, true);
		var unrelated = original.WithDocument(libraryId, SourceText.From(library + " int Helper() { return 1; }"));
		Assert.Same(first.Stamp, Read(unrelated, true).Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(mainId, SourceText.From(invalid), mode);
			var rejected = Read(edited, false);
			Assert.Equal(first.Key, rejected.Key);
			Assert.NotSame(first.Stamp, rejected.Stamp);
		}

		Assert.Same(first.Stamp, Read(original, true).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Composite paths preserve the registered nominal element and nested
	/// field types. A layout-independent body edit keeps the logical key.
	/// </summary>
	[Theory]
	[InlineData("var holder = Holder { Position = Point { X = 1 } };", "holder.Position.X")]
	[InlineData("var Point[2] points = { Point { X = 1 }, Point { X = 2 } };", "points[1].X")]
	public void ScalarBodyBindingReusesCompositeAggregatePaths(string declaration, string target)
	{
		const string library = "public struct Point { public int X; } public struct Holder { public Point Position; }";
		var main = "int main() { " + declaration + " " + target + " = 3; return " + target + "; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");

		QueryDependency Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[0]);
			var type = context.VariableSymbols[local].Type;
			if (type is Cvolo.Analysis.Symbols.Collections.ArrayTypeSymbol array)
			{
				Assert.Equal(2, array.Size);
				Assert.Same(context.StructTypes["Point"], array.ElementType);
			}
			else
			{
				Assert.Same(context.StructTypes[type.Name], type);
			}

			var statement = Assert.IsType<Cvolo.Core.AST.Statements.ExpressionStatementSyntax>(function.Body.Statements[1]);
			var assignment = Assert.IsType<BinaryExpressionSyntax>(statement.Expression);
			Assert.Equal(BuiltinBinaryOperatorKind.Assignment, context.Facts.BinaryExpressions[assignment].BuiltinOperatorKind);
			Assert.Empty(snapshot.GetDocument(mainId).GetDiagnostics());
			return Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
		}

		var first = Read(original);
		var unrelated = original.WithDocument(libraryId, SourceText.From(library + " int Helper() { return 1; }"));
		Assert.Same(first.Stamp, Read(unrelated).Stamp);
		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(mainId, SourceText.From(main.Replace("= 3;", "= 4;", StringComparison.Ordinal)), mode);
			var changed = Read(edited);
			Assert.Equal(first.Key, changed.Key);
			Assert.NotSame(first.Stamp, changed.Stamp);
		}

		Assert.Same(first.Stamp, Read(original).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Unsupported syntax invalidates both body plan inputs without claiming a
	/// complete query result. Restoring supported syntax recovers the same
	/// logical body slots while the original snapshot remains unchanged.
	/// </summary>
	[Theory]
	[InlineData("Warm")]
	[InlineData("Cold")]
	[InlineData("Uncached")]
	public void BodyPlanAbsenceAndRecoveryAreObserved(string cacheMode)
	{
		var mode = Enum.Parse<QueryCacheMode>(cacheMode);
		const string supported = "int main() { var size = 4; return 0; }";
		const string unsupported = "int main() { var size = sizeof<int>(); return 0; }";
		using var fixture = TempProject.Create(("Main.cvl", supported));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Main.cvl");

		(QueryDependency BindingInput, QueryDependency FlowInput) Read(ProjectSnapshot snapshot, bool admitted)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var bindingReads = context.GetBodyBindingReads(function);
			var flow = context.GetBodyFlowAnalysis(function);
			Assert.NotNull(flow);
			Assert.Empty(flow.Diagnostics);

			if (admitted)
			{
				Assert.Contains(bindingReads, read => read.Key is QueryRequest { Name: "body.bind.scalar" });
				Assert.Contains(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			}
			else
			{
				Assert.DoesNotContain(bindingReads, read => read.Key is QueryRequest { Name: "body.bind.scalar" });
				Assert.DoesNotContain(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
			}

			return (Assert.Single(bindingReads, read => ScalarBodyBindingQueries.IsPlanInput(read.Key)),
				Assert.Single(flow.Reads, read => ClosedBodyFlowQueries.IsPlanInput(read.Key)));
		}

		var first = Read(original, true);
		var edited = original.WithDocument(id, SourceText.From(unsupported), mode);
		var absent = Read(edited, false);
		Assert.Equal(first.BindingInput.Key, absent.BindingInput.Key);
		Assert.Equal(first.FlowInput.Key, absent.FlowInput.Key);
		Assert.NotSame(first.BindingInput.Stamp, absent.BindingInput.Stamp);
		Assert.NotSame(first.FlowInput.Stamp, absent.FlowInput.Stamp);

		var repaired = edited.WithDocument(id, SourceText.From(supported), mode);
		var recovered = Read(repaired, true);
		Assert.Equal(first.BindingInput.Key, recovered.BindingInput.Key);
		Assert.Equal(first.FlowInput.Key, recovered.FlowInput.Key);
		Assert.NotSame(absent.BindingInput.Stamp, recovered.BindingInput.Stamp);
		Assert.NotSame(absent.FlowInput.Stamp, recovered.FlowInput.Stamp);

		var retained = Read(original, true);
		Assert.Same(first.BindingInput.Stamp, retained.BindingInput.Stamp);
		Assert.Same(first.FlowInput.Stamp, retained.FlowInput.Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Direct borrows retain the current reference type and its capability.
	/// Read-only borrows cannot be used for a write through the reference.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingPreservesLocalReferenceCapabilities()
	{
		const string main = "int main() { var int value = 1; refvar current = refvar value; current = 2; return value; }";
		const string invalid = "int main() { var int value = 1; ref current = ref value; current = 2; return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");

		(QueryDependency Binding, PointerTypeSymbol Type) Read(ProjectSnapshot snapshot, bool writable)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[1]);
			var type = Assert.IsType<PointerTypeSymbol>(context.VariableSymbols[local].Type);
			Assert.Equal(writable, type.IsMutable);
			Assert.Equal("int", type.ReferencedType.Name);
			var statement = Assert.IsType<Cvolo.Core.AST.Statements.ExpressionStatementSyntax>(function.Body.Statements[2]);
			var assignment = Assert.IsType<BinaryExpressionSyntax>(statement.Expression);
			var operation = context.Facts.BinaryExpressions[assignment];
			Assert.Equal(BuiltinBinaryOperatorKind.Assignment, operation.BuiltinOperatorKind);
			Assert.Equal(type, operation.LeftType);
			Assert.Equal(type, operation.ResultType);
			Assert.Equal("int", operation.RightType!.Name);

			var diagnostics = snapshot.GetDocument(mainId).GetDiagnostics();
			if (writable)
				Assert.Empty(diagnostics);
			else
				Assert.Contains(diagnostics, diagnostic => diagnostic.Message.Contains("Cannot assign to immutable variable", StringComparison.Ordinal));

			return (Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" }), type);
		}

		var first = Read(original, true);
		var unrelated = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }"));
		var reused = Read(unrelated, true);
		Assert.Same(first.Binding.Stamp, reused.Binding.Stamp);
		Assert.NotSame(first.Type, reused.Type);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var edited = original.WithDocument(mainId, SourceText.From(invalid), mode);
			var rejected = Read(edited, false);
			Assert.Equal(first.Binding.Key, rejected.Binding.Key);
			Assert.NotSame(first.Binding.Stamp, rejected.Binding.Stamp);
		}

		Assert.Same(first.Type, Read(original, true).Type);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Borrowed aggregate fields retain the current nominal owner, and
	/// borrowing a projection uses the root's mutable-borrow capability.
	/// </summary>
	[Theory]
	[InlineData("refvar current = refvar point;", "current.X", "point.X")]
	[InlineData("refvar int current = refvar point.X;", "current", "point.X")]
	[InlineData("refvar current = refvar values[0];", "current", "values[0]")]
	public void ScalarBodyBindingReusesAggregateBorrows(string borrow, string target, string result)
	{
		const string library = "public struct Point { public int X; }";
		var main = "int main() { var Point point = Point { X = 1 }; var int[2] values = { 1, 2 }; "
			+ borrow + " " + target + " = 3; return " + result + "; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");

		(QueryDependency Binding, PointerTypeSymbol Reference) Read(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var declaration = Assert.IsType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>(function.Body.Statements[2]);
			var reference = Assert.IsType<PointerTypeSymbol>(context.VariableSymbols[declaration].Type);
			Assert.True(reference.IsMutable);
			if (target == "current.X")
				Assert.Same(context.StructTypes["Point"], reference.ReferencedType);
			else
				Assert.Equal("int", reference.ReferencedType.Name);

			Assert.Empty(snapshot.GetDocument(mainId).GetDiagnostics());
			var statement = Assert.IsType<Cvolo.Core.AST.Statements.ExpressionStatementSyntax>(function.Body.Statements[3]);
			var operation = context.Facts.BinaryExpressions[Assert.IsType<BinaryExpressionSyntax>(statement.Expression)];
			Assert.Equal(BuiltinBinaryOperatorKind.Assignment, operation.BuiltinOperatorKind);
			return (Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" }), reference);
		}

		var first = Read(original);
		var unrelated = original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From(library + " int Helper() { return 1; }"));
		var reused = Read(unrelated);
		Assert.Same(first.Binding.Stamp, reused.Binding.Stamp);
		Assert.NotSame(first.Reference, reused.Reference);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var invalid = main.Replace("var Point point", "val Point point", StringComparison.Ordinal)
				.Replace("var int[2] values", "val int[2] values", StringComparison.Ordinal);
			var edited = original.WithDocument(mainId, SourceText.From(invalid), mode);
			var context = edited.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var rejected = Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			Assert.Equal(first.Binding.Key, rejected.Key);
			Assert.NotSame(first.Binding.Stamp, rejected.Stamp);
			Assert.Contains(edited.GetDocument(mainId).GetDiagnostics(), diagnostic =>
				diagnostic.Message.Contains("Cannot take a mutable reference", StringComparison.Ordinal));
		}

		Assert.Same(first.Reference, Read(original).Reference);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Reusing body binding does not discharge the later lifetime check.
	/// Returning a reference to a local must retain the existing diagnostic.
	/// </summary>
	[Fact]
	public void ScalarBodyBindingRetainsDanglingReferenceDiagnostic()
	{
		const string main = "int main() { var int value = 1; refvar current = refvar value; current = 2; return current; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "int Helper() { return 1; }"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var mainId = project.GetDocumentId("Main.cvl");

		foreach (var snapshot in new[] { original, original.WithDocument(project.GetDocumentId("Lib.cvl"), SourceText.From("int Helper() { return 2; }")) })
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			Assert.Contains(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			Assert.Contains(snapshot.GetDocument(mainId).GetDiagnostics(), diagnostic => diagnostic.Id == "CVL4026");
		}

		GC.KeepAlive(original);
	}

	/// <summary>
	/// Exact reference arguments reuse ordinary overload selection and retain
	/// the mutable-borrow rule even when the call is a standalone statement.
	/// </summary>
	[Theory]
	[InlineData("Observe(refvar value);", "Observe")]
	[InlineData("refvar current = refvar value; Observe(current);", "Observe")]
	[InlineData("var result = Read(refvar value);", "Read")]
	public void ScalarBodyBindingReusesReferenceCallArguments(string body, string callee)
	{
		const string library = "void Observe(refvar int item) { item = 2; } int Read(refvar int item) { item = 2; return 1; }";
		var main = "int main() { var int value = 1; " + body + " return value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var id = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");

		QueryDependency Read(ProjectSnapshot snapshot, bool valid)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var call = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == callee);
			Assert.Same(context.Globals.Lookup(call.Value.Name), call.Value);
			Assert.True(Assert.IsType<PointerTypeSymbol>(Assert.Single(call.Value.Parameters).Type).IsMutable);
			var diagnostics = snapshot.GetDocument(id).GetDiagnostics();
			if (valid)
				Assert.Empty(diagnostics);
			else
				Assert.Contains(diagnostics, diagnostic => diagnostic.Message.Contains("Cannot take a mutable reference", StringComparison.Ordinal));

			var dependency = Assert.Single(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "body.bind.scalar" });
			if (snapshot.SemanticQueries.Mode != QueryCacheMode.Uncached)
			{
				Assert.True(snapshot.SemanticQueries.TryGet(Assert.IsType<QueryRequest>(dependency.Key), out var entry));
				Assert.Equal(valid ? QueryResultStatus.Success : QueryResultStatus.Unsupported, entry.Status);
			}

			return dependency;
		}

		var first = Read(original, true);
		var unrelated = original.WithDocument(libraryId, SourceText.From(library + " int Helper() { return 1; }"));
		Assert.Same(first.Stamp, Read(unrelated, true).Stamp);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var invalid = main.Replace("var int value", "val int value", StringComparison.Ordinal);
			var edited = original.WithDocument(id, SourceText.From(invalid), mode);
			var rejected = Read(edited, false);
			Assert.Equal(first.Key, rejected.Key);
			Assert.NotSame(first.Stamp, rejected.Stamp);
		}

		Assert.Same(first.Stamp, Read(original, true).Stamp);
		GC.KeepAlive(original);
	}

	/// <summary>
	/// An unchanged importing document observes a negative nominal lookup.
	/// Adding and removing the declaration in another file must invalidate
	/// the diagnostic and bind the current type in all retention modes.
	/// </summary>
	[Fact]
	public void MissingImportedTypeBecomesAvailableAndDisappears()
	{
		const string main = "using QueryProvider; int main() { QueryPayload item = QueryPayload { Value = 1 }; return item.Value; }";
		const string library = "namespace QueryProvider; public struct QueryOther { public int Value; }";
		const string added = " public struct QueryPayload { public int Value; }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var mainId = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");
		var original = project.InitialSnapshot;

		void VerifyMissing(ProjectSnapshot snapshot)
		{
			Assert.Contains(snapshot.GetDocument(mainId).GetDiagnostics(), diagnostic =>
				diagnostic.Message.Contains("QueryPayload", StringComparison.Ordinal));
			var context = snapshot.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			Assert.Contains(context.GetBodyBindingReads(function), read => read.Key is QueryRequest { Name: "lookup.type.nominal" });
		}

		VerifyMissing(original);
		var unchanged = original.WithDocument(mainId, SourceText.From(main));
		VerifyMissing(unchanged);
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("lookup.type.nominal").Reuses > 0);
		Assert.Equal(0L, unchanged.SemanticQueries.GetFamilyStatistics("lookup.type.nominal").Computations);

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var corrected = original.WithDocument(libraryId, SourceText.From(library + added), mode);
			Assert.Empty(corrected.GetDocument(mainId).GetDiagnostics());
			var context = corrected.GetAnalysis().BinderContext!;
			var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
			var local = Assert.Single(function.Body.Statements.OfType<Cvolo.Core.AST.Declarations.VariableDeclarationSyntax>());
			Assert.Same(context.StructTypes["QueryProvider.QueryPayload"], context.VariableSymbols[local].Type);
			Assert.True(corrected.SemanticQueries.GetFamilyStatistics("lookup.type.nominal").Computations > 0);
			var removed = corrected.WithDocument(libraryId, SourceText.From(library), mode);
			VerifyMissing(removed);
			Assert.Empty(corrected.GetDocument(mainId).GetDiagnostics());
		}

		VerifyMissing(original);
		GC.KeepAlive(original);
		GC.KeepAlive(unchanged);
	}


	/// <summary>
	/// Serialized package metadata replaces the effective default without
	/// changing the consumer source or the callable's parameter types.
	/// Each revision materializes its own argument syntax.
	/// </summary>
	[Fact]
	public void PackageReplacementChangesEffectiveDefaultAcrossCacheModes()
	{
		const string source = "using QueryProducer; int main() { return QueryRead(); }";
		Cvolo.Packaging.PackageApiMetadata Metadata(string value)
		{
			return new Cvolo.Packaging.PackageApiMetadata
			{
				Units =
				[
					new Cvolo.Packaging.PackageApiUnit
					{
						Namespace = "QueryProducer",
						Functions =
						[
							new Cvolo.Packaging.PackageApiFunction
							{
								Name = "QueryRead",
								ReturnType = "int",
								Parameters = [new Cvolo.Packaging.PackageApiParameter("int", "value", new Cvolo.Packaging.PackageApiParameterDefault("Integer", "int", value))]
							}
						]
					}
				]
			};
		}

		var (original, document) = ExternalPackageToolingFixture.Create(source, Metadata("5"), "QueryProducer");
		var (replacement, _) = ExternalPackageToolingFixture.Create(source, Metadata("7"), "QueryProducer");

		CallExpressionSyntax Verify(ProjectSnapshot snapshot, ulong expected)
		{
			Assert.Empty(snapshot.GetDocument(document.Id).GetDiagnostics());
			var context = snapshot.GetAnalysis().BinderContext!;
			var entry = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "QueryRead");
			Assert.Equal("int", entry.Value.Parameters[0].Type.Name);
			Assert.Empty(entry.Key.Arguments);
			Assert.Equal(expected, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(entry.Key))).Value);
			Assert.Equal(0, entry.Key.WrittenArgumentCount);
			return entry.Key;
		}

		var first = Verify(original, 5);
		var originalBody = ReadBoundBody(original, "main").Result;
		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var current = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
			var next = ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = current },
				replacement.ExternalUnits.Select(unit => unit.CreateIndependentUnit() with { ArtifactFingerprint = "replacement" }).ToArray(),
				previous: original, queryMode: mode);
			Assert.NotSame(first, Verify(next, 7));
			var nextBody = ReadBoundBody(next, "main").Result;
			Assert.Equal(BodyGraphStatus.Success, nextBody.Status);
			Assert.NotEqual(originalBody.Revision.Graph, nextBody.Revision.Graph);
			Assert.NotSame(original.CompilationInputs.Read(WorkspaceSemanticInputs.Package(0)).Stamp, next.CompilationInputs.Read(WorkspaceSemanticInputs.Package(0)).Stamp);
			Assert.True(next.SemanticQueries.GetFamilyStatistics("call.defaults").Computations > 0);
			Assert.Empty(first.Arguments);
			Assert.Equal(5UL, Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(original.GetAnalysis().BinderContext!.GetEffectiveCallArguments(first))).Value);
		}

		GC.KeepAlive(original);
	}

	[Theory]
	[InlineData("Warm")]
	[InlineData("Cold")]
	[InlineData("Uncached")]
	public void CompleteBodyBindingReusesUnaffectedBodiesAndTracksBodyEdits(string cacheMode)
	{
		var mode = Enum.Parse<QueryCacheMode>(cacheMode);
		const string source = "int Compute(int value) { return value + 1; }\nint main() { return Compute(1); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var observer = new SemanticQueryEventObserver();
		var project = CvoloWorkspace.Create(observer).OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var (compute, _) = ReadBoundBody(original, "Compute");
		var (main, _) = ReadBoundBody(original, "main");
		Assert.Equal(BodyGraphStatus.Success, compute.Status);
		Assert.False(string.IsNullOrEmpty(compute.Revision.Graph));
		Assert.False(string.IsNullOrEmpty(compute.Inventory.HirDigest));
		var initialComputations = original.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations;
		Assert.True(initialComputations >= 2);
		var initialReuseEvents = observer.Count(BodyGraphBoundary.Bind.Name, "reuse");
		var initialComputedEvents = observer.Count(BodyGraphBoundary.Bind.Name, "computed");

		var editedSource = source.Replace("Compute(1)", "Compute(2)", StringComparison.Ordinal);
		var edited = original.WithDocument(documentId, SourceText.From(editedSource), mode);
		var (computeAfter, _) = ReadBoundBody(edited, "Compute");
		var (mainAfter, _) = ReadBoundBody(edited, "main");

		Assert.Equal(BodyGraphStatus.Success, computeAfter.Status);
		Assert.Equal(compute.Revision, computeAfter.Revision);
		Assert.Equal(compute.Inventory, computeAfter.Inventory);
		Assert.Equal(BodyGraphStatus.Success, mainAfter.Status);
		Assert.NotEqual(main.Revision.Body, mainAfter.Revision.Body);
		Assert.NotEqual(main.Revision.Graph, mainAfter.Revision.Graph);
		Assert.NotEqual(main.Inventory.SourceSyntaxDigest, mainAfter.Inventory.SourceSyntaxDigest);
		var statistics = edited.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name);
		if (mode == QueryCacheMode.Warm)
		{
			Assert.True(statistics.Reuses > 0);
			Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "reuse") > initialReuseEvents);
		}
		else
		{
			Assert.Equal(0, statistics.Reuses);
			Assert.True(statistics.Computations > 0);
			Assert.True(observer.Count(BodyGraphBoundary.Bind.Name, "computed") > initialComputedEvents);
		}

		GC.KeepAlive(original);
	}

	[Fact]
	public void DefaultMetadataEditInvalidatesCallerCompleteBodyResult()
	{
		const string mainSource = "int main() { return Read(); }\nint Unrelated() { return 1; }\n";
		const string librarySource = "int Read(int value = 5) { return value; }\n";
		using var fixture = TempProject.Create(("Main.cvl", mainSource), ("Lib.cvl", librarySource));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var libraryId = project.GetDocumentId("Lib.cvl");
		var (caller, _) = ReadBoundBody(original, "main");
		var (unrelated, _) = ReadBoundBody(original, "Unrelated");
		Assert.Equal(BodyGraphStatus.Success, caller.Status);
		Assert.Equal(BodyGraphStatus.Success, unrelated.Status);

		var editedLibrary = librarySource.Replace("value = 5", "value = 7", StringComparison.Ordinal);
		var edited = original.WithDocument(libraryId, SourceText.From(editedLibrary));
		var (callerAfter, _) = ReadBoundBody(edited, "main");
		var (unrelatedAfter, _) = ReadBoundBody(edited, "Unrelated");

		Assert.Equal(BodyGraphStatus.Success, callerAfter.Status);
		Assert.NotEqual(caller.Revision.Graph, callerAfter.Revision.Graph);
		Assert.NotEqual(caller.Inventory.DefaultMetadataDigest, callerAfter.Inventory.DefaultMetadataDigest);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
		Assert.Equal(unrelated.Revision, unrelatedAfter.Revision);
		Assert.Equal(unrelated.Inventory, unrelatedAfter.Inventory);
		GC.KeepAlive(original);
	}

	[Fact]
	public void DeclarationShapeEditChangesDependentCompleteBodyRevision()
	{
		const string source = "public struct Header { public int Length; }\nint Read(Header header) { return header.Length; }\nint main() { return 0; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var (before, _) = ReadBoundBody(original, "Read");
		Assert.Equal(BodyGraphStatus.Success, before.Status);

		var editedSource = source.Replace("public int Length;", "public int Length; public int Width;", StringComparison.Ordinal);
		var edited = original.WithDocument(documentId, SourceText.From(editedSource));
		var (after, _) = ReadBoundBody(edited, "Read");

		Assert.Equal(BodyGraphStatus.Success, after.Status);
		Assert.NotEqual(before.Revision.Graph, after.Revision.Graph);
		Assert.Equal(before.Revision.Body, after.Revision.Body);
		GC.KeepAlive(original);
	}

	[Fact]
	public void TransitiveBodyEditInvalidatesCallerEffectRevision()
	{
		const string source = "int Leaf() { return 1; }\nint Middle() { return Leaf(); }\nint Root() { return Middle(); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var (leaf, _) = ReadBoundBody(original, "Leaf");
		var (middle, _) = ReadBoundBody(original, "Middle");
		var (root, _) = ReadBoundBody(original, "Root");
		Assert.Equal(BodyGraphStatus.Success, leaf.Status);
		Assert.Equal(BodyGraphStatus.Success, middle.Status);
		Assert.Equal(BodyGraphStatus.Success, root.Status);

		var editedSource = source.Replace("return 1;", "return 2;", StringComparison.Ordinal);
		var edited = original.WithDocument(documentId, SourceText.From(editedSource));
		var (leafAfter, _) = ReadBoundBody(edited, "Leaf");
		var (middleAfter, _) = ReadBoundBody(edited, "Middle");
		var (rootAfter, _) = ReadBoundBody(edited, "Root");

		Assert.Equal(BodyGraphStatus.Success, leafAfter.Status);
		Assert.Equal(BodyGraphStatus.Success, middleAfter.Status);
		Assert.Equal(BodyGraphStatus.Success, rootAfter.Status);
		Assert.NotEqual(leaf.Revision.Graph, leafAfter.Revision.Graph);
		Assert.NotEqual(middle.Revision.Effect, middleAfter.Revision.Effect);
		Assert.NotEqual(root.Revision.Effect, rootAfter.Revision.Effect);
		Assert.True(edited.SemanticQueries.GetFamilyStatistics(BodyGraphBoundary.Bind.Name).Computations > 0);
		GC.KeepAlive(original);
	}

	[Fact]
	public void UnsupportedBodyTransferPublishesUnsupportedCompleteResult()
	{
		const string source = "int main() { var size = sizeof<int>(); return 0; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var (result, _) = ReadBoundBody(snapshot, "main");
		Assert.Equal(BodyGraphStatus.Unsupported, result.Status);
		Assert.Empty(snapshot.GetDocument(project.GetDocumentId("Main.cvl")).GetDiagnostics());
		GC.KeepAlive(snapshot);
	}

	/// <summary>
	/// A package SDK/default change invalidates the unchanged caller that consumes the package
	/// default while an unrelated local body query keeps its prior result stamp.
	/// </summary>
	[Fact]
	public void PackageDefaultChangeInvalidatesDependentBodyAndPreservesUnrelatedReuse()
	{
		const string source = "using QueryProducer; int main() { return QueryRead(); }\nint Unrelated() { return 1; }\n";
		Cvolo.Packaging.PackageApiMetadata Metadata(string value)
		{
			return new Cvolo.Packaging.PackageApiMetadata
			{
				Units =
				[
					new Cvolo.Packaging.PackageApiUnit
					{
						Namespace = "QueryProducer",
						Functions =
						[
							new Cvolo.Packaging.PackageApiFunction
							{
								Name = "QueryRead",
								ReturnType = "int",
								Parameters = [new Cvolo.Packaging.PackageApiParameter("int", "value", new Cvolo.Packaging.PackageApiParameterDefault("Integer", "int", value))]
							}
						]
					}
				]
			};
		}

		var (original, document) = ExternalPackageToolingFixture.Create(source, Metadata("5"), "QueryProducer");
		QueryDependency Flow(ProjectSnapshot snapshot, string name)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
			var flow = context.GetBodyFlowAnalysis(declaration);
			Assert.NotNull(flow);
			return Assert.Single(flow.Reads, read => read.Key is QueryRequest { Name: "body.flow.complete" });
		}

		ulong DefaultValue(ProjectSnapshot snapshot)
		{
			var context = snapshot.GetAnalysis().BinderContext!;
			var call = Assert.Single(context.Facts.Calls, pair => pair.Key.FunctionName == "QueryRead");
			return Assert.IsType<IntegerLiteralExpressionSyntax>(Assert.Single(context.GetEffectiveCallArguments(call.Key))).Value;
		}

		var originalMain = Flow(original, "main");
		var originalUnrelated = Flow(original, "Unrelated");
		Assert.Equal(5UL, DefaultValue(original));
		var currentDocument = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
		var replacementUnits = ExternalPackageToolingFixture.CreateUnits("QueryProducer", "1.0.0", Metadata("7"));
		var replaced = ProjectSnapshot.CreateOwned(original.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = currentDocument },
			replacementUnits,
			previous: original);
		var replacedMain = Flow(replaced, "main");
		var replacedUnrelated = Flow(replaced, "Unrelated");
		Assert.Equal(7UL, DefaultValue(replaced));
		Assert.NotSame(originalMain.Stamp, replacedMain.Stamp);
		Assert.NotNull(replacedUnrelated);
		Assert.True(replaced.SemanticQueries.GetFamilyStatistics("body.flow.complete").Computations > 0);
		Assert.Same(originalUnrelated.Stamp, Flow(original, "Unrelated").Stamp);
		Assert.Equal(5UL, DefaultValue(original));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Each immutable snapshot revision publishes its own shared semantic
	/// facts while derived edits keep the original snapshot coherent.
	/// </summary>
	[Fact]
	public void WithDocument_PublishesSharedSemanticSnapshotPerRevision()
	{
		using var fixture = TempProject.Create(("Main.cvl", OriginalText));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var originalSemantics = original.GetAnalysis().SemanticSnapshot;
		var edited = original.WithDocument(documentId, SourceText.From(EditedText), QueryCacheMode.Warm);
		var editedSemantics = edited.GetAnalysis().SemanticSnapshot;

		Assert.NotNull(originalSemantics);
		Assert.NotNull(editedSemantics);
		Assert.NotEqual(originalSemantics!.Revision, editedSemantics!.Revision);
		Assert.Contains("status=concrete concrete=true", Assert.Single(original.GetHirDump(documentId)).Text, StringComparison.Ordinal);
		Assert.Contains("policy-revision=", Assert.Single(edited.GetHirDump(documentId)).Text, StringComparison.Ordinal);
		Assert.NotNull(originalSemantics.Declarations.Value);
		Assert.NotNull(snapshotSemantics(edited));
		static object? snapshotSemantics(ProjectSnapshot value) => value.GetAnalysis().SemanticSnapshot;
	}

	private static (BodyGraphResult Result, BodyGraphKey Key) ReadBoundBody(ProjectSnapshot snapshot, string name)
	{
		var context = snapshot.GetAnalysis().BinderContext!;
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => string.Equals(function.Name, name, StringComparison.Ordinal));
		var key = BodyGraphBoundary.GetBodyGraphKey(context, declaration);
		Assert.True(BodyGraphBoundary.TryGetPublishedResult(context, BodyGraphStage.Bind, key, out var result));
		Assert.NotNull(result);
		return (result!, key);
	}

}
