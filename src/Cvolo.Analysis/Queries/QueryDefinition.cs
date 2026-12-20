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

	public object Evaluate(QueryContext context)
	{
		return evaluate(context);
	}

	public bool Equals(QueryRequest? other)
	{
		return other is not null && ReferenceEquals(Family, other.Family) && Equals(Key, other.Key);
	}

	public override bool Equals(object? obj)
	{
		return obj is QueryRequest other && Equals(other);
	}

	public override int GetHashCode()
	{
		return HashCode.Combine(Family, Key);
	}

	public override string ToString()
	{
		return $"{Name}({Key})";
	}
}
