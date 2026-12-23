using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Effects;

internal enum EffectOutcomeKind
{
	NormalReturn,
	ResultVariant,
	ApprovedFailure,
	NonReturn
}

/// <summary>
/// Outcome discriminator for an effect summary. Result variants are ordinary
/// ABI returns; ApprovedFailure and NonReturn are explicit modern outcomes.
/// </summary>
internal sealed record OutcomeKey(EffectOutcomeKind Kind, string Descriptor)
{
	internal bool IsClosed => Enum.IsDefined(Kind) && !string.IsNullOrWhiteSpace(Descriptor);

	internal bool IsOrdinaryReturn => Kind is EffectOutcomeKind.NormalReturn or EffectOutcomeKind.ResultVariant;

	internal bool IsTerminating => Kind == EffectOutcomeKind.NonReturn;

	internal static OutcomeKey NormalReturn => new(EffectOutcomeKind.NormalReturn, "normal");

	internal static OutcomeKey ResultVariant(string variant)
	{
		return new OutcomeKey(EffectOutcomeKind.ResultVariant, variant);
	}

	internal static OutcomeKey ApprovedFailure(string kind)
	{
		return new OutcomeKey(EffectOutcomeKind.ApprovedFailure, kind);
	}

	internal static OutcomeKey NonReturn(string kind)
	{
		return new OutcomeKey(EffectOutcomeKind.NonReturn, kind);
	}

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
	internal bool IsClosed => !string.IsNullOrWhiteSpace(Fact) && Subjects is { IsClosed: true } && RequiredDependencies is { IsClosed: true };
}

/// <summary>
/// One exact owner transfer obligation consumed by an outcome.
/// </summary>
internal sealed record OwnerTransfer(TransferIdentity Transfer, OwnerIdentity Owner, RetentionIdentity? BorrowedDependency)
{
	internal bool IsClosed => Transfer.IsValid && Owner.IsValid && (BorrowedDependency is null || BorrowedDependency.Value.IsValid);
}

/// <summary>
/// Finite, identity-unique set of owner transfers for one outcome.
/// </summary>
internal sealed class OwnerTransferSet : IEquatable<OwnerTransferSet>
{
	private readonly ImmutableArray<OwnerTransfer> _transfers;

	private OwnerTransferSet(ImmutableArray<OwnerTransfer> transfers)
	{
		_transfers = transfers;
	}

	internal static OwnerTransferSet Empty { get; } = new([]);

	internal ImmutableArray<OwnerTransfer> Transfers => _transfers;

	internal bool IsClosed => _transfers.All(transfer => transfer.IsClosed)
		&& _transfers.Select(transfer => transfer.Transfer.Key).Distinct(StringComparer.Ordinal).Count() == _transfers.Length
		&& _transfers.Select(transfer => transfer.Owner).Distinct().Count() == _transfers.Length;

	internal static OwnerTransferSet Of(params OwnerTransfer[] transfers)
	{
		return From(transfers);
	}

	internal static OwnerTransferSet From(IEnumerable<OwnerTransfer> transfers)
	{
		var materialized = transfers.OrderBy(transfer => transfer.Transfer.Key, StringComparer.Ordinal).ToImmutableArray();
		return new OwnerTransferSet(materialized);
	}

	internal bool ContainsTransfer(TransferIdentity transfer)
	{
		return _transfers.Any(candidate => candidate.Transfer == transfer);
	}

	internal bool ContainsOwner(OwnerIdentity owner)
	{
		return _transfers.Any(candidate => candidate.Owner == owner);
	}

	internal OwnerTransfer? Find(TransferIdentity transfer)
	{
		return _transfers.SingleOrDefault(candidate => candidate.Transfer == transfer);
	}

	internal bool Overlaps(OwnerTransferSet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		return _transfers.Any(left => other._transfers.Any(right => left.Transfer == right.Transfer || left.Owner == right.Owner));
	}

	public bool Equals(OwnerTransferSet? other)
	{
		return other is not null && _transfers.SequenceEqual(other._transfers);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as OwnerTransferSet);
	}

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
	internal bool IsClosed => Id.IsValid && Origin is { IsValid: true } && (AllowedBoundary is null || AllowedBoundary.Value.IsValid);
}

/// <summary>
/// Identity-keyed retention dependencies attached to a summary or outcome.
/// </summary>
internal sealed class RetentionDependencySet : IEquatable<RetentionDependencySet>
{
	private readonly ImmutableArray<RetentionDependency> _dependencies;

	private RetentionDependencySet(ImmutableArray<RetentionDependency> dependencies)
	{
		_dependencies = dependencies;
	}

	internal static RetentionDependencySet Empty { get; } = new([]);

	internal ImmutableArray<RetentionDependency> Dependencies => _dependencies;

	internal bool IsClosed => _dependencies.All(dependency => dependency.IsClosed)
		&& _dependencies.Select(dependency => dependency.Id.Key).Distinct(StringComparer.Ordinal).Count() == _dependencies.Length;

