using System.Text.RegularExpressions;
using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

public sealed class MirDumpToolingTests
{
	[Fact]
	public void GetMirDump_RepeatedReadsExposeNoUnstableIdentityAndExplicitRecovery()
	{
		const string source = "int Compute(int value) { return value + 1; }\nint main() { return Compute(2); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var first = snapshot.GetMirDump(documentId);
		var second = snapshot.GetMirDump(documentId);
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
		Assert.All(first, entry =>
		{
			Assert.Contains("MIR body ", entry.Text, StringComparison.Ordinal);
			Assert.Contains("status=verified concrete=true verified=true", entry.Text, StringComparison.Ordinal);
			Assert.Contains("blocks [", entry.Text, StringComparison.Ordinal);
			Assert.Contains("origin(", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("System.Object", entry.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("RuntimeHelpers", entry.Text, StringComparison.Ordinal);
		});

		const string malformed = "int main() { return missing; }\n";
		using var invalidFixture = TempProject.Create(("Main.cvl", malformed));
		var invalidProject = CvoloWorkspace.Create().OpenProject(invalidFixture.ProjectFilePath);
		var invalidSnapshot = invalidProject.InitialSnapshot;
		var invalidEntry = Assert.Single(invalidSnapshot.GetMirDump(invalidProject.GetDocumentId("Main.cvl")));
		Assert.Contains("MIR unavailable kind=UnavailableHir status=recovery concrete=false verified=false", invalidEntry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", invalidEntry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("state=Verified", invalidEntry.Text, StringComparison.Ordinal);
	}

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
			Assert.Contains("status=verified concrete=true verified=true", entry.Text, StringComparison.Ordinal);
			Assert.Contains("target=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("policy-revision=", entry.Text, StringComparison.Ordinal);
			Assert.Contains("revision=", entry.Text, StringComparison.Ordinal);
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
		Assert.Contains("status=recovery concrete=false verified=false", entry.Text, StringComparison.Ordinal);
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
	public void GetMirDump_ReportsExactOwnershipAndEffectRevisionFacts()
	{
		const string source = "int main() { return 0; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var entry = Assert.Single(project.InitialSnapshot.GetMirDump(project.GetDocumentId("Main.cvl")));

		Assert.Contains("ownership-policy=mir.ownership-flow.v1", entry.Text, StringComparison.Ordinal);
		Assert.Contains("final-policy=mir.final-facts.v1", entry.Text, StringComparison.Ordinal);
		Assert.Contains("effect-schema=1", entry.Text, StringComparison.Ordinal);
		Assert.Matches(@"\bownership-revision=[0-9a-f]{64}", entry.Text);
		Assert.Matches(@"\bcleanup-revision=[0-9a-f]{64}", entry.Text);
		Assert.Matches(@"\beffect-revision=[0-9a-f]{64}", entry.Text);
	}

	[Fact]
	public void GetMirDump_ShowsObligationDischargeAndOutcomeSummary()
	{
		const string source = "int main() { int value = 1; return value; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var entry = Assert.Single(project.InitialSnapshot.GetMirDump(project.GetDocumentId("Main.cvl")));

		Assert.Contains("obligations [", entry.Text, StringComparison.Ordinal);
		Assert.Contains("cleanup-plans [", entry.Text, StringComparison.Ordinal);
		Assert.Contains("allocations [", entry.Text, StringComparison.Ordinal);
		Assert.Contains("outcomes [", entry.Text, StringComparison.Ordinal);
		Assert.Contains("NormalReturn", entry.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void GetMirDump_RejectsDraftOrUnverifiedFacts()
	{
		const string source = "int main() { return missing; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var entry = Assert.Single(project.InitialSnapshot.GetMirDump(project.GetDocumentId("Main.cvl")));

		Assert.Contains("MIR unavailable kind=", entry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("MIR body ", entry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("state=Verified", entry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("ownership-policy=", entry.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("effect-revision=", entry.Text, StringComparison.Ordinal);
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
	public void AllocationInspectionIsDeterministicAndNeverSynthetic()
	{
		const string source = "struct Point { int X; }\nint main()\n{\n    var Point point = heap Point { X: 1 };\n    return point.X;\n}\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var first = snapshot.GetMirDump(documentId);
		var second = snapshot.GetMirDump(documentId);
		Assert.Equal(first.Select(entry => entry.Text), second.Select(entry => entry.Text));
		Assert.All(first, entry =>
		{
			if (entry.Text.Contains("status=verified", StringComparison.Ordinal))
			{
				Assert.Contains("verified=true", entry.Text, StringComparison.Ordinal);
				Assert.Contains("allocations [", entry.Text, StringComparison.Ordinal);
				Assert.Contains("provider=", entry.Text, StringComparison.Ordinal);
			}
			else
			{
				Assert.Contains("verified=false", entry.Text, StringComparison.Ordinal);
				Assert.DoesNotContain("allocations [", entry.Text, StringComparison.Ordinal);
			}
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
