using System.Collections.Concurrent;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;

namespace Cvolo.Tests.Tooling;

public sealed class ConcurrencyTests
{
	private const string BaseText = "int main() {\n    return 0;\n}\n";

	[Fact]
	public void ConcurrentReads_OnOneSnapshot_ReturnStableResults()
	{
		Timed.Out(() =>
		{
			using var fixture = TempProject.Create(
				("Main.cvl", "int main() {\n    val int x = \"boom\";\n    return 0;\n}\n"),
				("Lib.cvl", "int Helper() { return 42; }\n"));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var snapshot = project.InitialSnapshot;
			var docId = project.GetDocumentId("Main.cvl");

			var expectedDiagnostics = snapshot.GetDocument(docId).GetDiagnostics().ToArray();
			var expectedOffset = snapshot.GetDocument(docId).Text.GetOffset(new LinePosition(1, 0));

			Parallel.For(0, 32, _ =>
			{
				var document = snapshot.GetDocument(docId);
				Assert.Equal(expectedOffset, document.Text.GetOffset(new LinePosition(1, 0)));
				Assert.Equal(new LinePosition(1, 0), document.Text.GetLinePosition(expectedOffset));

				var diagnostics = document.GetDiagnostics();
				Assert.Equal(expectedDiagnostics, diagnostics);
			});
		});
	}

