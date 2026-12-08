using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Show Type Layout resolves the same way the compiler does: a type declaration, a type use, a
/// variable or parameter whose type is written down, and a local whose type the compiler inferred
/// from its initializer. A position the compiler cannot type is unavailable rather than guessed
/// (§25, §54).
/// </summary>
public sealed class TypeLayoutViewTests
{
	private static (CvoloProject Project, ProjectSnapshot Snapshot, DocumentSnapshot Document, TempProject Fixture) Open(
		params (string File, string Source)[] files)
	{
		var fixture = TempProject.Create(files);
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		return (project, snapshot, snapshot.GetDocument(project.GetDocumentId(files[0].File)), fixture);
	}

	private static int At(string source, string needle, int start = 0) =>
		source.IndexOf(needle, start, StringComparison.Ordinal);

	private const string Source =
		"public struct Header\n" +
		"{\n" +
		"    public byte Kind;\n" +
		"    public int Length;\n" +
		"}\n" +
		"\n" +
		"Header GetHeader()\n" +
		"{\n" +
		"    return Header { Kind: 0, Length: 0 };\n" +
		"}\n" +
		"\n" +
		"T Identity<T>(T item)\n" +
		"{\n" +
		"    return item;\n" +
		"}\n" +
		"\n" +
		"int main()\n" +
		"{\n" +
		"    val Header value = GetHeader();\n" +
		"    var inferred = GetHeader();\n" +
		"    val int total = value.Length;\n" +
		"    return total;\n" +
		"}\n";

