using System.Collections.Immutable;
using System.Text;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Actual implementation identity and effective signature of an effect summary
/// subject. A nominal signature alone never establishes a subject.
/// </summary>
internal sealed record EffectSubject(string ImplementationId, string Revision, string EffectiveSignature)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(ImplementationId)
		&& !string.IsNullOrWhiteSpace(Revision) && !string.IsNullOrWhiteSpace(EffectiveSignature);
}

/// <summary>
/// Artifact identity bound to an effect trust record. Fingerprints identify
/// bytes, not semantic truth; they are checked alongside the authority.
/// </summary>
internal sealed record EffectArtifactIdentity(string PackageId, string Version, string ArchiveFingerprint,
	string BitcodeFingerprint, string TargetTriple, int PointerBytes)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(PackageId)
		&& !string.IsNullOrWhiteSpace(Version)
		&& !string.IsNullOrWhiteSpace(ArchiveFingerprint)
		&& !string.IsNullOrWhiteSpace(BitcodeFingerprint)
		&& !string.IsNullOrWhiteSpace(TargetTriple)
		&& PointerBytes > 0;
}

/// <summary>
/// One directed dependency guarantee edge: the consumer guarantee relies on
/// the named implementation/artifact binding and required fact or contract.
/// </summary>
internal sealed record EffectDependencyEdge(string ConsumerGuarantee, string DependencySubject,
	string ExpectedBinding, string RequiredFact)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(ConsumerGuarantee)
		&& !string.IsNullOrWhiteSpace(DependencySubject)
		&& !string.IsNullOrWhiteSpace(ExpectedBinding)
		&& !string.IsNullOrWhiteSpace(RequiredFact);
}

/// <summary>
/// Transitive compiled dependency identity recorded in an effect trust closure.
/// </summary>
internal sealed record EffectDependencyRecord(string PackageId, string Version, string ArchiveFingerprint,
	string BitcodeFingerprint, string TargetTriple, int PointerBytes, string ImplementationRevision, int EffectSchemaRevision)
{
	internal ImmutableArray<EffectDependencyEdge> DependencyEdges { get; init; } = [];

	internal bool IsClosed => !string.IsNullOrWhiteSpace(PackageId)
		&& !string.IsNullOrWhiteSpace(Version)
		&& !string.IsNullOrWhiteSpace(ArchiveFingerprint)
		&& !string.IsNullOrWhiteSpace(BitcodeFingerprint)
		&& !string.IsNullOrWhiteSpace(TargetTriple)
		&& PointerBytes > 0
		&& !string.IsNullOrWhiteSpace(ImplementationRevision)
		&& EffectSchemaRevision > 0
		&& !DependencyEdges.IsDefault
		&& DependencyEdges.All(edge => edge is not null && edge.IsClosed);

	internal string SubjectKey => PackageId + "@" + Version;

	internal string ClosureKey
	{
		get
		{
			var identity = PackageId + "@" + Version + ":" + ArchiveFingerprint + ":" + BitcodeFingerprint
				+ ":" + TargetTriple + "/" + PointerBytes + ":" + ImplementationRevision + ":" + EffectSchemaRevision;
			if (DependencyEdges.IsEmpty)
				return identity;

			var edgeText = string.Join("\n", DependencyEdges
				.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
				.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
				.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
				.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal)
				.Select(edge => edge.ConsumerGuarantee + "|" + edge.DependencySubject + "|"
					+ edge.ExpectedBinding + "|" + edge.RequiredFact));
			return identity + ":closure:" + VerifiedPublicationBoundary.Hash(edgeText);
		}
	}
}

internal enum EffectTrustAuthority
{
	Unverified = 0,
	LocalVerifiedBody,
	ApprovedLanguageBoundary,
	VerifiedCompilerPackageMetadata,
	ExplicitUnsafeContract
}

