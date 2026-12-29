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
	/// <summary>
	/// Captures the strict declaration schedule while retaining external
	/// declarations that still have active callable or storage dependencies.
	/// </summary>
	internal static PreparedEmissionDemand Capture(PreparedExecutableCompilation compilation, IEnumerable<CompilationUnitSyntax> deferredSdkUnits)
	{
		var units = deferredSdkUnits.ToHashSet<CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		if (units.Count == 0)
			return new PreparedEmissionDemand(compilation.Signatures, compilation.Globals);

		var dependencies = compilation.Dependencies.Nodes
			.SelectMany(node => node.Dependencies)
			.Concat(compilation.Dependencies.StaticRelocations)
			.ToArray();
		var callables = dependencies
			.Where(edge => edge.Kind != PreparedDependencyKind.GlobalStorage)
			.Select(edge => edge.Target)
			.ToHashSet();
		var storage = dependencies
			.Where(edge => edge.Kind == PreparedDependencyKind.GlobalStorage)
			.Select(edge => edge.Target)
			.ToHashSet();
		storage.UnionWith(compilation.Dependencies.Nodes.SelectMany(node => node.Graph.GlobalStorage.Keys));

		// Unknown identities stay in the demand and fail admission.
		// Native declarations are not omitted: runtime and native
		// boundary receipts have their own independent requirements.
		var signatures = compilation.Signatures
			.Where(IsRequiredSignature)
			.ToImmutableArray();
		var globals = compilation.Globals
			.Where(IsRequiredGlobal)
			.ToImmutableArray();

		return new PreparedEmissionDemand(signatures, globals);

		// <summary>
		// Keeps external declarations outside the deferred SDK set while
		// retaining any callable that an active dependency still names.
		// </summary>
		bool IsRequiredSignature(PreparedFunctionSignature signature)
		{
			if (!signature.IsExternalDeclaration)
				return true;

			if (signature.Unit is null)
				return true;

			if (!units.Contains(signature.Unit))
				return true;

			if (signature.CallableIdentity is not TypeIdentity identity)
				return true;

			return callables.Contains(identity);
		}

		// <summary>
		// Keeps globals outside the deferred SDK set and those that define
		// storage, use foreign transport, or retain a storage dependency.
		// </summary>
		bool IsRequiredGlobal(PreparedGlobalStorage global)
		{
			if (global.DefinesStorage)
				return true;

			if (global.IsForeign)
				return true;

			if (global.EmissionUnit is null)
				return true;

			if (!units.Contains(global.EmissionUnit))
				return true;

			return storage.Contains(global.Storage.Identity);
		}
	}
}
