using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Analysis-side immutable package effect trust record. Packaging readers map
/// persisted metadata into this shape after structural archive validation;
/// exact producer, artifact, target/ABI, schema and dependency checks still
/// decide whether it may be consumed.
/// </summary>
internal sealed record PackageEffectSummaryTrustRecord(
	int RecordVersion,
	string SubjectImplementation,
	string SubjectRevision,
	string EffectiveSignature,
	EffectArtifactIdentity Artifact,
	int AbiRevision,
	int EffectSchemaRevision,
	string SemanticPolicyRevision,
	string TrustAuthority,
	string ProofDigest,
	bool OutcomesExhaustive,
	ImmutableArray<string> Outcomes,
	ImmutableArray<EffectDependencyRecord> Dependencies)
{
	internal ImmutableArray<EffectDependencyEdge> RootEdges { get; init; } = [];
	internal EffectImplementationKind? ImplementationKind { get; init; }
	internal string? ImplementationBinding { get; init; }
	internal string? ImplementationDigest { get; init; }
	internal string? ImplementationArtifactIdentity { get; init; }
	internal string? SpecializationIdentity { get; init; }
	internal string? AbiPlanIdentity { get; init; }
	internal string? TrustAuthorityIdentity { get; init; }

	internal bool IsClosed => RecordVersion == EffectTrustEvidence.CurrentRecordVersion
		&& ProofDigest != new string('0', 64)
		&& !string.IsNullOrWhiteSpace(SubjectImplementation)
		&& !string.IsNullOrWhiteSpace(SubjectRevision)
		&& !string.IsNullOrWhiteSpace(EffectiveSignature)
		&& Artifact is { IsClosed: true }
		&& AbiRevision > 0
		&& EffectSchemaRevision == EffectTrustEvidence.CurrentSchemaRevision
		&& !string.IsNullOrWhiteSpace(SemanticPolicyRevision)
		&& Enum.TryParse<EffectTrustAuthority>(TrustAuthority, ignoreCase: false, out var authority)
		&& authority is not (EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract)
		&& EffectTrustEvidence.IsDigest(ProofDigest)
		&& Outcomes is not { IsEmpty: true }
		&& Outcomes.All(outcome => !string.IsNullOrWhiteSpace(outcome))
		&& !Dependencies.IsDefault && Dependencies.All(dependency => dependency is { IsClosed: true })
		&& !RootEdges.IsDefault && RootEdges.All(edge => edge is not null && edge.IsClosed);

	internal EffectTrustEvidence ToEvidence()
	{
		var subject = ToSubject();
		return new EffectTrustEvidence(RecordVersion, subject,
			Artifact, Artifact.TargetTriple, Artifact.PointerBytes, AbiRevision, EffectSchemaRevision,
			SemanticPolicyRevision, Enum.Parse<EffectTrustAuthority>(TrustAuthority), ProofDigest, Dependencies.ToImmutableList())
		{
			RootEdges = RootEdges,
		};
	}

	internal EffectSubject ToSubject()
	{
		EffectImplementationIdentity? implementation = null;
		if (ImplementationKind is { } kind)
		{
			implementation = new EffectImplementationIdentity(kind, SubjectImplementation, SubjectRevision,
				ImplementationBinding ?? string.Empty,
				ImplementationArtifactIdentity ?? Artifact.PackageId + "@" + Artifact.Version,
				ImplementationDigest ?? string.Empty, Artifact.TargetTriple + "/" + Artifact.PointerBytes,
				AbiPlanIdentity ?? "abi-rev:" + AbiRevision);
		}

		return new EffectSubject(SubjectImplementation, SubjectRevision, EffectiveSignature)
		{
			Implementation = implementation,
			SpecializationIdentity = SpecializationIdentity,
			TargetKey = ImplementationKind is null ? null : Artifact.TargetTriple + "/" + Artifact.PointerBytes,
			AbiPlanIdentity = ImplementationKind is null ? null : AbiPlanIdentity ?? "abi-rev:" + AbiRevision,
			SemanticPolicyRevision = ImplementationKind is null ? null : SemanticPolicyRevision,
			EffectSchemaRevision = ImplementationKind is null ? null : EffectSchemaRevision,
			TrustAuthorityIdentity = ImplementationKind is null ? null : TrustAuthorityIdentity ?? TrustAuthority,
		};
	}
}

