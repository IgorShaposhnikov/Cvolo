using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;
using Cvolo.Core.Layout;

namespace Cvolo.Packaging;

/// <summary>
/// Authoritative struct layouts for one published target slice. The producer computes these from
/// its bound compilation; the consumer validates them before trusting any imported ABI type.
/// </summary>
public sealed class PackageApiTargetLayout
{
	/// <summary>
	/// One exact transitive compiled dependency identity recorded in a
	/// verified package effect-summary trust record.
	/// </summary>
	public sealed record PackageEffectDependencyPublication
	{
		public string PackageId { get; init; } = string.Empty;
		public string Version { get; init; } = string.Empty;
		public string ArchiveFingerprint { get; init; } = string.Empty;
		public string BitcodeFingerprint { get; init; } = string.Empty;
		public string TargetTriple { get; init; } = string.Empty;
		public int PointerBytes { get; init; }
		public string ImplementationRevision { get; init; } = string.Empty;
		public int EffectSchemaRevision { get; init; }

		internal bool IsClosed => !string.IsNullOrWhiteSpace(PackageId) && !string.IsNullOrWhiteSpace(Version)
			&& VerifiedPublicationBoundary.IsDigest(ArchiveFingerprint) && VerifiedPublicationBoundary.IsDigest(BitcodeFingerprint)
			&& !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes > 0
			&& !string.IsNullOrWhiteSpace(ImplementationRevision)
			&& EffectSchemaRevision == EffectTrustEvidence.CurrentSchemaRevision;
	}

	/// <summary>
	/// Persisted versioned trust record for one exported callable effect summary.
	/// Digests identify facts and artifact bytes; consumers still validate exact
	/// producer, target/ABI, schema revision and dependency closure and never
	/// accept the record as a local MIR proof.
	/// </summary>
	public sealed record PackageEffectSummaryPublication
	{
		public int RecordVersion { get; init; }
		public string SubjectImplementation { get; init; } = string.Empty;
		public string SubjectRevision { get; init; } = string.Empty;
		public string EffectiveSignature { get; init; } = string.Empty;
		public string PackageId { get; init; } = string.Empty;
		public string Version { get; init; } = string.Empty;
		public string ArchiveFingerprint { get; init; } = string.Empty;
		public string BitcodeFingerprint { get; init; } = string.Empty;
		public string TargetTriple { get; init; } = string.Empty;
		public int PointerBytes { get; init; }
		public int AbiRevision { get; init; }
		public int EffectSchemaRevision { get; init; }
		public string SemanticPolicyRevision { get; init; } = string.Empty;
		public string OwnershipPolicyRevision { get; init; } = string.Empty;
		public string TrustAuthority { get; init; } = string.Empty;
		public string ProofDigest { get; init; } = string.Empty;
		public bool OutcomesExhaustive { get; init; }
		public IReadOnlyList<string> Outcomes { get; init; } = [];
		public IReadOnlyList<PackageEffectDependencyPublication> Dependencies { get; init; } = [];

		internal bool IsClosed => RecordVersion == EffectTrustEvidence.CurrentRecordVersion
			&& !string.IsNullOrWhiteSpace(SubjectImplementation)
			&& !string.IsNullOrWhiteSpace(SubjectRevision)
			&& !string.IsNullOrWhiteSpace(EffectiveSignature)
			&& !string.IsNullOrWhiteSpace(PackageId)
			&& !string.IsNullOrWhiteSpace(Version)
			&& VerifiedPublicationBoundary.IsDigest(ArchiveFingerprint)
			&& VerifiedPublicationBoundary.IsDigest(BitcodeFingerprint)
			&& !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes > 0 && AbiRevision > 0
			&& EffectSchemaRevision == EffectTrustEvidence.CurrentSchemaRevision
			&& string.Equals(SemanticPolicyRevision, CurrentSemanticPolicyRevision, StringComparison.Ordinal)
			&& string.Equals(OwnershipPolicyRevision, CurrentOwnershipPolicyRevision, StringComparison.Ordinal)
			&& Enum.TryParse<EffectTrustAuthority>(TrustAuthority, ignoreCase: false, out var authority)
			&& authority is not (EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract)
			&& VerifiedPublicationBoundary.IsDigest(ProofDigest) && ProofDigest != new string('0', 64)
			&& Outcomes is { Count: > 0 }
			&& Outcomes.All(outcome => !string.IsNullOrWhiteSpace(outcome))
			&& Dependencies is not null && Dependencies.All(dependency => dependency is not null && dependency.IsClosed)
			&& Dependencies.Select(dependency => dependency.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Dependencies.Count;
	}

	/// <summary>
	/// Canonical LLVM triple of the slice this layout set belongs to.
	/// </summary>
	public string Target { get; init; } = string.Empty;

	/// <summary>
	/// Native pointer width of the slice this layout set belongs to.
	/// </summary>
	public int PointerBytes { get; init; }

	/// <summary>
	/// Independent revision of the physical layout rules used by the producer.
	/// </summary>
	public int? LayoutRevision { get; init; }

	public IReadOnlyList<PackageStructLayout> StructLayouts { get; init; } = [];

	public IReadOnlyList<PackageUnionLayout> UnionLayouts { get; init; } = [];

