using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

internal static class EffectTestFixture
{
	internal const string TargetTriple = "x86_64-unknown-linux-gnu";
	internal const int PointerBytes = 8;
	internal const int AbiRevision = 2;
	internal const string PolicyRevision = "effect.policy.v1";
	internal const string DigestA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
	internal const string DigestB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

	internal static EffectSubject Subject(string implementation = "TestLibrary.Callable", string revision = "revision-1",
		string signature = "int(int)")
	{
		return new EffectSubject(implementation, revision, signature);
	}

	internal static EffectArtifactIdentity Artifact(string packageId = "TestLibrary", string version = "1.0.0",
		string archive = DigestA, string bitcode = DigestB)
	{
		return new EffectArtifactIdentity(packageId, version, archive, bitcode, TargetTriple, PointerBytes);
	}

	internal static EffectDependencyRecord Dependency(string packageId = "Dependency", string version = "1.0.0",
		string implementationRevision = "dep-revision-1")
	{
		return new EffectDependencyRecord(packageId, version, DigestA, DigestB, TargetTriple, PointerBytes,
			implementationRevision, EffectTrustEvidence.CurrentSchemaRevision);
	}

	internal static EffectTrustContext Context(EffectSubject? subject = null, EffectArtifactIdentity? artifact = null,
		ImmutableList<EffectDependencyRecord>? dependencies = null)
	{
		return new EffectTrustContext(subject ?? Subject(), artifact ?? Artifact(), TargetTriple, PointerBytes,
			AbiRevision, PolicyRevision, dependencies ?? ImmutableList<EffectDependencyRecord>.Empty);
	}

	internal static OriginPath Parameter(int ordinal, string name = "parameter")
	{
		return OriginPath.Parameter(ordinal, name);
	}

	internal static Postcondition PostconditionFact(string fact, OriginPath subject, params DependencyIdentity[] dependencies)
	{
		return new Postcondition(fact, OriginSet.Of(subject), dependencies.Length == 0
			? DependencySet.Empty : DependencySet.Of(dependencies));
	}

	internal static OutcomeFacts Facts(EffectSet? additional = null, IEnumerable<Postcondition>? postconditions = null,
		ReturnValueFacts? returnValue = null, IEnumerable<OwnerTransfer>? transfers = null,
		IEnumerable<RetentionDependency>? retention = null, IEnumerable<DispositionFact>? dispositions = null,
		string? failureEdge = null, bool restoresEntry = false)
	{
		return new OutcomeFacts(additional ?? EffectSet.Empty,
			postconditions?.ToImmutableArray() ?? [],
			returnValue ?? NoValue.Instance,
			transfers is null ? OwnerTransferSet.Empty : OwnerTransferSet.From(transfers),
			retention is null ? RetentionDependencySet.Empty : RetentionDependencySet.From(retention),
			dispositions?.ToImmutableArray() ?? [],
			failureEdge,
			restoresEntry);
	}

	internal static EffectSummary Summary(
		IEnumerable<KeyValuePair<OutcomeKey, OutcomeFacts>> outcomes,
		EffectTrustContext? context = null,
		EffectSet? mayEffects = null,
		EffectSet? entryTransfers = null,
		IEnumerable<EffectPrecondition>? preconditions = null,
		IEnumerable<CallbackEffectContract>? callbacks = null,
		IEnumerable<RetentionDependency>? retention = null,
		bool callbackComplete = true,
		EffectOutcomeCoverage? coverage = null,
		EffectTerminationContract? termination = null,
		ThreadAuthorizationRequirements? threadAuthorization = null,
		EffectTrustAuthority authority = EffectTrustAuthority.LocalVerifiedBody,
		IEnumerable<EffectInput>? inputs = null)
	{
		context ??= Context();
		var outcomeMap = outcomes.ToImmutableDictionary(pair => pair.Key, pair => pair.Value);
		var trust = new EffectTrustEvidence(EffectTrustEvidence.CurrentRecordVersion, context.ExpectedSubject,
			context.ExpectedArtifact, context.TargetTriple, context.PointerBytes, context.AbiRevision,
			EffectTrustEvidence.CurrentSchemaRevision, context.SemanticPolicyRevision, authority, new string('0', 64),
			context.ExpectedDependencies);
		var draft = new EffectSummary(context.ExpectedSubject, inputs?.ToImmutableArray() ?? [],
			preconditions?.ToImmutableArray() ?? [], entryTransfers ?? EffectSet.Empty, mayEffects ?? EffectSet.Empty,
			outcomeMap, callbacks?.ToImmutableArray() ?? [], callbackComplete,
			retention is null ? RetentionDependencySet.Empty : RetentionDependencySet.From(retention),
			threadAuthorization ?? ThreadAuthorizationRequirements.NotEstablished,
			termination ?? new EffectTerminationContract(TerminationKind.Returns, false, false),
			coverage ?? EffectOutcomeCoverage.Complete, trust);
		return EffectCanonical.Seal(draft, authority, context);
	}

	internal static EffectTrustAuthority AuthorityOf(EffectSummary summary)
	{
		return summary.Trust.Authority;
	}

	internal static CompositeResult Composite(ProjectionCoverage coverage = ProjectionCoverage.Complete,
		bool unknownRegion = false, IEnumerable<TransferIdentity>? owned = null,
		IEnumerable<RetentionIdentity>? borrowed = null)
	{
		return new CompositeResult(TypeSymbol.Int.Identity, ["Some", "None"],
			[new CompositeProjection("Payload", coverage, owned?.ToImmutableList() ?? [],
				borrowed?.ToImmutableList() ?? [])],
			unknownRegion ? ["UnknownRegion"] : []);
	}
}
