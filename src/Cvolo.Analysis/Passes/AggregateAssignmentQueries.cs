using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Reuses complete aggregate coverage decisions over immutable storage projections
/// and relative assignment paths. No flow state, source node or type symbol enters
/// the reusable key. Open or incomplete shapes remain with the existing local solver.
/// </summary>
internal static class AggregateAssignmentQueries
{
	private static readonly QueryDefinition<CoverageKey, bool> _coverage =
		new("body.flow.aggregate-coverage", Evaluate, revisionIndependent: true);

	/// <summary>
	/// Captures a finite aggregate shape and only the assignments relevant to
	/// its root. An unavailable shape does not establish an assignment result.
	/// </summary>
	internal static bool TryEvaluate(QuerySnapshot snapshot, MovePath path, TypeSymbol? type, IEnumerable<MovePath> assigned, out bool result)
	{
		return TryEvaluate(path, type, assigned, key => snapshot.Get(_coverage, key), out result);
	}

	/// <summary>
	/// Reuses the captured aggregate coverage decision through the active query
	/// runtime, keeping source symbols out of the query key.
	/// </summary>
	internal static bool TryEvaluate(QueryContext query, MovePath path, TypeSymbol? type, IEnumerable<MovePath> assigned, out bool result)
	{
		return TryEvaluate(path, type, assigned, key => query.Require(_coverage, key), out result);
	}

	/// <summary>
	/// Projects only the relative assignment paths below or above the target
	/// path, then evaluates the cached coverage decision for that finite shape.
	/// </summary>
	private static bool TryEvaluate(MovePath path, TypeSymbol? type, IEnumerable<MovePath> assigned, Func<CoverageKey, bool> evaluate, out bool result)
	{
		result = false;

		if (type is not (StructTypeSymbol or ArrayTypeSymbol))
			return false;

		var shape = Capture(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance));
		if (shape is null)
			return false;

		var relative = new HashSet<MovePath>();

		foreach (var assignedPath in assigned)
		{
			if (assignedPath.IsPrefixOf(path))
			{
				relative.Add(new MovePath(string.Empty));
			}
			else if (path.IsPrefixOf(assignedPath))
			{
				var relativeSteps = assignedPath.Steps
					.Skip(path.Depth)
					.ToArray();
				relative.Add(new MovePath(string.Empty, relativeSteps));
			}
		}

		result = evaluate(new CoverageKey(shape, new AssignedPaths(relative)));

