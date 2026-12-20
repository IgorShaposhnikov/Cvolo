using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Common body-query environment boundary. Package contracts are captured by
/// the workspace before binding; the binder supplies its actual target and
/// compiler-owned source universe for every client. This deliberately uses
/// conservative package-wide invalidation until producer-specific reads exist.
/// </summary>
internal static class BodyEnvironmentInputs
{
	internal sealed record PackageInput(string FilePath, bool IsApi, string? PackageId, string? Version,
		string? ArtifactFingerprint, string Source, string? Api, string Contracts, object? UnverifiedRevision);

	internal static readonly QueryInput<int> PackageCount = new("compilation.body-package-count");
	private static readonly QueryInput<string> TargetAndSdk = new("compilation.body-target-sdk");
	private static readonly QueryInput<string> RegisteredContracts = new("compilation.body-registered-contracts");
	private static readonly QueryInput<object?> UnverifiedProducer = new("compilation.body-unverified-producer");

	internal static QueryInput<PackageInput> Package(int index)
	{
		return new QueryInput<PackageInput>("compilation.package:" + index.ToString(CultureInfo.InvariantCulture));
	}

	/// <summary>
	/// Captures the actual sealed target and non-project units once per binding
	/// run, not once per body. Standalone binders have no workspace package
	/// metadata; registered producer identity and source remain explicit facts.
	/// </summary>
	internal static void Prepare(BindingContext context, IReadOnlyList<CompilationUnitSyntax> units)
	{
		var target = context.Target;
		var environment = JsonSerializer.Serialize(new
		{
			Target = new { target.Triple, target.Architecture, target.PointerBytes, target.PointerAlignment,
				target.DataLayout, target.IsLittleEndian, target.IsLayoutSupported, target.NativeAggregateFamily },
			Units = units.Where(unit => unit.Context.Origin != SourceOrigin.Project
				|| context.ExternalPackageUnits.Contains(unit) || context.PackageTemplateUnits.Contains(unit) || context.IsDeferredImplementation(unit)
				|| context.TryGetPackageProducer(unit, out _))
				.Select(unit => new
				{
					unit.Context.FilePath,
					unit.Context.Origin,
					unit.Context.Source,
					IsApi = context.ExternalPackageUnits.Contains(unit),
					IsTemplate = context.PackageTemplateUnits.Contains(unit),
					IsDeferredImplementation = context.IsDeferredImplementation(unit),
					Producer = context.TryGetPackageProducer(unit, out var producer) ? producer : null
				}).ToArray(),
			BasePaths = context.BaseSourcePaths.OrderBy(path => path, StringComparer.Ordinal).ToArray()
		});
		// Standalone or manually constructed binders may not have traversed the shared
		// input builder. Supply explicit structural fallbacks without overwriting a
		// managed session's captured session domain.
		var inputs = context.SemanticQueries.Inputs;
		if (!inputs.TryRead(CompilationSession.TargetKey, out _))
		{
			context.SemanticQueries.SetBindingInput(CompilationSession.TargetKey, new CompilationTargetInput(target.Triple, target.PointerBytes, target.DataLayout));
		}

		if (!inputs.TryRead(CompilationSession.PolicyKey, out _))
		{
			var policy = new CompilationSessionPolicy(context.StrictOption, context.LegacyVisibility,
				[.. context.BaseSourcePaths.OrderBy(path => path, StringComparer.Ordinal)], []);
			context.SemanticQueries.SetBindingInput(CompilationSession.PolicyKey, policy);
		}

		if (!inputs.TryRead(CompilationSession.SourceKeysKey, out _))
			context.SemanticQueries.SetBindingInput(CompilationSession.SourceKeysKey, ImmutableArray<string>.Empty);
		if (!inputs.TryRead(CompilationSession.PackageKeysKey, out _))
			context.SemanticQueries.SetBindingInput(CompilationSession.PackageKeysKey, ImmutableArray<string>.Empty);
		if (!inputs.TryRead(CompilationSession.ModuleClosureKey, out _))
			context.SemanticQueries.SetBindingInput(CompilationSession.ModuleClosureKey, "{}");

		context.SemanticQueries.SetBindingInput(TargetAndSdk, environment);
		context.SemanticQueries.SetBindingInput(RegisteredContracts, context.CaptureRegisteredBodyEnvironment());
		context.CapturedModuleClosure = CompilationSession.ReadModuleClosure(context.SemanticQueries);

		if (!context.SemanticQueries.Inputs.TryRead(PackageCount, out var packages))
		{
			context.SemanticQueries.SetBindingInput(PackageCount, 0);
			packages = context.SemanticQueries.Inputs.Read(PackageCount);
		}

		// Standalone clients may supply synthetic AST declarations with no
		// exact serialized API. Their source and registered contracts alone
		// do not establish equality of the entire producer surface.
		var unverified = (int)packages.Value! == 0 && units.Any(unit =>
			context.ExternalPackageUnits.Contains(unit) && string.IsNullOrEmpty(unit.Context.Source));
		context.SemanticQueries.SetBindingInput(UnverifiedProducer, unverified ? new object() : null);
	}

	/// <summary>
	/// Both binding and flow publication depend on the complete current
	/// producer closure, including removal of a package. Project text edits
	/// remain governed by their narrower body and lookup inputs.
	/// </summary>
	internal static void Require(QueryContext query)
	{
		_ = query.Read(TargetAndSdk);
		_ = query.Read(RegisteredContracts);
		_ = query.Read(UnverifiedProducer);
		_ = query.Read(CompilationSession.TargetKey);
		_ = query.Read(CompilationSession.PolicyKey);
		_ = query.Read(CompilationSession.SourceKeysKey);
		var packageKeys = query.Read(CompilationSession.PackageKeysKey);
		foreach (var packageKey in packageKeys)
		{
			_ = query.Read(new QueryInput<CompilationPackageInput>(packageKey));
		}

		var count = query.Read(PackageCount);
		for (var index = 0; index < count; index++)
		{
			_ = query.Read(Package(index));
		}
	}
}