/// <summary>
/// Receiver-side expectations against which an effect trust record is checked.
/// </summary>
internal sealed record EffectTrustContext(EffectSubject ExpectedSubject, EffectArtifactIdentity ExpectedArtifact,
	string TargetTriple, int PointerBytes, int AbiRevision, string SemanticPolicyRevision,
	ImmutableList<EffectDependencyRecord> ExpectedDependencies)
{
	internal ImmutableArray<EffectDependencyEdge> ExpectedRootEdges { get; init; } = [];

	internal bool IsClosed => ExpectedSubject is { IsClosed: true }
		&& ExpectedArtifact is { IsClosed: true }
		&& !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes > 0 && AbiRevision > 0
		&& !string.IsNullOrWhiteSpace(SemanticPolicyRevision)
		&& ExpectedDependencies is not null && ExpectedDependencies.All(dependency => dependency.IsClosed)
		&& !ExpectedRootEdges.IsDefault && ExpectedRootEdges.All(edge => edge is not null && edge.IsClosed);
}

/// <summary>
/// Immutable versioned trust record persisting exact implementation, artifact,
/// target/ABI, effect schema, authority, transitive dependency closure and
/// fact digest identity. A digest is not proof of semantic truth.
/// </summary>
internal sealed record EffectTrustEvidence(
	int RecordVersion,
	EffectSubject Subject,
	EffectArtifactIdentity Artifact,
	string TargetTriple,
	int PointerBytes,
	int AbiRevision,
	int EffectSchemaRevision,
	string SemanticPolicyRevision,
	EffectTrustAuthority Authority,
	string ProofDigest,
	ImmutableList<EffectDependencyRecord> Dependencies)
{
	internal const int CurrentRecordVersion = 1;
	internal const int CurrentSchemaRevision = 1;

	internal bool IsClosed => RecordVersion == CurrentRecordVersion
		&& Subject is { IsClosed: true }
		&& Artifact is { IsClosed: true }
		&& !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes > 0 && AbiRevision > 0
		&& EffectSchemaRevision == CurrentSchemaRevision
		&& !string.IsNullOrWhiteSpace(SemanticPolicyRevision)
		&& Enum.IsDefined(Authority) && Authority != EffectTrustAuthority.Unverified
		&& IsDigest(ProofDigest) && ProofDigest != new string('0', 64)
		&& Dependencies is not null && Dependencies.All(dependency => dependency.IsClosed)
		&& Dependencies.Select(dependency => dependency.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Dependencies.Count;

	internal string DependencyClosureDigest
	{
		get
		{
			return VerifiedPublicationBoundary.Hash(string.Join('\n',
				Dependencies.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
					.Select(dependency => dependency.ClosureKey)));
		}
	}

	internal static bool IsDigest(string? value)
	{
		return value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
	}
}

/// <summary>
/// Receiver/parameter input of a callable summary.
/// </summary>
internal sealed record EffectInput(string Name, RelativeOrigin Root, string PassingMode, CapabilityKind Capability, string TypeId)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(Name) && Root is { IsValid: true }
		&& !string.IsNullOrWhiteSpace(PassingMode) && Enum.IsDefined(Capability) && !string.IsNullOrWhiteSpace(TypeId);
}

/// <summary>
/// Reachable callback effect contract. Unknown callback behavior is widened to
/// conservative accessible origins instead of being treated as empty.
/// </summary>
internal sealed record CallbackEffectContract(
	OriginPath? Target,
	OriginSet AccessibleOrigins,
	EffectSet Effects,
	bool MayBeUnknown,
	bool Retained,
	bool InvokedSynchronously)
{
	internal bool IsClosed => (Target is null || Target.IsValid)
		&& AccessibleOrigins is { IsClosed: true }
		&& Effects is { IsClosed: true }
		&& (MayBeUnknown || !Effects.IsEmpty);
}

