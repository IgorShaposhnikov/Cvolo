using System.Collections.Immutable;

namespace Cvolo.Analysis;

/// <summary>
/// The compiled package closure admitted for one executable product.
/// It retains exact archive receipts and implementation identities, not
/// source registrations, local MIR proofs, implementation effects, or a
/// mutable binding context. A linker still has to validate the bytes and
/// interfaces of its actual artifact inputs.
/// </summary>
internal sealed class VerifiedPackageInputs
{
	private readonly ImmutableDictionary<string, PackageImplementationInput> _implementations;
	private readonly ImmutableDictionary<string, PackageArtifactAuthorization> _authorizations;

	private VerifiedPackageInputs(ImmutableDictionary<string, PackageImplementationInput> implementations,
		ImmutableDictionary<string, PackageArtifactAuthorization> authorizations)
	{
		_implementations = implementations;
		_authorizations = authorizations;
		Implementations = implementations.Values.OrderBy(input => input.PackageId, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
	}

	internal ImmutableArray<PackageImplementationInput> Implementations { get; }

	/// <summary>
	/// Complete closure validation is performed before publication. An
	/// authorization must belong to the same selected implementation,
	/// not merely to a package with the same name or version.
	/// </summary>
	internal static VerifiedPackageInputs Capture(ImmutableDictionary<string, PackageImplementationInput> implementations,
		ImmutableDictionary<string, PackageArtifactAuthorization> authorizations)
	{
		ValidateAuthorizationSelection(implementations, authorizations, authorizations.Values);
		ValidateImplementationSelection(implementations, authorizations.Values.Select(receipt => receipt.Input));
		PackageArtifactAuthorization.ValidateClosure(authorizations.Values);
		return new VerifiedPackageInputs(implementations, authorizations);
	}

	internal void ValidateImplementations(IEnumerable<PackageImplementationInput> implementations)
	{
		ValidateImplementationSelection(_implementations, implementations);
	}

	internal void ValidateAuthorizations(IEnumerable<PackageArtifactAuthorization> authorizations)
	{
		ValidateAuthorizationSelection(_implementations, _authorizations, authorizations);
	}

	/// <summary>
	/// Unknown producer runtime demand remains an explicit failure for
	/// freestanding consumers. Hosted consumers retain legacy interfaces.
	/// </summary>
	internal void ValidateFreestanding()
	{
		if (_authorizations.Values.Any(receipt => receipt.VerifiedDependencies is null || receipt.RequiresHostedRuntime != false))
			throw new InvalidOperationException("Verified freestanding emission has hosted or unknown compiled package runtime requirements.");
	}

	/// <summary>
	/// Shared selection comparison for the transitional preparation and
	/// the published closure. Do not accept duplicate or substituted inputs.
	/// </summary>
	internal static void ValidateImplementationSelection(IReadOnlyDictionary<string, PackageImplementationInput> expected,
		IEnumerable<PackageImplementationInput> implementations)
	{
		var actual = implementations.ToArray();
		if (actual.Length != expected.Count
			|| actual.Select(input => input.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actual.Length
			|| actual.Any(input => !expected.TryGetValue(input.PackageId, out var selected) || selected != input))
			throw new InvalidOperationException("Package implementation selection differs from the prepared compilation.");
	}

	/// <summary>
	/// Exact object identity is required for the archive-issued
	/// authorization. A reconstructed receipt cannot replace it.
	/// </summary>
	internal static void ValidateAuthorizationSelection(IReadOnlyDictionary<string, PackageImplementationInput> implementations,
		IReadOnlyDictionary<string, PackageArtifactAuthorization> expected, IEnumerable<PackageArtifactAuthorization> authorizations)
	{
		var actual = authorizations.ToArray();
		if (actual.Length != implementations.Count
			|| actual.Select(receipt => receipt.Input.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actual.Length
			|| actual.Any(receipt => !expected.TryGetValue(receipt.Input.PackageId, out var selected) || !ReferenceEquals(receipt, selected)
				|| !implementations.TryGetValue(receipt.Input.PackageId, out var implementation) || implementation != receipt.Input))
			throw new InvalidOperationException("Final link artifact authorization differs from the prepared compilation.");
	}
}
