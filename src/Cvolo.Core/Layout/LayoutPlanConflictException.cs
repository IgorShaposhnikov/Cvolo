namespace Cvolo.Core.Layout;

/// <summary>
/// Thrown when an imported producer layout conflicts with the consumer's target, another imported
/// plan, or the bound type shape. Imported layouts are authoritative; a conflict must never fall
/// back to a locally recomputed representation.
/// </summary>
public sealed class LayoutPlanConflictException(string message) : Exception(message)
{
	public LayoutPlanConflictException(string typeName, string detail, string? existingFingerprint = null, string? newFingerprint = null)
		: this($"Imported layout conflict for '{typeName}': {detail}")
	{
		TypeName = typeName;
		ExistingFingerprint = existingFingerprint;
		NewFingerprint = newFingerprint;
	}

	public string TypeName { get; } = string.Empty;
	public string? ExistingFingerprint { get; }
	public string? NewFingerprint { get; }
}
