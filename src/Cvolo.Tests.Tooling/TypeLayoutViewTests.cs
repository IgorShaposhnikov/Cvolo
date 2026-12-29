using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Layout;
using Cvolo.Packaging;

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
	public void PrimitiveCharacterAndStringLayouts_ShareCompilerTargetFacts()
	{
		const string source =
			"int main()\n" +
			"{\n" +
			"    val char scalar = 'Я';\n" +
			"    val nchar raw = (nchar)65;\n" +
			"    val string text = \"A\";\n" +
			"    return 0;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var charLayout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(source, "val char scalar") + "val char ".Length);
			var ncharLayout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(source, "val nchar raw") + "val nchar ".Length);
			var stringLayout = x.Snapshot.GetTypeLayoutAtPosition(
				x.Document.Id, At(source, "val string text") + "val string ".Length);

			Assert.NotNull(charLayout);
			Assert.Equal(4, charLayout!.Size);
			Assert.Equal(4, charLayout.Alignment);
			Assert.NotNull(ncharLayout);
			Assert.Equal(1, ncharLayout!.Size);
			Assert.Equal(1, ncharLayout.Alignment);
			Assert.NotNull(stringLayout);
			Assert.Equal(IntPtr.Size, stringLayout!.Size);
			Assert.Equal(IntPtr.Size, stringLayout.Alignment);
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
			Assert.Equal(["Kind", "Length"], layout.Members.Select(member => member.Name));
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
			Assert.Equal(["Kind", "Length"], bySubject.Members.Select(member => member.Name));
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

	/// <summary>
	/// Imported layout facts come from the serialized producer plan. An unchanged consumer
	/// reuses them; replacing that producer with a different valid plan recomputes the layout.
	/// </summary>
	[Fact]
	public void ImportedLayoutPlanChangesWithSerializedProducer()
	{
		const string source = "using Layout; int main() { var Data data; return data.Value; }";
		var target = TargetTriple.HostTriple();
		var fields = new[]
		{
			new PackageApiStructField("byte", "Kind", Visibility.Public),
			new PackageApiStructField("int", "Value", Visibility.Public),
			new PackageApiStructField("byte", "Flags", Visibility.Public),
		};

		PackageApiMetadata Metadata(StructLayoutPlan plan)
		{
			var identity = PackageApiMetadata.ComputeStructFingerprint("Data", null, fields, Array.Empty<string>());
			return new PackageApiMetadata
			{
				Units =
				[
					new PackageApiUnit
					{
						Namespace = "Layout",
						Structs = [new PackageApiStruct { Name = "Data", Fields = fields }]
					}
				],
				TargetLayouts =
				[
					new PackageApiTargetLayout
					{
						Target = target,
						PointerBytes = IntPtr.Size,
						LayoutRevision = LayoutCompatibility.CurrentRevision,
						AbiRevision = AbiSignaturePlan.ContractRevision,
						StructLayouts = [PackageStructLayout.From("Layout.Data", identity, plan)]
					}
				]
			};
		}

		var initialPlan = new StructLayoutPlan("Layout.Data", target, IntPtr.Size, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Value", "int", 1, 1, 4, 4, 4),
			new StructLayoutField("Flags", "byte", 2, 2, 8, 1, 1),
		], 12, 4, 6,
		[
			new TypeLayoutPaddingInfo(1, 3, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(9, 3, TypeLayoutPaddingKind.Tail),
		]);
		var (original, document) = ExternalPackageToolingFixture.Create(source, Metadata(initialPlan), "Layout",
			targetDisplay: target, pointerBytes: IntPtr.Size);

		var originalLayout = original.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(originalLayout);
		Assert.Equal(12L, originalLayout!.Size);
		Assert.Equal(new long[] { 0, 4, 8 }, originalLayout.Members.Select(member => member.Offset));

		var unchanged = original.WithDocument(document.Id, document.Text);
		var reusedLayout = unchanged.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(reusedLayout);
		Assert.Equal(originalLayout.Size, reusedLayout!.Size);
		Assert.Equal(originalLayout.Members.Select(member => member.Offset), reusedLayout.Members.Select(member => member.Offset));
		Assert.True(unchanged.SemanticQueries.GetFamilyStatistics("layout").Reuses > 0);
		Assert.Equal(0L, unchanged.SemanticQueries.GetFamilyStatistics("layout").Computations);

		var optimizedPlan = new StructLayoutPlan("Layout.Data", target, IntPtr.Size, StructLayoutPolicy.Optimized,
		[
			new StructLayoutField("Value", "int", 1, 0, 0, 4, 4),
			new StructLayoutField("Kind", "byte", 0, 1, 4, 1, 1),
			new StructLayoutField("Flags", "byte", 2, 2, 5, 1, 1),
		], 8, 4, 6, [new TypeLayoutPaddingInfo(6, 2, TypeLayoutPaddingKind.Tail)]);
		var (producer, _) = ExternalPackageToolingFixture.Create(source, Metadata(optimizedPlan), "Layout",
			targetDisplay: target, pointerBytes: IntPtr.Size);
		var currentDocument = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
		var replaced = ProjectSnapshot.CreateOwned(original.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = currentDocument },
			producer.ExternalUnits.Select(unit => unit.CreateIndependentUnit() with { ArtifactFingerprint = "replacement-layout" }).ToArray(),
			previous: unchanged,
			queryMode: QueryCacheMode.Warm);
		var replacedLayout = replaced.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(replacedLayout);
		Assert.Equal(8L, replacedLayout!.Size);
		Assert.Equal(new long[] { 0, 4, 5 }, replacedLayout.Members.Select(member => member.Offset));
		Assert.True(replaced.SemanticQueries.GetFamilyStatistics("layout").Computations > 0);

		GC.KeepAlive(original);
		GC.KeepAlive(unchanged);
	}

	/// <summary>
	/// Imported producer plans follow the session's explicit target selection. Changing the
	/// target selects the matching persisted plan and leaves the previous snapshot revision intact.
	/// </summary>
	[Fact]
	public void ImportedLayoutPlanFollowsTargetSelection()
	{
		const string source = "using Layout; int main() { var Data data; return 0; }";
		var wide = "x86_64-pc-linux-gnu";
		var narrow = "i686-pc-linux-gnu";
		var fields = new[]
		{
			new PackageApiStructField("byte", "Kind", Visibility.Public),
			new PackageApiStructField("nint", "Word", Visibility.Public),
			new PackageApiStructField("byte", "Flags", Visibility.Public),
		};
		var identity = PackageApiMetadata.ComputeStructFingerprint("Data", null, fields, Array.Empty<string>());
		var widePlan = new StructLayoutPlan("Layout.Data", wide, 8, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 8, 8, 8),
			new StructLayoutField("Flags", "byte", 2, 2, 16, 1, 1),
		], 24, 8, 10,
		[
			new TypeLayoutPaddingInfo(1, 7, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(17, 7, TypeLayoutPaddingKind.Tail),
		]);
		var narrowPlan = new StructLayoutPlan("Layout.Data", narrow, 4, StructLayoutPolicy.Sequential,
		[
			new StructLayoutField("Kind", "byte", 0, 0, 0, 1, 1),
			new StructLayoutField("Word", "nint", 1, 1, 4, 4, 4),
			new StructLayoutField("Flags", "byte", 2, 2, 8, 1, 1),
		], 12, 4, 6,
		[
			new TypeLayoutPaddingInfo(1, 3, TypeLayoutPaddingKind.Internal),
			new TypeLayoutPaddingInfo(9, 3, TypeLayoutPaddingKind.Tail),
		]);
		var metadata = new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "Layout",
					Structs = [new PackageApiStruct { Name = "Data", Fields = fields }]
				}
			],
			TargetLayouts =
			[
				new PackageApiTargetLayout
				{
					Target = wide,
					PointerBytes = 8,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					StructLayouts = [PackageStructLayout.From("Layout.Data", identity, widePlan)]
				},
				new PackageApiTargetLayout
				{
					Target = narrow,
					PointerBytes = 4,
					LayoutRevision = LayoutCompatibility.CurrentRevision,
					AbiRevision = AbiSignaturePlan.ContractRevision,
					StructLayouts = [PackageStructLayout.From("Layout.Data", identity, narrowPlan)]
				}
			]
		};
		var (wideSnapshot, document) = ExternalPackageToolingFixture.Create(
			source,
			metadata,
			"Layout",
			targetDisplay: wide,
			pointerBytes: 8,
			target: new WorkspaceSemanticInputs.TargetInput(wide, 8));

		var wideLayout = wideSnapshot.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(wideLayout);
		Assert.Equal(wide, wideLayout!.TargetDisplay);
		Assert.Equal(24L, wideLayout.Size);
		Assert.Equal(new long[] { 0, 8, 16 }, wideLayout.Members.Select(member => member.Offset));

		var narrowUnits = ExternalPackageToolingFixture.CreateUnits("Layout", "1.0.0", metadata, narrow, 4)
			.Select(unit => unit with { ArtifactFingerprint = "narrow-layout" })
			.ToArray();
		var currentDocument = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
		var narrowSnapshot = ProjectSnapshot.CreateOwned(
			wideSnapshot.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = currentDocument },
			narrowUnits,
			previous: wideSnapshot,
			queryMode: QueryCacheMode.Warm,
			target: new WorkspaceSemanticInputs.TargetInput(narrow, 4));

		var narrowLayout = narrowSnapshot.GetTypeLayoutBySubject(document.Id, "Data");
		Assert.NotNull(narrowLayout);
		Assert.Equal(narrow, narrowLayout!.TargetDisplay);
		Assert.Equal(12L, narrowLayout.Size);
		Assert.Equal(new long[] { 0, 4, 8 }, narrowLayout.Members.Select(member => member.Offset));
		Assert.Empty(narrowSnapshot.GetDocument(document.Id).GetDiagnostics());
		Assert.Equal(24L, wideSnapshot.GetTypeLayoutBySubject(document.Id, "Data")!.Size);
		Assert.NotSame(
			wideSnapshot.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp,
			narrowSnapshot.CompilationInputs.Read(WorkspaceSemanticInputs.Target).Stamp);

		var persisted = Assert.Single(metadata.ResolveStructLayouts(narrow, 4)).Value;
		Assert.Equal(persisted.Size, narrowLayout.Size);
		Assert.Equal(persisted.Alignment, narrowLayout.Alignment);
		Assert.Equal(
			persisted.Fields.OrderBy(field => field.DeclarationIndex).Select(field => field.Offset),
			narrowLayout.Members.Select(member => member.Offset));
		GC.KeepAlive(wideSnapshot);
	}

	[Fact]
	public void DeclarationShapeEditUpdatesLayoutAndDependentBodyGraph()
	{
		const string source = "public struct Header { public int Length; }\nint Read(Header header) { return header.Length; }\nint main() { return 0; }\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var original = x.Snapshot;
			var documentId = x.Document.Id;
			var originalLayout = original.GetTypeLayoutAtPosition(documentId, At(source, "Header"));
			var originalBody = BindBody(original, "Read");

			var editedSource = source.Replace("public int Length;", "public int Length; public int Width;", StringComparison.Ordinal);
			var edited = original.WithDocument(documentId, SourceText.From(editedSource));
			var editedLayout = edited.GetTypeLayoutAtPosition(documentId, At(editedSource, "Header"));
			var editedBody = BindBody(edited, "Read");

			Assert.NotNull(originalLayout);
			Assert.NotNull(editedLayout);
			Assert.True(editedLayout.Size > originalLayout.Size);
			Assert.True(edited.SemanticQueries.GetFamilyStatistics("layout").Computations > 0);
			Assert.Equal(Cvolo.Analysis.BodyGraphStatus.Success, originalBody.Status);
			Assert.Equal(Cvolo.Analysis.BodyGraphStatus.Success, editedBody.Status);
			Assert.NotEqual(originalBody.Revision.Graph, editedBody.Revision.Graph);
			GC.KeepAlive(original);
		}
	}

	[Fact]
	public void TargetEditChangesCompleteBodyRevisionWithoutMutatingPreviousSnapshot()
	{
		const string source = "public struct Header { public nint Value; }\nint Read() { return 0; }\nint main() { return 0; }\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			ProjectSnapshot Create(ProjectSnapshot previous, string triple, int bytes)
			{
				var document = new DocumentSnapshot(x.Document.Id, x.Document.FilePath, x.Document.Text, null);
				return ProjectSnapshot.CreateOwned(
					previous.ProjectId,
					new Dictionary<DocumentId, DocumentSnapshot>
					{
						[document.Id] = document,
					},
					previous: previous,
					queryMode: QueryCacheMode.Warm,
					target: new WorkspaceSemanticInputs.TargetInput(triple, bytes));
			}

			var wide = Create(x.Snapshot, "x86_64-pc-linux-gnu", 8);
			var narrow = Create(wide, "i686-pc-linux-gnu", 4);
			var wideBody = BindBody(wide, "Read");
			var narrowBody = BindBody(narrow, "Read");

			Assert.Equal(Cvolo.Analysis.BodyGraphStatus.Success, wideBody.Status);
			Assert.Equal(Cvolo.Analysis.BodyGraphStatus.Success, narrowBody.Status);
			Assert.NotEqual(wideBody.Revision.Target, narrowBody.Revision.Target);
			Assert.NotEqual(wideBody.Revision.Graph, narrowBody.Revision.Graph);
			GC.KeepAlive(wide);
		}
	}

	/// <summary>
	/// A package default change invalidates the complete body graph that consumes it while
	/// an unrelated local aggregate's physical layout is still reused from the previous snapshot.
	/// </summary>
	[Fact]
	public void PackageDefaultChangeInvalidatesBodyGraphButReusesUnrelatedLayout()
	{
		const string source = "using Layout;\nstruct Local { int Value; }\nint main() { return Observe(); }\n";
		PackageApiMetadata Metadata(string value)
		{
			return new PackageApiMetadata
			{
				Units =
				[
					new PackageApiUnit
					{
						Namespace = "Layout",
						Functions =
						[
							new PackageApiFunction
							{
								Name = "Observe",
								ReturnType = "int",
								Parameters = [new PackageApiParameter("int", "value", new PackageApiParameterDefault("Integer", "int", value))]
							}
						]
					}
				]
			};
		}

		var (original, document) = ExternalPackageToolingFixture.Create(source, Metadata("5"), "Layout");
		var originalLayout = original.GetTypeLayoutBySubject(document.Id, "Local");
		Assert.NotNull(originalLayout);
		Assert.Equal(4L, originalLayout!.Size);
		var originalBody = BindBody(original, "main");
		var currentDocument = new DocumentSnapshot(document.Id, document.FilePath, document.Text, null);
		var replacementUnits = ExternalPackageToolingFixture.CreateUnits("Layout", "1.0.0", Metadata("7"));
		var replaced = ProjectSnapshot.CreateOwned(original.ProjectId,
			new Dictionary<DocumentId, DocumentSnapshot> { [document.Id] = currentDocument },
			replacementUnits,
			previous: original,
			queryMode: QueryCacheMode.Warm);
		var replacedLayout = replaced.GetTypeLayoutBySubject(document.Id, "Local");
		Assert.NotNull(replacedLayout);
		Assert.Equal(originalLayout.Size, replacedLayout!.Size);
		Assert.True(replaced.SemanticQueries.GetFamilyStatistics("layout").Reuses > 0);
		var replacedBody = BindBody(replaced, "main");
		Assert.NotEqual(originalBody.Revision.Graph, replacedBody.Revision.Graph);
		GC.KeepAlive(original);
	}

	private static Cvolo.Analysis.BodyGraphResult BindBody(ProjectSnapshot snapshot, string name)
	{
		var context = snapshot.GetAnalysis().BinderContext!;
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => string.Equals(function.Name, name, StringComparison.Ordinal));
		var key = Cvolo.Analysis.BodyGraphBoundary.GetBodyGraphKey(context, declaration);
		Assert.True(Cvolo.Analysis.BodyGraphBoundary.TryGetPublishedResult(context, Cvolo.Analysis.BodyGraphStage.Bind, key, out var result));
		Assert.NotNull(result);
		return result!;
	}
}
