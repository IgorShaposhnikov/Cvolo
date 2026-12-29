using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// Builds and caches LLVM '!tbaa' (Type-Based Alias Analysis) metadata in the
/// struct-path schema accepted by the LLVM verifier: a "scalar" root node, one
/// leaf base node per primitive type, one struct node per struct type whose
/// embedded field descriptors enumerate the scalar members as (type, byte
/// offset) pairs, and one access tag per scalar field of the form
/// {struct node, leaf node, i64 byte offset}. Reference-layer fields
/// (ref/refvar/pointer) are never annotated.
/// </summary>
internal sealed class TbaaMetadata
{
	/// <summary>
	/// LLVM context owning all generated TBAA metadata.
	/// </summary>
	private readonly LLVMContextRef _context;

	/// <summary>
	/// Aggregate layout used to resolve physical fields and offsets.
	/// </summary>
	private readonly AggregateLayout _layout;

	// A display name is not a semantic type identity. Physical slots are stable within
	// this module's already verified target layout.
	/// <summary>
	/// Cached TBAA leaf nodes keyed by semantic type identity.
	/// </summary>
	private readonly Dictionary<TypeIdentity, LLVMValueRef> _typeNodes = [];

	/// <summary>
	/// Cached TBAA struct nodes keyed by semantic type identity.
	/// </summary>
	private readonly Dictionary<TypeIdentity, LLVMValueRef> _structNodes = [];

	/// <summary>
	/// Cached field access tags keyed by struct identity and physical field index.
	/// </summary>
	private readonly Dictionary<(TypeIdentity StructIdentity, int FieldIndex), LLVMValueRef> _fieldNodes = [];

	/// <summary>
	/// Lazily created scalar root metadata node.
	/// </summary>
	private LLVMValueRef? _scalarRoot;

	/// <summary>
	/// Lazily resolved LLVM metadata kind identifier for TBAA.
	/// </summary>
	private uint? _tbaaKindId;

	/// <summary>
	/// Creates TBAA metadata builder for one LLVM context and aggregate layout.
	/// </summary>
	/// <param name="context">LLVM context owning all metadata nodes.</param>
	/// <param name="layout">Aggregate layout resolving field types and offsets.</param>
	public TbaaMetadata(LLVMContextRef context, AggregateLayout layout)
	{
		_context = context;
		_layout = layout;
	}

	/// <summary>
	/// Gets the LLVM metadata kind identifier for TBAA.
	/// </summary>
	public uint TbaaKindId
	{
		get
		{
			return _tbaaKindId ??= GetMdKindId("tbaa");
		}
	}

	/// <summary>
	/// Returns the !tbaa access tag for the given struct field, or null when the
	/// field is not a scalar primitive (reference/struct/union fields are untagged).
	/// </summary>
	/// <param name="structType">Struct type owning the field.</param>
	/// <param name="fieldIndex">Physical field index within the struct.</param>
	/// <returns>
	/// The field access tag, or null when the field is not eligible for TBAA.
	/// </returns>
	public LLVMValueRef? GetFieldTag(StructTypeSymbol structType, int fieldIndex)
	{
		// fieldIndex is the authoritative physical slot; semantic identity is resolved
		// through the same plan that ordered the LLVM struct body.
		var fieldType = _layout.GetFieldAtPhysicalIndex(structType, fieldIndex).Type;
		if (!IsScalar(fieldType))
		{
			return null;
		}

		// Memory spec §4.C.1: a struct carrying a reference-layer field (ref, refvar,
		// slice, or interface) must never annotate its scalar fields, across all tiers.
		if (HasReferenceField(structType))
		{
			return null;
		}

		var key = (structType.Identity, fieldIndex);
		if (_fieldNodes.TryGetValue(key, out var cached))
		{
			return cached;
		}

		var structNode = GetStructNode(structType);
		var typeNode = GetTypeNode(fieldType);
		var offsetTag = CreateOffsetTag(FieldOffset(structType, fieldIndex));
		var tag = CreateMDNode(new[] { structNode, typeNode, offsetTag });
		_fieldNodes[key] = tag;

		return tag;
	}

	/// <summary>
	/// Reads the authoritative offset. Declaration emission has already verified the complete
	/// aggregate representation against LLVM target data before any field accesses are emitted.
	/// </summary>
	/// <param name="structType">Struct type owning the field.</param>
	/// <param name="fieldIndex">Physical field index within the struct.</param>
	/// <returns>
	/// The verified field offset in bytes.
	/// </returns>
	private ulong FieldOffset(StructTypeSymbol structType, int fieldIndex)
	{
		return checked((ulong)_layout.GetFieldOffset(structType, fieldIndex));
	}

	/// <summary>
	/// Creates the metadata value wrapper for a byte offset.
	/// </summary>
	/// <param name="offset">Byte offset encoded as metadata.</param>
	/// <returns>
	/// The offset wrapped as an LLVM metadata value.
	/// </returns>
	private LLVMValueRef CreateOffsetTag(ulong offset)
	{
		var offsetConst = LLVMValueRef.CreateConstInt(_context.Int64Type, offset, false);
		LLVMValueRef offsetTag;
		unsafe
		{
			offsetTag = LLVMSharp.Interop.LLVM.MetadataAsValue(_context, LLVMSharp.Interop.LLVM.ValueAsMetadata(offsetConst));
		}

		return offsetTag;
	}

