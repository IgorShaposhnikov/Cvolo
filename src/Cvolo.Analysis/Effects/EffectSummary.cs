using System.Collections.Immutable;
using System.Text;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Kind of implementation identity bound to an effect subject.
/// </summary>
internal enum EffectImplementationKind
{
	/// <summary>
	/// The implementation is a locally verified body.
	/// </summary>
	LocalVerifiedBody,

	/// <summary>
	/// The implementation is an imported compiled artifact.
	/// </summary>
	ImportedArtifact,

	/// <summary>
	/// The implementation is an approved external contract.
	/// </summary>
	ApprovedExternalContract
}

/// <summary>
/// Canonical implementation identity of an effect subject. The identity binds
/// the actual producer artifact/slice/symbol or verified local body revision
/// and never treats a digest as semantic truth or authorization.
/// </summary>
internal sealed record EffectImplementationIdentity(
	EffectImplementationKind Kind,
	string EffectiveCallableIdentity,
	string ImplementationRevision,
	string ImplementationBinding,
	string ArtifactIdentity,
	string Digest,
	string TargetKey,
	string AbiPlanIdentity)
{
	/// <summary>
	/// Creates an identity for a locally verified body implementation.
	/// </summary>
	/// <param name="callable">
	/// The effective callable identity.
	/// </param>
	/// <param name="bodyRevision">
	/// The verified local body revision.
	/// </param>
	/// <param name="dependencyIdentity">
	/// The implementation binding identity.
	/// </param>
	/// <param name="targetKey">
	/// The target triple and pointer width key.
	/// </param>
	/// <param name="abiPlanIdentity">
	/// The ABI plan identity.
	/// </param>
	/// <returns>
	/// A local verified body implementation identity.
	/// </returns>
	internal static EffectImplementationIdentity LocalVerifiedBody(string callable, string bodyRevision,
		string dependencyIdentity, string targetKey, string abiPlanIdentity)
	{
		return new EffectImplementationIdentity(
			EffectImplementationKind.LocalVerifiedBody,
			callable,
			bodyRevision,
			dependencyIdentity,
			"verified-local-body",
			string.Empty,
			targetKey,
			abiPlanIdentity);
	}

	/// <summary>
	/// Creates an identity for an imported compiled artifact implementation.
	/// </summary>
	/// <param name="callable">
	/// The effective callable identity.
	/// </param>
	/// <param name="implementationRevision">
	/// The imported implementation revision.
	/// </param>
	/// <param name="producerIdentity">
	/// The producer package identity.
	/// </param>
	/// <param name="sliceIdentity">
	/// The producing slice identity.
	/// </param>
	/// <param name="symbolIdentity">
	/// The exported symbol identity within the slice.
	/// </param>
	/// <param name="artifactDigest">
	/// The artifact content digest.
	/// </param>
	/// <param name="targetKey">
	/// The target triple and pointer width key.
	/// </param>
	/// <param name="abiPlanIdentity">
	/// The ABI plan identity.
	/// </param>
	/// <returns>
	/// An imported artifact implementation identity.
	/// </returns>
	internal static EffectImplementationIdentity ImportedArtifact(string callable, string implementationRevision,
		string producerIdentity, string sliceIdentity, string symbolIdentity, string artifactDigest,
		string targetKey, string abiPlanIdentity)
	{
		return new EffectImplementationIdentity(
			EffectImplementationKind.ImportedArtifact,
			callable,
			implementationRevision,
			producerIdentity + "/" + sliceIdentity + "/" + symbolIdentity,
			producerIdentity + "/" + sliceIdentity,
			artifactDigest,
			targetKey,
			abiPlanIdentity);
	}

	/// <summary>
	/// Creates an identity for an approved external contract implementation.
	/// </summary>
	/// <param name="callable">
	/// The effective callable identity.
	/// </param>
	/// <param name="contractIdentity">
	/// The approved external contract identity.
	/// </param>
	/// <param name="revision">
	/// The contract revision.
	/// </param>
	/// <param name="targetKey">
	/// The target triple and pointer width key.
	/// </param>
	/// <param name="abiPlanIdentity">
	/// The ABI plan identity.
	/// </param>
	/// <returns>
	/// An approved external contract implementation identity.
	/// </returns>
	internal static EffectImplementationIdentity ApprovedExternalContract(string callable, string contractIdentity,
		string revision, string targetKey, string abiPlanIdentity)
	{
		return new EffectImplementationIdentity(
			EffectImplementationKind.ApprovedExternalContract,
			callable,
			revision,
			contractIdentity,
			contractIdentity,
			string.Empty,
			targetKey,
			abiPlanIdentity);
	}

	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(Kind))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(EffectiveCallableIdentity))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ImplementationRevision))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ImplementationBinding))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ArtifactIdentity))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(TargetKey))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(AbiPlanIdentity))
			{
				return false;
			}

			if (Kind == EffectImplementationKind.ImportedArtifact)
			{
				var digestClosed = EffectTrustEvidence.IsDigest(Digest) && Digest != new string('0', 64);

				return digestClosed;
			}

			return true;
		}
	}

	internal string CanonicalKey
	{
		get
		{
			return Kind + "|" + EffectiveCallableIdentity + "|" + ImplementationRevision + "|"
				+ ImplementationBinding + "|" + ArtifactIdentity + "|" + Digest + "|" + TargetKey + "|" + AbiPlanIdentity;
		}
	}
}

