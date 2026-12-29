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
	private static readonly QueryDefinition<DefaultKey, IReadOnlyList<BoundDefaultArgument>> _defaults = new("call.defaults", Evaluate, revisionIndependent: true);

	/// <summary>
	/// Plans the default arguments that fill the omitted trailing parameters of a selected callable.
	/// </summary>
	/// <param name="snapshot">
	/// The query snapshot that owns the cached default evaluation for the current revision.
	/// </param>
	/// <param name="callable">
	/// The selected callable whose declared parameters supply the default values.
	/// </param>
	/// <param name="writtenArguments">
	/// The number of source-written arguments at the call site.
	/// </param>
	/// <returns>
	/// The bound default arguments in declaration order, starting at the first omitted parameter.
	/// </returns>
	internal static IReadOnlyList<BoundDefaultArgument> Get(QuerySnapshot snapshot, FunctionSymbol callable, int writtenArguments)
	{
		var key = new DefaultKey(
			callable.DeclaredParameterStart + writtenArguments,
			callable.Parameters.Select(parameter => parameter.DefaultArgument));

		return snapshot.Get(_defaults, key);
	}

	/// <summary>
	/// Collects the contiguous defaults starting at the first omitted parameter ordinal.
	/// </summary>
	/// <param name="query">
	/// The active query context used for cancellation checks.
	/// </param>
	/// <param name="key">
	/// The declaration-bound default sequence and the first omitted parameter ordinal.
	/// </param>
	/// <returns>
	/// The bound default arguments that fill the omitted trailing slots.
	/// </returns>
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

	/// <summary>
	/// Identifies one default-argument plan by its start ordinal and ordered default sequence.
	/// </summary>
	private sealed class DefaultKey(int start, IEnumerable<BoundDefaultArgument?> parameters) : IEquatable<DefaultKey>
	{
		public int Start { get; } = start;

		public IReadOnlyList<BoundDefaultArgument?> Parameters { get; } = Array.AsReadOnly(parameters.ToArray());

		/// <summary>
		/// Compares the start ordinal and every bound default argument for equality.
		/// </summary>
		/// <param name="other">
		/// The other key to compare against.
		/// </param>
		/// <returns>
		/// <see langword="true"/> when both keys describe the same default plan; otherwise <see langword="false"/>.
		/// </returns>
		public bool Equals(DefaultKey? other)
		{
			if (other is null || Start != other.Start)
				return false;

			return Parameters.SequenceEqual(other.Parameters);
		}

		/// <summary>
		/// Compares this key with another object for value equality.
		/// </summary>
		/// <param name="obj">
		/// The object to compare against.
		/// </param>
		/// <returns>
		/// <see langword="true"/> when the object is an equal key; otherwise <see langword="false"/>.
		/// </returns>
		public override bool Equals(object? obj)
		{
			if (obj is not DefaultKey other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Computes a hash code over the start ordinal and the bound default arguments.
		/// </summary>
		/// <returns>
		/// A deterministic hash code for the key.
		/// </returns>
		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(Start);

			foreach (var parameter in Parameters)
			{
				hash.Add(parameter);
			}

			return hash.ToHashCode();
		}
	}
}
