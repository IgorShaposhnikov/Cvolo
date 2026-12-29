namespace Cvolo.Core.Layout;

/// <summary>
/// Thrown when an imported producer layout conflicts with the consumer's target, another imported
/// plan, or the bound type shape. Imported layouts are authoritative; a conflict must never fall
/// back to a locally recomputed representation.
/// </summary>
/// <param name="message">Exception message describing the conflict.</param>
public sealed class LayoutPlanConflictException(string message) : Exception(message)
{
	/// <summary>
	/// Creates a conflict exception for a named type with optional layout fingerprints.
	/// </summary>
	/// <param name="typeName">Name of the conflicting type.</param>
	/// <param name="detail">Details describing the layout conflict.</param>
	/// <param name="existingFingerprint">Fingerprint of the previously accepted layout, if any.</param>
	/// <param name="newFingerprint">Fingerprint of the rejected layout, if any.</param>
	public LayoutPlanConflictException(string typeName, string detail, string? existingFingerprint = null, string? newFingerprint = null)
		: this($"Imported layout conflict for '{typeName}': {detail}")
	{
		TypeName = typeName;
		ExistingFingerprint = existingFingerprint;
		NewFingerprint = newFingerprint;
	}

	/// <summary>
	/// Name of the conflicting type.
	/// </summary>
	public string TypeName { get; } = string.Empty;

	/// <summary>
	/// Fingerprint of the previously accepted layout, if available.
	/// </summary>
	public string? ExistingFingerprint { get; }

	/// <summary>
	/// Fingerprint of the rejected layout, if available.
	/// </summary>
	public string? NewFingerprint { get; }
}
