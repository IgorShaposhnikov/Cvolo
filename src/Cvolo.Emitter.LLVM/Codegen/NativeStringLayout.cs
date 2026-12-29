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
	/// <summary>
	/// Number of pointer-sized fields in the native string header.
	/// </summary>
	internal const int FieldCount = 3;

	/// <summary>
	/// Computes the byte size of the native string header for the active target.
	/// </summary>
	/// <param name="codegen">Emission context supplying the native pointer width.</param>
	/// <returns>
	/// Header size in bytes.
	/// </returns>
	internal static int HeaderSize(CodegenContext codegen)
	{
		return FieldCount * codegen.NativePointerBytes;
	}

	/// <summary>
	/// Counts the Unicode scalar values represented by a UTF-16 string.
	/// </summary>
	/// <param name="value">String whose scalar count is measured.</param>
	/// <returns>
	/// Number of Unicode scalar values.
	/// </returns>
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
	/// <param name="codegen">Emission context receiving the module global.</param>
	/// <param name="value">String value encoded into the literal.</param>
	/// <param name="hint">Stable name hint for the generated global.</param>
	/// <param name="ordinal">Literal ordinal incremented after emission.</param>
	/// <returns>
	/// Pointer to the payload bytes.
	/// </returns>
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

	/// <summary>
	/// Loads one pointer-sized native string header field from before the payload.
	/// </summary>
	/// <param name="codegen">Emission context supplying the target width.</param>
	/// <param name="dataPointer">Pointer to the payload bytes.</param>
	/// <param name="field">Zero-based header field index.</param>
	/// <param name="name">Name assigned to the generated load.</param>
	/// <returns>
	/// Loaded header field value.
	/// </returns>
	internal static LLVMValueRef LoadField(CodegenContext codegen, LLVMValueRef dataPointer, int field, string name)
	{
		var indexType = codegen.Int64Type;
		var headerIndex = LLVMValueRef.CreateConstInt(indexType, unchecked((ulong)-(long)(HeaderSize(codegen))), true);
		var headerIndexArray = new[] { headerIndex };
		var headerBytes = codegen.Builder.BuildGEP2(codegen.Int8Type, dataPointer, headerIndexArray, "cvolo_str_header");
		var wordType = codegen.LLVMContext.GetIntType((uint)codegen.NativePointerBits);
		var fieldPointerType = LLVMTypeRef.CreatePointer(wordType, 0);
		var fields = codegen.Builder.BuildBitCast(headerBytes, fieldPointerType, "cvolo_str_fields");
		var fieldIndex = LLVMValueRef.CreateConstInt(codegen.Int32Type, (ulong)field);
		var fieldIndexArray = new[] { fieldIndex };
		var fieldPointer = codegen.Builder.BuildGEP2(wordType, fields, fieldIndexArray, name + "_ptr");

		return codegen.Builder.BuildLoad2(wordType, fieldPointer, name);
	}

	/// <summary>
	/// Loads the UTF-8 byte length stored in the native string header.
	/// </summary>
	/// <param name="codegen">Emission context supplying the target width.</param>
	/// <param name="dataPointer">Pointer to the payload bytes.</param>
	/// <param name="name">Name assigned to the generated load.</param>
	/// <returns>
	/// Header byte length widened to 64 bits.
	/// </returns>
	internal static LLVMValueRef LoadByteLength(CodegenContext codegen, LLVMValueRef dataPointer, string name)
	{
		var nativeLength = LoadField(codegen, dataPointer, 0, name + "_native");

		return ToInt64(codegen, nativeLength);
	}

	/// <summary>
	/// Loads the Unicode scalar count stored in the native string header.
	/// </summary>
	/// <param name="codegen">Emission context supplying the target width.</param>
	/// <param name="dataPointer">Pointer to the payload bytes.</param>
	/// <param name="name">Name assigned to the generated load.</param>
	/// <returns>
	/// Header scalar count widened to 64 bits.
	/// </returns>
	internal static LLVMValueRef LoadScalarCount(CodegenContext codegen, LLVMValueRef dataPointer, string name)
	{
		var nativeCount = LoadField(codegen, dataPointer, 1, name + "_native");

		return ToInt64(codegen, nativeCount);
	}

	/// <summary>
	/// Loads the ownership flags stored in the native string header.
	/// </summary>
	/// <param name="codegen">Emission context supplying the target width.</param>
	/// <param name="dataPointer">Pointer to the payload bytes.</param>
	/// <param name="name">Name assigned to the generated load.</param>
	/// <returns>
	/// Header flags widened to 64 bits.
	/// </returns>
	internal static LLVMValueRef LoadFlags(CodegenContext codegen, LLVMValueRef dataPointer, string name)
	{
		var nativeFlags = LoadField(codegen, dataPointer, 2, name + "_native");

		return ToInt64(codegen, nativeFlags);
	}

	/// <summary>
	/// Initializes the three header fields of an owned allocation before its
	/// payload becomes visible to any consumer.
	/// </summary>
	/// <param name="codegen">Emission context supplying the target width.</param>
	/// <param name="dataPointer">Pointer to the payload bytes.</param>
	/// <param name="byteLength">UTF-8 payload byte length.</param>
	/// <param name="scalarCount">Unicode scalar count of the payload.</param>
	/// <param name="flags">Ownership flags written to the header.</param>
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

	/// <summary>
	/// Widens a pointer-sized integer value to 64 bits.
	/// </summary>
	/// <param name="codegen">Emission context supplying the target width.</param>
	/// <param name="value">Pointer-sized integer value to widen.</param>
	/// <returns>
	/// Value represented as a 64-bit integer.
	/// </returns>
	private static LLVMValueRef ToInt64(CodegenContext codegen, LLVMValueRef value)
	{
		if (codegen.NativePointerBits == 64)
			return value;

		return codegen.Builder.BuildZExt(value, codegen.Int64Type, "cvolo_str_int64");
	}

	/// <summary>
	/// Writes an unsigned integer using the target pointer byte width.
	/// </summary>
	/// <param name="destination">Byte buffer receiving the encoded value.</param>
	/// <param name="offset">Offset in <paramref name="destination"/> to write at.</param>
	/// <param name="pointerBytes">Number of bytes occupied by a pointer.</param>
	/// <param name="value">Unsigned integer value to encode.</param>
	private static void WritePointerSized(byte[] destination, int offset, int pointerBytes, ulong value)
	{
		for (var index = 0; index < pointerBytes; index++)
		{
			destination[offset + index] = (byte)((value >> (index * 8)) & 0xFF);
		}
	}
}
