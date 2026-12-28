using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Kind of feasible outcome tracked by an effect summary.
/// </summary>
internal enum EffectOutcomeKind
{
	/// <summary>
	/// An ordinary ABI return with no result variant.
	/// </summary>
	NormalReturn,

	/// <summary>
	/// An ordinary ABI return carrying a named result variant.
	/// </summary>
	ResultVariant,

	/// <summary>
	/// An approved failure edge that is not an ordinary return.
	/// </summary>
	ApprovedFailure,

	/// <summary>
	/// A termination path that does not return to the caller.
	/// </summary>
	NonReturn
}

/// <summary>
/// Outcome discriminator for an effect summary. Result variants are ordinary
/// ABI returns; ApprovedFailure and NonReturn are explicit modern outcomes.
/// </summary>
internal sealed record OutcomeKey(EffectOutcomeKind Kind, string Descriptor)
{
	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(Kind))
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(Descriptor);
		}
	}

	internal bool IsOrdinaryReturn => Kind is EffectOutcomeKind.NormalReturn or EffectOutcomeKind.ResultVariant;

	internal bool IsTerminating => Kind == EffectOutcomeKind.NonReturn;

	internal static OutcomeKey NormalReturn
	{
		get => new(EffectOutcomeKind.NormalReturn, "normal");
	}

	/// <summary>
	/// Creates an outcome key for one named result variant.
	/// </summary>
	/// <param name="variant">
	/// The result variant descriptor.
	/// </param>
	/// <returns>
	/// An ordinary result-variant outcome key.
	/// </returns>
	internal static OutcomeKey ResultVariant(string variant)
	{
		return new OutcomeKey(EffectOutcomeKind.ResultVariant, variant);
	}

	/// <summary>
	/// Creates an outcome key for one approved failure edge.
	/// </summary>
	/// <param name="kind">
	/// The approved failure descriptor.
	/// </param>
	/// <returns>
	/// An approved-failure outcome key.
	/// </returns>
	internal static OutcomeKey ApprovedFailure(string kind)
	{
		return new OutcomeKey(EffectOutcomeKind.ApprovedFailure, kind);
	}

	/// <summary>
	/// Creates an outcome key for one non-returning termination path.
	/// </summary>
	/// <param name="kind">
	/// The termination descriptor.
	/// </param>
	/// <returns>
	/// A non-return outcome key.
	/// </returns>
	internal static OutcomeKey NonReturn(string kind)
	{
		return new OutcomeKey(EffectOutcomeKind.NonReturn, kind);
	}

	/// <summary>
	/// Formats the outcome as its kind and descriptor pair.
	/// </summary>
	/// <returns>
	/// The canonical text "Kind:Descriptor" used for deterministic ordering.
	/// </returns>
	public override string ToString()
	{
		return Kind + ":" + Descriptor;
	}
}

/// <summary>
/// Guaranteed post-state predicate with its subject and surviving dependencies.
/// </summary>
internal sealed record Postcondition(string Fact, OriginSet Subjects, DependencySet RequiredDependencies)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Fact))
			{
				return false;
			}

			if (Subjects is not { IsClosed: true })
			{
				return false;
			}

			return RequiredDependencies is { IsClosed: true };
		}
	}
}

/// <summary>
/// One exact owner transfer obligation consumed by an outcome.
/// </summary>
internal sealed record OwnerTransfer(TransferIdentity Transfer, OwnerIdentity Owner, RetentionIdentity? BorrowedDependency)
{
	internal bool IsClosed
	{
		get
		{
			if (!Transfer.IsValid)
			{
				return false;
			}

			if (!Owner.IsValid)
			{
				return false;
			}

			if (BorrowedDependency is null)
			{
				return true;
			}

			return BorrowedDependency.Value.IsValid;
		}
	}
}

/// <summary>
/// Finite, identity-unique set of owner transfers for one outcome.
/// </summary>
internal sealed class OwnerTransferSet : IEquatable<OwnerTransferSet>
{
	private readonly ImmutableArray<OwnerTransfer> _transfers;

	/// <summary>
	/// Creates a transfer set over the supplied materialized transfers.
	/// </summary>
	/// <param name="transfers">
	/// The ordered transfers held by the set.
	/// </param>
	private OwnerTransferSet(ImmutableArray<OwnerTransfer> transfers)
	{
		_transfers = transfers;
	}

