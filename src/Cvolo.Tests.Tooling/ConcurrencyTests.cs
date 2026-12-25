using System.Collections.Concurrent;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Observability.Abstractions;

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
	/// Independent snapshots own independent immutable semantic publications and are never
	/// serialized through a process-wide lock while answering semantic queries.
	/// </summary>
	[Fact]
	public void IndependentSessionsDoNotSerializeOnGlobalLock()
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

			var originalAnalysis = original.GetAnalysis();
			var editedAnalysis = edited.GetAnalysis();
			Assert.NotSame(originalAnalysis.BinderContext, editedAnalysis.BinderContext);
			Assert.NotSame(originalAnalysis.SemanticSnapshot, editedAnalysis.SemanticSnapshot);
			Assert.NotEqual(originalAnalysis.SemanticSnapshot!.Revision, editedAnalysis.SemanticSnapshot!.Revision);

			Parallel.For(0, 64, index =>
			{
				var useOriginal = (index & 1) == 0;
				var snapshot = useOriginal ? original : edited;
				var position = useOriginal ? basePosition : editedPosition;
				var completions = snapshot.GetDocument(documentId).GetCompletions(position);
				Assert.Contains(completions.Candidates, candidate => candidate.Label == (useOriginal ? "Alpha" : "Beta"));
				Assert.DoesNotContain(completions.Candidates, candidate => candidate.Label == (useOriginal ? "Beta" : "Alpha"));
			});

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

	/// <summary>
	/// Recovery discards provisional store state only for the recovering snapshot;
	/// concurrent completion and diagnostics on recovered/old revisions stay isolated.
	/// </summary>
	[Fact]
	public void ConcurrentRecoveryAndCompletionStayIsolated()
	{
		Timed.Out(() =>
		{
			const string valid = "int Alpha() { return 1; }\nint main() { return Al|; }\n";
			const string malformed = "int Alpha() { return 1; }\nint main() { return Al| }\n";
			var validPos = valid.IndexOf('|');
			var malformedPos = malformed.IndexOf('|');
			using var fixture = TempProject.Create(("Main.cvl", valid.Remove(validPos, 1)));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var original = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var expected = original.GetDocument(documentId).GetCompletions(validPos);
			original.RestartSemanticQueriesForRecovery();
			var edited = original.WithDocument(documentId, SourceText.From(malformed.Remove(malformedPos, 1)));
			Assert.Contains(expected.Candidates, candidate => candidate.Label == "Alpha");

			Parallel.For(0, 48, index =>
			{
				if ((index & 1) == 0)
				{
					var completions = original.GetDocument(documentId).GetCompletions(validPos);
					Assert.True(expected.Candidates.SequenceEqual(completions.Candidates));
					Assert.DoesNotContain(completions.Candidates, candidate => candidate.Label == "Beta");
				}
				else
				{
					var diagnostics = edited.GetDocument(documentId).GetDiagnostics();
					Assert.NotEmpty(diagnostics);
					Assert.Equal(valid.Remove(validPos, 1), original.GetDocument(documentId).Text.ToString());
				}
			});
		});
	}

	/// <summary>
	/// A cancelled or faulted query never publishes a partial result and the snapshot
	/// remains clean for subsequent tooling demands.
	/// </summary>
	[Fact]
	public void CancelledQueryDoesNotPoisonSnapshot()
	{
		var input = new QueryInput<int>("cancel.value");
		using var cancellation = new CancellationTokenSource();
		var attempts = 0;
		var query = new QueryDefinition<int, int>("cancel.query", (context, _) =>
		{
			attempts++;
			if (attempts == 1)
				cancellation.Cancel();
			return context.Read(input) + 1;
		}, revisionIndependent: true);
		using var snapshot = new QuerySnapshot(new QueryInputs().With(input, 41));
		Assert.Throws<OperationCanceledException>(() => snapshot.Get(query, 0, cancellation.Token));
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(42, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(42, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, attempts);
	}

	/// <summary>
	/// Independent target sessions answer layout and completion queries without
	/// serializing or leaking lexical/target state across snapshots.
	/// </summary>
	[Fact]
	public void IndependentTargetsQueriesRemainIsolated()
	{
		Timed.Out(() =>
		{
			const string source = "namespace TargetScope;\npublic struct TargetValue { public nint Size; }\npublic int TargetFn() { return 1; }\nint main() { TargetF|; return 0; }\n";
			var position = source.IndexOf('|');
			using var fixture = TempProject.Create(("Main.cvl", source.Remove(position, 1)));
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var original = project.InitialSnapshot;
			var documentId = project.GetDocumentId("Main.cvl");
			var document = original.GetDocument(documentId);
			var wide = ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot>
				{
					[document.Id] = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null),
				},
				target: new WorkspaceSemanticInputs.TargetInput("x86_64-pc-linux-gnu", 8));
			var narrow = ProjectSnapshot.CreateOwned(original.ProjectId,
				new Dictionary<DocumentId, DocumentSnapshot>
				{
					[document.Id] = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null),
				},
				previous: wide,
				target: new WorkspaceSemanticInputs.TargetInput("i686-pc-linux-gnu", 4));
			var layoutPosition = source.IndexOf("TargetValue", StringComparison.Ordinal);
			var expectedWide = wide.GetDocument(documentId).GetCompletions(position);
			var expectedNarrow = narrow.GetDocument(documentId).GetCompletions(position);
			Assert.Equal(expectedWide.Candidates.Select(candidate => candidate.Label),
				expectedNarrow.Candidates.Select(candidate => candidate.Label));
			Assert.Contains(expectedWide.Candidates, candidate => candidate.Label == "TargetFn");

			Parallel.For(0, 48, index =>
			{
				var useWide = (index & 1) == 0;
				var snapshot = useWide ? wide : narrow;
				var expected = useWide ? 8L : 4L;
				Assert.Equal(expected, snapshot.GetTypeLayoutAtPosition(documentId, layoutPosition)!.Size);
				var completions = snapshot.GetDocument(documentId).GetCompletions(position);
				Assert.Contains(completions.Candidates, candidate => candidate.Label == "TargetFn");
				Assert.True(expectedWide.Candidates.Select(candidate => candidate.Label)
					.SequenceEqual(completions.Candidates.Select(candidate => candidate.Label)));
			});

			Assert.Null(wide.GetAnalysis().BinderContext!.CurrentUnit);
			Assert.Null(narrow.GetAnalysis().BinderContext!.CurrentUnit);
		});
	}

	/// <summary>
	/// Observer exceptions are contained at the observability boundary and never
	/// change semantic query results or published inspection text.
	/// </summary>
	[Fact]
	public void ObserverFailureDoesNotChangeSemanticResults()
	{
		const string source = "int Alpha(int value) { return value + 1; }\nint main() { return Al|; }\n";
		var position = source.IndexOf('|');
		using var fixture = TempProject.Create(("Main.cvl", source.Remove(position, 1)));
		var baselineProject = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var faultyProject = CvoloWorkspace.Create(new ThrowingObserver()).OpenProject(fixture.ProjectFilePath);
		var baseline = baselineProject.InitialSnapshot;
		var faulty = faultyProject.InitialSnapshot;
		var baselineId = baselineProject.GetDocumentId("Main.cvl");
		var faultyId = faultyProject.GetDocumentId("Main.cvl");
		var expectedCompletions = baseline.GetDocument(baselineId).GetCompletions(position);
		var actualCompletions = faulty.GetDocument(faultyId).GetCompletions(position);
		Assert.True(expectedCompletions.Candidates.Select(candidate => candidate.Label)
			.SequenceEqual(actualCompletions.Candidates.Select(candidate => candidate.Label)));
		static string NormalizeDump(IEnumerable<string> texts)
		{
			return string.Join("\n\n", texts.Select(text => string.Join('\n', text.Split('\n')
				.Where(line => !line.StartsWith("  target=", StringComparison.Ordinal)
					&& !line.StartsWith("  policy-revision=", StringComparison.Ordinal)
					&& !line.StartsWith("  revision=", StringComparison.Ordinal)
					&& !line.StartsWith("  body-instance", StringComparison.Ordinal)))));
		}

		Assert.Equal(NormalizeDump(baseline.GetHirDump(baselineId).Select(entry => entry.Text)),
			NormalizeDump(faulty.GetHirDump(faultyId).Select(entry => entry.Text)));
		Assert.Equal(NormalizeDump(baseline.GetMirDump(baselineId).Select(entry => entry.Text)),
			NormalizeDump(faulty.GetMirDump(faultyId).Select(entry => entry.Text)));
		Parallel.For(0, 24, _ =>
		{
			var completions = faulty.GetDocument(faultyId).GetCompletions(position);
			Assert.True(expectedCompletions.Candidates.Select(candidate => candidate.Label)
				.SequenceEqual(completions.Candidates.Select(candidate => candidate.Label)));
		});
	}

	/// <summary>
	/// A pinned historical owner keeps its immutable revision and published queries
	/// coherent across recovery-store replacement and owner disposal.
	/// </summary>
	[Fact]
	public void OldPinnedSnapshotSurvivesRecoveryAndDisposal()
	{
		const string source = "int Alpha() { return 1; }\nint main() { return Al|; }\n";
		var position = source.IndexOf('|');
		using var fixture = TempProject.Create(("Main.cvl", source.Remove(position, 1)));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var original = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		using var pin = original.Pin();
		var expectedCompletions = original.GetDocument(documentId).GetCompletions(position);
		var expectedHir = original.GetHirDump(documentId);
		var expectedMir = original.GetMirDump(documentId);
		original.RestartSemanticQueriesForRecovery();
		original.Dispose();
		Assert.True(original.IsDisposed);
		Assert.Equal(expectedHir, original.GetHirDump(documentId));
		Assert.Equal(expectedMir, original.GetMirDump(documentId));
		Assert.True(expectedCompletions.Candidates.SequenceEqual(
			original.GetDocument(documentId).GetCompletions(position).Candidates));
		Assert.Contains("Alpha", original.GetDocument(documentId).Text.ToString());
	}

	private sealed class ThrowingObserver : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail) => true;

		public IOperationScope BeginOperation(in OperationStart start)
		{
			throw new InvalidOperationException("observer.begin failed");
		}

		public void Emit(in CompilerEvent value)
		{
			throw new InvalidOperationException("observer.emit failed");
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
			throw new InvalidOperationException("observer.lifecycle failed");
		}
	}
}
