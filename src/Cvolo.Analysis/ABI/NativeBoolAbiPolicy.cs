namespace Cvolo.Analysis.ABI;

/// <summary>
/// Target policy for the scalar C <c>_Bool</c> ABI contract.
/// </summary>
/// <remarks>
/// Cvolo keeps ordinary booleans as internal LLVM <c>i1</c> values.  On the currently supported
/// desktop C ABI target families the scalar C boundary also uses <c>i1</c>, but the value is
/// zero-extended by the caller/callee contract.  Object storage remains a separate one-byte rule.
/// Unknown target families deliberately do not receive guessed ABI attributes.
/// </remarks>
public static class NativeBoolAbiPolicy
{
	/// <summary>
	/// Returns whether the target family has an explicitly supported/verified zero-extension rule
	/// for scalar C <c>_Bool</c> parameters and returns.
	/// </summary>
	public static bool UsesZeroExtension(string? triple)
	{
		if (string.IsNullOrWhiteSpace(triple))
			return false;

		var normalizedTriple = triple.ToLowerInvariant();

		if (!HasSupportedOperatingSystem(normalizedTriple))
			return false;

		return HasSupportedArchitecture(normalizedTriple);
	}

	/// <summary>
	/// Recognizes the operating system families whose scalar boolean rule is verified.
	/// </summary>
	private static bool HasSupportedOperatingSystem(string normalizedTriple)
	{
		if (normalizedTriple.Contains("windows", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("linux", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("darwin", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("apple", StringComparison.Ordinal))
			return true;

		return normalizedTriple.Contains("macos", StringComparison.Ordinal);
	}

	/// <summary>
	/// Recognizes the processor architectures covered by the verified target families.
	/// </summary>
	private static bool HasSupportedArchitecture(string normalizedTriple)
	{
		if (normalizedTriple.Contains("x86_64", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("amd64", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("i686", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("i386", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.StartsWith("x86-", StringComparison.Ordinal))
			return true;

		if (normalizedTriple.Contains("aarch64", StringComparison.Ordinal))
			return true;

		return normalizedTriple.Contains("arm64", StringComparison.Ordinal);
	}
}