	[Fact]
	public void ATypeDeclaration_ResolvesTheDeclaredType()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "public struct Header") + "public struct ".Length);

			Assert.NotNull(layout);
			Assert.Equal("Header", layout!.TypeDisplay);
			Assert.Equal(8, layout.Size);
		}
	}

	[Fact]
	public void ATypeUse_ResolvesTheNamedType()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "val Header value") + "val ".Length);

			Assert.NotNull(layout);
			Assert.Equal("Header", layout!.TypeDisplay);
			Assert.Equal(new[] { "Kind", "Length" }, layout.Members.Select(member => member.Name));
		}
	}

	[Fact]
	public void AKnownVariable_ResolvesItsDeclaredType()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "val Header value") + "val Header ".Length);

			Assert.NotNull(layout);
			Assert.Equal("Header", layout!.TypeDisplay);
			Assert.Equal(8, layout.Size);
			Assert.Equal(4, layout.Alignment);
		}
	}

	[Fact]
	public void AVariableWhoseNameAlsoAppearsInItsDeclaration_ResolvesItsType()
	{
		// The name `v` also appears in the keyword `val` and as a prefix of `Vec`, so a resolver that
		// matched any substring would find the name span in the wrong place and give up on the value.
		const string source =
			"public struct Vec\n" +
			"{\n" +
			"    public int X;\n" +
			"    public int Y;\n" +
			"}\n" +
			"\n" +
			"int main()\n" +
			"{\n" +
			"    val Vec v = Vec { X: 1, Y: 2 };\n" +
			"    return v.X;\n" +
			"}\n";

		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(source, "val Vec v") + "val Vec ".Length);

			Assert.NotNull(layout);
			Assert.Equal("Vec", layout!.TypeDisplay);
			Assert.Equal(new[] { "X", "Y" }, layout.Members.Select(member => member.Name));
		}
	}

	[Fact]
	public void AnInferredLocal_ResolvesTheTypeTheCompilerInferred()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "var inferred") + "var ".Length);

			Assert.NotNull(layout);
			Assert.Equal("Header", layout!.TypeDisplay);

			// The value symbol has no source of its own to navigate to, so the layout points at the
			// type the compiler inferred, not at the editor guessing from the initializer.
			Assert.NotNull(layout.Definition);
			Assert.Equal(
				At(Source, "public struct Header") + "public struct ".Length,
				layout.Definition!.SelectionSpan.Start);
		}
	}

	[Fact]
	public void AFieldUse_ResolvesTheFieldsOwnType()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "value.Length") + "value.".Length);

			Assert.NotNull(layout);
			Assert.Equal("int", layout!.TypeDisplay);
			Assert.Equal(4, layout.Size);
		}
	}

	[Fact]
	public void AValueWhoseTypeTheCompilerCannotResolve_IsUnavailableRatherThanGuessed()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			// A type parameter is not a concrete layout, so there is nothing honest to show.
			var parameter = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "T item") + "T ".Length);
			Assert.Null(parameter);

			// A position with no symbol at all is unavailable for the same reason.
			Assert.Null(x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(Source, "return total;")));
		}
	}

	[Fact]
	public void ALayoutCarriesASubjectTheClientCanAskForAgain()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var atSource = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(Source, "public struct Header") + "public struct ".Length);

			Assert.NotNull(atSource);
			Assert.Equal("Header", atSource!.Subject);

			// The subject is what a client stores. Asking again with it re-resolves against the
			// current snapshot and yields the same compiler facts, including the navigation.
			var bySubject = x.Snapshot.GetTypeLayoutBySubject(x.Document.Id, atSource.Subject!);

			Assert.NotNull(bySubject);
			Assert.Equal(atSource.TypeDisplay, bySubject!.TypeDisplay);
			Assert.Equal(atSource.Size, bySubject.Size);
			Assert.Equal(atSource.Alignment, bySubject.Alignment);
			Assert.Equal(
				atSource.Members.Select(member => member.Name),
				bySubject.Members.Select(member => member.Name));
			Assert.Equal("Header", bySubject.Subject);
			Assert.Equal(
				At(Source, "public struct Header") + "public struct ".Length,
				bySubject.Definition!.SelectionSpan.Start);
		}
	}

	[Fact]
	public void ASubjectThatNoLongerNamesAType_IsUnavailableRatherThanStale()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			// A type that was renamed or removed stops resolving, so the open view can say so
			// instead of keeping the numbers it last saw.
			Assert.Null(x.Snapshot.GetTypeLayoutBySubject(x.Document.Id, "Renamed"));

			// A blank subject is the same kind of absence, not an error.
			Assert.Null(x.Snapshot.GetTypeLayoutBySubject(x.Document.Id, "   "));
		}
	}

	private const string NamespacedSource =
		"namespace App;\n" +
		"\n" +
		"public struct Header\n" +
		"{\n" +
		"    public byte Kind;\n" +
		"    public int Length;\n" +
		"}\n" +
		"\n" +
		"int main()\n" +
		"{\n" +
		"    return 0;\n" +
		"}\n";

	[Fact]
	public void ATypeInANamespace_ResolvesLikeOneAtTheTopLevel()
	{
		var x = Open(("Main.cvl", NamespacedSource));
		using (x.Fixture)
		{
			// A type declared in a namespace is registered under its mangled name, so resolving it
			// has to happen inside the declaring unit rather than against whatever unit bound last.
			var atSource = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(NamespacedSource, "public struct Header") + "public struct ".Length);

			Assert.NotNull(atSource);
			Assert.Equal("App.Header", atSource!.TypeDisplay);
			Assert.Equal(8, atSource.Size);
			Assert.Equal(4, atSource.Alignment);

			var bySubject = x.Snapshot.GetTypeLayoutBySubject(x.Document.Id, "Header");

			Assert.NotNull(bySubject);
			Assert.Equal("App.Header", bySubject!.TypeDisplay);
			Assert.Equal(8, bySubject.Size);
			Assert.Equal(new[] { "Kind", "Length" }, bySubject.Members.Select(member => member.Name));
		}
	}

	/// <summary>
	/// Actual workspace revisions retain unaffected physical queries while a body edit is
	/// rebound. A storage change must produce the same layout as an independent cold workspace.
	/// </summary>
	[Fact]
	public void BodyEditReusesPhysicalLayoutAndFieldEditRecomputes()
	{
		const string source = """
			public struct QueryHeader
			{
				public int Length;
			}

			int main()
			{
				return 0;
			}
			""";

		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var old = x.Snapshot;
			var document = x.Document.Id;
			var position = At(source, "QueryHeader");
			var original = old.GetTypeLayoutAtPosition(document, position);
			Assert.NotNull(original);
			Assert.Equal(4L, original.Size);

			var bodyEdit = source.Replace("return 0;", "return 1;", StringComparison.Ordinal);
			var edited = old.WithDocument(document, SourceText.From(bodyEdit));
			var unchanged = edited.GetTypeLayoutAtPosition(document, position);
			Assert.NotNull(unchanged);
			Assert.Equal(original.Size, unchanged.Size);
			Assert.Equal(original.Alignment, unchanged.Alignment);
			Assert.True(edited.SemanticQueries.Statistics.Reuses > 0);

			var fieldEdit = bodyEdit.Replace("int Length;", "long Length;", StringComparison.Ordinal);
			var changed = edited.WithDocument(document, SourceText.From(fieldEdit));
			var actual = changed.GetTypeLayoutAtPosition(document, position);
			Assert.NotNull(actual);
			Assert.Equal(8L, actual.Size);
			Assert.True(changed.SemanticQueries.Statistics.Computations > 0);
			Assert.Equal(4L, old.GetTypeLayoutAtPosition(document, position)!.Size);

			var cold = Open(("Main.cvl", fieldEdit));
			using (cold.Fixture)
			{
				var expected = cold.Snapshot.GetTypeLayoutAtPosition(cold.Document.Id, position);
				Assert.NotNull(expected);
				Assert.Equal(expected.Size, actual.Size);
				Assert.Equal(expected.Alignment, actual.Alignment);
				Assert.Equal(expected.Members.Select(member => (member.Name, member.Offset, member.Size)),
					actual.Members.Select(member => (member.Name, member.Offset, member.Size)));
			}
		}
	}

	/// <summary>
	/// Real managed workspace consumers must agree on edited layouts and diagnostics
	/// when ancestor reuse and retained query results are disabled.
	/// </summary>
	[Fact]
	public void WorkspaceLayoutAgreesAcrossCacheModes()
	{
		var x = Open(("Main.cvl", Source));
		using (x.Fixture)
		{
			var old = x.Snapshot;
			var id = x.Document.Id;
			Assert.NotNull(old.GetTypeLayoutBySubject(id, "Header"));
			var source = Source.Replace("int Length;", "long Length;", StringComparison.Ordinal);
			var warm = old.WithDocument(id, SourceText.From(source), QueryCacheMode.Warm);
			var cold = old.WithDocument(id, SourceText.From(source), QueryCacheMode.Cold);
			var uncached = old.WithDocument(id, SourceText.From(source), QueryCacheMode.Uncached);

			var expected = warm.GetTypeLayoutBySubject(id, "Header");
			Assert.NotNull(expected);
			foreach (var snapshot in new[] { cold, uncached })
			{
				var actual = snapshot.GetTypeLayoutBySubject(id, "Header");
				Assert.NotNull(actual);
				Assert.Equal(expected.Size, actual.Size);
				Assert.Equal(expected.Alignment, actual.Alignment);
				Assert.Equal(expected.Members.Select(member => (member.Name, member.Offset, member.Size)),
					actual.Members.Select(member => (member.Name, member.Offset, member.Size)));
				Assert.Equal(warm.GetDocument(id).GetDiagnostics().Select(d => (d.Id, d.Message)),
					snapshot.GetDocument(id).GetDiagnostics().Select(d => (d.Id, d.Message)));
				Assert.Equal(0L, snapshot.SemanticQueries.Statistics.Reuses);
			}

			Assert.Equal(0, uncached.SemanticQueries.Statistics.Entries);
		}
	}

	/// <summary>
	/// A real managed workspace uses the explicitly selected target, not
	/// the host architecture. A target edit changes physical storage and
	/// body environment while leaving the previous revision usable.
	/// </summary>
	[Fact]
	public async Task TargetEditChangesLayoutWithoutChangingPreviousRevision()
	{
		const string source = "public struct QueryWord { public nint Word; public byte Tag; } int main() { return 0; }";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			ProjectSnapshot Create(ProjectSnapshot previous, string triple, int bytes, QueryCacheMode mode)
			{
				var document = new DocumentSnapshot(x.Document.Id, x.Document.FilePath, x.Document.Text, null);
				return ProjectSnapshot.CreateOwned(previous.ProjectId,
					new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = document },
					previous: previous, queryMode: mode, target: new WorkspaceSemanticInputs.TargetInput(triple, bytes));
			}

			var wide = Create(x.Snapshot, "x86_64-pc-linux-gnu", 8, QueryCacheMode.Warm);
			var id = x.Document.Id;
			var first = wide.GetTypeLayoutBySubject(id, "QueryWord");
			Assert.NotNull(first);
			Assert.Equal(16L, first.Size);
			Assert.Equal(8L, first.Alignment);

			foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
			{
				var narrow = Create(wide, "i686-pc-linux-gnu", 4, mode);
				var results = await Task.WhenAll(
					Task.Run(() => wide.GetTypeLayoutBySubject(id, "QueryWord")),
					Task.Run(() => narrow.GetTypeLayoutBySubject(id, "QueryWord")));
				Assert.Equal(16L, results[0]!.Size);
				Assert.Equal(8L, results[1]!.Size);
				Assert.Equal(4L, results[1]!.Alignment);
				Assert.Empty(narrow.GetDocument(id).GetDiagnostics());
				Assert.NotSame(wide.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp, narrow.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp);
				Assert.True(narrow.SemanticQueries.GetFamilyStatistics("layout").Computations > 0);

				var edited = narrow.WithDocument(id, SourceText.From(source.Replace("return 0;", "return 1;", StringComparison.Ordinal)));
				Assert.Same(narrow.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp, edited.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp);
				Assert.Equal(8L, edited.GetTypeLayoutBySubject(id, "QueryWord")!.Size);
			}

			Assert.Equal(16L, wide.GetTypeLayoutBySubject(id, "QueryWord")!.Size);
			GC.KeepAlive(wide);
		}
	}

}