/// <summary>
/// Actual implementation-bound effect subject. A nominal signature or callable
/// name alone never establishes a subject; optional canonical facts bind the
/// exact implementation, specialization, target, ABI plan, policy, schema and
/// trust authority.
/// </summary>
internal sealed record EffectSubject(string ImplementationId, string Revision, string EffectiveSignature)
{
	internal EffectImplementationIdentity? Implementation { get; init; }
	internal string? SpecializationIdentity { get; init; }
	internal string? TargetKey { get; init; }
	internal string? AbiPlanIdentity { get; init; }
	internal string? SemanticPolicyRevision { get; init; }
	internal int? EffectSchemaRevision { get; init; }
	internal string? TrustAuthorityIdentity { get; init; }

	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(ImplementationId))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(Revision))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(EffectiveSignature))
			{
				return false;
			}

			if (Implementation is { } implementation)
			{
				if (!implementation.IsClosed)
				{
					return false;
				}

				if (!string.Equals(implementation.EffectiveCallableIdentity, ImplementationId, StringComparison.Ordinal))
				{
					return false;
				}

				if (!string.Equals(implementation.ImplementationRevision, Revision, StringComparison.Ordinal))
				{
					return false;
				}

				if (TargetKey is { } target && !string.Equals(target, implementation.TargetKey, StringComparison.Ordinal))
				{
					return false;
				}

				if (AbiPlanIdentity is { } abi && !string.Equals(abi, implementation.AbiPlanIdentity, StringComparison.Ordinal))
				{
					return false;
				}
			}

			if (!OptionalClosed(SpecializationIdentity))
			{
				return false;
			}

			if (!OptionalClosed(TargetKey))
			{
				return false;
			}

			if (!OptionalClosed(AbiPlanIdentity))
			{
				return false;
			}

			if (!OptionalClosed(SemanticPolicyRevision))
			{
				return false;
			}

			if (!OptionalClosed(TrustAuthorityIdentity))
			{
				return false;
			}

			return EffectSchemaRevision is null || EffectSchemaRevision > 0;
		}
	}

	internal string CanonicalKey
	{
		get
		{
			return ImplementationId + "|" + Revision + "|" + EffectiveSignature + "|"
				+ (Implementation?.CanonicalKey ?? "-") + "|" + (SpecializationIdentity ?? "-") + "|"
				+ (TargetKey ?? "-") + "|" + (AbiPlanIdentity ?? "-") + "|"
				+ (SemanticPolicyRevision ?? "-") + "|" + (EffectSchemaRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-")
				+ "|" + (TrustAuthorityIdentity ?? "-");
		}
	}

	/// <summary>
	/// Accepts an optional fact only when it is absent or non-blank.
	/// </summary>
	/// <param name="value">
	/// The optional fact value to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the value is <see langword="null"/> or non-blank.
	/// </returns>
	private static bool OptionalClosed(string? value)
	{
		return value is null || !string.IsNullOrWhiteSpace(value);
	}
}

/// <summary>
/// Artifact identity bound to an effect trust record. Fingerprints identify
/// bytes, not semantic truth; they are checked alongside the authority.
/// </summary>
internal sealed record EffectArtifactIdentity(string PackageId, string Version, string ArchiveFingerprint,
	string BitcodeFingerprint, string TargetTriple, int PointerBytes)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(PackageId))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(Version))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ArchiveFingerprint))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(BitcodeFingerprint))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(TargetTriple))
			{
				return false;
			}

			return PointerBytes > 0;
		}
	}
}

