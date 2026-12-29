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

	internal bool IsClosed
	{
		get
		{
			if (RecordVersion != EffectTrustEvidence.CurrentRecordVersion)
			{
				return false;
			}

			if (ProofDigest == new string('0', 64))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SubjectImplementation))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SubjectRevision))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(EffectiveSignature))
			{
				return false;
			}

			if (Artifact is not { IsClosed: true })
			{
				return false;
			}

			if (AbiRevision <= 0)
			{
				return false;
			}

			if (EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision)
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SemanticPolicyRevision))
			{
				return false;
			}

			if (!Enum.TryParse<EffectTrustAuthority>(TrustAuthority, ignoreCase: false, out var authority))
			{
				return false;
			}

			if (authority is EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract)
			{
				return false;
			}

			if (!EffectTrustEvidence.IsDigest(ProofDigest))
			{
				return false;
			}

			if (Outcomes is { IsEmpty: true })
			{
				return false;
			}

			if (!Outcomes.All(outcome => !string.IsNullOrWhiteSpace(outcome)))
			{
				return false;
			}

			if (Dependencies.IsDefault)
			{
				return false;
			}

			if (!Dependencies.All(dependency => dependency is { IsClosed: true }))
			{
				return false;
			}

			if (RootEdges.IsDefault)
			{
				return false;
			}

			return RootEdges.All(edge => edge is not null && edge.IsClosed);
		}
	}

	/// <summary>
	/// Converts the validated package trust record into its trust evidence shape.
	/// </summary>
	/// <returns>
	/// The corresponding trust evidence carrying the same identity and root edges.
	/// </returns>
	internal EffectTrustEvidence ToEvidence()
	{
		var subject = ToSubject();

		return new EffectTrustEvidence(
			RecordVersion,
			subject,
			Artifact,
			Artifact.TargetTriple,
			Artifact.PointerBytes,
			AbiRevision,
			EffectSchemaRevision,
			SemanticPolicyRevision,
			Enum.Parse<EffectTrustAuthority>(TrustAuthority),
			ProofDigest,
			Dependencies.ToImmutableList())
		{
			RootEdges = RootEdges,
		};
	}

	/// <summary>
	/// Builds the canonical effect subject bound by this package trust record.
	/// </summary>
	/// <returns>
	/// The subject with optional canonical implementation and authority fields.
	/// </returns>
	internal EffectSubject ToSubject()
	{
		EffectImplementationIdentity? implementation = null;

		if (ImplementationKind is { } kind)
		{
			implementation = new EffectImplementationIdentity(
				kind,
				SubjectImplementation,
				SubjectRevision,
				ImplementationBinding ?? string.Empty,
				ImplementationArtifactIdentity ?? Artifact.PackageId + "@" + Artifact.Version,
				ImplementationDigest ?? string.Empty,
				Artifact.TargetTriple + "/" + Artifact.PointerBytes,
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
	/// <summary>
	/// Binds a validated package trust record to the expected receiver context.
	/// </summary>
	/// <param name="record">
	/// The package trust record to bind; missing or unclosed records are rejected.
	/// </param>
	/// <param name="expected">
	/// The exact expected subject, artifact, target, policy and closure context.
	/// </param>
	/// <param name="evidence">
	/// Receives the bound trust evidence when binding succeeds.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the record matches every expectation and both
	/// closures are valid; otherwise <see langword="false"/>.
	/// </returns>
	internal static bool TryBind(PackageEffectSummaryTrustRecord? record, EffectTrustContext expected, out EffectTrustEvidence evidence)
	{
		evidence = default!;

		if (record is null || !record.IsClosed || !expected.IsClosed)
		{
			return false;
		}

		var subject = record.ToSubject();
		if (subject != expected.ExpectedSubject)
		{
			return false;
		}

		if (record.Artifact != expected.ExpectedArtifact)
		{
			return false;
		}

		if (!RootEdgesEqual(record.RootEdges, expected.ExpectedRootEdges))
		{
			return false;
		}

		if (!string.Equals(record.Artifact.TargetTriple, expected.TargetTriple, StringComparison.Ordinal))
		{
			return false;
		}

		if (record.Artifact.PointerBytes != expected.PointerBytes)
		{
			return false;
		}

		if (record.AbiRevision != expected.AbiRevision)
		{
			return false;
		}

		if (record.EffectSchemaRevision != EffectTrustEvidence.CurrentSchemaRevision)
		{
			return false;
		}

		if (!string.Equals(record.SemanticPolicyRevision, expected.SemanticPolicyRevision, StringComparison.Ordinal))
		{
			return false;
		}

		if (record.Dependencies.Length != expected.ExpectedDependencies.Count)
		{
			return false;
		}

		var actual = record.Dependencies
			.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(dependency => dependency.ClosureKey, StringComparer.Ordinal)
			.ToArray();
		var wanted = expected.ExpectedDependencies
			.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(dependency => dependency.ClosureKey, StringComparer.Ordinal)
			.ToArray();
		if (!actual.SequenceEqual(wanted))
		{
			return false;
		}

		var recordClosure = EffectTrustClosure.Validate(subject, actual, record.RootEdges);
		if (!recordClosure.IsValid)
		{
			return false;
		}

		var expectedClosure = EffectTrustClosure.Validate(expected.ExpectedSubject, wanted, expected.ExpectedRootEdges);
		if (!expectedClosure.IsValid)
		{
			return false;
		}

		evidence = record.ToEvidence();

		return true;
	}

	/// <summary>
	/// Checks whether two root edge collections contain the same edges in any order.
	/// </summary>
	/// <param name="left">
	/// The first root edge collection.
	/// </param>
	/// <param name="right">
	/// The second root edge collection.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both collections are defined and contain the
	/// same edges after deterministic ordering.
	/// </returns>
	private static bool RootEdgesEqual(ImmutableArray<EffectDependencyEdge> left, ImmutableArray<EffectDependencyEdge> right)
	{
		if (left.IsDefault || right.IsDefault || left.Length != right.Length)
		{
			return false;
		}

		var orderedLeft = left
			.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);
		var orderedRight = right
			.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
			.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
			.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
			.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal);

		return orderedLeft.SequenceEqual(orderedRight);
	}

	/// <summary>
	/// Creates a conservative unknown summary for an approved external boundary.
	/// </summary>
	/// <param name="subject">
	/// The external subject the conservative summary describes.
	/// </param>
	/// <param name="context">
	/// The expected artifact, target, policy and dependency context.
	/// </param>
	/// <param name="authority">
	/// The trust authority used for the summary; defaults to the approved language boundary.
	/// </param>
	/// <returns>
	/// A sealed conservative summary with explicit unknown effects and partial coverage.
	/// </returns>
	internal static EffectSummary CreateConservativeUnknownSummary(EffectSubject subject, EffectTrustContext context,
		EffectTrustAuthority authority = EffectTrustAuthority.ApprovedLanguageBoundary)
	{
		ArgumentNullException.ThrowIfNull(subject);
		ArgumentNullException.ThrowIfNull(context);
		var outcomes = ImmutableDictionary<OutcomeKey, OutcomeFacts>.Empty
			.Add(
				OutcomeKey.NormalReturn,
				new OutcomeFacts(
					EffectSet.Of(new Unknown(OriginSet.Unknown)),
					[],
					NoValue.Instance,
					OwnerTransferSet.Empty,
					RetentionDependencySet.Empty,
					[]));
		var provisional = new EffectTrustEvidence(
			EffectTrustEvidence.CurrentRecordVersion,
			subject,
			context.ExpectedArtifact,
			context.TargetTriple,
			context.PointerBytes,
			context.AbiRevision,
			EffectTrustEvidence.CurrentSchemaRevision,
			context.SemanticPolicyRevision,
			authority,
			string.Empty,
			context.ExpectedDependencies);
		var draft = new EffectSummary(
			subject,
			ImmutableArray<EffectInput>.Empty,
			ImmutableArray<EffectPrecondition>.Empty,
			EffectSet.Empty,
			EffectSet.Of(new Unknown(OriginSet.Unknown)),
			outcomes,
			[new CallbackEffectContract(null, OriginSet.Unknown, EffectSet.Of(new Unknown(OriginSet.Unknown)), true, true, false)],
			false,
			RetentionDependencySet.Empty,
			ThreadAuthorizationRequirements.NotEstablished,
			new EffectTerminationContract(TerminationKind.MayNotReturn, true, false),
			EffectOutcomeCoverage.Partial(OutcomeKey.NonReturn("external-uncovered")),
			provisional);
		var digest = EffectCanonical.FactDigest(draft);
		var trust = new EffectTrustEvidence(
			EffectTrustEvidence.CurrentRecordVersion,
			subject,
			context.ExpectedArtifact,
			context.TargetTriple,
			context.PointerBytes,
			context.AbiRevision,
			EffectTrustEvidence.CurrentSchemaRevision,
			context.SemanticPolicyRevision,
			authority,
			digest,
			context.ExpectedDependencies);

		return draft with { Trust = trust };
	}
}
