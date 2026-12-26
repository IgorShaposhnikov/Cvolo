using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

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
internal sealed class PackageArtifactAuthorization(PackageImplementationInput input, string apiFingerprint, IReadOnlyDictionary<string, string> abiContracts, IEnumerable<string> plainCallableKeys,
	IReadOnlyDictionary<string, PackageStructInterface> structures, IReadOnlyDictionary<string, string>? deferredSdkContracts = null,
	IReadOnlyList<PackageImplementationInput>? verifiedDependencies = null, bool? requiresHostedRuntime = null,
	IReadOnlyList<PackageEffectSummaryTrustRecord>? effectTrustRecords = null,
	IEnumerable<string>? apiUnitFingerprints = null,
	IReadOnlyList<Link.RuntimeRequirement>? runtimeRequirements = null)
{
	/// <summary>
	/// Canonical structural fingerprints of the archive API units reconstructed
	/// from the persisted producer metadata. Empty for transitional receipts.
	/// </summary>
	internal ImmutableHashSet<string> ApiUnitFingerprints { get; } =
		apiUnitFingerprints?.ToImmutableHashSet(StringComparer.Ordinal) ?? ImmutableHashSet<string>.Empty;
	/// <summary>
	/// Exact exported effect-summary trust records captured from the archive
	/// metadata after producer/target/ABI/schema validation. Null means the
	/// producer supplied no trusted effect facts; it is not an empty effect set.
	/// </summary>
	internal ImmutableArray<PackageEffectSummaryTrustRecord>? EffectTrustRecords { get; } =
		effectTrustRecords?.ToImmutableArray();
	internal PackageImplementationInput Input { get; } = input;
	internal string ApiFingerprint { get; } = apiFingerprint;
	internal ImmutableDictionary<string, string> AbiContracts { get; } = abiContracts.ToImmutableDictionary(StringComparer.Ordinal);
	internal ImmutableHashSet<string> PlainCallableKeys { get; } = plainCallableKeys.ToImmutableHashSet(StringComparer.Ordinal);
	internal ImmutableDictionary<string, PackageStructInterface> Structures { get; } = structures.ToImmutableDictionary(StringComparer.Ordinal);

	/// <summary>
	/// The archive-issued target requirements are frozen at selection.
	/// Null denotes a transitional producer, not an empty requirement set.
	/// </summary>
	internal ImmutableDictionary<string, string>? DeferredSdkContracts { get; } = deferredSdkContracts?.ToImmutableDictionary(StringComparer.Ordinal);

	/// <summary>
	/// Producer-selected compiled dependencies and local compiler runtime
	/// demand. Missing inventory is unknown, not an empty dependency set.
	/// These interface facts do not establish implementation effects.
	/// </summary>
	internal ImmutableArray<PackageImplementationInput>? VerifiedDependencies { get; } = verifiedDependencies?.ToImmutableArray();
	internal bool? RequiresHostedRuntime { get; } = requiresHostedRuntime;

	/// <summary>
	/// Retained runtime hook requirements owned by this producer package.
	/// Null denotes a transitional receipt without the requirement inventory.
	/// </summary>
	internal ImmutableArray<Link.RuntimeRequirement>? RuntimeRequirements { get; } =
		runtimeRequirements?.ToImmutableArray();

	/// <summary>
	/// Every recorded dependency must resolve to the same compiled
	/// implementation, including dependencies of other selected packages.
	/// Legacy producers provide no such inventory and remain conservative.
	/// </summary>
	internal static void ValidateClosure(IEnumerable<PackageArtifactAuthorization> authorizations)
	{
		var selected = new Dictionary<string, PackageArtifactAuthorization>(StringComparer.OrdinalIgnoreCase);
		foreach (var authorization in authorizations)
		{
			if (!selected.TryAdd(authorization.Input.PackageId, authorization))
				throw new InvalidOperationException("Duplicate package in verified implementation closure.");
		}

		foreach (var authorization in selected.Values)
		{
			if (authorization.EffectTrustRecords is { } records
				&& records.Any(record => record is not { IsClosed: true }
					|| record.Artifact.PackageId != authorization.Input.PackageId
					|| record.Artifact.Version != authorization.Input.Version
					|| record.Artifact.TargetTriple != authorization.Input.TargetTriple
					|| record.Artifact.PointerBytes != authorization.Input.PointerBytes))
				throw new InvalidOperationException("Package effect trust record differs from the selected archive implementation or target.");

			if (authorization.VerifiedDependencies is not { } dependencies)
				continue;

			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var dependency in dependencies)
			{
				if (string.Equals(dependency.PackageId, authorization.Input.PackageId, StringComparison.OrdinalIgnoreCase)
					|| !seen.Add(dependency.PackageId) || !selected.TryGetValue(dependency.PackageId, out var actual) || actual.Input != dependency)
					throw new InvalidOperationException($"Package '{authorization.Input.PackageId}' has an unresolved or changed compiled dependency '{dependency.PackageId}'.");
			}
		}
	}

	/// <summary>
	/// Exact nominal producer identity and physical layout are required,
	/// not merely equal aggregate size and alignment in the ABI descriptor.
	/// Constructed generic templates have no single persisted nominal plan,
	/// so their concrete instance is checked against the expected ABI size,
	/// alignment and recursively admitted field types.
	/// </summary>
	internal bool MatchesStruct(StructTypeSymbol type, PreparedPhysicalContracts physical, AbiValuePlan? expected = null)
	{
		var module = new PackageModuleKey(Input.PackageId, Input.Version);
		var active = new HashSet<TypeIdentity>();
		var verified = new HashSet<TypeIdentity>();
		return Visit(type, expected);

		bool Visit(StructTypeSymbol structure, AbiValuePlan? abi)
		{
			if (verified.Contains(structure.Identity))
				return true;

			if (!active.Add(structure.Identity)
				|| !structure.IsLayoutComplete || structure.HasDestructor || structure.IsCanonicalFormatter || structure.EmbeddedType is not null
				|| !physical.TryGetStorage(structure.Identity, out var receipt) || !ReferenceEquals(receipt.Symbol, structure)
				|| receipt.Structure is not { } layout || layout.Fields.Count != structure.StorageFields.Count)
				return false;

			if (structure.Identity.DeclarationKey is { Kind: NominalDeclarationKind.Struct } key)
			{
				if (key.Module != module || !Structures.TryGetValue(key.QualifiedName, out var contract)
					|| layout.Fingerprint != contract.LayoutFingerprint || layout.CanonicalIdentity != contract.CanonicalLayoutIdentity)
					return false;
			}
			else if (structure.Identity.ConstructedDefinition is { DeclarationKey: { Kind: NominalDeclarationKind.Struct } definitionKey }
				&& definitionKey.Module == module)
			{
				if (abi is { } value && (layout.Size != value.ObjectSize || layout.Alignment != value.RequiredAlignment))
					return false;
			}
			else
			{
				return false;
			}

			foreach (var field in structure.StorageFields)
			{
				if (ScalarPrimitiveFacts.IsScalar(field.Type.Identity))
					continue;

				if (field.Type is not StructTypeSymbol nested || !Visit(nested, null))
					return false;
			}

			active.Remove(structure.Identity);
			verified.Add(structure.Identity);
			return true;
		}
	}
}

