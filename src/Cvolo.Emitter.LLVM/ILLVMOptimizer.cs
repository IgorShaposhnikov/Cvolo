using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// LLVM optimization levels supported by the emitter.
/// </summary>
public enum OptimizationLevel
{
	/// <summary>
	/// Disables optimization.
	/// </summary>
	O0,

	/// <summary>
	/// Applies moderate optimization.
	/// </summary>
	O1,

	/// <summary>
	/// Applies standard aggressive optimization.
	/// </summary>
	O2,

	/// <summary>
	/// Applies maximum aggressive optimization.
	/// </summary>
	O3,

	/// <summary>
	/// Optimizes for code size.
	/// </summary>
	Os,

	/// <summary>
	/// Applies extreme size reduction.
	/// </summary>
	Oz,

	/// <summary>
	/// Applies debug-friendly optimization.
	/// </summary>
	Og,
}

/// <summary>
/// Runs an optimization pipeline over an LLVM module.
/// </summary>
public interface ILLVMOptimizer
{
	/// <summary>
	/// Optimizes the supplied module in place.
	/// </summary>
	/// <param name="module">Module to optimize.</param>
	public void Optimize(LLVMModuleRef module);
}