	internal static OwnerTransferSet Empty { get; } = new([]);

	internal ImmutableArray<OwnerTransfer> Transfers
	{
		get => _transfers;
	}

	internal bool IsClosed
	{
		get
		{
			if (!_transfers.All(transfer => transfer.IsClosed))
			{
				return false;
			}

			var hasUniqueTransferKeys = _transfers
				.Select(transfer => transfer.Transfer.Key)
				.Distinct(StringComparer.Ordinal)
				.Count() == _transfers.Length;
			if (!hasUniqueTransferKeys)
			{
				return false;
			}

			var hasUniqueOwners = _transfers
				.Select(transfer => transfer.Owner)
				.Distinct()
				.Count() == _transfers.Length;

			return hasUniqueOwners;
		}
	}

	/// <summary>
	/// Creates a transfer set from the supplied transfers.
	/// </summary>
	/// <param name="transfers">
	/// The transfers to include.
	/// </param>
	/// <returns>
	/// A deterministically ordered transfer set.
	/// </returns>
	internal static OwnerTransferSet Of(params OwnerTransfer[] transfers)
	{
		return From(transfers);
	}

	/// <summary>
	/// Materializes a transfer set ordered by transfer key.
	/// </summary>
	/// <param name="transfers">
	/// The transfers to include.
	/// </param>
	/// <returns>
	/// A transfer set ordered by transfer identity key.
	/// </returns>
	internal static OwnerTransferSet From(IEnumerable<OwnerTransfer> transfers)
	{
		var materialized = transfers
			.OrderBy(transfer => transfer.Transfer.Key, StringComparer.Ordinal)
			.ToImmutableArray();

		return new OwnerTransferSet(materialized);
	}

	/// <summary>
	/// Checks whether the set contains a transfer with the supplied identity.
	/// </summary>
	/// <param name="transfer">
	/// The transfer identity to look up.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a matching transfer is present.
	/// </returns>
	internal bool ContainsTransfer(TransferIdentity transfer)
	{
		return _transfers.Any(candidate => candidate.Transfer == transfer);
	}

	/// <summary>
	/// Checks whether the set contains a transfer for the supplied owner.
	/// </summary>
	/// <param name="owner">
	/// The owner identity to look up.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a matching owner transfer is present.
	/// </returns>
	internal bool ContainsOwner(OwnerIdentity owner)
	{
		return _transfers.Any(candidate => candidate.Owner == owner);
	}

	/// <summary>
	/// Finds the transfer with the supplied identity.
	/// </summary>
	/// <param name="transfer">
	/// The transfer identity to look up.
	/// </param>
	/// <returns>
	/// The matching transfer, or <see langword="null"/> when absent.
	/// </returns>
	internal OwnerTransfer? Find(TransferIdentity transfer)
	{
		return _transfers.SingleOrDefault(candidate => candidate.Transfer == transfer);
	}

	/// <summary>
	/// Checks whether any transfer identity or owner overlaps between two sets.
	/// </summary>
	/// <param name="other">
	/// The transfer set to compare against; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a transfer identity or owner appears in both sets.
	/// </returns>
	internal bool Overlaps(OwnerTransferSet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		return _transfers.Any(left => other._transfers.Any(right => left.Transfer == right.Transfer || left.Owner == right.Owner));
	}

	/// <summary>
	/// Checks structural equality of two owner transfer sets.
	/// </summary>
	/// <param name="other">
	/// The transfer set to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sets contain the same ordered transfers.
	/// </returns>
	public bool Equals(OwnerTransferSet? other)
	{
		return other is not null && _transfers.SequenceEqual(other._transfers);
	}

	/// <summary>
	/// Checks equality against an arbitrary object.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal transfer set.
	/// </returns>
	public override bool Equals(object? obj)
	{
		return Equals(obj as OwnerTransferSet);
	}

	/// <summary>
	/// Computes a deterministic hash code for the owner transfer set.
	/// </summary>
	/// <returns>
	/// A hash code combining every transfer.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();

