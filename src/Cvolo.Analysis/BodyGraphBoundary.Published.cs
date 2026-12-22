using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

internal static partial class BodyGraphBoundary
{
	private static readonly ConditionalWeakTable<BindingContext, PublishedResults> Published = [];

	/// <summary>
	/// Records a fresh complete body result only when its immutable input and
	/// revision stamps match the active producer. A stale result is never stored
	/// as an authoritative publication.
	/// </summary>
	internal static void RecordPublishedResult(
		BindingContext context,
		BodyGraphStage stage,
		BodyGraphKey key,
		SyntaxNode declaration,
		BodyGraphInput input,
		BodyGraphResult result)
	{
		if (!MatchesPublishedResult(stage, key, input, result))
		{
			return;
		}

		var results = Published.GetValue(context, static _ => new PublishedResults());
		results.Values[(stage, key)] = new PublishedEntry(declaration, input, result);
	}

	/// <summary>
	/// Returns the fresh complete result last computed for one body stage in the
	/// supplied binding context. Reused results are required to match the current
	/// source, environment and graph revision inputs; a stale entry is rejected as
	/// a cache miss rather than published as a valid stage.
	/// </summary>
	internal static bool TryGetPublishedResult(BindingContext context, BodyGraphStage stage, BodyGraphKey key, out BodyGraphResult? result)
	{
		if (Published.TryGetValue(context, out var results)
			&& results.Values.TryGetValue((stage, key), out var entry)
			&& IsCurrentPublishedEntry(context, stage, key, entry))
		{
			result = entry.Result;
			return true;
		}

		result = null;
		return false;
	}

	/// <summary>
	/// Resolves the stable complete body key for a source, generated or nested lambda declaration.
	/// </summary>
	internal static BodyGraphKey GetBodyGraphKey(BindingContext context, SyntaxNode declaration)
	{
		var keys = BuildKeys(context);
		if (keys.TryGetValue(declaration, out var key))
		{
			return key;
		}

		var filePath = context.GetBodyGraphFilePath(declaration) ?? string.Empty;
		var callableName = context.GetBodyGraphCallableName(declaration);
		return new BodyGraphKey(filePath, callableName, BodyGraphBodyKind.Source, 0);
	}

	private static bool IsCurrentPublishedEntry(BindingContext context, BodyGraphStage stage, BodyGraphKey key, PublishedEntry entry)
	{
		var revisions = BodyEnvironmentInputs.ReadRevisions(context.SemanticQueries);
		var specialization = context.GetBodyGraphSpecialization(entry.Declaration) ?? string.Empty;
		var currentInput = CreateInput(context, key, entry.Declaration, stage, revisions, specialization, entry.Input.Selected);
		if (!Equals(currentInput, entry.Input))
		{
			return false;
		}

		return MatchesPublishedResult(stage, key, currentInput, entry.Result);
	}

	private static bool MatchesPublishedResult(BodyGraphStage stage, BodyGraphKey key, BodyGraphInput input, BodyGraphResult result)
	{
		return result.Key == key
			&& result.Stage == stage
			&& result.Revision.Stage == stage.ToString()
			&& result.Revision.Body == input.BodyDigest
			&& result.Revision.Target == input.Target
			&& result.Revision.Policy == input.Policy
			&& result.Revision.Package == input.Package
			&& result.Revision.Abi == input.Abi
			&& !string.IsNullOrEmpty(result.Revision.Graph);
	}

	private sealed record PublishedEntry(SyntaxNode Declaration, BodyGraphInput Input, BodyGraphResult Result);

	private sealed class PublishedResults
	{
		internal ConcurrentDictionary<(BodyGraphStage Stage, BodyGraphKey Key), PublishedEntry> Values { get; } = new();
	}
}