	internal static RetentionDependencySet Of(params RetentionDependency[] dependencies)
	{
		return From(dependencies);
	}

	internal static RetentionDependencySet From(IEnumerable<RetentionDependency> dependencies)
	{
		var materialized = dependencies.OrderBy(dependency => dependency.Id.Key, StringComparer.Ordinal).ToImmutableArray();
		return new RetentionDependencySet(materialized);
	}

	internal RetentionDependency? Find(RetentionIdentity id)
	{
		return _dependencies.SingleOrDefault(dependency => dependency.Id == id);
	}

	public bool Equals(RetentionDependencySet? other)
	{
		return other is not null && _dependencies.SequenceEqual(other._dependencies);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as RetentionDependencySet);
	}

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

internal enum ProjectionCoverage
{
	Complete,
	Partial,
	Unknown
}

/// <summary>
/// Projection-indexed availability and ownership evidence for a composite result.
/// </summary>
internal sealed record CompositeProjection(string Projection, ProjectionCoverage Coverage,
	ImmutableList<TransferIdentity> OwnedResources, ImmutableList<RetentionIdentity> BorrowedDependencies)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(Projection) && Enum.IsDefined(Coverage)
		&& OwnedResources is not null && BorrowedDependencies is not null
		&& OwnedResources.All(transfer => transfer.IsValid) && BorrowedDependencies.All(dependency => dependency.IsValid);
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
	internal new bool IsClosed => TypeId is not null && ActiveVariants is not null && Projections is not null && UnknownRegions is not null
		&& ActiveVariants.Count > 0 && ActiveVariants.Distinct(StringComparer.Ordinal).Count() == ActiveVariants.Count
		&& Projections.All(projection => projection.IsClosed)
		&& Projections.Select(projection => projection.Projection).Distinct(StringComparer.Ordinal).Count() == Projections.Count
		&& UnknownRegions.All(region => !string.IsNullOrWhiteSpace(region));

	internal bool HasCompleteCoverage => IsClosed && UnknownRegions.IsEmpty
		&& Projections.Count > 0 && Projections.All(projection => projection.Coverage == ProjectionCoverage.Complete);

	internal bool ProvesProvenanceFree
	{
		get
		{
			return HasCompleteCoverage
				&& Projections.All(projection => projection.OwnedResources.IsEmpty && projection.BorrowedDependencies.IsEmpty);
		}
	}

	internal ImmutableArray<TransferIdentity> OwnedTransfers => Projections.SelectMany(projection => projection.OwnedResources).Distinct().ToImmutableArray();

	internal ImmutableArray<RetentionIdentity> BorrowedRetentions => Projections.SelectMany(projection => projection.BorrowedDependencies).Distinct().ToImmutableArray();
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

internal sealed record NoValue : ReturnValueFacts
{
	internal static NoValue Instance { get; } = new();
}

/// <summary>
/// One explicit disposition fact in an outcome contract.
/// </summary>
internal sealed record DispositionFact(OwnerIdentity Owner, string Disposition)
{
	internal bool IsClosed => Owner.IsValid && !string.IsNullOrWhiteSpace(Disposition);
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
	internal bool IsClosed => AdditionalMayEffects is { IsClosed: true }
		&& !GuaranteedPostconditions.IsDefault && GuaranteedPostconditions.All(postcondition => postcondition.IsClosed)
		&& ReturnValueFacts is { IsClosed: true }
		&& OwnerTransfers is { IsClosed: true }
		&& RetentionDependencies is { IsClosed: true }
		&& !DispositionFacts.IsDefault && DispositionFacts.All(fact => fact.IsClosed);
}

internal enum OutcomeCoverageKind
{
	Complete,
	Partial
}

/// <summary>
/// Declared completeness of feasible outcome coverage. Missing outcomes cannot
/// establish nonreturn or purity and remain explicit.
/// </summary>
internal sealed record EffectOutcomeCoverage(OutcomeCoverageKind Kind, ImmutableArray<OutcomeKey> Uncovered)
{
	internal bool IsExhaustive => Kind == OutcomeCoverageKind.Complete && Uncovered.IsDefaultOrEmpty;

	internal static EffectOutcomeCoverage Complete => new(OutcomeCoverageKind.Complete, []);

	internal static EffectOutcomeCoverage Partial(params OutcomeKey[] uncovered)
	{
		return new EffectOutcomeCoverage(OutcomeCoverageKind.Partial, uncovered.ToImmutableArray());
	}
}

internal enum TerminationKind
{
	Normal,
	Branches,
	Returns,
	Traps,
	MayNotReturn
}

/// <summary>
/// Explicit termination contract of a summary. Nonreturning paths never
/// synthesize normal successors or automatic cleanup.
/// </summary>
internal sealed record EffectTerminationContract(TerminationKind Kind, bool AllowsNonReturn, bool AllowsApprovedFailure)
{
	internal bool IsClosed => Enum.IsDefined(Kind);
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
