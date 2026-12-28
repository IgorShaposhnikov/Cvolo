using System.Collections.Immutable;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Confidence of a place relation. Disjointness is proven only from complete
/// logical identity; unknown aliases never collapse to disjoint.
/// </summary>
internal enum PlaceOverlapConfidence
{
	/// <summary>
	/// The relation cannot be established from available place evidence.
	/// </summary>
	Unknown,

	/// <summary>
	/// The relation is explicitly allowed to overlap but not proven.
	/// </summary>
	ExplicitMay,

	/// <summary>
	/// The places are proven to conflict.
	/// </summary>
	ProvenConflict,

	/// <summary>
	/// The places are proven to be disjoint.
	/// </summary>
	ProvenDisjoint,

	/// <summary>
	/// The places are proven to denote the same logical place.
	/// </summary>
	ProvenEqual
}

/// <summary>
/// Additional evidence supplied to an overlap query. Weaker evidence can add
/// may-overlap or invalidation but can never remove a proven disjointness.
/// </summary>
internal sealed record PlaceOverlapContext(
	bool UnknownAlias = false,
	bool UnknownWrite = false,
	ImmutableArray<PlaceKey>? ExtraMayTargets = null)
{
	internal static PlaceOverlapContext None { get; } = new();
}

/// <summary>
/// Separate proven facts for one logical-place relationship: equality,
/// containment, may-overlap, must-alias, may-invalidate and capability or
/// provenance requirements. No field asserts runtime validity or policy.
/// </summary>
internal sealed record PlaceRelation
{
	internal bool SameLogicalPlace { get; init; }

	internal bool LeftContainsRight { get; init; }

	internal bool RightContainsLeft { get; init; }

	internal bool ContainsLogicalPlace => LeftContainsRight || RightContainsLeft;

	internal bool MayOverlap { get; init; }

	internal bool PhysicalMayOverlap { get; init; }

	internal bool MustAlias { get; init; }

	internal bool MayInvalidate { get; init; }

	internal bool ProvenDisjoint { get; init; }

	internal bool CanProveRuntimeSingleton { get; init; }

	internal PlaceOverlapConfidence Confidence { get; init; }

	internal PlaceCapability RequiredCapability { get; init; }

	internal ImmutableArray<PlaceDependency> RequiredProvenance { get; init; } = ImmutableArray<PlaceDependency>.Empty;

	internal string Evidence { get; init; } = string.Empty;

	internal bool IsUnknown => Confidence == PlaceOverlapConfidence.Unknown;

	/// <summary>
	/// Creates a conservative unknown relation with may-overlap and invalidation enabled.
	/// </summary>
	internal static PlaceRelation Unknown(
		PlaceCapability requiredCapability = PlaceCapability.None,
		ImmutableArray<PlaceDependency> requiredProvenance = default,
		string evidence = "unresolved place identity")
	{
		return new PlaceRelation
		{
			MayOverlap = true,
			PhysicalMayOverlap = true,
			MayInvalidate = true,
			Confidence = PlaceOverlapConfidence.Unknown,
			RequiredCapability = requiredCapability,
			RequiredProvenance = requiredProvenance.IsDefault ? [] : requiredProvenance,
			Evidence = evidence
		};
	}
}

/// <summary>
/// Single canonical logical relation and overlap service shared by place
/// resolution, provenance, ownership and cleanup legality. Exclusive policy
/// checks remain a separate predicate over these facts.
/// </summary>
internal static class OverlapAnalysis
{
	/// <summary>
	/// Computes the canonical logical relation between two places under explicit overlap context.
	/// </summary>
	internal static PlaceRelation Relate(PlaceKey left, PlaceKey right, PlaceOverlapContext? context = null)
	{
		context ??= PlaceOverlapContext.None;
		var baseRelation = RelateBase(left, right, context);

		if (!context.UnknownAlias && !context.UnknownWrite)
			return baseRelation;

		return baseRelation with
		{
			MayOverlap = true,
			PhysicalMayOverlap = true,
			MayInvalidate = true,
			MustAlias = false,
			ProvenDisjoint = false,
			CanProveRuntimeSingleton = false,
			Confidence = PlaceOverlapConfidence.Unknown,
			Evidence = context.UnknownAlias ? "unknown alias evidence" : "unknown write effect"
		};
	}