	/// <summary>
	/// Versioned callable transport descriptors for this particular target slice.
	/// </summary>
	public int? AbiRevision { get; init; }
	public IReadOnlyDictionary<string, string> AbiContracts { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

	/// <summary>
	/// Versioned SDK interface requirements for the selected bitcode.
	/// Null preserves the distinction from a transitional producer.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public IReadOnlyDictionary<string, string>? DeferredSdkContracts { get; init; }

	/// <summary>
	/// Exact compiled inputs of the verified producer and its local hosted
	/// runtime demand, not a public hook ABI or an effect certificate.
	/// All three fields are absent for transitional producers.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? VerifiedClosureRevision { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public IReadOnlyList<PackageImplementationInput>? VerifiedDependencies { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? RequiresHostedRuntime { get; init; }
	/// <summary>
	/// Retained runtime hook requirements produced by this slice. Producers
	/// record requirements only and never select or bake an application provider.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public IReadOnlyList<PackageRuntimeRequirement>? RuntimeRequirements { get; init; }

	/// <summary>
	/// Toolchain ABI mode participating in this slice's target compatibility
	/// fingerprint. Defaults to the standard mode for existing publications.
	/// </summary>
	public string AbiMode { get; init; } = Cvolo.Analysis.Layout.TargetAbiMode.StandardName;

	/// <summary>
	/// Storage size of a Unicode scalar character on this target slice.
	/// </summary>
	public int CharStorageBytes { get; init; } = CurrentCharStorageBytes;

	/// <summary>
	/// Storage size of a raw target character on this target slice.
	/// </summary>
	public int NCharStorageBytes { get; init; } = CurrentNCharStorageBytes;

	/// <summary>
	/// Target plain-character signedness reported for raw character ABI
	/// conversions. It is persisted rather than inferred from the host.
	/// </summary>
	public string NCharSignedness { get; init; } = Cvolo.Analysis.Layout.TargetCharSignedness.Unspecified.ToString();

	/// <summary>
	/// Identifier of the immutable UTF-8 string representation persisted by
	/// this target slice. Consumers reject a slice with a different contract.
	/// </summary>
	public string StringAbi { get; init; } = CurrentStringAbi;

	/// <summary>
	/// Explicit publication contract authority. Verified MIR metadata uses
	/// <see cref="VerifiedPublicationMode"/>; the preliminary source route
	/// stamps <see cref="LegacyPublicationMode"/> so consumers can distinguish
	/// its non-cutover status. Transitional archives may omit the field.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? PublicationMode { get; init; }

	/// <summary>
	/// Revision of the external publication contract metadata schema.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? VerifiedContractRevision { get; init; }
	/// <summary>
	/// Revision of the external effect-closure metadata schema.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? VerifiedEffectRevision { get; init; }
	/// <summary>
	/// Digest of the exact target, layout, and ABI envelope persisted in this slice.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? VerifiedTargetDigest { get; init; }
	/// <summary>
	/// Digest of the persisted callable ABI revision and contract dictionary.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? VerifiedAbiDigest { get; init; }
	/// <summary>
	/// Digest of the exact persisted dependency and SDK effect closure.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? VerifiedEffectDigest { get; init; }
	/// <summary>
	/// Digest of the exact persisted runtime hook requirements and their
	/// versioned hook imports and type identities.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? VerifiedRuntimeDigest { get; init; }
	/// <summary>
	/// Persisted per-subject effect summary trust records. Present only for
	/// verified publications; legacy source output cannot mint these records.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public IReadOnlyList<PackageEffectSummaryPublication>? VerifiedEffectSummaries { get; init; }
	/// <summary>
	/// Publication authority stamped by a verified MIR producer.
	/// </summary>
	public const string VerifiedPublicationMode = VerifiedPublicationBoundary.VerifiedMode;
	/// <summary>
	/// Publication authority stamped by the gated legacy source producer.
	/// </summary>
	public const string LegacyPublicationMode = VerifiedPublicationBoundary.LegacyMode;
	/// <summary>
	/// Current verified closure inventory revision.
	/// </summary>
	public const int CurrentVerifiedClosureRevision = 1;
	/// <summary>
	/// Current verified external contract metadata revision.
	/// </summary>
	public const int CurrentVerifiedContractRevision = VerifiedPublicationBoundary.ContractRevision;
	/// <summary>
	/// Current verified effect-closure metadata revision.
	/// </summary>
	public const int CurrentVerifiedEffectRevision = VerifiedPublicationBoundary.EffectRevision;
	public const string CurrentSemanticPolicyRevision = "inc11.7.effect-summary.v1";
	public const string CurrentOwnershipPolicyRevision = "mir.ownership-flow.v1";
	/// <summary>Current storage size of Unicode scalar <c>char</c> values.</summary>
	public const int CurrentCharStorageBytes = 4;
	/// <summary>Current storage size of raw target <c>nchar</c> values.</summary>
	public const int CurrentNCharStorageBytes = 1;
	/// <summary>Current persistent UTF-8 string representation contract.</summary>
	public const string CurrentStringAbi = "utf8-header-nul.v1";

	/// <summary>
	/// Producer-side plans. Never persisted; the projected DTOs above are.
	/// </summary>
	[JsonIgnore]
	public IReadOnlyDictionary<string, StructLayoutPlan>? ProducerPlans { get; init; }

	[JsonIgnore]
	public IReadOnlyDictionary<string, UnionLayoutPlan>? ProducerUnionPlans { get; init; }

	public static PackageApiTargetLayout FromProducer(IReadOnlyList<PackageApiUnit> units, PackageApiTargetLayout source)
	{
		if (string.IsNullOrWhiteSpace(source.Target))
			throw Invalid("target triple is missing");
		if (source.PointerBytes <= 0)
			throw Invalid("pointer width is invalid");
		if (source.LayoutRevision != LayoutCompatibility.CurrentRevision)
			throw Invalid($"layout revision {source.LayoutRevision?.ToString() ?? "missing"} is not the producer revision");
		ValidateTargetRepresentation(source);

		// Producer publication is always current verified format. Callers that
		// assemble durable layout source without optional closure inventory still
		// receive the complete verified publication fields and computed digests.
		var normalized = new PackageApiTargetLayout
		{
			Target = source.Target,
			PointerBytes = source.PointerBytes,
			LayoutRevision = source.LayoutRevision,
			StructLayouts = source.StructLayouts,
			UnionLayouts = source.UnionLayouts,
			AbiRevision = source.AbiRevision,
			AbiContracts = source.AbiContracts,
			DeferredSdkContracts = source.DeferredSdkContracts ?? new Dictionary<string, string>(StringComparer.Ordinal),
			VerifiedClosureRevision = source.VerifiedClosureRevision ?? CurrentVerifiedClosureRevision,
			VerifiedDependencies = source.VerifiedDependencies ?? [],
			RequiresHostedRuntime = source.RequiresHostedRuntime ?? false,
			RuntimeRequirements = source.RuntimeRequirements?.ToArray(),
			AbiMode = string.IsNullOrWhiteSpace(source.AbiMode) ? Cvolo.Analysis.Layout.TargetAbiMode.StandardName : source.AbiMode,
			CharStorageBytes = source.CharStorageBytes,
			NCharStorageBytes = source.NCharStorageBytes,
			NCharSignedness = source.NCharSignedness,
			StringAbi = source.StringAbi,
			PublicationMode = VerifiedPublicationMode,
			VerifiedContractRevision = source.VerifiedContractRevision ?? CurrentVerifiedContractRevision,
			VerifiedEffectRevision = source.VerifiedEffectRevision ?? CurrentVerifiedEffectRevision,
			VerifiedEffectSummaries = source.VerifiedEffectSummaries ?? [],
			ProducerPlans = source.ProducerPlans,
			ProducerUnionPlans = source.ProducerUnionPlans,
		};
		normalized.ValidateAbiContracts(units);
		normalized.ValidateSdkContracts();
		normalized.ValidatePublishedBoundary(requireDigests: false);

		var result = new List<PackageStructLayout>();
		var unionResult = new List<PackageUnionLayout>();

		foreach (var unit in units)
		{
			string Qualified(string name) => string.IsNullOrEmpty(unit.Namespace) ? name : $"{unit.Namespace}.{name}";
			foreach (var type in unit.Structs.Where(type => type.GenericParameters.Count == 0))
			{
				var qualified = Qualified(type.Name);
				if (source.ProducerPlans is null || !source.ProducerPlans.TryGetValue(qualified, out var plan))
				{
					throw Invalid($"producer did not compute a plan for '{qualified}'");
				}

				var identity = PackageApiMetadata.ComputeStructFingerprint(type.Name, type.EmbeddedType, type.Fields, type.Attributes);
				result.Add(PackageStructLayout.From(qualified, identity, plan));
			}

			foreach (var type in unit.Unions.Where(type => type.GenericParameters.Count == 0))
			{
				var qualified = Qualified(type.Name);
				if (source.ProducerUnionPlans is null || !source.ProducerUnionPlans.TryGetValue(qualified, out var plan))
				{
					throw UnionInvalid($"producer did not compute a union plan for '{qualified}'");
				}

				var identity = PackageApiMetadata.ComputeUnionFingerprint(type.Name, type.IsUnsafe, type.Fields, type.Attributes);
				unionResult.Add(PackageUnionLayout.From(qualified, identity, plan));
			}
		}

		// Verified publication is the only current producer format. Every target slice
		// records exact target/layout/ABI/closure/effect digests.
		var published = new PackageApiTargetLayout
		{
			Target = normalized.Target,
			PointerBytes = normalized.PointerBytes,
			LayoutRevision = normalized.LayoutRevision,
			StructLayouts = result,
			UnionLayouts = unionResult,
			AbiRevision = normalized.AbiRevision,
			AbiContracts = normalized.AbiContracts,
			DeferredSdkContracts = normalized.DeferredSdkContracts,
			VerifiedClosureRevision = normalized.VerifiedClosureRevision,
			VerifiedDependencies = normalized.VerifiedDependencies?.ToArray(),
			RequiresHostedRuntime = normalized.RequiresHostedRuntime,
			RuntimeRequirements = normalized.RuntimeRequirements?.ToArray(),
			AbiMode = normalized.AbiMode,
			CharStorageBytes = normalized.CharStorageBytes,
			NCharStorageBytes = normalized.NCharStorageBytes,
			NCharSignedness = normalized.NCharSignedness,
			StringAbi = normalized.StringAbi,
			PublicationMode = normalized.PublicationMode,
			VerifiedContractRevision = normalized.VerifiedContractRevision,
			VerifiedEffectRevision = normalized.VerifiedEffectRevision,
			VerifiedEffectSummaries = normalized.VerifiedEffectSummaries?.ToArray(),
			VerifiedTargetDigest = ComputeVerifiedTargetDigest(normalized.Target, normalized.PointerBytes, normalized.LayoutRevision,
				normalized.AbiRevision, normalized.AbiMode, normalized.CharStorageBytes, normalized.NCharStorageBytes,
				normalized.NCharSignedness, normalized.StringAbi, result, unionResult),
			VerifiedAbiDigest = ComputeVerifiedAbiDigest(normalized.AbiRevision, normalized.AbiContracts),
			VerifiedEffectDigest = ComputeVerifiedEffectDigest(normalized.VerifiedClosureRevision, normalized.VerifiedContractRevision,
				normalized.VerifiedEffectRevision, normalized.RequiresHostedRuntime, normalized.VerifiedDependencies,
				normalized.DeferredSdkContracts, normalized.VerifiedEffectSummaries),
			VerifiedRuntimeDigest = ComputeVerifiedRuntimeDigest(normalized.RuntimeRequirements),
		};
		published.ValidatePublishedBoundary(requireDigests: true);
		return published;
	}

	/// <summary>
	/// Validates the persisted facts against the serialized API shape and materializes the same
	/// plan objects the producer used. No layout is ever recomputed on the consumer side.
	/// </summary>
	public IReadOnlyDictionary<string, StructLayoutPlan> Resolve(
		IReadOnlyList<PackageApiUnit> units,
		string targetDisplay,
		int pointerBytes)
	{
		if (LayoutRevision is null)
		{
			throw new PackageException(
				PackageDiagnosticIds.MissingLayoutRevision,
				$"Precompiled layout metadata for '{Target}' has no revision.",
				$"Expected layout revision {LayoutCompatibility.CurrentRevision}. Rebuild the package.");
		}

		if (!LayoutCompatibility.IsSupported(LayoutRevision.Value))
		{
			throw new PackageException(
				PackageDiagnosticIds.UnsupportedLayoutRevision,
				$"Layout revision {LayoutRevision.Value} for '{Target}' is not supported.",
				$"This compiler supports revisions {LayoutCompatibility.MinimumRevision} through {LayoutCompatibility.MaximumRevision}.");
		}

		if (!string.Equals(Target, targetDisplay, StringComparison.Ordinal) || PointerBytes != pointerBytes)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutTargetMismatch,
				$"Layout metadata targets '{Target}' with {PointerBytes}-byte pointers; consumer target is '{targetDisplay}' with {pointerBytes}-byte pointers.",
				"Rebuild the package for the consumer target.");
		}