		return true;
	}

	/// <summary>
	/// Captures only the type information used by assignment coverage. References,
	/// unions and other non-aggregate leaves are not expanded.
	/// </summary>
	private static Shape? Capture(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type is not (StructTypeSymbol or ArrayTypeSymbol))
			return Shape.Leaf;

		if (type.OpenApplication is not null)
			return null;

		if (type.Identity.IsDependent)
			return null;

		var isTypeAdded = active.Add(type);
		if (!isTypeAdded)
			return null;

		try
		{
			if (type is ArrayTypeSymbol array)
			{
				if (array.Size < 0)
					return null;

				var element = Capture(array.ElementType, active);

				return element is null ? null : new Shape(array.Size, element, []);
			}

			var structure = (StructTypeSymbol)type;
			if (!structure.IsLayoutComplete)
				return null;

			var fields = new List<Field>();

			foreach (var field in structure.Fields)
			{
				var child = Capture(field.Type, active);
				if (child is null)
					return null;

				fields.Add(new Field(field.Name, child));
			}

			return new Shape(null, null, fields);
		}
		finally
		{
			active.Remove(type);
		}
	}

	/// <summary>
	/// Evaluates the cached coverage key by delegating to the shared assignment
	/// traversal with the root path of the captured aggregate shape.
	/// </summary>
	private static bool Evaluate(QueryContext query, CoverageKey key)
	{
		return IsAssigned(query, key.Shape, new MovePath(string.Empty), key.Assigned);
	}

	/// <summary>
	/// Applies the existing whole-path and aggregate rules without consulting
	/// mutable symbols. Array elements remain lazy, including early failure.
	/// </summary>
	private static bool IsAssigned(QueryContext query, Shape shape, MovePath path, AssignedPaths assigned)
	{
		query.CheckCancellation();

		if (assigned.ContainsAncestor(path))
			return true;

		if (!assigned.ContainsDescendant(path))
			return false;

		if (shape.Extent is int extent)
		{
			if (extent == 0)
				return false;

			for (var index = 0; index < extent; index++)
			{
				var elementPath = path.Append(ProjectionStep.FixedIndex(index));
				if (!IsAssigned(query, shape.Element!, elementPath, assigned))
					return false;
			}

			return true;
		}

		if (shape.Fields.Count == 0)
			return false;

		foreach (var field in shape.Fields)
		{
			var fieldPath = path.Append(ProjectionStep.Field(field.Name));
			if (!IsAssigned(query, field.Shape, fieldPath, assigned))
				return false;
		}

		return true;
	}

	private sealed record CoverageKey(Shape Shape, AssignedPaths Assigned);

	private sealed record Field(string Name, Shape Shape);

	/// <summary>
	/// Ordered field shapes compare structurally, independently of type identity.
	/// </summary>
	private sealed class Shape(int? extent, Shape? element, IEnumerable<Field> fields) : IEquatable<Shape>
	{
		internal static readonly Shape Leaf = new(null, null, []);

		public int? Extent { get; } = extent;

		public Shape? Element { get; } = element;

		public IReadOnlyList<Field> Fields { get; } = Array.AsReadOnly(fields.ToArray());

		/// <summary>
		/// Compares extent, element shape, and ordered field shapes for structural
		/// equality without consulting type symbols.
		/// </summary>
		public bool Equals(Shape? other)
		{
			if (other is null)
				return false;

			if (Extent != other.Extent)
				return false;

			if (!Equals(Element, other.Element))
				return false;

			return Fields.SequenceEqual(other.Fields);
		}

		/// <summary>
		/// Compares this shape with another object when it is also a shape.
		/// </summary>
		public override bool Equals(object? obj)
		{
			return Equals(obj as Shape);
		}

		/// <summary>
		/// Combines the extent, element shape, and ordered fields into a stable
		/// hash code consistent with structural equality.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(Extent);
			hash.Add(Element);

			foreach (var field in Fields)
			{
				hash.Add(field);
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Owns copied relative paths and compares assignment sets without depending
	/// on enumeration order or unrelated local variable names.
	/// </summary>
	private sealed class AssignedPaths(IEnumerable<MovePath> paths) : IEquatable<AssignedPaths>
	{
		private readonly HashSet<MovePath> _paths = new(paths);

		/// <summary>
		/// Reports whether any stored path is an ancestor of the queried path.
		/// </summary>
		public bool ContainsAncestor(MovePath path)
		{
			return _paths.Any(assignedPath => assignedPath.IsPrefixOf(path));
		}

		/// <summary>
		/// Reports whether any stored path extends the queried path with a
		/// descendant projection.
		/// </summary>
		public bool ContainsDescendant(MovePath path)
		{
			return _paths.Any(path.IsPrefixOf);
		}

		/// <summary>
		/// Compares the stored relative path sets for exact set equality.
		/// </summary>
		public bool Equals(AssignedPaths? other)
		{
			if (other is null)
				return false;

			return _paths.SetEquals(other._paths);
		}

		/// <summary>
		/// Compares this assignment set with another object when it is also an
		/// assignment path set.
		/// </summary>
		public override bool Equals(object? obj)
		{
			return Equals(obj as AssignedPaths);
		}

		/// <summary>
		/// Combines all stored path hashes into an order-independent hash code.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = 0;

			foreach (var path in _paths)
			{
				hash ^= path.GetHashCode();
			}

			return HashCode.Combine(_paths.Count, hash);
		}
	}
}