/// <summary>
/// One directed dependency guarantee edge: the consumer guarantee relies on
/// the named implementation/artifact binding and required fact or contract.
/// </summary>
internal sealed record EffectDependencyEdge(string ConsumerGuarantee, string DependencySubject,
	string ExpectedBinding, string RequiredFact)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(ConsumerGuarantee))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(DependencySubject))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ExpectedBinding))
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(RequiredFact);
		}
	}
}

/// <summary>
/// Transitive compiled dependency identity recorded in an effect trust closure.
/// </summary>
internal sealed record EffectDependencyRecord(string PackageId, string Version, string ArchiveFingerprint,
	string BitcodeFingerprint, string TargetTriple, int PointerBytes, string ImplementationRevision, int EffectSchemaRevision)
{
	internal ImmutableArray<EffectDependencyEdge> DependencyEdges { get; init; } = [];

	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(PackageId))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(Version))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ArchiveFingerprint))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(BitcodeFingerprint))
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(TargetTriple))
			{
				return false;
			}

			if (PointerBytes <= 0)
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(ImplementationRevision))
			{
				return false;
			}

			if (EffectSchemaRevision <= 0)
			{
				return false;
			}

			if (DependencyEdges.IsDefault)
			{
				return false;
			}

			return DependencyEdges.All(edge => edge is not null && edge.IsClosed);
		}
	}

	internal string SubjectKey => PackageId + "@" + Version;

	internal string ClosureKey
	{
		get
		{
			var identity = PackageId + "@" + Version + ":" + ArchiveFingerprint + ":" + BitcodeFingerprint
				+ ":" + TargetTriple + "/" + PointerBytes + ":" + ImplementationRevision + ":" + EffectSchemaRevision;

			if (DependencyEdges.IsEmpty)
			{
				return identity;
			}

			var edgeText = string.Join(
				"\n",
				DependencyEdges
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

/// <summary>
/// Authority level that issued an effect trust record.
/// </summary>
internal enum EffectTrustAuthority
{
	/// <summary>
	/// The trust record is unverified and cannot authorize guarantees.
	/// </summary>
	Unverified = 0,

	/// <summary>
	/// The trust record was issued by a locally verified body.
	/// </summary>
	LocalVerifiedBody,

	/// <summary>
	/// The trust record was issued by an approved language boundary.
	/// </summary>
	ApprovedLanguageBoundary,

	/// <summary>
	/// The trust record was issued from verified compiler package metadata.
	/// </summary>
	VerifiedCompilerPackageMetadata,

	/// <summary>
	/// The trust record is an explicit unsafe contract with limited authority.
	/// </summary>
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

	internal bool IsClosed
	{
		get
		{
			if (ExpectedSubject is not { IsClosed: true })
			{
				return false;
			}

			if (ExpectedArtifact is not { IsClosed: true })
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(TargetTriple))
			{
				return false;
			}

			if (PointerBytes <= 0)
			{
				return false;
			}

			if (AbiRevision <= 0)
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SemanticPolicyRevision))
			{
				return false;
			}

			if (ExpectedDependencies is null)
			{
				return false;
			}

			if (!ExpectedDependencies.All(dependency => dependency.IsClosed))
			{
				return false;
			}

			if (ExpectedRootEdges.IsDefault)
			{
				return false;
			}

			return ExpectedRootEdges.All(edge => edge is not null && edge.IsClosed);
		}
	}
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

	internal ImmutableArray<EffectDependencyEdge> RootEdges { get; init; } = [];

	internal bool IsClosed
	{
		get
		{
			if (RecordVersion != CurrentRecordVersion)
			{
				return false;
			}

			if (Subject is not { IsClosed: true })
			{
				return false;
			}

			if (Artifact is not { IsClosed: true })
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(TargetTriple))
			{
				return false;
			}

			if (PointerBytes <= 0)
			{
				return false;
			}

			if (AbiRevision <= 0)
			{
				return false;
			}

			if (EffectSchemaRevision != CurrentSchemaRevision)
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(SemanticPolicyRevision))
			{
				return false;
			}

			if (!Enum.IsDefined(Authority))
			{
				return false;
			}

			if (Authority == EffectTrustAuthority.Unverified)
			{
				return false;
			}

			if (!IsDigest(ProofDigest))
			{
				return false;
			}

			if (ProofDigest == new string('0', 64))
			{
				return false;
			}

			if (Dependencies is null)
			{
				return false;
			}

			if (!Dependencies.All(dependency => dependency.IsClosed))
			{
				return false;
			}

			var hasUniquePackages = Dependencies
				.Select(dependency => dependency.PackageId)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.Count() == Dependencies.Count;
			if (!hasUniquePackages)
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

	internal string DependencyClosureDigest
	{
		get
		{
			var closureKeys = string.Join(
				'\n',
				Dependencies
					.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
					.Select(dependency => dependency.ClosureKey));

			return VerifiedPublicationBoundary.Hash(closureKeys);
		}
	}

	/// <summary>
	/// Checks whether a value is a 64-character lowercase hexadecimal digest.
	/// </summary>
	/// <param name="value">
	/// The candidate digest text.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the value is exactly 64 lowercase hexadecimal characters.
	/// </returns>
	internal static bool IsDigest(string? value)
	{
		if (value is not { Length: 64 })
		{
			return false;
		}

		return value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
	}
}

