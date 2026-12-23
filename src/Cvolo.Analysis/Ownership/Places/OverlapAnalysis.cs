using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Confidence of a place relation. Disjointness is proven only from complete
/// logical identity; unknown aliases never collapse to disjoint.
/// </summary>
internal enum PlaceOverlapConfidence
{
	Unknown,
	ExplicitMay,
	ProvenConflict,
	ProvenDisjoint,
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

	internal static PlaceRelation Unknown(PlaceCapability requiredCapability = PlaceCapability.None,
		ImmutableArray<PlaceDependency> requiredProvenance = default, string evidence = "unresolved place identity")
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
	internal static PlaceRelation Relate(PlaceKey left, PlaceKey right, PlaceOverlapContext? context = null)
	{
		context ??= PlaceOverlapContext.None;
		var baseRelation = RelateBase(left, right, context);
		if (!context.UnknownAlias && !context.UnknownWrite)
		{
			return baseRelation;
		}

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

	internal static bool Contains(PlaceKey ancestor, PlaceKey descendant)
	{
		return Relate(ancestor, descendant).LeftContainsRight;
	}

	internal static bool Invalidates(PlaceKey effect, PlaceKey dependency, PlaceOverlapContext? context = null)
	{
		context ??= PlaceOverlapContext.None;
		var relation = Relate(effect, dependency, context);
		return context.UnknownWrite
			|| effect.StorageId.Kind == StorageOriginKind.RawUnknown
			|| dependency.StorageId.Kind == StorageOriginKind.RawUnknown
			|| relation.MayInvalidate;
	}

	internal static PlaceRelation Relate(MirBody body, MirPlaceId left, MirPlaceId right,
		MirReferenceOrigins? origins = null, PlaceOverlapContext? context = null)
	{
		var leftPlace = ResolvePlace(body, left, origins);
		var rightPlace = ResolvePlace(body, right, origins);
		if (leftPlace is null || rightPlace is null)
		{
			var provenance = new List<PlaceDependency>();
			if (leftPlace is not null)
			{
				provenance.AddRange(LeftDependencies(leftPlace));
			}

			if (rightPlace is not null)
			{
				provenance.AddRange(LeftDependencies(rightPlace));
			}

			return PlaceRelation.Unknown(PlaceCapability.None, provenance.ToImmutableArray(),
				leftPlace is null && rightPlace is null ? "both places unresolved"
				: leftPlace is null ? "left place unresolved" : "right place unresolved");
		}

		return Relate(leftPlace, rightPlace, context);
	}

	private static PlaceKey? ResolvePlace(MirBody body, MirPlaceId place, MirReferenceOrigins? origins)
	{
		if (MirDirectPlace.ResolvePlace(body, place) is { } direct)
		{
			return direct;
		}

		if (origins is null)
		{
			return null;
		}

		var origin = origins.AddressOrigin(body, place);
		var dependencies = origin.Roots
			.Select(root => PlaceDependency.Provenance(StorageId.Local(root, body.Locals[root.Ordinal].Type)))
			.ToImmutableArray();
		var type = MirPlaceType(body, place);
		var root = origin.Roots.FirstOrDefault();
		if (origin.IsComplete && !origin.MayBeExpired && origin.Roots.Count == 1
			&& body.Locals[root.Ordinal] is { } local)
		{
			return PlaceKey.Local(local.Id, type);
		}

		return PlaceKey.Derived(new PlaceOrigin(PlaceOriginKind.Derived, dependencies,
			origin.IsComplete && !origin.MayBeExpired), type);
	}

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

	private static PlaceRelation RelateBase(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		if (left.StorageId.Revision is not null && right.StorageId.Revision is not null
			&& !ReferenceEquals(left.StorageId.Revision, right.StorageId.Revision))
		{
			return UnknownFor(left, right, "different body revisions");
		}

		if (left.Equals(right))
		{
			return RelateEqual(left, right, context);
		}

		if (left.StorageId.Kind == StorageOriginKind.RawUnknown
			|| right.StorageId.Kind == StorageOriginKind.RawUnknown)
		{
			return UnknownFor(left, right, "raw or unknown storage origin");
		}

		if (left.StorageId.Kind == StorageOriginKind.Derived
			|| right.StorageId.Kind == StorageOriginKind.Derived)
		{
			return RelateDerived(left, right, context);
		}

		if (!left.StorageId.Equals(right.StorageId))
		{
			return DisjointFor(left, right, "distinct storage origins");
		}

		return RelateSameStorage(left, right, context);
	}

	private static PlaceRelation RelateEqual(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		if (context.ExtraMayTargets is { } extra && extra.Any(target => target.Equals(left)))
		{
			return MayOverlapFor(left, right, PlaceOverlapConfidence.ExplicitMay, "extra may target includes place");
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

	private static PlaceRelation RelateSameStorage(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		var shared = Math.Min(left.Projections.Length, right.Projections.Length);
		for (var index = 0; index < shared; index++)
		{
			var comparison = CompareProjection(left.Projections[index], right.Projections[index]);
			switch (comparison)
			{
				case ProjectionComparison.Match:
					continue;

				case ProjectionComparison.Disjoint:
					return DisjointFor(left, right, "diverging logical projection");

				case ProjectionComparison.MayOverlap:
					return MayOverlapFor(left, right, PlaceOverlapConfidence.ExplicitMay,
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

	private static PlaceRelation RelateDerived(PlaceKey left, PlaceKey right, PlaceOverlapContext context)
	{
		if (!TryDerivedTargets(left, out var leftTargets) || !TryDerivedTargets(right, out var rightTargets))
		{
			return UnknownFor(left, right, "incomplete derived provenance");
		}

		var overlap = leftTargets.Overlaps(rightTargets);
		if (overlap)
		{
			return MayOverlapFor(left, right, PlaceOverlapConfidence.ExplicitMay,
				"derived provenance may target the same storage origin");
		}

		return DisjointFor(left, right, "derived target sets are proven disjoint");
	}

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
				{
					return ProjectionComparison.Disjoint;
				}

				if (!left.ResultType.Equals(right.ResultType))
				{
					return ProjectionComparison.Unknown;
				}

				if (left.Member is { } leftMember && right.Member is { } rightMember
					&& leftMember.DeclaringType is not null && rightMember.DeclaringType is not null
					&& !leftMember.DeclaringType.Equals(rightMember.DeclaringType))
				{
					return ProjectionComparison.Unknown;
				}

				return ProjectionComparison.Match;

			case PlaceProjectionKind.FixedIndex:
				if (left.FixedIndexValue != right.FixedIndexValue)
				{
					return ProjectionComparison.Disjoint;
				}

				return left.ResultType.Equals(right.ResultType)
					? ProjectionComparison.Match : ProjectionComparison.Unknown;

			case PlaceProjectionKind.DynamicIndex:
				if (left.EvaluatedIndex != right.EvaluatedIndex || left.Extent != right.Extent)
				{
					return ProjectionComparison.Unknown;
				}

				if (!left.Dependencies.SequenceEqual(right.Dependencies))
				{
					return ProjectionComparison.Unknown;
				}

				return left.ResultType.Equals(right.ResultType)
					? ProjectionComparison.Match : ProjectionComparison.Unknown;

			case PlaceProjectionKind.VariantPayload:
				if (left.Variant != right.Variant)
				{
					return ProjectionComparison.MayOverlap;
				}

				return left.ResultType.Equals(right.ResultType)
					? ProjectionComparison.Match : ProjectionComparison.Unknown;

			case PlaceProjectionKind.Dereference:
				return left.Borrow == right.Borrow && left.ResultType.Equals(right.ResultType)
					? ProjectionComparison.Match : ProjectionComparison.Unknown;

			case PlaceProjectionKind.Slice:
			case PlaceProjectionKind.View:
				return left.ResultType.Equals(right.ResultType)
					? ProjectionComparison.Match : ProjectionComparison.Unknown;

			default:
				return ProjectionComparison.Unknown;
		}
	}

	private static bool CanProveSingleton(PlaceKey place)
	{
		return place.Root.Kind is PlaceRootKind.Local or PlaceRootKind.Parameter or PlaceRootKind.Global
			&& !place.IsInstanceFamily
			&& place.StorageId.Kind != StorageOriginKind.RawUnknown
			&& place.StorageId.Kind != StorageOriginKind.Derived;
	}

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

	private static PlaceRelation MayOverlapFor(PlaceKey left, PlaceKey right, PlaceOverlapConfidence confidence,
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

	private static PlaceRelation UnknownFor(PlaceKey left, PlaceKey right, string evidence)
	{
		return PlaceRelation.Unknown(RequiredCapability(left, right), RequiredProvenance(left, right), evidence);
	}

	private static PlaceCapability RequiredCapability(PlaceKey left, PlaceKey right)
	{
		return left.Capability | right.Capability;
	}

	private static ImmutableArray<PlaceDependency> RequiredProvenance(PlaceKey left, PlaceKey right)
	{
		var dependencies = ImmutableArray.CreateBuilder<PlaceDependency>();
		AddDependencies(left, dependencies);
		AddDependencies(right, dependencies);
		return dependencies.ToImmutable();
	}

	private static ImmutableArray<PlaceDependency> LeftDependencies(PlaceKey place)
	{
		var dependencies = ImmutableArray.CreateBuilder<PlaceDependency>();
		AddDependencies(place, dependencies);
		return dependencies.ToImmutable();
	}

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

	private enum ProjectionComparison
	{
		Match,
		Disjoint,
		MayOverlap,
		Unknown
	}
}
