using System.Text.RegularExpressions;
using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

public sealed class MirDumpToolingTests
{
	[Fact]
	public void GetMirDump_IsDeterministicAndReportsVerifiedBodies()
	{
		const string source = "int Add(int value, int extra = 5) { return value + extra; }\n"
			+ "int main() { return Add(1); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");

		var first = snapshot.GetMirDump(documentId);
		var second = snapshot.GetMirDump(documentId);

		Assert.Equal(2, first.Count);
		Assert.Equal(["Add", "main"], first.Select(entry => entry.DisplayName));
		Assert.All(first, entry =>
		{
			Assert.Contains("MIR body ", entry.Text, StringComparison.Ordinal);
			Assert.Contains("state=Verified", entry.Text, StringComparison.Ordinal);
			Assert.Contains("blocks [", entry.Text, StringComparison.Ordinal);
			Assert.Contains("origin(", entry.Text, StringComparison.Ordinal);
		});
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
	}

	[Fact]
	public void GetMirDump_RecordsUnavailableWithoutExecutableGraph()
	{
		const string source = "int main() { return missing; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var entry = Assert.Single(snapshot.GetMirDump(project.GetDocumentId("Main.cvl")));

		Assert.Equal("main", entry.DisplayName);
		Assert.Contains("MIR unavailable kind=UnavailableHir", entry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", entry.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void GetMirDump_ReportsExactGraphRevisionAndSourceOrigin()
	{
		const string source = "int main() { return 0; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var entry = Assert.Single(snapshot.GetMirDump(project.GetDocumentId("Main.cvl")));

		var graphRevision = Regex.Match(entry.Text, @"graph-revision=([0-9a-f]{64})");
		var revision = Regex.Match(entry.Text, @"\brevision=([0-9a-f]{64})");
		Assert.True(graphRevision.Success, entry.Text);
		Assert.True(revision.Success, entry.Text);
		Assert.Equal(graphRevision.Groups[1].Value, revision.Groups[1].Value);
		Assert.Contains("source-origin=Project", entry.Text, StringComparison.Ordinal);
		Assert.Contains("file=", entry.Text, StringComparison.Ordinal);
		Assert.Contains("span=", entry.Text, StringComparison.Ordinal);
		Assert.Contains("origin(", entry.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void GetMirDump_DoesNotLeakUnstableIdentity()
	{
		const string source = "int Add(int left, int right) { return left + right; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var firstProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var secondProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var first = firstProject.InitialSnapshot.GetMirDump(firstProject.GetDocumentId("Main.cvl"));
		var second = secondProject.InitialSnapshot.GetMirDump(secondProject.GetDocumentId("Main.cvl"));

		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
		Assert.All(first, entry =>
		{
			Assert.DoesNotContain("System.Object", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("RuntimeHelpers", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("MirGraphRevision", entry.Text, StringComparison.Ordinal);
		});
	}

	[Fact]
	public void ToolingNeverConsumesDraftMirGraph()
	{
		const string source = "int main() { return unrecognized; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var entries = project.InitialSnapshot.GetMirDump(project.GetDocumentId("Main.cvl"));

		Assert.All(entries, entry =>
		{
			Assert.Contains("MIR unavailable kind=", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("MIR body ", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("state=Built", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("state=StructurallyValid", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("state=CleanupElaborated", entry.Text, StringComparison.Ordinal);
		});
	}

	[Fact]
	public void GetMirDump_UnknownDocumentThrows()
	{
		using var fixture = TempProject.Create(("Main.cvl", "int main() { return 0; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		Assert.Throws<KeyNotFoundException>(() => snapshot.GetMirDump(default));
	}
}
