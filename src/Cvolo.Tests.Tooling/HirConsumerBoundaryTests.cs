using Cvolo.Analysis.HIR;
using Cvolo.Compiler.Tooling;
using Cvolo.Compiler.Tooling.Completion;
using Cvolo.Compiler.Tooling.SignatureHelp;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Verifies the tooling consumer boundary: selected signatures, defaults and
/// evidence come from published HIR selections, while malformed source gets
/// explicit recovery without an executable body or fabricated member types.
/// </summary>
public sealed class HirConsumerBoundaryTests
{
	[Fact]
	public void SignatureHelpAndInlayHintsMatchPublishedHirSelection()
	{
		const string source = "int Compute(int value, int extra = 5) { return value + extra; }\n"
			+ "int main() { return Compute(1); }\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var document = snapshot.GetDocument(documentId);
		var context = snapshot.GetAnalysis().BinderContext!;
		var unit = snapshot.GetAnalysis().UnitsByDocument[documentId];
		Assert.NotNull(unit);
		var call = Assert.Single(Descendants(unit).OfType<CallExpressionSyntax>(), candidate => candidate.FunctionName == "Compute");
		var hirCall = Assert.IsType<HirCall>(context.GetHirCall(call));
		var selection = hirCall.Selection;

		Assert.True(selection.IsValid());
		Assert.Equal(1, selection.WrittenArgumentCount);
		Assert.Equal(2, selection.Arguments.Length);
		Assert.NotNull(selection.Arguments[1].Default);
		var target = context.FindSelectedFunction(selection.Signature.Callable);
		Assert.NotNull(target);
		Assert.StartsWith("Compute", selection.Signature.DisplayName, StringComparison.Ordinal);
		Assert.StartsWith("Compute", target!.Name, StringComparison.Ordinal);
		Assert.Equal(selection.Signature.Callable, context.GetSelectedCallableIdentity(target));

		var callStart = call.Span.Start;
		var help = document.GetSignatureHelp(callStart + call.FunctionName.Length + 1);
		Assert.NotNull(help);
		var signature = Assert.Single(help!.Signatures);
		Assert.Equal("int Compute(int value, int extra = 5)", signature.Label);
		Assert.Equal("5", signature.Parameters[1].DefaultDisplay);
		Assert.Equal("int extra = 5", FormatParameter(signature, signature.Parameters[1]));

		var hints = document.GetInlayHints(callStart, call.Span.Length)
			.Where(hint => hint.Kind == ToolingInlayHintKind.Parameter)
			.ToArray();
		var hint = Assert.Single(hints);
		Assert.Equal("value: ", hint.Label);

		static string FormatParameter(SignatureCandidateInfo candidate, SignatureParameterInfo parameter)
		{
			return candidate.Label.Substring(parameter.LabelSpan.Start, parameter.LabelSpan.Length);
		}
	}

	[Fact]
	public void MalformedSourceRecoveryPublishesNoExecutableBodyOrFabricatedTypes()
	{
		const string source = "int main()\n{\n    var value = Missing(1);\n    value.\n    return 0;\n}\n";
		using var fixture = TempProject.Create(("Main.cvl", source));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var snapshot = project.InitialSnapshot;
		var documentId = project.GetDocumentId("Main.cvl");
		var document = snapshot.GetDocument(documentId);
		var context = snapshot.GetAnalysis().BinderContext!;
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");

		var dump = Assert.Single(snapshot.GetHirDump(documentId));
		Assert.Contains("HIR unavailable kind=Recovery", dump.Text, StringComparison.Ordinal);
		Assert.Contains("status=recovery concrete=false verified=false", dump.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("HIR body ", dump.Text, StringComparison.Ordinal);
		Assert.Contains("MIR unavailable kind=UnavailableHir", Assert.Single(snapshot.GetMirDump(documentId)).Text, StringComparison.Ordinal);
		Assert.Null(context.GetHirBody(main));
		var call = Assert.Single(Descendants(main.Body!).OfType<CallExpressionSyntax>(), candidate => candidate.FunctionName == "Missing");
		Assert.Null(context.GetHirCall(call));

		var parameterHints = document.GetInlayHints(call.Span.Start, call.Span.Length)
			.Where(hint => hint.Kind == ToolingInlayHintKind.Parameter)
			.ToArray();
		Assert.Empty(parameterHints);
		var typeHints = document.GetInlayHints(0, source.Length)
			.Where(hint => hint.Kind == ToolingInlayHintKind.Type)
			.ToArray();
		Assert.Empty(typeHints);

		var signaturePosition = call.Span.Start + call.FunctionName.Length + 1;
		Assert.Null(document.GetSignatureHelp(signaturePosition));

		var memberPosition = source.IndexOf("    value.", StringComparison.Ordinal) + "    value.".Length;
		var completion = document.GetCompletions(memberPosition);
		Assert.DoesNotContain(completion.Candidates, candidate => candidate.Kind == CompletionKind.StructField
			&& candidate.Label.Contains("Missing", StringComparison.Ordinal));
		Assert.DoesNotContain(completion.Candidates, candidate => candidate.Detail is not null
			&& candidate.Detail.Contains("Missing", StringComparison.Ordinal));
	}

	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		yield return node;
		foreach (var child in node.GetChildren())
		{
			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
