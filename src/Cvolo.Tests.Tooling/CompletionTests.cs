using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Completion;
using Cvolo.Compiler.Tooling.Internal;
using AnalysisKind = Cvolo.Analysis.Completion.CompletionKind;

namespace Cvolo.Tests.Tooling;

public sealed class CompletionTests
{
	private static (string Source, int Position) SplitCursor(string sourceWithMarker)
	{
		var position = sourceWithMarker.IndexOf('|');
		Assert.True(position >= 0, "Test fixture must contain a '|' cursor marker.");
		return (sourceWithMarker.Remove(position, 1), position);
	}

	private static CompletionResult Complete(string sourceWithMarker)
	{
		var (source, position) = SplitCursor(sourceWithMarker);
		using var fixture = TempProject.Create(("Main.cvl", source));
		return CompleteCore(fixture, position);
	}

	private static CompletionResult Complete(string sourceWithMarker, params (string File, string Source)[] otherFiles)
	{
		var (source, position) = SplitCursor(sourceWithMarker);
		var docs = new (string File, string Source)[otherFiles.Length + 1];
		docs[0] = ("Main.cvl", source);
		Array.Copy(otherFiles, 0, docs, 1, otherFiles.Length);
		using var fixture = TempProject.Create(docs);
		return CompleteCore(fixture, position);
	}

	private static CompletionResult CompleteCore(TempProject fixture, int position)
	{
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		return document.GetCompletions(position);
	}

	private static bool Contains(CompletionResult result, string label, CompletionKind kind)
	{
		return result.Candidates.Any(c => c.Label == label && c.Kind == kind);
	}

	private static string ApplyCandidate(string sourceWithMarker, string label, CompletionKind kind)
	{
		var (source, position) = SplitCursor(sourceWithMarker);
		using var fixture = TempProject.Create(("Main.cvl", source));
		var result = CompleteCore(fixture, position);
		var candidate = Assert.Single(result.Candidates, c => c.Label == label && c.Kind == kind);

		return source.Remove(result.ReplacementRange.Start, result.ReplacementRange.Length)
			.Insert(result.ReplacementRange.Start, candidate.PlainInsertText);
	}

	[Fact]
	public void StandaloneI_DoesNotBecomeACompletionCandidate()
	{
		const string source =
			"int Main() {\n" +
			"    var window = 1;\n" +
			"    i|\n" +
			"    if (true) { return window; }\n" +
			"    return window;\n" +
			"}\n";
		var result = Complete(source);
		Assert.DoesNotContain(result.Candidates, candidate => candidate.Label == "i");
		Assert.Contains(result.Candidates, candidate => candidate.Label == "if"
			&& candidate.Kind == CompletionKind.Keyword);
		Assert.Contains(result.Candidates, candidate => candidate.Label == "int"
			&& candidate.Kind == CompletionKind.Keyword);
	}

	[Fact]
	public void PrefixMatch_IsCaseInsensitive_OverKeywordsAndSymbols()
	{
		const string source =
			"struct ITest { int Value; }\n" +
			"int Init()\n" +
			"{\n" +
			"	return 0;\n" +
			"}\n" +
			"int Main()\n" +
			"{\n" +
			"	i|\n" +
			"	return 0;\n" +
			"}\n";

		var result = Complete(source);
		var labels = result.Candidates.Select(c => c.Label).ToList();

		// A lowercase "i" matches every name starting with i/I, not just the case-exact keyword forms.
		Assert.Contains("ITest", labels);
		Assert.Contains("Init", labels);
		Assert.Contains("int", labels);
		Assert.Contains("if", labels);

		// A prefix that matches nothing keeps the list free of invented bare names.
		Assert.DoesNotContain("zzzz", labels);
	}

	[Fact]
	public void Parameters_AreOfferedInFunctionBody()
	{
		var result = Complete("void foo(int a, int b) { | }\n");

		Assert.True(Contains(result, "a", CompletionKind.Parameter));
		Assert.True(Contains(result, "b", CompletionKind.Parameter));
		Assert.True(Contains(result, "return", CompletionKind.Keyword));
	}

	[Fact]
	public void Parameters_AreOfferedInExtensionConstructorBody()
	{
		var result = Complete(
			"struct Layout { public nuint Size; public nuint Alignment; }\n" +
			"extension Layout\n" +
			"{\n" +
			"    public Layout(nuint size, nuint alignment)\n" +
			"    {\n" +
			"        Size = size;\n" +
			"        Alignment = al|\n" +
			"    }\n" +
			"}\n");

		var all = string.Join(", ", result.Candidates.Select(c => $"{c.Label}:{c.Kind}"));
		Assert.True(Contains(result, "alignment", CompletionKind.Parameter), all);
	}

	[Fact]
	public void Locals_DeclaredAfterCursor_AreNotOffered()
	{
		var result = Complete("int main() {\n    |\n    val int z = 1;\n}\n");

		Assert.DoesNotContain(result.Candidates, c => c.Label == "z");
	}