/// <summary>
/// Trust binding for imported/package effect summaries. The decision is
/// conservative: absent, stale, foreign or untrusted records never become an
/// empty effect and package metadata never authorizes a local MIR proof.
/// </summary>
internal static class ExternalEffectSummaryTrust
{
	internal static bool TryBind(PackageEffectSummaryTrustRecord? record, EffectTrustContext expected, out EffectTrustEvidence evidence)
	{
		evidence = default!;
		if (record is null || !record.IsClosed || !expected.IsClosed)
			return false;

		var subject = record.ToSubject();
		if (subject != expected.ExpectedSubject || record.Artifact != expected.ExpectedArtifact)
			return false;
		if (!RootEdgesEqual(record.RootEdges, expected.ExpectedRootEdges))
			return false;
		if (!string.Equals(record.Artifact.TargetTriple, expected.TargetTriple, StringComparison.Ordinal)
			|| record.Artifact.PointerBytes != expected.PointerBytes || record.AbiRevision != expected.AbiRevision)
			return false;
		if (record.EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision
			|| !string.Equals(record.SemanticPolicyRevision, expected.SemanticPolicyRevision, StringComparison.Ordinal))
			return false;
		if (record.Dependencies.Length != expected.ExpectedDependencies.Count)
			return false;

		var actual = record.Dependencies.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(dependency => dependency.ClosureKey, StringComparer.Ordinal).ToArray();
		var wanted = expected.ExpectedDependencies.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(dependency => dependency.ClosureKey, StringComparer.Ordinal).ToArray();
		if (!actual.SequenceEqual(wanted))
			return false;

		var recordClosure = EffectTrustClosure.Validate(subject, actual, record.RootEdges);
		if (!recordClosure.IsValid)
			return false;
		var expectedClosure = EffectTrustClosure.Validate(expected.ExpectedSubject, wanted, expected.ExpectedRootEdges);
		if (!expectedClosure.IsValid)
			return false;

		evidence = record.ToEvidence();
		return true;
	}

	private static bool RootEdgesEqual(ImmutableArray<EffectDependencyEdge> left, ImmutableArray<EffectDependencyEdge> right)
	{
		if (left.IsDefault || right.IsDefault || left.Length != right.Length)
			return false;
		var orderedLeft = left.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);
		var orderedRight = right.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);
		return orderedLeft.SequenceEqual(orderedRight);
	}

	internal static EffectSummary CreateConservativeUnknownSummary(EffectSubject subject, EffectTrustContext context,
		EffectTrustAuthority authority = EffectTrustAuthority.ApprovedLanguageBoundary)
	{
		ArgumentNullException.ThrowIfNull(subject);
		ArgumentNullException.ThrowIfNull(context);
		var outcomes = ImmutableDictionary<OutcomeKey, OutcomeFacts>.Empty
			.Add(OutcomeKey.NormalReturn, new OutcomeFacts(EffectSet.Of(new Unknown(OriginSet.Unknown)), [],
				NoValue.Instance, OwnerTransferSet.Empty, RetentionDependencySet.Empty, []));
		var provisional = new EffectTrustEvidence(EffectTrustEvidence.CurrentRecordVersion, subject, context.ExpectedArtifact,
			context.TargetTriple, context.PointerBytes, context.AbiRevision, EffectTrustEvidence.CurrentSchemaRevision,
			context.SemanticPolicyRevision, authority, string.Empty, context.ExpectedDependencies);
		var draft = new EffectSummary(subject, ImmutableArray<EffectInput>.Empty, ImmutableArray<EffectPrecondition>.Empty,
			EffectSet.Empty, EffectSet.Of(new Unknown(OriginSet.Unknown)), outcomes,
			[new CallbackEffectContract(null, OriginSet.Unknown, EffectSet.Of(new Unknown(OriginSet.Unknown)), true, true, false)],
			false, RetentionDependencySet.Empty, ThreadAuthorizationRequirements.NotEstablished,
			new EffectTerminationContract(TerminationKind.MayNotReturn, true, false),
			EffectOutcomeCoverage.Partial(OutcomeKey.NonReturn("external-uncovered")), provisional);
		var digest = EffectCanonical.FactDigest(draft);
		var trust = new EffectTrustEvidence(EffectTrustEvidence.CurrentRecordVersion, subject, context.ExpectedArtifact,
			context.TargetTriple, context.PointerBytes, context.AbiRevision, EffectTrustEvidence.CurrentSchemaRevision,
			context.SemanticPolicyRevision, authority, digest, context.ExpectedDependencies);
		return draft with { Trust = trust };
	}
}
