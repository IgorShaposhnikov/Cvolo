using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Packaging;

/// <summary>
/// Package declaration selection before executable source expansion.
/// Publication keys are external serialization identities, not a second
/// semantic lookup after the verified executable has been admitted.
/// </summary>
internal sealed record PackageTypePublicationRequests(
	ImmutableDictionary<string, StructTypeSymbol> Structures,
	ImmutableDictionary<string, TypeSymbol> Defaultability,
	ImmutableDictionary<string, UnionTypeSymbol>? Unions = null)
{
	internal static PackageTypePublicationRequests Capture(BindingContext context, IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var structures = ImmutableDictionary.CreateBuilder<string, StructTypeSymbol>(StringComparer.Ordinal);
		var unions = ImmutableDictionary.CreateBuilder<string, UnionTypeSymbol>(StringComparer.Ordinal);
		var defaultability = ImmutableDictionary.CreateBuilder<string, TypeSymbol>(StringComparer.Ordinal);
		foreach (var unit in projectUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var declaration in members.OfType<StructDeclarationSyntax>())
			{
				if (declaration.GenericParameters.Count > 0)
					continue;

				var key = context.GetMangledName(declaration.Name, ns?.Name);
				if (!context.StructTypes.TryGetValue(key, out var symbol) || !structures.TryAdd(key, symbol))
					throw new PackageException("ANALYSIS", $"Package struct '{key}' has no unique bound declaration.");

				if (declaration.Visibility == Visibility.Public && !defaultability.TryAdd(key, symbol))
					throw new PackageException("ANALYSIS", $"Duplicate package type publication '{key}'.");
			}

			foreach (var declaration in members.OfType<UnionDeclarationSyntax>())
			{
				if (declaration.GenericParameters.Count > 0)
					continue;

				var key = context.GetMangledName(declaration.Name, ns?.Name);
				if (!context.UnionTypes.TryGetValue(key, out var symbol) || !unions.TryAdd(key, symbol))
					throw new PackageException("ANALYSIS", $"Package union '{key}' has no unique bound declaration.");

				if (declaration.Visibility == Visibility.Public && !defaultability.TryAdd(key, symbol))
					throw new PackageException("ANALYSIS", $"Duplicate package type publication '{key}'.");
			}
		}

		return new PackageTypePublicationRequests(structures.ToImmutable(), defaultability.ToImmutable(), unions.ToImmutable());
	}
}

/// <summary>
/// Complete target-specific semantic metadata inventory for a verified
/// package producer. Every entry is realized from the same admitted module;
/// missing facts fail the publication rather than falling back to binding.
/// Archive I/O and language-level template serialization remain separate.
/// </summary>
internal sealed record EffectPublicationSubject(string Key, string ImplementationId, string Revision, string EffectiveSignature);

/// <summary>
/// Complete target-specific semantic metadata inventory for a verified
/// package producer. Every entry is realized from the same admitted module;
/// missing facts fail the publication rather than falling back to binding.
/// Archive I/O and language-level template serialization remain separate.
/// </summary>
internal sealed class VerifiedPackagePublication
{
	private VerifiedPackagePublication(ImmutableSortedDictionary<string, string> abiContracts,
		ImmutableDictionary<string, BoundDefaultArgument> callableDefaults, ImmutableDictionary<string, StructLayoutPlan> structLayouts,
		ImmutableDictionary<string, UnionLayoutPlan> unionLayouts, ImmutableDictionary<string, PackageApiDefaultability> defaultabilityCertificates,
		ImmutableArray<EffectPublicationSubject> effectSubjects)
	{
		AbiContracts = abiContracts;
		CallableDefaults = callableDefaults;
		StructLayouts = structLayouts;
		UnionLayouts = unionLayouts;
		DefaultabilityCertificates = defaultabilityCertificates;
		EffectSubjects = effectSubjects;
	}

	internal ImmutableSortedDictionary<string, string> AbiContracts { get; }
	internal ImmutableDictionary<string, BoundDefaultArgument> CallableDefaults { get; }
	internal ImmutableDictionary<string, StructLayoutPlan> StructLayouts { get; }
	internal ImmutableDictionary<string, UnionLayoutPlan> UnionLayouts { get; }
	internal ImmutableDictionary<string, PackageApiDefaultability> DefaultabilityCertificates { get; }
	internal ImmutableArray<EffectPublicationSubject> EffectSubjects { get; }

