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

	/// <summary>
	/// The registered SDK formatter carrier and its actual LLVM representation
	/// must agree on the two-word object layout for each supported pointer width.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4)]
	[InlineData("x86_64-pc-linux-gnu", 8)]
	public void FormatterStorageMatchesManagedLayout(string triple, int pointerBytes)
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeDelegateDeclarations.cvl");
		Assert.DoesNotContain(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		var formatter = Assert.Single(context.StructTypes.Values, type => type.IsCanonicalFormatter);
		var service = new TypeLayoutService(TargetContext.Create(triple, pointerBytes));
		var llvmContext = LLVMSharp.Interop.LLVMContextRef.Global;
		var llvmFormatter = llvmContext.CreateNamedStruct("Formatter");
		var lowering = new Cvolo.Emitter.LLVM.Codegen.TypeLowering.LlvmTypeLowering(
			new Dictionary<TypeIdentity, LLVMSharp.Interop.LLVMTypeRef> { [formatter.Identity] = llvmFormatter }, pointerBytes * 8);
		var plan = service.GetStructPlan(formatter);
		llvmFormatter.StructSetBody(plan.PhysicalFields
			.Select(field => lowering.Lower(formatter.StorageFields[field.DeclarationIndex].Type)).ToArray(), false);

		Assert.Equal(new TypeLayout(2 * pointerBytes, pointerBytes), service.GetLayout(formatter));
		var physical = lowering.Lower(formatter);
		Assert.Equal(LLVMSharp.Interop.LLVMTypeKind.LLVMStructTypeKind, physical.Kind);
		Assert.Equal(2u, physical.StructElementTypesCount);
		Assert.Empty(formatter.Fields);
		Assert.Equal(2, plan.PhysicalFields.Count);
		Assert.Equal(0L, plan.PhysicalFields[0].Offset);
		Assert.Equal((long)pointerBytes, plan.PhysicalFields[1].Offset);
		Assert.Null(service.TryGetFieldOffset(formatter, [plan.PhysicalFields[0].Name]));
		Assert.Equal(new TypeLayout(4 * pointerBytes, pointerBytes), service.GetLayout(new Cvolo.Analysis.Symbols.Collections.ArrayTypeSymbol(formatter, 2)));
	}

	[Fact]
	public void NativeDelegateDeclarations_AreBoundWithSourceConvention()
	{
		var (asts, context) = AnalyzeProject("UnsafeCAbi/NativeDelegateDeclarations.cvl");

		Assert.NotNull(asts);
		Assert.DoesNotContain(context.Diagnostics.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

		var c = Assert.Single(context.DelegateTypes.Values, d => d.Name.EndsWith("CCallback", StringComparison.Ordinal));
		Assert.True(c.IsNative);
		Assert.Equal("C", c.CallingConvention);

		var system = Assert.Single(context.DelegateTypes.Values, d => d.Name.EndsWith("SystemCallback", StringComparison.Ordinal));
		Assert.True(system.IsNative);
		Assert.Equal("system", system.CallingConvention);
	}

	[Theory]
	[InlineData("UnsafeCAbi/NativeDelegateNullInitUnsafeFail.cvl")]
	[InlineData("UnsafeCAbi/NativeDelegateNullCompareUnsafeFail.cvl")]
	[InlineData("UnsafeCAbi/NativeDelegateNullUnboundFail.cvl")]
	[InlineData("UnsafeCAbi/NativeDelegateNullArgumentUnsafeFail.cvl")]
	public void NativeDelegateExplicitNull_RequiresUnsafeCapability(string caseFile)
	{
		var (exitCode, _, stderr) = RunCompilerCheck(caseFile);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1104", stderr);
	}

	[Theory]
	[InlineData("UnsafeCAbi/NativeDelegateSliceFail.cvl", "CVLF2050")]
	[InlineData("UnsafeCAbi/NativeDelegateAggregateParamFail.cvl", "CVLF2051")]
	[InlineData("UnsafeCAbi/NativeAbiAggregateReturnFail.cvl", "CVLF2051")]
	[InlineData("UnsafeCAbi/ExternAggregateParamFail.cvl", "CVLF2051")]
	[InlineData("UnsafeCAbi/ExternFixedArrayParamFail.cvl", "CVLF2050")]
	[InlineData("UnsafeCAbi/NativeDelegateBlockConventionFail.cvl", "CVL1700")]
	[InlineData("UnsafeCAbi/UnsafeUnionTaggedOperationFail.cvl", "CVLF2041")]
	[InlineData("UnsafeCAbi/UnsafeUnionFieldAccessUnsafeFail.cvl", "CVLF2043")]
	[InlineData("UnsafeCAbi/UnsafeUnionResourceFieldFail.cvl", "CVLF2040")]
	[InlineData("UnsafeCAbi/NativeResourceStructParamFail.cvl", "CVLF2053")]
	[InlineData("UnsafeCAbi/NativeResourceOverloadPostValidationFail.cvl", "CVLF2053")]
	[InlineData("UnsafeCAbi/NativeEnumImplicitStorageFail.cvl", "CVLF2054")]
	[InlineData("UnsafeCAbi/NativeDelegateGenericFail.cvl", "CVLF2062")]
	[InlineData("UnsafeCAbi/UnsafeUnionGenericFail.cvl", "CVLF2044")]
	[InlineData("UnsafeCAbi/NativeDelegateRefThisFail.cvl", "CVL1301")]
	[InlineData("UnsafeCAbi/NativeDelegateRefVarThisFail.cvl", "CVL1301")]
	[InlineData("UnsafeCAbi/NativeSequentialLayoutRequiredFail.cvl", "CVLF2061")]
	[InlineData("UnsafeCAbi/NativeNestedSequentialLayoutRequiredFail.cvl", "CVLF2061")]
	public void NativeInterop_InvalidDeclarations_AreRejected(string caseFile, string diagnosticId)
	{
		var (exitCode, stdout, stderr) = RunCompilerCheck(caseFile);

		Assert.Equal(1, exitCode);
		Assert.Contains(diagnosticId, stderr);
	}

	[Theory]
	[InlineData("UnsafeCAbi/NativeSequentialLayoutRequiredFail.cvl", "NativeData")]
	[InlineData("UnsafeCAbi/NativeNestedSequentialLayoutRequiredFail.cvl", "Inner")]
	public void NativeByValueAggregate_RequiresSequentialLayout_WithActionableDiagnostic(string caseFile, string expectedStruct)
	{
		var (exitCode, _, stderr) = RunCompilerCheck(caseFile);

		Assert.Equal(1, exitCode);
		Assert.Contains("must be marked [SequentialLayout]", stderr);
		Assert.Contains(expectedStruct, stderr);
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

	[Theory]
	[InlineData("UnsafeCAbi/NativeFunctionAddressTargetlessFail.cvl", "CVLF2010")]
	[InlineData("UnsafeCAbi/NativeFunctionAddressUnsafeFail.cvl", "CVLF2016")]
	[InlineData("UnsafeCAbi/NativeFunctionAddressSignatureFail.cvl", "CVLF2012")]
	[InlineData("UnsafeCAbi/NativeFunctionAddressConventionFail.cvl", "CVLF2013")]
	[InlineData("UnsafeCAbi/NativeDelegateCallUnsafeFail.cvl", "CVLF2021")]
	[InlineData("UnsafeCAbi/NativeDelegateCastUnsafeFail.cvl", "CVLF2030")]
	[InlineData("UnsafeCAbi/NativeFunctionAddressGenericFail.cvl", "CVLF2014")]
	[InlineData("UnsafeCAbi/NativeDelegateNominalImplicitFail.cvl", "CVL1302")]
	[InlineData("UnsafeCAbi/SafeNativeDelegateCastFail.cvl", "CVL1333")]
	[InlineData("UnsafeCAbi/NativeSafeDelegateCastFail.cvl", "CVL1333")]
	[InlineData("UnsafeCAbi/SafeToNativeImplicitFail.cvl", "CVL1332")]
	[InlineData("UnsafeCAbi/NativeToSafeImplicitFail.cvl", "CVL1332")]
	[InlineData("UnsafeCAbi/NativeDelegateUnboundAddressFail.cvl", "CVLF2016")]
	[InlineData("UnsafeCAbi/NativeDelegateUnboundInvokeFail.cvl", "CVLF2021")]
	[InlineData("UnsafeCAbi/NativeDelegateUnboundCastFail.cvl", "CVLF2030")]
	[InlineData("UnsafeCAbi/NativeDelegateDefaultUnsafeFail.cvl", "CVLF2032")]
	[InlineData("UnsafeCAbi/NativeDelegateGlobalExplicitNullFail.cvl", "CVLF2032")]
	public void NativeFunctionPointers_InvalidOperations_AreRejected(string caseFile, string diagnosticId)
	{
		var (exitCode, stdout, stderr) = RunCompilerCheck(caseFile);

		Assert.Equal(1, exitCode);
		Assert.Contains(diagnosticId, stderr);
	}


	[Fact]
	public void NativeAbiFunction_IsRegisteredAsAddressableNativeFunction()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/NativeFunctionAddress.cvl");
		Assert.DoesNotContain(context.Diagnostics.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
		var twice = Assert.Single(context.OverloadedFunctions.Values.SelectMany(x => x), f => f.Name.Contains("Twice", StringComparison.Ordinal));
		Assert.True(twice.IsNativeAbi);
		Assert.Equal("C", twice.CallingConvention);
	}

	[Fact]
	public void StandaloneForeignGlobalWithoutLibrary_IsRejectedDuringAnalysis()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/ForeignGlobalRequiresLibraryFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, d => d.Id == DiagnosticIds.ForeignGlobalRequiresLibrary);
	}

	[Fact]
	public void StandaloneForeignGlobals_PreserveLibraryAndImportMetadata()
	{
		var (asts, context) = AnalyzeProject("UnsafeCAbi/ForeignGlobalStandalone.cvl");

		Assert.NotNull(asts);
		Assert.DoesNotContain(context.Diagnostics.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
		Assert.True(context.NativeLibraries.ContainsKey("native"));

		var version = Assert.Single(context.GlobalVariables.Select(x => x.Symbol), v => v.Name == "Version");
		Assert.True(version.IsForeign);
		Assert.False(version.IsMutable);
		Assert.Equal("native_version", version.ImportName);
		Assert.Equal("native", version.LibraryName);
		Assert.Equal("C", version.CallingConvention);
		Assert.Equal("native.lib", version.WinPath);
		Assert.Equal("./libnative.so", version.LinuxPath);
		Assert.Equal("./libnative.dylib", version.MacPath);

		var error = Assert.Single(context.GlobalVariables.Select(x => x.Symbol), v => v.Name == "Error");
		Assert.True(error.IsForeign);
		Assert.True(error.IsMutable);
		Assert.Equal("native_error", error.ImportName);
	}

	[Fact]
	public void ExternBlockForeignGlobals_AreRegisteredAsForeignStorage()
	{
		var (asts, context) = AnalyzeProject("UnsafeCAbi/ForeignGlobalBlock.cvl");

		Assert.NotNull(asts);
		Assert.DoesNotContain(context.Diagnostics.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

		var version = Assert.Single(context.GlobalVariables.Select(x => x.Symbol), v => v.Name == "Version");
		Assert.True(version.IsForeign);
		Assert.False(version.IsMutable);
		Assert.Equal("native_version", version.ImportName);
		Assert.Equal("native", version.LibraryName);

		var error = Assert.Single(context.GlobalVariables.Select(x => x.Symbol), v => v.Name == "Error");
		Assert.True(error.IsForeign);
		Assert.True(error.IsMutable);
		Assert.Equal("native_error", error.ImportName);
	}

	[Theory]
	[InlineData("UnsafeCAbi/ForeignGlobalRequiresLibraryFail.cvl", "CVLF2001")]
	[InlineData("UnsafeCAbi/ForeignGlobalUnsafeTypeFail.cvl", "CVLF2004")]
	[InlineData("UnsafeCAbi/RawUnionUnsafeArrayFieldFail.cvl", "CVLF2040")]
	public void NativeStorage_InvalidDeclarations_AreRejected(string caseFile, string diagnosticId)
	{
		var (exitCode, stdout, stderr) = RunCompilerCheck(caseFile);
		Assert.Equal(1, exitCode);
		Assert.Contains(diagnosticId, stderr);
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
	public void NativeAbiBoolFunction_BridgesInternalAndNativeRepresentation()
	{
		const string caseFile = "UnsafeCAbi/NativeAbiBoolDirect.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile);
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var (runCode, _) = ExecuteBinary("NativeAbiBoolDirect", "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void NativeAbiBool_ScalarBoundaryUsesI1ValueType()
	{
		const string caseFile = "UnsafeCAbi/NativeAbiBoolDirect.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Matches(@"define[^\n]*\bi1\b[^\n]*@[^\n]*Flip[^\n]*\(i1\b", normalized);
	}

	[Fact]
	public void ForeignBoolGlobal_UsesByteObjectStorage()
	{
		const string caseFile = "UnsafeCAbi/ForeignBoolGlobal.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Contains("@native_flag = external global i8", normalized);
	}

	[Fact]
	public void NativeBoolAbiPolicy_UsesZeroExtOnSupportedDesktopTargets()
	{
		var policy = typeof(Cvolo.Emitter.LLVM.CodeGenerator).Assembly
			.GetType("Cvolo.Emitter.LLVM.Codegen.TypeLowering.NativeBoolAbiPolicy", throwOnError: true)!;
		var usesZeroExt = policy.GetMethod("UsesZeroExtension", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

		static bool Invoke(System.Reflection.MethodInfo method, string triple)
			=> (bool)method.Invoke(null, [triple])!;

		Assert.True(Invoke(usesZeroExt, "x86_64-pc-windows-msvc"));
		Assert.True(Invoke(usesZeroExt, "x86_64-unknown-linux-gnu"));
		Assert.True(Invoke(usesZeroExt, "arm64-apple-darwin"));
		Assert.False(Invoke(usesZeroExt, "wasm32-unknown-unknown"));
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

	[Fact]
	public void NativeDelegateBool_IndirectCallCarriesZeroExtAttributes()
	{
		const string caseFile = "UnsafeCAbi/NativeDelegateBool.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Matches(@"call[^\n]*zeroext i1[^\n]*\(i1 zeroext", normalized);
	}

	[Fact]
	public void SystemCallingConvention_UsesStdcallOnlyOnWin32()
	{
		var resolver = typeof(Cvolo.Emitter.LLVM.CodeGenerator).Assembly
			.GetType("Cvolo.Emitter.LLVM.Codegen.TypeLowering.CallingConventionResolver", throwOnError: true)!;
		var resolve = resolver.GetMethod("Resolve", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

		static uint Invoke(System.Reflection.MethodInfo method, string convention, string triple)
			=> (uint)method.Invoke(null, [convention, triple])!;

		var cWin64 = Invoke(resolve, "C", "x86_64-pc-windows-msvc");
		var systemWin64 = Invoke(resolve, "system", "x86_64-pc-windows-msvc");
		var cWin32 = Invoke(resolve, "C", "i686-pc-windows-msvc");
		var systemWin32 = Invoke(resolve, "system", "i686-pc-windows-msvc");
		var cLinux = Invoke(resolve, "C", "x86_64-unknown-linux-gnu");
		var systemLinux = Invoke(resolve, "system", "x86_64-unknown-linux-gnu");

		Assert.Equal(cWin64, systemWin64);
		Assert.NotEqual(cWin32, systemWin32);
		Assert.Equal(cLinux, systemLinux);
	}

	/// <summary>
	/// The target-specific transport is selected from the authoritative object plan.
	/// </summary>
	[Theory]
	[InlineData("x86_64-pc-windows-msvc", false, NativeAggregatePassKind.Indirect, 0)]
	[InlineData("x86_64-pc-linux-gnu", false, NativeAggregatePassKind.DirectInteger, 24)]
	[InlineData("aarch64-pc-linux-gnu", false, NativeAggregatePassKind.DirectInteger, 64)]
	[InlineData("aarch64-pc-linux-gnu", true, NativeAggregatePassKind.DirectInteger, 24)]
	public void AggregateSemanticPlan_SelectsTransport(string target, bool isReturn, NativeAggregatePassKind kind, int bits)
	{
		var type = new StructTypeSymbol("ThreeBytes", [new StructFieldSymbol("A", TypeSymbol.Byte), new StructFieldSymbol("B", TypeSymbol.Byte), new StructFieldSymbol("C", TypeSymbol.Byte)]);
		var layout = new TypeLayoutService(8, target);
		Assert.True(NativeAbiAggregateClassification.TryGetPlan(type, layout, true, isReturn, out var plan));
		Assert.Equal(new NativeAggregateAbiPlan(kind, 3, 1, bits), plan);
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

	/// <summary>
	/// The hidden context belongs to the thunk ABI, not the visible callable shape.
	/// Repeated plans compare by ordered semantic identity, never display spelling.
	/// </summary>
	[Fact]
	public void ManagedSignatureIdentitySeparatesThunkAndNominalTypes()
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		var first = new StructTypeSymbol("Same", []);
		var second = new StructTypeSymbol("Same", []);

		Assert.True(service.TryGetSignature(TypeSymbol.Int, [first, TypeSymbol.Bool], AbiSignatureKind.Internal, null, false, out var ordinary));
		Assert.True(service.TryGetSignature(TypeSymbol.Int, [first, TypeSymbol.Bool], AbiSignatureKind.Internal, null, false, out var repeated));
		Assert.True(service.TryGetSignature(TypeSymbol.Int, [second, TypeSymbol.Bool], AbiSignatureKind.Internal, null, false, out var distinct));
		Assert.True(service.TryGetSignature(TypeSymbol.Int, [first, TypeSymbol.Bool], AbiSignatureKind.SafeDelegateThunk, null, false, out var thunk));

		Assert.True(ordinary.IsCompatibleWith(repeated));
		Assert.Equal(ordinary.Identity.GetHashCode(), repeated.Identity.GetHashCode());
		Assert.False(ordinary.IsCompatibleWith(distinct));
		Assert.False(ordinary.IsCompatibleWith(thunk));
		Assert.Equal(2, ordinary.PhysicalParameterCount);
		Assert.Equal(3, thunk.PhysicalParameterCount);
		Assert.Equal(2, thunk.GetParameterAttributeIndex(0));
		Assert.Empty(thunk.Attributes);
	}

	/// <summary>
	/// Legacy default C conventions and explicit C agree; distinct bound result
	/// types and variadic contracts cannot borrow the declared physical signature.
	/// </summary>
	[Fact]
	public void NativeCallableMustMatchDeclaredSignature()
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		Assert.True(service.TryGetSignature(TypeSymbol.Int, [], AbiSignatureKind.Native, null, false, out var declaration));

		var matching = new FunctionSymbol("Native", TypeSymbol.Int, [], isExtern: true);
		var wrongResult = new FunctionSymbol("Native", TypeSymbol.Long, [], isExtern: true);
		var variadic = new FunctionSymbol("Native", TypeSymbol.Int, [], isExtern: true, isVariadic: true);

		Assert.True(service.MatchesNativeCallable(declaration, matching));
		Assert.False(service.MatchesNativeCallable(declaration, wrongResult));
		Assert.False(service.MatchesNativeCallable(declaration, variadic));
	}

	/// <summary>
	/// Existing allocation declarations adapt to the compiler-owned runtime transport
	/// without relaxing ordinary callable identity or permitting unrelated signatures.
	/// </summary>
	[Theory]
	[InlineData("int", true)]
	[InlineData("ulong", true)]
	[InlineData("double", false)]
	public void RuntimeAllocationCallRequiresSupportedSourceSignature(string sizeType, bool compatible)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		Assert.True(service.TryGetSignature(TypeSymbol.String, [TypeSymbol.ULong], AbiSignatureKind.Native, "C", false, out var allocation));
		var pointer = new RawPointerTypeSymbol(TypeSymbol.Void);
		var source = new FunctionSymbol("malloc", pointer, [new ParameterSymbol("size", TypeSymbol.FromName(sizeType)!)], isExtern: true);

		Assert.Equal(compatible, service.MatchesRuntimeAllocationCall(allocation, source));
		Assert.False(service.MatchesNativeCallable(allocation, source));
		Assert.False(service.MatchesRuntimeAllocationCall(allocation, new FunctionSymbol("other", pointer, source.Parameters, isExtern: true)));
		Assert.False(service.MatchesRuntimeAllocationCall(allocation, new FunctionSymbol("malloc", pointer, source.Parameters, isExtern: true, isVariadic: true)));
	}

	/// <summary>
	/// Runtime free accepts the existing void pointer declaration, not arbitrary
	/// typed pointers or a declaration carrying a different runtime plan.
	/// </summary>
	[Fact]
	public void RuntimeReleaseCallRequiresVoidPointer()
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		Assert.True(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.String], AbiSignatureKind.Native, "C", false, out var release));
		var source = new FunctionSymbol("free", TypeSymbol.Void, [new ParameterSymbol("ptr", new RawPointerTypeSymbol(TypeSymbol.Void))], isExtern: true);
		var wrong = new FunctionSymbol("free", TypeSymbol.Void, [new ParameterSymbol("ptr", new RawPointerTypeSymbol(TypeSymbol.Int))], isExtern: true);

		Assert.True(service.MatchesRuntimeAllocationCall(release, source));
		Assert.False(service.MatchesNativeCallable(release, source));
		Assert.False(service.MatchesRuntimeAllocationCall(release, wrong));
	}

	/// <summary>
	/// Durable signature descriptors survive independent binding snapshots and
	/// reject local nominal declarations without a producer key.
	/// </summary>
	[Fact]
	public void ExternalAbiContractIsStableAndRejectsLocalIdentity()
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-p:64:64-i64:64");
		var first = new AbiPlanService(new TypeLayoutService(target));
		var second = new AbiPlanService(new TypeLayoutService(TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-p:64:64-i64:64")));
		Assert.True(first.TryGetSignature(TypeSymbol.Bool, [TypeSymbol.Int], AbiSignatureKind.Native, "C", false, out var a));
		Assert.True(second.TryGetSignature(TypeSymbol.Bool, [TypeSymbol.Int], AbiSignatureKind.Native, "C", false, out var b));
		Assert.True(a.TryGetExternalContract(out var firstContract));
		Assert.True(b.TryGetExternalContract(out var secondContract));
		Assert.Equal(firstContract, secondContract);

		Assert.True(first.TryGetSignature(TypeSymbol.Bool, [TypeSymbol.Int], AbiSignatureKind.Native, "C", true, out var variadic));
		Assert.True(variadic.TryGetExternalContract(out var variadicContract));
		Assert.NotEqual(firstContract, variadicContract);

		var local = new StructTypeSymbol("Local", []);
		Assert.True(first.TryGetSignature(TypeSymbol.Void, [local], AbiSignatureKind.Internal, null, false, out var localPlan));
		Assert.False(localPlan.TryGetExternalContract(out _));
	}

	[Theory]
	[InlineData("i686-pc-linux-gnu", 4)]
	[InlineData("unknown-pc-linux-gnu", 8)]
	public void ManagedSignatureRejectsUnsupportedNativeAggregate(string triple, int pointerBytes)
	{
		var service = new AbiPlanService(new TypeLayoutService(pointerBytes, triple));
		var aggregate = new StructTypeSymbol("Value", [new StructFieldSymbol("A", TypeSymbol.Int)]);
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [aggregate], AbiSignatureKind.Native, "C", false, out _));
	}

	/// <summary>
	/// Register coercion preserves the natural object width independently of the target register.
	/// </summary>
	[Theory]
	[InlineData("aarch64-pc-linux-gnu", false, 64, true)]
	[InlineData("aarch64-pc-linux-gnu", true, 24, false)]
	[InlineData("x86_64-pc-linux-gnu", false, 24, false)]
	public void ManagedAggregateConversionSeparatesStorageAndRegisterWidth(string triple, bool isReturn, int registerBits, bool requiresConversion)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, triple));
		var type = new StructTypeSymbol("ThreeBytes", [new StructFieldSymbol("A", TypeSymbol.Byte), new StructFieldSymbol("B", TypeSymbol.Byte), new StructFieldSymbol("C", TypeSymbol.Byte)]);

		Assert.True(service.TryGetValue(type, AbiSignatureKind.Native, isReturn, out var plan));
		Assert.Equal(24, plan.AggregateStorageBits);
		Assert.Equal(registerBits, plan.IntegerBits);
		Assert.Equal(requiresConversion, plan.RequiresAggregateWidthConversion);
	}

	/// <summary>
	/// Native variadic promotions remain distinct from fixed boolean value transport.
	/// </summary>
	[Theory]
	[InlineData("bool", AbiScalarConversion.ZeroExtendToInt32)]
	[InlineData("char", AbiScalarConversion.ZeroExtendToInt32)]
	[InlineData("byte", AbiScalarConversion.ZeroExtendToInt32)]
	[InlineData("ushort", AbiScalarConversion.ZeroExtendToInt32)]
	[InlineData("sbyte", AbiScalarConversion.SignExtendToInt32)]
	[InlineData("short", AbiScalarConversion.SignExtendToInt32)]
	[InlineData("float", AbiScalarConversion.FloatToDouble)]
	[InlineData("int", AbiScalarConversion.None)]
	[InlineData("uint", AbiScalarConversion.None)]
	[InlineData("long", AbiScalarConversion.None)]
	[InlineData("double", AbiScalarConversion.None)]
	public void ManagedVariadicScalarConversionFollowsCDefaultPromotions(string name, AbiScalarConversion expected)
	{
		var type = name switch
		{
			"bool" => TypeSymbol.Bool,
			"char" => TypeSymbol.Char,
			"byte" => TypeSymbol.Byte,
			"ushort" => TypeSymbol.UShort,
			"sbyte" => TypeSymbol.SByte,
			"short" => TypeSymbol.Short,
			"float" => TypeSymbol.Float,
			"int" => TypeSymbol.Int,
			"uint" => TypeSymbol.UInt,
			"long" => TypeSymbol.Long,
			"double" => TypeSymbol.Double,
			_ => throw new ArgumentOutOfRangeException(nameof(name))
		};

		Assert.Equal(expected, AbiPlanService.GetVariadicScalarConversion(type));
	}

	/// <summary>
	/// Recovery symbols and null literals must never become concrete callable ABI types.
	/// </summary>
	[Theory]
	[InlineData(AbiSignatureKind.Internal)]
	[InlineData(AbiSignatureKind.Native)]
	[InlineData(AbiSignatureKind.SafeDelegateThunk)]
	public void ManagedSignatureRejectsNonRuntimeTypes(AbiSignatureKind kind)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		var unresolved = new TypeSymbol("int");

		Assert.False(service.TryGetSignature(unresolved, [], kind, null, false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [unresolved], kind, null, false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Null], kind, null, false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Void], kind, null, false, out _));
		Assert.True(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Int], kind, null, false, out _));
	}

	/// <summary>
	/// Direct storage is recorded by the producer for the selected target,
	/// including alignment and the absence of storage for a void result.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4)]
	[InlineData("x86_64-pc-linux-gnu", 8)]
	public void DirectAbiPlanRecordsTargetStorage(string triple, int pointerBytes)
	{
		var service = new AbiPlanService(new TypeLayoutService(TargetContext.Create(triple, pointerBytes)));
		Assert.True(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.NUInt, TypeSymbol.Bool], AbiSignatureKind.Internal, null, false, out var plan));

		Assert.Equal(0, plan.Return.ObjectSize);
		Assert.Equal(0, plan.Return.RequiredAlignment);
		Assert.Equal(pointerBytes, plan.Parameters[0].ObjectSize);
		Assert.Equal(pointerBytes, plan.Parameters[0].RequiredAlignment);
		Assert.Equal(1, plan.Parameters[1].ObjectSize);
		Assert.Equal(1, plan.Parameters[1].RequiredAlignment);
	}

	/// <summary>
	/// Direct callable transport requires a completed object layout, not just
	/// a nominal declaration identity. Pointers to incomplete types remain valid.
	/// </summary>
	[Theory]
	[InlineData(AbiSignatureKind.Internal)]
	[InlineData(AbiSignatureKind.SafeDelegateThunk)]
	public void DirectAbiRejectsIncompleteStorage(AbiSignatureKind kind)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		var incomplete = new StructTypeSymbol("Incomplete", []);
		incomplete.MarkLayoutIncomplete();

		Assert.False(service.TryGetSignature(incomplete, [], kind, null, false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [incomplete], kind, null, false, out _));
		Assert.True(service.TryGetSignature(TypeSymbol.Void, [new RawPointerTypeSymbol(incomplete)], kind, null, false, out _));
	}

	/// <summary>
	/// A native callback must use the same managed signature as its target,
	/// including the source calling convention and the absence of a variadic tail.
	/// </summary>
	[Theory]
	[InlineData("C", false, true)]
	[InlineData("system", false, false)]
	[InlineData("C", true, false)]
	public void ManagedCallbackRequiresMatchingCallable(string convention, bool variadic, bool compatible)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		var aggregate = new StructTypeSymbol("LargeCallbackValue", [new StructFieldSymbol("A", TypeSymbol.Long), new StructFieldSymbol("B", TypeSymbol.Long), new StructFieldSymbol("C", TypeSymbol.Long)]);
		var callable = new FunctionSymbol("Callback", aggregate, [], isExtern: true, isVariadic: variadic);

		Assert.Equal(compatible, service.MatchesNativeCallback(callable, aggregate, [], convention));
		Assert.False(service.MatchesNativeCallback(callable, TypeSymbol.Int, [], convention));
	}

	/// <summary>
	/// An indirect native callback consumes the same bound native transport as the
	/// callable it addresses, while the safe thunk retains its hidden context.
	/// </summary>
	[Fact]
	public void NativeDelegateCallback_ConsumesBoundPlanTransport()
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		var aggregate = new StructTypeSymbol("CallbackAggregate",
		[
			new StructFieldSymbol("A", TypeSymbol.Long),
			new StructFieldSymbol("B", TypeSymbol.Long),
			new StructFieldSymbol("C", TypeSymbol.Long),
		]);
		TypeSymbol[] parameters = [TypeSymbol.Bool, aggregate];
		var callable = new FunctionSymbol("Callback", aggregate, [new ParameterSymbol("flag", TypeSymbol.Bool), new ParameterSymbol("payload", aggregate)], isExtern: true);

		Assert.True(service.TryGetSignature(aggregate, parameters, AbiSignatureKind.Native, "C", false, out var direct));
		Assert.True(service.TryGetSignature(callable.ReturnType, callable.Parameters.Select(parameter => parameter.Type).ToArray(), AbiSignatureKind.Native, callable.CallingConvention ?? "C", false, out var bound));
		Assert.True(direct.IsCompatibleWith(bound));
		Assert.True(service.MatchesNativeCallback(callable, aggregate, parameters, "C"));
		Assert.False(service.MatchesNativeCallback(callable, aggregate, parameters, "system"));
		Assert.True(direct.HasSRet);
		Assert.Contains(new AbiAttributePlan(1, AbiAttributeKind.StructureReturn, aggregate), direct.Attributes);

		Assert.True(service.TryGetSignature(aggregate, parameters, AbiSignatureKind.SafeDelegateThunk, "C", false, out var thunk));
		Assert.True(thunk.HasHiddenContext);
		Assert.False(direct.IsCompatibleWith(thunk));
		Assert.False(thunk.IsCompatibleWith(bound));
	}

	/// <summary>
	/// Lowering rejects detached recovery symbols even when their spelling matches a primitive.
	/// </summary>
	[Theory]
	[InlineData("int")]
	[InlineData("ptr")]
	[InlineData("Unknown")]
	public void LlvmLoweringRejectsUnresolvedRuntimeType(string name)
	{
		var loweringType = typeof(Cvolo.Emitter.LLVM.CodeGenerator).Assembly
			.GetType("Cvolo.Emitter.LLVM.Codegen.TypeLowering.LlvmTypeLowering", throwOnError: true)!;
		var lowering = Activator.CreateInstance(loweringType, new Dictionary<TypeIdentity, LLVMSharp.Interop.LLVMTypeRef>(), 64)!;
		var lower = loweringType.GetMethod("Lower")!;

		var exception = Assert.Throws<System.Reflection.TargetInvocationException>(() => lower.Invoke(lowering, [new TypeSymbol(name)]));
		Assert.IsType<InvalidOperationException>(exception.InnerException);
	}

	/// <summary>
	/// A signature without object storage must still reject an unsupported target.
	/// Otherwise void-only callables could bypass the target layout availability gate.
	/// </summary>
	[Theory]
	[InlineData(AbiSignatureKind.Internal)]
	[InlineData(AbiSignatureKind.Native)]
	[InlineData(AbiSignatureKind.SafeDelegateThunk)]
	public void SignatureRejectsUnsupportedTargetEvenWithoutObjectStorage(AbiSignatureKind kind)
	{
		var service = new AbiPlanService(new TypeLayoutService(TargetContext.Create("unknown-pc-linux-gnu", 8)));

		Assert.False(service.TryGetSignature(TypeSymbol.Void, [], kind, null, false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Int], kind, null, false, out _));
	}

	/// <summary>
	/// An inline recursive aggregate cannot acquire a callable representation.
	/// </summary>
	[Theory]
	[InlineData(AbiSignatureKind.Internal)]
	[InlineData(AbiSignatureKind.Native)]
	[InlineData(AbiSignatureKind.SafeDelegateThunk)]
	public void SignatureRejectsInlineRecursiveStorage(AbiSignatureKind kind)
	{
		var service = new AbiPlanService(new TypeLayoutService(8, "x86_64-pc-linux-gnu"));
		var recursive = new StructTypeSymbol("Recursive", []);
		recursive.PopulateFields([new StructFieldSymbol("Self", recursive)]);

		Assert.False(service.TryGetSignature(recursive, [], kind, null, false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [recursive], kind, null, false, out _));
	}

	[Fact]
	public void AggregateSemanticPlan_RejectsUnknownTarget()
	{
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("A", TypeSymbol.Int)]);
		Assert.False(NativeAbiAggregateClassification.TryGetPlan(type, new TypeLayoutService(8, "unknown-pc-linux-gnu"), true, false, out _));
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

	[Fact]
	public void ForeignReadonlyGlobal_AssignmentIsRejected()
	{
		var (exitCode, _, stderr) = RunCompilerCheck("UnsafeCAbi/ForeignReadonlyGlobalAssignFail.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains("immutable", stderr.ToLowerInvariant());
	}

	[Fact]
	public void NativeInterop_CompilesAndRunsWithoutSystemLibrary()
	{
		const string caseFile = "UnsafeCAbi/NativeInteropNoStdlib.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--freestanding");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var (runCode, _) = ExecuteBinary("NativeInteropNoStdlib", "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void RawUnionFields_OverlapAtOffsetZero()
	{
		const string caseFile = "UnsafeCAbi/RawUnionOverlap.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile);
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var (runCode, _) = ExecuteBinary("RawUnionOverlap", "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}
}