		ValidateAbiContracts(units);
		ValidateSdkContracts();
		ValidateVerifiedClosure();

		var structs = new Dictionary<string, (PackageApiStruct Type, string? Namespace)>(StringComparer.Ordinal);
		foreach (var unit in units)
		{
			string Qualified(string name) => string.IsNullOrEmpty(unit.Namespace) ? name : $"{unit.Namespace}.{name}";
			foreach (var type in unit.Structs)
			{
				structs[Qualified(type.Name)] = (type, unit.Namespace);
			}
		}

		var concrete = structs.Where(entry => entry.Value.Type.GenericParameters.Count == 0)
			.ToDictionary(entry => entry.Key, entry => entry.Value.Type, StringComparer.Ordinal);
		if (StructLayouts.Count == 0)
		{
			if (concrete.Count > 0)
			{
				throw Invalid($"target '{Target}' has API structs but no persisted layouts");
			}

			return new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		}

		var result = new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		foreach (var layout in StructLayouts)
		{
			layout.ValidateSelf();
			if (!string.Equals(layout.Target, targetDisplay, StringComparison.Ordinal) || layout.PointerBytes != pointerBytes)
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutTargetMismatch,
					$"Layout for '{layout.Name}' targets '{layout.Target}' with {layout.PointerBytes}-byte pointers.",
					$"Consumer target is '{targetDisplay}' with {pointerBytes}-byte pointers.");
			}

