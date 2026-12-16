namespace Cvolo.Analysis.Queries;

/// <summary>
/// Identifies an immutable input, including an absent lookup set when absence is meaningful.
/// Values supplied by the session must remain immutable for the lifetime of a snapshot.
/// </summary>
internal sealed record QueryInput<T>(string Name, object? Identity = null);

/// <summary>
/// Defines a typed family. Cross-revision reuse is opt-in and requires stable keys,
/// immutable results and no snapshot-local identities or source origins. Diagnostic
/// reuse is separately opt-in for families whose diagnostic origins are immutable.
/// </summary>
internal sealed class QueryDefinition<TKey, TResult>(string name, Func<QueryContext, TKey, TResult> evaluate, bool revisionIndependent = false, bool diagnosticsRevisionIndependent = false) where TKey : notnull
{
	public string Name { get; } = name;
	public bool RevisionIndependent { get; } = revisionIndependent;
	public bool DiagnosticsRevisionIndependent { get; } = diagnosticsRevisionIndependent;

	internal QueryRequest Request(TKey key)
	{
		return new QueryRequest(this, key, Name, RevisionIndependent, DiagnosticsRevisionIndependent, context => evaluate(context, key)!);
	}
}

/// <summary>
/// Family identity is part of the logical key, independently of the result type or display name.
/// </summary>
internal sealed class QueryRequest(object family, object key, string name, bool reusable, bool diagnosticsRevisionIndependent, Func<QueryContext, object> evaluate) : IEquatable<QueryRequest>
{
	public string Name { get; } = name;
	public bool Reusable { get; } = reusable;
	public bool DiagnosticsRevisionIndependent { get; } = diagnosticsRevisionIndependent;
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
