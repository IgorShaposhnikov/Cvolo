using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnsafeCAbiInteropTests : CompilerTestBase
{
	/// <summary>
	/// A pointer representation does not require an LLVM declaration for its
	/// incomplete pointee. Its semantic element identity remains unchanged.
	/// </summary>
	[Theory]
	[InlineData("e-p:32:32", "i686-pc-linux-gnu", 4)]
	[InlineData("e-p:64:64", "x86_64-pc-linux-gnu", 8)]
	public void RawPointerStorageDoesNotDemandPointeeLayout(string dataLayout, string triple, int pointerBytes)
	{
		var incomplete = new StructTypeSymbol("Incomplete", []);
		incomplete.MarkLayoutIncomplete();
		var pointer = new RawPointerTypeSymbol(incomplete);
		var service = new TypeLayoutService(TargetContext.Create(triple, pointerBytes, dataLayout));
		var lowering = new Cvolo.Emitter.LLVM.Codegen.TypeLowering.LlvmTypeLowering(new Dictionary<TypeIdentity, LLVMSharp.Interop.LLVMTypeRef>(), pointerBytes * 8);

		Assert.False(service.TryGetLayout(incomplete, out _));
		Assert.Same(incomplete, pointer.ElementType);
		Assert.Equal(new TypeLayout(pointerBytes, pointerBytes), service.GetLayout(pointer));

		var physical = lowering.Lower(pointer);
		Assert.Equal(LLVMSharp.Interop.LLVMTypeKind.LLVMPointerTypeKind, physical.Kind);
	}


	[Theory]
	[InlineData("UnsafeCAbi/NativeFunctionAddress.cvl", "NativeFunctionAddress")]
	[InlineData("UnsafeCAbi/NativeFunctionAddressOverload.cvl", "NativeFunctionAddressOverload")]
	[InlineData("UnsafeCAbi/NativeFunctionAddressArgument.cvl", "NativeFunctionAddressArgument")]
	[InlineData("UnsafeCAbi/NativeDelegateCasts.cvl", "NativeDelegateCasts")]
	[InlineData("UnsafeCAbi/NativeDelegateCallCollision.cvl", "NativeDelegateCallCollision")]
	[InlineData("UnsafeCAbi/NativeDelegateStructField.cvl", "NativeDelegateStructField")]
	[InlineData("UnsafeCAbi/NativeDelegateQualifiedGlobal.cvl", "NativeDelegateQualifiedGlobal")]
	[InlineData("UnsafeCAbi/NativeDelegateNullArgument.cvl", "NativeDelegateNullArgument")]
	[InlineData("UnsafeCAbi/NativeExternAddress.cvl", "NativeExternAddress")]
	[InlineData("UnsafeCAbi/NativeDelegateBool.cvl", "NativeDelegateBool")]
	[InlineData("UnsafeCAbi/NativeDelegateUnsafeLocalMutation.cvl", "NativeDelegateUnsafeLocalMutation")]
	[InlineData("UnsafeCAbi/NativeAggregateLayoutSize.cvl", "NativeAggregateLayoutSize")]
	[InlineData("UnsafeCAbi/NativeAggregateRoundtrip.cvl", "NativeAggregateRoundtrip")]
	[InlineData("UnsafeCAbi/NativeDelegateNullUnsafeBody.cvl", "NativeDelegateNullUnsafeBody")]
	[InlineData("UnsafeCAbi/NativeDelegateNullUnsafeBlock.cvl", "NativeDelegateNullUnsafeBlock")]
	[InlineData("UnsafeCAbi/NativeDelegateSafeCopyStore.cvl", "NativeDelegateSafeCopyStore")]
	[InlineData("UnsafeCAbi/NativeDelegateUnboundNestedUnsafe.cvl", "NativeDelegateUnboundNestedUnsafe")]
	[InlineData("UnsafeCAbi/NativeEnumExplicitStorage.cvl", "NativeEnumExplicitStorage")]
	[InlineData("UnsafeCAbi/RawUnionAbiSafeMixed.cvl", "RawUnionAbiSafeMixed")]
	public void NativeFunctionPointers_CompileAndExecute(string caseFile, string binaryName)
	{
		var (exitCode, stdout, stderr) = RunCompiler(caseFile);
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var (runCode, _) = ExecuteBinary(binaryName, "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}


	[Fact]
	public void NativeDelegateGlobal_DefaultsToNull()
	{
		const string caseFile = "UnsafeCAbi/NativeDelegateGlobalZeroInit.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile);
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var (runCode, _) = ExecuteBinary("NativeDelegateGlobalZeroInit", "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}


	[Fact]
	public void NativeAbiBool_EmitsZeroExtOnSupportedHostTarget()
	{
		const string caseFile = "UnsafeCAbi/NativeAbiBoolDirect.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Contains("zeroext i1", normalized);
	}


	/// <summary>
	/// A known pointer width does not authorize a native ABI for an unknown target.
	/// </summary>
	[Theory]
	[InlineData("x86_64-pc-linux-gnu", true)]
	[InlineData("x86_64-pc-windows-msvc", false)]
	public void ManagedSignatureIncludesHiddenReturnAndNativeAttributes(string triple, bool byValue)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, triple));
		var aggregate = new StructTypeSymbol("Large", [new StructFieldSymbol("A", TypeSymbol.Long), new StructFieldSymbol("B", TypeSymbol.Long), new StructFieldSymbol("C", TypeSymbol.Long)]);

		Assert.True(service.TryGetSignature(aggregate, [TypeSymbol.Bool, aggregate], AbiSignatureKind.Native, "C", false, out var plan));
		Assert.True(plan.HasSRet);
		Assert.Equal(3, plan.PhysicalParameterCount);
		Assert.Equal(2, plan.GetParameterAttributeIndex(0));
		Assert.Equal(3, plan.GetParameterAttributeIndex(1));
		Assert.Contains(new AbiAttributePlan(1, AbiAttributeKind.StructureReturn, aggregate), plan.Attributes);
		Assert.Contains(new AbiAttributePlan(2, AbiAttributeKind.ZeroExtend), plan.Attributes);
		Assert.Equal(byValue, plan.Attributes.Contains(new AbiAttributePlan(3, AbiAttributeKind.ByValue, aggregate)));
	}


	[Fact]
	public void AggregateSemanticClassifier_IsFailClosedForUnverifiedPointerWidth()
	{
		var onePointer = new StructTypeSymbol("OnePointer", [new StructFieldSymbol("Value", TypeSymbol.NInt)]);
		Assert.True(NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(onePointer, 8, true));
		Assert.False(NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(onePointer, 4, true));
		Assert.False(NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(onePointer, 8, false));
	}


	[Fact]
	public void ForeignGlobal_WithoutImportName_UsesBareNativeSymbol()
	{
		const string caseFile = "UnsafeCAbi/ForeignGlobalDefaultSymbolName.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);
		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Contains("@Version = external global i32", normalized);
		Assert.DoesNotContain("@NativeNs.Version = external global", normalized);
	}

}
