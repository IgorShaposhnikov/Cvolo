using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Symbols.Base;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Checks physical ABI storage against semantic layout facts without deriving a new plan.
/// </summary>
internal static class AbiStorageVerifier
{
	/// <summary>
	/// Checks direct values against a concrete managed object layout.
	/// Void is the only result without object storage.
	/// </summary>
	public static void VerifyDirectValue(CodegenContext codegen, AbiValuePlan plan, LLVMTypeRef physicalType)
	{
		if (plan.SemanticType.Equals(TypeSymbol.Void))
		{
			if (physicalType.Kind != LLVMTypeKind.LLVMVoidTypeKind)
				throw new InvalidOperationException("Void ABI result has a physical value.");

			return;
		}

		if (plan.IsBooleanValue && (physicalType.Kind != LLVMTypeKind.LLVMIntegerTypeKind || physicalType.IntWidth != 1))
			throw new InvalidOperationException("Boolean ABI value must use a one-bit integer.");

		var binding = codegen.BindingContext ?? throw new InvalidOperationException("ABI verification requires semantic binding.");
		if (!binding.LayoutService.TryGetLayout(plan.SemanticType, out var layout))
			throw new InvalidOperationException($"ABI value '{plan.SemanticType.Name}' has no concrete managed layout.");

		Verify(codegen, plan.SemanticType.Name, physicalType, layout.Size, layout.Alignment);
	}

	/// <summary>
	/// Rejects incomplete or mismatched storage using LLVM allocation size, not store size.
	/// </summary>
	public static unsafe void Verify(CodegenContext codegen, string name, LLVMTypeRef physicalType, long size, long alignment)
	{
		if (!physicalType.IsSized)
			throw new InvalidOperationException($"LLVM type '{name}' has no complete ABI storage representation.");

		var targetData = LLVMTargetDataRef.FromStringRepresentation(codegen.Module.DataLayout);
		try
		{
			var actualSize = targetData.ABISizeOfType(physicalType);
			var actualAlignment = targetData.ABIAlignmentOfType(physicalType);
			if (actualSize != checked((ulong)size) || actualAlignment != checked((uint)alignment))
			{
				throw new InvalidOperationException($"LLVM ABI storage disagrees with '{name}': expected size/alignment {size}/{alignment}, actual {actualSize}/{actualAlignment}.");
			}
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetData(targetData);
		}
	}
}
