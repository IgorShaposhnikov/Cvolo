using System.Collections.Immutable;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Opaque executable capability for an exact, closed managed preparation.
/// During migration only modules whose complete represented demand and
/// physical operation inventory are admitted can obtain this product.
/// Imported artifacts and unresolved dispatch boundaries are not treated
/// as verified local bodies. The mutable legacy preparation remains
/// guarded on consumption until its physical adapters are retired.
/// </summary>
public sealed class VerifiedModule
{
	private readonly PreparedExecutableCompilation _preparation;
	private readonly MirScalarModulePlan _plan;

	private VerifiedModule(PreparedExecutableCompilation preparation, MirScalarModulePlan plan)
	{
		_preparation = preparation;
		_plan = plan;
	}

	public TargetContext Target => _preparation.Target;

	/// <summary>
	/// Final managed admission for the currently supported closed domain.
	/// The existing strict producer receipts, not newly lowered or copied
	/// graphs, establish the identity of each executable member.
	/// </summary>
	internal static VerifiedModule Verify(PreparedExecutableCompilation preparation, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(preparation);
		cancellationToken.ThrowIfCancellationRequested();
		preparation.ValidateForEmission();

		if (!preparation.Target.IsLayoutSupported || preparation.HasExternalUnits)
			throw new InvalidOperationException("Executable verification requires a supported target and validated import boundaries.");

		if (!preparation.Coverage.Gaps.IsEmpty)
		{
			var gaps = string.Join(", ", preparation.Coverage.Gaps.Select(gap => gap.Kind).Distinct().OrderBy(kind => kind));
			throw new InvalidOperationException($"Executable verification has unresolved module obligations: {gaps}.");
		}

		if (!ReferenceEquals(preparation.PhysicalContracts.Target, preparation.Target) || preparation.PhysicalContracts.HasUnavailableContracts)
			throw new InvalidOperationException("Executable verification has unavailable physical contracts.");

		// Until external artifact/ABI authorization is implemented, even
		// an unused external declaration remains an explicit obligation.
		if (preparation.Signatures.Any(signature => signature.IsExternalDeclaration
				|| signature.Declaration is ExternDeclarationSyntax or ExternBlockFunctionSyntax)
			|| preparation.Globals.Any(global => global.IsForeign || !global.DefinesStorage))
			throw new InvalidOperationException("Executable verification cannot yet authorize external declarations.");

		var proofs = preparation.Coverage.Proofs.ToImmutableDictionary(proof => proof.Graph,
			(IEqualityComparer<MirBody>)ReferenceEqualityComparer.Instance);
		if (proofs.Count != preparation.Dependencies.Nodes.Length)
			throw new InvalidOperationException("Executable verification has an incomplete proof inventory.");

		foreach (var node in preparation.Dependencies.Nodes)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!proofs.TryGetValue(node.Graph, out var proof) || !ReferenceEquals(proof.Target, preparation.Target) || !proof.MatchesGraph())
				throw new InvalidOperationException("Executable verification requires the exact final graph and target receipt.");

			// The current console helper has an implicit native stdout
			// dependency not yet represented by a checked runtime contract.
			if (node.Graph.Blocks.SelectMany(block => block.Instructions).OfType<MirFormatSink>()
				.Any(sink => sink.Context is FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine))
				throw new InvalidOperationException("Executable verification cannot yet authorize the console runtime boundary.");
		}

		foreach (var global in preparation.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (global.BoundInitializer is not { } initializer || initializer.Storage != global.Storage
				|| !initializer.MatchesStorage(global.Type, preparation.Target.PointerBytes * 8))
				throw new InvalidOperationException("Executable verification requires the exact static initializer contract.");
		}

		var plan = MirScalarModulePlan.Create(preparation);
		if (plan.Bodies.Length != proofs.Count || plan.Bodies.Any(body => !proofs.ContainsKey(body.Graph)
			|| !ReferenceEquals(body.Abi.Target, preparation.Target)))
			throw new InvalidOperationException("Executable verification transport differs from the proof inventory.");

		// Guard the transitional live inputs again before publication.
		preparation.ValidateForEmission();
		cancellationToken.ThrowIfCancellationRequested();
		return new VerifiedModule(preparation, plan);
	}

	/// <summary>
	/// Rejects stale inputs, different definition demand or a different
	/// physical target before the native consumer changes its module.
	/// Exact native target data is required at this transitional entry.
	/// </summary>
	internal PreparedExecutableCompilation ValidateForEmission(string triple, int pointerBytes, string dataLayout,
		IReadOnlySet<string>? definedGlobalNames, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!string.Equals(Target.Triple, triple, StringComparison.Ordinal)
			|| Target.PointerBytes != pointerBytes || string.IsNullOrEmpty(Target.DataLayout)
			|| !string.Equals(Target.DataLayout, dataLayout, StringComparison.Ordinal))
			throw new InvalidOperationException("Verified module target differs from the native consumer target.");

		_preparation.ValidateDefinitionFilter(definedGlobalNames);
		_preparation.ValidateForEmission();
		cancellationToken.ThrowIfCancellationRequested();
		return _preparation;
	}

	/// <summary>
	/// The exact immutable graph and transport schedule published by
	/// verification. Consumers must first validate the capability.
	/// </summary>
	internal MirScalarModulePlan Plan => _plan;
}
