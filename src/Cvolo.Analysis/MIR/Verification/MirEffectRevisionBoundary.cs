using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Syntax.Rewriters;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Supplies final ownership and effect revision facts bound to one exact
/// verified graph revision. The final proof consumes a supplied receipt and
/// never re-derives ownership or cleanup decisions from source syntax.
/// </summary>
internal interface IMirOwnershipEffectFactsSupplier
{
	/// <summary>
	/// Stable identity of the authority that supplied the revision receipt.
	/// </summary>
	string Authority { get; }
	/// <summary>
	/// Attempts to supply an exact ownership/effect receipt for the graph.
	/// </summary>
	bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt);

	/// <summary>
	/// Attempts to supply an exact receipt bound to the final target triple
	/// and pointer width. Suppliers that do not bind target facts refuse.
	/// </summary>
	bool TrySupply(MirBody graph, MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		_ = target;
		receipt = default!;
		return false;
	}
}

/// <summary>
/// Revision-bound ownership/effect fact record supplied alongside a receipt.
/// It binds the exact graph revision, body instance, cleanup receipt, policy
/// and dependency versions rather than bare booleans or digest strings.
/// </summary>
internal sealed class MirEffectFactBinding : IEquatable<MirEffectFactBinding>
{
	internal MirEffectFactBinding(MirBodyInstanceId bodyInstance, MirGraphRevision revision,
		MirCleanupReceipt cleanupReceipt, HirBodyRevision sourceRevision, MirOwnershipFlowFacts ownershipFlowRecord,
		string policyRevision, string dependencyRevision, string effectSubject, string factDigest)
	{
		BodyInstance = bodyInstance;
		Revision = revision;
		CleanupReceipt = cleanupReceipt;
		SourceRevision = sourceRevision;
		OwnershipFlowRecord = ownershipFlowRecord;
		PolicyRevision = policyRevision;
		DependencyRevision = dependencyRevision;
		EffectSubject = effectSubject;
		FactDigest = factDigest;
	}

	internal MirBodyInstanceId BodyInstance { get; }
	internal MirGraphRevision Revision { get; }
	internal MirCleanupReceipt CleanupReceipt { get; }
	internal HirBodyRevision SourceRevision { get; }
	internal MirOwnershipFlowFacts OwnershipFlowRecord { get; }
	internal string PolicyRevision { get; }
	internal string DependencyRevision { get; }
	internal string EffectSubject { get; }
	internal string FactDigest { get; }

	internal static string CurrentPolicyRevision => MirOwnershipFlowFacts.SemanticPolicyRevision;

	internal bool HasEffectEvidence => EffectTrustEvidence.IsDigest(FactDigest);

	public bool Equals(MirEffectFactBinding? other)
	{
		return other is not null && Equals(BodyInstance, other.BodyInstance)
			&& ReferenceEquals(Revision, other.Revision)
			&& ReferenceEquals(CleanupReceipt, other.CleanupReceipt)
			&& ReferenceEquals(SourceRevision, other.SourceRevision)
			&& string.Equals(PolicyRevision, other.PolicyRevision, StringComparison.Ordinal)
			&& string.Equals(DependencyRevision, other.DependencyRevision, StringComparison.Ordinal)
			&& string.Equals(EffectSubject, other.EffectSubject, StringComparison.Ordinal)
			&& string.Equals(FactDigest, other.FactDigest, StringComparison.Ordinal);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as MirEffectFactBinding);
	}

	public override int GetHashCode()
	{
		return HashCode.Combine(BodyInstance, Revision, CleanupReceipt, SourceRevision, PolicyRevision, DependencyRevision,
			EffectSubject, FactDigest);
	}

	internal static MirEffectFactBinding? Capture(MirBody graph, MirCallEffects? effects, MirOwnershipFlowFacts flow)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| !Equals(flow.Instance, instance) || !ReferenceEquals(flow.Revision, graph.Revision)
			|| !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision) || !Equals(cleanup.ElaboratedInstance, instance))
			return null;

		var dependencies = string.Join(";", flow.DependencyVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => pair.Key + "=" + pair.Value));
		var subject = graph.Signature.Callable.ToDebugString();
		var digest = VerifiedPublicationBoundary.Hash(subject + "|" + graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture)
			+ "|" + instance.ToString() + "|" + CurrentPolicyRevision + "|" + dependencies + "|" + (effects is null ? "no-call-evidence" : "call-evidence"));
		return new MirEffectFactBinding(instance, graph.Revision, cleanup, graph.SourceRevision, flow,
			CurrentPolicyRevision, dependencies, subject, digest);
	}

	internal bool Matches(MirBody graph)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| !Equals(instance, BodyInstance) || !ReferenceEquals(graph.Revision, Revision)
			|| !ReferenceEquals(cleanup, CleanupReceipt)
			|| !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			|| !Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			|| !ReferenceEquals(graph.SourceRevision, SourceRevision)
			|| !string.Equals(PolicyRevision, CurrentPolicyRevision, StringComparison.Ordinal)
			|| !string.Equals(EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal)
			|| !EffectTrustEvidence.IsDigest(FactDigest)
			|| !OwnershipFlowRecord.Matches(graph, PolicyRevision))
			return false;

		var dependencies = string.Join(";", OwnershipFlowRecord.DependencyVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => pair.Key + "=" + pair.Value));
		return string.Equals(DependencyRevision, dependencies, StringComparison.Ordinal);
	}
}