/// <summary>
/// The currently admitted plain struct interface, including the
/// producer defaultability certificate and complete layout identity.
/// </summary>
internal sealed record PackageStructInterface(string ShapeFingerprint, string LayoutFingerprint,
	string? CanonicalLayoutIdentity, ImportedDefaultCertificate? Defaultability);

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
		private readonly ImmutableDictionary<string, ImportedDefaultCertificate> _defaultCertificates;

		internal PreparedImportContracts(BindingContext context)
		{
			_producers = context._packageProducers.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_selected = context._selectedProducers.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			_ownership = context.UnitPackageIds.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_layoutUnits = context._unitsRequiringProducerLayouts.ToImmutableHashSet<CompilationContext>(ReferenceEqualityComparer.Instance);
			AbiContracts = context._importedAbiContracts.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_implementations = context._packageImplementations.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			_authorizations = context._packageAuthorizations.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			_defaultCertificates = context.ImportedDefaultCertificates.ToImmutableDictionary(StringComparer.Ordinal);
			foreach (var input in _implementations.Values)
			{
				if (_selected.TryGetValue(input.PackageId, out var producer)
					&& (producer.Version != input.Version || !string.Equals(producer.ArtifactFingerprint, input.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase)))
					throw new InvalidOperationException("Prepared package implementation differs from the selected producer.");
			}
		}

		internal ImmutableDictionary<CompilationContext, IReadOnlyDictionary<string, string>> AbiContracts { get; }

		/// <summary>
		/// Imported ownership cannot be disguised as an omitted SDK source.
		/// </summary>
		internal bool HasProducerOwnership(CompilationContext file)
		{
			return _producers.ContainsKey(file) || _ownership.ContainsKey(file) || AbiContracts.ContainsKey(file) || _layoutUnits.Contains(file);
		}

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
			authorization = null!;
			if (!TryGetAuthorization(unit, out var selected))
				return false;

			var key = CallableAbiContractKey(unit.NamespaceDeclaration?.Name, declaration);
			var unitAuthorized = selected.ApiUnitFingerprints.IsEmpty
				? selected.PlainCallableKeys.Contains(key) && IsPlainCallable(declaration)
				: selected.ApiUnitFingerprints.Contains(PackageApiUnitContract.Fingerprint(unit))
					&& declaration.GenericParameters.Count == 0 && !declaration.HasBody;
			if (!unitAuthorized || !selected.AbiContracts.TryGetValue(key, out var expected)
				|| !abi.TryGetExternalContract(out var actual) || !string.Equals(expected, actual, StringComparison.Ordinal))
				return false;

			authorization = selected;
			return true;
		}

		/// <summary>
		/// Only interface families with an exact archive-backed receipt may
		/// enter strict admission, including recursively detached producer structs.
		/// </summary>
		internal bool AuthorizesPlainUnit(CompilationUnitSyntax unit, PreparedPhysicalContracts physical)
		{
			if (!TryGetAuthorization(unit, out var authorization))
				return false;

			var members = unit.NamespaceDeclaration?.Members ?? unit.Members;
			if (!authorization.ApiUnitFingerprints.IsEmpty)
			{
				return authorization.ApiUnitFingerprints.Contains(PackageApiUnitContract.Fingerprint(unit))
					&& members.All(member => member switch
					{
						StructDeclarationSyntax declaration when declaration.GenericParameters.Count == 0
							&& declaration.EmbeddedType is null
							&& declaration.Attributes.All(attribute => attribute.Name == "SequentialLayout" && attribute.Arguments.Count == 0)
							=> MatchesStructDeclaration(unit, declaration, authorization, physical),
						_ => true
					});
			}

			return members.All(member => member switch
			{
				FunctionDeclarationSyntax declaration => IsPlainCallable(declaration)
					&& authorization.PlainCallableKeys.Contains(CallableAbiContractKey(unit.NamespaceDeclaration?.Name, declaration)),
				StructDeclarationSyntax declaration => MatchesStructDeclaration(unit, declaration, authorization, physical),
				_ => false
			});
		}

		private bool MatchesStructDeclaration(CompilationUnitSyntax unit, StructDeclarationSyntax declaration,
			PackageArtifactAuthorization authorization, PreparedPhysicalContracts physical)
		{
			if (declaration.GenericParameters.Count != 0 || declaration.EmbeddedType is not null || declaration.IsBuiltin
				|| declaration.Visibility != Visibility.Public
				|| declaration.Attributes.Any(attribute => attribute.Arguments.Count != 0 || attribute.Name != "SequentialLayout"))
				return false;

			var ns = unit.NamespaceDeclaration?.Name;
			var name = string.IsNullOrEmpty(ns) ? declaration.Name : ns + "." + declaration.Name;
			if (!authorization.Structures.TryGetValue(name, out var contract)
				|| contract.ShapeFingerprint != DefaultabilityFingerprint.Struct(declaration.Name, declaration.EmbeddedType,
					declaration.Fields.Select(field => (field.Type, field.Name, field.Visibility.ToString())),
					declaration.Attributes.Select(attribute => attribute.Name))
				|| contract.Defaultability != _defaultCertificates.GetValueOrDefault(name))
				return false;

			var module = new PackageModuleKey(authorization.Input.PackageId, authorization.Input.Version);
			var matches = physical.Structures.Where(type => type.Identity.DeclarationKey is { } key
				&& key.Module == module && key.QualifiedName == name).Take(2).ToArray();
			if (matches.Length != 1 || !authorization.MatchesStruct(matches[0], physical)
				|| matches[0].StorageFields.Count != declaration.Fields.Count
				|| matches[0].IsSequentialLayout != declaration.Attributes.Any(attribute => attribute.Name == "SequentialLayout"))
				return false;

			for (var index = 0; index < declaration.Fields.Count; index++)
			{
				var field = declaration.Fields[index];
				var selected = matches[0].StorageFields[index];
				if (selected.Name != field.Name || selected.Visibility != field.Visibility
					|| !MatchesFieldType(field.Type, selected.Type, ns, module))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Match source field spelling against its already bound producer
		/// identity. A same-named type from another package or an alias is
		/// not sufficient to establish the archived field contract.
		/// </summary>
		private static bool MatchesFieldType(string spelling, TypeSymbol selected, string? ns, PackageModuleKey module)
		{
			if (TypeSymbol.FromName(spelling) is { } primitive)
				return ReferenceEquals(primitive, selected);

			if (selected is not StructTypeSymbol || selected.Identity.DeclarationKey is not { Kind: NominalDeclarationKind.Struct } key
				|| key.Module != module)
				return false;

			return key.QualifiedName == spelling || !string.IsNullOrEmpty(ns) && key.QualifiedName == ns + "." + spelling;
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
			VerifiedPackageInputs.ValidateImplementationSelection(_implementations, implementations);
		}

		/// <summary>
		/// Captures the complete selected compiled input inventory only
		/// after verifying each archive authorization and dependency edge.
		/// </summary>
		internal ImmutableArray<PackageImplementationInput> CaptureVerifiedClosure()
		{
			return CaptureVerifiedInputs().Implementations;
		}

		internal VerifiedPackageInputs CaptureVerifiedInputs()
		{
			return VerifiedPackageInputs.Capture(_implementations, _authorizations);
		}

		/// <summary>
		/// All retained compiled producers must explicitly report that they
		/// have no compiler-owned hosted runtime demand. Unknown is rejected.
		/// </summary>
		internal void ValidateFreestanding()
		{
			CaptureVerifiedInputs().ValidateFreestanding();
		}

		/// <summary>
		/// Require the exact archive-issued receipts registered before binding.
		/// An independently substituted receipt cannot authorize a final link.
		/// </summary>
		internal void ValidateAuthorizations(IEnumerable<PackageArtifactAuthorization> authorizations)
		{
			VerifiedPackageInputs.ValidateAuthorizationSelection(_implementations, _authorizations, authorizations);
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
				&& Matches(_authorizations, context._packageAuthorizations) && Matches(_defaultCertificates, context.ImportedDefaultCertificates);
		}

		private static bool Matches<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> expected, IReadOnlyDictionary<TKey, TValue> current) where TKey : notnull
		{
			return expected.Count == current.Count && expected.All(pair => current.TryGetValue(pair.Key, out var value)
				&& EqualityComparer<TValue>.Default.Equals(pair.Value, value));
		}
	}
}