	/// <summary>
	/// Checks whether the ancestor place logically contains the descendant place.
	/// </summary>
	internal static bool Contains(PlaceKey ancestor, PlaceKey descendant)
	{
		return Relate(ancestor, descendant).LeftContainsRight;
	}

	/// <summary>
	/// Checks whether a place effect may invalidate a dependency place under the overlap context.
	/// </summary>
	internal static bool Invalidates(PlaceKey effect, PlaceKey dependency, PlaceOverlapContext? context = null)
	{
		context ??= PlaceOverlapContext.None;
		var relation = Relate(effect, dependency, context);

		if (context.UnknownWrite)
			return true;

		if (effect.StorageId.Kind == StorageOriginKind.RawUnknown)
			return true;

		if (dependency.StorageId.Kind == StorageOriginKind.RawUnknown)
			return true;

		return relation.MayInvalidate;
	}

	/// <summary>
	/// Resolves two MIR places and computes their canonical logical relation.
	/// </summary>
	internal static PlaceRelation Relate(
		MirBody body,
		MirPlaceId left,
		MirPlaceId right,
		MirReferenceOrigins? origins = null,
		PlaceOverlapContext? context = null)
	{
		var leftPlace = ResolvePlace(body, left, origins);
		var rightPlace = ResolvePlace(body, right, origins);
		if (leftPlace is null || rightPlace is null)
		{
			var provenance = new List<PlaceDependency>();

			if (leftPlace is not null)
			{
				provenance.AddRange(DependenciesOf(leftPlace));
			}

			if (rightPlace is not null)
			{
				provenance.AddRange(DependenciesOf(rightPlace));
			}

			var evidence = DescribeUnresolvedPlaces(leftPlace, rightPlace);

			return PlaceRelation.Unknown(
				PlaceCapability.None,
				provenance.ToImmutableArray(),
				evidence);
		}

		return Relate(leftPlace, rightPlace, context);
	}

	/// <summary>
	/// Describes which side of a MIR place relation could not be resolved.
	/// </summary>
	private static string DescribeUnresolvedPlaces(PlaceKey? leftPlace, PlaceKey? rightPlace)
	{
		if (leftPlace is null && rightPlace is null)
			return "both places unresolved";

		if (leftPlace is null)
			return "left place unresolved";

		return "right place unresolved";
	}

	/// <summary>
	/// Resolves one MIR place into a canonical local or derived place identity.
	/// </summary>
	private static PlaceKey? ResolvePlace(MirBody body, MirPlaceId place, MirReferenceOrigins? origins)
	{
		if (MirDirectPlace.ResolvePlace(body, place) is { } direct)
			return direct;

		if (origins is null)
			return null;

		var origin = origins.AddressOrigin(body, place);
		var dependencies = origin.Roots
			.Select(root => PlaceDependency.Provenance(StorageId.Local(root, body.Locals[root.Ordinal].Type)))
			.ToImmutableArray();
		var type = MirPlaceType(body, place);

		if (origin.IsComplete && !origin.MayBeExpired && origin.Roots.Count == 1)
		{
			var root = origin.Roots.FirstOrDefault();
			if (body.Locals[root.Ordinal] is { } local)
				return PlaceKey.Local(local.Id, type);
		}

		return PlaceKey.Derived(
			new PlaceOrigin(PlaceOriginKind.Derived, dependencies, origin.IsComplete && !origin.MayBeExpired),
			type);
	}

