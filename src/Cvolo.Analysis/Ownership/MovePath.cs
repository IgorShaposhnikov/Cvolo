using System.Globalization;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// The kind of a single projection step in a <see cref="MovePath"/>.
/// </summary>
public enum ProjectionStepKind
{
	/// <summary>A named struct/union field projection.</summary>
	Field,

	/// <summary>A statically-identifiable fixed element index projection.</summary>
	FixedIndex
}

/// <summary>
/// One projection applied to a root variable to reach an owned storage location.
/// <see cref="Field"/> steps carry a field name; <see cref="FixedIndex"/> steps carry a
/// non-negative constant index. The representation is intentionally flat so that path
/// identity comparisons are structural.
/// </summary>
public readonly record struct ProjectionStep(ProjectionStepKind Kind, string? Name, int Index)
{
	public static ProjectionStep Field(string name) => new(ProjectionStepKind.Field, name, -1);

	public static ProjectionStep FixedIndex(int index) => new(ProjectionStepKind.FixedIndex, null, index);

	public override string ToString() => Kind == ProjectionStepKind.Field ? $".{Name}" : $"[{Index}]";
}

/// <summary>
/// The static relationship between a destination move path and a source move path, as
/// classified before code generation. Mirrors the frozen ownership contract's relation set.
/// </summary>
public enum MovePathRelation
{
	/// <summary>No relationship was computed (e.g. one side is untracked).</summary>
	None,

	/// <summary>Both paths designate exactly the same owned storage.</summary>
	Identical,

	/// <summary>Both paths are provably distinct storage locations.</summary>
	Disjoint,

	/// <summary>One path is a strict ancestor or descendant of the other.</summary>
	AncestorDescendantOverlap,

	/// <summary>Aliasing cannot be excluded by the available static information.</summary>
	UnknownAliasOverlap
}

/// <summary>
/// A canonical ownership identity for an owned storage location: a root variable plus an
/// ordered sequence of statically-stable field and fixed-index projections. This is the
/// unit the flow-sensitive ownership state and overlap analysis are keyed on. The path
/// retains its source spelling only for diagnostics and legacy compatibility; its logical
/// relation is derived from the canonical <see cref="PlaceKey"/>.
/// </summary>
public sealed class MovePath : IEquatable<MovePath>
{
	private readonly ProjectionStep[] _steps;

	public MovePath(string root, ProjectionStep[] steps)
	{
		Root = root;
		_steps = steps;
		Canonical = BuildCompatibilityPlace(root, steps);
	}

	public MovePath(string root)
		: this(root, [])
	{
	}

	private MovePath(string root, ProjectionStep[] steps, PlaceKey canonical)
	{
		Root = root;
		_steps = steps;
		Canonical = canonical;
	}

	/// <summary>The root variable or receiver name this path starts from.</summary>
	public string Root { get; }

	/// <summary>The ordered projections from <see cref="Root"/> to the owned location.</summary>
	public IReadOnlyList<ProjectionStep> Steps => _steps;

	public int Depth => _steps.Length;

	internal PlaceKey Canonical { get; }

	/// <summary>
	/// Builds the derived move-path view from an already canonical logical
	/// place. This preserves member/index identities without recovering
	/// source syntax.
	/// </summary>
	internal static MovePath FromPlace(PlaceKey place, string? diagnosticRoot = null)
	{
		var root = diagnosticRoot ?? FormattableString.Invariant($"{place.Root.Kind}#{place.StorageId.Ordinal}");
		var steps = new List<ProjectionStep>();
		foreach (var projection in place.Projections)
		{
			switch (projection.Kind)
			{
				case PlaceProjectionKind.Field:
					steps.Add(ProjectionStep.Field(projection.Ordinal.ToString(CultureInfo.InvariantCulture)));
					break;

				case PlaceProjectionKind.FixedIndex when projection.FixedIndexValue is { } index:
					steps.Add(ProjectionStep.FixedIndex(index));
					break;
			}
		}

		return new MovePath(root, steps.ToArray(), place);
	}

