using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// Resolves the LLVM target triple and its ABI data-layout string, and applies
/// them to a module. Owns no long-lived native handles: every target machine it
/// creates is disposed before returning.
/// </summary>
public sealed class TargetLayout
{
	/// <summary>
	/// Target triple and ABI data layout.
	/// </summary>
	/// <param name="Triple">LLVM target triple.</param>
	/// <param name="DataLayout">LLVM ABI data-layout string.</param>
	public sealed record Info(string Triple, string DataLayout);

	/// <summary>
	/// Returns the host triple, or <paramref name="explicitTriple"/> when supplied.
	/// Throws if LLVM was not initialized or returned an empty triple.
	/// </summary>
	/// <param name="explicitTriple">Optional explicit target triple overriding the host triple.</param>
	/// <returns>
	/// The selected target triple.
	/// </returns>
	public unsafe string ResolveTriple(string? explicitTriple = null)
	{
		if (!string.IsNullOrEmpty(explicitTriple))
		{
			return explicitTriple!;
		}

		var nativeTriple = LLVMSharp.Interop.LLVM.GetDefaultTargetTriple();
		if (nativeTriple == null)
		{
			throw new InvalidOperationException(
				"LLVM GetDefaultTargetTriple returned null. " +
				"Ensure LLVM.InitializeAllTargets()/InitializeAllTargetInfos()/InitializeAllTargetMCs() " +
				"ran before creating any module.");
		}

		string triple;

		try
		{
			triple = Marshal.PtrToStringAnsi((IntPtr)nativeTriple) ?? string.Empty;
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeMessage(nativeTriple);
		}

		if (string.IsNullOrEmpty(triple))
		{
			throw new InvalidOperationException(
				"LLVM returned an empty default triple. The target registry was not initialized.");
		}

		return triple;
	}

	/// <summary>
	/// Creates a target machine for <paramref name="triple"/> and returns its ABI
	/// data-layout string. The machine is disposed before returning; only the
	/// managed string survives.
	/// </summary>
	/// <param name="triple">Target triple whose data layout is resolved.</param>
	/// <param name="optLevel">Code-generation optimization level for the temporary target machine.</param>
	/// <returns>
	/// The resolved ABI data-layout string.
	/// </returns>
	public unsafe string ResolveDataLayout(
		string triple,
		LLVMCodeGenOptLevel optLevel = LLVMCodeGenOptLevel.LLVMCodeGenLevelDefault)
	{
		var target = LLVMTargetRef.GetTargetFromTriple(triple);
		if (target.Handle == IntPtr.Zero)
		{
			var lookupFailureMessage = $"LLVM target registry lookup failed for '{triple}'. " +
				"Ensure native target registries are initialized and not pruned by IL trimming.";

			throw new InvalidOperationException(lookupFailureMessage);
		}

		var machine = target.CreateTargetMachine(
			triple,
			cpu: "generic",
			features: "",
			optLevel,
			LLVMRelocMode.LLVMRelocDefault,
			LLVMCodeModel.LLVMCodeModelDefault);

		if (machine.Handle == IntPtr.Zero)
		{
			var machineFailureMessage = $"Failed to create target machine for '{triple}'.";

			throw new InvalidOperationException(machineFailureMessage);
		}

		try
		{
			var dataLayout = machine.CreateTargetDataLayout();

			try
			{
				var dataLayoutNative = LLVMSharp.Interop.LLVM.CopyStringRepOfTargetData(dataLayout);

				try
				{
					return Marshal.PtrToStringAnsi((IntPtr)dataLayoutNative) ?? string.Empty;
				}
				finally
				{
					LLVMSharp.Interop.LLVM.DisposeMessage(dataLayoutNative);
				}
			}
			finally
			{
				LLVMSharp.Interop.LLVM.DisposeTargetData(dataLayout);
			}
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetMachine(machine);
		}
	}

	/// <summary>
	/// Shorthand: resolves triple + data layout and applies them to a module.
	/// </summary>
	/// <param name="module">Module receiving the target triple and data layout.</param>
	/// <param name="explicitTriple">Optional explicit target triple overriding the host triple.</param>
	/// <returns>
	/// The resolved target triple and data layout applied to the module.
	/// </returns>
	public Info Apply(LLVMModuleRef module, string? explicitTriple = null)
	{
		var triple = ResolveTriple(explicitTriple);
		var dataLayout = ResolveDataLayout(triple);
		module.Target = triple;
		module.DataLayout = dataLayout;

		return new Info(triple, dataLayout);
	}

	/// <summary>
	/// Reads the default address space pointer width from the actual LLVM target data.
	/// Non-default address spaces do not affect native Cvolo pointer representation.
	/// </summary>
	/// <param name="dataLayout">LLVM data-layout string to inspect.</param>
	/// <returns>
	/// Default address-space pointer width in bits.
	/// </returns>
	public static unsafe int ResolvePointerBits(string? dataLayout)
	{
		if (string.IsNullOrWhiteSpace(dataLayout))
		{
			throw new InvalidOperationException("A resolved LLVM data layout is required.");
		}

		var targetData = LLVMTargetDataRef.FromStringRepresentation(dataLayout);

		try
		{
			var pointerBytes = LLVMSharp.Interop.LLVM.PointerSize(targetData);
			if (pointerBytes == 0)
			{
				throw new InvalidOperationException("LLVM returned an invalid native pointer width.");
			}

			return checked((int)pointerBytes * 8);
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetData(targetData);
		}
	}
}
