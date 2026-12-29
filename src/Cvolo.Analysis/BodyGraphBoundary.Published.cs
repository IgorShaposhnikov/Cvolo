using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

internal static partial class BodyGraphBoundary
{
	private static readonly ConditionalWeakTable<BindingContext, PublishedResults> _published = [];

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
			return;

		var results = _published.GetValue(context, static _ => new PublishedResults());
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
		result = null;

		if (!_published.TryGetValue(context, out var results))
			return false;

		if (!results.Values.TryGetValue((stage, key), out var entry))
			return false;

		if (!IsCurrentPublishedEntry(context, stage, key, entry))
			return false;

		result = entry.Result;

		return true;
	}

	/// <summary>
	/// Resolves the stable complete body key for a source, generated or nested lambda declaration.
	/// </summary>
	internal static BodyGraphKey GetBodyGraphKey(BindingContext context, SyntaxNode declaration)
	{
		var keys = BuildKeys(context);
		if (keys.TryGetValue(declaration, out var key))
			return key;

		var filePath = context.GetBodyGraphFilePath(declaration) ?? string.Empty;
		var callableName = context.GetBodyGraphCallableName(declaration);

		return new BodyGraphKey(filePath, callableName, BodyGraphBodyKind.Source, 0);
	}

	/// <summary>
	/// Checks whether a published entry still matches the current source, environment,
	/// and graph revision inputs for its stage.
	/// </summary>
	private static bool IsCurrentPublishedEntry(BindingContext context, BodyGraphStage stage, BodyGraphKey key, PublishedEntry entry)
	{
		var revisions = BodyEnvironmentInputs.ReadRevisions(context.SemanticQueries);
		var specialization = context.GetBodyGraphSpecialization(entry.Declaration) ?? string.Empty;
		var currentInput = CreateInput(context, key, entry.Declaration, stage, revisions, specialization, entry.Input.Selected);
		if (!Equals(currentInput, entry.Input))
			return false;

		return MatchesPublishedResult(stage, key, currentInput, entry.Result);
	}

	/// <summary>
	/// Verifies that a published result belongs to the requested stage key and matches
	/// the input and graph revision stamps accepted by the producer.
	/// </summary>
	private static bool MatchesPublishedResult(BodyGraphStage stage, BodyGraphKey key, BodyGraphInput input, BodyGraphResult result)
	{
		if (result.Key != key)
			return false;

		if (result.Stage != stage)
			return false;

		if (result.Revision.Stage != stage.ToString())
			return false;

		if (result.Revision.Body != input.BodyDigest)
			return false;

		if (result.Revision.Target != input.Target)
			return false;

		if (result.Revision.Policy != input.Policy)
			return false;

		if (result.Revision.Package != input.Package)
			return false;

		if (result.Revision.Abi != input.Abi)
			return false;

		return !string.IsNullOrEmpty(result.Revision.Graph);
	}

	/// <summary>
	/// Stores one published body result together with its declaration and expected input.
	/// </summary>
	private sealed record PublishedEntry(SyntaxNode Declaration, BodyGraphInput Input, BodyGraphResult Result);

	/// <summary>
	/// Holds published body results indexed by stage and body key for one binding context.
	/// </summary>
	private sealed class PublishedResults
	{
		internal ConcurrentDictionary<(BodyGraphStage Stage, BodyGraphKey Key), PublishedEntry> Values { get; } = new();
	}
}
