using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

/// <summary>
/// One preparation-local strict lowering per exact frozen HIR object.
/// The source adapter and inventory consume the same final graph
/// and reservation receipts. Provisional release queries stay separate.
/// </summary>
internal sealed class PreparedMirInspection(BindingContext context)
{
	/// <summary>
	/// Lazily computed call-effect facts shared across inspections.
	/// </summary>
	private MirCallEffects? _effects;

	/// <summary>
	/// Inspected lowering results keyed by exact frozen HIR body identity.
	/// </summary>
	private readonly Dictionary<HirBody, InspectedMirBody> _bodies = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Verified proof receipts keyed by exact issued MIR graph identity.
	/// </summary>
	private readonly Dictionary<MirBody, PreparedMirProof> _proofs = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// The exact target of this preparation, not merely its integer width.
	/// </summary>
	internal TargetContext Target { get; } = context.Target;

	/// <summary>
	/// The lazily computed call-effect facts shared by this preparation.
	/// </summary>
	internal MirCallEffects Effects
	{
		get => _effects ??= MirCallEffects.Analyze(context);
	}

	/// <summary>
	/// Preserves both verified and unavailable outcomes. No graph is
	/// manufactured for an unsupported body or failed final verifier.
	/// </summary>
	internal InspectedMirBody Lower(HirBody body, bool allowPrivateRelease = false)
	{
		if (_bodies.TryGetValue(body, out var existing))
			return existing;

		var dispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		// Embedded generated callables have always been verified without
		// inferred caller effects. Share their result without broadening
		// that proof boundary or borrowing the parent's evidence.
		MirCallEffects? effects = null;

		if (body.LambdaOrigin is null && body.ForwardingThunk is null)
		{
			effects = Effects;
		}

		if (effects is not null)
		{
			if (!effects.AppliesTo(body))
			{
				effects = allowPrivateRelease ? effects.ForBackingInferenceCaller(body) : null;
			}
		}

		var loweringResult = MirLowerer.Lower(
			new HirConcreteBody(body),
			effects,
			dispositions,
			generated => Lower(generated).Result,
			MirLocalOwnershipEffectFactsSupplier.Instance,
			allowPrivateRelease);
		var inspectedBody = new InspectedMirBody(loweringResult, dispositions.ToImmutableDictionary());
		_bodies.Add(body, inspectedBody);

		if (loweringResult is MirLoweredBody lowered)
		{
			var proof = IssueProof(lowered.Body, effects, inspectedBody.Dispositions);
			var preparedProof = new PreparedMirProof(Target, body, lowered.Body, effects, inspectedBody.Dispositions)
			{
				Proof = proof
			};
			_proofs.Add(lowered.Body, preparedProof);
		}

		return inspectedBody;
	}

	/// <summary>
	/// Issues the verifier receipt for one lowered graph and rejects a
	/// successful lowering that produced no proof.
	/// </summary>
	private MirProof IssueProof(MirBody graph, MirCallEffects? effects,
		ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		var proof = MirProof.Issue(
			graph,
			Target,
			effects,
			dispositions,
			MirLocalOwnershipEffectFactsSupplier.Instance);
		if (proof is null)
			throw new InvalidOperationException("A lowered MIR graph must carry a verified proof receipt.");

		return proof;
	}

	/// <summary>
	/// Reads an already inspected graph without making a new executable
	/// demand or lowering a different revision during coverage checks.
	/// </summary>
	internal MirBody? FindCheckedGraph(HirBody body)
	{
		return (_bodies.GetValueOrDefault(body)?.Result as MirLoweredBody)?.Body;
	}

	/// <summary>
	/// Only the exact graph returned by the strict producer in this
	/// preparation has a source receipt. Record copies and equal
	/// revision labels cannot manufacture one.
	/// </summary>
	internal HirBody? FindCheckedSource(MirBody graph)
	{
		return FindCheckedProof(graph)?.Source;
	}

	/// <summary>
	/// Reads the exact final graph, effect environment and independently
	/// verified backing dispositions from this preparation. No provisional
	/// release query can publish a receipt here.
	/// </summary>
	internal PreparedMirProof? FindCheckedProof(MirBody graph)
	{
		return _proofs.GetValueOrDefault(graph);
	}
}

