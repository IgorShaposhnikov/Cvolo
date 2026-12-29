namespace Cvolo.Analysis.Queries;

/// <summary>
/// Marks an immutable typed input record whose full structural content participates in
/// revision stamp preservation, including nested immutable arrays.
/// </summary>
internal interface IStructuralInputValue
{
}

/// <summary>
/// Identifies an immutable input, including an absent lookup set when absence is meaningful.
/// Values supplied by the session must remain immutable for the lifetime of a snapshot.
/// </summary>
internal sealed record QueryInput<T>(string Name, object? Identity = null);

/// <summary>
/// Explicit per-family reuse contract enforced by the query runtime. Every reused result must
/// pass immutable-value inspection and full-value evidence comparison, so a hash collision or
/// a retained session-local handle cannot authorize reuse. Families with diagnostics must
/// supply <see cref="RemapDiagnostic"/> to prove or remap each current source origin.
/// </summary>
internal sealed record QueryReuseContract(
	Func<QuerySnapshot, QueryEntry, bool>? Validate = null,
	Func<QuerySnapshot, QueryEntry, QueryEntry?>? Remap = null,
	Func<QuerySnapshot, QueryRequest, QueryDiagnostic, QueryDiagnostic?>? RemapDiagnostic = null)
{
	/// <summary>
	/// Audited default for families whose complete published result is an immutable value.
	/// The runtime still inspects the value and rejects any session-local handles or origins.
	/// </summary>
	public static QueryReuseContract ImmutableValueOnly { get; } = new();
}

/// <summary>
/// Signals that a reuse contract rejected a candidate result, which turns the
/// rejection into a safe cache miss.
/// </summary>
internal sealed class QueryReuseRejectedException(string message) : InvalidOperationException(message)
{
}

/// <summary>
/// Defines a typed family. Cross-revision reuse is opt-in and requires stable keys,
/// immutable results and no snapshot-local identities or source origins. Diagnostic
/// reuse is separately opt-in for families whose diagnostic origins are immutable.
/// </summary>
internal sealed class QueryDefinition<TKey, TResult>(string name, Func<QueryContext, TKey, TResult> evaluate, bool revisionIndependent = false, bool diagnosticsRevisionIndependent = false, QueryReuseContract? reuseContract = null) where TKey : notnull
{
	public string Name { get; } = name;
	public bool RevisionIndependent { get; } = revisionIndependent;
	public bool DiagnosticsRevisionIndependent { get; } = diagnosticsRevisionIndependent;
	public QueryReuseContract? ReuseContract { get; } = reuseContract ?? (revisionIndependent ? QueryReuseContract.ImmutableValueOnly : null);

	/// <summary>
	/// Creates one request bound to this family and the supplied logical key.
	/// </summary>
	/// <param name="key">
	/// The family-specific logical key identifying the requested result.
	/// </param>
	/// <returns>
	/// The request carrying this family's identity, policy, and evaluator.
	/// </returns>
	internal QueryRequest Request(TKey key)
	{
		return new QueryRequest(this, key, Name, RevisionIndependent, DiagnosticsRevisionIndependent, ReuseContract, context => evaluate(context, key)!);
	}
}

/// <summary>
/// Family identity is part of the logical key, independently of the result type or display name.
/// </summary>
internal sealed class QueryRequest(object family, object key, string name, bool reusable, bool diagnosticsRevisionIndependent, QueryReuseContract? reuseContract, Func<QueryContext, object> evaluate) : IEquatable<QueryRequest>
{
	public string Name { get; } = name;
	public bool Reusable { get; } = reusable;
	public bool DiagnosticsRevisionIndependent { get; } = diagnosticsRevisionIndependent;
	public QueryReuseContract? ReuseContract { get; } = reuseContract;
	public object Family { get; } = family;
	public object Key { get; } = key;

	/// <summary>
	/// Evaluates the request with the supplied query context.
	/// </summary>
	/// <param name="context">
	/// The active evaluation context collecting reads and diagnostics.
	/// </param>
	/// <returns>
	/// The evaluated family result for this request's key.
	/// </returns>
	public object Evaluate(QueryContext context)
	{
		return evaluate(context);
	}

	/// <summary>
	/// Checks whether another request addresses the same family and logical key.
	/// </summary>
	/// <param name="other">
	/// The request compared with this request.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both requests share the same family and key;
	/// otherwise <see langword="false"/>.
	/// </returns>
	public bool Equals(QueryRequest? other)
	{
		if (other is null)
		{
			return false;
		}

		if (!ReferenceEquals(Family, other.Family))
		{
			return false;
		}

		return Equals(Key, other.Key);
	}

	/// <summary>
	/// Checks whether another object is a request with the same family and key.
	/// </summary>
	/// <param name="obj">
	/// The object compared with this request.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the object is an equal query request;
	/// otherwise <see langword="false"/>.
	/// </returns>
	public override bool Equals(object? obj)
	{
		if (obj is not QueryRequest other)
		{
			return false;
		}

		return Equals(other);
	}

	/// <summary>
	/// Computes a hash from the request family and logical key.
	/// </summary>
	/// <returns>
	/// The combined hash code of the family and key.
	/// </returns>
	public override int GetHashCode()
	{
		return HashCode.Combine(Family, Key);
	}

	/// <summary>
	/// Formats the request as its display name followed by the logical key.
	/// </summary>
	/// <returns>
	/// The diagnostic text identifying this request.
	/// </returns>
	public override string ToString()
	{
		return $"{Name}({Key})";
	}
}
