using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Normalizes an already bounds-checked integer index to the <c>i32</c> GEP index expected by the
/// per-element liveness metadata and fixed-array payload lowering. Bounds comparisons must be
/// emitted in the index's original LLVM width so wide values cannot wrap to a valid small slot;
/// only values proven in range are narrowed here.
/// </summary>
internal static class IndexNormalizer
{
	public static LLVMValueRef ToI32AfterBoundsCheck(LLVMBuilderRef builder, LLVMValueRef index)
	{
		var width = index.TypeOf.IntWidth;
		if (width == 32)
			return index;

		var indexType = index.TypeOf.Context.Int32Type;
		return width < 32
			? builder.BuildZExt(index, indexType, "index_i32")
			: builder.BuildTrunc(index, indexType, "index_i32");
	}
}
