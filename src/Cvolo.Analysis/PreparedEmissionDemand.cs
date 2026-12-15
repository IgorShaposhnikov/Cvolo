using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Exact strict declaration schedule. Package compilation may defer SDK
/// definitions to the application, but a retained operation cannot borrow
/// their absent implementation or storage evidence.
/// </summary>
internal sealed record PreparedEmissionDemand(ImmutableArray<PreparedFunctionSignature> Signatures,
	ImmutableArray<PreparedGlobalStorage> Globals)
{
	internal static PreparedEmissionDemand Capture(PreparedExecutableCompilation compilation, IEnumerable<CompilationUnitSyntax> deferredSdkUnits)
	{
		var units = deferredSdkUnits.ToHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		if (units.Count == 0)
			return new PreparedEmissionDemand(compilation.Signatures, compilation.Globals);

		var dependencies = compilation.Dependencies.Nodes.SelectMany(node => node.Dependencies)
			.Concat(compilation.Dependencies.StaticRelocations).ToArray();
		var callables = dependencies.Where(edge => edge.Kind != PreparedDependencyKind.GlobalStorage)
			.Select(edge => edge.Target).ToHashSet();
		var storage = dependencies.Where(edge => edge.Kind == PreparedDependencyKind.GlobalStorage)
			.Select(edge => edge.Target).ToHashSet();
		storage.UnionWith(compilation.Dependencies.Nodes.SelectMany(node => node.Graph.GlobalStorage.Keys));

		// Unknown identities stay in the demand and fail admission.
		// Native declarations are not omitted: runtime and native
		// boundary receipts have their own independent requirements.
		var signatures = compilation.Signatures.Where(signature => !signature.IsExternalDeclaration
			|| signature.Unit is null || !units.Contains(signature.Unit)
			|| signature.CallableIdentity is not TypeIdentity identity || callables.Contains(identity)).ToImmutableArray();
		var globals = compilation.Globals.Where(global => global.DefinesStorage || global.IsForeign
			|| global.EmissionUnit is null || !units.Contains(global.EmissionUnit) || storage.Contains(global.Storage.Identity)).ToImmutableArray();
		return new PreparedEmissionDemand(signatures, globals);
	}
}