	/// <summary>Returns a new path extended by one projection step.</summary>
	public MovePath Append(ProjectionStep step)
	{
		var next = new ProjectionStep[_steps.Length + 1];
		Array.Copy(_steps, next, _steps.Length);
		next[^1] = step;
		return new MovePath(Root, next);
	}

	/// <summary>True when this path is equal to or a strict prefix of <paramref name="other"/>.</summary>
	public bool IsPrefixOf(MovePath other)
	{
		if (other is null)
			return false;

		return Canonical.Equals(other.Canonical) || OverlapAnalysis.Contains(Canonical, other.Canonical);
	}

	/// <summary>True when this path is a strict prefix of <paramref name="other"/>.</summary>
	public bool IsStrictAncestorOf(MovePath other) => Depth < other.Depth && IsPrefixOf(other);

	public bool Equals(MovePath? other)
	{
		if (other is null)
			return false;
		if (ReferenceEquals(this, other))
			return true;

		return Canonical.Equals(other.Canonical);
	}

	public override bool Equals(object? obj) => obj is MovePath path && Equals(path);

	public override int GetHashCode()
	{
		return Canonical.GetHashCode();
	}

	public override string ToString()
	{
		var builder = new System.Text.StringBuilder(Root);
		foreach (var step in _steps)
			builder.Append(step.ToString());
		return builder.ToString();
	}

	/// <summary>
	/// Returns the dotted field path (<c>root.field.sub</c>) for field-only projections, or
	/// <c>null</c> when the path contains a fixed-index step and therefore cannot be represented
	/// as a nested field path.
	/// </summary>
	public string? ToFieldPathString()
	{
		if (_steps.Length == 0)
			return Root;

		var builder = new System.Text.StringBuilder(Root);
		foreach (var step in _steps)
		{
			if (step.Kind != ProjectionStepKind.Field)
				return null;
			builder.Append('.').Append(step.Name);
		}

		return builder.ToString();
	}

	/// <summary>
	/// Classifies the static relationship between two tracked move paths through
	/// the canonical overlap service. The legacy name projection is converted
	/// into stable ordinals only inside the compatibility adapter; it never
	/// performs independent string or offset equality as semantic authority.
	/// </summary>
	public static MovePathRelation Classify(MovePath destination, MovePath source)
	{
		var relation = OverlapAnalysis.Relate(destination.Canonical, source.Canonical);
		if (relation.SameLogicalPlace)
			return MovePathRelation.Identical;

		if (relation.ContainsLogicalPlace)
			return MovePathRelation.AncestorDescendantOverlap;

		if (relation.ProvenDisjoint)
			return MovePathRelation.Disjoint;

		return MovePathRelation.UnknownAliasOverlap;
	}

	private static PlaceKey BuildCompatibilityPlace(string root, ProjectionStep[] steps)
	{
		var key = PlaceKey.LegacyCompatibility(root, TypeSymbol.Int.Identity);
		foreach (var step in steps)
		{
			key = step.Kind == ProjectionStepKind.Field
				? key.Append(PlaceProjection.Field(new PlaceMemberId(null, StableFieldOrdinal(step.Name)), TypeSymbol.Int.Identity))
				: key.Append(PlaceProjection.FixedIndex(step.Index, TypeSymbol.Int.Identity));
		}

		return key;
	}

	/// <summary>
	/// Compatibility ordinal for legacy field-name paths. Production
	/// canonical places consume the stable declaration ordinal directly.
	/// </summary>
	private static int StableFieldOrdinal(string? name)
	{
		if (string.IsNullOrEmpty(name))
			return -1;

		unchecked
		{
			uint hash = 2166136261;
			foreach (var character in name)
			{
				hash ^= character;
				hash *= 16777619;
			}

			return (int)(hash & 0x7fffffff);
		}
	}
}
