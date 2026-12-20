using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Collision-safe evidence for a published reusable result. The hash is only a fast rejection
/// filter; acceptance always compares the complete immutable value structurally.
/// </summary>
internal sealed record QueryResultEvidence(int Hash, object? Value)
{
	internal static QueryResultEvidence Create(object? value)
	{
		if (!QueryValueInspector.IsImmutableValueOnly(value, out _))
			return new QueryResultEvidence(RuntimeHelpers.GetHashCode(value), value);

		return new QueryResultEvidence(QueryValueComparer.GetHashCode(value), value);
	}

	internal bool Matches(object? candidate)
	{
		return Hash == QueryValueComparer.GetHashCode(candidate) && QueryValueComparer.ValuesEqual(Value, candidate);
	}
}

/// <summary>
/// Complete structural comparison of published values, statuses and diagnostics.
/// Hash equality alone is never accepted as proof that two results are equivalent.
/// </summary>
internal static class QueryResultEquality
{
	internal static bool AreEqual(object? leftValue, QueryResultStatus leftStatus, IReadOnlyList<QueryDiagnostic> leftDiagnostics,
		object? rightValue, QueryResultStatus rightStatus, IReadOnlyList<QueryDiagnostic> rightDiagnostics)
	{
		if (leftStatus != rightStatus || leftDiagnostics.Count != rightDiagnostics.Count)
			return false;

		for (var index = 0; index < leftDiagnostics.Count; index++)
		{
			if (!QueryValueComparer.ValuesEqual(leftDiagnostics[index], rightDiagnostics[index]))
				return false;
		}

		return QueryValueComparer.ValuesEqual(leftValue, rightValue);
	}
}

/// <summary>
/// Rejects results that retain session-local handles, syntax or symbol graphs, delegates or
/// absolute source origins. Such values cannot be remapped by value equality and must stay
/// revision-local.
/// </summary>
internal static class QueryValueInspector
{
	private const int MaxDepth = 128;

	private static readonly string[] ForbiddenNamespaces =
	[
		"Cvolo.Core.AST",
		"Cvolo.Analysis.HIR",
		"Cvolo.Analysis.Queries",
		"System.Reflection",
		"System.Linq.Expressions",
	];

	internal static bool IsImmutableValueOnly(object? value, out string? reason)
	{
		return Validate(value, new HashSet<object>(ReferenceEqualityComparer.Instance), 0, out reason);
	}

	private static bool Validate(object? value, HashSet<object> active, int depth, out string? reason)
	{
		reason = null;
		if (value is null)
			return true;

		if (depth >= MaxDepth)
		{
			reason = "value nesting exceeds the immutable result depth limit";
			return false;
		}

		var type = value.GetType();
		if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
			|| type == typeof(BigInteger) || type == typeof(Guid) || type == typeof(DateTime)
			|| type == typeof(DateTimeOffset) || type == typeof(TimeSpan))
			return true;

		if (value is Type or MemberInfo or Assembly or Delegate || type.IsPointer || type.IsByRef)
		{
			reason = $"result retains runtime handle '{type.FullName}'";
			return false;
		}

		if (type == typeof(TextSpan))
		{
			reason = "result retains an absolute source origin";
			return false;
		}

		if (IsForbiddenNamespace(type))
		{
			reason = $"result retains session-local type '{type.FullName}'";
			return false;
		}

		if (!type.IsValueType && !active.Add(value))
			return true;

		try
		{
			if (value is IEnumerable enumerable)
			{
				foreach (var item in enumerable)
				{
					if (!Validate(item, active, depth + 1, out reason))
						return false;
				}

				return true;
			}

			foreach (var field in QueryValueComparer.InstanceFields(type))
			{
				if (!Validate(field.GetValue(value), active, depth + 1, out reason))
					return false;
			}

			return true;
		}
		finally
		{
			if (!type.IsValueType)
				active.Remove(value);
		}
	}

	private static bool IsForbiddenNamespace(Type type)
	{
		if (type == typeof(CompilationTargetInput) || type == typeof(CompilationSessionPolicy))
			return false;

		var typeNamespace = type.Namespace ?? string.Empty;
		foreach (var forbidden in ForbiddenNamespaces)
		{
			if (typeNamespace == forbidden || typeNamespace.StartsWith(forbidden + ".", StringComparison.Ordinal))
				return true;
		}

		if (typeNamespace == "Cvolo.Analysis.Symbols" || typeNamespace.StartsWith("Cvolo.Analysis.Symbols.", StringComparison.Ordinal))
		{
			if (type == typeof(BoundDefaultArgument) || type == typeof(NativeAggregateAbiPlan))
				return false;

			return true;
		}

		return false;
	}
}

