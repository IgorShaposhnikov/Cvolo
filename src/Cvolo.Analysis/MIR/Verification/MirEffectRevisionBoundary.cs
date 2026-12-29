using System.Globalization;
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
	/// <summary>
	/// Captures the graph, receipt, policy and dependency identities that together
	/// define one revision-bound ownership and effect fact record.
	/// </summary>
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

	internal static string CurrentPolicyRevision
	{
		get => MirOwnershipFlowFacts.SemanticPolicyRevision;
	}

	internal bool HasEffectEvidence
	{
		get => EffectTrustEvidence.IsDigest(FactDigest);
	}

	/// <summary>
	/// Compares all captured graph, receipt, policy and digest identities.
	/// </summary>
	public bool Equals(MirEffectFactBinding? other)
	{
		if (other is null)
			return false;

		if (!Equals(BodyInstance, other.BodyInstance))
			return false;

		if (!ReferenceEquals(Revision, other.Revision))
			return false;

		if (!ReferenceEquals(CleanupReceipt, other.CleanupReceipt))
			return false;

		if (!ReferenceEquals(SourceRevision, other.SourceRevision))
			return false;

		if (!string.Equals(PolicyRevision, other.PolicyRevision, StringComparison.Ordinal))
			return false;

		if (!string.Equals(DependencyRevision, other.DependencyRevision, StringComparison.Ordinal))
			return false;

		if (!string.Equals(EffectSubject, other.EffectSubject, StringComparison.Ordinal))
			return false;

		return string.Equals(FactDigest, other.FactDigest, StringComparison.Ordinal);
	}

	/// <summary>
	/// Compares this binding with another object when it is also a binding.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return Equals(obj as MirEffectFactBinding);
	}

	/// <summary>
	/// Combines the captured identities into a hash consistent with equality.
	/// </summary>
	public override int GetHashCode()
	{
		return HashCode.Combine(BodyInstance, Revision, CleanupReceipt, SourceRevision, PolicyRevision, DependencyRevision,
			EffectSubject, FactDigest);
	}

	/// <summary>
	/// Captures the revision-bound fact record when the graph and flow share
	/// the same instance, revision and elaborated cleanup receipt.
	/// </summary>
	internal static MirEffectFactBinding? Capture(MirBody graph, MirCallEffects? effects, MirOwnershipFlowFacts flow)
	{
		if (graph.BodyInstanceId is not { } instance)
			return null;

		if (graph.CleanupReceipt is not { } cleanup)
			return null;

		if (!Equals(flow.Instance, instance))
			return null;

		if (!ReferenceEquals(flow.Revision, graph.Revision))
			return null;

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
			return null;

		if (!Equals(cleanup.ElaboratedInstance, instance))
			return null;

		var orderedDependencies = flow.DependencyVersions
			.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => pair.Key + "=" + pair.Value);
		var dependencies = string.Join(";", orderedDependencies);
		var subject = graph.Signature.Callable.ToDebugString();
		var revisionIdentity = graph.Revision.Identity.ToString(CultureInfo.InvariantCulture);
		var callEvidence = effects is null ? "no-call-evidence" : "call-evidence";
		var digestInput = subject + "|" + revisionIdentity
			+ "|" + instance.ToString() + "|" + CurrentPolicyRevision + "|" + dependencies + "|" + callEvidence;
		var digest = VerifiedPublicationBoundary.Hash(digestInput);

		return new MirEffectFactBinding(instance, graph.Revision, cleanup, graph.SourceRevision, flow,
			CurrentPolicyRevision, dependencies, subject, digest);
	}

	/// <summary>
	/// Checks that this fact record still matches the graph revision, receipt,
	/// policy, subject and dependency versions.
	/// </summary>
	internal bool Matches(MirBody graph)
	{
		if (graph.BodyInstanceId is not { } instance)
			return false;

		if (graph.CleanupReceipt is not { } cleanup)
			return false;

		if (!Equals(instance, BodyInstance))
			return false;

		if (!ReferenceEquals(graph.Revision, Revision))
			return false;

		if (!ReferenceEquals(cleanup, CleanupReceipt))
			return false;

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
			return false;

		if (!Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
			return false;

		if (!ReferenceEquals(graph.SourceRevision, SourceRevision))
			return false;

		if (!string.Equals(PolicyRevision, CurrentPolicyRevision, StringComparison.Ordinal))
			return false;

		if (!string.Equals(EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal))
			return false;

		if (!EffectTrustEvidence.IsDigest(FactDigest))
			return false;

		if (!OwnershipFlowRecord.Matches(graph, PolicyRevision))
			return false;

		var orderedDependencies = OwnershipFlowRecord.DependencyVersions
			.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => pair.Key + "=" + pair.Value);
		var dependencies = string.Join(";", orderedDependencies);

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

	internal bool HasFinalFactClosure
	{
		get => FinalFacts is not null && EffectTrustEvidence.IsDigest(FinalFacts.ClosureDigest);
	}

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
		if (graph.BodyInstanceId is not { } instance)
			return false;

		if (graph.CleanupReceipt is not { } cleanup)
			return false;

		if (graph.GraphState != MirGraphState.Verified)
			return false;

		if (string.IsNullOrWhiteSpace(Authority))
			return false;

		if (!OwnershipFacts || !EffectFacts)
			return false;

		if (SchemaRevision != EffectTrustEvidence.CurrentSchemaRevision)
			return false;

		if (Binding is null)
			return false;

		if (FinalFacts is not { } closure)
			return false;

		if (graph.CleanupFacts is not { } cleanupFacts)
			return false;

		var closureDigestValid = MirFinalFactClosure.DeterministicDigest(closure) == closure.ClosureDigest;

		if (!ReferenceEquals(closure.Revision, graph.Revision))
			return false;

		if (!Equals(closure.Instance, instance))
			return false;

		if (!string.Equals(closure.PolicyRevision, MirFinalFactProducer.FinalPolicyRevision, StringComparison.Ordinal))
			return false;

		if (!string.Equals(closure.EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal))
			return false;

		if (closure.PointerBytes * 8 != graph.NativeIntegerBits)
			return false;

		if (!closure.CleanupFacts.Matches(graph))
			return false;

		if (!ReferenceEquals(closure.CleanupFacts.Revision, graph.Revision))
			return false;

		if (!Equals(closure.CleanupFacts, cleanupFacts))
			return false;

		if (closure.AllocationBinding is not { } allocationBinding)
			return false;

		if (!allocationBinding.Matches(graph))
			return false;

		if (closure.Facts.Length == 0)
			return false;

		if (!closure.Facts.All(fact => fact.IsFor(graph, MirFinalFactProducer.FinalPolicyRevision)))
			return false;

		if (closure.FeasibleOutcomes.Length == 0)
			return false;

		if (!closure.FeasibleOutcomes.All(IsKnownOutcome))
			return false;

		if (closure.ObligationDispositions.Count != cleanupFacts.Owners.Count)
			return false;

		if (!Equals(BodyInstance, instance))
			return false;

		if (!ReferenceEquals(Revision, graph.Revision))
			return false;

		if (!ReferenceEquals(CleanupReceipt, cleanup))
			return false;

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
			return false;

		if (!Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
			return false;

		return Binding.Matches(graph) && closureDigestValid;
	}

	/// <summary>
	/// Checks whether a final proof outcome is one of the closed known outcomes.
	/// </summary>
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

	/// <summary>
	/// Keeps the supplier as a single explicit instance with no mutable state.
	/// </summary>
	private MirLocalOwnershipEffectFactsSupplier()
	{
	}

	public string Authority => "local-mir-ownership-effect-analysis";

	/// <summary>
	/// Supplies a receipt using a synthetic host layout probe sized from the
	/// graph integer width.
	/// </summary>
	public bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
	{
		var pointerBytes = Math.Max(1, graph.NativeIntegerBits / 8);
		var target = Layout.TargetContext.CreateLayoutProbe("host", pointerBytes, null);

		return TrySupplyCore(graph, effects, target, out receipt);
	}

	/// <summary>
	/// Supplies a receipt bound to the exact target layout context.
	/// </summary>
	public bool TrySupply(MirBody graph, MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		return TrySupplyCore(graph, effects, target, out receipt);
	}

	/// <summary>
	/// Validates the graph and cleanup plan, then captures the alignment,
	/// closure and fact binding needed to issue a target-bound receipt.
	/// </summary>
	private bool TrySupplyCore(MirBody graph, MirCallEffects? effects, Layout.TargetContext target,
		out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (graph.BodyInstanceId is not { } instance)
			return false;

		if (graph.CleanupReceipt is not { } cleanup)
			return false;

		if (graph.GraphState != MirGraphState.Verified)
			return false;

		if (graph.CleanupFacts is not { } cleanupFacts)
			return false;

		if (!MirCleanupPlanner.Validate(graph, cleanupFacts, out _))
			return false;

		if (!MirStructuralVerifier.IsStructurallyValid(graph))
			return false;

		if (!MirSemanticVerifier.IsValid(graph, effects))
			return false;

		if (MirOwnershipFlowFacts.Capture(graph, effects) is not { } flow)
			return false;

		if (MirFinalFactProducer.Capture(graph, target, effects, flow) is not { } closure)
			return false;

		if (MirEffectFactBinding.Capture(graph, effects, flow) is not { } binding)
			return false;

		if (!closure.MatchesRevision(graph, target))
			return false;

		var candidate = new MirEffectRevisionReceipt(instance, graph.Revision, cleanup, Authority, binding,
			FinalFacts: closure);
		if (!MirEffectRevisionBoundary.MatchesCleanupContract(graph, effects, candidate))
			return false;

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
			return false;

		if (!supplier.TrySupply(graph, effects, out var supplied))
			return false;

		if (supplied is null)
			return false;

		if (!supplied.Matches(graph))
			return false;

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
		if (supplier is null)
			return false;

		if (!supplier.TrySupply(graph, effects, target, out var supplied))
			return false;

		if (supplied is null)
			return false;

		if (!supplied.Matches(graph))
			return false;

		if (supplied.FinalFacts is not { } closure)
			return false;

		if (!closure.MatchesRevision(graph, target))
			return false;

		if (MirFinalFactProducer.Capture(graph, target, effects) is not { } fresh)
			return false;

		if (!fresh.Equals(closure))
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
		if (!receipt.Matches(graph))
			return false;

		if (graph.CleanupFacts is not { } cleanupFacts)
			return false;

		if (!MirCleanupPlanner.Validate(graph, cleanupFacts, out _))
			return false;

		if (!MirDropRecipes.Matches(graph, effects))
			return false;

		var elaboration = new MirCleanupElaboration(graph, effects);

		return elaboration.IsValid();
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

	/// <summary>
	/// Transfers lowered callable and constructor bindings from the original
	/// declarations to their rewritten counterparts.
	/// </summary>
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

	/// <summary>
	/// Collects callable and constructor declarations in source order from one
	/// compilation unit and its namespace declaration.
	/// </summary>
	private static List<SyntaxNode> EnumerateCallables(CompilationUnitSyntax unit)
	{
		var callables = new List<SyntaxNode>();
		AddMembers(unit.Members);

		if (unit.NamespaceDeclaration is { } namespaceDeclaration)
		{
			AddMembers(namespaceDeclaration.Members);
		}

		return callables;

		// <summary>
		// Appends every callable declaration from one member list in source order.
		// </summary>
		void AddMembers(IEnumerable<SyntaxNode> members)
		{
			foreach (var member in members)
			{
				switch (member)
				{
					case FunctionDeclarationSyntax function:
						callables.Add(function);
						break;
					case ConstructorDeclarationSyntax constructor:
						callables.Add(constructor);
						break;
					case DestructorDeclarationSyntax destructor:
						callables.Add(destructor);
						break;
					case OperatorDeclarationSyntax operation:
						callables.Add(operation);
						break;
					case ExtensionDeclarationSyntax extension:
						callables.AddRange(extension.Methods);
						callables.AddRange(extension.Constructors);
						callables.AddRange(extension.Destructors);
						callables.AddRange(extension.Operators);
						break;
				}
			}
		}
	}

	/// <summary>
	/// Checks whether the syntax subtree contains a source-level defer statement
	/// that requires lowering.
	/// </summary>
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
