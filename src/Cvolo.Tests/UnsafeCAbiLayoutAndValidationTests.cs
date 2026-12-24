using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnsafeCAbiLayoutAndValidationTests : CompilerTestBase
{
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



	[Fact]
	public void StandaloneForeignGlobalWithoutLibrary_IsRejectedDuringAnalysis()
	{
		var (_, context) = AnalyzeProject("UnsafeCAbi/ForeignGlobalRequiresLibraryFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, d => d.Id == DiagnosticIds.ForeignGlobalRequiresLibrary);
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

