using Cvolo.Analysis.ABI;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Emits ABI-affecting LLVM attributes shared by native declarations/definitions and call sites.
/// </summary>
internal static class NativeAbiAttributeEmitter
{
	/// <summary>
	/// Materializes the attributes selected by the managed signature at a declaration or call.
	/// </summary>
	/// <param name="codegen">Active code generation context.</param>
	/// <param name="value">LLVM function or call instruction receiving attributes.</param>
	/// <param name="plan">Managed ABI signature plan carrying attributes.</param>
	/// <param name="isCallSite">Whether attributes apply to a call site rather than a function.</param>
	internal static void ApplyPlanAttributes(CodegenContext codegen, LLVMValueRef value, AbiSignaturePlan plan, bool isCallSite)
	{
		foreach (var attribute in plan.Attributes)
		{
			var index = (LLVMAttributeIndex)attribute.Index;

			if (attribute.Kind == AbiAttributeKind.ZeroExtend)
			{
				if (isCallSite)
				{
					AddEnumCallSiteAttribute(codegen.LLVMContext, value, index, "zeroext");
				}
				else
				{
					AddEnumFunctionAttribute(codegen.LLVMContext, value, index, "zeroext");
				}

				continue;
			}

			var name = attribute.Kind switch
			{
				AbiAttributeKind.StructureReturn => "sret",
				AbiAttributeKind.ByValue => "byval",
				_ => throw new InvalidOperationException("Unknown managed ABI attribute.")
			};

			var type = codegen.Types.Lower(attribute.StorageType ?? throw new InvalidOperationException("ABI storage attribute requires a type."));

			if (isCallSite)
			{
				AddTypeCallSiteAttribute(codegen.LLVMContext, value, index, name, type);
			}
			else
			{
				AddTypeFunctionAttribute(codegen.LLVMContext, value, index, name, type);
			}
		}
	}

	/// <summary>
	/// Creates an LLVM enum attribute from its registered name.
	/// </summary>
	/// <param name="context">LLVM context that owns the attribute.</param>
	/// <param name="name">Registered enum attribute name.</param>
	/// <returns>
	/// The created LLVM enum attribute reference.
	/// </returns>
	private static unsafe LLVMAttributeRef CreateEnumAttribute(LLVMContextRef context, string name)
	{
		var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
		fixed (byte* ptr = bytes)
		{
			var kind = LLVMSharp.Interop.LLVM.GetEnumAttributeKindForName((sbyte*)ptr, (nuint)name.Length);
			if (kind == 0)
			{
				var failureMessage = $"LLVM does not expose the required ABI attribute '{name}'.";

				throw new InvalidOperationException(failureMessage);
			}

			var attribute = (LLVMAttributeRef)LLVMSharp.Interop.LLVM.CreateEnumAttribute(context, kind, 0);

			return attribute;
		}
	}

	/// <summary>
	/// Adds an enum attribute to an LLVM function at the given attribute group index.
	/// </summary>
	/// <param name="context">LLVM context that owns the attribute.</param>
	/// <param name="function">Function receiving the attribute.</param>
	/// <param name="index">Function attribute group index.</param>
	/// <param name="name">Registered enum attribute name.</param>
	internal static void AddEnumFunctionAttribute(LLVMContextRef context, LLVMValueRef function, LLVMAttributeIndex index, string name)
	{
		function.AddAttributeAtIndex(index, CreateEnumAttribute(context, name));
	}

	/// <summary>
	/// Adds an enum attribute to an LLVM call site at the given attribute group index.
	/// </summary>
	/// <param name="context">LLVM context that owns the attribute.</param>
	/// <param name="call">Call instruction receiving the attribute.</param>
	/// <param name="index">Call site attribute group index.</param>
	/// <param name="name">Registered enum attribute name.</param>
	private static unsafe void AddEnumCallSiteAttribute(LLVMContextRef context, LLVMValueRef call, LLVMAttributeIndex index, string name)
	{
		LLVMSharp.Interop.LLVM.AddCallSiteAttribute(call, index, CreateEnumAttribute(context, name));
	}

	/// <summary>
	/// Adds a type-bearing attribute to an LLVM function at the given attribute group index.
	/// </summary>
	/// <param name="context">LLVM context that owns the attribute.</param>
	/// <param name="function">Function receiving the attribute.</param>
	/// <param name="index">Function attribute group index.</param>
	/// <param name="name">Registered type attribute name.</param>
	/// <param name="type">LLVM storage type carried by the attribute.</param>
	internal static unsafe void AddTypeFunctionAttribute(LLVMContextRef context, LLVMValueRef function, LLVMAttributeIndex index, string name, LLVMTypeRef type)
	{
		var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
		fixed (byte* ptr = bytes)
		{
			var kind = LLVMSharp.Interop.LLVM.GetEnumAttributeKindForName((sbyte*)ptr, (nuint)name.Length);
			if (kind == 0)
			{
				var failureMessage = $"LLVM does not expose the required ABI type attribute '{name}'.";

				throw new InvalidOperationException(failureMessage);
			}

			var attribute = LLVMSharp.Interop.LLVM.CreateTypeAttribute(context, kind, type);
			function.AddAttributeAtIndex(index, attribute);
		}
	}

	/// <summary>
	/// Adds a type-bearing attribute to an LLVM call site at the given attribute group index.
	/// </summary>
	/// <param name="context">LLVM context that owns the attribute.</param>
	/// <param name="call">Call instruction receiving the attribute.</param>
	/// <param name="index">Call site attribute group index.</param>
	/// <param name="name">Registered type attribute name.</param>
	/// <param name="type">LLVM storage type carried by the attribute.</param>
	internal static unsafe void AddTypeCallSiteAttribute(LLVMContextRef context, LLVMValueRef call, LLVMAttributeIndex index, string name, LLVMTypeRef type)
	{
		var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
		fixed (byte* ptr = bytes)
		{
			var kind = LLVMSharp.Interop.LLVM.GetEnumAttributeKindForName((sbyte*)ptr, (nuint)name.Length);
			if (kind == 0)
			{
				var failureMessage = $"LLVM does not expose the required ABI type attribute '{name}'.";

				throw new InvalidOperationException(failureMessage);
			}

			var attribute = LLVMSharp.Interop.LLVM.CreateTypeAttribute(context, kind, type);
			LLVMSharp.Interop.LLVM.AddCallSiteAttribute(call, index, attribute);
		}
	}
}
