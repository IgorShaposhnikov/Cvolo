using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Packaging;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Immutable source and target inputs captured before workspace analysis. A document's
/// stable session identity identifies its input, while path and content determine its version.
/// </summary>
internal static class WorkspaceSemanticInputs
{
	internal sealed record DocumentInput(string FilePath, string Content);
	internal sealed record TargetInput(string Triple, int PointerBytes);

	internal static readonly QueryInput<TargetInput> Target = new("compilation.target");

	internal static QueryInput<DocumentInput> Document(DocumentId id)
	{
		return new QueryInput<DocumentInput>($"compilation.document:{id.WorkspaceSession:N}:{id.Value}");
	}

	/// <summary>
	/// Captures the current source universe without inheriting documents removed from it.
	/// The host target is selected at the adapter boundary, not during semantic evaluation.
	/// </summary>
	internal static QueryInputs Capture(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents, QueryInputs? previous)
	{
		var inputs = new QueryInputs().Capture(Target, new TargetInput(TargetTriple.HostTriple(), IntPtr.Size), previous);
		foreach (var (id, document) in documents)
		{
			inputs = inputs.Capture(Document(id), new DocumentInput(document.FilePath, document.Text.ToString()), previous);
		}

		return inputs;
	}

	internal static DocumentInput ReadDocument(QueryInputs inputs, DocumentId id)
	{
		return (DocumentInput)inputs.Read(Document(id)).Value!;
	}

	internal static TargetContext ReadTarget(QueryInputs inputs)
	{
		var target = (TargetInput)inputs.Read(Target).Value!;
		return TargetContext.Create(target.Triple, target.PointerBytes);
	}
}
