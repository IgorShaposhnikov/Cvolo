using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnsafeCAbiDelegateAndGlobalTests : CompilerTestBase
{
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


	[Fact]
	public void NativeDelegateBool_IndirectCallCarriesZeroExtAttributes()
	{
		const string caseFile = "UnsafeCAbi/NativeDelegateBool.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(caseFile, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, caseFile);

		var normalized = stdout.Replace("\r\n", "\n");
		Assert.Matches(@"call[^\n]*zeroext i1[^\n]*\(i1 zeroext", normalized);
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


	[Fact]
	public void ForeignReadonlyGlobal_AssignmentIsRejected()
	{
		var (exitCode, _, stderr) = RunCompilerCheck("UnsafeCAbi/ForeignReadonlyGlobalAssignFail.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains("immutable", stderr.ToLowerInvariant());
	}

}

