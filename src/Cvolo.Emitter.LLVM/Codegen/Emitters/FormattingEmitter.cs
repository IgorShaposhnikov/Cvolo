using Cvolo.Analysis.Symbols.Base;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits verified physical formatting operations and formatter sinks into
/// LLVM IR using only the selected formatter carrier and physical values.
/// </summary>
internal sealed class FormattingEmitter(CodegenContext codegen)
{
	private readonly LLVMTypeRef _voidType = codegen.VoidType;
	private readonly LLVMTypeRef _int8Type = codegen.Int8Type;
	private readonly LLVMTypeRef _int32Type = codegen.Int32Type;
	private readonly LLVMTypeRef _int64Type = codegen.Int64Type;
	private readonly LLVMTypeRef _i8PointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);

	/// <summary>
	/// Name of the generated console sink function.
	/// </summary>
	private const string ConsoleSinkName = "$__cvolo_console_sink";

	/// <summary>
	/// Cached console sink function once it has been declared.
	/// </summary>
	private LLVMValueRef? _consoleSink;

	/// <summary>
	/// Formatter carrier selected for verified physical operations.
	/// </summary>
	private TypeSymbol? _preparedFormatter;

	/// <summary>
	/// Shared LLVM instruction builder for the active emission session.
	/// </summary>
	private LLVMBuilderRef Builder
	{
		get => codegen.Builder;
	}

	/// <summary>
	/// Selects the exact prepared formatter carrier for verified physical
	/// operations rather than consulting source type registries.
	/// </summary>
	internal void UsePreparedFormatter(TypeSymbol formatter)
	{
		_preparedFormatter = formatter;
	}

	/// <summary>
	/// Gets the formatter carrier required by verified physical formatting operations.
	/// </summary>
	private TypeSymbol FormatterType
	{
		get
		{
			var formatter = _preparedFormatter;
			if (formatter is not null)
				return formatter;

			throw new InvalidOperationException("Verified formatting emission requires a prepared formatter carrier.");
		}
	}

	/// <summary>
	/// Allocates a formatter bound to the module's console sink and returns its address.
	/// </summary>
	internal LLVMValueRef CreateConsoleFormatter()
	{
		var formatterStruct = codegen.Types.Lower(FormatterType);
		var formatter = Builder.BuildAlloca(formatterStruct, "console_formatter");
		Builder.BuildStore(
			LLVMValueRef.CreateConstPointerNull(_i8PointerType),
			Builder.BuildGEP2(formatterStruct, formatter, new LLVMValueRef[] { Zero32(), Zero32() }, "fmt_sink_ctx"));
		Builder.BuildStore(
			GetConsoleSinkFunction(),
			Builder.BuildGEP2(formatterStruct, formatter, new LLVMValueRef[] { Zero32(), One32() }, "fmt_sink_write"));

		return formatter;
	}

	/// <summary>
	/// Allocates a formatter bound to a caller-provided context address and
	/// length-aware sink callback. String interpolation uses this to stream
	/// canonical formatted bytes into its growable builder without creating a
	/// hidden intermediate string.
	/// </summary>
	internal LLVMValueRef CreateSinkFormatter(LLVMValueRef contextAddress, LLVMValueRef sinkFunction)
	{
		var formatterStruct = codegen.Types.Lower(FormatterType);
		var formatter = Builder.BuildAlloca(formatterStruct, "string_builder_formatter");
		Builder.BuildStore(
			Builder.BuildBitCast(contextAddress, _i8PointerType, "string_builder_context"),
			Builder.BuildGEP2(formatterStruct, formatter, new LLVMValueRef[] { Zero32(), Zero32() }, "fmt_sink_ctx"));
		Builder.BuildStore(
			sinkFunction,
			Builder.BuildGEP2(formatterStruct, formatter, new LLVMValueRef[] { Zero32(), One32() }, "fmt_sink_write"));

		return formatter;
	}

	/// <summary>
	/// Lazily defines the module-level console sink
	/// <c>void(void* ctx, i8* bytes, i64 len)</c> that writes exactly <c>len</c>
	/// bytes by calling the C <c>putchar</c> primitive once per byte.
	/// Unlike a formatted-string write, this preserves embedded NUL bytes and never scans for a
	/// terminator. Base-only and freestanding builds without console declarations receive a
	/// no-op sink.
	/// </summary>
	private LLVMValueRef GetConsoleSinkFunction()
	{
		if (_consoleSink is { } cached)
			return cached;

		var sinkType = LLVMTypeRef.CreateFunction(_voidType, [_i8PointerType, _i8PointerType, _int64Type]);
		var function = codegen.Module.AddFunction(ConsoleSinkName, sinkType);
		codegen.Globals[ConsoleSinkName] = function;
		codegen.FunctionTypes[ConsoleSinkName] = sinkType;

		var savedBlock = Builder.InsertBlock;
		var entry = codegen.LLVMContext.AppendBasicBlock(function, "entry");
		Builder.PositionAtEnd(entry);

		var hasConsole = codegen.Globals.TryGetValue("printf", out _);
		if (hasConsole)
		{
			var putCharType = LLVMTypeRef.CreateFunction(_int32Type, [_int32Type]);
			var putChar = codegen.Module.GetNamedFunction("putchar");
			if (putChar.Handle == IntPtr.Zero)
			{
				putChar = codegen.Module.AddFunction("putchar", putCharType);
			}

			codegen.Globals["putchar"] = putChar;
			codegen.FunctionTypes["putchar"] = putCharType;

			var bytes = function.GetParam(1);
			var length = function.GetParam(2);
			var loop = codegen.LLVMContext.AppendBasicBlock(function, "fmt_sink_loop");
			var body = codegen.LLVMContext.AppendBasicBlock(function, "fmt_sink_body");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "fmt_sink_done");
			var indexSlot = Builder.BuildAlloca(_int64Type, "fmt_sink_index");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(_int64Type, 0), indexSlot);
			Builder.BuildBr(loop);

			Builder.PositionAtEnd(loop);
			var index = Builder.BuildLoad2(_int64Type, indexSlot, "fmt_sink_index_value");
			var more = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, length, "fmt_sink_more");
			Builder.BuildCondBr(more, body, done);

			Builder.PositionAtEnd(body);
			var elementAddress = Builder.BuildGEP2(_int8Type, bytes, new LLVMValueRef[] { index }, "fmt_sink_byte_address");
			var element = Builder.BuildLoad2(_int8Type, elementAddress, "fmt_sink_byte");
			var codeUnit = Builder.BuildZExt(element, _int32Type, "fmt_sink_code_unit");
			Builder.BuildCall2(putCharType, putChar, [codeUnit]);
			var next = Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(_int64Type, 1), "fmt_sink_next");
			Builder.BuildStore(next, indexSlot);
			Builder.BuildBr(loop);

			Builder.PositionAtEnd(done);
		}

		Builder.BuildRetVoid();

		if (savedBlock.Handle != IntPtr.Zero)
		{
			Builder.PositionAtEnd(savedBlock);
		}

		_consoleSink = function;

		return function;
	}

	/// <summary>
	/// Formats one already selected primitive from physical storage.
	/// </summary>
	internal void EmitPrimitive(TypeSymbol valueType, LLVMValueRef formatterPtr, LLVMValueRef valueAddress)
	{
		if (valueType.Name == "float" || valueType.Name == "double")
		{
			EmitFloat(valueType, formatterPtr, valueAddress);

			return;
		}

		var loweredType = codegen.Types.Lower(valueType);
		var value = Builder.BuildLoad2(loweredType, valueAddress, "fmt_primitive");

		if (valueType.Name == "bool")
		{
			var one = Builder.BuildGlobalStringPtr("1", "fmt_bool_1");
			var zero = Builder.BuildGlobalStringPtr("0", "fmt_bool_0");
			var bytes = Builder.BuildSelect(value, one, zero, "fmt_bool_ptr");
			EmitSinkWrite(formatterPtr, bytes, OneI64());

			return;
		}

		if (valueType.Name == "char")
		{
			EmitUnicodeScalar(formatterPtr, value);

			return;
		}

		EmitInteger(valueType, formatterPtr, value);
	}

	/// <summary>
	/// Encodes a validated Unicode scalar into one to four UTF-8 bytes and writes the exact
	/// byte length to the formatter sink. NUL is emitted as a real zero byte rather than a
	/// terminator, so formatted content stays binary-safe.
	/// </summary>
	private void EmitUnicodeScalar(LLVMValueRef formatterPtr, LLVMValueRef value)
	{
		var bufferType = LLVMTypeRef.CreateArray(_int8Type, 4);
		var buffer = Builder.BuildAlloca(bufferType, "fmt_char_buffer");
		var lengthSlot = Builder.BuildAlloca(_int64Type, "fmt_char_length");
		var scalar = value.TypeOf.IntWidth == 32 ? value : Builder.BuildZExt(value, _int32Type, "fmt_char_scalar");
		var currentFunction = Builder.InsertBlock.Parent;
		var asciiBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_ascii");
		var twoCheck = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_two_check");
		var twoBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_two");
		var threeCheck = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_three_check");
		var threeBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_three");
		var fourBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_four");
		var doneBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_char_done");

		var isAscii = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, scalar, LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_is_ascii");
		Builder.BuildCondBr(isAscii, asciiBlock, twoCheck);

		// <summary>
		// Stores one byte at the given UTF-8 buffer index.
		// </summary>
		void StoreByte(int index, LLVMValueRef valueToStore)
		{
			var indices = new LLVMValueRef[] { LLVMValueRef.CreateConstInt(_int32Type, (uint)index) };
			var slot = Builder.BuildGEP2(_int8Type, buffer, indices, $"fmt_char_byte_{index}");
			Builder.BuildStore(Builder.BuildTrunc(valueToStore, _int8Type, "fmt_char_byte_value"), slot);
		}

		Builder.PositionAtEnd(asciiBlock);
		StoreByte(0, scalar);
		Builder.BuildStore(OneI64(), lengthSlot);
		Builder.BuildBr(doneBlock);

		Builder.PositionAtEnd(twoCheck);
		var fitsTwo = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, scalar, LLVMValueRef.CreateConstInt(_int32Type, 0x800), "fmt_char_fits_two");
		Builder.BuildCondBr(fitsTwo, twoBlock, threeCheck);

		Builder.PositionAtEnd(twoBlock);
		var twoFirst = Builder.BuildOr(Builder.BuildLShr(scalar, LLVMValueRef.CreateConstInt(_int32Type, 6), "fmt_char_two_shift"),
			LLVMValueRef.CreateConstInt(_int32Type, 0xC0), "fmt_char_two_lead");
		StoreByte(0, twoFirst);
		StoreByte(1, Builder.BuildOr(Builder.BuildAnd(scalar, LLVMValueRef.CreateConstInt(_int32Type, 0x3F), "fmt_char_two_mask"),
			LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_two_tail"));
		Builder.BuildStore(LLVMValueRef.CreateConstInt(_int64Type, 2), lengthSlot);
		Builder.BuildBr(doneBlock);

		Builder.PositionAtEnd(threeCheck);
		var fitsThree = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, scalar, LLVMValueRef.CreateConstInt(_int32Type, 0x10000), "fmt_char_fits_three");
		Builder.BuildCondBr(fitsThree, threeBlock, fourBlock);

		Builder.PositionAtEnd(threeBlock);
		var threeFirst = Builder.BuildOr(Builder.BuildLShr(scalar, LLVMValueRef.CreateConstInt(_int32Type, 12), "fmt_char_three_shift"),
			LLVMValueRef.CreateConstInt(_int32Type, 0xE0), "fmt_char_three_lead");
		var threeSecond = Builder.BuildOr(Builder.BuildAnd(Builder.BuildLShr(scalar, LLVMValueRef.CreateConstInt(_int32Type, 6), "fmt_char_three_mid_shift"),
			LLVMValueRef.CreateConstInt(_int32Type, 0x3F), "fmt_char_three_mid_mask"), LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_three_mid");
		StoreByte(0, threeFirst);
		StoreByte(1, threeSecond);
		StoreByte(2, Builder.BuildOr(Builder.BuildAnd(scalar, LLVMValueRef.CreateConstInt(_int32Type, 0x3F), "fmt_char_three_tail_mask"),
			LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_three_tail"));
		Builder.BuildStore(LLVMValueRef.CreateConstInt(_int64Type, 3), lengthSlot);
		Builder.BuildBr(doneBlock);

		Builder.PositionAtEnd(fourBlock);
		var fourFirst = Builder.BuildOr(Builder.BuildLShr(scalar, LLVMValueRef.CreateConstInt(_int32Type, 18), "fmt_char_four_shift"),
			LLVMValueRef.CreateConstInt(_int32Type, 0xF0), "fmt_char_four_lead");
		var fourSecond = Builder.BuildOr(Builder.BuildAnd(Builder.BuildLShr(scalar, LLVMValueRef.CreateConstInt(_int32Type, 12), "fmt_char_four_second_shift"),
			LLVMValueRef.CreateConstInt(_int32Type, 0x3F), "fmt_char_four_second_mask"), LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_four_second");
		var fourThird = Builder.BuildOr(Builder.BuildAnd(Builder.BuildLShr(scalar, LLVMValueRef.CreateConstInt(_int32Type, 6), "fmt_char_four_third_shift"),
			LLVMValueRef.CreateConstInt(_int32Type, 0x3F), "fmt_char_four_third_mask"), LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_four_third");
		StoreByte(0, fourFirst);
		StoreByte(1, fourSecond);
		StoreByte(2, fourThird);
		StoreByte(3, Builder.BuildOr(Builder.BuildAnd(scalar, LLVMValueRef.CreateConstInt(_int32Type, 0x3F), "fmt_char_four_tail_mask"),
			LLVMValueRef.CreateConstInt(_int32Type, 0x80), "fmt_char_four_tail"));
		Builder.BuildStore(LLVMValueRef.CreateConstInt(_int64Type, 4), lengthSlot);
		Builder.BuildBr(doneBlock);

		Builder.PositionAtEnd(doneBlock);
		EmitSinkWrite(formatterPtr, buffer, Builder.BuildLoad2(_int64Type, lengthSlot, "fmt_char_length_value"));
	}

	/// <summary>
	/// Emits canonical positional integer formatting (decimal, sign-aware)
	/// into a stack buffer and writes it to the sink.
	/// </summary>
	private void EmitInteger(TypeSymbol valueType, LLVMValueRef formatterPtr, LLVMValueRef value)
	{
		var loweredType = value.TypeOf;
		var signed = TypeSymbol.IsSignedIntegerType(valueType);
		var zero = LLVMValueRef.CreateConstInt(loweredType, 0);
		var ten = LLVMValueRef.CreateConstInt(loweredType, 10);
		var digitZeroI8 = LLVMValueRef.CreateConstInt(_int8Type, '0');

		var isNegative = signed
			? Builder.BuildICmp(LLVMIntPredicate.LLVMIntSLT, value, zero, "fmt_int_neg")
			: LLVMValueRef.CreateConstInt(codegen.Int1Type, 0);
		var magnitude = signed
			? Builder.BuildSelect(isNegative, Builder.BuildSub(zero, value, "fmt_int_mag"), value, "fmt_int_abs")
			: value;

		const uint bufferCapacity = 96;
		var bufferType = LLVMTypeRef.CreateArray(_int8Type, bufferCapacity);
		var buffer = Builder.BuildAlloca(bufferType, "fmt_int_buffer");
		var indexSlot = Builder.BuildAlloca(_int32Type, "fmt_int_index");
		var workSlot = Builder.BuildAlloca(loweredType, "fmt_int_work");
		var negativeSlot = Builder.BuildAlloca(codegen.Int1Type, "fmt_int_neg_slot");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(_int32Type, bufferCapacity), indexSlot);
		Builder.BuildStore(magnitude, workSlot);
		Builder.BuildStore(isNegative, negativeSlot);

		var currentFunction = Builder.InsertBlock.Parent;
		var loopBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_int_loop");
		var exitBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_int_loop_exit");

		Builder.BuildBr(loopBlock);
		Builder.PositionAtEnd(loopBlock);

		var work = Builder.BuildLoad2(loweredType, workSlot, "fmt_int_w");
		var digit = Builder.BuildURem(work, ten, "fmt_int_d");
		var nextIndex = Builder.BuildSub(Builder.BuildLoad2(_int32Type, indexSlot, "fmt_int_i"), One32(), "fmt_int_iNext");
		Builder.BuildStore(nextIndex, indexSlot);
		var digitByte = digit.TypeOf != _int8Type
			? Builder.BuildAdd(Builder.BuildTrunc(digit, _int8Type, "fmt_int_digit"), digitZeroI8, "fmt_int_dbyte")
			: Builder.BuildAdd(digit, digitZeroI8, "fmt_int_dbyte");
		Builder.BuildStore(
			digitByte,
			Builder.BuildGEP2(bufferType, buffer, new LLVMValueRef[] { Zero32(), nextIndex }, "fmt_int_digit_slot"));
		var rest = Builder.BuildUDiv(work, ten, "fmt_int_rest");
		Builder.BuildStore(rest, workSlot);
		var continueLoop = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, rest, zero, "fmt_int_has_more");
		Builder.BuildCondBr(continueLoop, loopBlock, exitBlock);

		Builder.PositionAtEnd(exitBlock);
		var startBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_int_start");
		var negativeBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_int_negative");
		var start = Builder.BuildLoad2(_int32Type, indexSlot, "fmt_int_start");
		var sign0 = Builder.BuildLoad2(codegen.Int1Type, negativeSlot, "fmt_int_signed");
		Builder.BuildCondBr(sign0, negativeBlock, startBlock);

		Builder.PositionAtEnd(negativeBlock);
		var negativeIndex = Builder.BuildSub(start, One32(), "fmt_int_negIdx");
		Builder.BuildStore(negativeIndex, indexSlot);
		Builder.BuildStore(
			LLVMValueRef.CreateConstInt(_int8Type, '-'),
			Builder.BuildGEP2(bufferType, buffer, new LLVMValueRef[] { Zero32(), negativeIndex }, "fmt_int_sign_slot"));
		Builder.BuildBr(startBlock);

		Builder.PositionAtEnd(startBlock);
		var finalIndex = Builder.BuildLoad2(_int32Type, indexSlot, "fmt_int_final");
		var length = Builder.BuildSub(LLVMValueRef.CreateConstInt(_int32Type, bufferCapacity), finalIndex, "fmt_int_len");
		var bytes = Builder.BuildGEP2(bufferType, buffer, new LLVMValueRef[] { Zero32(), finalIndex }, "fmt_int_bytes");
		EmitSinkWrite(formatterPtr, bytes, Builder.BuildZExt(length, _int64Type, "fmt_int_len64"));
	}

	/// <summary>
	/// Emits canonical <c>%f</c>-style formatting (6 fraction digits,
	/// trailing zeros kept, sign and translated NaN/Inf) using pure LLVM IR.
	/// </summary>
	private void EmitFloat(TypeSymbol valueType, LLVMValueRef formatterPtr, LLVMValueRef valueAddress)
	{
		var isSingle = valueType.Name == "float";
		var floatTy = isSingle ? codegen.FloatType : codegen.DoubleType;
		var intTy = isSingle ? _int32Type : _int64Type;
		var value = Builder.BuildLoad2(floatTy, valueAddress, "fmt_float");

		var bits = Builder.BuildBitCast(value, intTy, "fmt_float_bits");
		var isNegative = Builder.BuildICmp(LLVMIntPredicate.LLVMIntSLT, bits, LLVMValueRef.CreateConstInt(intTy, 0), "fmt_float_neg");
		var zeroReal = LLVMValueRef.CreateConstReal(floatTy, 0.0);
		var absValue = Builder.BuildSelect(isNegative, Builder.BuildFSub(zeroReal, value, "fmt_float_negated"), value, "fmt_float_abs");

		const uint bufferCapacity = 64;
		var bufferType = LLVMTypeRef.CreateArray(_int8Type, bufferCapacity);
		var buffer = Builder.BuildAlloca(bufferType, "fmt_float_buffer");
		var cursor = Builder.BuildAlloca(_int32Type, "fmt_float_cursor");
		Builder.BuildStore(Zero32(), cursor);

		var currentFunction = Builder.InsertBlock.Parent;
		var nanBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_nan");
		var nonNanBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_non_nan");
		var infinityBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_inf");
		var finiteBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_finite");
		var emitBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_emit");

		var isNaN = Builder.BuildFCmp(LLVMRealPredicate.LLVMRealUNO, value, value, "fmt_float_nan");
		var positiveInfinity = LLVMValueRef.CreateConstReal(floatTy, double.PositiveInfinity);
		var isInfinity = Builder.BuildFCmp(LLVMRealPredicate.LLVMRealOEQ, absValue, positiveInfinity, "fmt_float_inf");
		Builder.BuildCondBr(isNaN, nanBlock, nonNanBlock);

		Builder.PositionAtEnd(nanBlock);
		AppendText(bufferType, buffer, cursor, "nan");
		Builder.BuildBr(emitBlock);

		Builder.PositionAtEnd(nonNanBlock);
		Builder.BuildCondBr(isInfinity, infinityBlock, finiteBlock);

		Builder.PositionAtEnd(infinityBlock);
		var negativeInfBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_neginf");
		var positiveInfBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_posinf");
		Builder.BuildCondBr(isNegative, negativeInfBlock, positiveInfBlock);

		Builder.PositionAtEnd(negativeInfBlock);
		AppendByte(bufferType, buffer, cursor, LLVMValueRef.CreateConstInt(_int8Type, '-'));
		AppendText(bufferType, buffer, cursor, "inf");
		Builder.BuildBr(emitBlock);

		Builder.PositionAtEnd(positiveInfBlock);
		AppendText(bufferType, buffer, cursor, "inf");
		Builder.BuildBr(emitBlock);

		Builder.PositionAtEnd(finiteBlock);
		var signNegativeBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_sign_neg");
		var signEndBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_float_sign_end");
		Builder.BuildCondBr(isNegative, signNegativeBlock, signEndBlock);

		Builder.PositionAtEnd(signNegativeBlock);
		AppendByte(bufferType, buffer, cursor, LLVMValueRef.CreateConstInt(_int8Type, '-'));
		Builder.BuildBr(signEndBlock);

		Builder.PositionAtEnd(signEndBlock);
		var limit = LLVMValueRef.CreateConstReal(floatTy, 1000000000000000.0);
		var absoluteSafe = Builder.BuildSelect(
			Builder.BuildFCmp(LLVMRealPredicate.LLVMRealOLT, absValue, limit, "fmt_float_lt_limit"),
			absValue,
			limit,
			"fmt_float_safe");
		var integerPart = Builder.BuildFPToSI(absoluteSafe, _int64Type, "fmt_float_int");
		var integerPartValue = Builder.BuildSIToFP(integerPart, floatTy, "fmt_float_int_f");
		var fractionPart = Builder.BuildFSub(absoluteSafe, integerPartValue, "fmt_float_frac");
		var scaledFraction = Builder.BuildFMul(fractionPart, LLVMValueRef.CreateConstReal(floatTy, 1000000.0), "fmt_float_scaled");
		var fractionInteger = Builder.BuildFPToSI(scaledFraction, _int64Type, "fmt_float_frac_int");
		var scaledValue = Builder.BuildSIToFP(fractionInteger, floatTy, "fmt_float_scaled_f");
		var remainder = Builder.BuildFSub(scaledFraction, scaledValue, "fmt_float_rem");

		var isHalf = Builder.BuildFCmp(LLVMRealPredicate.LLVMRealOEQ, remainder, LLVMValueRef.CreateConstReal(floatTy, 0.5), "fmt_float_half");
		var isAboveHalf = Builder.BuildFCmp(LLVMRealPredicate.LLVMRealOGT, remainder, LLVMValueRef.CreateConstReal(floatTy, 0.5), "fmt_float_above");
		var oneI64 = OneI64();
		var isOdd = Builder.BuildICmp(
			LLVMIntPredicate.LLVMIntEQ,
			Builder.BuildAnd(fractionInteger, oneI64, "fmt_float_odd"),
			oneI64,
			"fmt_float_odd_cond");
		var roundUp = Builder.BuildOr(isAboveHalf, Builder.BuildAnd(isHalf, isOdd, "fmt_float_half_odd"), "fmt_float_round_up");
		var addend = Builder.BuildSelect(roundUp, oneI64, LLVMValueRef.CreateConstInt(_int64Type, 0), "fmt_float_addend");
		var fractionFinal = Builder.BuildAdd(fractionInteger, addend, "fmt_float_frac_final");
		var carry = Builder.BuildICmp(
			LLVMIntPredicate.LLVMIntEQ,
			fractionFinal,
			LLVMValueRef.CreateConstInt(_int64Type, 1000000),
			"fmt_float_carry");
		var integerFinal = Builder.BuildSelect(
			carry,
			Builder.BuildAdd(integerPart, oneI64, "fmt_float_int_inc"),
			integerPart,
			"fmt_float_int_final");
		var fractionFinalClean = Builder.BuildSelect(
			carry,
			LLVMValueRef.CreateConstInt(_int64Type, 0),
			fractionFinal,
			"fmt_float_frac_clean");

		AppendInteger(bufferType, buffer, cursor, integerFinal);
		AppendByte(bufferType, buffer, cursor, LLVMValueRef.CreateConstInt(_int8Type, '.'));
		AppendFixedFraction(bufferType, buffer, cursor, fractionFinalClean);
		Builder.BuildBr(emitBlock);

		Builder.PositionAtEnd(emitBlock);
		var length = Builder.BuildLoad2(_int32Type, cursor, "fmt_float_len");
		var bytes = Builder.BuildGEP2(bufferType, buffer, new LLVMValueRef[] { Zero32(), Zero32() }, "fmt_float_bytes");
		EmitSinkWrite(formatterPtr, bytes, Builder.BuildZExt(length, _int64Type, "fmt_float_len64"));
	}

	/// <summary>
	/// Computes a native string's length with a NUL scan and forwards it to the sink.
	/// </summary>
	internal void EmitStringWrite(LLVMValueRef formatterPtr, LLVMValueRef text)
	{
		var length = NativeStringLayout.LoadByteLength(codegen, text, "fmt_str_len");
		EmitSinkWrite(formatterPtr, text, length);
	}

	/// <summary>
	/// Appends literal text at the current cursor and advances it.
	/// </summary>
	private void AppendText(LLVMTypeRef bufferType, LLVMValueRef buffer, LLVMValueRef cursor, string text)
	{
		foreach (var character in text)
		{
			AppendByte(bufferType, buffer, cursor, LLVMValueRef.CreateConstInt(_int8Type, character));
		}
	}

	/// <summary>
	/// Writes one byte into the buffer at the cursor position and advances the cursor.
	/// </summary>
	private void AppendByte(LLVMTypeRef bufferType, LLVMValueRef buffer, LLVMValueRef cursor, LLVMValueRef byteValue)
	{
		var index = Builder.BuildLoad2(_int32Type, cursor, "fmt_cursor");
		Builder.BuildStore(
			byteValue,
			Builder.BuildGEP2(bufferType, buffer, new LLVMValueRef[] { Zero32(), index }, "fmt_cursor_slot"));
		Builder.BuildStore(
			Builder.BuildAdd(index, One32(), "fmt_cursor_next"),
			cursor);
	}

	/// <summary>
	/// Appends the decimal digits of a non-negative i64 value, always emitting at least one digit.
	/// </summary>
	private void AppendInteger(LLVMTypeRef bufferType, LLVMValueRef buffer, LLVMValueRef cursor, LLVMValueRef value)
	{
		var startedSlot = Builder.BuildAlloca(codegen.Int1Type, "fmt_num_started");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int1Type, 0), startedSlot);

		for (ulong power = 1000000000000000; power > 0; power /= 10)
		{
			var digit = Builder.BuildURem(
				Builder.BuildUDiv(value, LLVMValueRef.CreateConstInt(_int64Type, power), "fmt_num_div"),
				LLVMValueRef.CreateConstInt(_int64Type, 10),
				"fmt_num_digit");
			var isNonZero = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, digit, ZeroI64(), "fmt_num_nonzero");
			var started = Builder.BuildLoad2(codegen.Int1Type, startedSlot, "fmt_num_started_val");
			var willStart = Builder.BuildOr(started, isNonZero, "fmt_num_will_start");
			Builder.BuildStore(willStart, startedSlot);
			var digitByte = Builder.BuildAdd(Builder.BuildTrunc(digit, _int8Type, "fmt_num_digit8"), LLVMValueRef.CreateConstInt(_int8Type, '0'), "fmt_num_digit_byte");

			var appendBlock = codegen.LLVMContext.AppendBasicBlock(Builder.InsertBlock.Parent, "fmt_num_digit_emit");
			var skipBlock = codegen.LLVMContext.AppendBasicBlock(Builder.InsertBlock.Parent, "fmt_num_digit_skip");
			var mergeBlock = codegen.LLVMContext.AppendBasicBlock(Builder.InsertBlock.Parent, "fmt_num_digit_merge");
			Builder.BuildCondBr(willStart, appendBlock, skipBlock);

			Builder.PositionAtEnd(appendBlock);
			AppendByte(bufferType, buffer, cursor, digitByte);
			Builder.BuildBr(mergeBlock);

			Builder.PositionAtEnd(skipBlock);
			Builder.BuildBr(mergeBlock);

			Builder.PositionAtEnd(mergeBlock);
		}

		var neverStarted = Builder.BuildNot(Builder.BuildLoad2(codegen.Int1Type, startedSlot, "fmt_num_started_final"), "fmt_num_zero");
		var zeroBlock = codegen.LLVMContext.AppendBasicBlock(Builder.InsertBlock.Parent, "fmt_num_zero_emit");
		var zeroDoneBlock = codegen.LLVMContext.AppendBasicBlock(Builder.InsertBlock.Parent, "fmt_num_zero_done");
		Builder.BuildCondBr(neverStarted, zeroBlock, zeroDoneBlock);

		Builder.PositionAtEnd(zeroBlock);
		AppendByte(bufferType, buffer, cursor, LLVMValueRef.CreateConstInt(_int8Type, '0'));
		Builder.BuildBr(zeroDoneBlock);

		Builder.PositionAtEnd(zeroDoneBlock);
	}

	/// <summary>
	/// Appends exactly six zero-padded decimal digits (the <c>%f</c> fraction width).
	/// </summary>
	private void AppendFixedFraction(LLVMTypeRef bufferType, LLVMValueRef buffer, LLVMValueRef cursor, LLVMValueRef value)
	{
		for (var power = 100000UL; power > 0; power /= 10)
		{
			var digit = Builder.BuildURem(
				Builder.BuildUDiv(value, LLVMValueRef.CreateConstInt(_int64Type, power), "fmt_frac_div"),
				LLVMValueRef.CreateConstInt(_int64Type, 10),
				"fmt_frac_digit");
			var digitByte = Builder.BuildAdd(Builder.BuildTrunc(digit, _int8Type, "fmt_frac_digit8"), LLVMValueRef.CreateConstInt(_int8Type, '0'), "fmt_frac_digit_byte");
			AppendByte(bufferType, buffer, cursor, digitByte);
		}
	}

	/// <summary>
	/// Emits a single guarded sink write: an unbound formatter skips the write.
	/// </summary>
	private void EmitSinkWrite(LLVMValueRef formatterPtr, LLVMValueRef bytesPtr, LLVMValueRef length)
	{
		var formatterStruct = codegen.Types.Lower(FormatterType);
		var contextPtr = Builder.BuildGEP2(formatterStruct, formatterPtr, new LLVMValueRef[] { Zero32(), Zero32() }, "fmt_sink_ctx_slot");
		var sinkPtr = Builder.BuildGEP2(formatterStruct, formatterPtr, new LLVMValueRef[] { Zero32(), One32() }, "fmt_sink_write_slot");
		var context = Builder.BuildLoad2(_i8PointerType, contextPtr, "fmt_sink_ctx_val");
		var sink = Builder.BuildLoad2(_i8PointerType, sinkPtr, "fmt_sink_write_val");

		var currentFunction = Builder.InsertBlock.Parent;
		var doBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_sink_do");
		var skipBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_sink_skip");
		var mergeBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "fmt_sink_merge");
		var isNull = Builder.BuildICmp(
			LLVMIntPredicate.LLVMIntEQ,
			sink,
			LLVMValueRef.CreateConstPointerNull(_i8PointerType),
			"fmt_sink_isnull");
		Builder.BuildCondBr(isNull, skipBlock, doBlock);

		Builder.PositionAtEnd(doBlock);
		var sinkFunctionType = LLVMTypeRef.CreateFunction(_voidType, [_i8PointerType, _i8PointerType, _int64Type]);
		var sinkFunction = Builder.BuildBitCast(
			sink,
			LLVMTypeRef.CreatePointer(sinkFunctionType, 0),
			"fmt_sink_fn");
		Builder.BuildCall2(sinkFunctionType, sinkFunction, [context, bytesPtr, length]);
		Builder.BuildBr(mergeBlock);

		Builder.PositionAtEnd(skipBlock);
		Builder.BuildBr(mergeBlock);

		Builder.PositionAtEnd(mergeBlock);
	}

	/// <summary>
	/// Writes a literal text string through the selected formatter sink.
	/// </summary>
	internal void EmitSinkWrite(LLVMValueRef formatterPtr, string text)
	{
		var bytes = Builder.BuildGlobalStringPtr(text, "fmt_lit");
		EmitSinkWrite(formatterPtr, bytes, LLVMValueRef.CreateConstInt(_int64Type, (ulong)System.Text.Encoding.UTF8.GetByteCount(text)));
	}

	/// <summary>
	/// Creates a constant zero i32 value.
	/// </summary>
	/// <returns>
	/// Constant zero i32 value.
	/// </returns>
	private LLVMValueRef Zero32()
	{
		return LLVMValueRef.CreateConstInt(_int32Type, 0);
	}

	/// <summary>
	/// Creates a constant one i32 value.
	/// </summary>
	/// <returns>
	/// Constant one i32 value.
	/// </returns>
	private LLVMValueRef One32()
	{
		return LLVMValueRef.CreateConstInt(_int32Type, 1);
	}

	/// <summary>
	/// Creates a constant zero i64 value.
	/// </summary>
	/// <returns>
	/// Constant zero i64 value.
	/// </returns>
	private LLVMValueRef ZeroI64()
	{
		return LLVMValueRef.CreateConstInt(_int64Type, 0);
	}

	/// <summary>
	/// Creates a constant one i64 value.
	/// </summary>
	/// <returns>
	/// Constant one i64 value.
	/// </returns>
	private LLVMValueRef OneI64()
	{
		return LLVMValueRef.CreateConstInt(_int64Type, 1);
	}

	/// <summary>
	/// Creates a constant zero i8 value.
	/// </summary>
	/// <returns>
	/// Constant zero i8 value.
	/// </returns>
	private LLVMValueRef ZeroI8()
	{
		return LLVMValueRef.CreateConstInt(_int8Type, 0);
	}
}
