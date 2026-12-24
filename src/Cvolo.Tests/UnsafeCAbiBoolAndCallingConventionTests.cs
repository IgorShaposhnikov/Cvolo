using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnsafeCAbiBoolAndCallingConventionTests : CompilerTestBase
{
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
	public void NativeAbiBool_ScalarBoundaryUsesI1ValueType()
	{
		const string caseFile = "UnsafeCAbi/NativeAbiBoolDirect.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Matches(@"define[^\n]*\bi1\b[^\n]*@[^\n]*Flip[^\n]*\(i1\b", normalized);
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


	[Fact]
	public void NativeInterop_CompilesAndRunsWithoutSystemLibrary()
	{
		const string caseFile = "UnsafeCAbi/NativeInteropNoStdlib.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--freestanding");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var (runCode, _) = ExecuteBinary("NativeInteropNoStdlib", "UnsafeCAbi");
		Assert.Equal(0, runCode);
	}

}