			if (!result.TryAdd(layout.Name, layout.ToPlan()))
			{
				throw Invalid($"duplicate layout for '{layout.Name}'");
			}

			if (!structs.TryGetValue(layout.Name, out var shape))
			{
				throw Identity($"persisted layout '{layout.Name}' has no matching API struct");
			}

			var type = shape.Type;
			if (type.GenericParameters.Count > 0)
			{
				throw Invalid($"persisted layout '{layout.Name}' refers to a generic template");
			}

			var identity = PackageApiMetadata.ComputeStructFingerprint(type.Name, type.EmbeddedType, type.Fields, type.Attributes);
			if (!string.Equals(layout.CanonicalIdentity, identity, StringComparison.Ordinal))
			{
				throw Identity($"persisted layout '{layout.Name}' does not match its canonical type shape");
			}

			VerifyFieldShape(layout, type, shape.Namespace);
		}

		foreach (var name in concrete.Keys)
		{
			if (!result.ContainsKey(name))
				throw Invalid($"API struct '{name}' has no persisted layout");
		}

		return result;
	}

	/// <summary>
	/// Rejects unsupported descriptor revisions before imported layout facts are published.
	/// Semantic comparison against reconstructed callable symbols is performed separately.
	/// </summary>
	private void ValidateAbiContracts(IReadOnlyList<PackageApiUnit> units)
	{
		if (AbiRevision != Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision)
			throw Invalid($"missing or unsupported callable ABI revision {AbiRevision}; rebuild the package");

		var expected = units.SelectMany(unit => unit.Functions
			.Where(function => function.GenericParameters.Count == 0)
			.Select(function => Cvolo.Analysis.BindingContext.CallableAbiContractKey(unit.Namespace, function.Name, function.Parameters.Select(parameter => parameter.Type))))
			.ToHashSet(StringComparer.Ordinal);

		if (!expected.SetEquals(AbiContracts.Keys))
			throw Invalid("callable ABI contracts do not cover the concrete package API exactly");

		var revisionPrefix = $"abi-signature:{Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision}:";
		foreach (var (key, contract) in AbiContracts)
		{
			if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(contract)
				|| !contract.StartsWith(revisionPrefix, StringComparison.Ordinal)
				|| !ContractTargetsCurrentSlice(contract, revisionPrefix.Length))
				throw Invalid("invalid callable ABI contract descriptor");
		}
	}

	/// <summary>
	/// Verifies that the durable descriptor names this target slice, not merely that it
	/// carries a recognizable signature prefix.
	/// </summary>
	private bool ContractTargetsCurrentSlice(string contract, int offset)
	{
		var separator = contract.IndexOf(':', offset);
		if (separator < 0)
			return false;

		var lengthText = contract.AsSpan(offset, separator - offset);
		if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
			return false;

		var start = separator + 1;
		if (length <= 0 || contract.Length - start < length)
			return false;

		return string.Equals(contract.Substring(start, length), Target, StringComparison.Ordinal);
	}

	/// <summary>
	/// Reject malformed or unsupported requirement descriptors before
	/// publication. A final link compares their full canonical values.
	/// </summary>
	private void ValidateSdkContracts()
	{
		if (DeferredSdkContracts is null)
			return;

		foreach (var (key, contract) in DeferredSdkContracts)
		{
			if (!Cvolo.Analysis.SdkInterfaceReceipt.IsDescriptor(key, contract))
				throw Invalid("invalid deferred SDK interface descriptor");
		}
	}

	/// <summary>
	/// Validate the versioned inventory before it can enter archive
	/// authorization. A partial or unknown revision cannot claim absence.
	/// </summary>
	internal PackageApiTargetLayout WithVerifiedDigests()
	{
		var dependencies = VerifiedDependencies ?? [];
		var deferredSdkContracts = DeferredSdkContracts ?? new Dictionary<string, string>(StringComparer.Ordinal);
		var requiresHostedRuntime = RequiresHostedRuntime ?? false;
		var closureRevision = VerifiedClosureRevision ?? CurrentVerifiedClosureRevision;
		var contractRevision = VerifiedContractRevision ?? CurrentVerifiedContractRevision;
		var effectRevision = VerifiedEffectRevision ?? CurrentVerifiedEffectRevision;
		var effectSummaries = VerifiedEffectSummaries ?? [];
		var effectRecords = effectSummaries
			.OrderBy(summary => summary.SubjectImplementation, StringComparer.Ordinal)
			.Select(summary => JsonSerializer.Serialize(summary)).ToArray();
		return new PackageApiTargetLayout
		{
			Target = Target,
			PointerBytes = PointerBytes,
			LayoutRevision = LayoutRevision,
			StructLayouts = StructLayouts,
			UnionLayouts = UnionLayouts,
			AbiRevision = AbiRevision,
			AbiContracts = AbiContracts,
			DeferredSdkContracts = deferredSdkContracts,
			VerifiedClosureRevision = closureRevision,
			VerifiedDependencies = dependencies,
			RequiresHostedRuntime = requiresHostedRuntime,
			RuntimeRequirements = RuntimeRequirements?.ToArray(),
			AbiMode = AbiMode,
			CharStorageBytes = CharStorageBytes,
			NCharStorageBytes = NCharStorageBytes,
			NCharSignedness = NCharSignedness,
			StringAbi = StringAbi,
			PublicationMode = VerifiedPublicationMode,
			VerifiedContractRevision = contractRevision,
			VerifiedEffectRevision = effectRevision,
			VerifiedEffectSummaries = effectSummaries,
			VerifiedTargetDigest = ComputeVerifiedTargetDigest(Target, PointerBytes, LayoutRevision, AbiRevision, AbiMode,
				CharStorageBytes, NCharStorageBytes, NCharSignedness, StringAbi, StructLayouts, UnionLayouts),
			VerifiedAbiDigest = ComputeVerifiedAbiDigest(AbiRevision, AbiContracts),
			VerifiedEffectDigest = VerifiedPublicationBoundary.ComputeEffectContractDigest(
				closureRevision, contractRevision, effectRevision, requiresHostedRuntime,
				dependencies, deferredSdkContracts, effectRecords),
			VerifiedRuntimeDigest = ComputeVerifiedRuntimeDigest(RuntimeRequirements),
			ProducerPlans = ProducerPlans,
			ProducerUnionPlans = ProducerUnionPlans,
		};
	}

	internal void ValidateVerifiedClosure()
	{
		ValidatePublishedBoundary(requireDigests: true);
	}

	/// <summary>
	/// Validates the explicit external publication boundary. Transitional
	/// metadata without verification fields remains readable, while any
	/// claimed verified contract requires complete compatible revisions,
	/// closure inventory, and digests. Metadata never stands in for a local
	/// MIR graph proof.
	/// </summary>
	internal void ValidatePublishedBoundary(bool requireDigests, string? producerPackageId = null, string? producerVersion = null)
	{
		if (PublicationMode is null && !HasVerifiedRevisionFields)
		{
			return;
		}

		if (!string.Equals(PublicationMode, VerifiedPublicationMode, StringComparison.Ordinal))
		{
			throw RevisionMismatch(
				$"unsupported or missing publication mode '{PublicationMode ?? "<missing>"}'; current packages require verified MIR publication, so rebuild the package");
		}

		if (string.IsNullOrWhiteSpace(Target) || PointerBytes <= 0)
		{
			throw Invalid("verified target metadata has no target triple or invalid pointer width");
		}

		ValidateTargetRepresentation(this);

		if (VerifiedClosureRevision != CurrentVerifiedClosureRevision)
		{
			throw RevisionMismatch(
				$"stale verified closure revision {FormatRevision(VerifiedClosureRevision)}; expected {CurrentVerifiedClosureRevision}");
		}

		if (VerifiedContractRevision != CurrentVerifiedContractRevision)
		{
			throw RevisionMismatch(
				$"stale verified contract revision {FormatRevision(VerifiedContractRevision)}; expected {CurrentVerifiedContractRevision}");
		}

		if (VerifiedEffectRevision != CurrentVerifiedEffectRevision)
		{
			throw RevisionMismatch(
				$"stale verified effect revision {FormatRevision(VerifiedEffectRevision)}; expected {CurrentVerifiedEffectRevision}");
		}

		if (VerifiedDependencies is null || RequiresHostedRuntime is null || DeferredSdkContracts is null)
		{
			throw RevisionMismatch("verified publication metadata is missing its dependency, runtime, or SDK closure inventory");
		}

		if (RuntimeRequirements is not null)
		{
			var families = new HashSet<string>(StringComparer.Ordinal);
			foreach (var requirement in RuntimeRequirements)
			{
				if (requirement is null || !requirement.IsClosedFor(Target, PointerBytes))
					throw RevisionMismatch("verified publication metadata carries an invalid or incompatible runtime requirement");
				if (!families.Add(requirement.Family))
					throw RevisionMismatch("verified publication metadata duplicates a runtime hook family requirement");
			}
		}

		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var dependency in VerifiedDependencies)
		{
			if (dependency is null || string.IsNullOrWhiteSpace(dependency.PackageId) || string.IsNullOrWhiteSpace(dependency.Version)
				|| !seen.Add(dependency.PackageId) || dependency.TargetTriple != Target || dependency.PointerBytes != PointerBytes
				|| !IsDigest(dependency.ArchiveFingerprint) || !IsDigest(dependency.BitcodeFingerprint))
			{
				throw Invalid("invalid compiled dependency identity in verified package closure");
			}
		}

		if (VerifiedEffectSummaries is not null)
		{
			ValidateEffectSummaries();
			if (producerPackageId is not null && producerVersion is not null)
				ValidateEffectSummariesAgainstProducer(producerPackageId, producerVersion);
		}

		if (!requireDigests)
		{
			return;
		}

		if (!VerifiedPublicationBoundary.IsDigest(VerifiedTargetDigest))
		{
			throw RevisionMismatch("missing or malformed verified target contract digest");
		}

		if (!VerifiedPublicationBoundary.IsDigest(VerifiedAbiDigest))
		{
			throw RevisionMismatch("missing or malformed verified ABI contract digest");
		}

		if (!VerifiedPublicationBoundary.IsDigest(VerifiedEffectDigest))
		{
			throw RevisionMismatch("missing or malformed verified effect contract digest");
		}

		var expectedTarget = ComputeVerifiedTargetDigest(Target, PointerBytes, LayoutRevision, AbiRevision, AbiMode,
			CharStorageBytes, NCharStorageBytes, NCharSignedness, StringAbi, StructLayouts, UnionLayouts);
		if (!string.Equals(VerifiedTargetDigest, expectedTarget, StringComparison.Ordinal))
		{
			throw RevisionMismatch("verified target contract digest does not match the persisted target and layout metadata");
		}

		var expectedAbi = ComputeVerifiedAbiDigest(AbiRevision, AbiContracts);
		if (!string.Equals(VerifiedAbiDigest, expectedAbi, StringComparison.Ordinal))
		{
			throw RevisionMismatch("verified ABI contract digest does not match the persisted ABI revision and contracts");
		}

		var expectedEffect = ComputeVerifiedEffectDigest(VerifiedClosureRevision, VerifiedContractRevision,
			VerifiedEffectRevision, RequiresHostedRuntime, VerifiedDependencies, DeferredSdkContracts, VerifiedEffectSummaries);
		if (!string.Equals(VerifiedEffectDigest, expectedEffect, StringComparison.Ordinal))
		{
			throw RevisionMismatch("verified effect contract digest does not match the persisted dependency and SDK closure");
		}

		if (RuntimeRequirements is not null)
		{
			if (!VerifiedPublicationBoundary.IsDigest(VerifiedRuntimeDigest))
			{
				throw RevisionMismatch("missing or malformed verified runtime requirement digest");
			}

			var expectedRuntime = ComputeVerifiedRuntimeDigest(RuntimeRequirements);
			if (!string.Equals(VerifiedRuntimeDigest, expectedRuntime, StringComparison.Ordinal))
			{
				throw RevisionMismatch("verified runtime requirement digest does not match the persisted hook requirements");
			}
		}

		if (VerifiedEffectSummaries is null)
		{
			throw RevisionMismatch("verified publication metadata is missing its effect summary trust records");
		}

		ValidateEffectSummaries();
	}

	/// <summary>
	/// Validates persisted effect summaries against target, ABI, schema
	/// revision, artifact identity and transitive dependency closure. Records
	/// are evidence identities, never local MIR proof authority.
	/// </summary>
	private void ValidateEffectSummaries()
	{
		if (VerifiedEffectSummaries is null)
			throw RevisionMismatch("verified publication metadata is missing its effect summary trust records");

		var expectedDependencies = (VerifiedDependencies ?? []).OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.Select(dependency => dependency.PackageId + "|" + dependency.Version + "|" + dependency.ArchiveFingerprint
				+ "|" + dependency.BitcodeFingerprint + "|" + dependency.TargetTriple + "|" + dependency.PointerBytes
				+ "|" + dependency.Version + ":" + dependency.BitcodeFingerprint + "|" + CurrentVerifiedEffectRevision)
			.ToImmutableArray();
		var subjects = new HashSet<string>(StringComparer.Ordinal);
		foreach (var summary in VerifiedEffectSummaries)
		{
			if (summary is null || !summary.IsClosed)
				throw RevisionMismatch("verified effect summary record is incomplete, has stale policy, or has an incompatible schema revision");
			if (!AbiContracts.TryGetValue(summary.SubjectImplementation, out var subjectContract)
				|| !string.Equals(subjectContract, summary.EffectiveSignature, StringComparison.Ordinal))
				throw RevisionMismatch("verified effect summary subject or effective signature does not match a published callable implementation");
			const string bodyPrefix = "mir-body:";
			if (!summary.SubjectRevision.StartsWith(bodyPrefix, StringComparison.Ordinal)
				|| !EffectTrustEvidence.IsDigest(summary.SubjectRevision[bodyPrefix.Length..])
				|| summary.SubjectRevision[bodyPrefix.Length..].All(character => character == '0'))
				throw RevisionMismatch("verified effect summary subject revision is missing or placeholder");
			if (!string.Equals(summary.TargetTriple, Target, StringComparison.Ordinal) || summary.PointerBytes != PointerBytes)
				throw RevisionMismatch("verified effect summary target or pointer width differs from its target slice");
			if (summary.AbiRevision != AbiRevision)
				throw RevisionMismatch("verified effect summary ABI revision differs from its target slice");
			if (summary.EffectSchemaRevision != CurrentVerifiedEffectRevision
				|| summary.RecordVersion != EffectTrustEvidence.CurrentRecordVersion)
				throw RevisionMismatch("verified effect summary schema revision is stale or unsupported");
			if (!string.Equals(summary.SemanticPolicyRevision, CurrentSemanticPolicyRevision, StringComparison.Ordinal)
				|| !string.Equals(summary.OwnershipPolicyRevision, CurrentOwnershipPolicyRevision, StringComparison.Ordinal))
				throw RevisionMismatch("verified effect summary ownership or semantic policy revision is stale");
			if (!subjects.Add(summary.SubjectImplementation))
				throw RevisionMismatch("verified effect summary subject is duplicated in one target slice");

			var closure = summary.Dependencies.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
				.Select(dependency => dependency.PackageId + "|" + dependency.Version + "|" + dependency.ArchiveFingerprint
					+ "|" + dependency.BitcodeFingerprint + "|" + dependency.TargetTriple + "|" + dependency.PointerBytes
					+ "|" + dependency.ImplementationRevision + "|" + dependency.EffectSchemaRevision)
				.ToImmutableArray();
			if (!closure.SequenceEqual(expectedDependencies))
				throw RevisionMismatch("verified effect summary dependency closure differs from the persisted compiled closure");
			if (summary.Dependencies.Any(dependency => dependency.EffectSchemaRevision != CurrentVerifiedEffectRevision
				|| dependency.TargetTriple != Target || dependency.PointerBytes != PointerBytes))
				throw RevisionMismatch("verified effect summary dependency carries a stale schema or target identity");
			var closureValidation = EffectTrustClosure.Validate(
				new EffectSubject(summary.SubjectImplementation, summary.SubjectRevision, summary.EffectiveSignature),
				summary.Dependencies.Select(dependency => new EffectDependencyRecord(dependency.PackageId, dependency.Version,
					dependency.ArchiveFingerprint, dependency.BitcodeFingerprint, dependency.TargetTriple,
					dependency.PointerBytes, dependency.ImplementationRevision, dependency.EffectSchemaRevision)));
			if (!closureValidation.IsValid)
				throw RevisionMismatch("verified effect summary dependency closure is inconsistent: " + string.Join("; ", closureValidation.Errors));
		}
	}

	/// <summary>
	/// Binds persisted effect summary records to the archive's actual producer
	/// identity. Foreign package metadata cannot substitute another producer's
	/// effect records.
	/// </summary>
	internal void ValidateEffectSummariesAgainstProducer(string packageId, string version)
	{
		if (VerifiedEffectSummaries is null)
			return;
		foreach (var summary in VerifiedEffectSummaries)
		{
			if (!string.Equals(summary.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(summary.Version, version, StringComparison.Ordinal))
				throw RevisionMismatch("verified effect summary artifact belongs to a foreign package implementation or version");
			if (!Enum.TryParse<EffectTrustAuthority>(summary.TrustAuthority, ignoreCase: false, out var authority)
				|| authority is EffectTrustAuthority.Unverified or EffectTrustAuthority.ExplicitUnsafeContract)
				throw RevisionMismatch("verified effect summary carries an untrusted authority");
		}
	}

	private bool HasVerifiedRevisionFields => VerifiedClosureRevision is not null
		|| VerifiedDependencies is not null || RequiresHostedRuntime is not null
		|| RuntimeRequirements is not null
		|| VerifiedContractRevision is not null || VerifiedEffectRevision is not null
		|| VerifiedTargetDigest is not null || VerifiedAbiDigest is not null || VerifiedEffectDigest is not null
		|| VerifiedRuntimeDigest is not null || VerifiedEffectSummaries is not null;

	/// <summary>
	/// Computes the canonical digest binding the target ABI and persisted
	/// layout DTOs so stale or substituted metadata cannot match another slice.
	/// </summary>
	private static string ComputeVerifiedTargetDigest(string target, int pointerBytes, int? layoutRevision, int? abiRevision,
		string? abiMode, int charStorageBytes, int ncharStorageBytes, string? ncharSignedness, string? stringAbi,
		IReadOnlyList<PackageStructLayout> structLayouts, IReadOnlyList<PackageUnionLayout> unionLayouts)
	{
		var canonical = JsonSerializer.Serialize(new
		{
			Target = target,
			PointerBytes = pointerBytes,
			AbiMode = string.IsNullOrWhiteSpace(abiMode) ? Cvolo.Analysis.Layout.TargetAbiMode.StandardName : abiMode,
			LayoutRevision = layoutRevision,
			AbiRevision = abiRevision,
			CharStorageBytes = charStorageBytes,
			NCharStorageBytes = ncharStorageBytes,
			NCharSignedness = ncharSignedness,
			StringAbi = stringAbi,
			StructLayouts = structLayouts.OrderBy(layout => layout.Name, StringComparer.Ordinal).ToArray(),
			UnionLayouts = unionLayouts.OrderBy(layout => layout.Name, StringComparer.Ordinal).ToArray(),
		});

		return VerifiedPublicationBoundary.Hash(canonical);
	}

	/// <summary>
	/// Validates the persisted target representation contract before layout
	/// resolution or digest verification trusts its signedness and widths.
	/// </summary>
	private static void ValidateTargetRepresentation(PackageApiTargetLayout layout)
	{
		if (layout.CharStorageBytes != CurrentCharStorageBytes || layout.NCharStorageBytes != CurrentNCharStorageBytes
			|| !string.Equals(layout.StringAbi, CurrentStringAbi, StringComparison.Ordinal)
			|| !Enum.TryParse<Cvolo.Analysis.Layout.TargetCharSignedness>(layout.NCharSignedness, ignoreCase: false, out var signedness)
			|| !Enum.IsDefined(signedness))
		{
			throw Invalid("target character representation or string ABI metadata is missing, stale, or unsupported");
		}
	}

	private static string ComputeVerifiedAbiDigest(int? abiRevision, IReadOnlyDictionary<string, string>? abiContracts)
	{
		return VerifiedPublicationBoundary.ComputeAbiContractDigest(abiRevision ?? 0, abiContracts ?? new Dictionary<string, string>());
	}

	private static string ComputeVerifiedEffectDigest(int? closureRevision, int? contractRevision, int? effectRevision,
		bool? requiresHostedRuntime, IReadOnlyList<PackageImplementationInput>? dependencies,
		IReadOnlyDictionary<string, string>? deferredSdkContracts,
		IReadOnlyList<PackageEffectSummaryPublication>? effectSummaries = null)
	{
		var records = effectSummaries is null ? null : effectSummaries
			.OrderBy(summary => summary.SubjectImplementation, StringComparer.Ordinal)
			.Select(summary => JsonSerializer.Serialize(summary)).ToArray();
		return VerifiedPublicationBoundary.ComputeEffectContractDigest(closureRevision ?? 0, contractRevision ?? 0,
			effectRevision ?? 0, requiresHostedRuntime, dependencies, deferredSdkContracts, records);
	}

	private static string ComputeVerifiedRuntimeDigest(IReadOnlyList<PackageRuntimeRequirement>? requirements)
	{
		if (requirements is null)
			return VerifiedPublicationBoundary.Hash("null");
		var canonical = requirements
			.OrderBy(requirement => requirement.Family, StringComparer.Ordinal)
			.ThenBy(requirement => requirement.OriginBodyOrArtifact, StringComparer.Ordinal)
			.Select(requirement => JsonSerializer.Serialize(requirement)).ToArray();
		return VerifiedPublicationBoundary.Hash(JsonSerializer.Serialize(canonical));
	}

	private static string FormatRevision(int? revision)
	{
		return revision?.ToString(CultureInfo.InvariantCulture) ?? "missing";
	}

	private static PackageException RevisionMismatch(string detail)
	{
		return new(PackageDiagnosticIds.MetadataRevisionMismatch, "Verified package metadata revision is incompatible.", detail);
	}

	private static bool IsDigest(string? digest)
	{
		return digest is { Length: 64 } && digest.All(Uri.IsHexDigit);
	}

	public IReadOnlyDictionary<string, UnionLayoutPlan> ResolveUnionLayouts(
		IReadOnlyList<PackageApiUnit> units,
		string targetDisplay,
		int pointerBytes)
	{
		if (LayoutRevision is null)
		{
			throw new PackageException(
				PackageDiagnosticIds.MissingLayoutRevision,
				$"Precompiled layout metadata for '{Target}' has no revision.",
				$"Expected layout revision {LayoutCompatibility.CurrentRevision}. Rebuild the package.");
		}

		if (!LayoutCompatibility.IsSupported(LayoutRevision.Value))
		{
			throw new PackageException(
				PackageDiagnosticIds.UnsupportedLayoutRevision,
				$"Layout revision {LayoutRevision.Value} for '{Target}' is not supported.",
				$"This compiler supports revisions {LayoutCompatibility.MinimumRevision} through {LayoutCompatibility.MaximumRevision}.");
		}

		if (!string.Equals(Target, targetDisplay, StringComparison.Ordinal) || PointerBytes != pointerBytes)
		{
			throw new PackageException(
				PackageDiagnosticIds.LayoutTargetMismatch,
				$"Layout metadata targets '{Target}' with {PointerBytes}-byte pointers; consumer target is '{targetDisplay}' with {pointerBytes}-byte pointers.",
				"Rebuild the package for the consumer target.");
		}

		ValidateAbiContracts(units);
		ValidateSdkContracts();
		ValidateVerifiedClosure();

		var unions = new Dictionary<string, (PackageApiUnion Type, string? Namespace)>(StringComparer.Ordinal);
		foreach (var unit in units)
		{
			string Qualified(string name)
			{
				return string.IsNullOrEmpty(unit.Namespace) ? name : $"{unit.Namespace}.{name}";
			}

			foreach (var type in unit.Unions)
			{
				unions[Qualified(type.Name)] = (type, unit.Namespace);
			}
		}

		var concrete = unions.Where(entry => entry.Value.Type.GenericParameters.Count == 0)
			.ToDictionary(entry => entry.Key, entry => entry.Value.Type, StringComparer.Ordinal);

		if (UnionLayouts.Count == 0)
		{
			if (concrete.Count > 0)
			{
				throw UnionInvalid($"target '{Target}' has API unions but no persisted layouts");
			}

			return new Dictionary<string, UnionLayoutPlan>(StringComparer.Ordinal);
		}

		var result = new Dictionary<string, UnionLayoutPlan>(StringComparer.Ordinal);
		foreach (var layout in UnionLayouts)
		{
			layout.ValidateSelf();
			if (!string.Equals(layout.Target, targetDisplay, StringComparison.Ordinal) || layout.PointerBytes != pointerBytes)
			{
				throw new PackageException(
					PackageDiagnosticIds.LayoutTargetMismatch,
					$"Union layout for '{layout.Name}' targets '{layout.Target}' with {layout.PointerBytes}-byte pointers.",
					$"Consumer target is '{targetDisplay}' with {pointerBytes}-byte pointers.");
			}

			if (!result.TryAdd(layout.Name, layout.ToPlan()))
			{
				throw UnionInvalid($"duplicate union layout for '{layout.Name}'");
			}

			if (!unions.TryGetValue(layout.Name, out var shape))
			{
				throw UnionIdentity($"persisted union layout '{layout.Name}' has no matching API union");
			}

			var type = shape.Type;
			if (type.GenericParameters.Count > 0)
			{
				throw UnionInvalid($"persisted union layout '{layout.Name}' refers to a generic template");
			}

			var identity = PackageApiMetadata.ComputeUnionFingerprint(type.Name, type.IsUnsafe, type.Fields, type.Attributes);
			if (!string.Equals(layout.CanonicalIdentity, identity, StringComparison.Ordinal))
			{
				throw UnionIdentity($"persisted union layout '{layout.Name}' does not match its canonical type shape");
			}

			VerifyUnionFieldShape(layout, type, shape.Namespace);
		}

		foreach (var name in concrete.Keys)
		{
			if (!result.ContainsKey(name))
				throw UnionInvalid($"API union '{name}' has no persisted layout");
		}

		return result;
	}

	private static void VerifyUnionFieldShape(PackageUnionLayout layout, PackageApiUnion type, string? ns)
	{
		var expected = type.Fields.Select((field, index) => (field, index))
			.Where(entry => !string.Equals(entry.field.Type.Trim(), "void", StringComparison.Ordinal))
			.ToArray();
		if (layout.Fields.Count != expected.Length)
		{
			throw UnionInvalid($"union layout '{layout.Name}' has {layout.Fields.Count} field(s) but the API shape has {expected.Length} non-void field(s)");
		}

		var byDeclaration = new Dictionary<int, PackageUnionLayoutField>();
		foreach (var field in layout.Fields)
		{
			if (!byDeclaration.TryAdd(field.DeclarationIndex, field))
			{
				throw UnionInvalid($"union layout '{layout.Name}' has duplicate declaration indices");
			}

			if (field.DeclarationIndex < 0 || field.DeclarationIndex >= type.Fields.Count)
			{
				throw UnionInvalid($"union layout '{layout.Name}' has invalid declaration index {field.DeclarationIndex}");
			}
		}

		foreach (var (expectedField, index) in expected)
		{
			if (!byDeclaration.TryGetValue(index, out var field))
			{
				throw UnionInvalid($"union layout '{layout.Name}' is missing declaration index {index}");
			}

			var actualType = NormalizeTypeDisplay(field.Type, ns);
			var expectedType = NormalizeTypeDisplay(expectedField.Type, ns);
			if (!string.Equals(field.Name, expectedField.Name, StringComparison.Ordinal) || !string.Equals(actualType, expectedType, StringComparison.Ordinal))
			{
				throw UnionIdentity($"union layout '{layout.Name}' field {index} is '{field.Name}: {field.Type}' but the API shape declares '{expectedField.Name}: {expectedField.Type}'");
			}
		}

		if (layout.AlignmentCarrierIndex is { } carrier && !byDeclaration.ContainsKey(carrier))
			throw UnionInvalid($"union layout '{layout.Name}' carrier index {carrier} does not identify a layout field");
	}

	private static PackageException UnionInvalid(string detail)
	{
		return new(PackageDiagnosticIds.LayoutMetadataInvalid, "Precompiled union layout metadata is invalid.", detail);
	}

	private static PackageException UnionIdentity(string detail)
	{
		return new(PackageDiagnosticIds.LayoutIdentityMismatch, "Precompiled union layout metadata does not match the package API.", detail);
	}

	private static void VerifyFieldShape(PackageStructLayout layout, PackageApiStruct type, string? ns)
	{
		if (layout.Fields.Count != type.Fields.Count)
		{
			throw Invalid($"layout '{layout.Name}' has {layout.Fields.Count} field(s) but the API shape has {type.Fields.Count}");
		}

		var byDeclaration = new Dictionary<int, PackageStructLayoutField>();
		foreach (var field in layout.Fields)
		{
			if (!byDeclaration.TryAdd(field.DeclarationIndex, field))
			{
				throw Invalid($"layout '{layout.Name}' has duplicate declaration indices");
			}
		}

		for (var index = 0; index < type.Fields.Count; index++)
		{
			if (!byDeclaration.TryGetValue(index, out var field))
			{
				throw Invalid($"layout '{layout.Name}' is missing declaration index {index}");
			}

			var expected = type.Fields[index];

			// Producer layout fields render bound symbols, which qualify named types with the
			// declaring namespace. The serialized API keeps the source spelling. Compare both
			// after removing that one namespace prefix so local references agree without
			// accepting a type from a different namespace.
			var actualType = NormalizeTypeDisplay(field.Type, ns);
			var expectedType = NormalizeTypeDisplay(expected.Type, ns);
			if (!string.Equals(field.Name, expected.Name, StringComparison.Ordinal) || !string.Equals(actualType, expectedType, StringComparison.Ordinal))
			{
				throw Identity($"layout '{layout.Name}' field {index} is '{field.Name}: {field.Type}' but the API shape declares '{expected.Name}: {expected.Type}'");
			}
		}
	}

	private static string NormalizeTypeDisplay(string type, string? ns)
	{
		if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(ns))
			return type;

		return Regex.Replace(type, $@"(?<![\w.]){Regex.Escape(ns)}\.", string.Empty);
	}

	private static PackageException Invalid(string detail)
	{
		return new(PackageDiagnosticIds.LayoutMetadataInvalid, "Precompiled struct layout metadata is invalid.", detail);
	}

	private static PackageException Identity(string detail)
	{
		return new(PackageDiagnosticIds.LayoutIdentityMismatch, "Precompiled struct layout metadata does not match the package API.", detail);
	}
}
