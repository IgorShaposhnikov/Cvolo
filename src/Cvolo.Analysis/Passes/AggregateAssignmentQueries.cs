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
	private static readonly QueryDefinition<CoverageKey, bool> Coverage =
		new("body.flow.aggregate-coverage", Evaluate, revisionIndependent: true);

	/// <summary>
	/// Captures a finite aggregate shape and only the assignments relevant to
	/// its root. An unavailable shape does not establish an assignment result.
	/// </summary>
	internal static bool TryEvaluate(QuerySnapshot snapshot, MovePath path, TypeSymbol? type, IEnumerable<MovePath> assigned, out bool result)
	{
		return TryEvaluate(path, type, assigned, key => snapshot.Get(Coverage, key), out result);
	}

	internal static bool TryEvaluate(QueryContext query, MovePath path, TypeSymbol? type, IEnumerable<MovePath> assigned, out bool result)
	{
		return TryEvaluate(path, type, assigned, key => query.Require(Coverage, key), out result);
	}

	private static bool TryEvaluate(MovePath path, TypeSymbol? type, IEnumerable<MovePath> assigned, Func<CoverageKey, bool> evaluate, out bool result)
	{
		result = false;
		if (type is not (StructTypeSymbol or ArrayTypeSymbol))
			return false;

		var shape = Capture(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance));
		if (shape is null)
			return false;

		var relative = new HashSet<MovePath>();
		foreach (var item in assigned)
		{
			if (item.IsPrefixOf(path))
				relative.Add(new MovePath(string.Empty));
			else if (path.IsPrefixOf(item))
				relative.Add(new MovePath(string.Empty, item.Steps.Skip(path.Depth).ToArray()));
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

		if (type.OpenApplication is not null || type.Identity.IsDependent || !active.Add(type))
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
				if (!IsAssigned(query, shape.Element!, path.Append(ProjectionStep.FixedIndex(index)), assigned))
					return false;
			}

			return true;
		}

		if (shape.Fields.Count == 0)
			return false;

		foreach (var field in shape.Fields)
		{
			if (!IsAssigned(query, field.Shape, path.Append(ProjectionStep.Field(field.Name)), assigned))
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

		public bool Equals(Shape? other)
		{
			return other is not null && Extent == other.Extent && Equals(Element, other.Element)
				&& Fields.SequenceEqual(other.Fields);
		}

		public override bool Equals(object? obj)
		{
			return Equals(obj as Shape);
		}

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

		public bool ContainsAncestor(MovePath path)
		{
			return _paths.Any(item => item.IsPrefixOf(path));
		}

		public bool ContainsDescendant(MovePath path)
		{
			return _paths.Any(path.IsPrefixOf);
		}

		public bool Equals(AssignedPaths? other)
		{
			return other is not null && _paths.SetEquals(other._paths);
		}

		public override bool Equals(object? obj)
		{
			return Equals(obj as AssignedPaths);
		}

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