/// <summary>
/// Revision-scoped ownership and effect facts for one elaborated graph.
/// A receipt is valid only while all graph, body-instance, cleanup and
/// supplied fact-record identities still equal the values it was issued for.
/// </summary>
internal sealed record MirEffectRevisionReceipt(
	MirBodyInstanceId BodyInstance,
	MirGraphRevision Revision,
	MirCleanupReceipt CleanupReceipt,
	string Authority,
	MirEffectFactBinding Binding,
	int SchemaRevision = EffectTrustEvidence.CurrentSchemaRevision,
	MirFinalFactClosure? FinalFacts = null)
{
	internal bool OwnershipFacts => Binding is { OwnershipFlowRecord: not null };

	internal bool EffectFacts => Binding is { OwnershipFlowRecord: not null, HasEffectEvidence: true };

	internal bool HasFinalFactClosure => FinalFacts is not null && EffectTrustEvidence.IsDigest(FinalFacts.ClosureDigest);

	/// <summary>
	/// Compatibility shape for callers that only compare graph/revision
	/// identity. It never carries a real fact record and cannot match a graph.
	/// </summary>
	internal MirEffectRevisionReceipt(MirBodyInstanceId bodyInstance, MirGraphRevision revision, MirCleanupReceipt cleanup,
		string authority, bool ownershipFacts, bool effectFacts)
		: this(bodyInstance, revision, cleanup, authority, null!, EffectTrustEvidence.CurrentSchemaRevision)
	{
		_ = ownershipFacts;
		_ = effectFacts;
	}

	/// <summary>
	/// Checks exact graph, revision, body-instance, cleanup and fact-record identity.
	/// </summary>
	internal bool Matches(MirBody graph)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| graph.GraphState != MirGraphState.Verified || string.IsNullOrWhiteSpace(Authority)
			|| !OwnershipFacts || !EffectFacts || SchemaRevision != EffectTrustEvidence.CurrentSchemaRevision
			|| Binding is null || FinalFacts is not { } closure || graph.CleanupFacts is not { } cleanupFacts)
		{
			return false;
		}

		var closureDigestValid = MirFinalFactClosure.DeterministicDigest(closure) == closure.ClosureDigest;
		var closureMatches = ReferenceEquals(closure.Revision, graph.Revision) && Equals(closure.Instance, instance)
			&& string.Equals(closure.PolicyRevision, MirFinalFactProducer.FinalPolicyRevision, StringComparison.Ordinal)
			&& string.Equals(closure.EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal)
			&& closure.PointerBytes * 8 == graph.NativeIntegerBits
			&& closure.CleanupFacts.Matches(graph)
			&& ReferenceEquals(closure.CleanupFacts.Revision, graph.Revision)
			&& Equals(closure.CleanupFacts, cleanupFacts)
			&& closure.AllocationBinding is { } allocationBinding && allocationBinding.Matches(graph)
			&& closure.Facts.Length > 0
			&& closure.Facts.All(fact => fact.IsFor(graph, MirFinalFactProducer.FinalPolicyRevision))
			&& closure.FeasibleOutcomes.Length > 0
			&& closure.FeasibleOutcomes.All(IsKnownOutcome)
			&& closure.ObligationDispositions.Count == cleanupFacts.Owners.Count;
		return Equals(BodyInstance, instance)
			&& ReferenceEquals(Revision, graph.Revision)
			&& ReferenceEquals(CleanupReceipt, cleanup)
			&& ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			&& Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			&& Binding.Matches(graph) && closureDigestValid && closureMatches;
	}

	private static bool IsKnownOutcome(string outcome)
	{
		return outcome is "NormalReturn" or "ResultVariant" or "ApprovedFailure" or "NonReturn";
	}
}