	/// <summary>
	/// Resolves the canonical result type of one MIR place instruction.
	/// </summary>
	private static TypeIdentity MirPlaceType(MirBody body, MirPlaceId place)
	{
		if (place.Ordinal < 0 || place.Ordinal >= body.Blocks[place.Block.Ordinal].Instructions.Length)
		{
			return TypeSymbol.Int.Identity;
		}

		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] switch
		{
			MirPlaceInstruction instruction => instruction.Type,
			MirValueInstruction instruction => instruction.Type,
			_ => TypeSymbol.Int.Identity
		};
	}

	/// <summary>
	/// Computes the base relation without alias or write context overrides.
	/// </summary>
	private static PlaceRelation RelateBase(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		if (left.StorageId.Revision is not null && right.StorageId.Revision is not null)
		{
			if (!ReferenceEquals(left.StorageId.Revision, right.StorageId.Revision))
				return UnknownFor(left, right, "different body revisions");
		}

		if (left.Equals(right))
			return RelateEqual(left, right, context);

		if (IsRawUnknown(left) || IsRawUnknown(right))
			return UnknownFor(left, right, "raw or unknown storage origin");

		if (IsDerived(left) || IsDerived(right))
			return RelateDerived(left, right, context);

		if (!left.StorageId.Equals(right.StorageId))
			return DisjointFor(left, right, "distinct storage origins");

		return RelateSameStorage(left, right, context);
	}

	/// <summary>
	/// Relates two identical place keys while accounting for extra may-overlap evidence.
	/// </summary>
	private static PlaceRelation RelateEqual(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		if (context.ExtraMayTargets is { } extra && extra.Any(target => target.Equals(left)))
		{
			return MayOverlapFor(
				left,
				right,
				PlaceOverlapConfidence.ExplicitMay,
				"extra may target includes place");
		}

		var singleton = CanProveSingleton(left);

		return new PlaceRelation
		{
			SameLogicalPlace = true,
			MayOverlap = true,
			PhysicalMayOverlap = true,
			MustAlias = singleton,
			MayInvalidate = true,
			ProvenDisjoint = false,
			CanProveRuntimeSingleton = singleton,
			Confidence = singleton ? PlaceOverlapConfidence.ProvenEqual : PlaceOverlapConfidence.ExplicitMay,
			RequiredCapability = RequiredCapability(left, right),
			RequiredProvenance = RequiredProvenance(left, right),
			Evidence = singleton ? "identical logical place" : "identical abstract origin family"
		};
	}

	/// <summary>
	/// Relates two places sharing the same storage identity through their projection prefixes.
	/// </summary>
	private static PlaceRelation RelateSameStorage(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		var shared = Math.Min(left.Projections.Length, right.Projections.Length);

		for (var index = 0; index < shared; index++)
		{
			switch (CompareProjection(left.Projections[index], right.Projections[index]))
			{
				case ProjectionComparison.Match:
					continue;

				case ProjectionComparison.Disjoint:
					return DisjointFor(left, right, "diverging logical projection");

				case ProjectionComparison.MayOverlap:
					return MayOverlapFor(
						left,
						right,
						PlaceOverlapConfidence.ExplicitMay,
						"union variant payloads share storage");

				default:
					return UnknownFor(left, right, "unproven projection equality");
			}
		}

		if (left.Projections.Length == right.Projections.Length)
		{
			var singleton = CanProveSingleton(left);

			return new PlaceRelation
			{
				SameLogicalPlace = true,
				MayOverlap = true,
				PhysicalMayOverlap = true,
				MustAlias = singleton,
				MayInvalidate = true,
				ProvenDisjoint = false,
				CanProveRuntimeSingleton = singleton,
				Confidence = singleton ? PlaceOverlapConfidence.ProvenEqual : PlaceOverlapConfidence.ExplicitMay,
				RequiredCapability = RequiredCapability(left, right),
				RequiredProvenance = RequiredProvenance(left, right),
				Evidence = singleton ? "identical logical path" : "identical abstract origin family"
			};
		}

		var leftContainsRight = left.Projections.Length < right.Projections.Length;

		return new PlaceRelation
		{
			LeftContainsRight = leftContainsRight,
			RightContainsLeft = !leftContainsRight,
			MayOverlap = true,
			PhysicalMayOverlap = true,
			MustAlias = false,
			MayInvalidate = true,
			ProvenDisjoint = false,
			CanProveRuntimeSingleton = false,
			Confidence = PlaceOverlapConfidence.ProvenConflict,
			RequiredCapability = RequiredCapability(left, right),
			RequiredProvenance = RequiredProvenance(left, right),
			Evidence = leftContainsRight ? "left contains right" : "right contains left"
		};
	}

	/// <summary>
	/// Relates derived places by checking whether their complete provenance target sets overlap.
	/// </summary>
	private static PlaceRelation RelateDerived(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		if (!TryDerivedTargets(left, out var leftTargets) || !TryDerivedTargets(right, out var rightTargets))
		{
			return UnknownFor(left, right, "incomplete derived provenance");
		}

		var overlap = leftTargets.Overlaps(rightTargets);
		if (overlap)
		{
			return MayOverlapFor(
				left,
				right,
				PlaceOverlapConfidence.ExplicitMay,
				"derived provenance may target the same storage origin");
		}

		return DisjointFor(left, right, "derived target sets are proven disjoint");
	}

	/// <summary>
	/// Collects the complete set of storage origins a derived place may target.
	/// </summary>
	private static bool TryDerivedTargets(PlaceKey place, out ImmutableHashSet<StorageId> targets)
	{
		if (place.Root.Kind != PlaceRootKind.Derived)
		{
			targets = ImmutableHashSet.Create(place.StorageId);

			return place.Origin.ProvenanceComplete;
		}

		if (!place.Origin.ProvenanceComplete)
		{
			targets = ImmutableHashSet<StorageId>.Empty;

			return false;
		}

		var builder = ImmutableHashSet.CreateBuilder<StorageId>();

		foreach (var dependency in place.Origin.Dependencies)
		{
			if (dependency.Storage is { } storage)
			{
				builder.Add(storage);

				continue;
			}

			if (dependency.Kind == PlaceDependencyKind.Provenance)
			{
				targets = ImmutableHashSet<StorageId>.Empty;

				return false;
			}
		}

		targets = builder.ToImmutable();

		return true;
	}

	/// <summary>
	/// Compares two projection steps and classifies their logical relationship.
	/// </summary>
	private static ProjectionComparison CompareProjection(PlaceProjection left, PlaceProjection right)
	{
		if (left.Kind != right.Kind)
		{
			if (left.Kind == PlaceProjectionKind.VariantPayload || right.Kind == PlaceProjectionKind.VariantPayload)
			{
				return ProjectionComparison.MayOverlap;
			}

			return ProjectionComparison.Unknown;
		}

		switch (left.Kind)
		{
			case PlaceProjectionKind.Field:
			case PlaceProjectionKind.Embed:
				if (left.Ordinal != right.Ordinal)
					return ProjectionComparison.Disjoint;

				if (!left.ResultType.Equals(right.ResultType))
					return ProjectionComparison.Unknown;

				if (HasDifferentDeclaringTypes(left.Member, right.Member))
					return ProjectionComparison.Unknown;

				return ProjectionComparison.Match;

			case PlaceProjectionKind.FixedIndex:
				if (left.FixedIndexValue != right.FixedIndexValue)
					return ProjectionComparison.Disjoint;

				return CompareResultTypes(left, right);

			case PlaceProjectionKind.DynamicIndex:
				if (left.EvaluatedIndex != right.EvaluatedIndex || left.Extent != right.Extent)
				{
					return ProjectionComparison.Unknown;
				}

				if (!left.Dependencies.SequenceEqual(right.Dependencies))
					return ProjectionComparison.Unknown;

				return CompareResultTypes(left, right);

			case PlaceProjectionKind.VariantPayload:
				if (left.Variant != right.Variant)
					return ProjectionComparison.MayOverlap;

				return CompareResultTypes(left, right);

			case PlaceProjectionKind.Dereference:
				if (left.Borrow != right.Borrow)
					return ProjectionComparison.Unknown;

				return CompareResultTypes(left, right);

			case PlaceProjectionKind.Slice:
			case PlaceProjectionKind.View:
				return CompareResultTypes(left, right);

			default:
				return ProjectionComparison.Unknown;
		}
	}

	/// <summary>
	/// Checks whether both member identities name declaring types that differ.
	/// </summary>
	private static bool HasDifferentDeclaringTypes(PlaceMemberId? left, PlaceMemberId? right)
	{
		if (left is not { } leftMember)
			return false;

		if (right is not { } rightMember)
			return false;

		if (leftMember.DeclaringType is not { } leftType)
			return false;

		if (rightMember.DeclaringType is not { } rightType)
			return false;

		return !leftType.Equals(rightType);
	}

	/// <summary>
	/// Compares result types after projection-specific identity evidence matched.
	/// </summary>
	private static ProjectionComparison CompareResultTypes(PlaceProjection left, PlaceProjection right)
	{
		return left.ResultType.Equals(right.ResultType)
			? ProjectionComparison.Match
			: ProjectionComparison.Unknown;
	}

	/// <summary>
	/// Checks whether a place provably denotes a single runtime location.
	/// </summary>
	private static bool CanProveSingleton(PlaceKey place)
	{
		if (place.Root.Kind is not (PlaceRootKind.Local or PlaceRootKind.Parameter or PlaceRootKind.Global))
		{
			return false;
		}

		if (place.IsInstanceFamily)
			return false;

		if (place.StorageId.Kind is StorageOriginKind.RawUnknown or StorageOriginKind.Derived)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Creates a relation proving the two places disjoint.
	/// </summary>
	private static PlaceRelation DisjointFor(PlaceKey left, PlaceKey right, string evidence)
	{
		return new PlaceRelation
		{
			MayOverlap = false,
			PhysicalMayOverlap = false,
			MayInvalidate = false,
			ProvenDisjoint = true,
			Confidence = PlaceOverlapConfidence.ProvenDisjoint,
			RequiredCapability = RequiredCapability(left, right),
			RequiredProvenance = RequiredProvenance(left, right),
			Evidence = evidence
		};
	}

	/// <summary>
	/// Creates a relation that explicitly allows the two places to overlap.
	/// </summary>
	private static PlaceRelation MayOverlapFor(
		PlaceKey left,
		PlaceKey right,
		PlaceOverlapConfidence confidence,
		string evidence)
	{
		return new PlaceRelation
		{
			MayOverlap = true,
			PhysicalMayOverlap = true,
			MayInvalidate = true,
			ProvenDisjoint = false,
			Confidence = confidence,
			RequiredCapability = RequiredCapability(left, right),
			RequiredProvenance = RequiredProvenance(left, right),
			Evidence = evidence
		};
	}

	/// <summary>
	/// Creates an unknown relation preserving the required capability and provenance.
	/// </summary>
	private static PlaceRelation UnknownFor(PlaceKey left, PlaceKey right, string evidence)
	{
		return PlaceRelation.Unknown(RequiredCapability(left, right), RequiredProvenance(left, right), evidence);
	}

	/// <summary>
	/// Combines the capability requirements of both related places.
	/// </summary>
	private static PlaceCapability RequiredCapability(PlaceKey left, PlaceKey right)
	{
		return left.Capability | right.Capability;
	}

	/// <summary>
	/// Collects the ordered unique provenance dependencies required by both places.
	/// </summary>
	private static ImmutableArray<PlaceDependency> RequiredProvenance(PlaceKey left, PlaceKey right)
	{
		var dependencies = ImmutableArray.CreateBuilder<PlaceDependency>();
		AddDependencies(left, dependencies);
		AddDependencies(right, dependencies);

		return dependencies.ToImmutable();
	}

	/// <summary>
	/// Collects the provenance dependencies of one place into an immutable array.
	/// </summary>
	private static ImmutableArray<PlaceDependency> DependenciesOf(PlaceKey place)
	{
		var dependencies = ImmutableArray.CreateBuilder<PlaceDependency>();
		AddDependencies(place, dependencies);

		return dependencies.ToImmutable();
	}

	/// <summary>
	/// Appends unique origin and projection dependencies of a place to a builder.
	/// </summary>
	private static void AddDependencies(PlaceKey place, ImmutableArray<PlaceDependency>.Builder dependencies)
	{
		foreach (var dependency in place.Origin.Dependencies)
		{
			if (!dependencies.Contains(dependency))
			{
				dependencies.Add(dependency);
			}
		}

		foreach (var projection in place.Projections)
		{
			foreach (var dependency in projection.Dependencies)
			{
				if (!dependencies.Contains(dependency))
				{
					dependencies.Add(dependency);
				}
			}
		}
	}

	/// <summary>
	/// Checks whether a place has a raw unknown storage origin.
	/// </summary>
	private static bool IsRawUnknown(PlaceKey place)
	{
		return place.StorageId.Kind == StorageOriginKind.RawUnknown;
	}

	/// <summary>
	/// Checks whether a place has a derived storage origin.
	/// </summary>
	private static bool IsDerived(PlaceKey place)
	{
		return place.StorageId.Kind == StorageOriginKind.Derived;
	}

	/// <summary>
	/// Classification of one projection-step comparison.
	/// </summary>
	private enum ProjectionComparison
	{
		/// <summary>
		/// The projection steps are proven identical.
		/// </summary>
		Match,

		/// <summary>
		/// The projection steps are proven disjoint.
		/// </summary>
		Disjoint,

		/// <summary>
		/// The projection steps may select overlapping storage.
		/// </summary>
		MayOverlap,

		/// <summary>
		/// The relation between the projection steps is unknown.
		/// </summary>
		Unknown
	}
}
