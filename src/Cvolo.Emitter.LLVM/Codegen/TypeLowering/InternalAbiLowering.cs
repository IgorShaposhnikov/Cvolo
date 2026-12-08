using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Symbols.Base;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Materializes internal and safe thunk signatures from managed transport plans.
/// The hidden context is a thunk parameter, not a parameter of the original function.
/// </summary>
internal static class InternalAbiLowering
{
	public static LLVMTypeRef Build(CodegenContext codegen, TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, bool isThunk = false)
	{
		var binding = codegen.BindingContext ?? throw new InvalidOperationException("Internal ABI emission requires semantic binding.");
		var kind = isThunk ? AbiSignatureKind.SafeDelegateThunk : AbiSignatureKind.Internal;
		if (!binding.AbiPlans.TryGetSignature(returnType, parameters, kind, null, false, out var plan))
			throw new InvalidOperationException("Internal signature requires concrete semantic types.");

		var physicalParameters = new List<LLVMTypeRef>();
		if (plan.HasHiddenContext)
		{
			physicalParameters.Add(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0));
		}

		foreach (var parameter in plan.Parameters)
		{
			physicalParameters.Add(codegen.Types.Lower(parameter.SemanticType));
		}

		if (physicalParameters.Count != plan.PhysicalParameterCount)
			throw new InvalidOperationException("LLVM parameter count disagrees with managed internal ABI signature.");

		return LLVMTypeRef.CreateFunction(codegen.Types.Lower(plan.Return.SemanticType), physicalParameters.ToArray());
	}
}