/// <summary>
/// Adapter that exposes the current local MIR ownership and effect analysis
/// through the final receipt seam. It remains an explicit supplier rather
/// than an implicit fallback inside the verifier or emitter.
/// </summary>
internal sealed class MirLocalOwnershipEffectFactsSupplier : IMirOwnershipEffectFactsSupplier
{
	internal static MirLocalOwnershipEffectFactsSupplier Instance { get; } = new();

	private MirLocalOwnershipEffectFactsSupplier()
	{
	}

	public string Authority => "local-mir-ownership-effect-analysis";

	public bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
	{
		var target = Layout.TargetContext.CreateLayoutProbe("host", Math.Max(1, graph.NativeIntegerBits / 8), null);
		return TrySupplyCore(graph, effects, target, out receipt);
	}

	public bool TrySupply(MirBody graph, MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		return TrySupplyCore(graph, effects, target, out receipt);
	}

	private bool TrySupplyCore(MirBody graph, MirCallEffects? effects, Layout.TargetContext target,
		out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| graph.GraphState != MirGraphState.Verified || graph.CleanupFacts is not { } cleanupFacts
			|| !MirCleanupPlanner.Validate(graph, cleanupFacts, out _))
		{
			return false;
		}

		if (!MirStructuralVerifier.IsStructurallyValid(graph)
			|| !MirSemanticVerifier.IsValid(graph, effects)
			|| MirOwnershipFlowFacts.Capture(graph, effects) is not { } flow
			|| MirFinalFactProducer.Capture(graph, target, effects, flow) is not { } closure
			|| MirEffectFactBinding.Capture(graph, effects, flow) is not { } binding
			|| !closure.MatchesRevision(graph, target))
		{
			return false;
		}

		var candidate = new MirEffectRevisionReceipt(instance, graph.Revision, cleanup, Authority, binding,
			FinalFacts: closure);
		if (!MirEffectRevisionBoundary.MatchesCleanupContract(graph, effects, candidate))
		{
			return false;
		}

		receipt = candidate;
		return true;
	}
}

/// <summary>
/// Boundary helpers that require a supplied receipt and confirm that the
/// cleanup plan consumed by consumers is the exact elaborated contract.
/// </summary>
internal static class MirEffectRevisionBoundary
{
	/// <summary>
	/// Obtains a matching receipt from an explicit supplier only. A missing,
	/// rejecting or stale supplier never produces final proof evidence.
	/// </summary>
	internal static bool TrySupplyReceipt(IMirOwnershipEffectFactsSupplier? supplier, MirBody graph,
		MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (supplier is null)
		{
			return false;
		}

		if (!supplier.TrySupply(graph, effects, out var supplied) || supplied is null || !supplied.Matches(graph))
		{
			return false;
		}

		receipt = supplied;
		return true;
	}

	/// <summary>
	/// Obtains a matching receipt for the exact target and ABI width.
	/// </summary>
	internal static bool TrySupplyReceipt(IMirOwnershipEffectFactsSupplier? supplier, MirBody graph,
		MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (supplier is null || !supplier.TrySupply(graph, effects, target, out var supplied)
			|| supplied is null || !supplied.Matches(graph) || supplied.FinalFacts is not { } closure
			|| !closure.MatchesRevision(graph, target)
			|| MirFinalFactProducer.Capture(graph, target, effects) is not { } fresh
			|| !fresh.Equals(closure))
			return false;

		receipt = supplied;
		return true;
	}

	/// <summary>
	/// Confirms that the supplied receipt, canonical drop recipes and
	/// elaborated cleanup operations all belong to the same graph revision.
	/// </summary>
	internal static bool MatchesCleanupContract(MirBody graph, MirCallEffects? effects,
		MirEffectRevisionReceipt receipt)
	{
		return receipt.Matches(graph)
			&& graph.CleanupFacts is { } cleanupFacts
			&& MirCleanupPlanner.Validate(graph, cleanupFacts, out _)
			&& MirDropRecipes.Matches(graph, effects)
			&& new MirCleanupElaboration(graph, effects).IsValid();
	}
}