/// <summary>
/// Outcome-aware callable effect summary. It carries explicit relative origin
/// paths, entry transfers, may effects, feasible outcomes, callbacks,
/// retention, thread authorization requirements, termination and trust.
/// </summary>
internal sealed record EffectSummary(
	EffectSubject Subject,
	ImmutableArray<EffectInput> Inputs,
	ImmutableArray<EffectPrecondition> Preconditions,
	EffectSet EntryTransfers,
	EffectSet MayEffects,
	ImmutableDictionary<OutcomeKey, OutcomeFacts> Outcomes,
	ImmutableArray<CallbackEffectContract> CallbackEffects,
	bool CallbackClosureComplete,
	RetentionDependencySet RetentionDependencies,
	ThreadAuthorizationRequirements ThreadAuthorization,
	EffectTerminationContract Termination,
	EffectOutcomeCoverage OutcomeCoverage,
	EffectTrustEvidence Trust)
{
	internal bool IsWellFormed => Subject is { IsClosed: true }
		&& !Inputs.IsDefault && Inputs.All(input => input.IsClosed)
		&& !Preconditions.IsDefault && Preconditions.All(precondition => precondition.IsClosed)
		&& EntryTransfers is { IsClosed: true }
		&& MayEffects is { IsClosed: true }
		&& Outcomes is not null && Outcomes.Count > 0
		&& Outcomes.All(pair => pair.Key is { IsClosed: true } && pair.Value is { IsClosed: true })
		&& !CallbackEffects.IsDefault && CallbackEffects.All(callback => callback.IsClosed)
		&& RetentionDependencies is { IsClosed: true }
		&& ThreadAuthorization is { IsClosed: true }
		&& Termination is { IsClosed: true }
		&& OutcomeCoverage is { } coverage && (coverage.Uncovered.IsDefault || coverage.Uncovered.All(key => key is { IsClosed: true }))
		&& Trust is { IsClosed: true };

	internal EffectSummary WithTrust(EffectTrustEvidence trust)
	{
		return this with { Trust = trust };
	}

	internal static EffectSummary Create(EffectSubject subject, IEnumerable<EffectInput> inputs,
		EffectSet mayEffects, IEnumerable<OutcomeFacts> outcomes, EffectTerminationContract termination,
		EffectOutcomeCoverage coverage, EffectTrustEvidence trust, IEnumerable<EffectPrecondition>? preconditions = null,
		EffectSet? entryTransfers = null, IEnumerable<CallbackEffectContract>? callbackEffects = null,
		bool callbackClosureComplete = true, RetentionDependencySet? retentionDependencies = null,
		ThreadAuthorizationRequirements? threadAuthorization = null)
	{
		var outcomeMap = ImmutableDictionary.CreateBuilder<OutcomeKey, OutcomeFacts>();
		var index = 0;
		foreach (var outcome in outcomes)
		{
			var key = index switch
			{
				0 => OutcomeKey.NormalReturn,
				_ => OutcomeKey.ResultVariant(index.ToString(System.Globalization.CultureInfo.InvariantCulture))
			};
			outcomeMap[key] = outcome;
			index++;
		}

		return CreateWithOutcomes(subject, inputs, preconditions ?? [], entryTransfers ?? EntryTransferDefaults.None,
			mayEffects, outcomeMap.ToImmutable(), callbackEffects ?? [], callbackClosureComplete,
			retentionDependencies ?? RetentionDependencySet.Empty,
			threadAuthorization ?? ThreadAuthorizationRequirements.NotEstablished, termination, coverage, trust);
	}

	internal static EffectSummary CreateWithOutcomes(EffectSubject subject, IEnumerable<EffectInput> inputs,
		IEnumerable<EffectPrecondition> preconditions, EffectSet entryTransfers, EffectSet mayEffects,
		ImmutableDictionary<OutcomeKey, OutcomeFacts> outcomes, IEnumerable<CallbackEffectContract> callbackEffects,
		bool callbackClosureComplete, RetentionDependencySet retentionDependencies,
		ThreadAuthorizationRequirements threadAuthorization, EffectTerminationContract termination,
		EffectOutcomeCoverage coverage, EffectTrustEvidence trust)
	{
		return new EffectSummary(subject, inputs.ToImmutableArray(), preconditions.ToImmutableArray(), entryTransfers,
			mayEffects, outcomes, callbackEffects.ToImmutableArray(), callbackClosureComplete, retentionDependencies,
			threadAuthorization, termination, coverage, trust);
	}
}

internal static class EntryTransferDefaults
{
	internal static EffectSet None { get; } = EffectSet.Empty;
}

