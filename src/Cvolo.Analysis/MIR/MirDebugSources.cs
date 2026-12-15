using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Immutable source coordinates consumed only for physical debug metadata.
/// A zero line denotes a compiler-generated or unavailable source position.
/// </summary>
internal sealed record MirDebugLocation(string FilePath, uint Line, uint Column);

/// <summary>
/// Source mapping for one exact admitted MIR graph, including generated
/// bodies. This is presentation data, not an additional semantic proof.
/// </summary>
internal sealed record MirDebugBody(string DisplayName, MirDebugLocation Declaration,
	ImmutableDictionary<HirOrigin, MirDebugLocation> Locations);

/// <summary>
/// Exact declaration coordinates captured before physical admission.
/// Generated bodies have no separate source declaration.
/// </summary>
internal sealed record MirDebugDeclaration(string DisplayName, HirOrigin Origin);

/// <summary>
/// Captures coordinates from the prepared compilation's source revision,
/// never from the filesystem or the emitter's mutable current unit.
/// Ambiguous paths and invalid spans have no source attribution.
/// </summary>
internal sealed class MirDebugSources
{
	private readonly ImmutableDictionary<string, SourceLines> _sources;

	internal MirDebugSources(IEnumerable<CompilationContext> sources)
	{
		_sources = sources.GroupBy(source => source.FilePath, StringComparer.Ordinal)
			.Where(group => group.Select(source => source.Source).Distinct(StringComparer.Ordinal).Take(2).Count() == 1)
			.ToImmutableDictionary(group => group.Key, group => new SourceLines(group.First().Source), StringComparer.Ordinal);
	}

	internal bool TryResolve(HirOrigin origin, out MirDebugLocation location)
	{
		location = null!;
		if (!_sources.TryGetValue(origin.FilePath, out var source)
			|| !source.TryGetCoordinates(origin.Span, out var line, out var column))
			return false;

		location = new MirDebugLocation(origin.FilePath, line, column);
		return true;
	}

	/// <summary>
	/// Freeze only the origins used by this graph. Generated thunks
	/// retain their own scope and never borrow another body's location.
	/// </summary>
	internal MirDebugBody Capture(MirBody graph, MirDebugDeclaration? definition)
	{
		var root = graph.Scopes.Single(scope => scope.Id == graph.RootScope).Origin;
		var declaration = definition?.Origin ?? graph.LambdaOrigin ?? root;
		if (!TryResolve(declaration, out var position))
			position = new MirDebugLocation(declaration.FilePath, 0, 0);

		var origins = graph.Blocks.SelectMany(block => block.Instructions.Select(instruction => instruction.Origin)
			.Append(block.Terminator.Origin)).Concat(graph.Locals.Select(local => local.Origin))
			.Concat(graph.Scopes.Select(scope => scope.Origin)).Distinct();
		var locations = ImmutableDictionary.CreateBuilder<HirOrigin, MirDebugLocation>();
		foreach (var origin in origins)
		{
			if (TryResolve(origin, out var location))
				locations.Add(origin, location);
		}

		return new MirDebugBody(definition?.DisplayName ?? graph.Signature.DisplayName, position, locations.ToImmutable());
	}

	/// <summary>
	/// Index line starts once per source. Resolving an origin is
	/// logarithmic in the number of lines and needs no source reread.
	/// </summary>
	private sealed class SourceLines
	{
		private readonly int _length;
		private readonly int[] _starts;

		internal SourceLines(string source)
		{
			_length = source.Length;
			var starts = new List<int> { 0 };
			for (var index = 0; index < source.Length; index++)
			{
				if (source[index] == '\n')
					starts.Add(index + 1);
			}

			_starts = starts.ToArray();
		}

		internal bool TryGetCoordinates(TextSpan span, out uint line, out uint column)
		{
			line = 0;
			column = 0;
			if (span.Start < 0 || span.Start > _length || span.Length < 0 || span.Length > _length - span.Start)
				return false;

			var index = Array.BinarySearch(_starts, span.Start);
			if (index < 0)
				index = ~index - 1;

			line = (uint)(index + 1);
			column = (uint)(span.Start - _starts[index] + 1);
			return true;
		}
	}
}
