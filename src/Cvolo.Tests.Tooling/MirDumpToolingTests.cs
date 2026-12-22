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
	public void GetMirDump_UnknownDocumentThrows()
	{
		using var fixture = TempProject.Create(("Main.cvl", "int main() { return 0; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		Assert.Throws<KeyNotFoundException>(() => snapshot.GetMirDump(default));
	}
}
