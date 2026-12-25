using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Verifies managed tooling consumes one shared semantic session/publication per
/// immutable snapshot, publishes explicit recovery without executable bodies, and
/// never needs LLVM or an independent binder.
/// </summary>
public sealed class SharedSessionToolingTests
{
	[Fact]
	public void ToolingQueriesUseSharedSemanticSession()
	{
		const string source = "int Compute(int value, int extra = 5) { return value + extra; }\nint main() { return Compute(1); }\n";
		var completionPosition = source.IndexOf("Compute(1)", StringComparison.Ordinal);
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var analysis = snapshot.GetAnalysis();
		var semantics = analysis.SemanticSnapshot;

		Assert.NotNull(semantics);
		Assert.NotNull(semantics!.Declarations.Value);
		Assert.True(semantics.Declarations.IsAvailable);
		Assert.True(semantics.Types.IsAvailable);
		var document = snapshot.GetDocument(documentId);
		Assert.NotNull(document.GetSymbolAtPosition(source.IndexOf("main", StringComparison.Ordinal)));
		var completions = document.GetCompletions(completionPosition);
		Assert.Contains(completions.Candidates, candidate => candidate.Label == "Compute");

		var hir = snapshot.GetHirDump(documentId);
		var mir = snapshot.GetMirDump(documentId);
		Assert.NotEmpty(hir);
		Assert.NotEmpty(mir);
		Assert.All(hir, entry => Assert.Contains("HIR body ", entry.Text, StringComparison.Ordinal));
		Assert.All(mir, entry => Assert.Contains("MIR body ", entry.Text, StringComparison.Ordinal));
		Assert.All(mir, entry => Assert.Contains("status=verified concrete=true verified=true", entry.Text, StringComparison.Ordinal));
	}

