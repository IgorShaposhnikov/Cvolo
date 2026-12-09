using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Verifies the document-batched CodeLens query: a zero count is a real result, the declaration
/// itself is never a reference, a member lens is opt-in, and a document with N declarations is
/// served by one project-wide index instead of N scans.
/// </summary>
public sealed class CodeLensServiceTests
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

	private static ToolingCodeLensInfo? ReferenceLensFor(IReadOnlyList<ToolingCodeLensInfo> lenses, DocumentSnapshot document, string name)
	{
		// The reference lens sits on the declaration's own name, so the span must select exactly it.
		return lenses.FirstOrDefault(lens => lens.Kind == ToolingCodeLensKind.References
			&& document.Text.GetText(lens.Range) == name);
	}

	private static ToolingCodeLensInfo LayoutLensFor(IReadOnlyList<ToolingCodeLensInfo> lenses, DocumentSnapshot document, string name) =>
		lenses.First(lens => lens.Kind == ToolingCodeLensKind.Layout && document.Text.GetText(lens.Range) == name);

	private const string Baseline =
		"public struct Unused\n" +
		"{\n" +
		"}\n" +
		"\n" +
		"/// Adds two values.\n" +
		"public nuint Add(nuint a, nuint b)\n" +
		"{\n" +
		"    return a + b;\n" +
		"}\n" +
		"\n" +
		"public struct Header\n" +
		"{\n" +
		"    public byte Kind;\n" +
		"    public int Length;\n" +
		"}\n" +
		"\n" +
		"int main()\n" +
		"{\n" +
		"    val nuint total = Add(1, 2);\n" +
		"    val nuint other = Add(3, 4);\n" +
		"    return (int)total;\n" +
		"}\n";

	[Fact]
	public void UnreferencedDeclaration_ReportsAZeroCount()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses();

			var lens = ReferenceLensFor(lenses, x.Document, "Unused");
			Assert.NotNull(lens);
			Assert.Equal("0 references", lens!.Title);
			Assert.NotNull(lens.ReferenceCount);
			Assert.Equal(0, lens.ReferenceCount!.Count);
		}
	}

	/// <summary>
	/// A trailing comma in a compact named initializer must not destroy the
	/// compilation unit or the navigation data of the following functions.
	/// </summary>
	[Theory]
	[InlineData("Point point(X: 1,)")]
	[InlineData("Point point(X: 1,);")]
	[InlineData("Point point(X: 1, Y: 10);")]
	public void CompactInitializer_PreservesFollowingSemanticFeatures(string initializer)
	{
		var source = "struct Point { int X; int Y; }\n"
			+ "int Add(int left, int right) {\n    " + initializer + "\n    return left + right;\n}\n"
			+ "int Main() { val sum = Add(10, 20); val total = Add(sum, 1); return total; }\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var diagnostics = x.Document.GetDiagnostics();
			if (initializer.Contains(",)", StringComparison.Ordinal))
				Assert.Contains(diagnostics, d => d.Id == "CVL4174" && d.Message.Contains("field initializer", StringComparison.Ordinal));
			else
				Assert.Empty(diagnostics);

			var lenses = x.Document.GetCodeLenses();
			Assert.Equal("2 references", ReferenceLensFor(lenses, x.Document, "Add")?.Title);
			Assert.NotNull(LayoutLensFor(lenses, x.Document, "Point"));

			var tokens = x.Document.GetSemanticTokens();
			var typeStart = source.IndexOf("Point point", StringComparison.Ordinal);
			Assert.Contains(tokens, token => token.Span.Start == typeStart && token.Kind == ToolingSymbolKind.Struct);
			Assert.Contains(tokens, token => x.Document.Text.GetText(token.Span) == "total" && token.Kind == ToolingSymbolKind.Local);
		}
	}

	[Fact]
	public void Declaration_IsNotCountedAsItsOwnReference()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lens = ReferenceLensFor(x.Document.GetCodeLenses(), x.Document, "Add");
			Assert.NotNull(lens);
			Assert.Equal("2 references", lens!.Title);
		}
	}

	[Theory]
	[InlineData("int[2]")]
	[InlineData("int[2][3]")]
	[InlineData("int[2][3][4]")]
	[InlineData("int[")]
	[InlineData("int[2")]
	[InlineData("int[2][")]
	[InlineData("int[2][3")]
	[InlineData("int[2 +")]
	[InlineData("int[2 + 1]")]
	[InlineData("int[(2 + 1) * 2]")]
	[InlineData("int[2][3 + 1]")]
	[InlineData("int[Length")]
	public void IncompleteFixedArrayHead_PreservesFollowingStatementsAndReferenceLenses(string head)
	{
		var message = head.EndsWith(']') ? "Expected a variable name after the type." : "Expected ']' to complete the array extent.";
		AssertIncompleteDeclarationPreservesFollowingStatements(head, head, message);
	}

	[Theory]
	[InlineData("val", "val", "Expected a variable name after 'val'.")]
	[InlineData("var", "var", "Expected a variable name after 'var'.")]
	[InlineData("val g", "g", "Expected ';' after variable declaration.")]
	[InlineData("var g", "g", "Expected ';' after variable declaration.")]
	[InlineData("val int", "val int", "Expected a variable name after the type.")]
	[InlineData("var int", "var int", "Expected a variable name after the type.")]
	[InlineData("val int g", "g", "Expected ';' after variable declaration.")]
	[InlineData("var int g", "g", "Expected ';' after variable declaration.")]
	[InlineData("val g =", "val g =", "Incomplete variable declaration: expected initializer after 'g ='.")]
	[InlineData("var g =", "var g =", "Incomplete variable declaration: expected initializer after 'g ='.")]
	[InlineData("val int g =", "=", "Expected an initializer expression after '='.")]
	[InlineData("var int g =", "=", "Expected an initializer expression after '='.")]
	[InlineData("int*", "int*", "Expected a variable name after the type.")]
	[InlineData("int**", "int**", "Expected a variable name after the type.")]
	[InlineData("ref int", "ref int", "Expected a variable name after the type.")]
	[InlineData("refvar int", "refvar int", "Expected a variable name after the type.")]
	[InlineData("int?", "int?", "Expected a variable name after the type.")]
	[InlineData("Box<int>", "Box<int>", "Expected a variable name after the type.")]
	public void IncompleteDeclarationHead_PreservesFollowingStatementsAndReferenceLenses(string head, string errorText, string message)
	{
		AssertIncompleteDeclarationPreservesFollowingStatements(head, errorText, message);
	}

	/// <summary>
	/// The damaged line must not change diagnostics, references or local classifications
	/// in the unaffected statements, including after the edit is undone.
	/// </summary>
	private static void AssertIncompleteDeclarationPreservesFollowingStatements(string head, string errorText, string message)
	{
		const string source = "int Add(int a, int b) { return a + b; }\n"
			+ "int Main() {\n    val sum = Add(10, 20);\n    val total = Add(sum, 1);\n    return total;\n}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var baselineLenses = x.Document.GetCodeLenses().Where(lens => lens.Kind == ToolingCodeLensKind.References).ToArray();
			Assert.Equal(2, baselineLenses.Length);
			Assert.Equal(2, ReferenceLensFor(baselineLenses, x.Document, "Add")!.ReferenceCount!.Count);
			Assert.Empty(x.Document.GetDiagnostics());

			var offset = source.IndexOf("    val sum", StringComparison.Ordinal);
			var editedSource = source.Insert(offset, "    " + head + "\n\n");
			var editedSnapshot = x.Snapshot.WithDocument(x.Document.Id, SourceText.From(editedSource));
			var edited = editedSnapshot.GetDocument(x.Document.Id);

			var error = Assert.Single(edited.GetDiagnostics());
			Assert.Equal("CVL4174", error.Id);
			Assert.Equal(errorText, edited.Text.GetText(error.Location.Span));
			Assert.Equal(message, error.Message);
			Assert.Equal(offset + 4 + head.LastIndexOf(errorText, StringComparison.Ordinal), error.Location.Span.Start);

			var lenses = edited.GetCodeLenses().Where(lens => lens.Kind == ToolingCodeLensKind.References).ToArray();
			Assert.Equal(baselineLenses.Select(lens => (x.Document.Text.GetText(lens.Range), lens.Title)),
				lenses.Select(lens => (edited.Text.GetText(lens.Range), lens.Title)));

			var tokens = edited.GetSemanticTokens();
			foreach (var name in new[] { "sum", "total" })
			{
				var locals = tokens.Where(token => edited.Text.GetText(token.Span) == name).ToArray();
				Assert.Equal(2, locals.Length);
				Assert.All(locals, token => Assert.Equal(ToolingSymbolKind.Local, token.Kind));
			}

			var restored = editedSnapshot.WithDocument(edited.Id, SourceText.From(source)).GetDocument(edited.Id);
			Assert.Empty(restored.GetDiagnostics());
			Assert.Equal(baselineLenses.Select(lens => lens.Title),
				restored.GetCodeLenses().Where(lens => lens.Kind == ToolingCodeLensKind.References).Select(lens => lens.Title));
		}
	}

	[Theory]
	[InlineData("int[2]")]
	[InlineData("int[\n        2]")]
	public void CompleteFixedArrayType_CanPrecedeLocalNameOnNextLine(string head)
	{
		var source = "int Main() {\n    " + head + "\n    values = { 1, 2 };\n    return values[0];\n}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			Assert.Empty(x.Document.GetDiagnostics());
			Assert.Contains(x.Document.GetSemanticTokens(), token =>
				token.Kind == ToolingSymbolKind.Local && x.Document.Text.GetText(token.Span) == "values");
		}
	}

	[Theory]
	[InlineData("val\n        value = 1;")]
	[InlineData("var\n        value = 1;")]
	[InlineData("val int\n        value = 1;")]
	[InlineData("var int\n        value = 1;")]
	[InlineData("val value =\n        1;")]
	[InlineData("var int value\n        = 1;")]
	public void MultilineLocalDeclaration_RemainsValid(string declaration)
	{
		var source = "int Main() {\n    " + declaration + "\n    return value;\n}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			Assert.Empty(x.Document.GetDiagnostics());
			var locals = x.Document.GetSemanticTokens().Where(token => x.Document.Text.GetText(token.Span) == "value").ToArray();
			Assert.Equal(2, locals.Length);
			Assert.All(locals, token => Assert.Equal(ToolingSymbolKind.Local, token.Kind));
		}
	}

	[Fact]
	public void MemberLenses_AreOffByDefaultAndAppearWhenEnabled()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var byDefault = x.Document.GetCodeLenses();
			Assert.DoesNotContain(byDefault, lens => x.Document.Text.GetText(lens.Range) == "Length");

			var enabled = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { Members = true });
			var field = enabled.FirstOrDefault(lens => lens.Kind == ToolingCodeLensKind.References && x.Document.Text.GetText(lens.Range) == "Length");
			Assert.NotNull(field);
			Assert.Equal("0 references", field!.Title);
		}
	}

	[Fact]
	public void ReferenceLenses_CanBeDisabledEntirely()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { References = false });
			Assert.DoesNotContain(lenses, lens => lens.Kind == ToolingCodeLensKind.References);
		}
	}

	[Fact]
	public void StructDeclaration_ReportsItsSizeAlignmentAndPadding()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lens = LayoutLensFor(x.Document.GetCodeLenses(), x.Document, "Header");
			Assert.Equal("size 8B, align 4B, padding 3B", lens.Title);
			Assert.Equal(8, lens.Layout!.Size);
			Assert.Equal(4, lens.Layout.Alignment);
			Assert.Equal(3, lens.Layout.PaddingSize);
		}
	}

	[Fact]
	public void LayoutLens_CanBeDisabled()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { Layout = false });
			Assert.DoesNotContain(lenses, lens => lens.Kind == ToolingCodeLensKind.Layout);
		}
	}

	[Fact]
	public void GetTypeLayoutAtPosition_ResolvesTheTypeUnderTheCursor()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var onName = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(Baseline, "public struct Header") + "public struct ".Length);
			Assert.NotNull(onName);
			Assert.Equal("Header", onName!.TypeDisplay);
			Assert.Equal(8, onName.Size);
			Assert.Equal([(0L, 1L), (4L, 4L)], onName.Members.Select(member => (member.Offset, member.Size)));
			Assert.Contains(onName.Padding, padding => padding.Kind == ToolingPaddingKind.Internal && padding.Size == 3 && padding.Offset == 1);
			Assert.Equal(3, onName.PaddingSize);
			Assert.Equal(5, onName.PayloadSize);
			Assert.False(string.IsNullOrEmpty(onName.TargetDisplay));

			// A position that binds to no type contributes nothing rather than a host-layout guess.
			Assert.Null(x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(Baseline, "return a + b;")));
			Assert.Throws<ArgumentOutOfRangeException>(() => x.Document.GetTypeLayoutAtPosition(-1));
		}
	}

	[Fact]
	public void LayoutOfAnUnresolvedType_IsNotInvented()
	{
		const string generic = "public struct Pair<T>\n{\n    public T First;\n    public T Second;\n}\n";
		var x = Open(("Main.cvl", generic));
		using (x.Fixture)
		{
			// A generic template has no single layout, so neither a lens nor an inspection is offered.
			Assert.Null(x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(generic, "struct Pair") + "struct ".Length));
			Assert.DoesNotContain(x.Document.GetCodeLenses(), lens => lens.Kind == ToolingCodeLensKind.Layout);
		}
	}

	[Fact]
	public void CrossFileReferences_AreCountedFromTheWholeProject()
	{
		const string types = "public struct Counter\n{\n    public int Total;\n}\n";
		const string usesSource = "public int Bump(Counter counter)\n{\n    return counter.Total + 1;\n}\n";
		const string mainSource =
			"int main()\n" +
			"{\n" +
			"    val Counter counter = Counter { Total: 0 };\n" +
			"    return Bump(counter);\n" +
			"}\n";
		var x = Open(("Types.cvl", types), ("Uses.cvl", usesSource), ("Main.cvl", mainSource));
		using (x.Fixture)
		{
			// Counter is named once per other file, and the declaration itself is excluded, so the
			// count is the three cross-file mentions and nothing more.
			var lens = ReferenceLensFor(x.Document.GetCodeLenses(), x.Document, "Counter");
			Assert.NotNull(lens);
			Assert.Equal("3 references", lens!.Title);

			var uses = x.Snapshot.GetDocument(x.Project.GetDocumentId("Uses.cvl"));
			Assert.Equal("1 reference", ReferenceLensFor(uses.GetCodeLenses(), uses, "Bump")!.Title);

			// A lens belongs to the declaration it annotates, so a field declared in Types.cvl is
			// annotated there and not in every file that mentions it. Only the member access in
			// Uses.cvl is a resolved occurrence of the field.
			var typesDocument = x.Snapshot.GetDocument(x.Project.GetDocumentId("Types.cvl"));
			Assert.Equal("1 reference", ReferenceLensFor(typesDocument.GetCodeLenses(ToolingCodeLensOptions.Default with { Members = true }), typesDocument, "Total")!.Title);
		}
	}

	[Fact]
	public void Overloads_AreCountedIndependently()
	{
		const string source =
			"public int Scale(int value) { return value; }\n" +
			"public int Scale(float value) { return (int)value; }\n" +
			"int main()\n" +
			"{\n" +
			"    val int a = Scale(1);\n" +
			"    val int b = Scale(1.5f);\n" +
			"    return a + b;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var intOverload = At(source, "public int Scale");
			var floatOverload = At(source, "public int Scale", intOverload + 1);
			var lenses = x.Document.GetCodeLenses()
				.Where(lens => lens.Kind == ToolingCodeLensKind.References)
				.ToDictionary(lens => lens.Range.Start, lens => lens.Title);

			// Two declarations share the name, so the counts are distinguished by the declaration
			// range rather than by the name alone: each overload is counted on its own.
			Assert.Equal("1 reference", lenses[intOverload + "public int ".Length]);
			Assert.Equal("1 reference", lenses[floatOverload + "public int ".Length]);
			Assert.Equal("0 references", lenses[At(source, "int main") + "int ".Length]);
		}
	}

	[Fact]
	public void AssociatedFunctionAndOperator_AreCountedLikeAnyOtherDeclaration()
	{
		const string source =
			"public struct Vec2 { public int X; public int Y; }\n" +
			"public extension Vec2\n" +
			"{\n" +
			"    public Vec2 operator +(Vec2 left, Vec2 right) { return left; }\n" +
			"    public int Magnitude(Vec2 value) { return value.X; }\n" +
			"}\n" +
			"int main()\n" +
			"{\n" +
			"    val Vec2 a = Vec2 { X: 1, Y: 2 };\n" +
			"    val Vec2 b = a + a;\n" +
			"    return b.Magnitude();\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses();
			Assert.NotNull(ReferenceLensFor(lenses, x.Document, "Magnitude"));
			Assert.NotNull(ReferenceLensFor(lenses, x.Document, "+"));
		}
	}

	[Fact]
	public void ExtensionBlock_Itself_GetsNoReferenceLens()
	{
		const string source =
			"public struct Vec2 { public int X; }\n" +
			"public extension Vec2 { public int Magnitude(Vec2 value) { return value.X; } }\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lens = x.Document.GetCodeLenses()
				.FirstOrDefault(candidate => candidate.Kind == ToolingCodeLensKind.References
					&& x.Document.Text.GetText(candidate.Range) == "Vec2"
					&& candidate.Range.Start == At(source, "extension Vec2 {") + "extension ".Length);

			Assert.Null(lens);
		}
	}

	[Fact]
	public void SameSpellingOnAnotherSymbol_IsNotCounted()
	{
		const string source =
			"public struct Header { public int Length; }\n" +
			"public struct Frame { public int Length; }\n" +
			"int main()\n" +
			"{\n" +
			"    val Header header = Header { Length: 1 };\n" +
			"    return header.Length;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { Members = true });
			var headerLength = lenses.Single(lens => lens.Kind == ToolingCodeLensKind.References && lens.Range.Start == At(source, "public int Length;") + "public int ".Length);
			var frameLength = lenses.Single(lens => lens.Kind == ToolingCodeLensKind.References && lens.Range.Start == At(source, "public int Length;", At(source, "public int Length;") + 1) + "public int ".Length);

			Assert.Equal("1 reference", headerLength.Title);
			Assert.Equal("0 references", frameLength.Title);
		}
	}

	[Fact]
	public void ConstructorAndGlobal_AreCounted()
	{
		const string source =
			"public struct Slot\n" +
			"{\n" +
			"    public int Value;\n" +
			"}\n" +
			"public extension Slot\n" +
			"{\n" +
			"    public Slot(int value) { Value = value; }\n" +
			"}\n" +
			"public global nuint Limit = 8;\n" +
			"int main()\n" +
			"{\n" +
			"    val Slot slot = Slot(1);\n" +
			"    val nuint limit = Limit;\n" +
			"    return slot.Value + (int)limit;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses();
			Assert.Empty(x.Document.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
			Assert.Equal("1 reference", ReferenceLensFor(lenses, x.Document, "Limit")!.Title);

			// The struct and its constructor share the name, so the constructor lens is selected by
			// its declaration position rather than by the name alone. Constructing the value names
			// the type, so the constructor itself has no reference at its use site.
			var byPosition = lenses
				.Where(lens => lens.Kind == ToolingCodeLensKind.References)
				.ToDictionary(lens => lens.Range.Start, lens => lens.Title);
			Assert.Equal("3 references", byPosition[At(source, "public struct Slot") + "public struct ".Length]);
			Assert.Equal("0 references", byPosition[At(source, "public Slot(int value)") + "public ".Length]);
		}
	}

	[Fact]
	public void UnsavedOverlay_UpdatesTheDerivedSnapshotAndLeavesTheBaselineIntact()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var baseline = x.Document.GetCodeLenses();
			Assert.Equal("2 references", ReferenceLensFor(baseline, x.Document, "Add")!.Title);

			var edited = Baseline + "int Extra() { return (int)Add(5, 6); }\n";
			var advanced = x.Project.Advance(new Dictionary<string, string> { [x.Document.FilePath] = edited });
			var document = advanced.InitialSnapshot.GetDocument(x.Document.Id);
			var lenses = document.GetCodeLenses();

			Assert.Equal("3 references", ReferenceLensFor(lenses, document, "Add")!.Title);
			Assert.Equal("2 references", ReferenceLensFor(x.Document.GetCodeLenses(), x.Document, "Add")!.Title);
		}
	}

	[Fact]
	public void OneIndexServesEveryDeclarationInTheDocument()
	{
		var many = string.Concat(Enumerable.Range(0, 12).Select(i => $"public int F{i}() {{ return {i}; }}\n"));
		var x = Open(("Main.cvl", many));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses();
			Assert.Equal(12, lenses.Count(lens => lens.Kind == ToolingCodeLensKind.References));

			// The occurrence index is the single per-snapshot batch, so every declaration reuses it
			// instead of triggering its own project scan.
			Assert.Same(x.Snapshot.GetOccurrenceIndex(), x.Snapshot.GetOccurrenceIndex());
		}
	}

	[Fact]
	public void GetCodeLenses_RejectsAnUnknownDocument()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			Assert.Throws<KeyNotFoundException>(() => x.Snapshot.GetCodeLenses(default(DocumentId)));
		}
	}

	[Fact]
	public void ExportedFunction_GetsANativeInteropLens()
	{
		const string source =
			"expose extern \"C\"\n" +
			"{\n" +
			"    public int Render(int handle) { return handle; }\n" +
			"}\n" +
			"int main()\n" +
			"{\n" +
			"    return Render(0);\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lens = x.Document.GetCodeLenses().Single(candidate => candidate.Kind == ToolingCodeLensKind.NativeInterop);
			Assert.Equal(NativeLinkageDirection.Export, lens.NativeLinkage!.Direction);
			Assert.Equal("C", lens.NativeLinkage.CallingConvention);
			Assert.Equal("Render", lens.NativeLinkage.ExternalName);
		}
	}

	[Fact]
	public void Lenses_AreOrderedByPositionThenKind()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses();
			var ordered = lenses.OrderBy(lens => lens.Range.Start).ThenBy(lens => lens.Kind).ToList();
			Assert.Equal(ordered.Select(lens => (lens.Range, lens.Kind)), lenses.Select(lens => (lens.Range, lens.Kind)));
		}
	}

	private static ToolingCodeLensInfo FieldLayoutLensFor(IReadOnlyList<ToolingCodeLensInfo> lenses, DocumentSnapshot document, string fieldName) =>
		lenses.First(lens => lens.Kind == ToolingCodeLensKind.Layout
			&& lens.FieldLayout is not null
			&& document.Text.GetText(lens.Range) == fieldName);

	[Fact]
	public void FieldLayoutLenses_AreOffByDefaultAndAppearWhenEnabled()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var byDefault = x.Document.GetCodeLenses();
			Assert.DoesNotContain(byDefault, lens => lens.FieldLayout is not null);

			var enabled = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { FieldLayout = true });
			Assert.Equal("offset 0B, size 1B, align 1B", FieldLayoutLensFor(enabled, x.Document, "Kind").Title);
		}
	}

	[Fact]
	public void FieldLayoutLens_ReportsTheOffsetSizeAlignmentAndThePaddingBeforeTheField()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			// Header is { byte Kind; int Length; }: the int is aligned up to offset 4, so three bytes
			// of padding sit before it. Tail padding belongs to the type summary, so no field lens
			// repeats it.
			var length = FieldLayoutLensFor(x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { FieldLayout = true }), x.Document, "Length");

			Assert.Equal("offset 4B, size 4B, align 4B, pad 3B before", length.Title);
			Assert.Equal("Header", length.FieldLayout!.ContainingTypeDisplay);
			Assert.Equal("Length", length.FieldLayout.FieldName);
			Assert.Equal(4, length.FieldLayout.Offset);
			Assert.Equal(4, length.FieldLayout.Size);
			Assert.Equal(4, length.FieldLayout.Alignment);
			Assert.Equal(3, length.FieldLayout.PaddingBefore);
			Assert.NotNull(length.SymbolId);
			Assert.Equal("Length", x.Document.Text.GetText(length.Range));
		}
	}

	[Fact]
	public void AFieldWithNoPrecedingPadding_SaysNothingAboutPadding()
	{
		const string source = "public struct Packed\n{\n    public int First;\n    public int Second;\n}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { FieldLayout = true });
			Assert.Equal("offset 0B, size 4B, align 4B", FieldLayoutLensFor(lenses, x.Document, "First").Title);
			Assert.Equal("offset 4B, size 4B, align 4B", FieldLayoutLensFor(lenses, x.Document, "Second").Title);
		}
	}

	[Fact]
	public void FieldReferenceAndFieldLayoutLensesShareTheDeclarationLineInOrder()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var lenses = x.Document
				.GetCodeLenses(ToolingCodeLensOptions.Default with { Members = true, FieldLayout = true })
				.Where(lens => lens.Range.Start == At(Baseline, "public int Length;") + "public int ".Length)
				.ToList();

			Assert.Equal(2, lenses.Count);
			Assert.Equal(ToolingCodeLensKind.References, lenses[0].Kind);
			Assert.Equal("0 references", lenses[0].Title);
			Assert.Equal(ToolingCodeLensKind.Layout, lenses[1].Kind);
			Assert.Equal("offset 4B, size 4B, align 4B, pad 3B before", lenses[1].Title);
		}
	}

	[Fact]
	public void AFieldReferenceCountExcludesTheDeclaration()
	{
		const string source =
			"public struct Header { public int Length; }\n" +
			"int main()\n" +
			"{\n" +
			"    val Header header = Header { Length: 1 };\n" +
			"    return header.Length + header.Length;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var lens = ReferenceLensFor(x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { Members = true }), x.Document, "Length");
			Assert.NotNull(lens);
			Assert.Equal(2, lens!.ReferenceCount!.Count);
			Assert.Equal("2 references", lens.Title);
		}
	}

	[Fact]
	public void GetTypeLayoutAtPosition_OnAField_ResolvesTheTypeThatStoresIt()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			// A field is not a type, so the layout asked for at a field is the layout of the type
			// that stores it. That is what a field layout lens click asks the server for.
			var onField = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(Baseline, "public int Length;") + "public int ".Length);
			Assert.NotNull(onField);
			Assert.Equal("Header", onField!.TypeDisplay);
			Assert.Equal([(0L, 1L), (4L, 4L)], onField.Members.Select(member => (member.Offset, member.Size)));
		}
	}

	[Fact]
	public void FieldLayoutLenses_AreOmittedWhereTheContainingLayoutIsUnavailable()
	{
		const string generic = "public struct Pair<T>\n{\n    public T First;\n    public T Second;\n}\n";
		const string variants = "public enum Color\n{\n    Red,\n    Green,\n}\n";
		const string source = generic + "\n" + variants;
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			// An unresolved generic template has no numeric layout, so its fields get no field lens,
			// and an enum's storage is its backing integer rather than a member list, so its variants
			// get neither a field lens nor a numeric member row.
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { Members = true, FieldLayout = true });
			Assert.DoesNotContain(lenses, lens => lens.FieldLayout is not null);
			Assert.Null(x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public T First;") + "public T ".Length));
		}
	}

	[Fact]
	public void RawUnionFields_AllStartAtOffsetZero()
	{
		const string source =
			"public unsafe union Number\n" +
			"{\n" +
			"    public int I;\n" +
			"    public double D;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			Assert.DoesNotContain(x.Document.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { FieldLayout = true });

			// Every variant overlaps the others: sequential struct offsets would be a lie here.
			Assert.Equal("offset 0B, size 4B, align 4B", FieldLayoutLensFor(lenses, x.Document, "I").Title);
			Assert.Equal("offset 0B, size 8B, align 8B", FieldLayoutLensFor(lenses, x.Document, "D").Title);
		}
	}

	[Fact]
	public void NestedAggregateAndFixedArrayFields_ReportTheirOwnLayout()
	{
		const string source =
			"public struct Inner { public int A; }\n" +
			"public struct Outer\n" +
			"{\n" +
			"    public Inner Nested;\n" +
			"    public int[4] Values;\n" +
			"    public byte Tag;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			Assert.DoesNotContain(x.Document.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
			var lenses = x.Document.GetCodeLenses(ToolingCodeLensOptions.Default with { FieldLayout = true });

			Assert.Equal("offset 0B, size 4B, align 4B", FieldLayoutLensFor(lenses, x.Document, "Nested").Title);
			Assert.Equal("offset 4B, size 16B, align 4B", FieldLayoutLensFor(lenses, x.Document, "Values").Title);
			Assert.Equal("offset 20B, size 1B, align 1B", FieldLayoutLensFor(lenses, x.Document, "Tag").Title);

			// The three bytes that round the 21-byte payload up to the struct's 4-byte alignment are
			// tail padding: they are reported once, on the type summary, never as "before" a field.
			Assert.Equal("size 24B, align 4B, padding 3B", LayoutLensFor(lenses, x.Document, "Outer").Title);
			Assert.DoesNotContain(lenses, lens => lens.FieldLayout is not null && lens.Title.Contains("pad", StringComparison.Ordinal));
		}
	}

	[Fact]
	public void LayoutAtATypeName_CarriesTheDeclarationTheTypeNameNavigatesTo()
	{
		var x = Open(("Main.cvl", Baseline));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(Baseline, "public struct Header") + "public struct ".Length);

			// The type row of the viewer is a link to the declaration, and it is the declaration the
			// compiler indexed, not one matched from the text the viewer prints.
			var definition = Assert.IsType<SymbolDefinition>(layout?.Definition);
			Assert.Equal(x.Document.Id, definition.DocumentId);
			Assert.Equal("Header", TextAt(Baseline, definition.SelectionSpan));
		}
	}

	[Fact]
	public void LayoutMembers_CarryTheFieldTheTypeAndTheDocumentationTheyNavigateTo()
	{
		const string source =
			"public struct Inner { public int A; }\n" +
			"\n" +
			"public struct Outer\n" +
			"{\n" +
			"    /// How many items the buffer holds.\n" +
			"    public int Count;\n" +
			"    public Inner Nested;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public struct Outer") + "public struct ".Length);
			Assert.NotNull(layout);
			var count = layout!.Members.Single(member => member.Name == "Count");

			var navigation = Assert.IsType<TypeLayoutMemberNavigation>(count.Navigation);
			Assert.Equal("int Outer.Count", navigation.Signature);
			Assert.Equal("How many items the buffer holds.", navigation.Documentation);
			Assert.Equal("Count", TextAt(source, Assert.IsType<SymbolDefinition>(navigation.Definition).SelectionSpan));

			// `int` is a primitive with no source declaration, so its row simply has no type target
			// rather than a link the compiler cannot honour.
			Assert.Null(navigation.TypeDefinition);
			Assert.Null(navigation.NestedLayout);
		}
	}

	[Fact]
	public void ANestedAggregateField_CarriesItsTypeDeclarationAndANestedLayoutTarget()
	{
		const string source =
			"public struct Inner { public int A; }\n" +
			"\n" +
			"public struct Outer\n" +
			"{\n" +
			"    public Inner Nested;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public struct Outer") + "public struct ".Length);
			var nested = layout!.Members.Single(member => member.Name == "Nested").Navigation;

			// F12 on the field's type lands on the type, and Show Layout on the same row asks the
			// compiler for that type's own layout. Both targets are compiler-owned, so the editor
			// never has to recognize the name it printed.
			Assert.Equal("Inner", TextAt(source, Assert.IsType<SymbolDefinition>(nested!.TypeDefinition).SelectionSpan));
			Assert.Equal("Inner", TextAt(source, Assert.IsType<SymbolDefinition>(nested.NestedLayout).SelectionSpan));
		}
	}

	[Fact]
	public void AGenericField_OffersNoNestedLayoutBecauseTheCompilerCannotLayTheTemplateOut()
	{
		const string source =
			"public struct Pair<T>\n" +
			"{\n" +
			"    public T First;\n" +
			"}\n" +
			"\n" +
			"public struct Holder\n" +
			"{\n" +
			"    public Pair<int> Item;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public struct Holder") + "public struct ".Length);
			var navigation = layout!.Members.Single(member => member.Name == "Item").Navigation;

			// The type name still navigates, but a template has no single layout, so there is nothing
			// to ask for: a nested Show Layout would be a guess.
			Assert.Equal("Pair", TextAt(source, Assert.IsType<SymbolDefinition>(navigation!.TypeDefinition).SelectionSpan));
			Assert.Null(navigation.NestedLayout);
		}
	}

	[Fact]
	public void AFieldWhoseTypeIsNotANameTheCompilerResolves_ContributesNoTypeTarget()
	{
		const string source =
			"public struct Buffers\n" +
			"{\n" +
			"    public int[4] Values;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var layout = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public struct Buffers") + "public struct ".Length);
			var navigation = layout!.Members.Single(member => member.Name == "Values").Navigation;

			// The field's own row is still a link; only the type token has no target, exactly as F12
			// on that same source position contributes nothing.
			Assert.Equal("Values", TextAt(source, Assert.IsType<SymbolDefinition>(navigation!.Definition).SelectionSpan));
			Assert.Null(navigation.TypeDefinition);
		}
	}

	[Fact]
	public void ATypeDeclaredInAnotherDocument_LaysOutWithNoFieldTargets()
	{
		const string types =
			"public struct Inner { public int A; }\n" +
			"\n" +
			"public struct Outer\n" +
			"{\n" +
			"    public Inner Nested;\n" +
			"}\n";
		const string uses = "public int Count(Outer value) { return value.Nested.A; }\n";
		var x = Open(("Types.cvl", types), ("Uses.cvl", uses));
		using (x.Fixture)
		{
			var uses_ = x.Snapshot.GetDocument(x.Project.GetDocumentId("Uses.cvl"));
			var layout = x.Snapshot.GetTypeLayoutAtPosition(uses_.Id, At(uses, "Outer value") + "Outer".Length);

			// The numbers are still the compiler's and the type name still navigates to the declaration
			// in the file that declares it, but the rows carry no targets, because the fields are not
			// in the document the request came from.
			Assert.Equal("Outer", layout?.TypeDisplay);
			Assert.Equal(4, layout!.Size);
			Assert.Equal("Outer", TextAt(types, Assert.IsType<SymbolDefinition>(layout.Definition).SelectionSpan));
			Assert.All(layout.Members, member => Assert.Null(member.Navigation));
		}
	}

	[Fact]
	public void LayoutAtAFieldPosition_CarriesTheNavigationOfTheTypeThatStoresIt()
	{
		const string source =
			"public struct Inner { public int A; }\n" +
			"\n" +
			"public struct Outer\n" +
			"{\n" +
			"    public Inner Nested;\n" +
			"}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var onField = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public Inner Nested;") + "public Inner ".Length);
			var onType = x.Snapshot.GetTypeLayoutAtPosition(x.Document.Id, At(source, "public struct Outer") + "public struct ".Length);

			// A field lens click and a type lens click on the same declaration ask the same question
			// and must get the same answer, navigation included.
			Assert.Equal("Outer", onField?.TypeDisplay);
			Assert.Equal(onType!.Definition, onField!.Definition);

			var expected = onType.Members.Single(member => member.Name == "Nested").Navigation;
			var actual = onField.Members.Single(member => member.Name == "Nested").Navigation;
			Assert.Equal(expected!.Signature, actual!.Signature);
			Assert.Equal(expected.Definition, actual.Definition);
			Assert.Equal(expected.TypeDefinition, actual.TypeDefinition);
			Assert.Equal(expected.NestedLayout, actual.NestedLayout);
		}
	}

	private static string TextAt(string source, TextSpan span) => source.Substring(span.Start, span.Length);
}
