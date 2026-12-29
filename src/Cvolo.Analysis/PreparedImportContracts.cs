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
public sealed record PackageImplementationInput(
	string PackageId,
	string Version,
	string ArchiveFingerprint,
	string BitcodeFingerprint,
	string TargetTriple,
	int PointerBytes);

/// <summary>
/// Archive-reader-issued interface receipt. No implementation-specific
/// effect guarantees are carried across the package boundary.
/// </summary>
internal sealed class PackageArtifactAuthorization(
	PackageImplementationInput input,
	string apiFingerprint,
	IReadOnlyDictionary<string, string> abiContracts,
	IEnumerable<string> plainCallableKeys,
	IReadOnlyDictionary<string, PackageStructInterface> structures,
	IReadOnlyDictionary<string, string>? deferredSdkContracts = null,
	IReadOnlyList<PackageImplementationInput>? verifiedDependencies = null,
	bool? requiresHostedRuntime = null,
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

	/// <summary>
	/// Selected compiled implementation input for the authorized package.
	/// </summary>
	internal PackageImplementationInput Input { get; } = input;

	/// <summary>
	/// Canonical fingerprint of the archive API surface.
	/// </summary>
	internal string ApiFingerprint { get; } = apiFingerprint;

	/// <summary>
	/// Recorded ABI contracts keyed by callable contract key.
	/// </summary>
	internal ImmutableDictionary<string, string> AbiContracts { get; } = abiContracts.ToImmutableDictionary(StringComparer.Ordinal);

	/// <summary>
	/// Callable contract keys admitted by the plain interface fingerprint.
	/// </summary>
	internal ImmutableHashSet<string> PlainCallableKeys { get; } = plainCallableKeys.ToImmutableHashSet(StringComparer.Ordinal);

	/// <summary>
	/// Recorded plain struct interface contracts keyed by qualified name.
	/// </summary>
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

	/// <summary>
	/// Whether the producer requires the compiler-owned hosted runtime, or
	/// null when the receipt does not record hosted runtime demand.
	/// </summary>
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
			if (authorization.EffectTrustRecords is { } records)
			{
				if (records.Any(record => HasInvalidEffectTrustRecord(authorization, record)))
					throw new InvalidOperationException("Package effect trust record differs from the selected archive implementation or target.");
			}

			if (authorization.VerifiedDependencies is not { } dependencies)
				continue;

			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var dependency in dependencies)
			{
				var message = $"Package '{authorization.Input.PackageId}' has an unresolved or changed compiled dependency '{dependency.PackageId}'.";

				if (string.Equals(dependency.PackageId, authorization.Input.PackageId, StringComparison.OrdinalIgnoreCase))
					throw new InvalidOperationException(message);

				if (!seen.Add(dependency.PackageId))
					throw new InvalidOperationException(message);

				if (!selected.TryGetValue(dependency.PackageId, out var actual))
					throw new InvalidOperationException(message);

				if (actual.Input != dependency)
					throw new InvalidOperationException(message);
			}
		}
	}

	/// <summary>
	/// Checks whether an effect-summary trust record is closed and matches the
	/// selected package identity, version, and target facts.
	/// </summary>
	private static bool HasInvalidEffectTrustRecord(PackageArtifactAuthorization authorization,
		PackageEffectSummaryTrustRecord record)
	{
		if (record is not { IsClosed: true })
			return true;

		var artifact = record.Artifact;
		var input = authorization.Input;
		if (artifact.PackageId != input.PackageId)
			return true;

		if (artifact.Version != input.Version)
			return true;

		if (artifact.TargetTriple != input.TargetTriple)
			return true;

		return artifact.PointerBytes != input.PointerBytes;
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

		// <summary>
		// Recursively verifies the exact nominal or constructed struct layout
		// while tracking active and already-verified type identities.
		// </summary>
		bool Visit(StructTypeSymbol structure, AbiValuePlan? abi)
		{
			if (verified.Contains(structure.Identity))
				return true;

			if (!active.Add(structure.Identity))
				return false;

			if (!structure.IsLayoutComplete)
				return false;

			if (structure.HasDestructor)
				return false;

			if (structure.IsCanonicalFormatter)
				return false;

			if (structure.EmbeddedType is not null)
				return false;

			if (!physical.TryGetStorage(structure.Identity, out var receipt))
				return false;

			if (!ReferenceEquals(receipt.Symbol, structure))
				return false;

			if (receipt.Structure is not { } layout)
				return false;

			if (layout.Fields.Count != structure.StorageFields.Count)
				return false;

			if (structure.Identity.DeclarationKey is { Kind: NominalDeclarationKind.Struct } key)
			{
				if (key.Module != module)
					return false;

				if (!Structures.TryGetValue(key.QualifiedName, out var contract))
					return false;

				if (layout.Fingerprint != contract.LayoutFingerprint)
					return false;

				if (layout.CanonicalIdentity != contract.CanonicalLayoutIdentity)
					return false;
			}
			else
			{
				if (structure.Identity.ConstructedDefinition is not { DeclarationKey: { Kind: NominalDeclarationKind.Struct } definitionKey })
				{
					return false;
				}

				if (definitionKey.Module != module)
					return false;

				if (abi is { } value)
				{
					if (layout.Size != value.ObjectSize || layout.Alignment != value.RequiredAlignment)
						return false;
				}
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
internal sealed record PackageStructInterface(
	string ShapeFingerprint,
	string LayoutFingerprint,
	string? CanonicalLayoutIdentity,
	ImportedDefaultCertificate? Defaultability);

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

		if (_packageAuthorizations.TryGetValue(authorization.Input.PackageId, out var previous))
		{
			if (!ReferenceEquals(previous, authorization))
				throw new InvalidOperationException("Package authorization cannot change during binding.");
		}

		_packageAuthorizations[authorization.Input.PackageId] = authorization;
	}

	/// <summary>
	/// Registers the implementation selected by the package adapter before
	/// binding. A subsequent selection must use the same artifact and target.
	/// </summary>
	public void RegisterPackageImplementation(PackageImplementationInput implementation)
	{
		ArgumentNullException.ThrowIfNull(implementation);

		if (!HasCompatibleArtifactIdentity(implementation))
			throw new InvalidOperationException("Package implementation has no compatible target and artifact identity.");

		if (_selectedProducers.TryGetValue(implementation.PackageId, out var producer))
		{
			if (HasChangedProducer(producer, implementation))
				throw new InvalidOperationException("Package implementation differs from the selected producer.");
		}

		if (_packageImplementations.TryGetValue(implementation.PackageId, out var previous))
		{
			if (previous != implementation)
				throw new InvalidOperationException("Package implementation cannot change during binding.");
		}

		_packageImplementations[implementation.PackageId] = implementation;
	}

	/// <summary>
	/// Verifies that the implementation declares a non-empty package and archive
	/// identity for the current target and pointer width.
	/// </summary>
	private bool HasCompatibleArtifactIdentity(PackageImplementationInput implementation)
	{
		if (string.IsNullOrEmpty(implementation.PackageId))
			return false;

		if (string.IsNullOrEmpty(implementation.Version))
			return false;

		if (string.IsNullOrEmpty(implementation.ArchiveFingerprint))
			return false;

		if (string.IsNullOrEmpty(implementation.BitcodeFingerprint))
			return false;

		if (implementation.TargetTriple != Target.Triple)
			return false;

		return implementation.PointerBytes == Target.PointerBytes;
	}

	/// <summary>
	/// Checks whether a selected producer describes a different version or
	/// archive fingerprint than the implementation being registered.
	/// </summary>
	private static bool HasChangedProducer(PackageProducer producer, PackageImplementationInput implementation)
	{
		if (producer.Version != implementation.Version)
			return true;

		return !string.Equals(producer.ArtifactFingerprint, implementation.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Captures the complete producer and import metadata input, including
	/// source-backed units and declarations without executable bodies.
	/// </summary>
	internal PreparedImportContracts CapturePreparedImports()
	{
		return new PreparedImportContracts(this);
	}

	/// <summary>
	/// Immutable snapshot of producer, ownership, ABI, and package authorization
	/// facts captured when binding enters preparation.
	/// </summary>
	internal sealed class PreparedImportContracts
	{
		private readonly ImmutableDictionary<CompilationContext, PackageProducer> _producers;
		private readonly ImmutableDictionary<string, PackageProducer> _selected;
		private readonly ImmutableDictionary<CompilationContext, string> _ownership;
		private readonly ImmutableHashSet<CompilationContext> _layoutUnits;
		private readonly ImmutableDictionary<string, PackageImplementationInput> _implementations;
		private readonly ImmutableDictionary<string, PackageArtifactAuthorization> _authorizations;
		private readonly ImmutableDictionary<string, ImportedDefaultCertificate> _defaultCertificates;

		/// <summary>
		/// Captures an immutable snapshot of the context metadata and rejects a
		/// package implementation that disagrees with the selected producer.
		/// </summary>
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
				if (_selected.TryGetValue(input.PackageId, out var producer))
				{
					if (HasChangedProducer(producer, input))
						throw new InvalidOperationException("Prepared package implementation differs from the selected producer.");
				}
			}
		}

		/// <summary>
		/// Imported ABI contracts keyed by source context and qualified contract name.
		/// </summary>
		internal ImmutableDictionary<CompilationContext, IReadOnlyDictionary<string, string>> AbiContracts { get; }

		/// <summary>
		/// Imported ownership cannot be disguised as an omitted SDK source.
		/// </summary>
		internal bool HasProducerOwnership(CompilationContext file)
		{
			if (_producers.ContainsKey(file))
				return true;

			if (_ownership.ContainsKey(file))
				return true;

			if (AbiContracts.ContainsKey(file))
				return true;

			return _layoutUnits.Contains(file);
		}

		/// <summary>
		/// An API unit must belong to the archive-backed producer and use
		/// its actual persisted ABI contracts, not caller-supplied substitutes.
		/// </summary>
		internal bool TryGetAuthorization(CompilationUnitSyntax unit, out PackageArtifactAuthorization authorization)
		{
			authorization = null!;

			if (!_producers.TryGetValue(unit.Context, out var producer))
				return false;

			if (!_authorizations.TryGetValue(producer.PackageId, out var selected))
				return false;

			if (!_implementations.TryGetValue(producer.PackageId, out var implementation))
				return false;

			if (selected.Input != implementation)
				return false;

			if (producer.Version != implementation.Version)
				return false;

			if (!string.Equals(producer.ArtifactFingerprint, implementation.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			if (!AbiContracts.TryGetValue(unit.Context, out var contracts))
				return false;

			if (!Matches(selected.AbiContracts, contracts))
				return false;

			authorization = selected;

			return true;
		}

		/// <summary>
		/// Validates that a callable declaration belongs to an authorized archive
		/// unit and matches its recorded external ABI contract.
		/// </summary>
		internal bool TryGetCallableAuthorization(CompilationUnitSyntax unit, FunctionDeclarationSyntax declaration, AbiSignaturePlan abi,
			out PackageArtifactAuthorization authorization)
		{
			authorization = null!;

			if (!TryGetAuthorization(unit, out var selected))
				return false;

			var key = CallableAbiContractKey(unit.NamespaceDeclaration?.Name, declaration);
			if (!IsUnitAuthorized(selected, unit, declaration, key))
				return false;

			if (!selected.AbiContracts.TryGetValue(key, out var expected))
				return false;

			if (!abi.TryGetExternalContract(out var actual))
				return false;

			if (!string.Equals(expected, actual, StringComparison.Ordinal))
				return false;

			authorization = selected;

			return true;
		}

		/// <summary>
		/// Checks whether the archive fingerprints or plain callable keys admit the
		/// callable declaration's unit and exposure form.
		/// </summary>
		private static bool IsUnitAuthorized(PackageArtifactAuthorization selected, CompilationUnitSyntax unit,
			FunctionDeclarationSyntax declaration, string key)
		{
			if (selected.ApiUnitFingerprints.IsEmpty)
			{
				if (!selected.PlainCallableKeys.Contains(key))
					return false;

				return IsPlainCallable(declaration);
			}

			if (!selected.ApiUnitFingerprints.Contains(PackageApiUnitContract.Fingerprint(unit)))
				return false;

			if (declaration.GenericParameters.Count != 0)
				return false;

			return !declaration.HasBody;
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
				if (!authorization.ApiUnitFingerprints.Contains(PackageApiUnitContract.Fingerprint(unit)))
					return false;

				return members.All(IsFingerprintAuthorizedMember);
			}

			return members.All(IsPlainAuthorizedMember);

			// <summary>
			// Accepts unit members covered by a fingerprint, validating only struct
			// declarations that satisfy the sequential-layout shape predicate.
			// </summary>
			bool IsFingerprintAuthorizedMember(SyntaxNode member)
			{
				if (member is not StructDeclarationSyntax declaration)
					return true;

				if (declaration.GenericParameters.Count != 0)
					return true;

				if (declaration.EmbeddedType is not null)
					return true;

				if (!declaration.Attributes.All(attribute => attribute.Name == "SequentialLayout" && attribute.Arguments.Count == 0))
				{
					return true;
				}

				return MatchesStructDeclaration(unit, declaration, authorization, physical);
			}

			// <summary>
			// Accepts only plain public callables admitted by the plain key set and
			// struct declarations matching their recorded archive contract.
			// </summary>
			bool IsPlainAuthorizedMember(SyntaxNode member)
			{
				if (member is FunctionDeclarationSyntax function)
				{
					if (!IsPlainCallable(function))
						return false;

					return authorization.PlainCallableKeys.Contains(CallableAbiContractKey(unit.NamespaceDeclaration?.Name, function));
				}

				if (member is StructDeclarationSyntax structure)
					return MatchesStructDeclaration(unit, structure, authorization, physical);

				return false;
			}
		}

		/// <summary>
		/// Verifies that a source struct declaration matches its recorded archive
		/// shape, layout fingerprint, defaultability certificate, and physical fields.
		/// </summary>
		private bool MatchesStructDeclaration(CompilationUnitSyntax unit, StructDeclarationSyntax declaration,
			PackageArtifactAuthorization authorization, PreparedPhysicalContracts physical)
		{
			if (declaration.GenericParameters.Count != 0)
				return false;

			if (declaration.EmbeddedType is not null)
				return false;

			if (declaration.IsBuiltin)
				return false;

			if (declaration.Visibility != Visibility.Public)
				return false;

			if (declaration.Attributes.Any(attribute => attribute.Arguments.Count != 0 || attribute.Name != "SequentialLayout"))
			{
				return false;
			}

			var namespaceName = unit.NamespaceDeclaration?.Name;
			var qualifiedName = string.IsNullOrEmpty(namespaceName) ? declaration.Name : namespaceName + "." + declaration.Name;
			if (!authorization.Structures.TryGetValue(qualifiedName, out var contract))
				return false;

			var shapeFingerprint = DefaultabilityFingerprint.Struct(
				declaration.Name,
				declaration.EmbeddedType,
				declaration.Fields.Select(field => (field.Type, field.Name, field.Visibility.ToString())),
				declaration.Attributes.Select(attribute => attribute.Name));
			if (contract.ShapeFingerprint != shapeFingerprint)
				return false;

			if (contract.Defaultability != _defaultCertificates.GetValueOrDefault(qualifiedName))
				return false;

			var module = new PackageModuleKey(authorization.Input.PackageId, authorization.Input.Version);
			var matches = physical.Structures
				.Where(type => IsStructInModuleWithName(type, module, qualifiedName))
				.Take(2)
				.ToArray();
			if (matches.Length != 1)
				return false;

			var match = matches[0];
			if (!authorization.MatchesStruct(match, physical))
				return false;

			if (match.StorageFields.Count != declaration.Fields.Count)
				return false;

			if (match.IsSequentialLayout != declaration.Attributes.Any(attribute => attribute.Name == "SequentialLayout"))
			{
				return false;
			}

			for (var index = 0; index < declaration.Fields.Count; index++)
			{
				var field = declaration.Fields[index];
				var selected = match.StorageFields[index];
				if (selected.Name != field.Name)
					return false;

				if (selected.Visibility != field.Visibility)
					return false;

				if (!MatchesFieldType(field.Type, selected.Type, namespaceName, module))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Checks whether a physical struct belongs to the expected module and has
		/// the expected qualified type name.
		/// </summary>
		private static bool IsStructInModuleWithName(StructTypeSymbol type, PackageModuleKey module, string qualifiedName)
		{
			if (type.Identity.DeclarationKey is not { } key)
				return false;

			if (key.Module != module)
				return false;

			return key.QualifiedName == qualifiedName;
		}

		/// <summary>
		/// Match source field spelling against its already bound producer
		/// identity. A same-named type from another package or an alias is
		/// not sufficient to establish the archived field contract.
		/// </summary>
		private static bool MatchesFieldType(string spelling, TypeSymbol selected, string? namespaceName, PackageModuleKey module)
		{
			if (TypeSymbol.FromName(spelling) is { } primitive)
				return ReferenceEquals(primitive, selected);

			if (selected is not StructTypeSymbol)
				return false;

			if (selected.Identity.DeclarationKey is not { Kind: NominalDeclarationKind.Struct } key)
				return false;

			if (key.Module != module)
				return false;

			if (key.QualifiedName == spelling)
				return true;

			if (string.IsNullOrEmpty(namespaceName))
				return false;

			return key.QualifiedName == namespaceName + "." + spelling;
		}

		/// <summary>
		/// Checks that a public declaration has no body, generics, attributes, or
		/// custom calling modifiers and only carries plain default-free parameters.
		/// </summary>
		private static bool IsPlainCallable(FunctionDeclarationSyntax declaration)
		{
			if (declaration.HasBody)
				return false;

			if (declaration.GenericParameters.Count != 0)
				return false;

			if (declaration.Modifier is not (null or SafetyTier.Safe))
				return false;

			if (declaration.IsAssociated)
				return false;

			if (declaration.CallingConvention is not null)
				return false;

			if (declaration.Attributes.Count != 0)
				return false;

			if (declaration.Visibility != Visibility.Public)
				return false;

			return declaration.Parameters.All(IsPlainCallableParameter);
		}

		/// <summary>
		/// Checks that a callable parameter has no default value, imported default,
		/// or attached attribute.
		/// </summary>
		private static bool IsPlainCallableParameter(ParameterSyntax parameter)
		{
			if (parameter.DefaultValue is not null)
				return false;

			if (parameter.ImportedDefault is not null)
				return false;

			return parameter.Attributes.Count == 0;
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

		/// <summary>
		/// Captures the verified package closure and authorization receipts for
		/// final-link validation.
		/// </summary>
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
			if (!Matches(_producers, context._packageProducers))
				return false;

			if (!Matches(_selected, context._selectedProducers))
				return false;

			if (!Matches(_ownership, context.UnitPackageIds))
				return false;

			if (!_layoutUnits.SetEquals(context._unitsRequiringProducerLayouts))
				return false;

			if (!Matches(AbiContracts, context._importedAbiContracts))
				return false;

			if (!Matches(_implementations, context._packageImplementations))
				return false;

			if (!Matches(_authorizations, context._packageAuthorizations))
				return false;

			return Matches(_defaultCertificates, context.ImportedDefaultCertificates);
		}

		/// <summary>
		/// Checks that both maps contain the same number of entries and equal
		/// values for every expected key.
		/// </summary>
		private static bool Matches<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> expected, IReadOnlyDictionary<TKey, TValue> current)
			where TKey : notnull
		{
			if (expected.Count != current.Count)
				return false;

			return expected.All(MatchesPair);

			// <summary>
			// Verifies that the current map contains the expected key with an equal value.
			// </summary>
			bool MatchesPair(KeyValuePair<TKey, TValue> pair)
			{
				if (!current.TryGetValue(pair.Key, out var value))
					return false;

				return EqualityComparer<TValue>.Default.Equals(pair.Value, value);
			}
		}
	}
}