/// <summary>
/// Receiver/parameter input of a callable summary.
/// </summary>
internal sealed record EffectInput(string Name, RelativeOrigin Root, string PassingMode, CapabilityKind Capability, string TypeId)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Name))
			{
				return false;
			}

			if (Root is not { IsValid: true })
			{
				return false;
			}

			if (string.IsNullOrWhiteSpace(PassingMode))
			{
				return false;
			}

			if (!Enum.IsDefined(Capability))
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(TypeId);
		}
	}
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
	internal bool IsClosed
	{
		get
		{
			if (Target is not null && !Target.IsValid)
			{
				return false;
			}

			if (AccessibleOrigins is not { IsClosed: true })
			{
				return false;
			}

			if (Effects is not { IsClosed: true })
			{
				return false;
			}

			return MayBeUnknown || !Effects.IsEmpty;
		}
	}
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
	internal bool IsWellFormed
	{
		get
		{
			if (Subject is not { IsClosed: true })
			{
				return false;
			}

			if (Inputs.IsDefault)
			{
				return false;
			}

			if (!Inputs.All(input => input.IsClosed))
			{
				return false;
			}

			if (Preconditions.IsDefault)
			{
				return false;
			}

			if (!Preconditions.All(precondition => precondition.IsClosed))
			{
				return false;
			}

			if (EntryTransfers is not { IsClosed: true })
			{
				return false;
			}

			if (MayEffects is not { IsClosed: true })
			{
				return false;
			}

			if (Outcomes is null)
			{
				return false;
			}

			if (Outcomes.Count == 0)
			{
				return false;
			}

			if (!Outcomes.All(pair => pair.Key is { IsClosed: true } && pair.Value is { IsClosed: true }))
			{
				return false;
			}

			if (CallbackEffects.IsDefault)
			{
				return false;
			}

			if (!CallbackEffects.All(callback => callback.IsClosed))
			{
				return false;
			}

			if (RetentionDependencies is not { IsClosed: true })
			{
				return false;
			}

			if (ThreadAuthorization is not { IsClosed: true })
			{
				return false;
			}

			if (Termination is not { IsClosed: true })
			{
				return false;
			}

			if (OutcomeCoverage is not { } coverage)
			{
				return false;
			}

			if (!coverage.Uncovered.IsDefault && !coverage.Uncovered.All(key => key is { IsClosed: true }))
			{
				return false;
			}

			return Trust is { IsClosed: true };
		}
	}

	/// <summary>
	/// Returns a copy of the summary sealed with the supplied trust evidence.
	/// </summary>
	/// <param name="trust">
	/// The trust evidence to attach to the summary.
	/// </param>
	/// <returns>
	/// A summary with the supplied trust evidence replacing its previous trust.
	/// </returns>
	internal EffectSummary WithTrust(EffectTrustEvidence trust)
	{
		return this with { Trust = trust };
	}

	/// <summary>
	/// Creates a summary from ordered outcomes, assigning the first outcome the
	/// normal return key and later outcomes result-variant keys.
	/// </summary>
	/// <param name="subject">
	/// The subject whose effects are summarized.
	/// </param>
	/// <param name="inputs">
	/// The receiver and parameter inputs of the callable.
	/// </param>
	/// <param name="mayEffects">
	/// The common may effects of the summary.
	/// </param>
	/// <param name="outcomes">
	/// The ordered feasible outcome facts; the first entry is the normal return.
	/// </param>
	/// <param name="termination">
	/// The termination contract of the summary.
	/// </param>
	/// <param name="coverage">
	/// The declared outcome coverage.
	/// </param>
	/// <param name="trust">
	/// The trust evidence bound to the summary.
	/// </param>
	/// <param name="preconditions">
	/// Optional entry preconditions; defaults to none.
	/// </param>
	/// <param name="entryTransfers">
	/// Optional entry owner transfers; defaults to none.
	/// </param>
	/// <param name="callbackEffects">
	/// Optional callback effect contracts; defaults to none.
	/// </param>
	/// <param name="callbackClosureComplete">
	/// Whether the callback closure is complete.
	/// </param>
	/// <param name="retentionDependencies">
	/// Optional retention dependencies; defaults to none.
	/// </param>
	/// <param name="threadAuthorization">
	/// Optional thread authorization requirements; defaults to not established.
	/// </param>
	/// <returns>
	/// The constructed effect summary.
	/// </returns>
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

		return CreateWithOutcomes(
			subject,
			inputs,
			preconditions ?? [],
			entryTransfers ?? EntryTransferDefaults.None,
			mayEffects,
			outcomeMap.ToImmutable(),
			callbackEffects ?? [],
			callbackClosureComplete,
			retentionDependencies ?? RetentionDependencySet.Empty,
			threadAuthorization ?? ThreadAuthorizationRequirements.NotEstablished,
			termination,
			coverage,
			trust);
	}

	/// <summary>
	/// Creates a summary from an already indexed outcome map and materialized inputs.
	/// </summary>
	/// <param name="subject">
	/// The subject whose effects are summarized.
	/// </param>
	/// <param name="inputs">
	/// The receiver and parameter inputs of the callable.
	/// </param>
	/// <param name="preconditions">
	/// The entry preconditions of the summary.
	/// </param>
	/// <param name="entryTransfers">
	/// The entry owner transfers of the summary.
	/// </param>
	/// <param name="mayEffects">
	/// The common may effects of the summary.
	/// </param>
	/// <param name="outcomes">
	/// The outcome facts indexed by their outcome keys.
	/// </param>
	/// <param name="callbackEffects">
	/// The callback effect contracts of the summary.
	/// </param>
	/// <param name="callbackClosureComplete">
	/// Whether the callback closure is complete.
	/// </param>
	/// <param name="retentionDependencies">
	/// The retention dependencies of the summary.
	/// </param>
	/// <param name="threadAuthorization">
	/// The thread authorization requirements of the summary.
	/// </param>
	/// <param name="termination">
	/// The termination contract of the summary.
	/// </param>
	/// <param name="coverage">
	/// The declared outcome coverage.
	/// </param>
	/// <param name="trust">
	/// The trust evidence bound to the summary.
	/// </param>
	/// <returns>
	/// The constructed effect summary.
	/// </returns>
	internal static EffectSummary CreateWithOutcomes(EffectSubject subject, IEnumerable<EffectInput> inputs,
		IEnumerable<EffectPrecondition> preconditions, EffectSet entryTransfers, EffectSet mayEffects,
		ImmutableDictionary<OutcomeKey, OutcomeFacts> outcomes, IEnumerable<CallbackEffectContract> callbackEffects,
		bool callbackClosureComplete, RetentionDependencySet retentionDependencies,
		ThreadAuthorizationRequirements threadAuthorization, EffectTerminationContract termination,
		EffectOutcomeCoverage coverage, EffectTrustEvidence trust)
	{
		return new EffectSummary(
			subject,
			inputs.ToImmutableArray(),
			preconditions.ToImmutableArray(),
			entryTransfers,
			mayEffects,
			outcomes,
			callbackEffects.ToImmutableArray(),
			callbackClosureComplete,
			retentionDependencies,
			threadAuthorization,
			termination,
			coverage,
			trust);
	}
}