/// <summary>
/// The final strict producer's evidence for one immutable graph. An
/// effect environment is retained only when actually supplied to the
/// verifier; this does not claim every guarantee in it was consumed.
/// The issuer's exact reference lookup remains authoritative.
/// </summary>
internal sealed record PreparedMirProof(TargetContext Target, HirBody Source, MirBody Graph, MirCallEffects? Effects,
	ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> Dispositions)
{
	/// <summary>
	/// The issued verifier receipt that anchors this proof to its producer.
	/// </summary>
	internal MirProof? Proof { get; init; }

	/// <summary>
	/// Checks that the proof receipt still matches the exact target, source
	/// publication, graph identity, effect environment, and backing dispositions.
	/// </summary>
	internal bool MatchesGraph()
	{
		if (Proof is not { } proof)
			return false;

		if (!ReferenceEquals(Dispositions, proof.Dispositions))
			return false;

		if (!proof.MatchesGraph(Graph, Target, Effects))
			return false;

		if (!ReferenceEquals(Source.Revision, Graph.SourceRevision))
			return false;

		if (!ReferenceEquals(Source.Signature, Graph.Signature))
			return false;

		if (Graph.BodyInstanceId is not { } instance)
			return false;

		if (!instance.Source.Equals(Source.BodyInstanceId))
			return false;

		if (Source.EnvironmentId is null)
			return false;

		if (Graph.EnvironmentId is not { } environment)
			return false;

		if (!environment.Source.Equals(Source.EnvironmentId))
			return false;

		if (Graph.NativeIntegerBits != Target.PointerBytes * 8)
			return false;

		if (Effects is null)
			return true;

		return Effects.AppliesTo(Source);
	}
}

/// <summary>
/// Result of one strict MIR inspection together with the backing dispositions
/// verified for its exit sites.
/// </summary>
internal sealed record InspectedMirBody(MirLoweringResult Result, ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> Dispositions);

/// <summary>
/// Classification of a declaration selected for body preparation.
/// </summary>
internal enum PreparedBodyKind
{
	/// <summary>
	/// A declaration written directly in source.
	/// </summary>
	Source,

	/// <summary>
	/// A declaration generated by monomorphization or constructor lowering.
	/// </summary>
	Generated,

	/// <summary>
	/// An embedded lambda body prepared separately from its parent function.
	/// </summary>
	Lambda
}

/// <summary>
/// A declaration-level migration observation, not an executable
/// capability. Selected bodies can be missing HIR or fail strict MIR;
/// excluded bodies never receive an inferred executable status.
/// </summary>
internal sealed record PreparedBodyEntry(SyntaxNode Declaration, PreparedBodyKind Kind, CompilationUnitSyntax? SourceUnit,
	CompilationUnitSyntax? ExecutionUnit, MonomorphizationState? Specialization, bool Selected, HirBodyResult? Hir, MirLoweringResult? Mir)
{
	/// <summary>
	/// Checks exact frozen body identity and specialization state rather
	/// than accepting an equal signature or replacement revision.
	/// </summary>
	internal bool MatchesCurrentPublication(BindingContext context)
	{
		var current = context.GetHirBodyResult(Declaration);
		var same = (Hir, current) switch
		{
			(HirConcreteBody original, HirConcreteBody replacement) => ReferenceEquals(original.Body, replacement.Body),
			(HirUnavailableBody original, HirUnavailableBody replacement) => ReferenceEquals(original, replacement),
			(null, null) => true,
			_ => false
		};
		if (!same)
			return false;

		if (Kind == PreparedBodyKind.Generated)
		{
			var symbol = context.FindGeneratedFunctionSymbol(Declaration);
			if (symbol is null)
				return false;

			if (context.GetMonomorphizationState(symbol) != Specialization)
				return false;
		}

		if (Mir is not MirLoweredBody lowered)
			return true;

		if (Hir is not HirConcreteBody concrete)
			return false;

		return ReferenceEquals(lowered.Body.SourceRevision, concrete.Body.Revision);
	}
}