	[Fact]
	public void ConcurrentReads_OnManySnapshots_AreStable()
	{
		Timed.Out(() =>
		{
			using var fixture = TempProject.Create(
				("Main.cvl", "int main() {\n    val int x = \"boom\";\n    return 0;\n}\n"),
				("Lib.cvl", "int Helper() { return 42; }\n"));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var baseSnapshot = project.InitialSnapshot;
			var docId = project.GetDocumentId("Main.cvl");

			var expectedDiagnostics = baseSnapshot.GetDocument(docId).GetDiagnostics();
			var branches = Enumerable.Range(0, 4)
				.Select(i => baseSnapshot.WithDocument(docId, SourceText.From($"int main() {{ return {i}; }}\n")))
				.ToArray();

			Parallel.For(0, 12, i =>
			{
				var branch = branches[i % branches.Length];
				var diagnostics = branch.GetDocument(docId).GetDiagnostics();
				Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);

				var baseDocDiagnostics = baseSnapshot.GetDocument(docId).GetDiagnostics();
				Assert.Equal(expectedDiagnostics, baseDocDiagnostics);
			});
		});
	}

	[Fact]
	public void ConcurrentBranching_FromOneBase_KeepsBranchesIndependent()
	{
		Timed.Out(() =>
		{
			using var fixture = TempProject.Create(("Main.cvl", BaseText));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var baseSnapshot = project.InitialSnapshot;
			var docId = project.GetDocumentId("Main.cvl");
			var results = new ConcurrentBag<(int Index, string Text)>();

			Parallel.For(0, 32, i =>
			{
				var text = $"int main() {{ return {i}; }}\n";
				var branch = baseSnapshot.WithDocument(docId, SourceText.From(text));
				results.Add((i, branch.GetDocument(docId).Text.ToString()));
			});

			Assert.Equal(32, results.Count);
			foreach (var (index, text) in results)
				Assert.Equal($"int main() {{ return {index}; }}\n", text);

			Assert.Equal(BaseText, baseSnapshot.GetDocument(docId).Text.ToString());
		});
	}

	[Fact]
	public void ConcurrentDocumentIdLookups_FromManyThreads_AreConsistent()
	{
		Timed.Out(() =>
		{
			using var fixture = TempProject.Create(
				("Main.cvl", BaseText),
				("Lib.cvl", "int Helper() { return 42; }\n"));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var snapshot = project.InitialSnapshot;
			var mainId = project.GetDocumentId("Main.cvl");

			Parallel.For(0, 64, _ =>
			{
				Assert.True(project.TryGetDocumentId("Main.cvl", out var id));
				Assert.Equal(mainId, id);
				Assert.NotNull(snapshot.GetDocument(mainId));
			});
		});
	}
	[Fact]
	public void ConcurrentCompletions_OnDifferentNamespaceContexts_DoNotBleedAndRestoreBinderState()
	{
		Timed.Out(() =>
		{
			static (string Source, int Position) Split(string sourceWithMarker)
			{
				var position = sourceWithMarker.IndexOf('|');
				Assert.True(position >= 0);
				return (sourceWithMarker.Remove(position, 1), position);
			}

			var (sourceA, positionA) = Split(
				"namespace AppA;\nusing LibA;\nint RunA() { return Alph|; }\n");
			var (sourceB, positionB) = Split(
				"namespace AppB;\nusing LibB;\nint RunB() { return Bet|; }\n");

			using var fixture = TempProject.Create(
				("A.cvl", sourceA),
				("B.cvl", sourceB),
				("LibA.cvl", "namespace LibA;\npublic int Alpha() { return 1; }\n"),
				("LibB.cvl", "namespace LibB;\npublic int Beta() { return 2; }\n"));

			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var snapshot = project.InitialSnapshot;
			var documentA = snapshot.GetDocument(project.GetDocumentId("A.cvl"));
			var documentB = snapshot.GetDocument(project.GetDocumentId("B.cvl"));

			var analysis = snapshot.GetAnalysis();
			Assert.NotNull(analysis.BinderContext);
			var binderContext = analysis.BinderContext!;
			var baselineUnit = binderContext.CurrentUnit;
			var baselineNamespace = binderContext.CurrentNamespace;

			var expectedA = documentA.GetCompletions(positionA);
			var expectedB = documentB.GetCompletions(positionB);

			Assert.Contains(expectedA.Candidates, c => c.Label == "Alpha");
			Assert.DoesNotContain(expectedA.Candidates, c => c.Label == "Beta");
			Assert.Contains(expectedB.Candidates, c => c.Label == "Beta");
			Assert.DoesNotContain(expectedB.Candidates, c => c.Label == "Alpha");

			var alpha = Assert.Single(expectedA.Candidates, candidate => candidate.Label == "Alpha");
			var beta = Assert.Single(expectedB.Candidates, candidate => candidate.Label == "Beta");
			Assert.NotNull(alpha.ItemId);
			Assert.NotNull(beta.ItemId);
			var resolvedA = snapshot.ResolveCompletion(alpha.ItemId.Value);
			var resolvedB = snapshot.ResolveCompletion(beta.ItemId.Value);
			Assert.NotNull(resolvedA);
			Assert.NotNull(resolvedB);

			Parallel.For(0, 64, i =>
			{
				var actual = (i & 1) == 0
					? documentA.GetCompletions(positionA)
					: documentB.GetCompletions(positionB);
				var expected = (i & 1) == 0 ? expectedA : expectedB;

				Assert.Equal(expected.ReplacementRange, actual.ReplacementRange);
				Assert.True(expected.Candidates.SequenceEqual(actual.Candidates));
				var resolved = (i & 1) == 0
					? snapshot.ResolveCompletion(beta.ItemId.Value)
					: snapshot.ResolveCompletion(alpha.ItemId.Value);
				Assert.Equal((i & 1) == 0 ? resolvedB : resolvedA, resolved);
			});

			var afterA = documentA.GetCompletions(positionA);
			var afterB = documentB.GetCompletions(positionB);
			Assert.True(expectedA.Candidates.SequenceEqual(afterA.Candidates));
			Assert.True(expectedB.Candidates.SequenceEqual(afterB.Candidates));
			Assert.Same(baselineUnit, binderContext.CurrentUnit);
			Assert.Equal(baselineNamespace, binderContext.CurrentNamespace);
		});
	}

	/// <summary>
	/// Distinct snapshots own distinct resolution gates, so retaining or acquiring one
	/// context's gate never blocks semantic work on an independent snapshot.
	/// </summary>
	[Fact]
	public void IndependentSnapshotsUseDistinctResolutionGates()
	{
		Timed.Out(() =>
		{
			const string baseSource = "namespace First;\npublic int Alpha() { return 1; }\nint main() { return Al|; }\n";
			const string editedSource = "namespace Second;\npublic int Beta() { return 2; }\nint main() { return Bet|; }\n";
			var basePosition = baseSource.IndexOf('|');
			var editedPosition = editedSource.IndexOf('|');
			using var fixture = TempProject.Create(("Main.cvl", baseSource.Remove(basePosition, 1)));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var original = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var edited = original.WithDocument(documentId, SourceText.From(editedSource.Remove(editedPosition, 1)));

			var originalContext = original.GetAnalysis().BinderContext!;
			var editedContext = edited.GetAnalysis().BinderContext!;
			Assert.NotSame(originalContext.ResolutionGate, editedContext.ResolutionGate);

			using var held = new ManualResetEventSlim();
			using var release = new ManualResetEventSlim();
			var holder = Task.Run(() =>
			{
				lock (originalContext.ResolutionGate)
				{
					held.Set();
					release.Wait();
				}
			});
			Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
			try
			{
				var completions = edited.GetDocument(documentId).GetCompletions(editedPosition);
				Assert.Contains(completions.Candidates, candidate => candidate.Label == "Beta");
				Assert.DoesNotContain(completions.Candidates, candidate => candidate.Label == "Alpha");
			}
			finally
			{
				release.Set();
				Assert.True(holder.Wait(TimeSpan.FromSeconds(10)));
			}

			GC.KeepAlive(original);
			GC.KeepAlive(edited);
		});
	}

	/// <summary>
	/// Concurrent old and new snapshots keep completion lexical environments and layout
	/// targets isolated; no process-wide lock or mutable ambient state crosses revisions.
	/// </summary>
	[Fact]
	public void ConcurrentOldAndNewSnapshotsKeepCompletionAndLayoutIsolated()
	{
		Timed.Out(() =>
		{
			const string oldSource = "namespace OldScope;\npublic struct OldValue { public nint Size; }\npublic int OldOnly() { return 1; }\nint main() { return Old|; }\n";
			const string newSource = "namespace NewScope;\npublic struct NewValue { public nint Size; }\npublic int NewOnly() { return 2; }\nint main() { return New|; }\n";
			var oldPosition = oldSource.IndexOf('|');
			var newPosition = newSource.IndexOf('|');
			using var fixture = TempProject.Create(("Main.cvl", oldSource.Remove(oldPosition, 1)));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var original = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var document = original.GetDocument(documentId);
			var edited = ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot>
				{
					[document.Id] = new DocumentSnapshot(document.Id, document.FilePath, SourceText.From(newSource.Remove(newPosition, 1)), null),
				},
				previous: original,
				target: new WorkspaceSemanticInputs.TargetInput("i686-pc-linux-gnu", 4));

			var oldExpected = original.GetDocument(documentId).GetCompletions(oldPosition);
			var newExpected = edited.GetDocument(documentId).GetCompletions(newPosition);
			Assert.Contains(oldExpected.Candidates, candidate => candidate.Label == "OldOnly");
			Assert.DoesNotContain(oldExpected.Candidates, candidate => candidate.Label == "NewOnly");
			Assert.Contains(newExpected.Candidates, candidate => candidate.Label == "NewOnly");
			Assert.DoesNotContain(newExpected.Candidates, candidate => candidate.Label == "OldOnly");

			var oldLayoutName = oldSource.IndexOf("OldValue", StringComparison.Ordinal);
			var newLayoutName = newSource.IndexOf("NewValue", StringComparison.Ordinal);
			Parallel.For(0, 64, index =>
			{
				var useOld = (index & 1) == 0;
				var snapshot = useOld ? original : edited;
				var position = useOld ? oldPosition : newPosition;
				var expected = useOld ? oldExpected : newExpected;
				var actual = snapshot.GetDocument(documentId).GetCompletions(position);
				Assert.True(expected.Candidates.SequenceEqual(actual.Candidates));

				var layout = snapshot.GetTypeLayoutAtPosition(documentId, useOld ? oldLayoutName : newLayoutName);
				Assert.NotNull(layout);
			});

			Assert.Equal(IntPtr.Size, original.GetTypeLayoutAtPosition(documentId, oldLayoutName)!.Size);
			Assert.Equal(4L, edited.GetTypeLayoutAtPosition(documentId, newLayoutName)!.Size);
			Assert.Contains("OldOnly", original.GetDocument(documentId).Text.ToString());
			Assert.DoesNotContain("NewOnly", original.GetDocument(documentId).Text.ToString());
			Assert.Contains("NewOnly", edited.GetDocument(documentId).Text.ToString());
			GC.KeepAlive(project);
			GC.KeepAlive(original);
		});
	}

	/// <summary>
	/// Concurrent demands on independently targeted snapshots resolve layout from each
	/// snapshot's explicit environment without sharing ambient lexical state.
	/// </summary>
	[Fact]
	public void ConcurrentSnapshotsWithDifferentTargetsKeepLayoutStateIsolated()
	{
		Timed.Out(() =>
		{
			const string source = "namespace First;\npublic struct TargetQuery { public nint Value; }\nint main() { return 0; }\n";
			using var fixture = TempProject.Create(("Main.cvl", source));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var original = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var document = original.GetDocument(documentId);
			DocumentSnapshot Copy()
			{
				return new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
			}

			var wide = ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = Copy() },
				target: new WorkspaceSemanticInputs.TargetInput("x86_64-pc-linux-gnu", 8));
			var narrow = ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = Copy() },
				previous: wide,
				target: new WorkspaceSemanticInputs.TargetInput("i686-pc-linux-gnu", 4));
			var position = source.IndexOf("TargetQuery", StringComparison.Ordinal);

			Parallel.For(0, 64, index =>
			{
				var snapshot = (index & 1) == 0 ? wide : narrow;
				var expected = (index & 1) == 0 ? 8L : 4L;
				var layout = snapshot.GetTypeLayoutAtPosition(documentId, position);
				Assert.NotNull(layout);
				Assert.Equal(expected, layout!.Size);
			});

			Assert.Equal(8L, wide.GetTypeLayoutAtPosition(documentId, position)!.Size);
			Assert.Equal(4L, narrow.GetTypeLayoutAtPosition(documentId, position)!.Size);
			Assert.Null(wide.GetAnalysis().BinderContext!.CurrentUnit);
			Assert.Null(narrow.GetAnalysis().BinderContext!.CurrentUnit);
			GC.KeepAlive(original);
		});
	}

}
