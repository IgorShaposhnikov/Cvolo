using System.Collections.Immutable;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// The selected precompiled package input. Digests identify bytes, not
/// the truth of semantic claims made by the producer. This transport
/// record is deliberately not an executable verification capability.
/// </summary>
public sealed record PackageImplementationInput(string PackageId, string Version, string ArchiveFingerprint,
	string BitcodeFingerprint, string TargetTriple, int PointerBytes);

public sealed partial class BindingContext
{
	private readonly Dictionary<string, PackageImplementationInput> _packageImplementations = new(StringComparer.OrdinalIgnoreCase);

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

		internal PreparedImportContracts(BindingContext context)
		{
			_producers = context._packageProducers.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_selected = context._selectedProducers.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			_ownership = context.UnitPackageIds.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_layoutUnits = context._unitsRequiringProducerLayouts.ToImmutableHashSet<CompilationContext>(ReferenceEqualityComparer.Instance);
			AbiContracts = context._importedAbiContracts.ToImmutableDictionary(ReferenceEqualityComparer.Instance);
			_implementations = context._packageImplementations.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
			foreach (var input in _implementations.Values)
			{
				if (_selected.TryGetValue(input.PackageId, out var producer)
					&& (producer.Version != input.Version || !string.Equals(producer.ArtifactFingerprint, input.ArchiveFingerprint, StringComparison.OrdinalIgnoreCase)))
					throw new InvalidOperationException("Prepared package implementation differs from the selected producer.");
			}
		}

		internal ImmutableDictionary<CompilationContext, IReadOnlyDictionary<string, string>> AbiContracts { get; }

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
				&& Matches(AbiContracts, context._importedAbiContracts) && Matches(_implementations, context._packageImplementations);
		}

		private static bool Matches<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> expected, IReadOnlyDictionary<TKey, TValue> current) where TKey : notnull
		{
			return expected.Count == current.Count && expected.All(pair => current.TryGetValue(pair.Key, out var value)
				&& EqualityComparer<TValue>.Default.Equals(pair.Value, value));
		}
	}
}