	/// <summary>
	/// Resolve all selected declaration contracts together. No source
	/// lookup, layout query or default evaluation is needed here.
	/// </summary>
	internal static VerifiedPackagePublication Capture(VerifiedModule module,
		IReadOnlyDictionary<string, FunctionSymbol> callables,
		IReadOnlyDictionary<string, (FunctionSymbol Declaration, int Index)> defaults, PackageTypePublicationRequests types)
	{
		module.ValidateForLink();
		var abiContracts = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		var effectSubjects = ImmutableArray.CreateBuilder<EffectPublicationSubject>();
		foreach (var (key, declaration) in callables)
		{
			if (!module.TryGetPublicationAbi(declaration, out var plan))
				throw new PackageException("ANALYSIS", $"Public callable '{key}' has no admitted local ABI receipt.");

			if (!plan.TryGetExternalContract(out var contract))
				throw new PackageException("ANALYSIS", $"Public callable '{key}' has no serializable ABI contract.");

			if (!module.TryGetPublicationBodyRevision(declaration, out var bodyRevision))
				throw new PackageException("ANALYSIS", $"Public callable '{key}' has no admitted verified body revision for effect publication.");

			abiContracts.Add(key, contract);
			effectSubjects.Add(new EffectPublicationSubject(key, key, bodyRevision, contract));
		}

		var callableDefaults = ImmutableDictionary.CreateBuilder<string, BoundDefaultArgument>(StringComparer.Ordinal);
		foreach (var (key, request) in defaults)
		{
			if (!module.TryGetPublicationDefaultArgument(request.Declaration, request.Index, out var argument)
				|| argument is null || !argument.HasValidPayload())
				throw new PackageException("ANALYSIS", $"Public parameter default '{key}' has no admitted declaration receipt.");

			callableDefaults.Add(key, argument);
		}

		var structLayouts = ImmutableDictionary.CreateBuilder<string, StructLayoutPlan>(StringComparer.Ordinal);
		foreach (var (key, symbol) in types.Structures)
		{
			if (!module.PhysicalContracts.TryGetStructPlan(symbol, out var plan))
				throw new PackageException("ANALYSIS", $"Package struct '{key}' has no admitted layout receipt.");

			structLayouts.Add(key, plan);
		}

		var unionLayouts = ImmutableDictionary.CreateBuilder<string, UnionLayoutPlan>(StringComparer.Ordinal);
		foreach (var (key, symbol) in types.Unions ?? ImmutableDictionary<string, UnionTypeSymbol>.Empty)
		{
			if (!module.PhysicalContracts.TryGetUnionPlan(symbol, out var plan))
				throw new PackageException("ANALYSIS", $"Package union '{key}' has no admitted layout receipt.");

			unionLayouts.Add(key, plan);
		}

		var certificates = ImmutableDictionary.CreateBuilder<string, PackageApiDefaultability>(StringComparer.Ordinal);
		foreach (var (key, symbol) in types.Defaultability)
		{
			if (!module.TryGetPublicationDefaultability(symbol, out var fact))
				throw new PackageException("ANALYSIS", $"Package type '{key}' has no admitted defaultability receipt.");

			certificates.Add(key, CreateCertificate(fact.State, fact.Reason));
		}

		module.ValidateForLink();
		return new VerifiedPackagePublication(abiContracts.ToImmutable(), callableDefaults.ToImmutable(),
			structLayouts.ToImmutable(), unionLayouts.ToImmutable(), certificates.ToImmutable(), effectSubjects.ToImmutable());
	}

	/// <summary>
	/// Preserve the existing three-state certificate encoding on both
	/// producer routes. Unknown must not acquire an eligible certificate.
	/// </summary>
	internal static PackageApiDefaultability CreateCertificate(DefaultabilityState state, string? reason)
	{
		var encoded = state switch
		{
			DefaultabilityState.Eligible => PackageApiDefaultability.Eligible,
			DefaultabilityState.Ineligible => PackageApiDefaultability.Ineligible,
			_ => PackageApiDefaultability.Unverified
		};
		return new PackageApiDefaultability
		{
			State = encoded,
			Reason = reason
		};
	}
}