/// <summary>
/// Deep structural equality and hash for immutable query values. It never relies on a custom
/// equality override that could ignore fields or approve values from a hash alone.
/// </summary>
internal static class QueryValueComparer
{
	private const int MaxDepth = 128;

	internal static bool ValuesEqual(object? left, object? right)
	{
		return Equal(left, right, new HashSet<ReferencePair>(ReferencePairComparer.Instance), 0);
	}

	internal static int GetHashCode(object? value)
	{
		return Hash(value, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
	}

	internal static IEnumerable<FieldInfo> InstanceFields(Type type)
	{
		var hierarchy = new List<Type>();
		for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
			hierarchy.Add(current);

		hierarchy.Reverse();
		foreach (var level in hierarchy)
		{
			var fields = level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
				.OrderBy(field => field.Name, StringComparer.Ordinal);
			foreach (var field in fields)
				yield return field;
		}
	}

	private static bool Equal(object? left, object? right, HashSet<ReferencePair> active, int depth)
	{
		if (ReferenceEquals(left, right))
			return true;

		if (left is null || right is null)
			return false;

		if (depth >= MaxDepth)
			return false;

		var leftType = left.GetType();
		var rightType = right.GetType();
		if (leftType != rightType)
			return false;

		if (IsScalar(leftType))
			return Equals(left, right);

		if (!leftType.IsValueType)
		{
			var pair = new ReferencePair(left, right);
			if (!active.Add(pair))
				return true;

			try
			{
				return EqualContent(left, right, active, depth);
			}
			finally
			{
				active.Remove(pair);
			}
		}

		return EqualContent(left, right, active, depth);
	}

	private static bool EqualContent(object left, object right, HashSet<ReferencePair> active, int depth)
	{
		if (left is IEnumerable leftItems && right is IEnumerable rightItems)
		{
			var leftEnumerator = leftItems.GetEnumerator();
			var rightEnumerator = rightItems.GetEnumerator();
			while (true)
			{
				var leftHasValue = leftEnumerator.MoveNext();
				var rightHasValue = rightEnumerator.MoveNext();
				if (leftHasValue != rightHasValue)
					return false;

				if (!leftHasValue)
					return true;

				if (!Equal(leftEnumerator.Current, rightEnumerator.Current, active, depth + 1))
					return false;
			}
		}

		var type = left.GetType();
		foreach (var field in InstanceFields(type))
		{
			if (!Equal(field.GetValue(left), field.GetValue(right), active, depth + 1))
				return false;
		}

		return true;
	}

	private static int Hash(object? value, HashSet<object> active, int depth)
	{
		if (value is null)
			return 0;

		var type = value.GetType();
		if (IsScalar(type))
			return value.GetHashCode();

		if (type.IsPointer || type.IsByRef || value is Type or MemberInfo or Assembly or Delegate)
			return HashCode.Combine(type.FullName, RuntimeHelpers.GetHashCode(value));

		if (depth >= MaxDepth)
			return type.FullName?.GetHashCode(StringComparison.Ordinal) ?? 0;

		if (!type.IsValueType && !active.Add(value))
			return RuntimeHelpers.GetHashCode(value);

		try
		{
			var hash = new HashCode();
			hash.Add(type.FullName, StringComparer.Ordinal);
			if (value is IEnumerable items)
			{
				foreach (var item in items)
					hash.Add(Hash(item, active, depth + 1));

				return hash.ToHashCode();
			}

			foreach (var field in InstanceFields(type))
				hash.Add(Hash(field.GetValue(value), active, depth + 1));

			return hash.ToHashCode();
		}
		finally
		{
			if (!type.IsValueType)
				active.Remove(value);
		}
	}

	private static bool IsScalar(Type type)
	{
		return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
			|| type == typeof(BigInteger) || type == typeof(Guid) || type == typeof(DateTime)
			|| type == typeof(DateTimeOffset) || type == typeof(TimeSpan);
	}

	private readonly struct ReferencePair(object left, object right)
	{
		public object Left { get; } = left;
		public object Right { get; } = right;
	}

	private sealed class ReferencePairComparer : IEqualityComparer<ReferencePair>
	{
		internal static ReferencePairComparer Instance { get; } = new();

		public bool Equals(ReferencePair x, ReferencePair y)
		{
			return ReferenceEquals(x.Left, y.Left) && ReferenceEquals(x.Right, y.Right);
		}

		public int GetHashCode(ReferencePair obj)
		{
			return HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Left), RuntimeHelpers.GetHashCode(obj.Right));
		}
	}
}