	[Fact]
	public void Local_IsNotOfferedInsideItsOwnInitializer()
	{
		var result = Complete("int foo() { return 0; }\nint main() {\n    val y = foo(|);\n    return 0;\n}\n");

		Assert.True(Contains(result, "foo", CompletionKind.Function));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "y");
	}

	[Fact]
	public void ForEachItem_IsOfferedInsideBody()
	{
		var result = Complete("int main() {\n    val int[] items;\n    foreach (val item in items) {\n        |\n    }\n    return 0;\n}\n");

		Assert.True(Contains(result, "item", CompletionKind.Local));
	}

	[Theory]
	[InlineData("struct Window { d| }")]
	[InlineData("struct Window { int width; d| }")]
	[InlineData("union Window { d| }")]
	public void IncompleteAggregateField_OffersDoubleTypeKeyword(string source)
	{
		var result = Complete(source);
		Assert.True(Contains(result, "double", CompletionKind.Keyword),
			"Even an incomplete aggregate field must offer primitive type keywords.");
	}

	[Fact]
	public void IncompleteFunctionStatementAfterSemicolon_DoesNotBecomeStructFieldType()
	{
		var result = Complete("int Main() { int width = 1; d| }");
		Assert.DoesNotContain(result.Candidates, candidate => candidate.Label == "double"
			&& candidate.Kind != CompletionKind.Keyword);
		Assert.True(Contains(result, "double", CompletionKind.Keyword));
	}

	[Fact]
	public void IncompleteNestedBlock_DoesNotInheritStructFieldContext()
	{
		var result = Complete("struct Window { int width; } int Main() { if (true) { d| } return 0; }");
		Assert.True(Contains(result, "double", CompletionKind.Keyword),
			"Inside a control block, a primitive type can begin a local declaration.");
		Assert.False(result.Candidates.Any(c => c.Label == "if"),
			"The typed prefix 'd' must filter out unrelated keywords.");

		var emptyPrefix = Complete("struct Window { int width; } int Main() { if (true) { | } return 0; }");
		Assert.True(Contains(emptyPrefix, "if", CompletionKind.Keyword),
			"With an empty prefix, the same nested block must offer control-flow keywords.");
	}

	[Fact]
	public void StructFields_AreOfferedWithoutKeywordCandidates()
	{
		var result = Complete("struct Point { int color; int count; }\nint main() {\n    val Point p;\n    return p.c|;\n}\n");

		Assert.True(Contains(result, "color", CompletionKind.StructField));
		Assert.True(Contains(result, "count", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
		Assert.Equal(1, result.ReplacementRange.Length);
	}

	[Fact]
	public void PrivateFields_FromOtherFile_AreFiltered()
	{
		var result = Complete(
			"int main() {\n    val Hidden h;\n    return h.o|;\n}\n",
			("Hidden.cvl", "struct Hidden {\n    private int secret;\n    public int open;\n}\n"));

		Assert.True(Contains(result, "open", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "secret");
	}

	[Fact]
	public void UnionVariants_AreOffered()
	{
		var result = Complete("union LocalResult { int Status; string Message; }\nint main() {\n    val LocalResult r = default(LocalResult);\n    return r.S|;\n}\n");

		Assert.True(Contains(result, "Status", CompletionKind.UnionVariant));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Message");
	}

	[Fact]
	public void EnumTypeNameReceiver_OffersVariants()
	{
		var result = Complete("enum Color { Red, Green, Blue }\nint main() {\n    return Color.R|;\n}\n");

		Assert.True(Contains(result, "Red", CompletionKind.EnumVariant));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Green");
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Blue");
	}

	[Fact]
	public void EnumValueReceiver_OffersNothing()
	{
		var result = Complete("enum Color { Red, Green, Blue }\nint main() {\n    val Color c = Color.Red;\n    return c.fi|;\n}\n");

		Assert.Empty(result.Candidates);
	}

	[Fact]
	public void ExtensionMethods_AreOfferedOnStructReceiver()
	{
		var result = Complete("struct Point { int x; int y; }\nextension Point {\n    int Area() { return 0; }\n}\nint main() {\n    val Point p;\n    return p.A|;\n}\n");

		Assert.True(Contains(result, "Area", CompletionKind.Method));
	}

	[Fact]
	public void AssociatedFunctions_AreOfferedOnStructTypeNameReceiver()
	{
		var result = Complete(
			"struct Layout { nuint Size; }\n" +
			"extension Layout {\n    nuint .AlignUp(nuint value, nuint alignment) { return value; }\n    bool IsAligned() { return true; }\n}\n" +
			"int main() {\n    val nuint a = Layout.Ali|;\n    return 0;\n}\n");

		Assert.True(Contains(result, "AlignUp", CompletionKind.Method));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "IsAligned");
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Size");
	}

	[Fact]
	public void AssociatedFunctions_AreOfferedOnImportedTypeNameReceiver()
	{
		var result = Complete(
			"namespace App;\nusing ShapeLib;\nint main() { val nuint a = Layout.Ali|; return 0; }\n",
			("ShapeLib.cvl", "namespace ShapeLib;\nstruct Layout { nuint Size; }\n"),
			("ShapeLibExt.cvl", "namespace ShapeLib;\nextension Layout { nuint .AlignUp(nuint value) { return value; } }\n"));

		Assert.True(Contains(result, "AlignUp", CompletionKind.Method));
	}

	[Fact]
	public void AssociatedFunctions_AreNotOfferedOnValueReceiver()
	{
		var result = Complete(
			"struct Layout { nuint Size; }\n" +
			"extension Layout { nuint .AlignUp(nuint value) { return value; } }\n" +
			"int main() {\n    val Layout l;\n    val nuint a = l.Ali|;\n    return 0;\n}\n");

		Assert.DoesNotContain(result.Candidates, c => c.Label == "AlignUp");
	}


	[Fact]
	public void ExtensionThisFieldReceiver_OffersMembersOfFieldType()
	{
		var result = Complete(
			"struct Converter { }\n" +
			"extension Converter { string ToEn() { return \"\"; } }\n" +
			"struct Name { Converter converter; }\n" +
			"extension Name { string ToEnglish() { return this.converter.To|; } }\n");

		Assert.True(Contains(result, "ToEn", CompletionKind.Method));
	}

	[Fact]
	public void ExtensionImplicitFieldReceiver_OffersMembersOfFieldType()
	{
		var result = Complete(
			"struct EnConverter { }\n" +
			"extension EnConverter { string ToEn() { return \"\"; } }\n" +
			"struct Name { EnConverter converter; }\n" +
			"extension Name { string ToEnglish() { return converter.To|; } }\n");

		Assert.True(Contains(result, "ToEn", CompletionKind.Method));
	}

	[Fact]
	public void ExtensionMethods_AreOfferedOnEnumValueReceiver()
	{
		var result = Complete(
			"enum Color { Red, Green }\n" +
			"extension Color { int Value() { return 0; } }\n" +
			"int main() { val Color c = Color.Red; return c.Va|; }\n");

		Assert.True(Contains(result, "Value", CompletionKind.Method));
	}

	[Fact]
	public void SliceLength_IsOffered()
	{
		var result = Complete("int main() {\n    val int[] arr = { 1, 2, 3 };\n    return arr.L|;\n}\n");

		Assert.True(Contains(result, "Length", CompletionKind.ArrayLength));
	}

	[Fact]
	public void Globals_AreOffered()
	{
		var result = Complete("global int GLOBAL_COUNT = 10;\nint main() {\n    return GLOBAL_|;\n}\n");

		Assert.True(Contains(result, "GLOBAL_COUNT", CompletionKind.Global));
	}

	[Fact]
	public void ExpressionContext_OffersExpressionKeywordsOnly()
	{
		var result = Complete("int main() {\n    val int x = 1;\n    return x + foo(|);\n}\n");

		Assert.True(Contains(result, "true", CompletionKind.Keyword));
		Assert.True(Contains(result, "nameof", CompletionKind.Keyword));
		Assert.True(Contains(result, "default", CompletionKind.Keyword));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "return");
		Assert.DoesNotContain(result.Candidates, c => c.Label == "val");
	}

	[Fact]
	public void TypeContext_IsNarrowedToTypesAndKeywords()
	{
		var result = Complete("struct Point { int x; }\nint Pointy() { return 0; }\nint main() {\n    val Po|int p;\n    return 0;\n}\n");

		Assert.True(Contains(result, "Point", CompletionKind.Type));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Pointy");
	}

	[Fact]
	public void GenericFunctionTemplate_IsOfferedAsFunction()
	{
		var result = Complete("int Max<T>(int a, int b) { return 0; }\nint main() { | }\n");

		Assert.True(Contains(result, "Max", CompletionKind.Function));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Max" && c.Kind == CompletionKind.Type);
	}

	[Fact]
	public void GenericFunctionTemplate_DoesNotSurviveTypeOnlyContext()
	{
		var result = Complete("int Max<T>(int a, int b) { return 0; }\nint main() {\n    val Max| p;\n    return 0;\n}\n");

		Assert.DoesNotContain(result.Candidates, c => c.Label == "Max");
	}

	[Fact]
	public void DeclarationContext_OffersNamespaces()
	{
		var result = Complete("namespace Foo { global int x; }\n|\n");

		Assert.True(Contains(result, "Foo", CompletionKind.Namespace));
		Assert.True(Contains(result, "struct", CompletionKind.Keyword));
		Assert.True(Contains(result, "global", CompletionKind.Keyword));
		Assert.True(Contains(result, "x", CompletionKind.Global));
	}

	[Fact]
	public void Comment_ProducesEmptyCandidatesWithPrefixSpan()
	{
		var result = Complete("int main() {\n    val int x = 1;\n    return x; // a|bc\n}\n");

		Assert.Empty(result.Candidates);
		Assert.Equal(1, result.ReplacementRange.Length);
	}

	[Fact]
	public void StringLiteral_ProducesEmptyCandidatesWithPrefixSpan()
	{
		var result = Complete("int main() {\n    val string s = \"hello wo|rld\";\n    return 0;\n}\n");

		Assert.Empty(result.Candidates);
		Assert.Equal(2, result.ReplacementRange.Length);
	}

	[Fact]
	public void MidTokenCursor_ReplacesWholeTokenAndFiltersByPrefix()
	{
		const string source = "int main() {\n    val int x = 1;\n    ret|urn x;\n}\n";
		var result = Complete(source);

		Assert.Equal(new TextSpan(source.IndexOf("ret", StringComparison.Ordinal), "return".Length), result.ReplacementRange);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "val");
		Assert.True(Contains(result, "return", CompletionKind.Keyword));
		Assert.Equal(source.Replace("|", string.Empty, StringComparison.Ordinal), ApplyCandidate(source, "return", CompletionKind.Keyword));
	}

	[Fact]
	public void MidTokenTypeCompletion_ReplacesWholeIdentifier()
	{
		const string source = "struct Point { int x; }\nint main() { val Po|int p; return 0; }\n";
		var result = Complete(source);

		Assert.Equal(new TextSpan(source.IndexOf("Po|int", StringComparison.Ordinal), "Point".Length), result.ReplacementRange);
		Assert.True(Contains(result, "Point", CompletionKind.Type));
		Assert.Equal(source.Replace("|", string.Empty, StringComparison.Ordinal), ApplyCandidate(source, "Point", CompletionKind.Type));
	}

	[Fact]
	public void CursorAtTokenStart_UsesEmptyPrefixButReplacesWholeToken()
	{
		const string source = "struct Point { int x; }\nint main() { val |Point p; return 0; }\n";
		var result = Complete(source);

		Assert.Equal(new TextSpan(source.IndexOf("|Point", StringComparison.Ordinal), "Point".Length), result.ReplacementRange);
		Assert.True(Contains(result, "Point", CompletionKind.Type));
		Assert.Equal(source.Replace("|", string.Empty, StringComparison.Ordinal), ApplyCandidate(source, "Point", CompletionKind.Type));
	}

	[Fact]
	public void CursorSeparatedFromPreviousIdentifierByWhitespace_UsesEmptyInsertionSpan()
	{
		const string source = "int main() { val int value = 1; return value   |; }\n";
		var position = source.IndexOf('|');
		var result = Complete(source);

		Assert.Equal(new TextSpan(position, 0), result.ReplacementRange);
		Assert.True(Contains(result, "value", CompletionKind.Local));
	}

	[Fact]
	public void CursorAtEndOfFile_ReportsZeroLengthSpan()
	{
		var result = Complete("int main() { return 0; }|");

		Assert.Equal(0, result.ReplacementRange.Length);
		Assert.NotEmpty(result.Candidates);
	}

	[Fact]
	public void UnboundReceiver_ProducesEmptyCandidates()
	{
		var result = Complete("int main() {\n    value.|;\n}\n");

		Assert.Empty(result.Candidates);
		Assert.Equal(0, result.ReplacementRange.Length);
	}

	[Fact]
	public void ParseErrorInOtherDocument_DoesNotSuppressCompletion()
	{
		var result = Complete("int main() { | }\n", ("Lib.cvl", "int broken( { }\n"));

		Assert.NotEmpty(result.Candidates);
	}

	[Fact]
	public void StatementContext_OffersDeterministicOrderedCandidates()
	{
		const string source =
			"struct Point { int x; int y; }\n" +
			"global int g;\n" +
			"int helper() { return 0; }\n" +
			"int main() { val int x = 1; | }\n";

		var result = Complete(source);
		var labels = result.Candidates.Select(c => c.Label).ToList();

		// Project symbols are offered in the expected relative order (the standard library adds more).
		Assert.True(labels.IndexOf("x") < labels.IndexOf("g"));
		Assert.True(labels.IndexOf("g") < labels.IndexOf("helper"));
		Assert.True(labels.IndexOf("helper") < labels.IndexOf("main"));
		Assert.True(labels.IndexOf("main") < labels.IndexOf("Point"));
		Assert.True(labels.IndexOf("Point") < labels.IndexOf("return"));
		Assert.Contains("val", labels);
		Assert.All(result.Candidates, c => Assert.Equal(
			c.Kind == CompletionKind.Function || c.Kind == CompletionKind.Method ? c.Label + "()" : c.Label,
			c.PlainInsertText));

		// Deterministic across identical queries.
		Assert.Equal(labels, Complete(source).Candidates.Select(c => c.Label));
	}

	[Fact]
	public void GetCompletions_SnapshotIsImmutableAcrossDocuments()
	{
		const string source =
			"global int alpha;\n" +
			"global int beta;\n" +
			"int main() { | }\n";
		var positionA = source.IndexOf('|');
		var sourceA = source.Remove(positionA, 1);

		// Deriving a new snapshot B from A must not mutate A: rename a global so the candidate
		// surface differs while the cursor position stays valid (each doc uses its own marker).
		const string mutated =
			"global int alpha;\n" +
			"global int betaRenamed;\n" +
			"int main() { | }\n";
		var positionB = mutated.IndexOf('|');
		var mutatedSource = mutated.Remove(positionB, 1);

		using var fixture = TempProject.Create(("Main.cvl", sourceA));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var documentId = project.GetDocumentId("Main.cvl");

		var snapshotA = project.InitialSnapshot;
		var documentA = snapshotA.GetDocument(documentId);
		var resultA = documentA.GetCompletions(positionA);

		var snapshotB = snapshotA.WithDocument(documentId, SourceText.From(mutatedSource));
		var resultB = snapshotB.GetDocument(documentId).GetCompletions(positionB);

		Assert.Contains(resultB.Candidates, c => c.Label == "betaRenamed");
		Assert.DoesNotContain(resultB.Candidates, c => c.Label == "beta");

		var resultAReprobed = documentA.GetCompletions(positionA);
		Assert.Equal(resultA.ReplacementRange, resultAReprobed.ReplacementRange);
		Assert.True(resultA.Candidates.SequenceEqual(resultAReprobed.Candidates));
		Assert.DoesNotContain(resultA.Candidates, c => c.Label == "betaRenamed");
	}

	[Fact]
	public void GetCompletions_OutOfRangePosition_Throws()
	{
		using var fixture = TempProject.Create(("Main.cvl", "int main() { return 0; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));

		Assert.Throws<ArgumentOutOfRangeException>(() => document.GetCompletions(-1));
		Assert.Throws<ArgumentOutOfRangeException>(() => document.GetCompletions(document.Text.Length + 1));
	}

	[Fact]
	public void ChainedMemberReceiver_OffersNestedFields()
	{
		var result = Complete(
			"struct Point { int absc; int ord; }\n" +
			"struct Line { Point start; Point end; }\n" +
			"int main() {\n" +
			"    val Line l;\n" +
			"    return l.start.ab|;\n" +
			"}\n");

		Assert.True(Contains(result, "absc", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "ord");
	}

	[Fact]
	public void ExtensionMethod_FromUnreachableNamespace_NotOffered()
	{
		var result = Complete(
			"namespace App;\nusing ShapeLib;\nint main() { val ShapeLib.Shape s; return s.A|; }\n",
			("ShapeLib.cvl", "namespace ShapeLib;\nstruct Shape { int sides; }\n"),
			("ShapeExtLib.cvl", "namespace ShapeExtLib;\nusing ShapeLib;\nextension Shape { int Area() { return 0; } }\n"));

		Assert.DoesNotContain(result.Candidates, c => c.Label == "Area");
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Method);
	}

	[Fact]
	public void ExtensionMethod_IsOfferedAfterImportingNamespace()
	{
		var result = Complete(
			"namespace App;\nusing ShapeLib;\nusing ShapeExtLib;\nint main() { val ShapeLib.Shape s; return s.A|; }\n",
			("ShapeLib.cvl", "namespace ShapeLib;\nstruct Shape { int sides; }\n"),
			("ShapeExtLib.cvl", "namespace ShapeExtLib;\nusing ShapeLib;\nextension Shape { int Area() { return 0; } }\n"));

		Assert.True(Contains(result, "Area", CompletionKind.Method));
	}

	[Fact]
	public void ExtensionMethod_InCurrentNamespace_IsOfferedForImportedReceiverType()
	{
		var result = Complete(
			"namespace App;\nusing ShapeLib;\nint main() { val ShapeLib.Shape s; return s.L|; }\n",
			("ShapeLib.cvl", "namespace ShapeLib;\nstruct Shape { int sides; }\n"),
			("AppExtensions.cvl", "namespace App;\nusing ShapeLib;\nextension Shape { int LocalValue() { return 0; } }\n"));

		Assert.True(Contains(result, "LocalValue", CompletionKind.Method));
	}

	[Fact]
	public void CatchBindingVariable_IsOfferedInsideCatchBody()
	{
		var result = Complete(
			"[Error]\n" +
			"union Failure { int Code; }\n" +
			"int main() {\n" +
			"    try { return 0; } catch (Failure f) { |return 0; }\n" +
			"}\n");

		Assert.True(Contains(result, "f", CompletionKind.Local));
		Assert.True(Contains(result, "return", CompletionKind.Keyword));
	}

	[Fact]
	public void GenericStructTemplate_IsOfferedAsTypeOnlyOnce()
	{
		var result = Complete("struct Pair<T> { T item; }\nint main() { | }\n");

		Assert.Equal(1, result.Candidates.Count(c => c.Label == "Pair" && c.Kind == CompletionKind.Type));
	}

	[Fact]
	public void DeterministicOrdering_IsIndependentOfDeclarationOrder()
	{
		const string orderA =
			"struct StructA { int f; }\n" +
			"union Result { int Status; string Message; }\n" +
			"enum Color { Red, Green }\n" +
			"alias Alias = int;\n" +
			"int main() { val int x = 1; | }\n";
		const string orderB =
			"alias Alias = int;\n" +
			"enum Color { Red, Green }\n" +
			"union Result { int Status; string Message; }\n" +
			"struct StructA { int f; }\n" +
			"int main() { val int x = 1; | }\n";

		var labelsA = string.Join("|", Complete(orderA).Candidates.Select(c => c.Label));
		var labelsB = string.Join("|", Complete(orderB).Candidates.Select(c => c.Label));

		// Ordering is independent of declaration order and deterministic across identical queries.
		Assert.Equal(labelsA, labelsB);
		Assert.Equal(labelsA, string.Join("|", Complete(orderA).Candidates.Select(c => c.Label)));

		// Project symbols are offered in the expected relative order (the standard library adds more).
		var labels = Complete(orderA).Candidates.Select(c => c.Label).ToList();
		Assert.True(labels.IndexOf("x") < labels.IndexOf("main"));
		Assert.True(labels.IndexOf("main") < labels.IndexOf("Alias"));
		Assert.True(labels.IndexOf("Alias") < labels.IndexOf("Color"));
		Assert.True(labels.IndexOf("Color") < labels.IndexOf("Result"));
		Assert.True(labels.IndexOf("Result") < labels.IndexOf("StructA"));
		Assert.True(labels.IndexOf("StructA") < labels.IndexOf("return"));
		Assert.Contains("val", labels);
		Assert.Contains("if", labels);
		Assert.All(Complete(orderA).Candidates, c => Assert.Equal(
			c.Kind == CompletionKind.Function || c.Kind == CompletionKind.Method ? c.Label + "()" : c.Label,
			c.PlainInsertText));
	}

	[Fact]
	public void FreeFunction_IsNotSuppressedBySameLeafTypeInUnrelatedNamespace()
	{
		var result = Complete(
			"using FuncLib;\nint main() { return Wi|(); }\n",
			("Functions.cvl", "namespace FuncLib;\npublic int Widget() { return 1; }\n"),
			("Types.cvl", "namespace TypeLib;\npublic struct Widget { int value; }\n"));

		Assert.True(Contains(result, "Widget", CompletionKind.Function));
	}

	[Fact]
	public void GenericFreeFunction_IsNotSuppressedBySameLeafTypeInUnrelatedNamespace()
	{
		var result = Complete(
			"using FuncLib;\nint main() { return Ma|<int>(1); }\n",
			("Functions.cvl", "namespace FuncLib;\npublic int Map<T>(int value) { return value; }\n"),
			("Types.cvl", "namespace TypeLib;\npublic struct Map<T> { T value; }\n"));

		Assert.True(Contains(result, "Map", CompletionKind.Function));
	}

	[Fact]
	public void FunctionOverloadVisibility_DoesNotDependOnDeclarationOrder()
	{
		const string main = "using Lib;\nint main() { return Pi|(); }\n";
		const string privateFirst =
			"namespace Lib;\n" +
			"private int Pick(int value) { return value; }\n" +
			"public int Pick(string value) { return 1; }\n";
		const string publicFirst =
			"namespace Lib;\n" +
			"public int Pick(string value) { return 1; }\n" +
			"private int Pick(int value) { return value; }\n";

		var first = Complete(main, ("Lib.cvl", privateFirst));
		var second = Complete(main, ("Lib.cvl", publicFirst));

		Assert.True(Contains(first, "Pick", CompletionKind.Function));
		Assert.True(Contains(second, "Pick", CompletionKind.Function));
	}

	[Fact]
	public void ExtensionOverloadVisibility_DoesNotDependOnDeclarationOrder()
	{
		const string main =
			"using Models;\n" +
			"using Ext;\n" +
			"int main() { val Point p; return p.Mi|; }\n";
		const string model = "namespace Models;\npublic struct Point { int x; }\n";
		const string privateFirst =
			"namespace Ext;\nusing Models;\n" +
			"public extension Point {\n" +
			"    private int Mix(int value) { return value; }\n" +
			"    public int Mix(string value) { return 1; }\n" +
			"}\n";
		const string publicFirst =
			"namespace Ext;\nusing Models;\n" +
			"public extension Point {\n" +
			"    public int Mix(string value) { return 1; }\n" +
			"    private int Mix(int value) { return value; }\n" +
			"}\n";

		var first = Complete(main, ("Models.cvl", model), ("Ext.cvl", privateFirst));
		var second = Complete(main, ("Models.cvl", model), ("Ext.cvl", publicFirst));

		Assert.True(Contains(first, "Mix", CompletionKind.Method));
		Assert.True(Contains(second, "Mix", CompletionKind.Method));
	}

	[Fact]
	public void PrivateGenericType_IsFilteredAcrossFiles_WhileInternalTemplateRemainsVisible()
	{
		var result = Complete(
			"using Lib;\nint main() { val S| value; return 0; }\n",
			("Lib.cvl",
				"namespace Lib;\n" +
				"private struct Secret<T> { T value; }\n" +
				"internal struct Shared<T> { T value; }\n"));

		Assert.DoesNotContain(result.Candidates, c => c.Label == "Secret");
		Assert.True(Contains(result, "Shared", CompletionKind.Type));
	}

	[Fact]
	public void NamespaceCompletion_OffersResolvableRootAndRelativeSegmentsOnly()
	{
		var result = Complete(
			"namespace App;\n|",
			("Geometry.cvl", "namespace App.Geometry;\npublic struct Point { int x; }\n"),
			("Hidden.cvl", "namespace Other.Hidden;\npublic struct Secret { int x; }\n"));

		Assert.True(Contains(result, "App", CompletionKind.Namespace));
		Assert.True(Contains(result, "Geometry", CompletionKind.Namespace));
		Assert.True(Contains(result, "Other", CompletionKind.Namespace));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Hidden" && c.Kind == CompletionKind.Namespace);
	}

	[Fact]
	public void NamespaceCompletion_OffersNestedSegmentRelativeToActiveUsing()
	{
		var result = Complete(
			"namespace App;\nusing Other;\n|",
			("Hidden.cvl", "namespace Other.Hidden;\npublic struct Secret { int x; }\n"));

		Assert.True(Contains(result, "Hidden", CompletionKind.Namespace));
	}

	[Fact]
	public void CompletionKindMap_IsExhaustiveOverAllAnalysisKinds()
	{
		var analysisKinds = Enum.GetValues<AnalysisKind>();

		Assert.Equal(12, analysisKinds.Length);
		foreach (var kind in analysisKinds)
		{
			var mapped = CompletionService.MapKind(kind);
			Assert.NotEqual(CompletionKind.Keyword, mapped);
			Assert.Equal(kind.ToString(), mapped.ToString());
		}
	}

	[Fact]
	public void GetCompletions_CrossFileSnapshotPurity()
	{
		const string mainSource = "int main() { | }\n";
		var position = mainSource.IndexOf('|');
		var main = mainSource.Remove(position, 1);

		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", "global int LGL;\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var mainId = project.GetDocumentId("Main.cvl");
		var libId = project.GetDocumentId("Lib.cvl");

		var snapshotA = project.InitialSnapshot;
		var documentA = snapshotA.GetDocument(mainId);
		var resultA = documentA.GetCompletions(position);

		Assert.Contains(resultA.Candidates, c => c.Label == "LGL");

		var snapshotB = snapshotA.WithDocument(libId, SourceText.From("global int LGLRenamed;\n"));
		var resultB = snapshotB.GetDocument(mainId).GetCompletions(position);

		Assert.Contains(resultB.Candidates, c => c.Label == "LGLRenamed");
		Assert.DoesNotContain(resultB.Candidates, c => c.Label == "LGL");

		var resultAReprobed = documentA.GetCompletions(position);
		Assert.Equal(resultA.ReplacementRange, resultAReprobed.ReplacementRange);
		Assert.True(resultA.Candidates.SequenceEqual(resultAReprobed.Candidates));
		Assert.DoesNotContain(resultAReprobed.Candidates, c => c.Label == "LGLRenamed");
	}

	[Fact]
	public void MemberAccess_BareDot_ReportsZeroLengthSpan()
	{
		var result = Complete("struct Point { int x; int y; }\nint main() { val Point p; return p.|; }\n");

		Assert.Equal(0, result.ReplacementRange.Length);
		Assert.True(Contains(result, "x", CompletionKind.StructField));
		Assert.True(Contains(result, "y", CompletionKind.StructField));
	}

	[Fact]
	public void BareDot_WithoutFollowingSemicolon_RecoversMemberContext()
	{
		var result = Complete(
			"struct Node { int value; int other; }\n" +
			"int main() {\n" +
			"    val Node n;\n" +
			"    n.|\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.True(Contains(result, "other", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
		Assert.Equal(0, result.ReplacementRange.Length);
	}

	[Fact]
	public void BareDot_InIncompleteReturn_RecoversMemberContext()
	{
		var result = Complete(
			"struct Node { int value; }\n" +
			"int main() {\n" +
			"    val Node n;\n" +
			"    return n.|\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
	}

	[Fact]
	public void BareDot_WithWhitespaceBeforeCursor_RecoversMemberContext()
	{
		var result = Complete(
			"struct Node { int value; }\n" +
			"int main() {\n" +
			"    val Node n;\n" +
			"    n.   |\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
		Assert.Equal(0, result.ReplacementRange.Length);
	}

	[Fact]
	public void PartialMember_WithoutFollowingSemicolon_RecoversMemberContext()
	{
		var result = Complete(
			"struct Node { int value; int other; }\n" +
			"int main() {\n" +
			"    val Node n;\n" +
			"    n.v|\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "other");
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
		Assert.Equal(1, result.ReplacementRange.Length);
	}

	[Fact]
	public void UnknownReceiver_BareDot_DoesNotFallBackToGlobalsOrKeywords()
	{
		var result = Complete(
			"global int value = 1;\n" +
			"int main() {\n" +
			"    v.|\n" +
			"}\n");

		Assert.Empty(result.Candidates);
	}

	[Fact]
	public void UnknownReceiver_PartialMember_DoesNotSuggestValueOrVar()
	{
		var result = Complete(
			"global int value = 1;\n" +
			"int main() {\n" +
			"    v.v|\n" +
			"}\n");

		Assert.DoesNotContain(result.Candidates, c => c.Label == "value");
		Assert.DoesNotContain(result.Candidates, c => c.Label == "var");
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
		Assert.Empty(result.Candidates);
	}

	[Fact]
	public void BareDot_NestedMemberReceiver_OffersFields()
	{
		var result = Complete(
			"struct Point { int absc; int ord; }\n" +
			"struct Line { Point start; Point end; }\n" +
			"int main() {\n" +
			"    val Line l;\n" +
			"    return l.start.|;\n" +
			"}\n");

		Assert.True(Contains(result, "absc", CompletionKind.StructField));
		Assert.True(Contains(result, "ord", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "end");
	}

	[Fact]
	public void BareDot_EnumTypeNameReceiver_OffersVariants()
	{
		var result = Complete("enum Color { Red, Green, Blue }\nint main() { return Color.|; }\n");

		Assert.True(Contains(result, "Red", CompletionKind.EnumVariant));
		Assert.True(Contains(result, "Green", CompletionKind.EnumVariant));
		Assert.True(Contains(result, "Blue", CompletionKind.EnumVariant));
	}

	[Fact]
	public void IncompleteKeywordToken_Ret_ShowsReturnKeyword()
	{
		var result = Complete("int main() {\n    ret|\n}\n");

		Assert.True(Contains(result, "return", CompletionKind.Keyword));
	}

	[Fact]
	public void TypeSlot_BareVal_OffersTypes()
	{
		var result = Complete(
			"struct Point { int x; }\n" +
			"int Pointy() { return 0; }\n" +
			"int main() {\n" +
			"    val Point p;\n" +
			"    val |;\n" +
			"}\n");

		Assert.True(Contains(result, "Point", CompletionKind.Type));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Pointy");
	}

	[Fact]
	public void IncompleteExpression_OffersCandidates()
	{
		var result = Complete("int main() {\n    val int vel = 2;\n    return vel + ve|\n}\n");

		Assert.True(Contains(result, "vel", CompletionKind.Local));
	}

	[Fact]
	public void Utf16SurrogatePair_PrefixSpanAndFiltering()
	{
		const string source = "int main() {\n    val string s = \"🤖\";\n    ret|urn 0;\n}\n";
		var result = Complete(source);

		Assert.Equal(new TextSpan(source.IndexOf("ret", StringComparison.Ordinal), "return".Length), result.ReplacementRange);
		Assert.True(Contains(result, "return", CompletionKind.Keyword));
		Assert.Equal(source.Replace("|", string.Empty, StringComparison.Ordinal), ApplyCandidate(source, "return", CompletionKind.Keyword));
	}

	[Fact]
	public void TopLevelPartialDeclarationKeyword_OffersDeclarationKeywords()
	{
		var result = Complete("struct A { int x; }\nali|");

		Assert.True(Contains(result, "alias", CompletionKind.Keyword));
	}

	[Fact]
	public void TopLevelPartialDeclarationKeyword_Struct()
	{
		var result = Complete("global int g;\nstr|");

		Assert.True(Contains(result, "struct", CompletionKind.Keyword));
	}

	[Fact]
	public void TopLevelPartialDeclarationKeyword_Namespace()
	{
		var result = Complete("struct A { int x; }\nname|");

		Assert.True(Contains(result, "namespace", CompletionKind.Keyword));
	}

	[Fact]
	public void TopLevelPartialDeclarationKeyword_Delegate()
	{
		var result = Complete("struct A { int x; }\ndel|");

		Assert.True(Contains(result, "delegate", CompletionKind.Keyword));
	}

	[Fact]
	public void DelegateType_IsOfferedAsTypeCandidate()
	{
		var result = Complete("delegate int BinaryOp(int a, int b);\nint main() {\n    val Binary| op;\n    return 0;\n}\n");

		Assert.True(Contains(result, "BinaryOp", CompletionKind.Type));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "BinaryOp" && c.Kind == CompletionKind.Function);
	}

	[Fact]
	public void TopLevelPartialDeclarationKeyword_DoesNotLeakStatementKeywords()
	{
		var result = Complete("struct A { int x; }\nali|");

		Assert.DoesNotContain(result.Candidates, c => c.Label == "return" && c.Kind == CompletionKind.Keyword);
	}

	[Fact]
	public void BareDot_BeforeFollowingStatement_RecoversMemberContext()
	{
		// The realistic editor buffer: `n.` on its own line followed by a later
		// statement. The probe must terminate the statement to bind the receiver.
		var result = Complete(
			"struct Name { int value; }\n" +
			"int Subtract(int left, int right) {\n" +
			"    val Name n;\n" +
			"    n.|\n" +
			"    return left - right;\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
		Assert.Equal(0, result.ReplacementRange.Length);
	}

	[Fact]
	public void BareDot_BeforeFollowingDeclaration_RecoversMemberContext()
	{
		var result = Complete(
			"struct Name { int value; }\n" +
			"int main() {\n" +
			"    val Name n;\n" +
			"    n.|\n" +
			"    val int later = 1;\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
	}

	[Fact]
	public void BareDot_AfterReturnKeyword_RecoversMemberContext()
	{
		var result = Complete(
			"struct Name { int value; }\n" +
			"int main() {\n" +
			"    val Name n;\n" +
			"    return n.|\n" +
			"}\n");

		Assert.True(Contains(result, "value", CompletionKind.StructField));
		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.Keyword);
	}

	[Fact]
	public void ExtensionDestructor_BareTilde_OffersSnippet()
	{
		var result = Complete("struct Name { int value; }\nextension Name {\n    ~|\n}\n");

		var candidate = Assert.Single(result.Candidates);
		Assert.Equal("~Name()", candidate.Label);
		Assert.NotNull(candidate.InsertionPlan);
		Assert.Contains("~Name()", candidate.PlainInsertText, StringComparison.Ordinal);
		// The bare `~` is part of the replaced range so the snippet supplies it.
		Assert.Equal(new TextSpan("struct Name { int value; }\nextension Name {\n    ".Length, 1), result.ReplacementRange);
	}

	[Fact]
	public void ExtensionDestructor_PartialName_ReplacesTildeAndPrefix()
	{
		const string marked = "struct Name { int value; }\nextension Name {\n    ~Na|\n}\n";
		var (_, position) = SplitCursor(marked);
		var result = Complete(marked);

		var candidate = Assert.Single(result.Candidates);
		Assert.Equal("~Name()", candidate.Label);
		Assert.Equal(new TextSpan(position - 3, 3), result.ReplacementRange);
	}

	[Fact]
	public void ExtensionDestructor_GenericExtension_UsesExtendedTypeName()
	{
		var result = Complete("struct Box<T> { T item; }\nextension Box {\n    ~|\n}\n");

		var candidate = Assert.Single(result.Candidates);
		Assert.Equal("~Box()", candidate.Label);
	}

	[Fact]
	public void BitwiseNot_OutsideExtension_IsNotDestructor()
	{
		var result = Complete("int main() {\n    var int x = ~|\n}\n");

		Assert.DoesNotContain(result.Candidates, c => c.Label.StartsWith("~", StringComparison.Ordinal));
	}

	[Fact]
	public void AttributeContext_OffersCanonicalSuffixStrippedName()
	{
		var result = Complete("[Err|]\nstruct MyError { public int Code; }\n");

		Assert.True(Contains(result, "Error", CompletionKind.Type));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "ErrorAttribute");
	}

	[Fact]
	public void AttributeContext_EmptyPrefix_ListsAttributesNotDeclarations()
	{
		var result = Complete("[|]\nstruct MyError { public int Code; }\n");

		Assert.True(Contains(result, "Error", CompletionKind.Type));
		Assert.True(Contains(result, "Flags", CompletionKind.Type));
		Assert.True(Contains(result, "MustUse", CompletionKind.Type));
		Assert.DoesNotContain(result.Candidates, c => c.Label == "MyError");
	}

	[Fact]
	public void Overloads_AreDistinctCandidatesWithItemIdsAndDetail()
	{
		const string source =
			"int Render(string text) { return 0; }\n" +
			"int Render(int value) { return 0; }\n" +
			"int main() { return | }\n";

		var result = Complete(source);

		var candidates = result.Candidates.Where(c => c.Label == "Render" && c.Kind == CompletionKind.Function).ToList();
		Assert.Equal(2, candidates.Count);
		Assert.NotNull(candidates[0].ItemId);
		Assert.NotNull(candidates[1].ItemId);
		Assert.NotEqual(candidates[0].ItemId, candidates[1].ItemId);
		Assert.Equal("int Render(string text)", candidates[0].Detail);
		Assert.Equal("int Render(int value)", candidates[1].Detail);
	}

	[Fact]
	public void SingleCallable_HasInitialDetailAndRemainsResolvable()
	{
		const string source =
			"int Render(string text) { return 0; }\n" +
			"int main() { return | }\n";

		var result = Complete(source);

		var candidate = result.Candidates.Single(c => c.Label == "Render" && c.Kind == CompletionKind.Function);
		Assert.NotNull(candidate.ItemId);
		Assert.Equal("int Render(string text)", candidate.Detail);
		Assert.Equal(CompletionResolvableFields.Detail | CompletionResolvableFields.Documentation, candidate.ResolvableFields);
	}

	[Fact]
	public void ResolveCompletion_ReturnsDetailAndDocumentation()
	{
		const string source =
			"/// Computes the sum of two numbers.\n" +
			"int Add(int left, int right) { return left + right; }\n" +
			"int main() { return Add(1, 2); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var document = snapshot.GetDocument(project.GetDocumentId("Main.cvl"));

		var result = document.GetCompletions(source.IndexOf("Add(1,", StringComparison.Ordinal));
		var candidate = result.Candidates.Single(c => c.Label == "Add" && c.Kind == CompletionKind.Function);
		Assert.NotNull(candidate.ItemId);
		Assert.Equal(CompletionResolvableFields.Detail | CompletionResolvableFields.Documentation, candidate.ResolvableFields);

		var resolved = snapshot.ResolveCompletion(candidate.ItemId!.Value);

		Assert.NotNull(resolved);
		Assert.Equal("int Add(int left, int right)", resolved!.Detail);
		Assert.Equal("Computes the sum of two numbers.", resolved.Documentation);
	}

	[Fact]
	public void ResolveCompletion_ForeignSnapshotItemId_IsRejected()
	{
		const string source =
			"int Add(int left, int right) { return left + right; }\n" +
			"int main() { return Add(1, 2); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var document = snapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		var result = document.GetCompletions(source.IndexOf("Add(1,", StringComparison.Ordinal));
		var itemId = result.Candidates.Single(c => c.Label == "Add").ItemId;
		Assert.NotNull(itemId);

		var foreign = snapshot.WithDocument(document.Id, SourceText.From("int main() { return 0; }\n"));
		Assert.Null(foreign.ResolveCompletion(itemId!.Value));
	}

	[Fact]
	public void ResolveCompletion_DoesNotAlterInsertionSurface()
	{
		const string source =
			"int Foo(int a) { return a; }\n" +
			"int main() { return Foo|; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var document = snapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		var position = source.IndexOf("Foo|;", StringComparison.Ordinal) + 3;

		var initial = document.GetCompletions(position);
		var candidate = initial.Candidates.Single(c => c.Label == "Foo");
		Assert.NotNull(candidate.InsertionPlan);
		Assert.NotNull(candidate.ItemId);
		Assert.NotNull(snapshot.ResolveCompletion(candidate.ItemId!.Value));

		var afterResolve = document.GetCompletions(position);
		var candidateAfter = afterResolve.Candidates.Single(c => c.Label == "Foo");
		Assert.Equal(candidate.PlainInsertText, candidateAfter.PlainInsertText);
		Assert.Equal(candidate.InsertionPlan, candidateAfter.InsertionPlan);
		Assert.Equal(initial.ReplacementRange, afterResolve.ReplacementRange);
	}

	[Fact]
	public void InsertionPlan_FullCallTemplate_WhenCallNotOpened()
	{
		const string source =
			"int Add(int left, int right) { return left + right; }\n" +
			"int main() { return Add|; }\n";

		var candidate = Complete(source).Candidates.Single(c => c.Label == "Add");
		var plan = Assert.IsType<CompletionInsertionPlan>(candidate.InsertionPlan);

		Assert.Collection(
			plan.SnippetSegments,
			segment => Assert.Equal("Add", Assert.IsType<CompletionLiteral>(segment).Text),
			segment => Assert.Equal("(", Assert.IsType<CompletionLiteral>(segment).Text),
			segment => Assert.Equal("left", Assert.IsType<CompletionPlaceholder>(segment).DefaultText),
			segment => Assert.Equal(", ", Assert.IsType<CompletionLiteral>(segment).Text),
			segment => Assert.Equal("right", Assert.IsType<CompletionPlaceholder>(segment).DefaultText),
			segment => Assert.Equal(")", Assert.IsType<CompletionLiteral>(segment).Text),
			segment => Assert.IsType<CompletionFinalCursor>(segment));

		foreach (var segment in plan.SnippetSegments)
		{
			var text = segment switch
			{
				CompletionLiteral literal => literal.Text,
				CompletionPlaceholder placeholder => placeholder.DefaultText,
				_ => null,
			};
			Assert.DoesNotContain('$', text ?? string.Empty);
		}
	}

	[Fact]
	public void InsertionPlan_ArgumentsOnly_WhenCallJustOpened()
	{
		const string source =
			"int Add(int left, int right) { return left + right; }\n" +
			"int main() { return Add(|); }\n";

		var candidate = Complete(source).Candidates.Single(c => c.Label == "Add");
		var plan = Assert.IsType<CompletionInsertionPlan>(candidate.InsertionPlan);

		Assert.Collection(
			plan.SnippetSegments,
			segment => Assert.Equal("left", Assert.IsType<CompletionPlaceholder>(segment).DefaultText),
			segment => Assert.Equal(", ", Assert.IsType<CompletionLiteral>(segment).Text),
			segment => Assert.Equal("right", Assert.IsType<CompletionPlaceholder>(segment).DefaultText),
			segment => Assert.IsType<CompletionFinalCursor>(segment));
	}

	[Fact]
	public void InsertionPlan_NoPlanWhenEditingExistingArguments()
	{
		const string source =
			"int Add(int left, int right) { return left + right; }\n" +
			"int main() { return Add(1|); }\n";

		var candidate = Complete(source).Candidates.Single(c => c.Label == "Add");
		Assert.Null(candidate.InsertionPlan);
	}

	[Fact]
	public void SyntheticCandidates_HaveNoResolvableIdentity()
	{
		var result = Complete("int main() { | }\n");

		var keyword = result.Candidates.Single(c => c.Label == "return");
		Assert.Null(keyword.ItemId);
		Assert.Null(keyword.Detail);
		Assert.Null(keyword.InsertionPlan);
		Assert.Equal(CompletionResolvableFields.None, keyword.ResolvableFields);
	}

	/// <summary>
	/// The same incomplete source resolves against each document's own explicit imports and
	/// namespace. Editing the imported visibility removes the stale candidate from new snapshots
	/// without mutating the previous revision.
	/// </summary>
	[Fact]
	public void CompletionTracksImportedVisibilityAcrossSnapshots()
	{
		const string sourceWithMarker = "namespace App;\nusing Lib;\nint Run() { return Shared|; }\n";
		var (source, position) = SplitCursor(sourceWithMarker);
		const string visible = "namespace Lib;\npublic int Shared() { return 1; }\n";
		const string hidden = "namespace Other;\npublic int Shared() { return 1; }\n";
		using var fixture = TempProject.Create(("Main.cvl", source), ("Lib.cvl", visible));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var mainId = project.GetDocumentId("Main.cvl");
		var libraryId = project.GetDocumentId("Lib.cvl");
		var original = project.InitialSnapshot;
		var originalResult = original.GetDocument(mainId).GetCompletions(position);
		Assert.Contains(originalResult.Candidates, candidate => candidate.Label == "Shared" && candidate.Kind == CompletionKind.Function);

		var edited = original.WithDocument(libraryId, SourceText.From(hidden));
		var editedResult = edited.GetDocument(mainId).GetCompletions(position);
		Assert.DoesNotContain(editedResult.Candidates, candidate => candidate.Label == "Shared");
		Assert.Contains(original.GetDocument(mainId).GetCompletions(position).Candidates,
			candidate => candidate.Label == "Shared" && candidate.Kind == CompletionKind.Function);
		GC.KeepAlive(original);
	}
}