/// <summary>
/// Materializes the post-binding presentation syntax from already selected
/// typed plans while preserving the source identities used by cleanup plans.
/// </summary>
internal static class ExecutableSyntaxProjection
{
	/// <summary>
	/// Rebuilds executable declaration containers, lowers selected try
	/// presentation, indexed foreach loops and lexical defer splices.
	/// </summary>
	internal static List<CompilationUnitSyntax> Lower(
		IReadOnlyList<CompilationUnitSyntax> units,
		BindingContext context,
		ISet<CompilationUnitSyntax>? trackedUnits)
	{
		var lowered = new List<CompilationUnitSyntax>(units.Count);
		foreach (var unit in units)
		{
			if (context.ExternalPackageUnits.Contains(unit))
			{
				lowered.Add(unit);
				continue;
			}

			var presentation = new ForeachLoweringRewriter(
				registerSynthesizedBinary: binary => context.RegisterSynthesizedBinary(binary),
				getExecutableTry: context.GetExecutableTry,
				getExecutableCatchStatements: context.GetExecutableCatchStatements,
				transferCallableBinding: context.TransferLoweredCallableBinding,
				transferConstructorBinding: context.TransferLoweredConstructorBinding,
				recordExecutionDeclaration: context.RecordExecutionDeclaration);
			var intermediate = (CompilationUnitSyntax)presentation.Rewrite(unit);
			var expanded = intermediate;
			if (HasSourceDefer(intermediate))
			{
				var before = EnumerateCallables(intermediate);
				var file = context.FileContexts.GetValueOrDefault(unit) ?? context.FileContexts.GetValueOrDefault(intermediate);
				expanded = (CompilationUnitSyntax)new DeferRewriter(context.Diagnostics, file!).Rewrite(intermediate);
				var after = EnumerateCallables(expanded);
				if (before.Count == after.Count)
				{
					for (var index = 0; index < before.Count; index++)
					{
						TransferCallable(context, before[index], after[index]);
					}
				}
			}

			if (context.FileContexts.TryGetValue(unit, out var contextFile))
			{
				context.FileContexts[expanded] = contextFile;
			}

			if (trackedUnits?.Remove(unit) == true)
			{
				trackedUnits.Add(expanded);
			}

			if (context.PackageTemplateUnits.Remove(unit))
			{
				context.PackageTemplateUnits.Add(expanded);
			}

			lowered.Add(expanded);
		}

		return lowered;
	}

	private static void TransferCallable(BindingContext context, SyntaxNode before, SyntaxNode after)
	{
		if (before.GetType() != after.GetType())
		{
			return;
		}

		switch (before)
		{
			case FunctionDeclarationSyntax original when after is FunctionDeclarationSyntax lowered:
				context.TransferLoweredCallableBinding(original, lowered);
				context.RecordExecutionDeclaration(original, lowered);
				break;
			case ConstructorDeclarationSyntax original when after is ConstructorDeclarationSyntax lowered:
				context.TransferLoweredConstructorBinding(original, lowered);
				context.RecordExecutionDeclaration(original, lowered);
				break;
			default:
				context.RecordExecutionDeclaration(before, after);
				break;
		}
	}

	private static List<SyntaxNode> EnumerateCallables(CompilationUnitSyntax unit)
	{
		var result = new List<SyntaxNode>();
		AddMembers(unit.Members);
		if (unit.NamespaceDeclaration is { } ns)
		{
			AddMembers(ns.Members);
		}

		return result;

		void AddMembers(IEnumerable<SyntaxNode> members)
		{
			foreach (var member in members)
			{
				switch (member)
				{
					case FunctionDeclarationSyntax function:
						result.Add(function);
						break;
					case ConstructorDeclarationSyntax constructor:
						result.Add(constructor);
						break;
					case DestructorDeclarationSyntax destructor:
						result.Add(destructor);
						break;
					case OperatorDeclarationSyntax operation:
						result.Add(operation);
						break;
					case ExtensionDeclarationSyntax extension:
						result.AddRange(extension.Methods);
						result.AddRange(extension.Constructors);
						result.AddRange(extension.Destructors);
						result.AddRange(extension.Operators);
						break;
				}
			}
		}
	}

	private static bool HasSourceDefer(SyntaxNode node)
	{
		if (node is DeferStatementSyntax)
		{
			return true;
		}

		foreach (var child in node.GetChildren())
		{
			if (HasSourceDefer(child))
			{
				return true;
			}
		}

		return false;
	}
}
