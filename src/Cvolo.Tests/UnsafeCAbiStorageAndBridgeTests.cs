using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnsafeCAbiStorageAndBridgeTests : CompilerTestBase
{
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
		using var llvmContext = LLVMSharp.Interop.LLVMContextRef.Create();
		var llvmFormatter = llvmContext.CreateNamedStruct("Formatter");
		var lowering = new Cvolo.Emitter.LLVM.Codegen.TypeLowering.LlvmTypeLowering(
			new Dictionary<TypeIdentity, LLVMSharp.Interop.LLVMTypeRef> { [formatter.Identity] = llvmFormatter }, pointerBytes * 8,
			null, llvmContext);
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
		Assert.Null(service.TryGetFieldOffset(formatter, [plan.PhysicalFields[0].Name], cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(new TypeLayout(4 * pointerBytes, pointerBytes), service.GetLayout(new Cvolo.Analysis.Symbols.Collections.ArrayTypeSymbol(formatter, 2)));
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
	[InlineData("UnsafeCAbi/ForeignGlobalRequiresLibraryFail.cvl", "CVLF2001")]
	[InlineData("UnsafeCAbi/ForeignGlobalUnsafeTypeFail.cvl", "CVLF2053")]
	[InlineData("UnsafeCAbi/RawUnionUnsafeArrayFieldFail.cvl", "CVLF2040")]
	public void NativeStorage_InvalidDeclarations_AreRejected(string caseFile, string diagnosticId)
	{
		var (exitCode, stdout, stderr) = RunCompilerCheck(caseFile);
		Assert.Equal(1, exitCode);
		Assert.Contains(diagnosticId, stderr);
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

}