/// <summary>
/// Default entry-transfer facts used when a summary declares none.
/// </summary>
internal static class EntryTransferDefaults
{
	internal static EffectSet None { get; } = EffectSet.Empty;
}

/// <summary>
/// Deterministic identity digest and trust sealing operations. The digest binds
/// summary facts and subject revisions but never substitutes for validation.
/// </summary>
internal static class EffectCanonical
{
	/// <summary>
	/// Computes the deterministic fact digest binding all summary facts and subject facts.
	/// </summary>
	/// <param name="summary">
	/// The summary whose facts are hashed; read but not mutated.
	/// </param>
	/// <returns>
	/// The lowercase hexadecimal fact digest.
	/// </returns>
	internal static string FactDigest(EffectSummary summary)
	{
		ArgumentNullException.ThrowIfNull(summary);
		var builder = new StringBuilder();
		Append(builder, "subject", summary.Subject?.CanonicalKey ?? string.Empty);

		foreach (var input in summary.Inputs.OrderBy(input => input.Name, StringComparer.Ordinal))
		{
			Append(builder, "input", input.Name + "|" + input.Root + "|" + input.PassingMode + "|" + input.Capability + "|" + input.TypeId);
		}

		foreach (var precondition in summary.Preconditions
			.Select(pre => pre.Predicate + "|" + pre.Subjects.CanonicalKey)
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

	/// <summary>
	/// Creates trust evidence sealed with the fact digest of the supplied summary.
	/// </summary>
	/// <param name="summary">
	/// The summary whose facts are bound by the trust evidence.
	/// </param>
	/// <param name="authority">
	/// The trust authority to record.
	/// </param>
	/// <param name="context">
	/// The expected artifact, target, policy and dependency context.
	/// </param>
	/// <returns>
	/// Trust evidence carrying the computed fact digest and expected root edges.
	/// </returns>
	internal static EffectTrustEvidence CreateTrust(EffectSummary summary, EffectTrustAuthority authority, EffectTrustContext context)
	{
		ArgumentNullException.ThrowIfNull(summary);
		ArgumentNullException.ThrowIfNull(context);

		return new EffectTrustEvidence(
			EffectTrustEvidence.CurrentRecordVersion,
			summary.Subject,
			context.ExpectedArtifact,
			context.TargetTriple,
			context.PointerBytes,
			context.AbiRevision,
			EffectTrustEvidence.CurrentSchemaRevision,
			context.SemanticPolicyRevision,
			authority,
			FactDigest(summary),
			context.ExpectedDependencies)
		{
			RootEdges = context.ExpectedRootEdges,
		};
	}

	/// <summary>
	/// Formats the sorted root guarantee edges into one canonical text block.
	/// </summary>
	/// <param name="trust">
	/// The trust evidence whose root edges are formatted; may be missing or empty.
	/// </param>
	/// <returns>
	/// The canonical newline-separated root edge text, or an empty string when absent.
	/// </returns>
	internal static string RootEdgeCanonical(EffectTrustEvidence? trust)
	{
		if (trust is null || trust.RootEdges.IsDefaultOrEmpty)
		{
			return string.Empty;
		}

		return string.Join(
			"\n",
			trust.RootEdges
				.OrderBy(edge => edge.ConsumerGuarantee, StringComparer.Ordinal)
				.ThenBy(edge => edge.DependencySubject, StringComparer.Ordinal)
				.ThenBy(edge => edge.ExpectedBinding, StringComparer.Ordinal)
				.ThenBy(edge => edge.RequiredFact, StringComparer.Ordinal)
				.Select(edge => edge.ConsumerGuarantee + "|" + edge.DependencySubject + "|" + edge.ExpectedBinding + "|" + edge.RequiredFact));
	}

	/// <summary>
	/// Seals a summary with newly created trust evidence.
	/// </summary>
	/// <param name="summary">
	/// The summary to seal.
	/// </param>
	/// <param name="authority">
	/// The trust authority to record.
	/// </param>
	/// <param name="context">
	/// The expected artifact, target, policy and dependency context.
	/// </param>
	/// <returns>
	/// A summary whose trust is replaced by fresh trust evidence.
	/// </returns>
	internal static EffectSummary Seal(EffectSummary summary, EffectTrustAuthority authority, EffectTrustContext context)
	{
		return summary.WithTrust(CreateTrust(summary, authority, context));
	}

	/// <summary>
	/// Appends one named field to the canonical digest builder.
	/// </summary>
	/// <param name="builder">
	/// The digest builder receiving the field.
	/// </param>
	/// <param name="name">
	/// The field name used as the canonical label.
	/// </param>
	/// <param name="value">
	/// The field value; missing values are encoded as empty text.
	/// </param>
	private static void Append(StringBuilder builder, string name, string value)
	{
		VerifiedPublicationBoundary.AppendField(builder, name, value ?? string.Empty);
	}
}
