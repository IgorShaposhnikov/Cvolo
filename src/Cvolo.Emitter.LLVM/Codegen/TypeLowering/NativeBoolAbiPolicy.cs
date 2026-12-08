namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Compatibility entry for existing scalar ABI consumers.
/// The native bool policy is owned by managed analysis.
/// </summary>
internal static class NativeBoolAbiPolicy
{
	public static bool UsesZeroExtension(string? triple)
	{
		return Cvolo.Analysis.ABI.NativeBoolAbiPolicy.UsesZeroExtension(triple);
	}
}
