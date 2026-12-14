using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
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

	internal const int CurrentVerifiedClosureRevision = 1;

	/// <summary>
	/// Producer-side plans. Never persisted; the projected DTOs above are.
	/// </summary>
	[JsonIgnore]
	public IReadOnlyDictionary<string, StructLayoutPlan>? ProducerPlans { get; init; }

	public static PackageApiTargetLayout FromProducer(IReadOnlyList<PackageApiUnit> units, PackageApiTargetLayout source)
	{
		if (string.IsNullOrWhiteSpace(source.Target))
			throw Invalid("target triple is missing");
		if (source.PointerBytes <= 0)
			throw Invalid("pointer width is invalid");
		if (source.LayoutRevision != LayoutCompatibility.CurrentRevision)
			throw Invalid($"layout revision {source.LayoutRevision?.ToString() ?? "missing"} is not the producer revision");

		source.ValidateAbiContracts(units);
		source.ValidateSdkContracts();
		source.ValidateVerifiedClosure();

		var result = new List<PackageStructLayout>();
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
		}

		return new PackageApiTargetLayout
		{
			Target = source.Target,
			PointerBytes = source.PointerBytes,
			LayoutRevision = source.LayoutRevision,
			StructLayouts = result,
			AbiRevision = source.AbiRevision,
			AbiContracts = source.AbiContracts,
			DeferredSdkContracts = source.DeferredSdkContracts,
			VerifiedClosureRevision = source.VerifiedClosureRevision,
			VerifiedDependencies = source.VerifiedDependencies?.ToArray(),
			RequiresHostedRuntime = source.RequiresHostedRuntime,
		};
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

		foreach (var (key, contract) in AbiContracts)
		{
			if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(contract) || !contract.StartsWith("abi-signature:", StringComparison.Ordinal))
				throw Invalid("invalid callable ABI contract descriptor");
		}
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
	internal void ValidateVerifiedClosure()
	{
		if (VerifiedClosureRevision is null && VerifiedDependencies is null && RequiresHostedRuntime is null)
			return;

		if (VerifiedClosureRevision != CurrentVerifiedClosureRevision || VerifiedDependencies is null
			|| RequiresHostedRuntime is null || DeferredSdkContracts is null)
			throw Invalid("missing or unsupported verified package closure inventory");

		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var dependency in VerifiedDependencies)
		{
			if (dependency is null || string.IsNullOrWhiteSpace(dependency.PackageId) || string.IsNullOrWhiteSpace(dependency.Version)
				|| !seen.Add(dependency.PackageId) || dependency.TargetTriple != Target || dependency.PointerBytes != PointerBytes
				|| !IsDigest(dependency.ArchiveFingerprint) || !IsDigest(dependency.BitcodeFingerprint))
				throw Invalid("invalid compiled dependency identity in verified package closure");
		}
	}

	private static bool IsDigest(string? digest)
	{
		return digest is { Length: 64 } && digest.All(Uri.IsHexDigit);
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
