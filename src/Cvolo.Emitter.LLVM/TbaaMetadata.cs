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
	private readonly LLVMContextRef _context;
	private readonly AggregateLayout _layout;
	// A display name is not a semantic type identity. Physical slots are stable within
	// this module's already verified target layout.
	private readonly Dictionary<TypeIdentity, LLVMValueRef> _typeNodes = [];
	private readonly Dictionary<TypeIdentity, LLVMValueRef> _structNodes = [];
	private readonly Dictionary<(TypeIdentity StructIdentity, int FieldIndex), LLVMValueRef> _fieldNodes = [];
	private LLVMValueRef? _scalarRoot;
	private uint? _tbaaKindId;

	public TbaaMetadata(LLVMContextRef context, AggregateLayout layout)
	{
		_context = context;
		_layout = layout;
	}

	public uint TbaaKindId => _tbaaKindId ??= GetMdKindId("tbaa");

	/// <summary>
	/// Returns the !tbaa access tag for the given struct field, or null when the
	/// field is not a scalar primitive (reference/struct/union fields are untagged).
	/// </summary>
	public LLVMValueRef? GetFieldTag(StructTypeSymbol structType, int fieldIndex)
	{
		// fieldIndex is the authoritative physical slot; semantic identity is resolved
		// through the same plan that ordered the LLVM struct body.
		var fieldType = _layout.GetFieldAtPhysicalIndex(structType, fieldIndex).Type;
		if (!IsScalar(fieldType))
			return null;

		// Memory spec §4.C.1: a struct carrying a reference-layer field (ref, refvar,
		// slice, or interface) must never annotate its scalar fields, across all tiers.
		if (HasReferenceField(structType))
			return null;

		var key = (structType.Identity, fieldIndex);
		if (_fieldNodes.TryGetValue(key, out var cached))
			return cached;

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
	private ulong FieldOffset(StructTypeSymbol structType, int fieldIndex)
	{
		return checked((ulong)_layout.GetFieldOffset(structType, fieldIndex));
	}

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
	private LLVMValueRef GetStructNode(StructTypeSymbol structType)
	{
		if (_structNodes.TryGetValue(structType.Identity, out var node))
			return node;

		var operands = new List<LLVMValueRef> { MdString(structType.Name) };
		for (int physicalIndex = 0; physicalIndex < structType.Fields.Count; physicalIndex++)
		{
			var fieldType = _layout.GetFieldAtPhysicalIndex(structType, physicalIndex).Type;
			if (!IsScalar(fieldType))
				continue;

			operands.Add(GetTypeNode(fieldType));
			operands.Add(CreateOffsetTag(FieldOffset(structType, physicalIndex)));
		}

		node = CreateMDNode([.. operands]);
		_structNodes[structType.Identity] = node;
		return node;
	}

	public static bool IsScalar(TypeSymbol type)
	{
		return TypeSymbol.IsIntegerType(type) || TypeSymbol.IsFloatingPointType(type) || type == TypeSymbol.Bool;
	}

	private static bool HasReferenceField(StructTypeSymbol structType)
	{
		var visited = new HashSet<TypeSymbol>();
		return HasReferenceFieldCore(structType, visited);
	}

	private static bool HasReferenceFieldCore(TypeSymbol type, HashSet<TypeSymbol> visited)
	{
		if (!visited.Add(type))
			return false;

		return type switch
		{
			// A ref/refvar/pointer/slice/interface/protocol field can alias arbitrary
			// storage, so a struct carrying one (directly or through an embedded
			// struct/union/array) is never a TBAA participant (Memory spec §4.C.1).
			PointerTypeSymbol or RawPointerTypeSymbol or SliceTypeSymbol
				or InterfaceTypeSymbol or ProtocolTypeSymbol => true,
			StructTypeSymbol st => st.Fields.Any(f => HasReferenceFieldCore(f.Type, visited)),
			UnionTypeSymbol u => u.Fields.Any(f => HasReferenceFieldCore(f.Type, visited)),
			ArrayTypeSymbol arr => HasReferenceFieldCore(arr.ElementType, visited),
			_ => false,
		};
	}

	private LLVMValueRef ScalarRoot()
	{
		return _scalarRoot ??= CreateMDNode(new[] { MdString("scalar") });
	}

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
