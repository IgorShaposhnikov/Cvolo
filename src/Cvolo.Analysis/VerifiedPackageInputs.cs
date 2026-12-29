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
	/// <summary>
	/// Admitted package implementations keyed by package id.
	/// </summary>
	private readonly ImmutableDictionary<string, PackageImplementationInput> _implementations;

	/// <summary>
	/// Admitted archive authorizations keyed by package id.
	/// </summary>
	private readonly ImmutableDictionary<string, PackageArtifactAuthorization> _authorizations;

	/// <summary>
	/// Stores the admitted implementation and authorization maps together with
	/// their stable package-id order.
	/// </summary>
	private VerifiedPackageInputs(ImmutableDictionary<string, PackageImplementationInput> implementations,
		ImmutableDictionary<string, PackageArtifactAuthorization> authorizations)
	{
		_implementations = implementations;
		_authorizations = authorizations;
		Implementations = [.. implementations.Values.OrderBy(input => input.PackageId, StringComparer.OrdinalIgnoreCase)];
	}

	/// <summary>
	/// Admitted package implementations ordered by package id.
	/// </summary>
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
		var selectedImplementations = authorizations.Values.Select(receipt => receipt.Input);
		ValidateImplementationSelection(implementations, selectedImplementations);
		PackageArtifactAuthorization.ValidateClosure(authorizations.Values);

		return new VerifiedPackageInputs(implementations, authorizations);
	}

	/// <summary>
	/// Checks that the supplied implementation selection still matches the
	/// exact implementations admitted by this closure.
	/// </summary>
	internal void ValidateImplementations(IEnumerable<PackageImplementationInput> implementations)
	{
		ValidateImplementationSelection(_implementations, implementations);
	}

	/// <summary>
	/// Checks that the supplied artifact authorizations still match the exact
	/// authorizations admitted by this closure.
	/// </summary>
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
		var hasUnsupportedRequirement = _authorizations.Values.Any(IsUnsupportedRuntimeRequirement);
		if (hasUnsupportedRequirement)
		{
			var freestandingRuntimeMessage = "Verified freestanding emission has hosted or unknown compiled package runtime requirements.";

			throw new InvalidOperationException(freestandingRuntimeMessage);
		}

		// <summary>
		// Rejects receipts without producer runtime facts or with an explicit
		// hosted runtime requirement, both of which are invalid for freestanding use.
		// </summary>
		bool IsUnsupportedRuntimeRequirement(PackageArtifactAuthorization receipt)
		{
			if (receipt.VerifiedDependencies is null)
				return true;

			return receipt.RequiresHostedRuntime != false;
		}
	}

	/// <summary>
	/// Shared selection comparison for the transitional preparation and
	/// the published closure. Do not accept duplicate or substituted inputs.
	/// </summary>
	internal static void ValidateImplementationSelection(IReadOnlyDictionary<string, PackageImplementationInput> expected,
		IEnumerable<PackageImplementationInput> implementations)
	{
		var actual = implementations.ToArray();
		var selectionMismatchMessage = "Package implementation selection differs from the prepared compilation.";

		if (actual.Length != expected.Count)
			throw new InvalidOperationException(selectionMismatchMessage);

		var distinctPackageCount = actual
			.Select(input => input.PackageId)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Count();

		if (distinctPackageCount != actual.Length)
			throw new InvalidOperationException(selectionMismatchMessage);

		if (actual.Any(IsSelectionMismatch))
			throw new InvalidOperationException(selectionMismatchMessage);

		// <summary>
		// Checks that one supplied implementation has the same package id and
		// exact instance as the prepared selection.
		// </summary>
		bool IsSelectionMismatch(PackageImplementationInput input)
		{
			var hasSelected = expected.TryGetValue(input.PackageId, out var selected);
			if (!hasSelected)
				return true;

			return selected != input;
		}
	}

	/// <summary>
	/// Exact object identity is required for the archive-issued
	/// authorization. A reconstructed receipt cannot replace it.
	/// </summary>
	internal static void ValidateAuthorizationSelection(IReadOnlyDictionary<string, PackageImplementationInput> implementations,
		IReadOnlyDictionary<string, PackageArtifactAuthorization> expected, IEnumerable<PackageArtifactAuthorization> authorizations)
	{
		var actual = authorizations.ToArray();
		var authorizationMismatchMessage = "Final link artifact authorization differs from the prepared compilation.";

		if (actual.Length != implementations.Count)
			throw new InvalidOperationException(authorizationMismatchMessage);

		var distinctPackageCount = actual
			.Select(receipt => receipt.Input.PackageId)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Count();

		if (distinctPackageCount != actual.Length)
			throw new InvalidOperationException(authorizationMismatchMessage);

		if (actual.Any(IsAuthorizationMismatch))
			throw new InvalidOperationException(authorizationMismatchMessage);

		// <summary>
		// Checks that an authorization names the exact expected implementation
		// and that its receipt is the same object admitted by the closure.
		// </summary>
		bool IsAuthorizationMismatch(PackageArtifactAuthorization receipt)
		{
			var hasSelected = expected.TryGetValue(receipt.Input.PackageId, out var selected);
			if (!hasSelected)
				return true;

			if (!ReferenceEquals(receipt, selected))
				return true;

			var hasImplementation = implementations.TryGetValue(receipt.Input.PackageId, out var implementation);
			if (!hasImplementation)
				return true;

			return implementation != receipt.Input;
		}
	}
}
