using System.Globalization;
using System.Text;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen;

/// <summary>
/// Shared physical layout of the native immutable UTF-8 string ABI. A string value is the
/// address of its first payload byte; three pointer-sized header fields precede that byte:
/// byte length, Unicode scalar count and ownership flags (0 static, 1 owned). The payload is
/// always followed by one initialized zero byte at offset byte length.
/// </summary>
internal static class NativeStringLayout
{
	internal const int FieldCount = 3;

	internal static int HeaderSize(CodegenContext codegen)
	{
		return FieldCount * codegen.NativePointerBytes;
	}

	internal static int ScalarCount(string value)
	{
		var count = 0;
		var index = 0;
		while (index < value.Length)
		{
			Rune.DecodeFromUtf16(value.AsSpan(index), out _, out var consumed);
			index += consumed;
			count++;
		}

		return count;
	}

	/// <summary>
	/// Emits a static read-only blob with the header directly before the UTF-8 payload and a
	/// mandatory trailing NUL. The returned pointer addresses the payload, never the header.
	/// </summary>
	internal static LLVMValueRef CreateStaticLiteral(CodegenContext codegen, string value, string hint, ref int ordinal)
	{
		var payload = Encoding.UTF8.GetBytes(value);
		var headerSize = HeaderSize(codegen);
		var pointerBytes = codegen.NativePointerBytes;
		var total = checked(headerSize + payload.Length + 1);
		var bytes = new byte[total];
		WritePointerSized(bytes, 0, pointerBytes, (ulong)payload.Length);
		WritePointerSized(bytes, pointerBytes, pointerBytes, (ulong)ScalarCount(value));
		WritePointerSized(bytes, pointerBytes * 2, pointerBytes, 0);
		Array.Copy(payload, 0, bytes, headerSize, payload.Length);
		var constants = new LLVMValueRef[total];
		for (var index = 0; index < total; index++)
		{
			constants[index] = LLVMValueRef.CreateConstInt(codegen.Int8Type, (ulong)bytes[index]);
		}

		var arrayType = LLVMTypeRef.CreateArray(codegen.Int8Type, (uint)total);
		var initializer = LLVMValueRef.CreateConstArray(codegen.Int8Type, constants);
		var name = string.Create(CultureInfo.InvariantCulture, $".cvolo.str.{hint}.{ordinal++}");
		var global = codegen.Module.AddGlobal(arrayType, name);
		global.Linkage = LLVMLinkage.LLVMInternalLinkage;
		global.IsGlobalConstant = true;
		global.Initializer = initializer;
		global.Alignment = (uint)pointerBytes;
		var payloadIndex = new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(codegen.Int32Type, 0),
			LLVMValueRef.CreateConstInt(codegen.Int32Type, (ulong)headerSize)
		};
		var payloadPointer = codegen.Builder.BuildGEP2(arrayType, global, payloadIndex, "cvolo_str_data");
		return payloadPointer;
	}

	internal static LLVMValueRef LoadField(CodegenContext codegen, LLVMValueRef dataPointer, int field, string name)
	{
		var indexType = codegen.Int64Type;
		var headerIndex = LLVMValueRef.CreateConstInt(indexType, unchecked((ulong)-(long)(HeaderSize(codegen))), true);
		var headerBytes = codegen.Builder.BuildGEP2(codegen.Int8Type, dataPointer, new[] { headerIndex }, "cvolo_str_header");
		var wordType = codegen.LLVMContext.GetIntType((uint)codegen.NativePointerBits);
		var fieldPointerType = LLVMTypeRef.CreatePointer(wordType, 0);
		var fields = codegen.Builder.BuildBitCast(headerBytes, fieldPointerType, "cvolo_str_fields");
		var fieldIndex = LLVMValueRef.CreateConstInt(codegen.Int32Type, (ulong)field);
		var fieldPointer = codegen.Builder.BuildGEP2(wordType, fields, new[] { fieldIndex }, name + "_ptr");
		return codegen.Builder.BuildLoad2(wordType, fieldPointer, name);
	}

	internal static LLVMValueRef LoadByteLength(CodegenContext codegen, LLVMValueRef dataPointer, string name)
	{
		return ToInt64(codegen, LoadField(codegen, dataPointer, 0, name + "_native"));
	}

	internal static LLVMValueRef LoadScalarCount(CodegenContext codegen, LLVMValueRef dataPointer, string name)
	{
		return ToInt64(codegen, LoadField(codegen, dataPointer, 1, name + "_native"));
	}

	internal static LLVMValueRef LoadFlags(CodegenContext codegen, LLVMValueRef dataPointer, string name)
	{
		return ToInt64(codegen, LoadField(codegen, dataPointer, 2, name + "_native"));
	}

	/// <summary>
	/// Initializes the three header fields of an owned allocation before its
	/// payload becomes visible to any consumer.
	/// </summary>
	internal static void StoreHeader(CodegenContext codegen, LLVMValueRef dataPointer, LLVMValueRef byteLength, LLVMValueRef scalarCount, ulong flags)
	{
		var indexType = codegen.Int64Type;
		var headerIndex = LLVMValueRef.CreateConstInt(indexType, unchecked((ulong)-(long)(HeaderSize(codegen))), true);
		var headerBytes = codegen.Builder.BuildGEP2(codegen.Int8Type, dataPointer, new[] { headerIndex }, "cvolo_str_header_store");
		var wordType = codegen.LLVMContext.GetIntType((uint)codegen.NativePointerBits);
		var fieldPointerType = LLVMTypeRef.CreatePointer(wordType, 0);
		var fields = codegen.Builder.BuildBitCast(headerBytes, fieldPointerType, "cvolo_str_fields_store");
		var values = new[] { byteLength, scalarCount, LLVMValueRef.CreateConstInt(codegen.Int64Type, flags) };
		for (var field = 0; field < values.Length; field++)
		{
			var stored = codegen.NativePointerBits == 64
				? values[field]
				: codegen.Builder.BuildTrunc(values[field], wordType, "cvolo_str_field_trunc");
			var fieldIndex = LLVMValueRef.CreateConstInt(codegen.Int32Type, (ulong)field);
			var fieldPointer = codegen.Builder.BuildGEP2(wordType, fields, new[] { fieldIndex }, "cvolo_str_field_ptr");
			codegen.Builder.BuildStore(stored, fieldPointer);
		}
	}

	private static LLVMValueRef ToInt64(CodegenContext codegen, LLVMValueRef value)
	{
		if (codegen.NativePointerBits == 64)
			return value;

		return codegen.Builder.BuildZExt(value, codegen.Int64Type, "cvolo_str_int64");
	}

	private static void WritePointerSized(byte[] destination, int offset, int pointerBytes, ulong value)
	{
		for (var index = 0; index < pointerBytes; index++)
		{
			destination[offset + index] = (byte)((value >> (index * 8)) & 0xFF);
		}
	}
}
