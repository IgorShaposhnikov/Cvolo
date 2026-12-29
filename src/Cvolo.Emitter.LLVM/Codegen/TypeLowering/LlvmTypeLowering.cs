using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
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
internal sealed class LlvmTypeLowering(IReadOnlyDictionary<TypeIdentity, LLVMTypeRef> llvmStructTypes, int nativePointerBits,
	Func<PreparedPhysicalContracts?>? verifiedPhysical = null, LLVMContextRef? llvmContext = null)
{
	/// <summary>
	/// Creates the compatibility lowering route without an attached verified
	/// physical publication. Preserve the original two-argument constructor
	/// for reflection clients and compiler tooling.
	/// </summary>
	public LlvmTypeLowering(IReadOnlyDictionary<TypeIdentity, LLVMTypeRef> llvmStructTypes, int nativePointerBits)
		: this(llvmStructTypes, nativePointerBits, null)
	{
	}

	/// <summary>
	/// LLVM aggregate representations belonging to canonical semantic declarations.
	/// The registry is shared with module-level code generation and populated before body emission.
	/// </summary>
	private readonly IReadOnlyDictionary<TypeIdentity, LLVMTypeRef> _llvmStructTypes = llvmStructTypes;

	/// <summary>
	/// Target pointer width in bits used for native-sized integer types.
	/// </summary>
	private readonly int _nativePointerBits = nativePointerBits;

	/// <summary>
	/// LLVM context used to create internal representation types.
	/// </summary>
	private readonly LLVMContextRef _llvmContext = llvmContext ?? LLVMContextRef.Global;

	/// <summary>
	/// Cached safe-delegate storage type. Safe delegates currently use two pointer-sized words:
	/// one invoke pointer and one context pointer.
	/// </summary>
	private LLVMTypeRef _delegateWordType = default;

	/// <summary>
	/// The verified route uses the selected representation, not a new
	/// eligibility decision over the mutable union declaration.
	/// </summary>
	/// <remarks>
	/// When no verified physical publication is attached, the legacy source predicate
	/// <c>UnionTypeSymbol.IsNpoEligible</c> remains the transitional source-adapter decision. That
	/// fallback is owned by source-adapter emission and the isolated syntax test adapter, and
	/// retires at the 11.8 verified-module final cutover; verified emission throws on a missing
	/// union representation receipt instead of falling back.
	/// </remarks>
	private bool IsNullPointerUnion(UnionTypeSymbol union)
	{
		if (verifiedPhysical?.Invoke() is not { } physical)
			return union.IsNpoEligible;

		if (!physical.TryGetUnionPlan(union, out var plan))
			throw new InvalidOperationException($"Verified union '{union.Name}' has no representation receipt.");

		return plan.Representation == UnionRepresentation.NullPointer;
	}

	/// <summary>
	/// Lowers a semantic type to its current internal LLVM representation.
	/// </summary>
	/// <param name="type">Semantic type produced by analysis.</param>
	/// <returns>
	/// The LLVM type used when emitting normal Cvolo IR.
	/// </returns>
	public LLVMTypeRef Lower(TypeSymbol type)
	{
		ArgumentNullException.ThrowIfNull(type);

		// Managed/safe pointer values are represented as opaque byte pointers internally.
		if (type is PointerTypeSymbol)
			return LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0);

		// LLVM opaque pointers do not require a materialized pointee layout.
		// Explicit load, store and GEP operations still use the semantic element type.
		if (type is RawPointerTypeSymbol)
			return LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0);

		// Slices are represented as { data pointer, 32-bit length }.
		if (type is SliceTypeSymbol)
		{
			var opaquePtr = LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0);

			return LlvmContextTypes.Struct(_llvmContext, [opaquePtr, _llvmContext.Int32Type], false);
		}

		if (type is ArrayTypeSymbol array)
			return LLVMTypeRef.CreateArray(Lower(array.ElementType), (uint)array.Size);

		// NPO-eligible unions use the nullable-pointer representation selected by semantic analysis.
		if (type is UnionTypeSymbol union && IsNullPointerUnion(union))
			return LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0);

		// Enums use the same LLVM storage type as their declared backing type.
		if (type is EnumTypeSymbol enumType)
			return Lower(enumType.StorageType);

		// Preserve the existing safe-delegate representation exactly during extraction.
		if (type is DelegateTypeSymbol delegateType)
		{
			// Native delegate storage is one opaque pointer. Its callable type is
			// materialized from the managed native ABI plan only at the call boundary.
			// This also terminates recursive delegate/aggregate storage declarations.
			if (delegateType.IsNative)
				return LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0);

			if (_delegateWordType.Handle == 0)
			{
				_delegateWordType = LlvmContextTypes.Struct(
					_llvmContext,
					[LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0), LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0)],
					false);
			}

			return _delegateWordType;
		}

		// Declared aggregates are resolved through the module's named-type registry.
		if (type is StructTypeSymbol || type is UnionTypeSymbol)
		{
			if (!_llvmStructTypes.TryGetValue(type.Identity, out var typeRef))
			{
				throw new InvalidOperationException($"No declared LLVM aggregate representation for '{type.Name}'.");
			}

			return typeRef;
		}

		// Primitive representations are selected by semantic identity. An unresolved
		// runtime type cannot silently acquire an unrelated integer representation.
		return type.Identity.Primitive switch
		{
			PrimitiveKind.Void => _llvmContext.VoidType,
			PrimitiveKind.Int or PrimitiveKind.UInt => _llvmContext.Int32Type,
			PrimitiveKind.Long or PrimitiveKind.ULong => _llvmContext.Int64Type,
			PrimitiveKind.NInt or PrimitiveKind.NUInt => _llvmContext.GetIntType((uint)_nativePointerBits),
			PrimitiveKind.Short or PrimitiveKind.UShort => _llvmContext.Int16Type,
			PrimitiveKind.Byte or PrimitiveKind.SByte or PrimitiveKind.NChar => _llvmContext.Int8Type,
			PrimitiveKind.Char => _llvmContext.Int32Type,
			PrimitiveKind.Float => _llvmContext.FloatType,
			PrimitiveKind.Double => _llvmContext.DoubleType,
			PrimitiveKind.Bool => _llvmContext.Int1Type,
			PrimitiveKind.String => LLVMTypeRef.CreatePointer(_llvmContext.Int8Type, 0),
			_ => throw new InvalidOperationException($"No LLVM runtime representation for semantic type '{type.Name}'.")
		};
	}
}
