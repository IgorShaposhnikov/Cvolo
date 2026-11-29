namespace Cvolo.Core.Layout;

/// <summary>
/// The compatibility revision of the physical struct layout rules. It is deliberately
/// independent of the package container format and of compiler/toolchain versions: a
/// consumer can accept a package whose container format it understands but whose layout
/// rules it must reject.
/// </summary>
public static class LayoutCompatibility
{
	/// <summary>
	/// Layout rules: declaration order by default, stable alignment sort on gain.
	/// </summary>
	public const int CurrentRevision = 1;

	/// <summary>
	/// Lowest revision this compiler can resolve.
	/// </summary>
	public const int MinimumRevision = 1;

	/// <summary>
	/// Highest revision this compiler can resolve.
	/// </summary>
	public const int MaximumRevision = 1;

	public static bool IsSupported(int revision)
	{
		return revision >= MinimumRevision && revision <= MaximumRevision;
	}
}
