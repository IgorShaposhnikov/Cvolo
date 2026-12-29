using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Immutable external package binding input shared by all managed adapters.
/// It carries only parsed syntax and already resolved package metadata.
/// </summary>
internal sealed record WorkspacePackageBindingInput(
	CompilationUnitSyntax Unit,
	bool IsApi,
	string? PackageId,
	string? PackageVersion,
	string? ArtifactFingerprint,
	IReadOnlyDictionary<string, ImportedDefaultCertificate>? DefaultabilityCertificates = null,
	IReadOnlyDictionary<string, StructLayoutPlan>? StructLayouts = null,
	IReadOnlyDictionary<string, UnionLayoutPlan>? UnionLayouts = null,
	IReadOnlyDictionary<string, string>? AbiContracts = null);

/// <summary>
/// Shared workspace input and registration steps consumed by tooling and the
/// command-line compiler through the same session and binding contract.
/// </summary>
public sealed partial class CompilationSession
{
	/// <summary>
	/// Captures a workspace revision through the shared input domain while
	/// allowing an adapter to attach immutable document facts to the same revision.
	/// </summary>
	internal static QueryInputs CaptureWorkspaceRevision(TargetContext target, IReadOnlyList<CompilationSourceInput> sources,
		IReadOnlyList<CompilationPackageInput> packages, CompilationSessionPolicy policy, QueryInputs? previous,
		Func<QueryInputs, QueryInputs?, QueryInputs> attachInputs)
	{
		ArgumentNullException.ThrowIfNull(attachInputs);

		return CompilationInputDomain.Capture(
			target,
			sources,
			packages,
			policy,
			previous,
			attachInputs);
	}
}

/// <summary>
/// Workspace package registration extensions for the shared compilation service.
/// </summary>
public sealed partial class CompilationService
{
	/// <summary>
	/// Registers parsed package/artifact units and base source paths through the
	/// shared binding contract. Adapters supply only immutable inputs, not binder
	/// map updates or package registration orchestration.
	/// </summary>
	internal void RegisterWorkspacePackages(IReadOnlyList<WorkspacePackageBindingInput> packages,
		ICollection<CompilationUnitSyntax>? boundUnits = null, IEnumerable<string>? baseSourcePaths = null)
	{
		ArgumentNullException.ThrowIfNull(packages);

		var context = Context;

		foreach (var package in packages)
		{
			boundUnits?.Add(package.Unit);
			context.FileContexts[package.Unit] = package.Unit.Context;

			if (package.IsApi)
			{
				context.ExternalPackageUnits.Add(package.Unit);

				if (package.DefaultabilityCertificates is { Count: > 0 } certificates)
				{
					foreach (var (typeName, certificate) in certificates)
					{
						context.ImportedDefaultCertificates[typeName] = certificate;
					}
				}

				if (package.StructLayouts is { Count: > 0 } layouts)
				{
					var key = PackageKey(package);

					foreach (var (_, plan) in layouts)
					{
						context.LayoutService.RegisterImportedPlan(plan, key);
					}
				}

				if (package.UnionLayouts is { Count: > 0 } unions)
				{
					var key = PackageKey(package);

					foreach (var (_, plan) in unions)
					{
						context.LayoutService.RegisterImportedUnionPlan(plan, key);
					}
				}
			}
			else
			{
				context.PackageTemplateUnits.Add(package.Unit);
			}

			if (package.PackageId is not { } packageId)
			{
				continue;
			}

			if (package.Unit.Context is not { } packageContext)
			{
				continue;
			}

			var version = package.PackageVersion
				?? throw new InvalidOperationException("Resolved package version is missing.");
			var requiresProducerLayout = RequiresProducerLayout(package);

			context.RegisterPackageUnit(
				packageContext,
				packageId,
				version,
				package.ArtifactFingerprint,
				requiresProducerLayout: requiresProducerLayout);

			if (package.AbiContracts is not null)
			{
				context.RegisterImportedAbiContracts(packageContext, package.AbiContracts);
			}
		}

		if (baseSourcePaths is not null)
		{
			context.BaseSourcePaths.UnionWith(baseSourcePaths.Select(Path.GetFullPath));
		}
	}

	/// <summary>
	/// Checks whether an API package carries struct or union layout facts that require
	/// registering a producer layout alongside the package module.
	/// </summary>
	/// <param name="package">
	/// The package input inspected for API layout obligations.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an API package has struct or union layouts;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool RequiresProducerLayout(WorkspacePackageBindingInput package)
	{
		if (!package.IsApi)
		{
			return false;
		}

		if (package.StructLayouts is { Count: > 0 })
		{
			return true;
		}

		return package.UnionLayouts is { Count: > 0 };
	}

	/// <summary>
	/// Resolves the package module key from the required package identity facts.
	/// </summary>
	/// <param name="package">
	/// The package input whose identity is converted into a module key.
	/// </param>
	/// <returns>
	/// The package module key combining the resolved package ID and version.
	/// </returns>
	private static PackageModuleKey PackageKey(WorkspacePackageBindingInput package)
	{
		var packageId = package.PackageId
			?? throw new InvalidOperationException("Resolved package ID is missing.");
		var version = package.PackageVersion
			?? throw new InvalidOperationException("Resolved package version is missing.");

		return new PackageModuleKey(packageId, version);
	}
}
