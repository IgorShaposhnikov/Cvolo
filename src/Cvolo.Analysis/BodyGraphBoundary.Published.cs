using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

internal static partial class BodyGraphBoundary
{
	private static readonly ConditionalWeakTable<BindingContext, PublishedResults> Published = [];

	/// <summary>
	/// Records the fresh complete body result computed by the active producer for the supplied context.
	/// </summary>
	internal static void RecordPublishedResult(BindingContext context, BodyGraphStage stage, BodyGraphKey key, BodyGraphResult result)
	{
		var results = Published.GetValue(context, static _ => new PublishedResults());
		results.Values[(stage, key)] = result;
	}

	/// <summary>
	/// Returns the fresh complete result last computed for one body stage in the supplied binding context.
	/// </summary>
	internal static bool TryGetPublishedResult(BindingContext context, BodyGraphStage stage, BodyGraphKey key, out BodyGraphResult? result)
	{
		if (Published.TryGetValue(context, out var results))
		{
			return results.Values.TryGetValue((stage, key), out result);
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

	private sealed class PublishedResults
	{
		internal ConcurrentDictionary<(BodyGraphStage Stage, BodyGraphKey Key), BodyGraphResult> Values { get; } = new();
	}
}
