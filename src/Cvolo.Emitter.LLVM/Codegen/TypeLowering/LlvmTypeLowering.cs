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
	Func<PreparedPhysicalContracts?>? verifiedPhysical = null)
{
	/// <summary>
	/// Creates the compatibility lowering route without an attached verified
	/// physical publication. Preserve the original two-argument constructor
	/// for reflection clients and compiler tooling.
	/// </summary>
	internal LlvmTypeLowering(IReadOnlyDictionary<TypeIdentity, LLVMTypeRef> llvmStructTypes, int nativePointerBits)
		: this(llvmStructTypes, nativePointerBits, null)
	{
	}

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
	/// The verified route uses the selected representation, not a new
	/// eligibility decision over the mutable union declaration.
	/// </summary>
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
	/// <param name="t">Semantic type produced by analysis.</param>
	/// <returns>The LLVM type used when emitting normal Cvolo IR.</returns>
	public LLVMTypeRef Lower(TypeSymbol t)
	{
		ArgumentNullException.ThrowIfNull(t);

		// Managed/safe pointer values are represented as opaque byte pointers internally.
		if (t is PointerTypeSymbol)
			return LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);

		// LLVM opaque pointers do not require a materialized pointee layout.
		// Explicit load, store and GEP operations still use the semantic element type.
		if (t is RawPointerTypeSymbol)
			return LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);

		// Slices are represented as { data pointer, 32-bit length }.
		if (t is SliceTypeSymbol)
		{
			var opaquePtr = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
			return LLVMTypeRef.CreateStruct(new LLVMTypeRef[] { opaquePtr, LLVMTypeRef.Int32 }, false);
		}

		if (t is ArrayTypeSymbol arr)
			return LLVMTypeRef.CreateArray(Lower(arr.ElementType), (uint)arr.Size);

		// NPO-eligible unions use the nullable-pointer representation selected by semantic analysis.
		if (t is UnionTypeSymbol union && IsNullPointerUnion(union))
			return LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);

		// Enums use the same LLVM storage type as their declared backing type.
		if (t is EnumTypeSymbol enumType)
			return Lower(enumType.StorageType);

		// Preserve the existing safe-delegate representation exactly during extraction.
		if (t is DelegateTypeSymbol delegateType)
		{
			// Native delegate storage is one opaque pointer. Its callable type is
			// materialized from the managed native ABI plan only at the call boundary.
			// This also terminates recursive delegate/aggregate storage declarations.
			if (delegateType.IsNative)
				return LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);

			if (_delegateWordType.Handle == 0)
				_delegateWordType = LLVMTypeRef.CreateStruct(
					[LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0)], false);
			return _delegateWordType;
		}

		// Declared aggregates are resolved through the module's named-type registry.
		if (t is StructTypeSymbol || t is UnionTypeSymbol)
		{
			// The compiler-owned sink carrier uses the same hidden storage fields
			// as managed layout. Their order is fixed by the sequential layout policy.
			if (t is StructTypeSymbol { IsCanonicalFormatter: true } formatter)
			{
				if (_formatterType.Handle == 0)
				{
					IReadOnlyList<StructFieldSymbol> fields;
					if (verifiedPhysical?.Invoke() is { } physical)
					{
						if (!physical.TryGetStructFields(formatter, out var captured))
							throw new InvalidOperationException("Verified Formatter has no physical field receipt.");

						fields = captured;
					}
					else
					{
						fields = formatter.StorageFields;
					}

					_formatterType = LLVMTypeRef.CreateStruct(fields.Select(field => Lower(field.Type)).ToArray(), false);
				}

				return _formatterType;
			}

			if (!_llvmStructTypes.TryGetValue(t.Identity, out var typeRef))
			{
				throw new InvalidOperationException($"No declared LLVM aggregate representation for '{t.Name}'.");
			}

			return typeRef;
		}

		// Primitive representations are selected by semantic identity. An unresolved
		// runtime type cannot silently acquire an unrelated integer representation.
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
			_ => throw new InvalidOperationException($"No LLVM runtime representation for semantic type '{t.Name}'.")
		};
	}
}