/// <summary>
/// Deterministic identity digest and trust sealing helpers. The digest binds
/// summary facts and subject revisions but never substitutes for validation.
/// </summary>
internal static class EffectCanonical
{
	internal static string FactDigest(EffectSummary summary)
	{
		ArgumentNullException.ThrowIfNull(summary);
		var builder = new StringBuilder();
		Append(builder, "subject", summary.Subject?.ImplementationId + "|" + summary.Subject?.Revision + "|" + summary.Subject?.EffectiveSignature);
		foreach (var input in summary.Inputs.OrderBy(input => input.Name, StringComparer.Ordinal))
		{
			Append(builder, "input", input.Name + "|" + input.Root + "|" + input.PassingMode + "|" + input.Capability + "|" + input.TypeId);
		}

		foreach (var precondition in summary.Preconditions.Select(pre => pre.Predicate + "|" + pre.Subjects.CanonicalKey)
			.OrderBy(text => text, StringComparer.Ordinal))
		{
			Append(builder, "precondition", precondition);
		}

		Append(builder, "entry", summary.EntryTransfers.CanonicalKey);
		Append(builder, "may", summary.MayEffects.CanonicalKey);
		foreach (var pair in summary.Outcomes.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal))
		{
			var facts = pair.Value;
			Append(builder, "outcome-key", pair.Key.ToString());
			Append(builder, "outcome-may", facts.AdditionalMayEffects.CanonicalKey);
			foreach (var postcondition in facts.GuaranteedPostconditions.OrderBy(post => post.Fact, StringComparer.Ordinal))
			{
				Append(builder, "postcondition", postcondition.Fact);
			}

			Append(builder, "returns", facts.ReturnValueFacts.ToString() ?? string.Empty);
			foreach (var transfer in facts.OwnerTransfers.Transfers)
			{
				Append(builder, "transfer", transfer.Transfer + "|" + transfer.Owner + "|" + transfer.BorrowedDependency);
			}

			foreach (var retention in facts.RetentionDependencies.Dependencies)
			{
				Append(builder, "retention-outcome", retention.Id + "|" + retention.Origin?.CanonicalKey + "|" + retention.AllowedBoundary);
			}

			foreach (var disposition in facts.DispositionFacts.OrderBy(fact => fact.Owner.ToString(), StringComparer.Ordinal))
			{
				Append(builder, "disposition", disposition.Owner + "|" + disposition.Disposition);
			}

			Append(builder, "failure-edge", facts.ApprovedFailureEdge ?? string.Empty);
			Append(builder, "restore-entry", facts.RestoresEntryTransfer.ToString());
		}

		foreach (var callback in summary.CallbackEffects)
		{
			Append(builder, "callback", (callback.Target?.CanonicalKey ?? "*") + "|" + callback.AccessibleOrigins.CanonicalKey
				+ "|" + callback.Effects.CanonicalKey + "|" + callback.MayBeUnknown + "|" + callback.Retained + "|" + callback.InvokedSynchronously);
		}

		Append(builder, "callback-complete", summary.CallbackClosureComplete.ToString());
		foreach (var dependency in summary.RetentionDependencies.Dependencies)
		{
			Append(builder, "retention", dependency.Id + "|" + dependency.Origin?.CanonicalKey + "|" + dependency.AllowedBoundary);
		}

		Append(builder, "thread", summary.ThreadAuthorization.Outcome.ToString());
		Append(builder, "termination", summary.Termination.Kind + "|" + summary.Termination.AllowsNonReturn + "|" + summary.Termination.AllowsApprovedFailure);
		Append(builder, "coverage", summary.OutcomeCoverage.Kind.ToString());
		return VerifiedPublicationBoundary.Hash(builder.ToString());
	}

	internal static EffectTrustEvidence CreateTrust(EffectSummary summary, EffectTrustAuthority authority, EffectTrustContext context)
	{
		ArgumentNullException.ThrowIfNull(summary);
		ArgumentNullException.ThrowIfNull(context);
		return new EffectTrustEvidence(EffectTrustEvidence.CurrentRecordVersion, summary.Subject, context.ExpectedArtifact,
			context.TargetTriple, context.PointerBytes, context.AbiRevision, EffectTrustEvidence.CurrentSchemaRevision,
			context.SemanticPolicyRevision, authority, FactDigest(summary), context.ExpectedDependencies);
	}

	internal static EffectSummary Seal(EffectSummary summary, EffectTrustAuthority authority, EffectTrustContext context)
	{
		return summary.WithTrust(CreateTrust(summary, authority, context));
	}

	private static void Append(StringBuilder builder, string name, string value)
	{
		VerifiedPublicationBoundary.AppendField(builder, name, value ?? string.Empty);
	}
}
