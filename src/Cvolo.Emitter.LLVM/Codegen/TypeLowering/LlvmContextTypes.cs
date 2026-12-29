using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// Creates LLVM types in an explicit emission context instead of the
/// process-global LLVM context shared by concurrent test and build hosts.
/// </summary>
internal static class LlvmContextTypes
{
	/// <summary>
	/// Creates a literal struct type whose element types all belong to the supplied context.
	/// </summary>
	/// <param name="context">LLVM context that owns the created type.</param>
	/// <param name="fields">Element types of the literal struct.</param>
	/// <param name="packed">Whether the struct uses packed layout.</param>
	/// <returns>
	/// The LLVM literal struct type in the supplied context.
	/// </returns>
	internal static unsafe LLVMTypeRef Struct(LLVMContextRef context, LLVMTypeRef[] fields, bool packed)
	{
		var handles = stackalloc LLVMOpaqueType*[fields.Length];

		for (var index = 0; index < fields.Length; index++)
		{
			handles[index] = (LLVMOpaqueType*)fields[index];
		}

		return LLVMSharp.Interop.LLVM.StructTypeInContext(context, handles, (uint)fields.Length, packed ? 1 : 0);
	}

	/// <summary>
	/// Creates a constant literal struct in the supplied emission context so
	/// callable descriptors do not escape into the process-global context.
	/// </summary>
	/// <param name="context">LLVM context that owns the created constant.</param>
	/// <param name="values">Field values of the constant struct.</param>
	/// <param name="packed">Whether the struct uses packed layout.</param>
	/// <returns>
	/// The LLVM constant struct value in the supplied context.
	/// </returns>
	internal static unsafe LLVMValueRef ConstStruct(LLVMContextRef context, LLVMValueRef[] values, bool packed)
	{
		var handles = stackalloc LLVMOpaqueValue*[values.Length];

		for (var index = 0; index < values.Length; index++)
		{
			handles[index] = (LLVMOpaqueValue*)values[index];
		}

		return LLVMSharp.Interop.LLVM.ConstStructInContext(context, handles, (uint)values.Length, packed ? 1 : 0);
	}
}
