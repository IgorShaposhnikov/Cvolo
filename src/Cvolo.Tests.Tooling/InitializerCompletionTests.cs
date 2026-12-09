using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Completion;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Completion inside an aggregate literal (`Window { ... }`) must offer only the resolved
/// aggregate's own instance fields. It must never leak ambient globals or free functions, and it
/// must not re-offer a field that was already supplied.
/// </summary>
public sealed class InitializerCompletionTests
{
	private static CompletionResult Complete(string sourceWithMarker)
	{
		var position = sourceWithMarker.IndexOf('|');
		Assert.True(position >= 0, "Test fixture must contain a '|' cursor marker.");
		var source = sourceWithMarker.Remove(position, 1);
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var document = project.InitialSnapshot.GetDocument(project.GetDocumentId("Main.cvl"));
		return document.GetCompletions(position);
	}

	[Fact]
	public void AggregateInitializer_OffersFieldNotGlobals()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int getchar(int c) { return c; }\n" +
			"int main() { Window w = Window { g| }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "glfwWindow" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "getchar");
		Assert.Equal(1, result.ReplacementRange.Length);
	}

	[Fact]
	public void AggregateInitializer_FieldInsertionAppendsAssignment()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int main() { Window w = Window { g| }; return 0; }\n");

		var field = Assert.Single(result.Candidates, c => c.Label == "glfwWindow" && c.Kind == CompletionKind.StructField);
		Assert.Equal("glfwWindow = ", field.PlainInsertText);
	}

	[Fact]
	public void AggregateInitializer_ExcludesAlreadySuppliedField()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int main() { Window w = Window { Width = 1, W|idth = 2 }; return 0; }\n");

		Assert.DoesNotContain(result.Candidates, c => c.Label == "Width" && c.Kind == CompletionKind.StructField);
	}

	[Fact]
	public void AggregateInitializer_ValuePosition_DoesNotOfferFieldNames()
	{
		var result = Complete(
			"struct Window { void* Ptr; int Width; }\n" +
			"int main() { Window w = Window { Ptr = | }; return 0; }\n");

		Assert.True(
			!result.Candidates.Any(c => c.Kind == CompletionKind.StructField),
			string.Join(", ", result.Candidates.Select(c => $"{c.Label}:{c.Kind}")));
	}

	// An incomplete initializer ending at a trailing comma is not parseable, so the parser loses
	// the initializer node. The name slot after the comma still names a field and must offer the
	// remaining fields — never an ambient local such as `deltaTime`.
	[Fact]
	public void AggregateInitializer_AfterTrailingComma_OffersRemainingFields()
	{
		var result = Complete(
			"struct CharacterBody { float X; }\n" +
			"struct Player { CharacterBody Body; float Yaw; float Pitch; }\n" +
			"int main() { float deltaTime = 0; Player p = Player { Body = default, | }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "Yaw" && c.Kind == CompletionKind.StructField);
		Assert.Contains(result.Candidates, c => c.Label == "Pitch" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Body");
		Assert.DoesNotContain(result.Candidates, c => c.Label == "deltaTime");
	}

	[Fact]
	public void AggregateInitializer_AfterTrailingCommaMultiline_OffersRemainingFields()
	{
		var result = Complete(
			"struct CharacterBody { float X; }\n" +
			"struct Player { CharacterBody Body; float Yaw; float Pitch; }\n" +
			"int main()\n{\n" +
			"    Player p = Player\n    {\n" +
			"        Body = default,\n        |\n    };\n" +
			"    return 0;\n}\n");

		Assert.Contains(result.Candidates, c => c.Label == "Yaw" && c.Kind == CompletionKind.StructField);
		Assert.Contains(result.Candidates, c => c.Label == "Pitch" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Body");
	}

	[Fact]
	public void AggregateInitializer_PartialName_OffersOnlyMatchingField()
	{
		var result = Complete(
			"struct Player { float Yaw; float Pitch; }\n" +
			"int main() { Player p = Player { Y| }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "Yaw" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "Pitch");
	}

	[Fact]
	public void AggregateInitializer_EmptyMultiline_OffersFieldsNotGlobals()
	{
		var result = Complete(
			"struct CharacterBody { float X; }\n" +
			"struct Player { CharacterBody Body; float Yaw; float Pitch; }\n" +
			"int getchar(int c) { return c; }\n" +
			"int main()\n{\n" +
			"    Player p = Player\n    {\n        |\n    };\n" +
			"    return 0;\n}\n");

		Assert.Contains(result.Candidates, c => c.Label == "Body" && c.Kind == CompletionKind.StructField);
		Assert.Contains(result.Candidates, c => c.Label == "Yaw" && c.Kind == CompletionKind.StructField);
		Assert.Contains(result.Candidates, c => c.Label == "Pitch" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "getchar");
	}

	[Fact]
	public void AggregateInitializer_UnmatchedPrefix_FallsBackToAllRemainingFields()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int getchar(int c) { return c; }\n" +
			"int main() { Window w = Window { s| }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "glfwWindow" && c.Kind == CompletionKind.StructField);
		Assert.Contains(result.Candidates, c => c.Label == "Width" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "getchar");
		Assert.Equal(1, result.ReplacementRange.Length);

		// A filtering client must still be shown these items: the filter text carries the typed
		// prefix so the label matches the client's own word query.
		var field = Assert.Single(result.Candidates, c => c.Label == "glfwWindow");
		Assert.Equal("sglfwWindow", field.FilterText);
	}

	[Fact]
	public void AggregateInitializer_MatchingPrefix_KeepsOnlyMatchingFields()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int main() { Window w = Window { W| }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "Width" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "glfwWindow");
		var field = Assert.Single(result.Candidates, c => c.Label == "Width");
		Assert.Null(field.FilterText);
	}

	[Fact]
	public void AggregateInitializer_UnmatchedPrefix_ExcludesAlreadySuppliedFields()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int main() { Window w = Window { glfwWindow = default, s| }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "Width" && c.Kind == CompletionKind.StructField);
		Assert.DoesNotContain(result.Candidates, c => c.Label == "glfwWindow");
	}

	[Fact]
	public void AggregateInitializer_UnresolvedType_YieldsNoFieldFallback()
	{
		var result = Complete(
			"int main() { Missing w = Missing { s| }; return 0; }\n");

		Assert.DoesNotContain(result.Candidates, c => c.Kind == CompletionKind.StructField);
	}

	[Fact]
	public void AggregateInitializer_EmptySlot_OffersAllFieldsWithoutFilterOverride()
	{
		var result = Complete(
			"struct Window { void* glfwWindow; int Width; }\n" +
			"int main() { Window w = Window { | }; return 0; }\n");

		Assert.Contains(result.Candidates, c => c.Label == "glfwWindow" && c.Kind == CompletionKind.StructField);
		Assert.Contains(result.Candidates, c => c.Label == "Width" && c.Kind == CompletionKind.StructField);
		Assert.All(
			result.Candidates.Where(c => c.Kind == CompletionKind.StructField),
			c => Assert.Null(c.FilterText));
	}

	/// <summary>
	/// Compact field-name completion uses the colon separator and excludes supplied fields.
	/// The original replacement span remains independent of the private probe.
	/// </summary>
	[Theory]
	[InlineData("Point point(|);", "", false)]
	[InlineData("Point point(Y|);", "Y", false)]
	[InlineData("Point point(X: 1, |);", "", true)]
	[InlineData("Point point(X: Add(1, 2), Y|);", "Y", true)]
	[InlineData("var Point point(X: 1, |", "", true)]
	[InlineData("val Point point(X: 1, Y|", "Y", true)]
	public void CompactInitializer_OffersFieldsWithColon(string declaration, string prefix, bool suppliedX)
	{
		var source = TestCases.ReadText("InitializerDiagnostics/Editor/CompactCompletion.cvl");
		var result = Complete(source.Replace("// INSERT", declaration, StringComparison.Ordinal));

		var field = Assert.Single(result.Candidates, candidate => candidate.Label == "Y" && candidate.Kind == CompletionKind.StructField);
		Assert.Equal("Y: ", field.PlainInsertText);
		Assert.Equal(prefix.Length, result.ReplacementRange.Length);
		Assert.DoesNotContain(result.Candidates, candidate => candidate.Label is "Add" or "ambient");
		if (suppliedX || prefix.Length > 0)
			Assert.DoesNotContain(result.Candidates, candidate => candidate.Label == "X");
		else
			Assert.Contains(result.Candidates, candidate => candidate.Label == "X" && candidate.PlainInsertText == "X: ");
	}

	[Theory]
	[InlineData("int Main(int |) { return 0; }")]
	[InlineData("int Main() { Add(1, |); return 0; }")]
	[InlineData("int Main() { Point point(X: |); return 0; }")]
	[InlineData("int Main() { Point point(X: Add(1, |)); return 0; }")]
	public void OrdinaryParametersAndValueSlots_AreNotCompactFieldNames(string marked)
	{
		var position = marked.IndexOf('|');
		var context = CompletionTextContext.Analyze(SourceText.From(marked.Remove(position, 1)), position);
		Assert.False(context.IsCompactInitializerName);
	}
}
