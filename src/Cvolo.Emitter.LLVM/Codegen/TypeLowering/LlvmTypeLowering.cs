using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Converts Cvolo semantic types into the LLVM types used by the compiler's internal IR.
/// </summary>
/// <remarks>
/// This class intentionally models only the compiler's internal representation. Native ABI
/// classification, parameter coercion, return classification, and platform calling-convention
/// rules belong to a separate native-ABI layer.
///
/// The implementation preserves the pre-refactoring behavior exactly. In particular, the
/// <c>bool -&gt; i1</c> choice is retained; native-sized integers (<c>nint</c>/<c>nuint</c>) are
/// lowered to the target pointer width supplied at construction time.
/// </remarks>
internal sealed class LlvmTypeLowering(IReadOnlyDictionary<TypeIdentity, LLVMTypeRef> llvmStructTypes, int nativePointerBits)
{
	/// <summary>
	/// LLVM aggregate representations belonging to canonical semantic declarations.
	/// The registry is shared with module-level code generation and populated before body emission.
	/// </summary>
	private readonly IReadOnlyDictionary<TypeIdentity, LLVMTypeRef> _llvmStructTypes = llvmStructTypes;

	private readonly int _nativePointerBits = nativePointerBits;

	/// <summary>
	/// Cached safe-delegate storage type. Safe delegates currently use two pointer-sized words:
	/// one invoke pointer and one context pointer.
	/// </summary>
	private LLVMTypeRef _delegateWordType = default;

	/// <summary>
	/// Cached Formatter storage type: <c>{ void* sinkContext, void (*sinkWrite)(void*, i8*, i64) }</c>.
	/// The compiler owns this representation; source code never observes the fields.
	/// </summary>
	private LLVMTypeRef _formatterType = default;

	/// <summary>
	/// Lowers a semantic type to its current internal LLVM representation.
	/// </summary>
	/// <param name="t">Semantic type produced by analysis.</param>
	/// <returns>The LLVM type used when emitting normal Cvolo IR.</returns>
	public LLVMTypeRef Lower(TypeSymbol t)
	{
		// Preserve the previous defensive fallback used by CodeGenerator.GetLLVMType.
		if (t is null)
			return LLVMTypeRef.Int32;

		// Managed/safe pointer values are represented as opaque byte pointers internally.
		if (t is PointerTypeSymbol)
			return LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);

		// Raw pointers preserve their element type in the current LLVM representation.
		if (t is RawPointerTypeSymbol rawPtr)
			return LLVMTypeRef.CreatePointer(Lower(rawPtr.ElementType), 0);

		// Slices are represented as { data pointer, 32-bit length }.
		if (t is SliceTypeSymbol)
		{
			var opaquePtr = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
			return LLVMTypeRef.CreateStruct(new LLVMTypeRef[] { opaquePtr, LLVMTypeRef.Int32 }, false);
		}

		if (t is ArrayTypeSymbol arr)
			return LLVMTypeRef.CreateArray(Lower(arr.ElementType), (uint)arr.Size);

		// NPO-eligible unions use the nullable-pointer representation selected by semantic analysis.
		if (t is UnionTypeSymbol union && union.IsNpoEligible)
			return LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);

		// Enums use the same LLVM storage type as their declared backing type.
		if (t is EnumTypeSymbol enumType)
			return Lower(enumType.StorageType);

		// Preserve the existing safe-delegate representation exactly during extraction.
		if (t is DelegateTypeSymbol delegateType)
		{
			// Native delegates carry a single function pointer: null==0, one direct call target.
			if (delegateType.IsNative)
			{
				var paramTypes = delegateType.Parameters.Select(p => Lower(p.Type)).ToArray();
				return LLVMTypeRef.CreatePointer(LLVMTypeRef.CreateFunction(Lower(delegateType.ReturnType), paramTypes), 0);
			}

			if (_delegateWordType.Handle == 0)
				_delegateWordType = LLVMTypeRef.CreateStruct(
					[LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0)], false);
			return _delegateWordType;
		}

		// Declared aggregates are resolved through the module's named-type registry.
		if (t is StructTypeSymbol || t is UnionTypeSymbol)
		{
			// The canonical Base Formatter builtin is the compiler-owned sink carrier. Its LLVM
			// representation is fixed here (never materialized from a source-declared layout) so
			// every formatting path shares one sink word layout.
			if (t is StructTypeSymbol { Name: "Formatter" })
			{
				if (_formatterType.Handle == 0)
				{
					var opaquePtr = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
					_formatterType = LLVMTypeRef.CreateStruct([opaquePtr, opaquePtr], false);
				}

				return _formatterType;
			}

			if (!_llvmStructTypes.TryGetValue(t.Identity, out var typeRef))
			{
				throw new InvalidOperationException($"No declared LLVM aggregate representation for '{t.Name}'.");
			}

			return typeRef;
		}

		// Primitive representations are selected by semantic identity, never by a
		// declaration's display name. The legacy recovery path remains separate.
		return t.Identity.Primitive switch
		{
			PrimitiveKind.Void => LLVMTypeRef.Void,
			PrimitiveKind.Int or PrimitiveKind.UInt => LLVMTypeRef.Int32,
			PrimitiveKind.Long or PrimitiveKind.ULong => LLVMTypeRef.Int64,
			PrimitiveKind.NInt or PrimitiveKind.NUInt => LLVMContextRef.Global.GetIntType((uint)_nativePointerBits),
			PrimitiveKind.Short or PrimitiveKind.UShort => LLVMTypeRef.Int16,
			PrimitiveKind.Byte or PrimitiveKind.SByte or PrimitiveKind.Char => LLVMTypeRef.Int8,
			PrimitiveKind.Float => LLVMTypeRef.Float,
			PrimitiveKind.Double => LLVMTypeRef.Double,
			PrimitiveKind.Bool => LLVMTypeRef.Int1,
			PrimitiveKind.String => LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0),
			_ when t.Name == "ptr" => LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0),
			_ => LLVMTypeRef.Int32
		};
	}
}
