using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Semantic-token classification is compiler-backed and snapshot-pinned: declarations and
/// resolvable occurrences are classified, unresolved ones are omitted, and tokens are ordered.
/// </summary>
public sealed class SemanticTokenTests
{
	private static (CvoloProject Project, ProjectSnapshot Snapshot, DocumentSnapshot Document, TempProject Fixture) Open(string source)
	{
		var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		return (project, snapshot, snapshot.GetDocument(project.GetDocumentId("Main.cvl")), fixture);
	}

	private static List<SemanticTokenInfo> WithText(DocumentSnapshot document, IReadOnlyList<SemanticTokenInfo> tokens, string text)
		=> [.. tokens.Where(t => document.Text.GetText(t.Span) == text)];

	[Fact]
	public void NamespaceHeaders_ClassifyIndividualIdentifiersAndSkipComments()
	{
		const string source = "using M = Sample /* comment */ . Tools;\nnamespace Sample.Tools;\nint main() { return 0; }\n";
		var x = Open(source);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();
			foreach (var name in new[] { "Sample", "Tools" })
			{
				var matches = WithText(x.Document, tokens, name);
				Assert.Equal(2, matches.Count);
				Assert.All(matches, token => Assert.Equal(ToolingSymbolKind.Namespace, token.Kind));
			}
			Assert.Single(WithText(x.Document, tokens, "M"));
			Assert.DoesNotContain(tokens, token => x.Document.Text.GetText(token.Span).Contains('.'));
		}
	}

	[Fact]
	public void QualifiedSdkCall_ClassifiesEveryNamespaceSegment()
	{
		const string source =
			"using System.Math.Float;\n" +
			"float CosF(float value) { return System.Math.Float.Cos(value); }\n";
		var x = Open(source);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();
			var callStart = source.LastIndexOf("System.Math.Float.Cos", StringComparison.Ordinal);
			foreach (var (name, relative) in new[] { ("System", 0), ("Math", 7), ("Float", 12) })
			{
				Assert.Contains(tokens, token =>
					token.Kind == ToolingSymbolKind.Namespace
					&& token.Span.Start == callStart + relative
					&& x.Document.Text.GetText(token.Span) == name);
			}
		}
	}

	[Fact]
	public void QualifiedNamespaceAlias_ClassifiesAliasAndLeavesDotsUntouched()
	{
		const string source =
			"using M = Sample.Tools.Math;\n" +
			"float CosF(float value) { return Sample.Tools.Math.Cos(value) + M.Cos(value); }\n";
		using var fixture = TempProject.Create(
			("Main.cvl", source),
			("Math.cvl", "namespace Sample.Tools.Math;\nfloat Cos(float x) { return x; }\n"));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		var tokens = document.GetSemanticTokens();
		var callStart = source.IndexOf("Sample.Tools.Math.Cos", StringComparison.Ordinal);
		foreach (var (name, relative) in new[] { ("Sample", 0), ("Tools", 7), ("Math", 13) })
		{
			Assert.Contains(tokens, token =>
				token.Kind == ToolingSymbolKind.Namespace
				&& token.Span.Start == callStart + relative
				&& document.Text.GetText(token.Span) == name);
		}
		var aliasCallStart = source.LastIndexOf("M.Cos", StringComparison.Ordinal);
		Assert.Contains(tokens, token =>
			token.Kind == ToolingSymbolKind.NamespaceAlias
			&& token.Span.Start == aliasCallStart
			&& document.Text.GetText(token.Span) == "M");
		Assert.DoesNotContain(tokens, token => document.Text.GetText(token.Span).Contains('.'));
	}

	[Theory]
	[InlineData("val count", false)]
	[InlineData("int count", false)]
	[InlineData("var count", true)]
	[InlineData("var int count", true)]
	public void LocalDeclarationAndUse_AreClassified(string declaration, bool mutable)
	{
		var s = $"int main() {{\n    {declaration} = 1;\n    return count;\n}}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = WithText(x.Document, x.Document.GetSemanticTokens(), "count");

			Assert.Equal(2, tokens.Count);
			Assert.All(tokens, t => Assert.Equal(ToolingSymbolKind.Local, t.Kind));
			Assert.Single(tokens.Where(t => t.Modifiers.HasFlag(SemanticTokenModifiers.Declaration)));
			Assert.All(tokens, t => Assert.Equal(!mutable, t.Modifiers.HasFlag(SemanticTokenModifiers.Readonly)));
		}
	}

	[Fact]
	public void FunctionDeclarationAndCall_AreClassified()
	{
		const string s = "int Twice(int value) { return value + value; }\nint main() { return Twice(1); }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = WithText(x.Document, x.Document.GetSemanticTokens(), "Twice");

			Assert.Equal(2, tokens.Count);
			Assert.All(tokens, t => Assert.Equal(ToolingSymbolKind.Function, t.Kind));
			Assert.Contains(tokens, t => t.Modifiers.HasFlag(SemanticTokenModifiers.Declaration));
		}
	}

	[Fact]
	public void Global_IsClassifiedStatic()
	{
		const string s = "global int Seed = 1;\nint main() { return Seed; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = WithText(x.Document, x.Document.GetSemanticTokens(), "Seed");

			Assert.NotEmpty(tokens);
			Assert.Contains(tokens, t => t.Modifiers.HasFlag(SemanticTokenModifiers.Static));
			Assert.Contains(tokens, t => t.Modifiers.HasFlag(SemanticTokenModifiers.Declaration));
		}
	}

	[Fact]
	public void TypedLocalDeclaration_ClassifiesNameAsLocalAndTypeSeparately()
	{
		const string s = "struct Window { int Width; }\nint main() { Window window = Window { Width = 1 }; return window.Width; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();

			// The declared local name 'window' is a Local, never a Parameter, even though it sits
			// next to a type name in a declaration.
			var windowTokens = WithText(x.Document, tokens, "window");
			Assert.NotEmpty(windowTokens);
			Assert.All(windowTokens, t => Assert.Equal(ToolingSymbolKind.Local, t.Kind));

			// 'Window' is a type occurrence, distinct from the local that shares its spelling.
			var typeTokens = WithText(x.Document, tokens, "Window");
			Assert.NotEmpty(typeTokens);
			Assert.Contains(typeTokens, t => t.Kind == ToolingSymbolKind.Struct);
		}
	}

	[Theory]
	[InlineData("Point", "struct Point { int X; int Y; }", "Point", "Point")]
	[InlineData("Pair", "struct Pair<T, U> { T X; U Y; }", "Pair<int, int>", "Pair<int, int>")]
	[InlineData("Pair", "struct Pair<T, U> { T X; U Y; }", "Pair<int, int>", "Pair<int,int>")]
	public void StructInitializer_ClassifiesExactTypeIdentifier(string name, string declaration, string localType, string initializerType)
	{
		var source = $"int Main() {{ {localType} value = {initializerType} {{ X = 1, Y = 2 }}; return value.X; }}\n";
		using var fixture = TempProject.Create(("Main.cvl", source), ("Types.cvl", declaration));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		var tokens = document.GetSemanticTokens();
		var start = source.IndexOf("= " + initializerType, StringComparison.Ordinal) + 2;
		var token = Assert.Single(tokens.Where(t => t.Span.Start == start));

		Assert.Equal(ToolingSymbolKind.Struct, token.Kind);
		Assert.Equal(name, document.Text.GetText(token.Span));
		Assert.False(token.Modifiers.HasFlag(SemanticTokenModifiers.Declaration));
		Assert.DoesNotContain(tokens, t => t.Span.Start < token.Span.End && t.Span.End > token.Span.Start && t != token);
	}

	[Theory]
	[InlineData("var Point point", true)]
	[InlineData("Point point", false)]
	[InlineData("var Pair<int, int> point", true)]
	public void CompactStructInitializer_ClassifiesDeclaredLocalAndItsUse(string declaration, bool mutable)
	{
		const string types = "struct Point { int X; int Y; }\nstruct Pair<T, U> { T X; U Y; }\n";
		var source = $"int Main() {{ {declaration}(X: 3, Y: 4); return point.X; }}\n";
		using var fixture = TempProject.Create(("Main.cvl", source), ("Types.cvl", types));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		var tokens = document.GetSemanticTokens();
		var nameStart = source.IndexOf("point(", StringComparison.Ordinal);
		var useStart = source.IndexOf("point.X", StringComparison.Ordinal);
		var typeName = declaration.Contains("Pair", StringComparison.Ordinal) ? "Pair" : "Point";
		var typeStart = source.IndexOf(typeName, StringComparison.Ordinal);

		var local = Assert.Single(tokens.Where(token => token.Span.Start == nameStart));
		Assert.Equal("point", document.Text.GetText(local.Span));
		Assert.Equal(ToolingSymbolKind.Local, local.Kind);
		Assert.True(local.Modifiers.HasFlag(SemanticTokenModifiers.Declaration));
		Assert.Equal(!mutable, local.Modifiers.HasFlag(SemanticTokenModifiers.Readonly));

		var use = Assert.Single(tokens.Where(token => token.Span.Start == useStart));
		Assert.Equal("point", document.Text.GetText(use.Span));
		Assert.Equal(ToolingSymbolKind.Local, use.Kind);
		Assert.False(use.Modifiers.HasFlag(SemanticTokenModifiers.Declaration));
		Assert.Equal(!mutable, use.Modifiers.HasFlag(SemanticTokenModifiers.Readonly));

		var type = Assert.Single(tokens.Where(token => token.Span.Start == typeStart));
		Assert.Equal(typeName, document.Text.GetText(type.Span));
		Assert.Equal(ToolingSymbolKind.Struct, type.Kind);
		Assert.False(type.Modifiers.HasFlag(SemanticTokenModifiers.Readonly));
	}

	[Fact]
	public void UnresolvedStructInitializer_IsNotClassifiedAsType()
	{
		const string source = "int Main() { val value = MissingType { X = 1 }; return 0; }\n";
		var x = Open(source);
		using (x.Fixture)
		{
			var start = source.IndexOf("MissingType", StringComparison.Ordinal);
			Assert.DoesNotContain(x.Document.GetSemanticTokens(), t => t.Span.Start == start);
		}
	}

	[Theory]
	[InlineData("Window x =", true)]
	[InlineData("Window* x =", true)]
	[InlineData("Window? x =", true)]
	[InlineData("Window[] x =", true)]
	[InlineData("MissingType x =", false)]
	[InlineData("Window x", true)]
	[InlineData("Window", true)]
	public void RecoveredDeclarationPrefix_ResolvesTypesWithOrWithoutInitializer(
		string fragment, bool expected)
	{
		var source = "struct Window { int Value; }\nvoid Go() {\n    " + fragment
			+ "\n    while (false) {}\n}\n";
		var x = Open(source);
		using (x.Fixture)
		{
			var start = source.IndexOf("    " + fragment, StringComparison.Ordinal) + 4;
			var found = x.Document.GetSemanticTokens().Any(t =>
				t.Span.Start == start
				&& x.Document.Text.GetText(t.Span) == fragment.Split([' ', '*', '?', '['])[0]
				&& t.Kind is ToolingSymbolKind.Struct or ToolingSymbolKind.OtherType);
			Assert.Equal(expected, found);
		}
	}

	[Theory]
	[InlineData("Window", true)]
	[InlineData("MissingType", false)]
	[InlineData("Window x", true)]
	public void RecoveredIncompleteDeclaration_ColoursOnlyResolvedType(string head, bool known)
	{
		var source = "struct Window { int Value; }\nint main() {\n    " + head
			+ "\n    while (false) {}\n    return 0;\n}\n";
		var x = Open(source);
		using (x.Fixture)
		{
			var name = head.Split(' ')[0];
			var at = source.IndexOf("    " + head, StringComparison.Ordinal) + 4;
			var found = x.Document.GetSemanticTokens().Any(t =>
				t.Span.Start == at && x.Document.Text.GetText(t.Span) == name
				&& t.Kind is ToolingSymbolKind.Struct or ToolingSymbolKind.OtherType);
			Assert.Equal(known, found);
		}
	}

	[Fact]
	public void UnresolvedIdentifier_IsOmitted()
	{
		const string s = "int main() { return Missing; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			Assert.DoesNotContain(x.Document.GetSemanticTokens(), t => x.Document.Text.GetText(t.Span) == "Missing");
		}
	}

	[Fact]
	public void Tokens_AreAscendingAndNonOverlapping()
	{
		const string s = "struct Point { int x; }\nint main() { val Point p = Point { x: 1 }; return p.x; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();

			Assert.NotEmpty(tokens);
			for (var i = 1; i < tokens.Count; i++)
				Assert.True(tokens[i - 1].Span.Start < tokens[i].Span.Start, "tokens must be in ascending source order");
		}
	}

	[Fact]
	public void SemanticKinds_AreClassifiedForDeclarations()
	{
		const string s =
			"struct PointX { int fieldY; }\n" +
			"enum ColorZ { RedW }\n" +
			"int fnQ(int paramP) { return paramP; }\n" +
			"int main() { val PointX p = PointX { fieldY: 1 }; return fnQ(p.fieldY); }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var declarations = x.Document.GetSemanticTokens().Where(t => t.Modifiers.HasFlag(SemanticTokenModifiers.Declaration)).ToList();
			ToolingSymbolKind KindOf(string text) => Assert.Single(declarations.Where(t => x.Document.Text.GetText(t.Span) == text)).Kind;

			Assert.Equal(ToolingSymbolKind.Struct, KindOf("PointX"));
			Assert.Equal(ToolingSymbolKind.Field, KindOf("fieldY"));
			Assert.Equal(ToolingSymbolKind.Enum, KindOf("ColorZ"));
			Assert.Equal(ToolingSymbolKind.EnumMember, KindOf("RedW"));
			Assert.Equal(ToolingSymbolKind.Function, KindOf("fnQ"));
			Assert.Equal(ToolingSymbolKind.Parameter, KindOf("paramP"));
			Assert.Equal(ToolingSymbolKind.Local, KindOf("p"));
		}
	}

	[Fact]
	public void DelegateDeclaration_IsClassified()
	{
		const string s = "delegate int BinaryOp(int a, int b);\nint main() { return 0; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = WithText(x.Document, x.Document.GetSemanticTokens(), "BinaryOp");

			Assert.Single(tokens);
			Assert.Equal(ToolingSymbolKind.Delegate, tokens[0].Kind);
			Assert.True(tokens[0].Modifiers.HasFlag(SemanticTokenModifiers.Declaration));
		}
	}

	[Fact]
	public void ShadowedLocals_ProduceDistinctDeclarationTokens()
	{
		const string s = "int main() {\n    val int value = 1;\n    {\n        val int value = 2;\n        return value;\n    }\n}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = WithText(x.Document, x.Document.GetSemanticTokens(), "value");

			Assert.Equal(3, tokens.Count);
			Assert.Equal(2, tokens.Count(t => t.Modifiers.HasFlag(SemanticTokenModifiers.Declaration)));
		}
	}

	[Fact]
	public void CrossFileSymbol_IsClassifiedInConsumer()
	{
		var fixture = TempProject.Create(
			("Main.cvl", "int main() { return Helper(); }\n"),
			("Lib.cvl", "int Helper() { return 1; }\n"));
		using (fixture)
		{
			var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
			var main = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
			var tokens = WithText(main, main.GetSemanticTokens(), "Helper");

			Assert.Single(tokens);
			Assert.Equal(ToolingSymbolKind.Function, tokens[0].Kind);
		}
	}

	[Fact]
	public void SnapshotOverlay_ChangesTokens()
	{
		const string s = "int main() { return Helper(); }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			// Unresolved in the base snapshot: no token.
			Assert.DoesNotContain(x.Document.GetSemanticTokens(), t => x.Document.Text.GetText(t.Span) == "Helper");

			// An overlay that declares Helper makes the occurrence resolvable in the derived snapshot.
			var edited = x.Snapshot.WithDocument(x.Document.Id, SourceText.From("int Helper() { return 1; }\nint main() { return Helper(); }\n"));
			var editedDocument = edited.GetDocument(x.Document.Id);
			Assert.Contains(editedDocument.GetSemanticTokens(), t => editedDocument.Text.GetText(t.Span) == "Helper");
		}
	}

	[Fact]
	public void IncompleteSource_ClassifiesResolvableTokensAndOmitsUnresolved()
	{
		const string s = "int Twice(int value) { return value + value; }\nint main() { return Twice(1) + Missing; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();

			Assert.Contains(tokens, t => x.Document.Text.GetText(t.Span) == "Twice");
			Assert.DoesNotContain(tokens, t => x.Document.Text.GetText(t.Span) == "Missing");
		}
	}

	[Fact]
	public void TokenSpans_CoverExactlyTheIdentifier()
	{
		const string s = "struct Point { int value; }\nint main() { val Point p = Point { value: 1 }; return p.value; }\n";
		var x = Open(s);
		using (x.Fixture)
		{
			foreach (var token in x.Document.GetSemanticTokens())
			{
				var text = x.Document.Text.GetText(token.Span);
				Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", text);
			}
		}
	}

	[Fact]
	public void CallWithMemberArgument_IsClassified()
	{
		const string s = "struct Point { int x; }\nint Twice(int value) { return value + value; }\nint main() {\n    val Point p = Point { x: 1 };\n    val int local = Twice(p.x);\n    return local;\n}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = WithText(x.Document, x.Document.GetSemanticTokens(), "Twice");
			Assert.Equal(2, tokens.Count);
		}
	}

	[Fact]
	public void NullAndReceiverThis_AreClassifiedAsKeyword()
	{
		const string s =
			"struct Window { void* handle; }\n" +
			"extension Window {\n" +
			"    public bool IsEmpty(ref this) { return this.handle == null; }\n" +
			"    public void Clear(ref this) { this.handle = null; }\n" +
			"}\n" +
			"int main() {\n" +
			"    return 0;\n" +
			"}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();

			var thisTokens = WithText(x.Document, tokens, "this");
			Assert.NotEmpty(thisTokens);
			Assert.All(thisTokens, t => Assert.Equal(ToolingSymbolKind.Keyword, t.Kind));

			var nullTokens = WithText(x.Document, tokens, "null");
			Assert.NotEmpty(nullTokens);
			Assert.All(nullTokens, t => Assert.Equal(ToolingSymbolKind.Keyword, t.Kind));
		}
	}

	[Fact]
	public void BooleanLiterals_AreClassifiedAsKeyword()
	{
		const string s =
			"int main() {\n" +
			"    val bool yes = true;\n" +
			"    val bool no = false;\n" +
			"    if (yes) { return 1; }\n" +
			"    return 0;\n" +
			"}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();

			var trueTokens = WithText(x.Document, tokens, "true");
			Assert.NotEmpty(trueTokens);
			Assert.All(trueTokens, t => Assert.Equal(ToolingSymbolKind.Keyword, t.Kind));

			var falseTokens = WithText(x.Document, tokens, "false");
			Assert.NotEmpty(falseTokens);
			Assert.All(falseTokens, t => Assert.Equal(ToolingSymbolKind.Keyword, t.Kind));
		}
	}

	[Fact]
	public void EqualityOperator_IsClassifiedAsOperator()
	{
		const string s =
			"int main() {\n" +
			"    val int left = 1;\n" +
			"    val int right = 2;\n" +
			"    return left == right;\n" +
			"}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var token = Assert.Single(WithText(x.Document, x.Document.GetSemanticTokens(), "=="));
			Assert.Equal(ToolingSymbolKind.Operator, token.Kind);
		}
	}

	[Fact]
	public void ProtocolParameters_AreClassifiedAsParameter()
	{
		const string s =
			"protocol Allocator\n" +
			"{\n" +
			"    void* Allocate(nuint size, nuint alignment);\n" +
			"}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();
			var all = string.Join(", ", tokens.Select(t => $"{x.Document.Text.GetText(t.Span)}:{t.Kind}"));
			var size = WithText(x.Document, tokens, "size");
			var alignment = WithText(x.Document, tokens, "alignment");
		Assert.True(size.Any(t => t.Kind == ToolingSymbolKind.Parameter), $"size=[{string.Join(",", size.Select(t => t.Kind))}] all=[{all}]");
		Assert.True(alignment.Any(t => t.Kind == ToolingSymbolKind.Parameter), $"alignment=[{string.Join(",", alignment.Select(t => t.Kind))}] all=[{all}]");
		}
	}

	[Fact]
	public void MalformedBareTypeParameter_IsNotClassifiedAsParameter()
	{
		const string s =
			"protocol Allocator\n" +
			"{\n" +
			"    void Deallocate(void* ptr, nuint);\n" +
			"}\n";
		var x = Open(s);
		using (x.Fixture)
		{
			var tokens = x.Document.GetSemanticTokens();
			var all = string.Join(", ", tokens.Select(t => $"{x.Document.Text.GetText(t.Span)}:{t.Kind}"));
			var bare = WithText(x.Document, tokens, "nuint");
			Assert.False(bare.Any(t => t.Kind == ToolingSymbolKind.Parameter), $"nuint=[{string.Join(",", bare.Select(t => t.Kind))}] all=[{all}]");
		}
	}
}
