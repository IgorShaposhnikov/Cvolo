using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Tests;

public sealed class TypeAbiIdentityEvidenceTests
{
	[Theory]
	[InlineData("x86_64-pc-windows-msvc", 8)]
	[InlineData("i686-pc-windows-msvc", 4)]
	public void DelegateAbiPlans_ExposePointerWidthReturnAndParameterShapes(string triple, int pointerBytes)
	{
		var target = TargetContext.Create(triple, pointerBytes);
		var abi = new AbiPlanService(new TypeLayoutService(target));

		var safe = new DelegateTypeSymbol(
			"Handler",
			TypeSymbol.Int,
			[new ParameterSymbol("value", TypeSymbol.Int)],
			[], [], isNative: false, callingConvention: null);
		var native = new DelegateTypeSymbol(
			"NativeHandler",
			TypeSymbol.Int,
			[new ParameterSymbol("value", TypeSymbol.Int)],
			[], [], isNative: true, callingConvention: "C");

		Assert.True(abi.TryGetValue(safe, AbiSignatureKind.Native, isReturn: false, out var safeValue));
		Assert.Equal(AbiPassingMode.Direct, safeValue.PassingMode);
		Assert.Equal(pointerBytes * 2, safeValue.ObjectSize);

		Assert.True(abi.TryGetValue(native, AbiSignatureKind.Native, isReturn: false, out var nativeValue));
		Assert.Equal(AbiPassingMode.Direct, nativeValue.PassingMode);
		Assert.Equal(pointerBytes, nativeValue.ObjectSize);

		Assert.True(abi.TryGetSignature(TypeSymbol.Int, [safe], AbiSignatureKind.Native, "C", false, out var takesSafe));
		Assert.Equal(AbiPassingMode.Direct, takesSafe.Return.PassingMode);
		Assert.Equal(AbiPassingMode.Direct, takesSafe.Parameters[0].PassingMode);
		Assert.Equal(pointerBytes * 2, takesSafe.Parameters[0].ObjectSize);

		Assert.True(abi.TryGetSignature(safe, [TypeSymbol.Int], AbiSignatureKind.Native, "C", false, out var returnsSafe));
		Assert.Equal(AbiPassingMode.Direct, returnsSafe.Return.PassingMode);
		Assert.Equal(pointerBytes * 2, returnsSafe.Return.ObjectSize);

		Assert.True(abi.TryGetSignature(native, [native], AbiSignatureKind.Native, "C", false, out var nativeSig));
		Assert.Equal(pointerBytes, nativeSig.Return.ObjectSize);
		Assert.Equal(pointerBytes, nativeSig.Parameters[0].ObjectSize);
	}

	[Fact]
	public void SafeDelegateThunkSignatureCarriesHiddenContext()
	{
		var target = TargetContext.Create("x86_64-pc-windows-msvc", 8);
		var abi = new AbiPlanService(new TypeLayoutService(target));

		Assert.True(abi.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Int], AbiSignatureKind.SafeDelegateThunk, "C", false, out var thunk));
		Assert.True(thunk.HasHiddenContext);
		Assert.Equal(AbiSignatureKind.SafeDelegateThunk, thunk.Kind);
		Assert.Single(thunk.Parameters);
		Assert.Equal(2, thunk.PhysicalParameterCount);

		Assert.True(abi.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Int], AbiSignatureKind.Native, "C", false, out var native));
		Assert.False(native.HasHiddenContext);
		Assert.False(thunk.IsCompatibleWith(native));
	}

	/// <summary>
	/// Unsupported targets reject ABI signature planning explicitly (no fallback).
	/// </summary>
	[Fact]
	public void UnsupportedTarget_RejectsAbiSignaturePlanning()
	{
		var unsupported = new TypeLayoutService(TargetContext.Create("mystery-unknown-none", 8));
		var service = new AbiPlanService(unsupported);

		Assert.False(service.TryGetSignature(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Native, "C", false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [], AbiSignatureKind.Native, "C", false, out _));
	}

	/// <summary>
	/// Native callable verification rejects signature mismatches (return/parameter/calling convention).
	/// </summary>
	[Fact]
	public void NativeCallableVerification_RejectsSignatureMismatch()
	{
		var target = TargetContext.Create("x86_64-pc-windows-msvc", 8);
		var service = new AbiPlanService(new TypeLayoutService(target));
		Assert.True(service.TryGetSignature(TypeSymbol.Int, [TypeSymbol.Int], AbiSignatureKind.Native, "C", false, out var declaration));

		var matching = new FunctionSymbol("f", TypeSymbol.Int, [new ParameterSymbol("x", TypeSymbol.Int)], isExtern: true);
		matching.CallingConvention = "C";
		Assert.True(service.MatchesNativeCallable(declaration, matching));

		var wrongReturn = new FunctionSymbol("f", TypeSymbol.Long, [new ParameterSymbol("x", TypeSymbol.Int)], isExtern: true);
		wrongReturn.CallingConvention = "C";
		Assert.False(service.MatchesNativeCallable(declaration, wrongReturn));

		var wrongParam = new FunctionSymbol("f", TypeSymbol.Int, [new ParameterSymbol("x", TypeSymbol.Long)], isExtern: true);
		wrongParam.CallingConvention = "C";
		Assert.False(service.MatchesNativeCallable(declaration, wrongParam));
	}

	/// <summary>
	/// Safe thunks reject owning fixed-array positions at ABI planning (no partial plan/fallback).
	/// </summary>
	[Fact]
	public void SafeDelegateThunk_RejectsOwningArrayPositions()
	{
		var target = TargetContext.Create("x86_64-pc-windows-msvc", 8);
		var element = new StructTypeSymbol("Owned", [new StructFieldSymbol("Value", TypeSymbol.Int)]);
		var service = new AbiPlanService(new TypeLayoutService(target), t => t.Equals(element));
		var owningArray = new ArrayTypeSymbol(element, 3);

		Assert.True(service.TryGetSignature(TypeSymbol.Void, [TypeSymbol.Int], AbiSignatureKind.SafeDelegateThunk, "C", false, out _));
		Assert.False(service.TryGetSignature(TypeSymbol.Void, [owningArray], AbiSignatureKind.SafeDelegateThunk, "C", false, out _));
		Assert.False(service.TryGetSignature(owningArray, [], AbiSignatureKind.SafeDelegateThunk, "C", false, out _));
		Assert.False(service.TryGetValue(owningArray, AbiSignatureKind.SafeDelegateThunk, isReturn: false, out _));
	}
}