		foreach (var transfer in _transfers)
		{
			hash.Add(transfer);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// One relative retention dependency with the approved boundary that permits escape.
/// </summary>
internal sealed record RetentionDependency(RetentionIdentity Id, OriginPath Origin, BoundaryIdentity? AllowedBoundary)
{
	internal bool IsClosed
	{
		get
		{
			if (!Id.IsValid)
			{
				return false;
			}

			if (Origin is not { IsValid: true })
			{
				return false;
			}

			if (AllowedBoundary is null)
			{
				return true;
			}

			return AllowedBoundary.Value.IsValid;
		}
	}
}

/// <summary>
/// Identity-keyed retention dependencies attached to a summary or outcome.
/// </summary>
internal sealed class RetentionDependencySet : IEquatable<RetentionDependencySet>
{
	private readonly ImmutableArray<RetentionDependency> _dependencies;

	/// <summary>
	/// Creates a retention set over the supplied materialized dependencies.
	/// </summary>
	/// <param name="dependencies">
	/// The ordered dependencies held by the set.
	/// </param>
	private RetentionDependencySet(ImmutableArray<RetentionDependency> dependencies)
	{
		_dependencies = dependencies;
	}

	internal static RetentionDependencySet Empty { get; } = new([]);

	internal ImmutableArray<RetentionDependency> Dependencies
	{
		get => _dependencies;
	}

	internal bool IsClosed
	{
		get
		{
			if (!_dependencies.All(dependency => dependency.IsClosed))
			{
				return false;
			}

			var hasUniqueIds = _dependencies
				.Select(dependency => dependency.Id.Key)
				.Distinct(StringComparer.Ordinal)
				.Count() == _dependencies.Length;

			return hasUniqueIds;
		}
	}

	/// <summary>
	/// Creates a retention set from the supplied dependencies.
	/// </summary>
	/// <param name="dependencies">
	/// The dependencies to include.
	/// </param>
	/// <returns>
	/// A deterministically ordered retention dependency set.
	/// </returns>
	internal static RetentionDependencySet Of(params RetentionDependency[] dependencies)
	{
		return From(dependencies);
	}

	/// <summary>
	/// Materializes a retention set ordered by retention identity key.
	/// </summary>
	/// <param name="dependencies">
	/// The dependencies to include.
	/// </param>
	/// <returns>
	/// A retention dependency set ordered by identity key.
	/// </returns>
	internal static RetentionDependencySet From(IEnumerable<RetentionDependency> dependencies)
	{
		var materialized = dependencies
			.OrderBy(dependency => dependency.Id.Key, StringComparer.Ordinal)
			.ToImmutableArray();

		return new RetentionDependencySet(materialized);
	}

	/// <summary>
	/// Finds the retention dependency with the supplied identity.
	/// </summary>
	/// <param name="id">
	/// The retention identity to look up.
	/// </param>
	/// <returns>
	/// The matching dependency, or <see langword="null"/> when absent.
	/// </returns>
	internal RetentionDependency? Find(RetentionIdentity id)
	{
		return _dependencies.SingleOrDefault(dependency => dependency.Id == id);
	}

	/// <summary>
	/// Checks structural equality of two retention dependency sets.
	/// </summary>
	/// <param name="other">
	/// The retention set to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sets contain the same ordered dependencies.
	/// </returns>
	public bool Equals(RetentionDependencySet? other)
	{
		return other is not null && _dependencies.SequenceEqual(other._dependencies);
	}

	/// <summary>
	/// Checks equality against an arbitrary object.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal retention set.
	/// </returns>
	public override bool Equals(object? obj)
	{
		return Equals(obj as RetentionDependencySet);
	}

	/// <summary>
	/// Computes a deterministic hash code for the retention dependency set.
	/// </summary>
	/// <returns>
	/// A hash code combining every retention dependency.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();

		foreach (var dependency in _dependencies)
		{
			hash.Add(dependency);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// Coverage state of one composite result projection.
/// </summary>
internal enum ProjectionCoverage
{
	/// <summary>
	/// The projection is completely covered by typed evidence.
	/// </summary>
	Complete,

	/// <summary>
	/// The projection is only partially covered.
	/// </summary>
	Partial,

	/// <summary>
	/// The projection coverage is unknown and stays conservative.
	/// </summary>
	Unknown
}

/// <summary>
/// Projection-indexed availability and ownership evidence for a composite result.
/// </summary>
internal sealed record CompositeProjection(string Projection, ProjectionCoverage Coverage,
	ImmutableList<TransferIdentity> OwnedResources, ImmutableList<RetentionIdentity> BorrowedDependencies)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Projection))
			{
				return false;
			}

			if (!Enum.IsDefined(Coverage))
			{
				return false;
			}

			if (OwnedResources is null || BorrowedDependencies is null)
			{
				return false;
			}

			if (!OwnedResources.All(transfer => transfer.IsValid))
			{
				return false;
			}

			return BorrowedDependencies.All(dependency => dependency.IsValid);
		}
	}
}

