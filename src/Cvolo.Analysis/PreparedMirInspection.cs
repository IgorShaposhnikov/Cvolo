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
	private MirCallEffects? _effects;
	private readonly Dictionary<HirBody, InspectedMirBody> _bodies = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<MirBody, PreparedMirProof> _proofs = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// The exact target of this preparation, not merely its integer width.
	/// </summary>
	internal TargetContext Target { get; } = context.Target;

	internal MirCallEffects Effects => _effects ??= MirCallEffects.Analyze(context);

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
		var effects = body.LambdaOrigin is not null || body.ForwardingThunk is not null ? null : Effects;
		if (effects is not null && !effects.AppliesTo(body))
			effects = allowPrivateRelease ? effects.ForBackingInferenceCaller(body) : null;

		var result = MirLowerer.Lower(new HirConcreteBody(body), effects, dispositions,
			generated => Lower(generated).Result, MirLocalOwnershipEffectFactsSupplier.Instance, allowPrivateRelease);
		var inspected = new InspectedMirBody(result, dispositions.ToImmutableDictionary());
		_bodies.Add(body, inspected);
		if (result is MirLoweredBody lowered)
		{
			var proof = IssueProof(lowered.Body, effects, inspected.Dispositions);
			_proofs.Add(lowered.Body, new PreparedMirProof(Target, body, lowered.Body, effects, inspected.Dispositions)
			{
				Proof = proof
			});
		}

		return inspected;
	}

	private MirProof IssueProof(MirBody graph, MirCallEffects? effects,
		ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		return MirProof.Issue(graph, Target, effects, dispositions, MirLocalOwnershipEffectFactsSupplier.Instance)
			?? throw new InvalidOperationException("A lowered MIR graph must carry a verified proof receipt.");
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
	internal MirProof? Proof { get; init; }

	internal bool MatchesGraph()
	{
		return Proof is { } proof && ReferenceEquals(Dispositions, proof.Dispositions)
			&& proof.MatchesGraph(Graph, Target, Effects)
			&& ReferenceEquals(Source.Revision, Graph.SourceRevision) && ReferenceEquals(Source.Signature, Graph.Signature)
			&& Graph.BodyInstanceId is { } instance && instance.Source.Equals(Source.BodyInstanceId)
			&& Source.EnvironmentId is not null && Graph.EnvironmentId is { } environment
			&& environment.Source.Equals(Source.EnvironmentId)
			&& Graph.NativeIntegerBits == Target.PointerBytes * 8
			&& (Effects is null || Effects.AppliesTo(Source));
	}
}

internal sealed record InspectedMirBody(MirLoweringResult Result, ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> Dispositions);

internal enum PreparedBodyKind
{
	Source,
	Generated,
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
			if (symbol is null || context.GetMonomorphizationState(symbol) != Specialization)
				return false;
		}

		return Mir is not MirLoweredBody lowered || Hir is HirConcreteBody concrete
			&& ReferenceEquals(lowered.Body.SourceRevision, concrete.Body.Revision);
	}
}
