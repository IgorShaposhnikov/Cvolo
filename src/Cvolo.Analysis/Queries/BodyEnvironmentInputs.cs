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
	/// <summary>
	/// Captured package input facts supplied to body queries, including serialized
	/// API and contract payloads.
	/// </summary>
	internal sealed record PackageInput(string FilePath, bool IsApi, string? PackageId, string? Version,
		string? ArtifactFingerprint, string Source, string? Api, string Contracts, object? UnverifiedRevision);

	/// <summary>
	/// Explicit unit fact in the body environment, including producer ownership.
	/// </summary>
	internal sealed record BodyUnitEnvironment(string FilePath, SourceOrigin Origin, string Source, bool IsApi,
		bool IsTemplate, bool IsDeferredImplementation, BindingContext.PackageProducer? Producer);

	/// <summary>
	/// Typed sealed target, unit and base-path environment for body queries.
	/// </summary>
	internal sealed record BodyTargetEnvironment(CompilationTargetInput Target, ImmutableArray<BodyUnitEnvironment> Units,
		ImmutableArray<string> BasePaths) : IStructuralInputValue;

	/// <summary>
	/// Typed producer and contract facts registered with the binder.
	/// </summary>
	internal sealed record BodyRegisteredContracts(string? ProjectPackageId, string? ProjectPackageVersion,
		bool LegacyVisibility, bool StrictOption, ImmutableArray<string> Implementations,
		ImmutableArray<string> AuthorizedInterfaces, ImmutableArray<string> Defaultability,
		ImmutableArray<string> Layouts, ImmutableArray<string> Abi) : IStructuralInputValue;

	internal static readonly QueryInput<int> PackageCount = new("compilation.body-package-count");
	internal static readonly QueryInput<string> TargetRevision = new("compilation.body-target-revision");
	internal static readonly QueryInput<string> PolicyRevision = new("compilation.body-policy-revision");
	internal static readonly QueryInput<string> PackageRevision = new("compilation.body-package-revision");
	internal static readonly QueryInput<string> GraphRevision = new("compilation.body-graph-revision");
	internal static readonly QueryInput<string> EffectRevision = new("compilation.body-effect-revision");
	internal static readonly QueryInput<string> AbiRevision = new("compilation.body-abi-revision");
	private static readonly QueryInput<BodyTargetEnvironment> _targetAndSdk = new("compilation.body-target-sdk");
	private static readonly QueryInput<BodyRegisteredContracts> _registeredContracts = new("compilation.body-registered-contracts");
	private static readonly QueryInput<object?> _unverifiedProducer = new("compilation.body-unverified-producer");

	/// <summary>
	/// Creates the typed input key for the package occurrence at the supplied index.
	/// </summary>
	/// <param name="index">
	/// Zero-based package index within the captured session domain.
	/// </param>
	/// <returns>
	/// The typed package input key named for the supplied index.
	/// </returns>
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
		var environment = new BodyTargetEnvironment(
			new CompilationTargetInput(target.Triple, target.PointerBytes, target.DataLayout),
			units
				.Where(unit => IsEnvironmentUnit(context, unit))
				.Select(unit => CreateUnitEnvironment(context, unit))
				.ToImmutableArray(),
			context.BaseSourcePaths
				.OrderBy(path => path, StringComparer.Ordinal)
				.ToImmutableArray());

		// Standalone or manually constructed binders may not have traversed the shared
		// input builder. Supply explicit structural fallbacks without overwriting a
		// managed session's captured session domain.
		var inputs = context.SemanticQueries.Inputs;
		if (!inputs.TryRead(CompilationSession.TargetKey, out _))
		{
			context.SemanticQueries.SetBindingInput(CompilationSession.TargetKey, new CompilationTargetInput(target.Triple, target.PointerBytes, target.DataLayout));
		}

		CompilationSessionPolicy policy;

		if (!inputs.TryRead(CompilationSession.PolicyKey, out var policyEntry))
		{
			policy = new CompilationSessionPolicy(context.StrictOption, context.LegacyVisibility,
				[.. context.BaseSourcePaths.OrderBy(path => path, StringComparer.Ordinal)], []);
			context.SemanticQueries.SetBindingInput(CompilationSession.PolicyKey, policy);
		}
		else
		{
			policy = (CompilationSessionPolicy)policyEntry.Value!;
		}

		if (!inputs.TryRead(CompilationSession.SourceKeysKey, out _))
		{
			context.SemanticQueries.SetBindingInput(CompilationSession.SourceKeysKey, ImmutableArray<string>.Empty);
		}

		if (!inputs.TryRead(CompilationSession.PackageKeysKey, out _))
		{
			context.SemanticQueries.SetBindingInput(CompilationSession.PackageKeysKey, ImmutableArray<string>.Empty);
		}

		if (!inputs.TryRead(CompilationSession.ModuleClosureKey, out _))
		{
			context.SemanticQueries.SetBindingInput(CompilationSession.ModuleClosureKey, CompilationInputDomain.CreateFallbackClosure(target, policy));
		}

		context.SemanticQueries.SetBindingInput(_targetAndSdk, environment);
		var registeredContracts = context.CaptureRegisteredBodyEnvironmentSnapshot();
		context.SemanticQueries.SetBindingInput(_registeredContracts, registeredContracts);
		context.CapturedModuleClosure = CompilationSession.ReadModuleClosure(context.SemanticQueries);

		if (!context.SemanticQueries.Inputs.TryRead(PackageCount, out var packages))
		{
			context.SemanticQueries.SetBindingInput(PackageCount, 0);
			packages = context.SemanticQueries.Inputs.Read(PackageCount);
		}

		PublishRevisions(context, environment, registeredContracts);

		// Standalone clients may supply synthetic AST declarations with no
		// exact serialized API. Their source and registered contracts alone
		// do not establish equality of the entire producer surface.
		var packageCount = (int)packages.Value!;
		var hasUnverifiedProducer = packageCount == 0 && HasUnverifiedExternalPackage(context, units);
		context.SemanticQueries.SetBindingInput(_unverifiedProducer, hasUnverifiedProducer ? new object() : null);
	}

	/// <summary>
	/// Both binding and flow publication depend on the complete current
	/// producer closure, including removal of a package. Project text edits
	/// remain governed by their narrower body and lookup inputs.
	/// </summary>
	internal static void Require(QueryContext query)
	{
		_ = query.Read(_targetAndSdk);
		_ = query.Read(_registeredContracts);
		_ = query.Read(_unverifiedProducer);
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

	/// <summary>
	/// Reads the exact graph, effect, ABI, target, policy and package revision
	/// stamps that later body-graph consumers depend on. The revision inputs are
	/// published once per binding run from the same environment facts as the
	/// ordinary body queries.
	/// </summary>
	internal static BodyGraphEnvironmentRevisions RequireRevisions(QueryContext query)
	{
		Require(query);
		var target = query.Read(TargetRevision);
		var policy = query.Read(PolicyRevision);
		var packages = query.Read(PackageRevision);
		var graph = query.Read(GraphRevision);
		var effect = query.Read(EffectRevision);
		var abi = query.Read(AbiRevision);

		return new BodyGraphEnvironmentRevisions(target, policy, packages, graph, effect, abi);
	}

	/// <summary>
	/// Returns the current revision inputs without mutating a query collector.
	/// The producer uses these values when it publishes or remaps complete body
	/// graph results inside the same snapshot.
	/// </summary>
	internal static BodyGraphEnvironmentRevisions ReadRevisions(QuerySnapshot snapshot)
	{
		return new BodyGraphEnvironmentRevisions(
			ReadInput(snapshot, TargetRevision),
			ReadInput(snapshot, PolicyRevision),
			ReadInput(snapshot, PackageRevision),
			ReadInput(snapshot, GraphRevision),
			ReadInput(snapshot, EffectRevision),
			ReadInput(snapshot, AbiRevision));
	}

	/// <summary>
	/// Captures every environment input dependency needed by a prepared body
	/// graph result. Package revision is derived from package metadata so body
	/// edits do not invalidate unrelated bodies.
	/// </summary>
	internal static ImmutableArray<QueryDependency> CapturePreparedReads(QuerySnapshot snapshot)
	{
		var builder = ImmutableArray.CreateBuilder<QueryDependency>();

		AddInputRead(snapshot, _targetAndSdk, builder);
		AddInputRead(snapshot, _registeredContracts, builder);
		AddInputRead(snapshot, _unverifiedProducer, builder);
		AddInputRead(snapshot, CompilationSession.TargetKey, builder);
		AddInputRead(snapshot, CompilationSession.PolicyKey, builder);
		AddInputRead(snapshot, CompilationSession.SourceKeysKey, builder);
		AddInputRead(snapshot, CompilationSession.PackageKeysKey, builder);

		if (snapshot.Inputs.TryRead(CompilationSession.PackageKeysKey, out var packageKeys) && packageKeys.Value is ImmutableArray<string> keys)
		{
			foreach (var packageKey in keys)
			{
				AddInputRead(snapshot, new QueryInput<CompilationPackageInput>(packageKey), builder);
			}
		}

		AddInputRead(snapshot, PackageCount, builder);

		if (snapshot.Inputs.TryRead(PackageCount, out var countEntry) && countEntry.Value is int count)
		{
			for (var index = 0; index < count; index++)
			{
				AddInputRead(snapshot, Package(index), builder);
			}
		}

		AddInputRead(snapshot, TargetRevision, builder);
		AddInputRead(snapshot, PolicyRevision, builder);
		AddInputRead(snapshot, PackageRevision, builder);
		AddInputRead(snapshot, GraphRevision, builder);
		AddInputRead(snapshot, EffectRevision, builder);
		AddInputRead(snapshot, AbiRevision, builder);

		return builder.ToImmutable();
	}

	/// <summary>
	/// Checks whether a parsed unit contributes to the body environment or to explicit
	/// package metadata captured alongside project units.
	/// </summary>
	/// <param name="context">
	/// The binding context holding the package ownership sets.
	/// </param>
	/// <param name="unit">
	/// The parsed unit inspected for package or deferred implementation ownership.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the unit must be captured in the body environment;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsEnvironmentUnit(BindingContext context, CompilationUnitSyntax unit)
	{
		if (unit.Context.Origin != SourceOrigin.Project)
		{
			return true;
		}

		if (context.ExternalPackageUnits.Contains(unit))
		{
			return true;
		}

		if (context.PackageTemplateUnits.Contains(unit))
		{
			return true;
		}

		if (context.IsDeferredImplementation(unit))
		{
			return true;
		}

		return context.TryGetPackageProducer(unit, out _);
	}

	/// <summary>
	/// Projects one parsed unit into the explicit body environment record.
	/// </summary>
	/// <param name="context">
	/// The binding context holding package ownership and producer facts.
	/// </param>
	/// <param name="unit">
	/// The parsed unit whose source and ownership facts become an environment entry.
	/// </param>
	/// <returns>
	/// The immutable body unit environment for the supplied parsed unit.
	/// </returns>
	private static BodyUnitEnvironment CreateUnitEnvironment(BindingContext context, CompilationUnitSyntax unit)
	{
		return new BodyUnitEnvironment(
			unit.Context.FilePath,
			unit.Context.Origin,
			unit.Context.Source,
			context.ExternalPackageUnits.Contains(unit),
			context.PackageTemplateUnits.Contains(unit),
			context.IsDeferredImplementation(unit),
			context.TryGetPackageProducer(unit, out var producer) ? producer : null);
	}

	/// <summary>
	/// Checks whether any external package unit lacks source text, which makes the
	/// producer surface unverifiable without serialized API metadata.
	/// </summary>
	/// <param name="context">
	/// The binding context identifying external package units.
	/// </param>
	/// <param name="units">
	/// The parsed units inspected for a synthetic package declaration.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an external package unit has no source text;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasUnverifiedExternalPackage(BindingContext context, IReadOnlyList<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			if (!context.ExternalPackageUnits.Contains(unit))
			{
				continue;
			}

			if (string.IsNullOrEmpty(unit.Context.Source))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Publishes deterministic content digests for the body environment revisions so
	/// later consumers observe a single consistent set of revision stamps.
	/// </summary>
	private static void PublishRevisions(BindingContext context, BodyTargetEnvironment environment, BodyRegisteredContracts registeredContracts)
	{
		var inputs = context.SemanticQueries.Inputs;
		var targetRevision = CompilationInputDomain.ContentDigest(JsonSerializer.Serialize(environment));
		var registeredRevision = CompilationInputDomain.ContentDigest(JsonSerializer.Serialize(registeredContracts));
		var policyRevision = CompilationInputDomain.ContentDigest(global::System.Text.Json.JsonSerializer.Serialize(new
		{
			context.StrictOption,
			context.LegacyVisibility,
			BasePaths = context.BaseSourcePaths
				.OrderBy(path => path, StringComparer.Ordinal)
				.ToArray()
		}));

		var packages = new List<string>();

		if (inputs.TryRead(CompilationSession.PackageKeysKey, out var keyEntry) && keyEntry.Value is ImmutableArray<string> packageKeys)
		{
			foreach (var packageKey in packageKeys)
			{
				var packageInput = new QueryInput<CompilationPackageInput>(packageKey);
				if (inputs.TryRead(packageInput, out var packageEntry) && packageEntry.Value is CompilationPackageInput package)
				{
					packages.Add(JsonSerializer.Serialize(new
					{
						package.Kind,
						package.PackageId,
						package.Version,
						package.ArtifactFingerprint,
						package.Contracts,
						package.IsTemplate,
						package.Api,
						package.TemplateClosure,
						package.ImplementationRevision
					}));
				}
				else
				{
					packages.Add(packageKey);
				}
			}
		}

		packages.Sort(StringComparer.Ordinal);
		var packageRevision = CompilationInputDomain.ContentDigest(JsonSerializer.Serialize(packages));
		var graphRevisionSeed = $"body-graph-v1\n{targetRevision}\n{policyRevision}\n{packageRevision}\n{registeredRevision}";
		var graphRevision = CompilationInputDomain.ContentDigest(graphRevisionSeed);
		var effectRevision = CompilationInputDomain.ContentDigest($"body-effect-v1\n{graphRevision}");
		var abiRevisionSeed = $"body-abi-v1\n{targetRevision}\n{policyRevision}\n{packageRevision}\n{registeredRevision}";
		var abiRevision = CompilationInputDomain.ContentDigest(abiRevisionSeed);

		context.SemanticQueries.SetBindingInput(TargetRevision, targetRevision);
		context.SemanticQueries.SetBindingInput(PolicyRevision, policyRevision);
		context.SemanticQueries.SetBindingInput(PackageRevision, packageRevision);
		context.SemanticQueries.SetBindingInput(GraphRevision, graphRevision);
		context.SemanticQueries.SetBindingInput(EffectRevision, effectRevision);
		context.SemanticQueries.SetBindingInput(AbiRevision, abiRevision);
	}

	/// <summary>
	/// Reads an input value from a snapshot and serializes it for revision digests.
	/// Missing or mismatched inputs serialize as an empty string so revision seeds stay
	/// deterministic.
	/// </summary>
	/// <typeparam name="T">
	/// The captured input value type expected in the snapshot entry.
	/// </typeparam>
	/// <param name="snapshot">
	/// The snapshot whose captured input map is inspected.
	/// </param>
	/// <param name="input">
	/// The typed input key to read.
	/// </param>
	/// <returns>
	/// The serialized input value, or an empty string when the input is unavailable.
	/// </returns>
	private static string ReadInput<T>(QuerySnapshot snapshot, QueryInput<T> input)
	{
		if (!snapshot.Inputs.TryRead(input, out var entry) || entry.Value is not T value)
		{
			return string.Empty;
		}

		return value.ToString() ?? string.Empty;
	}

	/// <summary>
	/// Adds the current observation of a typed input to the dependency builder.
	/// </summary>
	/// <typeparam name="T">
	/// The captured input value type expected in the snapshot entry.
	/// </typeparam>
	/// <param name="snapshot">
	/// The snapshot whose captured input map is inspected.
	/// </param>
	/// <param name="input">
	/// The typed input key to observe.
	/// </param>
	/// <param name="builder">
	/// The dependency builder receiving the observed input stamp.
	/// </param>
	private static void AddInputRead<T>(QuerySnapshot snapshot, QueryInput<T> input, ImmutableArray<QueryDependency>.Builder builder)
	{
		if (snapshot.Inputs.TryRead(input, out var entry))
		{
			builder.Add(new QueryDependency(input, entry.Stamp));
		}
	}

	/// <summary>
	/// Adds the current observation of an untyped input to the dependency builder.
	/// </summary>
	/// <typeparam name="T">
	/// The unused type parameter preserved for overload compatibility with untyped keys.
	/// </typeparam>
	/// <param name="snapshot">
	/// The snapshot whose captured input map is inspected.
	/// </param>
	/// <param name="input">
	/// The untyped input key to observe.
	/// </param>
	/// <param name="builder">
	/// The dependency builder receiving the observed input stamp.
	/// </param>
	private static void AddInputRead<T>(QuerySnapshot snapshot, object input, ImmutableArray<QueryDependency>.Builder builder)
	{
		if (snapshot.Inputs.TryRead(input, out var entry))
		{
			builder.Add(new QueryDependency(input, entry.Stamp));
		}
	}
}

/// <summary>
/// Exact environment revision stamps shared by complete body graph queries and
/// later consumers. The fields are deterministic content digests, not live
/// compilation object identities.
/// </summary>
internal sealed record BodyGraphEnvironmentRevisions(string Target, string Policy, string Package, string Graph, string Effect, string Abi);