	[Fact]
	public void RecoveryPublishesExplicitDiagnosticsAndNoExecutableBody()
	{
		const string source = "int main()\n{\n    var value = Missing(1);\n    value.\n    return 0;\n}\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var analysis = snapshot.GetAnalysis();
		var context = analysis.BinderContext!;
		var semantics = analysis.SemanticSnapshot!;
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");

		Assert.NotEmpty(snapshot.GetDocument(documentId).GetDiagnostics());
		var body = semantics.GetBoundBody(main);
		Assert.Equal(SemanticFactStatus.Recoverable, body.Status);
		Assert.False(body.IsAvailable);
		Assert.False(body.Value!.HasBoundBody);
		Assert.False(body.Value.HasMir);
		Assert.Equal(SemanticFactStatus.Unavailable, semantics.Verification.Status);
		Assert.Contains("HIR unavailable kind=Recovery", Assert.Single(snapshot.GetHirDump(documentId)).Text, StringComparison.Ordinal);
		Assert.Contains("MIR unavailable kind=UnavailableHir", Assert.Single(snapshot.GetMirDump(documentId)).Text, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", Assert.Single(snapshot.GetMirDump(documentId)).Text, StringComparison.Ordinal);
	}

	[Fact]
	public void EditedSnapshotInvalidatesOnlyDependentFacts()
	{
		const string source = "int Unrelated() { return 7; }\nint Target() { return 1; }\nint main() { return Target(); }\n";
		const string editedSource = "int Unrelated() { return 7; }\nint Target() { return 2; }\nint main() { return Target(); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var edited = original.WithDocument(documentId, SourceText.From(editedSource), QueryCacheMode.Warm);
		Assert.NotEqual(original.GetAnalysis().SemanticSnapshot!.Revision, edited.GetAnalysis().SemanticSnapshot!.Revision);

		static string DumpFor(ProjectSnapshot snapshot, DocumentId id, string name)
		{
			var dump = Assert.Single(snapshot.GetHirDump(id), entry => entry.DisplayName == name).Text;
			return string.Join('\n', dump.Split('\n')
				.Where(line => !line.StartsWith("  target=", StringComparison.Ordinal)
					&& !line.StartsWith("  policy-revision=", StringComparison.Ordinal)
					&& !line.StartsWith("  revision=", StringComparison.Ordinal)
					&& !line.StartsWith("  body-instance", StringComparison.Ordinal)));
		}

		Assert.Equal(DumpFor(original, documentId, "Unrelated"), DumpFor(edited, documentId, "Unrelated"));
		Assert.NotEqual(DumpFor(original, documentId, "Target"), DumpFor(edited, documentId, "Target"));
		Assert.NotNull(original.GetAnalysis().SemanticSnapshot);
	}

	[Fact]
	public void OldAndNewSnapshotsRemainCoherent()
	{
		const string source = "int Alpha() { return 1; }\nint main() { return Al|; }\n";
		const string editedSource = "int Beta() { return 2; }\nint main() { return Be|; }\n";
		var oldPosition = source.IndexOf('|');
		var newPosition = editedSource.IndexOf('|');
		using var fixture = TempProject.Create(("Main.cvl", source.Remove(oldPosition, 1)));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var originalDump = original.GetHirDump(documentId);
		var edited = original.WithDocument(documentId, SourceText.From(editedSource.Remove(newPosition, 1)), QueryCacheMode.Warm);
		var editedDump = edited.GetHirDump(documentId);

		Assert.Equal(source.Remove(oldPosition, 1), original.GetDocument(documentId).Text.ToString());
		Assert.Equal(editedSource.Remove(newPosition, 1), edited.GetDocument(documentId).Text.ToString());
		Assert.Equal(originalDump, original.GetHirDump(documentId));
		Assert.NotEqual(originalDump, editedDump);
		Assert.Contains(original.GetDocument(documentId).GetCompletions(oldPosition).Candidates, candidate => candidate.Label == "Alpha");
		Assert.DoesNotContain(original.GetDocument(documentId).GetCompletions(oldPosition).Candidates, candidate => candidate.Label == "Beta");
		Assert.Contains(edited.GetDocument(documentId).GetCompletions(newPosition).Candidates, candidate => candidate.Label == "Beta");
		Assert.DoesNotContain(edited.GetDocument(documentId).GetCompletions(newPosition).Candidates, candidate => candidate.Label == "Alpha");
	}

	[Fact]
	public void StaleAsyncResultCannotOverwriteLatestSnapshot()
	{
		const string source = "int Alpha() { return 1; }\nint main() { return Al|; }\n";
		const string editedSource = "int Beta() { return 2; }\nint main() { return Be|; }\n";
		var oldPosition = source.IndexOf('|');
		var newPosition = editedSource.IndexOf('|');
		using var fixture = TempProject.Create(("Main.cvl", source.Remove(oldPosition, 1)));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var staleTask = Task.Run(() => original.GetDocument(documentId).GetCompletions(oldPosition));
		var latest = original.WithDocument(documentId, SourceText.From(editedSource.Remove(newPosition, 1)), QueryCacheMode.Warm);
		var staleResult = staleTask.GetAwaiter().GetResult();

		Assert.Contains(staleResult.Candidates, candidate => candidate.Label == "Alpha");
		Assert.Contains(latest.GetDocument(documentId).GetCompletions(newPosition).Candidates, candidate => candidate.Label == "Beta");
		Assert.DoesNotContain(latest.GetDocument(documentId).GetCompletions(newPosition).Candidates, candidate => candidate.Label == "Alpha");
		Assert.Equal(editedSource.Remove(newPosition, 1), latest.GetDocument(documentId).Text.ToString());
		Assert.Equal(source.Remove(oldPosition, 1), original.GetDocument(documentId).Text.ToString());
	}

	[Fact]
	public void ToolingAdaptersNeverConstructIndependentBinders()
	{
		var sourceRoot = FindSourceRoot();
		var toolingRoot = Path.Combine(sourceRoot, "Cvolo.Compiler.Tooling");
		var offenders = new List<string>();
		foreach (var file in Directory.EnumerateFiles(toolingRoot, "*.cs", SearchOption.AllDirectories))
		{
			var text = File.ReadAllText(file);
			if (text.Contains("new Binder(", StringComparison.Ordinal)
				|| text.Contains("CompilationInputDomain.CreateSnapshot", StringComparison.Ordinal))
			{
				offenders.Add(Path.GetRelativePath(sourceRoot, file));
			}
		}

		Assert.Empty(offenders);
		Assert.Contains("CompilationService.FromQuerySnapshot", File.ReadAllText(Path.Combine(toolingRoot, "Internal", "BinderAdapter.cs")), StringComparison.Ordinal);
		Assert.Contains("RegisterWorkspacePackages", File.ReadAllText(Path.Combine(toolingRoot, "Internal", "BinderAdapter.cs")), StringComparison.Ordinal);
		Assert.Contains("CompilationSession.CreateWorkspaceSnapshot", File.ReadAllText(Path.Combine(toolingRoot, "Workspace", "ProjectSnapshot.cs")), StringComparison.Ordinal);
	}

	[Fact]
	public void HoverAndCompletionDoNotRequireVerifiedModule()
	{
		const string source = "int Add(int left, int right) { return left + right; }\nint main() { return Add(1, 2); }\n";
		var position = source.IndexOf("Add(1,", StringComparison.Ordinal);
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var document = snapshot.GetDocument(documentId);
		var analysis = snapshot.GetAnalysis();
		var semantics = analysis.SemanticSnapshot!;

		Assert.Equal(SemanticFactStatus.Unavailable, semantics.Verification.Status);
		Assert.False(semantics.Verification.IsAvailable);
		var symbol = document.GetSymbolAtPosition(source.IndexOf("Add(", StringComparison.Ordinal));
		Assert.NotNull(symbol);
		var completion = document.GetCompletions(position);
		Assert.NotNull(completion);
		Assert.Contains(completion.Candidates, candidate => candidate.Label == "Add");
		Assert.NotEmpty(snapshot.GetHirDump(documentId));
	}

	[Fact]
	public void ManagedToolingRemainsLlmFree()
	{
		var references = typeof(CvoloWorkspace).Assembly.GetReferencedAssemblies()
			.Select(assembly => assembly.Name ?? string.Empty)
			.ToArray();
		Assert.DoesNotContain(references, name => name.Contains("LLVM", StringComparison.OrdinalIgnoreCase)
			|| name.Contains("Emitter", StringComparison.OrdinalIgnoreCase));
		Assert.DoesNotContain(references, name => name.Equals("Cvolo.Packaging", StringComparison.Ordinal));
	}

	private static string FindSourceRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
		{
			directory = directory.Parent;
		}

		Assert.NotNull(directory);
		return Path.Combine(directory!.FullName, "src");
	}
}
