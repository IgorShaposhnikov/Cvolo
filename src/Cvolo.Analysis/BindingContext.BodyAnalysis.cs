using System.Text.Json;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Completed flow diagnostics and the exact query observations made by the
/// current consumer. The ledger is revision-local even when the underlying
/// closed flow computation was reused from an earlier revision.
/// </summary>
internal sealed record BodyFlowAnalysisResult(IReadOnlyList<QueryDiagnostic> Diagnostics, IReadOnlyList<QueryDependency> Reads);

/// <summary>
/// Stable source callable slot shared by body binding and flow. Only the
/// registered overload is eligible; recovery declarations and generated
/// specializations cannot claim its identity.
/// </summary>
internal sealed record SourceBodyIdentity(string FilePath, string CallableName)
{
	internal static SourceBodyIdentity? TryGet(BindingContext context, FunctionDeclarationSyntax function)
	{
		if (function.GenericParameters.Count != 0 || context.CurrentUnit is not { } unit
			|| !context.DeclaredFunctionSymbols.TryGetValue(function, out var symbol)
			|| !ReferenceEquals(symbol.DeclaringUnit, unit)
			|| !ReferenceEquals(context.Globals.Lookup(symbol.Name), symbol))
			return null;

		return new SourceBodyIdentity(context.FileContexts[unit].FilePath, symbol.Name);
	}
}

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionDeclarationSyntax, IReadOnlyList<QueryDependency>> _bodyBindingReads = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionDeclarationSyntax, BodyFlowAnalysisResult> _bodyFlowResults = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Captures the producer contracts actually registered with this binder.
	/// CLI and pack supply these directly, while tooling also retains the
	/// serialized producer API. Full values, not fingerprints alone, are
	/// compared across revisions.
	/// </summary>
	internal string CaptureRegisteredBodyEnvironment()
	{
		return JsonSerializer.Serialize(new
		{
			ProjectPackage = _projectPackageModule,
			LegacyVisibility,
			StrictOption,
			Defaultability = ImportedDefaultCertificates.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
			Layouts = LayoutService.CaptureImportedPlans(),
			Abi = _importedAbiContracts.OrderBy(pair => pair.Key.FilePath, StringComparer.Ordinal)
				.Select(pair => new
				{
					pair.Key.FilePath,
					Producer = _packageProducers.GetValueOrDefault(pair.Key),
					Contracts = pair.Value.OrderBy(contract => contract.Key, StringComparer.Ordinal).ToArray()
				}).ToArray()
		});
	}

	/// <summary>
	/// Associates completed callable validation observations, including entry
	/// resolution, body and exit checks, with the exact current declaration.
	/// An abandoned validation never publishes a partial observation scope.
	/// </summary>
	internal void RecordBodyBindingReads(FunctionDeclarationSyntax declaration, IReadOnlyList<QueryDependency> reads)
	{
		_bodyBindingReads[declaration] = reads;
	}

	internal IReadOnlyList<QueryDependency> GetBodyBindingReads(FunctionDeclarationSyntax declaration)
	{
		return _bodyBindingReads.GetValueOrDefault(declaration) ?? Array.Empty<QueryDependency>();
	}

	internal void RecordBodyFlowAnalysis(FunctionDeclarationSyntax declaration, BodyFlowAnalysisResult result)
	{
		_bodyFlowResults[declaration] = result;
	}

	internal BodyFlowAnalysisResult? GetBodyFlowAnalysis(FunctionDeclarationSyntax declaration)
	{
		return _bodyFlowResults.GetValueOrDefault(declaration);
	}
}
