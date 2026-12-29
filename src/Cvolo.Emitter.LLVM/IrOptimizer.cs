using System.Runtime.InteropServices;
using Cvolo.Emitter.LLVM;
using LLVMSharp.Interop;

/// <summary>
/// Runs LLVM's pass pipeline over a module using the selected target's data layout.
/// </summary>
public sealed class IrOptimizer(TargetLayout targetLayout, OptimizationLevel level, params string[] additionalFunctions) : ILLVMOptimizer
{
	/// <summary>
	/// Precompiled LLVM pass pipeline string derived from the optimization level and extra functions.
	/// </summary>
	private readonly string _compiledPipeline = (additionalFunctions == null || additionalFunctions.Length == 0)
		? $"default<{level}>"
		: $"function({string.Join(",", additionalFunctions)}),default<{level}>";

	/// <summary>
	/// Optimizes the supplied module with the configured pass pipeline.
	/// </summary>
	/// <param name="module">Module to optimize in place.</param>
	public void Optimize(LLVMModuleRef module)
	{
		OptimizeInternal(module, _compiledPipeline);
	}

	/// <summary>
	/// Creates a target machine, runs the pipeline, and releases native resources afterward.
	/// </summary>
	/// <param name="module">Module to optimize in place.</param>
	/// <param name="pipelineDescription">LLVM pass pipeline description to execute.</param>
	private unsafe void OptimizeInternal(LLVMModuleRef module, string pipelineDescription)
	{
		// Prefer the module's already-applied triple; fall back to host.
		var triple = module.Target;

		if (string.IsNullOrEmpty(triple))
		{
			triple = targetLayout.ResolveTriple();
		}

		var target = LLVMTargetRef.GetTargetFromTriple(triple);
		if (target.Handle == IntPtr.Zero)
		{
			var targetLookupFailureMessage = $"LLVM target lookup failed for '{triple}'.";

			throw new InvalidOperationException(targetLookupFailureMessage);
		}

		var machine = target.CreateTargetMachine(
			triple,
			"generic",
			"",
			LLVMCodeGenOptLevel.LLVMCodeGenLevelAggressive,
			LLVMRelocMode.LLVMRelocDefault,
			LLVMCodeModel.LLVMCodeModelDefault);

		if (machine.Handle == IntPtr.Zero)
		{
			var machineFailureMessage = $"Created target machine handle is null for triple '{triple}'.";

			throw new InvalidOperationException(machineFailureMessage);
		}

		var passOptions = LLVM.CreatePassBuilderOptions();
		if (passOptions == null)
		{
			var passOptionsFailureMessage = "Failed to create LLVM PassBuilderOptions pointer.";

			throw new InvalidOperationException(passOptionsFailureMessage);
		}

		var pipelinePointer = Marshal.StringToHGlobalAnsi(pipelineDescription);

		try
		{
			LLVMOpaqueError* errorPointer = LLVM.RunPasses(module, (sbyte*)pipelinePointer, machine, passOptions);

			if (errorPointer != null)
			{
				var errorReference = new LLVMErrorRef((IntPtr)errorPointer);
				var nativeMessage = LLVM.GetErrorMessage(errorReference);
				var errorMessage = Marshal.PtrToStringAnsi((IntPtr)nativeMessage)!;
				LLVM.DisposeErrorMessage(nativeMessage);

				var pipelineFailureMessage = $"LLVM Pass Engine Failed parsing pipeline '{pipelineDescription}': {errorMessage}";

				throw new Exception(pipelineFailureMessage);
			}
		}
		finally
		{
			Marshal.FreeHGlobal(pipelinePointer);
			LLVM.DisposePassBuilderOptions(passOptions);

			if (machine.Handle != IntPtr.Zero)
			{
				LLVM.DisposeTargetMachine(machine);
			}
		}
	}
}
