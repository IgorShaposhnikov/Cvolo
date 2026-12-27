using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Bodyless builtin extension declarations stay visible to editor features even though they
/// have no executable body to publish. These tests exercise hover/definitions, completion,
/// signature help and diagnostics for the Formatter.Write overloads declared in Base.
/// </summary>
public sealed class BuiltinExtensionToolingTests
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

	[Fact]
	public void FormatterWriteCall_HoverAndDefinitionsResolveToBaseDeclaration()
	{
		const string source =
			"void WriteThroughFormatter(refvar Formatter formatter) {\n"
			+ "    formatter.Write(\"hi\");\n"
			+ "    formatter.Write(42);\n"
			+ "}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			Assert.DoesNotContain(x.Document.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

			var callSymbol = x.Document.GetSymbolAtPosition(At(source, "Write(\"hi\""));
			Assert.NotNull(callSymbol);
			Assert.Equal(ToolingSymbolKind.ExtensionMethod, callSymbol!.Kind);
			Assert.Contains("Write", callSymbol.DisplayText, StringComparison.Ordinal);

			var definitions = x.Snapshot.GetDefinitions(callSymbol.SymbolId);
			Assert.NotEmpty(definitions);
			foreach (var definition in definitions)
			{
				Assert.True(x.Snapshot.TryGetDocument(definition.DocumentId, out var document));
				Assert.EndsWith(Path.Combine("Base", "Formatting.cvl"), document.FilePath, StringComparison.OrdinalIgnoreCase);
			}
		}
	}

	[Fact]
	public void FormatterReceiverCompletion_OffersBodylessBuiltinWriteOverloads()
	{
		const string marked =
			"int UseFormatter(refvar Formatter formatter) {\n"
			+ "    return formatter.Wr|;\n"
			+ "}\n";
		var position = marked.IndexOf('|');
		var source = marked.Remove(position, 1);
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var completions = x.Document.GetCompletions(position);
			Assert.Contains(completions.Candidates, candidate => candidate.Label == "Write");
		}
	}

	[Fact]
	public void FormatterWriteSignatureHelp_ListsBuiltinOverloadsAndParameters()
	{
		const string source =
			"void UseFormatter(refvar Formatter formatter) {\n"
			+ "    formatter.Write(\"hi\");\n"
			+ "}\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			Assert.DoesNotContain(x.Document.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

			var position = At(source, "formatter.Write(") + "formatter.Write(".Length;
			var help = x.Document.GetSignatureHelp(position);
			Assert.NotNull(help);
			Assert.Contains(help!.Signatures, signature =>
				signature.Label.Contains("Write", StringComparison.Ordinal)
				&& signature.Label.Contains("string", StringComparison.Ordinal));
		}
	}

	[Fact]
	public void FormattingLibraryDocument_ExposesBodylessBuiltinWriteDeclarations()
	{
		const string source = "int main() { return 0; }\n";
		var x = Open(("Main.cvl", source));
		using (x.Fixture)
		{
			var formattingDocument = x.Snapshot.Documents.Values
				.Single(document => document.FilePath.EndsWith(Path.Combine("Base", "Formatting.cvl"), StringComparison.OrdinalIgnoreCase));

			Assert.DoesNotContain(formattingDocument.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

			var formattingSource = formattingDocument.Text.ToString();
			var declarationPosition = At(formattingSource, "void Write(") + "void ".Length;
			Assert.True(declarationPosition >= "void ".Length);
			var symbol = formattingDocument.GetSymbolAtPosition(declarationPosition);
			Assert.NotNull(symbol);
			Assert.Equal(ToolingSymbolKind.ExtensionMethod, symbol!.Kind);
			Assert.Contains("Write", symbol.DisplayText, StringComparison.Ordinal);
		}
	}
}
