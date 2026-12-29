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
/// <param name="Structures">
/// The package structure symbols keyed by publication identity.
/// </param>
/// <param name="Defaultability">
/// The defaultability symbols for public package types keyed by publication identity.
/// </param>
/// <param name="Unions">
/// The package union symbols keyed by publication identity when unions are present.
/// </param>
internal sealed record PackageTypePublicationRequests(
	ImmutableDictionary<string, StructTypeSymbol> Structures,
	ImmutableDictionary<string, TypeSymbol> Defaultability,
	ImmutableDictionary<string, UnionTypeSymbol>? Unions = null)
{
	/// <summary>
	/// Collects the package structures, unions, and public defaultability symbols bound for publication.
	/// </summary>
	/// <param name="context">
	/// The binding context supplying mangled names and bound symbols.
	/// </param>
	/// <param name="projectUnits">
	/// The compilation units included in the package project.
	/// </param>
	/// <returns>
	/// The captured type publication requests.
	/// </returns>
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
				if (!context.StructTypes.TryGetValue(key, out var symbol))
				{
					var message = $"Package struct '{key}' has no unique bound declaration.";

					throw new PackageException("ANALYSIS", message);
				}

				if (!structures.TryAdd(key, symbol))
				{
					var message = $"Package struct '{key}' has no unique bound declaration.";

					throw new PackageException("ANALYSIS", message);
				}

				if (declaration.Visibility == Visibility.Public)
				{
					if (!defaultability.TryAdd(key, symbol))
					{
						var message = $"Duplicate package type publication '{key}'.";

						throw new PackageException("ANALYSIS", message);
					}
				}
			}

			foreach (var declaration in members.OfType<UnionDeclarationSyntax>())
			{
				if (declaration.GenericParameters.Count > 0)
					continue;

				var key = context.GetMangledName(declaration.Name, ns?.Name);
				if (!context.UnionTypes.TryGetValue(key, out var symbol))
				{
					var message = $"Package union '{key}' has no unique bound declaration.";

					throw new PackageException("ANALYSIS", message);
				}

				if (!unions.TryAdd(key, symbol))
				{
					var message = $"Package union '{key}' has no unique bound declaration.";

					throw new PackageException("ANALYSIS", message);
				}

				if (declaration.Visibility == Visibility.Public)
				{
					if (!defaultability.TryAdd(key, symbol))
					{
						var message = $"Duplicate package type publication '{key}'.";

						throw new PackageException("ANALYSIS", message);
					}
				}
			}
		}

		return new PackageTypePublicationRequests(
			structures.ToImmutable(),
			defaultability.ToImmutable(),
			unions.ToImmutable());
	}
}

/// <summary>
/// Identifies one effect publication subject by publication key, implementation
/// identity, verified body revision, and effective signature.
/// </summary>
/// <param name="Key">
/// The publication key of the subject.
/// </param>
/// <param name="ImplementationId">
/// The implementation identity recorded for the subject.
/// </param>
/// <param name="Revision">
/// The verified body revision of the subject.
/// </param>
/// <param name="EffectiveSignature">
/// The effective signature text published for the subject.
/// </param>
internal sealed record EffectPublicationSubject(string Key, string ImplementationId, string Revision, string EffectiveSignature);

/// <summary>
/// Complete target-specific semantic metadata inventory for a verified
/// package producer. Every entry is realized from the same admitted module;
/// missing facts fail the publication rather than falling back to binding.
/// Archive I/O and language-level template serialization remain separate.
/// </summary>
internal sealed class VerifiedPackagePublication
{
	/// <summary>
	/// Creates the publication snapshot from already collected admission receipts.
	/// </summary>
	private VerifiedPackagePublication(
		ImmutableSortedDictionary<string, string> abiContracts,
		ImmutableDictionary<string, BoundDefaultArgument> callableDefaults,
		ImmutableDictionary<string, StructLayoutPlan> structLayouts,
		ImmutableDictionary<string, UnionLayoutPlan> unionLayouts,
		ImmutableDictionary<string, PackageApiDefaultability> defaultabilityCertificates,
		ImmutableArray<EffectPublicationSubject> effectSubjects)
	{
		AbiContracts = abiContracts;
		CallableDefaults = callableDefaults;
		StructLayouts = structLayouts;
		UnionLayouts = unionLayouts;
		DefaultabilityCertificates = defaultabilityCertificates;
		EffectSubjects = effectSubjects;
	}

	/// <summary>
	/// Gets the serialized ABI contracts keyed by callable publication key.
	/// </summary>
	internal ImmutableSortedDictionary<string, string> AbiContracts { get; }

	/// <summary>
	/// Gets the public callable default arguments keyed by publication key.
	/// </summary>
	internal ImmutableDictionary<string, BoundDefaultArgument> CallableDefaults { get; }

	/// <summary>
	/// Gets the admitted struct layout plans keyed by publication key.
	/// </summary>
	internal ImmutableDictionary<string, StructLayoutPlan> StructLayouts { get; }

	/// <summary>
	/// Gets the admitted union layout plans keyed by publication key.
	/// </summary>
	internal ImmutableDictionary<string, UnionLayoutPlan> UnionLayouts { get; }

