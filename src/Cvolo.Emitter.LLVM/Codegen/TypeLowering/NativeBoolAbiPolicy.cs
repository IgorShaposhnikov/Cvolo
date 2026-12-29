namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Compatibility entry for existing scalar ABI consumers.
/// The native bool policy is owned by managed analysis.
/// </summary>
internal static class NativeBoolAbiPolicy
{
	/// <summary>
	/// Reports whether the target triple zero-extends native boolean ABI values.
	/// </summary>
	/// <param name="triple">LLVM target triple to inspect.</param>
	/// <returns>
	/// True when native boolean values use zero extension.
	/// </returns>
	public static bool UsesZeroExtension(string? triple)
	{
		return Cvolo.Analysis.ABI.NativeBoolAbiPolicy.UsesZeroExtension(triple);
	}
}
