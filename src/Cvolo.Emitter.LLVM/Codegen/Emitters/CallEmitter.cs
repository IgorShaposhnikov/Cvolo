using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits verified physical calls, including selected intrinsics, from
/// already typed MIR operands without consulting source resolution.
/// </summary>
internal sealed class CallEmitter(CodegenContext codegen)
{
	/// <summary>
	/// Formats emitted LLVM values and types for diagnostics.
	/// </summary>
	private readonly FormattingEmitter _formatting = new(codegen);

	/// <summary>
	/// Shared LLVM instruction builder for the active emission session.
	/// </summary>
	private LLVMBuilderRef Builder
	{
		get => codegen.Builder;
	}

	/// <summary>
	/// Formatting helper used for call-related diagnostics.
	/// </summary>
	internal FormattingEmitter Formatting
	{
		get => _formatting;
	}

	/// <summary>
	/// Emits one selected intrinsic from physical operand values and its
	/// already lowered return type.
	/// </summary>
	/// <param name="baseName">Selected intrinsic base name.</param>
	/// <param name="returnType">Lowered LLVM return type.</param>
	/// <param name="args">Lowered physical operand values.</param>
	/// <returns>
	/// Emitted intrinsic call result.
	/// </returns>
	internal LLVMValueRef EmitSelectedIntrinsic(string baseName, LLVMTypeRef returnType, List<LLVMValueRef> args)
	{
		var injected = new List<LLVMValueRef>();

		switch (baseName)
		{
			case "abs":
				injected.Add(LLVMValueRef.CreateConstInt(codegen.Int1Type, 0));

				break;

			case "ctlz":
			case "cttz":
				injected.Add(LLVMValueRef.CreateConstInt(codegen.Int1Type, 0));

				break;

			case "rotl":
			case "rotr":
				{
					var rotateAmount = args[^1];
					var valueType = args[0].TypeOf;
					var shiftType = rotateAmount.TypeOf;
					if (shiftType.Kind != LLVMTypeKind.LLVMIntegerTypeKind || shiftType.IntWidth != valueType.IntWidth)
					{
						rotateAmount = valueType.IntWidth > shiftType.IntWidth
							? Builder.BuildZExt(rotateAmount, valueType, "rot_zext")
							: Builder.BuildTrunc(rotateAmount, valueType, "rot_trunc");
					}

					var widthMask = LLVMValueRef.CreateConstInt(valueType, (ulong)valueType.IntWidth - 1);
					rotateAmount = Builder.BuildAnd(rotateAmount, widthMask, "rot_mask");
					args = [args[0], args[0], rotateAmount];
					baseName = baseName == "rotl" ? "fshl" : "fshr";

					break;
				}

			case "fpc.nan":
			case "fpc.inf":
			case "fpc.finite":
			case "fpc.normal":
			case "fpc.subnormal":
			case "fpc.zero":
			case "fpc.negzero":
			case "fpc.neg":
				injected.Add(LLVMValueRef.CreateConstInt(codegen.Int32Type, FpClassMask(baseName)));
				baseName = "is.fpclass";

				break;
		}

		string targetName;

		if (baseName.StartsWith("llvm.", StringComparison.Ordinal))
		{
			targetName = baseName;
		}
		else
		{
			var typeSuffix = args.Count > 0 ? GetTypeSuffix(args[0].TypeOf) : "";
			targetName = string.IsNullOrEmpty(typeSuffix)
				? $"llvm.{baseName}"
				: $"llvm.{baseName}.{typeSuffix}";
		}

		var emittedArgs = args.Concat(injected).ToArray();
		var callee = GetOrDeclareIntrinsic(targetName, emittedArgs, returnType);
		var funcType = codegen.FunctionTypes[targetName];
		var callName = returnType.Kind == LLVMTypeKind.LLVMVoidTypeKind ? "" : "intrinsic_call";

		return Builder.BuildCall2(funcType, callee, emittedArgs, callName);
	}

	/// <summary>
	/// Reuses a declared LLVM intrinsic or declares the exact signature
	/// selected by the physical operand values.
	/// </summary>
	/// <param name="intrinsicBaseName">Intrinsic name without floating-point suffix.</param>
	/// <param name="args">Lowered physical operand values.</param>
	/// <param name="returnType">Lowered LLVM return type.</param>
	/// <returns>
	/// Declared LLVM intrinsic function.
	/// </returns>
	private LLVMValueRef GetOrDeclareIntrinsic(string intrinsicBaseName, IReadOnlyList<LLVMValueRef> args, LLVMTypeRef returnType)
	{
		var fullIntrinsicName = intrinsicBaseName;

		if (args.Count > 0 && !intrinsicBaseName.EndsWith(".f64") && !intrinsicBaseName.EndsWith(".f32"))
		{
			if (args[0].TypeOf.Kind == LLVMTypeKind.LLVMDoubleTypeKind)
			{
				fullIntrinsicName = $"{intrinsicBaseName}.f64";
			}
			else if (args[0].TypeOf.Kind == LLVMTypeKind.LLVMFloatTypeKind)
			{
				fullIntrinsicName = $"{intrinsicBaseName}.f32";
			}
		}

		if (codegen.Globals.TryGetValue(fullIntrinsicName, out var existing))
			return existing;

		var paramTypes = args.Select(arg => arg.TypeOf).ToArray();
		var funcType = LLVMTypeRef.CreateFunction(returnType, paramTypes);
		var func = codegen.Module.AddFunction(fullIntrinsicName, funcType);
		codegen.Globals[fullIntrinsicName] = func;
		codegen.FunctionTypes[fullIntrinsicName] = funcType;

		return func;
	}

	/// <summary>
	/// Maps a floating-point classification intrinsic name to the LLVM
	/// is.fpclass bit mask.
	/// </summary>
	/// <param name="baseName">Floating-point classification intrinsic name.</param>
	/// <returns>
	/// Bit mask for the LLVM classification predicate.
	/// </returns>
	private static ulong FpClassMask(string baseName)
	{
		return baseName switch
		{
			"fpc.nan" => 1 | 2,
			"fpc.inf" => 4 | 512,
			"fpc.finite" => 32 | 64 | 16 | 128 | 8 | 256,
			"fpc.normal" => 8 | 256,
			"fpc.subnormal" => 16 | 128,
			"fpc.zero" => 32 | 64,
			"fpc.negzero" => 32,
			"fpc.neg" => 4 | 8 | 16 | 32,
			_ => 0,
		};
	}

	/// <summary>
	/// Returns the LLVM intrinsic suffix for the selected scalar type.
	/// </summary>
	/// <param name="type">Lowered scalar LLVM type.</param>
	/// <returns>
	/// Intrinsic suffix, or an empty string when no suffix applies.
	/// </returns>
	private static string GetTypeSuffix(LLVMTypeRef type)
	{
		return type.Kind switch
		{
			LLVMTypeKind.LLVMDoubleTypeKind => "f64",
			LLVMTypeKind.LLVMFloatTypeKind => "f32",
			LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 64 => "i64",
			LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 32 => "i32",
			LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 16 => "i16",
			LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 8 => "i8",
			_ => "",
		};
	}
}