	/// <summary>
	/// The named struct node embedding a (leaf type node, byte offset) field
	/// descriptor pair for every scalar member, in ascending offset order.
	/// </summary>
	/// <param name="structType">Struct type whose TBAA node is resolved.</param>
	/// <returns>
	/// The cached struct metadata node.
	/// </returns>
	private LLVMValueRef GetStructNode(StructTypeSymbol structType)
	{
		if (_structNodes.TryGetValue(structType.Identity, out var node))
		{
			return node;
		}

		var operands = new List<LLVMValueRef> { MdString(structType.Name) };

		for (int physicalIndex = 0; physicalIndex < structType.Fields.Count; physicalIndex++)
		{
			var fieldType = _layout.GetFieldAtPhysicalIndex(structType, physicalIndex).Type;
			if (!IsScalar(fieldType))
			{
				continue;
			}

			operands.Add(GetTypeNode(fieldType));
			operands.Add(CreateOffsetTag(FieldOffset(structType, physicalIndex)));
		}

		node = CreateMDNode([.. operands]);
		_structNodes[structType.Identity] = node;

		return node;
	}

	/// <summary>
	/// Checks whether a type is a scalar primitive eligible for TBAA tagging.
	/// </summary>
	/// <param name="type">Semantic type to classify.</param>
	/// <returns>
	/// True when the type is integer, floating-point, or boolean.
	/// </returns>
	public static bool IsScalar(TypeSymbol type)
	{
		return TypeSymbol.IsIntegerType(type) || TypeSymbol.IsFloatingPointType(type) || type == TypeSymbol.Bool;
	}

	/// <summary>
	/// Checks whether a struct transitively contains a reference-layer field.
	/// </summary>
	/// <param name="structType">Struct type to inspect.</param>
	/// <returns>
	/// True when any direct or nested field can alias arbitrary storage.
	/// </returns>
	private static bool HasReferenceField(StructTypeSymbol structType)
	{
		var visited = new HashSet<TypeSymbol>();

		return HasReferenceFieldCore(structType, visited);
	}

	/// <summary>
	/// Recursively checks a type for reference-layer fields while preventing cycles.
	/// </summary>
	/// <param name="type">Type being inspected.</param>
	/// <param name="visited">Set of already visited types.</param>
	/// <returns>
	/// True when the type is or contains a reference-layer field.
	/// </returns>
	private static bool HasReferenceFieldCore(TypeSymbol type, HashSet<TypeSymbol> visited)
	{
		if (!visited.Add(type))
		{
			return false;
		}

		return type switch
		{
			// A ref/refvar/pointer/slice/interface/protocol field can alias arbitrary
			// storage, so a struct carrying one (directly or through an embedded
			// struct/union/array) is never a TBAA participant (Memory spec §4.C.1).
			PointerTypeSymbol or RawPointerTypeSymbol or SliceTypeSymbol
				or InterfaceTypeSymbol or ProtocolTypeSymbol => true,
			StructTypeSymbol st => st.Fields.Any(field => HasReferenceFieldCore(field.Type, visited)),
			UnionTypeSymbol u => u.Fields.Any(field => HasReferenceFieldCore(field.Type, visited)),
			ArrayTypeSymbol arr => HasReferenceFieldCore(arr.ElementType, visited),
			_ => false,
		};
	}

	/// <summary>
	/// Gets or creates the scalar root metadata node.
	/// </summary>
	/// <returns>
	/// The scalar root metadata node.
	/// </returns>
	private LLVMValueRef ScalarRoot()
	{
		return _scalarRoot ??= CreateMDNode(new[] { MdString("scalar") });
	}

	/// <summary>
	/// Gets or creates the leaf metadata node for a scalar type.
	/// </summary>
	/// <param name="type">Scalar type represented by the leaf node.</param>
	/// <returns>
	/// The cached leaf metadata node.
	/// </returns>
	private LLVMValueRef GetTypeNode(TypeSymbol type)
	{
		if (!_typeNodes.TryGetValue(type.Identity, out var node))
		{
			node = CreateMDNode(new[] { MdString(type.Name), ScalarRoot() });
			_typeNodes[type.Identity] = node;
		}

		return node;
	}

	/// <summary>
	/// Creates a metadata node in this session's LLVM context so module
	/// metadata nodes never belong to another emission context.
	/// </summary>
	/// <param name="operands">Operands of the metadata node.</param>
	/// <returns>
	/// The newly created metadata node.
	/// </returns>
	private LLVMValueRef CreateMDNode(LLVMValueRef[] operands)
	{
		unsafe
		{
			var handles = stackalloc LLVMOpaqueValue*[operands.Length];

			for (var index = 0; index < operands.Length; index++)
			{
				handles[index] = (LLVMOpaqueValue*)operands[index];
			}

			return LLVMSharp.Interop.LLVM.MDNodeInContext(_context, handles, (uint)operands.Length);
		}
	}

	/// <summary>
	/// Resolves the TBAA metadata kind identifier for this session's LLVM
	/// context.
	/// </summary>
	/// <param name="name">Metadata kind name.</param>
	/// <returns>
	/// The context-local metadata kind identifier.
	/// </returns>
	private uint GetMdKindId(string name)
	{
		unsafe
		{
			var bytes = System.Text.Encoding.UTF8.GetBytes(name);
			fixed (byte* namePtr = bytes)
			{
				return LLVMSharp.Interop.LLVM.GetMDKindIDInContext(_context, (sbyte*)namePtr, (uint)bytes.Length);
			}
		}
	}

	/// <summary>
	/// Creates a metadata string node in this session's LLVM context.
	/// </summary>
	/// <param name="value">UTF-16 string encoded as metadata text.</param>
	/// <returns>
	/// The newly created metadata string node.
	/// </returns>
	private LLVMValueRef MdString(string value)
	{
		unsafe
		{
			var bytes = System.Text.Encoding.UTF8.GetBytes(value);
			fixed (byte* valuePtr = bytes)
			{
				return LLVMSharp.Interop.LLVM.MDStringInContext(_context, (sbyte*)valuePtr, (uint)bytes.Length);
			}
		}
	}
}
