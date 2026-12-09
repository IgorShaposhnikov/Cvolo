using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Plans the omitted arguments of the selected callable using declaration-bound
/// values. The plan contains no syntax or symbols and can be applied to fresh
/// call nodes in different revisions.
/// </summary>
internal static class CallDefaultQueries
{
	private static readonly QueryDefinition<DefaultKey, IReadOnlyList<BoundDefaultArgument>> Defaults = new("call.defaults", Evaluate, revisionIndependent: true);

	internal static IReadOnlyList<BoundDefaultArgument> Get(QuerySnapshot snapshot, FunctionSymbol callable, int writtenArguments)
	{
		var key = new DefaultKey(callable.DeclaredParameterStart + writtenArguments, callable.Parameters.Select(parameter => parameter.DefaultArgument));
		return snapshot.Get(Defaults, key);
	}

	private static IReadOnlyList<BoundDefaultArgument> Evaluate(QueryContext query, DefaultKey key)
	{
		var result = new List<BoundDefaultArgument>();
		for (var index = key.Start; index < key.Parameters.Count; index++)
		{
			query.CheckCancellation();
			if (key.Parameters[index] is not { } argument)
				break;

			result.Add(argument);
		}

		return result.AsReadOnly();
	}

	private sealed class DefaultKey(int start, IEnumerable<BoundDefaultArgument?> parameters) : IEquatable<DefaultKey>
	{
		public int Start { get; } = start;
		public IReadOnlyList<BoundDefaultArgument?> Parameters { get; } = Array.AsReadOnly(parameters.ToArray());

		public bool Equals(DefaultKey? other)
		{
			return other is not null && Start == other.Start && Parameters.SequenceEqual(other.Parameters);
		}

		public override bool Equals(object? obj)
		{
			return obj is DefaultKey other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(Start);
			foreach (var parameter in Parameters)
				hash.Add(parameter);

			return hash.ToHashCode();
		}
	}
}
