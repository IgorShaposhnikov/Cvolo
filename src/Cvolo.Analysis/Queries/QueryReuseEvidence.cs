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
	/// <summary>
	/// Creates collision-safe evidence for one published result value, using the
	/// structural hash only when the value is an inspected immutable value.
	/// </summary>
	/// <param name="value">
	/// The published result value represented by the evidence.
	/// </param>
	/// <returns>
	/// The evidence carrying a rejection hash and the captured value.
	/// </returns>
	internal static QueryResultEvidence Create(object? value)
	{
		if (!QueryValueInspector.IsImmutableValueOnly(value, out _))
		{
			return new QueryResultEvidence(RuntimeHelpers.GetHashCode(value), value);
		}

		return new QueryResultEvidence(QueryValueComparer.GetHashCode(value), value);
	}

	/// <summary>
	/// Checks whether candidate evidence matches this evidence by structural equality
	/// after the hash fast-rejection filter agrees.
	/// </summary>
	/// <param name="candidate">
	/// The candidate result value compared with the captured value.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the candidate hash and complete value match;
	/// otherwise <see langword="false"/>.
	/// </returns>
	internal bool Matches(object? candidate)
	{
		if (Hash != QueryValueComparer.GetHashCode(candidate))
		{
			return false;
		}

		return QueryValueComparer.ValuesEqual(Value, candidate);
	}
}

/// <summary>
/// Complete structural comparison of published values, statuses and diagnostics.
/// Hash equality alone is never accepted as proof that two results are equivalent.
/// </summary>
internal static class QueryResultEquality
{
	/// <summary>
	/// Compares two complete query results by status, diagnostic sequence, and
	/// structural value equality.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when both results are fully equivalent;
	/// otherwise <see langword="false"/>.
	/// </returns>
	internal static bool AreEqual(object? leftValue, QueryResultStatus leftStatus, IReadOnlyList<QueryDiagnostic> leftDiagnostics,
		object? rightValue, QueryResultStatus rightStatus, IReadOnlyList<QueryDiagnostic> rightDiagnostics)
	{
		if (leftStatus != rightStatus || leftDiagnostics.Count != rightDiagnostics.Count)
		{
			return false;
		}