	/// <summary>
	/// Gets the defaultability certificates keyed by public type publication key.
	/// </summary>
	internal ImmutableDictionary<string, PackageApiDefaultability> DefaultabilityCertificates { get; }

	/// <summary>
	/// Gets the effect publication subjects recorded for public callables.
	/// </summary>
	internal ImmutableArray<EffectPublicationSubject> EffectSubjects { get; }

	/// <summary>
	/// Resolve all selected declaration contracts together. No source
	/// lookup, layout query or default evaluation is needed here.
	/// </summary>
	/// <param name="module">
	/// The verified module supplying admission receipts for public declarations.
	/// </param>
	/// <param name="callables">
	/// The public callable declarations keyed by publication key.
	/// </param>
	/// <param name="defaults">
	/// The public parameter default requests keyed by publication key.
	/// </param>
	/// <param name="types">
	/// The type publication requests captured from the project declarations.
	/// </param>
	/// <returns>
	/// The complete publication snapshot for the verified module.
	/// </returns>
	internal static VerifiedPackagePublication Capture(
		VerifiedModule module,
		IReadOnlyDictionary<string, FunctionSymbol> callables,
		IReadOnlyDictionary<string, (FunctionSymbol Declaration, int Index)> defaults,
		PackageTypePublicationRequests types)
	{
		module.ValidateForLink();
		var abiContracts = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		var effectSubjects = ImmutableArray.CreateBuilder<EffectPublicationSubject>();

		foreach (var (key, declaration) in callables)
		{
			if (!module.TryGetPublicationAbi(declaration, out var plan))
			{
				var message = $"Public callable '{key}' has no admitted local ABI receipt.";

				throw new PackageException("ANALYSIS", message);
			}

			if (!plan.TryGetExternalContract(out var contract))
			{
				var message = $"Public callable '{key}' has no serializable ABI contract.";

				throw new PackageException("ANALYSIS", message);
			}

			if (!module.TryGetPublicationBodyRevision(declaration, out var bodyRevision))
			{
				var message = $"Public callable '{key}' has no admitted verified body revision for effect publication.";

				throw new PackageException("ANALYSIS", message);
			}

			abiContracts.Add(key, contract);
			effectSubjects.Add(new EffectPublicationSubject(key, key, bodyRevision, contract));
		}

		var callableDefaults = ImmutableDictionary.CreateBuilder<string, BoundDefaultArgument>(StringComparer.Ordinal);

		foreach (var (key, request) in defaults)
		{
			if (!module.TryGetPublicationDefaultArgument(request.Declaration, request.Index, out var argument))
			{
				var message = $"Public parameter default '{key}' has no admitted declaration receipt.";

				throw new PackageException("ANALYSIS", message);
			}

			if (argument is null || !argument.HasValidPayload())
			{
				var message = $"Public parameter default '{key}' has no admitted declaration receipt.";

				throw new PackageException("ANALYSIS", message);
			}

			callableDefaults.Add(key, argument);
		}

		var structLayouts = ImmutableDictionary.CreateBuilder<string, StructLayoutPlan>(StringComparer.Ordinal);

		foreach (var (key, symbol) in types.Structures)
		{
			if (!module.PhysicalContracts.TryGetStructPlan(symbol, out var plan))
			{
				var message = $"Package struct '{key}' has no admitted layout receipt.";

				throw new PackageException("ANALYSIS", message);
			}

			structLayouts.Add(key, plan);
		}

		var unionLayouts = ImmutableDictionary.CreateBuilder<string, UnionLayoutPlan>(StringComparer.Ordinal);

		foreach (var (key, symbol) in types.Unions ?? ImmutableDictionary<string, UnionTypeSymbol>.Empty)
		{
			if (!module.PhysicalContracts.TryGetUnionPlan(symbol, out var plan))
			{
				var message = $"Package union '{key}' has no admitted layout receipt.";

				throw new PackageException("ANALYSIS", message);
			}

			unionLayouts.Add(key, plan);
		}

		var certificates = ImmutableDictionary.CreateBuilder<string, PackageApiDefaultability>(StringComparer.Ordinal);

		foreach (var (key, symbol) in types.Defaultability)
		{
			if (!module.TryGetPublicationDefaultability(symbol, out var fact))
			{
				var message = $"Package type '{key}' has no admitted defaultability receipt.";

				throw new PackageException("ANALYSIS", message);
			}

			certificates.Add(key, CreateCertificate(fact.State, fact.Reason));
		}

		module.ValidateForLink();

		return new VerifiedPackagePublication(
			abiContracts.ToImmutable(),
			callableDefaults.ToImmutable(),
			structLayouts.ToImmutable(),
			unionLayouts.ToImmutable(),
			certificates.ToImmutable(),
			effectSubjects.ToImmutable());
	}

	/// <summary>
	/// Preserve the existing three-state certificate encoding on both
	/// producer routes. Unknown must not acquire an eligible certificate.
	/// </summary>
	/// <param name="state">
	/// The defaultability state from the admitted publication fact.
	/// </param>
	/// <param name="reason">
	/// The optional reason preserved with the certificate.
	/// </param>
	/// <returns>
	/// The encoded certificate preserving the three-state publication contract.
	/// </returns>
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
