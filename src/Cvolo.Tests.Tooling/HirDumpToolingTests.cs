using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

public sealed class HirDumpToolingTests
{
	[Fact]
	public void GetHirDump_IsDeterministicAndReportsPublishedBodies()
	{
		const string source = "int Add(int value, int extra = 5) { return value + extra; }\n"
			+ "int main() { return Add(1); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");

		var first = snapshot.GetHirDump(documentId);
		var second = snapshot.GetHirDump(documentId);

		Assert.Equal(2, first.Count);
		Assert.Equal(["Add", "main"], first.Select(entry => entry.DisplayName));
		Assert.All(first, entry =>
		{
			Assert.Contains("HIR body ", entry.Text, StringComparison.Ordinal);
			Assert.Contains("operations [", entry.Text, StringComparison.Ordinal);
			Assert.Contains("origin(", entry.Text, StringComparison.Ordinal);
			Assert.Contains("status=concrete concrete=true", entry.Text, StringComparison.Ordinal);
			Assert.Contains("target=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("policy-revision=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("revision=", entry.Text, StringComparison.Ordinal);
		});
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
	}

	[Fact]
	public void GetHirDump_ReportsRecoveryWithoutExecutableBody()
	{
		const string source = "int main() { return missing; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var entry = Assert.Single(snapshot.GetHirDump(project.GetDocumentId("Main.cvl")));

		Assert.Equal("main", entry.DisplayName);
		Assert.Contains("HIR unavailable kind=Recovery status=recovery concrete=false verified=false", entry.Text, StringComparison.Ordinal);
		Assert.Contains("target=", entry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("HIR body ", entry.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void GetHirDump_RepeatedReadsExposeNoUnstableIdentity()
	{
		const string source = "int Compute(int value) { return value + 1; }\nint main() { return Compute(2); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var first = snapshot.GetHirDump(documentId);
		var second = snapshot.GetHirDump(documentId);
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
		Assert.All(first, entry =>
		{
			Assert.Contains("origin(", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("System.Object", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("RuntimeHelpers", entry.Text, StringComparison.Ordinal);
		});
	}

	[Fact]
	public void GetHirDump_ShowsCheckedResultSelectionAndCanonicalDefault()
	{
		const string source = """
			[Error]
			enum Failure : int
			{
			    Failed = 1
			}

			Result<int, Failure> Read(int value, int mode = 5)
			{
			    return Result<int, Failure> { Err: Failure.Failed };
			}

			int main()
			{
			    var int result = 0;
			    try
			    {
			        var int value = Read(1);
			        result = value;
			    }
			    catch (Failure.Failed)
			    {
			        result = 7;
			    }

			    return result;
			}
			""";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var first = snapshot.GetHirDump(documentId);
		var second = snapshot.GetHirDump(documentId);

		Assert.Equal(2, first.Count);
		Assert.Equal(["Read", "main"], first.Select(entry => entry.DisplayName));
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
		var main = Assert.Single(first, entry => entry.DisplayName == "main");
		Assert.Contains("HirTry", main.Text, StringComparison.Ordinal);
		Assert.Contains("HirTryStep", main.Text, StringComparison.Ordinal);
		Assert.Contains("default=1", main.Text, StringComparison.Ordinal);
		Assert.Contains("origin(", main.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void HirDumpRemainsUnchangedWhileMirDumpIsVerifiedOnly()
	{
		const string validSource = "int Value() { return 7; }\nint main() { return Value(); }\n";
		using (var fixture = TempProject.Create(("Main.cvl", validSource)))
		{
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var snapshot = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var hir = snapshot.GetHirDump(documentId);
			var mir = snapshot.GetMirDump(documentId);

			Assert.Equal(["Value", "main"], hir.Select(entry => entry.DisplayName));
			Assert.All(hir, entry =>
			{
				Assert.Contains("HIR body ", entry.Text, StringComparison.Ordinal);
				Assert.DoesNotContain("MIR body ", entry.Text, StringComparison.Ordinal);
				Assert.DoesNotContain("graph-revision=", entry.Text, StringComparison.Ordinal);
			});
			Assert.Equal(["Value", "main"], mir.Select(entry => entry.DisplayName));
			Assert.All(mir, entry => Assert.Contains("state=Verified", entry.Text, StringComparison.Ordinal));
		}

		const string invalidSource = "int main() { return missing; }\n";
		using (var fixture = TempProject.Create(("Main.cvl", invalidSource)))
		{
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var snapshot = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var hir = Assert.Single(snapshot.GetHirDump(documentId));
			var mir = Assert.Single(snapshot.GetMirDump(documentId));

			Assert.Contains("HIR unavailable kind=Recovery", hir.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("HIR body ", hir.Text, StringComparison.Ordinal);
			Assert.Contains("MIR unavailable kind=UnavailableHir", mir.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("MIR body ", mir.Text, StringComparison.Ordinal);
		}
	}

	[Fact]
	public void GetHirDump_UnknownDocumentThrows()
	{
		using var fixture = TempProject.Create(("Main.cvl", "int main() { return 0; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		Assert.Throws<KeyNotFoundException>(() => snapshot.GetHirDump(default));
	}
}