/// <summary>
/// Single canonical projection-indexed view of returned ownership and borrowed
/// dependencies. Uncovered regions stay explicit UnknownRegions.
/// </summary>
internal sealed record CompositeResult(
	TypeIdentity TypeId,
	ImmutableList<string> ActiveVariants,
	ImmutableList<CompositeProjection> Projections,
	ImmutableList<string> UnknownRegions) : ReturnValueFacts
{
	internal new bool IsClosed
	{
		get
		{
			if (TypeId is null)
			{
				return false;
			}

			if (ActiveVariants is null || Projections is null || UnknownRegions is null)
			{
				return false;
			}

			if (ActiveVariants.Count == 0)
			{
				return false;
			}

			var hasUniqueVariants = ActiveVariants
				.Distinct(StringComparer.Ordinal)
				.Count() == ActiveVariants.Count;
			if (!hasUniqueVariants)
			{
				return false;
			}

			if (!Projections.All(projection => projection.IsClosed))
			{
				return false;
			}

			var hasUniqueProjections = Projections
				.Select(projection => projection.Projection)
				.Distinct(StringComparer.Ordinal)
				.Count() == Projections.Count;
			if (!hasUniqueProjections)
			{
				return false;
			}

			return UnknownRegions.All(region => !string.IsNullOrWhiteSpace(region));
		}
	}

	internal bool HasCompleteCoverage
	{
		get
		{
			if (!IsClosed)
			{
				return false;
			}

			if (!UnknownRegions.IsEmpty)
			{
				return false;
			}

			if (Projections.Count == 0)
			{
				return false;
			}

			return Projections.All(projection => projection.Coverage == ProjectionCoverage.Complete);
		}
	}

	internal bool ProvesProvenanceFree
	{
		get
		{
			if (!HasCompleteCoverage)
			{
				return false;
			}

			return Projections.All(projection => projection.OwnedResources.IsEmpty && projection.BorrowedDependencies.IsEmpty);
		}
	}

	internal ImmutableArray<TransferIdentity> OwnedTransfers
	{
		get => Projections
			.SelectMany(projection => projection.OwnedResources)
			.Distinct()
			.ToImmutableArray();
	}

	internal ImmutableArray<RetentionIdentity> BorrowedRetentions
	{
		get => Projections
			.SelectMany(projection => projection.BorrowedDependencies)
			.Distinct()
			.ToImmutableArray();
	}
}

/// <summary>
/// Typed return-value facts. NoValue is not an absent summary.
/// </summary>
internal abstract record ReturnValueFacts
{
	internal bool IsClosed => this switch
	{
		NoValue => true,
		CompositeResult result => result.IsClosed,
		_ => false
	};
}

/// <summary>
/// Return-value facts for an outcome that carries no returned value.
/// </summary>
internal sealed record NoValue : ReturnValueFacts
{
	internal static NoValue Instance { get; } = new();
}

/// <summary>
/// One explicit disposition fact in an outcome contract.
/// </summary>
internal sealed record DispositionFact(OwnerIdentity Owner, string Disposition)
{
	internal bool IsClosed
	{
		get
		{
			if (!Owner.IsValid)
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(Disposition);
		}
	}
}

/// <summary>
/// Facts guaranteed for exactly one feasible outcome.
/// </summary>
internal sealed record OutcomeFacts(
	EffectSet AdditionalMayEffects,
	ImmutableArray<Postcondition> GuaranteedPostconditions,
	ReturnValueFacts ReturnValueFacts,
	OwnerTransferSet OwnerTransfers,
	RetentionDependencySet RetentionDependencies,
	ImmutableArray<DispositionFact> DispositionFacts,
	string? ApprovedFailureEdge = null,
	bool RestoresEntryTransfer = false)
{
	internal bool IsClosed
	{
		get
		{
			if (AdditionalMayEffects is not { IsClosed: true })
			{
				return false;
			}

			if (GuaranteedPostconditions.IsDefault)
			{
				return false;
			}

			if (!GuaranteedPostconditions.All(postcondition => postcondition.IsClosed))
			{
				return false;
			}

			if (ReturnValueFacts is not { IsClosed: true })
			{
				return false;
			}

			if (OwnerTransfers is not { IsClosed: true })
			{
				return false;
			}

			if (RetentionDependencies is not { IsClosed: true })
			{
				return false;
			}

			if (DispositionFacts.IsDefault)
			{
				return false;
			}

			return DispositionFacts.All(fact => fact.IsClosed);
		}
	}
}

