using System.Collections.Immutable;
using Cvolo.Core.Diagnostics;
using Cvolo.Analysis.ABI;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// The selected precompiled package input. Digests identify bytes, not
/// the truth of semantic claims made by the producer. This transport
/// record is deliberately not an executable verification capability.
/// </summary>
public sealed record PackageImplementationInput(string PackageId, string Version, string ArchiveFingerprint,
	string BitcodeFingerprint, string TargetTriple, int PointerBytes);

/// <summary>
/// Archive-reader-issued interface receipt. No implementation-specific
/// effect guarantees are carried across the package boundary.
/// </summary>
internal sealed class PackageArtifactAuthorization(PackageImplementationInput input, string apiFingerprint, IReadOnlyDictionary<string, string> abiContracts, IEnumerable<string> plainCallableKeys)
{
	internal PackageImplementationInput Input { get; } = input;
	internal string ApiFingerprint { get; } = apiFingerprint;
	internal ImmutableDictionary<string, string> AbiContracts { get; } = abiContracts.ToImmutableDictionary(StringComparer.Ordinal);
	internal ImmutableHashSet<string> PlainCallableKeys { get; } = plainCallableKeys.ToImmutableHashSet(StringComparer.Ordinal);
}

public sealed partial class BindingContext
{
	private readonly Dictionary<string, PackageImplementationInput> _packageImplementations = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, PackageArtifactAuthorization> _packageAuthorizations = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Only the verified archive adapter may attach interface authority.
	/// Registration of an ordinary implementation input is insufficient.
	/// </summary>
	internal void RegisterAuthorizedPackage(PackageArtifactAuthorization authorization)
	{
		RegisterPackageImplementation(authorization.Input);
		if (_packageAuthorizations.TryGetValue(authorization.Input.PackageId, out var previous) && !ReferenceEquals(previous, authorization))
			throw new InvalidOperationException("Package authorization cannot change during binding.");

		_packageAuthorizations[authorization.Input.PackageId] = authorization;
	}

	/// <summary>
	/// Registers the implementation selected by the package adapter before
	/// binding. A subsequent selection must use the same artifact and target.
	/// </summary>
	public void RegisterPackageImplementation(PackageImplementationInput implementation)
	{
		ArgumentNullException.ThrowIfNull(implementation);
		if (string.IsNullOrEmpty(implementation.PackageId) || string.IsNullOrEmpty(implementation.Version)
			|| string.IsNullOrEmpty(implementation.ArchiveFingerprint) || string.IsNullOrEmpty(implementation.BitcodeFingerprint)
			|| implementation.TargetTriple != Target.Triple || implementation.PointerBytes != Target.PointerBytes)
			throw new InvalidOperationException("Package implementation has no compatible target and artifact identity.");

		if (_selectedProducers.TryGetValue(implementation.PackageId, out var producer)
			&& (producer.Version != implementation.Version || !string.Equals(producer.ArtifactFingerprint, implementation.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase)))
			throw new InvalidOperationException("Package implementation differs from the selected producer.");

		if (_packageImplementations.TryGetValue(implementation.PackageId, out var previous) && previous != implementation)
			throw new InvalidOperationException("Package implementation cannot change during binding.");

		_packageImplementations[implementation.PackageId] = implementation;
	}

	/// <summary>
	/// Captures the complete producer and import metadata input, including
	/// source-backed units and declarations without executable bodies.
	/// </summary>
	internal PreparedImportContracts CapturePreparedImports()
	{
		return new PreparedImportContracts(this);
	}

	internal sealed class PreparedImportContracts
	{
		private readonly ImmutableDictionary<CompilationContext, PackageProducer> _producers;
		private readonly ImmutableDictionary<string, PackageProducer> _selected;
		private readonly ImmutableDictionary<CompilationContext, string> _ownership;
		private readonly ImmutableHashSet<CompilationContext> _layoutUnits;
		private readonly ImmutableDictionary<string, PackageImplementationInput> _implementations;
		private readonly ImmutableDictionary<string, PackageArtifactAuthorization> _authorizations;

		internal PreparedImportContracts(BindingContext context)
		{
			_producers = context._packageProducers.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_selected = context._selectedProducers.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			_ownership = context.UnitPackageIds.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_layoutUnits = context._unitsRequiringProducerLayouts.ToImmutableHashSet<CompilationContext>(ReferenceEqualityComparer.Instance);
			AbiContracts = context._importedAbiContracts.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_implementations = context._packageImplementations.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			_authorizations = context._packageAuthorizations.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			foreach (var input in _implementations.Values)
			{
				if (_selected.TryGetValue(input.PackageId, out var producer)
					&& (producer.Version != input.Version || !string.Equals(producer.ArtifactFingerprint, input.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase)))
					throw new InvalidOperationException("Prepared package implementation differs from the selected producer.");
			}
		}