		for (var index = 0; index < leftDiagnostics.Count; index++)
		{
			if (!QueryValueComparer.ValuesEqual(leftDiagnostics[index], rightDiagnostics[index]))
			{
				return false;
			}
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

	private static readonly string[] _forbiddenNamespaces =
	[
		"Cvolo.Core.AST",
		"Cvolo.Analysis.HIR",
		"Cvolo.Analysis.Queries",
		"System.Reflection",
		"System.Linq.Expressions",
	];

	/// <summary>
	/// Checks whether a result value contains only immutable value data without
	/// session-local handles, types, or absolute source origins.
	/// </summary>
	/// <param name="value">
	/// The result value inspected for reuse safety.
	/// </param>
	/// <param name="reason">
	/// Receives the first rejection reason when the value is not safe to reuse;
	/// otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the value is safe for cross-revision reuse;
	/// otherwise <see langword="false"/>.
	/// </returns>
	internal static bool IsImmutableValueOnly(object? value, out string? reason)
	{
		return Validate(value, new HashSet<object>(ReferenceEqualityComparer.Instance), 0, out reason);
	}

	/// <summary>
	/// Recursively validates a value graph for reuse safety while tracking active
	/// reference nodes to break cycles.
	/// </summary>
	/// <param name="value">
	/// The current value node being validated.
	/// </param>
	/// <param name="active">
	/// The active reference path used to break cycles during recursion.
	/// </param>
	/// <param name="depth">
	/// The current nesting depth checked against the reuse depth limit.
	/// </param>
	/// <param name="reason">
	/// Receives the rejection reason when validation fails.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node and its content are value-only;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool Validate(object? value, HashSet<object> active, int depth, out string? reason)
	{
		reason = null;

		if (value is null)
		{
			return true;
		}

		if (depth >= MaxDepth)
		{
			reason = "value nesting exceeds the immutable result depth limit";

			return false;
		}

		var type = value.GetType();
		if (IsScalarType(type))
		{
			return true;
		}

		if (HasRuntimeHandle(value, type))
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

		if (!type.IsValueType)
		{
			var isNewReference = active.Add(value);
			if (!isNewReference)
			{
				return true;
			}
		}

		try
		{
			if (value is IEnumerable enumerable)
			{
				foreach (var item in enumerable)
				{
					var isValid = Validate(item, active, depth + 1, out reason);
					if (!isValid)
					{
						return false;
					}
				}

				return true;
			}

			foreach (var field in QueryValueComparer.InstanceFields(type))
			{
				var fieldValue = field.GetValue(value);
				var isValid = Validate(fieldValue, active, depth + 1, out reason);
				if (!isValid)
				{
					return false;
				}
			}

			return true;
		}
		finally
		{
			if (!type.IsValueType)
			{
				active.Remove(value);
			}
		}
	}

	/// <summary>
	/// Checks whether a type is a scalar value that is directly safe for reuse.
	/// </summary>
	/// <param name="type">
	/// The runtime type of the inspected value.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type is a supported scalar;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsScalarType(Type type)
	{
		if (type.IsPrimitive || type.IsEnum)
		{
			return true;
		}

		if (type == typeof(string) || type == typeof(decimal))
		{
			return true;
		}

		if (type == typeof(BigInteger) || type == typeof(Guid))
		{
			return true;
		}

		if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
		{
			return true;
		}

		return type == typeof(TimeSpan);
	}

	/// <summary>
	/// Checks whether a value retains a runtime handle, reflection object, pointer,
	/// or by-reference type that cannot be reused across revisions.
	/// </summary>
	/// <param name="value">
	/// The value inspected for a runtime handle category.
	/// </param>
	/// <param name="type">
	/// The runtime type of the inspected value.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the value carries a runtime handle or pointer;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasRuntimeHandle(object value, Type type)
	{
		if (value is Type or MemberInfo or Assembly or Delegate)
		{
			return true;
		}

		if (type.IsPointer)
		{
			return true;
		}

		return type.IsByRef;
	}

	/// <summary>
	/// Checks whether a type belongs to a namespace that retains session-local
	/// syntax, analysis, or reflection state, except explicitly approved data types.
	/// </summary>
	/// <param name="type">
	/// The runtime type whose namespace is inspected.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type is forbidden for reuse;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsForbiddenNamespace(Type type)
	{
		if (type == typeof(CompilationTargetInput) || type == typeof(CompilationSessionPolicy))
		{
			return false;
		}

		var typeNamespace = type.Namespace ?? string.Empty;

		foreach (var forbidden in _forbiddenNamespaces)
		{
			if (IsNamespaceOrNested(typeNamespace, forbidden))
			{
				return true;
			}
		}

		if (IsNamespaceOrNested(typeNamespace, "Cvolo.Analysis.Symbols"))
		{
			if (type == typeof(BoundDefaultArgument) || type == typeof(NativeAggregateAbiPlan))
			{
				return false;
			}

			return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a namespace equals the supplied root namespace or is nested
	/// beneath it.
	/// </summary>
	/// <param name="typeNamespace">
	/// The namespace inspected.
	/// </param>
	/// <param name="rootNamespace">
	/// The namespace root compared against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the namespace equals or starts with the root;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsNamespaceOrNested(string typeNamespace, string rootNamespace)
	{
		if (typeNamespace == rootNamespace)
		{
			return true;
		}

		return typeNamespace.StartsWith(rootNamespace + ".", StringComparison.Ordinal);
	}
}

/// <summary>
/// Deep structural equality and hash for immutable query values. It never relies on a custom
/// equality override that could ignore fields or approve values from a hash alone.
/// </summary>
internal static class QueryValueComparer
{
	private const int MaxDepth = 128;

	/// <summary>
	/// Compares two values by deep structural equality without relying on custom
	/// equality overrides.
	/// </summary>
	/// <param name="left">
	/// The left value to compare.
	/// </param>
	/// <param name="right">
	/// The right value to compare.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both values have equal structure;
	/// otherwise <see langword="false"/>.
	/// </returns>
	internal static bool ValuesEqual(object? left, object? right)
	{
		return Equal(left, right, new HashSet<ReferencePair>(ReferencePairComparer.Instance), 0);
	}

	/// <summary>
	/// Computes the deep structural hash for a value.
	/// </summary>
	/// <param name="value">
	/// The value whose structural hash is requested.
	/// </param>
	/// <returns>
	/// The structural hash code for the value.
	/// </returns>
	internal static int GetHashCode(object? value)
	{
		return Hash(value, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
	}

	/// <summary>
	/// Enumerates instance fields for a type in base-first ordinal order so structural
	/// comparison and hashing observe a deterministic field sequence.
	/// </summary>
	/// <param name="type">
	/// The type whose instance fields are enumerated.
	/// </param>
	/// <returns>
	/// The instance fields of the type from the base type to the most derived type.
	/// </returns>
	internal static IEnumerable<FieldInfo> InstanceFields(Type type)
	{
		var hierarchy = new List<Type>();

		for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
		{
			hierarchy.Add(current);
		}

		hierarchy.Reverse();

		foreach (var level in hierarchy)
		{
			var fields = level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
				.OrderBy(field => field.Name, StringComparer.Ordinal);

			foreach (var field in fields)
			{
				yield return field;
			}
		}
	}

	/// <summary>
	/// Compares two values structurally with cycle tracking and a nesting depth limit.
	/// </summary>
	private static bool Equal(object? left, object? right, HashSet<ReferencePair> active, int depth)
	{
		if (ReferenceEquals(left, right))
		{
			return true;
		}

		if (left is null || right is null)
		{
			return false;
		}

		if (depth >= MaxDepth)
		{
			return false;
		}

		var leftType = left.GetType();
		var rightType = right.GetType();
		if (leftType != rightType)
		{
			return false;
		}

		if (IsScalar(leftType))
		{
			return Equals(left, right);
		}

		if (!leftType.IsValueType)
		{
			var pair = new ReferencePair(left, right);
			var isNewPair = active.Add(pair);
			if (!isNewPair)
			{
				return true;
			}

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

	/// <summary>
	/// Compares two non-scalar values of the same type by sequence content or
	/// instance field values.
	/// </summary>
	private static bool EqualContent(object left, object right, HashSet<ReferencePair> active, int depth)
	{
		if (left is IEnumerable leftItems)
		{
			if (right is IEnumerable rightItems)
			{
				return EqualEnumerables(leftItems, rightItems, active, depth);
			}
		}

		var type = left.GetType();

		foreach (var field in InstanceFields(type))
		{
			var fieldValuesEqual = Equal(field.GetValue(left), field.GetValue(right), active, depth + 1);
			if (!fieldValuesEqual)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Compares two enumerables element by element, requiring equal lengths and
	/// recursively equal items in order.
	/// </summary>
	private static bool EqualEnumerables(IEnumerable leftItems, IEnumerable rightItems, HashSet<ReferencePair> active, int depth)
	{
		var leftEnumerator = leftItems.GetEnumerator();
		var rightEnumerator = rightItems.GetEnumerator();

		while (true)
		{
			var leftHasValue = leftEnumerator.MoveNext();
			var rightHasValue = rightEnumerator.MoveNext();
			if (leftHasValue != rightHasValue)
			{
				return false;
			}

			if (!leftHasValue)
			{
				return true;
			}

			var itemsEqual = Equal(leftEnumerator.Current, rightEnumerator.Current, active, depth + 1);
			if (!itemsEqual)
			{
				return false;
			}
		}
	}

	/// <summary>
	/// Computes a deep structural hash with cycle tracking and a nesting depth limit.
	/// </summary>
	private static int Hash(object? value, HashSet<object> active, int depth)
	{
		if (value is null)
		{
			return 0;
		}

		var type = value.GetType();
		if (IsScalar(type))
		{
			return value.GetHashCode();
		}

		if (IsRuntimeHandleValue(type, value))
		{
			return HashCode.Combine(type.FullName, RuntimeHelpers.GetHashCode(value));
		}

		if (depth >= MaxDepth)
		{
			return type.FullName?.GetHashCode(StringComparison.Ordinal) ?? 0;
		}

		if (!type.IsValueType)
		{
			var isNewReference = active.Add(value);
			if (!isNewReference)
			{
				return RuntimeHelpers.GetHashCode(value);
			}
		}

		try
		{
			var hash = new HashCode();
			hash.Add(type.FullName, StringComparer.Ordinal);

			if (value is IEnumerable items)
			{
				foreach (var item in items)
				{
					hash.Add(Hash(item, active, depth + 1));
				}

				return hash.ToHashCode();
			}

			foreach (var field in InstanceFields(type))
			{
				hash.Add(Hash(field.GetValue(value), active, depth + 1));
			}

			return hash.ToHashCode();
		}
		finally
		{
			if (!type.IsValueType)
			{
				active.Remove(value);
			}
		}
	}

	/// <summary>
	/// Checks whether a type is a scalar handled directly by structural hashing
	/// and equality.
	/// </summary>
	private static bool IsScalar(Type type)
	{
		if (type.IsPrimitive || type.IsEnum)
		{
			return true;
		}

		if (type == typeof(string) || type == typeof(decimal))
		{
			return true;
		}

		if (type == typeof(BigInteger) || type == typeof(Guid))
		{
			return true;
		}

		if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
		{
			return true;
		}

		return type == typeof(TimeSpan);
	}

	/// <summary>
	/// Checks whether a value or type is a runtime handle or pointer that hashes by
	/// reference identity.
	/// </summary>
	private static bool IsRuntimeHandleValue(Type type, object value)
	{
		if (type.IsPointer || type.IsByRef)
		{
			return true;
		}

		return value is Type or MemberInfo or Assembly or Delegate;
	}

	/// <summary>
	/// Immutable pair of compared object references used to break cycles in structural
	/// equality.
	/// </summary>
	private readonly struct ReferencePair(object left, object right)
	{
		public object Left { get; } = left;
		public object Right { get; } = right;
	}

	/// <summary>
	/// Compares reference pairs by the identity of both captured references.
	/// </summary>
	private sealed class ReferencePairComparer : IEqualityComparer<ReferencePair>
	{
		internal static ReferencePairComparer Instance { get; } = new();

		/// <summary>
		/// Checks whether both reference pairs contain the same two object references
		/// in the same positions.
		/// </summary>
		/// <param name="x">
		/// The left reference pair.
		/// </param>
		/// <param name="y">
		/// The right reference pair.
		/// </param>
		/// <returns>
		/// <see langword="true"/> when both references match by identity;
		/// otherwise <see langword="false"/>.
		/// </returns>
		public bool Equals(ReferencePair x, ReferencePair y)
		{
			if (!ReferenceEquals(x.Left, y.Left))
			{
				return false;
			}

			return ReferenceEquals(x.Right, y.Right);
		}

		/// <summary>
		/// Computes a hash from the identity hash codes of both captured references.
		/// </summary>
		/// <param name="obj">
		/// The reference pair to hash.
		/// </param>
		/// <returns>
		/// The combined identity hash for the pair.
		/// </returns>
		public int GetHashCode(ReferencePair obj)
		{
			return HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Left), RuntimeHelpers.GetHashCode(obj.Right));
		}
	}
}