/// <summary>
/// Completeness state of declared feasible outcome coverage.
/// </summary>
internal enum OutcomeCoverageKind
{
	/// <summary>
	/// Every feasible outcome is covered by the summary.
	/// </summary>
	Complete,

	/// <summary>
	/// One or more feasible outcomes remain uncovered and explicit.
	/// </summary>
	Partial
}

/// <summary>
/// Declared completeness of feasible outcome coverage. Missing outcomes cannot
/// establish nonreturn or purity and remain explicit.
/// </summary>
internal sealed record EffectOutcomeCoverage(OutcomeCoverageKind Kind, ImmutableArray<OutcomeKey> Uncovered)
{
	internal bool IsExhaustive => Kind == OutcomeCoverageKind.Complete && Uncovered.IsDefaultOrEmpty;

	internal static EffectOutcomeCoverage Complete
	{
		get => new(OutcomeCoverageKind.Complete, []);
	}

	/// <summary>
	/// Creates partial outcome coverage with explicit uncovered outcome keys.
	/// </summary>
	/// <param name="uncovered">
	/// The outcomes known to be missing from the summary.
	/// </param>
	/// <returns>
	/// A partial coverage record preserving the uncovered outcomes.
	/// </returns>
	internal static EffectOutcomeCoverage Partial(params OutcomeKey[] uncovered)
	{
		return new EffectOutcomeCoverage(OutcomeCoverageKind.Partial, uncovered.ToImmutableArray());
	}
}

/// <summary>
/// Termination shape declared by an effect summary.
/// </summary>
internal enum TerminationKind
{
	/// <summary>
	/// The summary terminates by a normal return.
	/// </summary>
	Normal,

	/// <summary>
	/// Termination is split across explicit branch outcomes.
	/// </summary>
	Branches,

	/// <summary>
	/// All paths return through an ordinary return outcome.
	/// </summary>
	Returns,

	/// <summary>
	/// Termination occurs through a trap path.
	/// </summary>
	Traps,

	/// <summary>
	/// The call may terminate without returning to the caller.
	/// </summary>
	MayNotReturn
}

/// <summary>
/// Explicit termination contract of a summary. Nonreturning paths never
/// synthesize normal successors or automatic cleanup.
/// </summary>
internal sealed record EffectTerminationContract(TerminationKind Kind, bool AllowsNonReturn, bool AllowsApprovedFailure)
{
	internal bool IsClosed
	{
		get => Enum.IsDefined(Kind);
	}
}

/// <summary>
/// One feasible outcome after applying common effects, outcome effects,
/// reachable callback effects, invalidations and trusted postconditions.
/// </summary>
internal sealed record AnalyzedOutcome(
	OutcomeKey Key,
	OutcomeFacts Facts,
	EffectSet EffectiveMayEffects,
	DependencySet InvalidatedDependencies,
	bool GuaranteesValid,
	bool ContinuationSuppressed);

/// <summary>
/// Partition of all outcomes into ordinary returns, approved failure edges and
/// termination records. Uncovered outcomes suppress precision rather than
/// inventing a normal successor.
/// </summary>
internal sealed record EffectOutcomePartition(
	ImmutableArray<AnalyzedOutcome> Outcomes,
	ImmutableArray<AnalyzedOutcome> OrdinaryReturns,
	ImmutableArray<AnalyzedOutcome> FailureEdges,
	ImmutableArray<AnalyzedOutcome> TerminationRecords,
	bool HasUncoveredOutcomes,
	bool ProvesNoReturn,
	bool AliasWidened,
	EffectSet CommonMayEffects,
	DependencySet InvalidatedDependencies,
	ImmutableArray<string> Errors)
{
	internal bool IsValid => Errors.IsDefaultOrEmpty;
}