		internal ImmutableDictionary<CompilationContext, IReadOnlyDictionary<string, string>> AbiContracts { get; }

		/// <summary>
		/// An API unit must belong to the archive-backed producer and use
		/// its actual persisted ABI contracts, not caller-supplied substitutes.
		/// </summary>
		internal bool TryGetAuthorization(CompilationUnitSyntax unit, out PackageArtifactAuthorization authorization)
		{
			authorization = null!;
			if (!_producers.TryGetValue(unit.Context, out var producer)
				|| !_authorizations.TryGetValue(producer.PackageId, out var selected)
				|| !_implementations.TryGetValue(producer.PackageId, out var implementation)
				|| selected.Input != implementation || producer.Version != implementation.Version
				|| !string.Equals(producer.ArtifactFingerprint, implementation.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase)
				|| !AbiContracts.TryGetValue(unit.Context, out var contracts)
				|| !Matches(selected.AbiContracts, contracts))
				return false;

			authorization = selected;
			return true;
		}

		internal bool TryGetCallableAuthorization(CompilationUnitSyntax unit, FunctionDeclarationSyntax declaration, AbiSignaturePlan abi,
			out PackageArtifactAuthorization authorization)
		{
			var key = CallableAbiContractKey(unit.NamespaceDeclaration?.Name, declaration);
			return TryGetAuthorization(unit, out authorization)
				&& authorization.PlainCallableKeys.Contains(key) && IsPlainCallable(declaration)
				&& authorization.AbiContracts.TryGetValue(key, out var expected)
				&& abi.TryGetExternalContract(out var actual) && string.Equals(expected, actual, StringComparison.Ordinal);
		}

		/// <summary>
		/// Until all imported declaration families have an exact interface
		/// receipt, only plain function API units enter strict admission.
		/// </summary>
		internal bool AuthorizesPlainUnit(CompilationUnitSyntax unit)
		{
			if (!TryGetAuthorization(unit, out var authorization))
				return false;

			var members = unit.NamespaceDeclaration?.Members ?? unit.Members;
			return members.All(member => member is FunctionDeclarationSyntax declaration && IsPlainCallable(declaration)
				&& authorization.PlainCallableKeys.Contains(CallableAbiContractKey(unit.NamespaceDeclaration?.Name, declaration)));
		}

		private static bool IsPlainCallable(FunctionDeclarationSyntax declaration)
		{
			return !declaration.HasBody && declaration.GenericParameters.Count == 0
				&& declaration.Modifier is (null or SafetyTier.Safe) && !declaration.IsAssociated
				&& declaration.CallingConvention is null && declaration.Attributes.Count == 0
				&& declaration.Visibility == Visibility.Public
				&& declaration.Parameters.All(parameter => parameter.DefaultValue is null && parameter.ImportedDefault is null && parameter.Attributes.Count == 0);
		}

		/// <summary>
		/// The linker must consume exactly the frozen selection. It still
		/// independently checks the bytes at the actual consumption boundary.
		/// </summary>
		internal void ValidateImplementations(IEnumerable<PackageImplementationInput> implementations)
		{
			var actual = implementations.ToArray();
			if (actual.Length != _implementations.Count
				|| actual.Select(input => input.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actual.Length
				|| actual.Any(input => !_implementations.TryGetValue(input.PackageId, out var expected) || expected != input))
				throw new InvalidOperationException("Package implementation selection differs from the prepared compilation.");
		}

		/// <summary>
		/// Detects changed producer selection, unit ownership and immutable
		/// metadata publication before an existing preparation is consumed.
		/// </summary>
		internal bool MatchesCurrent(BindingContext context)
		{
			return Matches(_producers, context._packageProducers) && Matches(_selected, context._selectedProducers)
				&& Matches(_ownership, context.UnitPackageIds) && _layoutUnits.SetEquals(context._unitsRequiringProducerLayouts)
				&& Matches(AbiContracts, context._importedAbiContracts) && Matches(_implementations, context._packageImplementations)
				&& Matches(_authorizations, context._packageAuthorizations);
		}

		private static bool Matches<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> expected, IReadOnlyDictionary<TKey, TValue> current) where TKey : notnull
		{
			return expected.Count == current.Count && expected.All(pair => current.TryGetValue(pair.Key, out var value)
				&& EqualityComparer<TValue>.Default.Equals(pair.Value, value));
		}
	}
}
