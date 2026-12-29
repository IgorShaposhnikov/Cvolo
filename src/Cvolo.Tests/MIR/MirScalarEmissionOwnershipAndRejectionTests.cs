using System.Collections.Immutable;
using Cvolo.Analysis.MIR;
using Cvolo.Drivers;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Strategies;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionOwnershipAndRejectionTests : MirScalarEmissionTestBase
{
	/// <summary>
	/// Physical admission is tied to all four exact operations, including
	/// the complete destruction recipe and the selected staged value.
	/// </summary>
	[Theory]
	[InlineData("drop")]
	[InlineData("install")]
	[InlineData("publish")]
	public void WholeLiveReplacementTransportRejectsChangedTransaction(string mutation)
	{
		using var generator = new CodeGenerator("replacement-mutation", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/BorrowedWholeOwnerReplacement.cvl", generator);
		var graph = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken).Plan.Bodies.First(body => body.WholeLiveReplacements.Keys.Any(operation => operation is MirBeginReplacement)).Graph;
		var block = graph.Blocks.First(block => block.Instructions.Any(instruction => instruction is MirBeginReplacement));
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var index = block.Instructions.IndexOf(begin);
		var drop = Assert.IsType<MirDestroyOld>(block.Instructions[index + 1]);
		var install = Assert.IsType<MirInstallReplacement>(block.Instructions[index + 2]);
		var instructions = mutation switch
		{
			"drop" => block.Instructions.SetItem(index + 1, drop with { Operations = [] }),
			"install" => block.Instructions.SetItem(index + 2, install with { Staged = new MirValueId(begin.Destination.Block, begin.Destination.Ordinal) }),
			"publish" => block.Instructions.SetItem(index + 3, drop),
			_ => throw new ArgumentOutOfRangeException(nameof(mutation))
		};
		var changed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Instructions = instructions }) };
		Assert.Throws<InvalidOperationException>(() => MirScalarModulePlan.CaptureWholeLiveReplacements(changed));
	}

	/// <summary>
	/// Borrowed references and slice descriptors preserve the original
	/// backing storage across calls, rebinding and guarded projections.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ReferenceAndSliceTransport.cvl", "-O0", "mir_slice_length")]
	[InlineData("MirEmission/ReferenceAndSliceTransport.cvl", "-O3", "mir_slice_length")]
	[InlineData("MirEmission/UnsupportedReferenceRoot.cvl", "-O0", "mir_prologue")]
	[InlineData("MirEmission/UnsupportedReferenceRoot.cvl", "-O3", "mir_prologue")]
	[InlineData("MirEmission/ReferenceResultTransport.cvl", "-O0", "call ptr")]
	[InlineData("MirEmission/ReferenceResultTransport.cvl", "-O3", "call ptr")]
	public void ScalarMirModuleRealizesBorrowedTransport(string fixture, string optimization, string opcode)
	{
		var mir = Emit(fixture, true);
		Assert.Contains(opcode, mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-borrow-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Empty(result.StdOut);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// The owner stack retains actual registration order and moves each
	/// captured owner into its invocation exactly once.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/StackedOwnerSnapshots.cvl", "-O0", "mir_defer_pop")]
	[InlineData("MirEmission/StackedOwnerSnapshots.cvl", "-O3", "mir_defer_pop")]
	[InlineData("ForEach/BoundStructuralForeach.cvl", "-O0", "mir_call")]
	[InlineData("ForEach/BoundStructuralForeach.cvl", "-O3", "mir_call")]
	[InlineData("Memory/BoundHeapReturn.cvl", "-O0", "mir_release_backing")]
	[InlineData("Memory/BoundHeapReturn.cvl", "-O3", "mir_release_backing")]
	[InlineData("MirEmission/CapturedZeroSizeLoans.cvl", "-O0", "mir_index_disjoint")]
	[InlineData("MirEmission/CapturedZeroSizeLoans.cvl", "-O3", "mir_index_disjoint")]
	public void ScalarMirModuleRealizesAdvancedCleanup(string fixture, string optimization, string opcode)
	{
		var mir = Emit(fixture, true);
		Assert.Contains(opcode, mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-advanced-cleanup-");
		try
		{
			Assert.Equal(0, Execute(mir, directory.FullName, "mir", optimization).ExitCode);
			Assert.Equal(0, Execute(legacy, directory.FullName, "source", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Neither an unresolved boundary nor unsupported physical storage
	/// can be converted into an executable capability.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ConflictingRuntimeDeclaration.cvl")]
	[InlineData("MirEmission/ForeignNestedBooleanStorage.cvl")]
	public void VerifiedModuleRejectsOpenOrUnsupportedDemand(string fixture)
	{
		using var generator = new CodeGenerator("verified-rejection", new TargetLayout());
		var (executable, _) = Prepare(fixture, generator);
		var original = generator.Module.PrintToString();
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// The verified allocator declaration and both allocation consumers
	/// use the target size ABI. A dynamic byte count must be checked
	/// before narrowing, rather than wrapping to a smaller allocation.
	/// These tests verify cross-target IR, not native i686 execution.
	/// </summary>
	[Theory]
	[InlineData("Memory/BoundHeapBody.cvl", "mir_heap_reserve", true)]
	[InlineData("MirEmission/StackedOwnerSnapshots.cvl", "mir_defer_push", false)]
	public void VerifiedModuleUses32BitAllocationTransport(string fixture, string allocation, bool dynamicSize)
	{
		using var generator = new CodeGenerator("verified-i686-allocation", new TargetLayout(), targetTriple: "i686-pc-linux-gnu");
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(4, module.Target.PointerBytes);
		Assert.Equal(2, module.Boundaries.Runtime.Count);
		var allocator = module.Boundaries.Runtime["malloc"];
		Assert.Same(executable.PhysicalContracts.ReservedRuntimeAbi["malloc"], allocator);
		Assert.Same(executable.PhysicalContracts.ReservedRuntimeAbi["free"], module.Boundaries.Runtime["free"]);
		Assert.Same(Cvolo.Analysis.Symbols.Base.TypeSymbol.UInt, Assert.Single(allocator.Parameters).SemanticType);
		Assert.Throws<InvalidOperationException>(() => module.ValidateFreestanding());

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("@malloc(i32", ir);
		Assert.DoesNotContain("@malloc(i64", ir);
		Assert.Contains("@free(", ir);
		Assert.Contains(allocation, ir);
		if (dynamicSize)
		{
			Assert.Contains("icmp ugt i64", ir);
			Assert.Contains("4294967295", ir);
			Assert.Contains("trunc i64", ir);
			Assert.Contains("mir_allocation_size_trap", ir);
		}

		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Public driver entry mirrors the opt-in CLI selector. Both checking
	/// and emitting must reject a physical gap before legacy codegen and
	/// must accept the same closed module as the internal migration entry.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ScalarControlFlow.cvl", true)]
	[InlineData("MirEmission/ForeignNestedBooleanStorage.cvl", false)]
	public void ExplicitVerifiedDriverSelectionIsFailClosed(string fixture, bool accepted)
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-option-");
		try
		{
			var path = Path.Combine(directory.FullName, Path.GetFileName(fixture));
			File.Copy(TestCases.PathOf(fixture), path);
			ICompilerDriver driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var checkResult = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				checkOnly: true, requireVerifiedModule: true);
			var compileResult = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				requireVerifiedModule: true);
			Assert.Equal(accepted, checkResult == 0);
			Assert.Equal(accepted, compileResult == 0);
			Assert.Equal(0, driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				emitLowered: true, requireVerifiedModule: true));
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	[Fact]
	public void CheckModeStopsOnlyBeforeNativeEmissionAndLink()
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-check-before-native-");
		try
		{
			var path = Path.Combine(directory.FullName, "ScalarControlFlow.cvl");
			File.Copy(TestCases.PathOf("MirEmission/ScalarControlFlow.cvl"), path);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			Assert.Equal(0, driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true));
			Assert.Empty(Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories));
			Assert.Equal(0, driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0"));
			Assert.NotEmpty(Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories));
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Checked FFI bounds is part of the admitted executable policy.
	/// A consumer cannot silently enable it on an unchecked module.
	/// </summary>
	[Fact]
	public void VerifiedEmitterRejectsUnrepresentedFfiBoundsPolicy()
	{
		using var generator = new CodeGenerator("verified-policy", new TargetLayout(), checkedFfiBounds: true);
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());

		var checkedModule = executable.GetVerifiedModule(checkedFfiBounds: true, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Empty(checkedModule.CheckedFfiEntries);
		using var uncheckedGenerator = new CodeGenerator("verified-unchecked-policy", new TargetLayout());
		var uncheckedOriginal = uncheckedGenerator.Module.PrintToString();
		Assert.Throws<InvalidOperationException>(() => uncheckedGenerator.Emit(checkedModule, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(uncheckedOriginal, uncheckedGenerator.Module.PrintToString());
		Assert.Contains("mir_prologue", generator.Emit(checkedModule, file, cancellationToken: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Native callers enter the exact verified body through its exported
	/// symbol and ABI, including the target boolean representation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleExecutesNativeExports(string optimization)
	{
		using var generator = new CodeGenerator("verified-exports", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/VerifiedNativeExports.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Equal(2, module.Boundaries.Exports.Count);
		Assert.All(module.Boundaries.Exports.Values, body => Assert.NotNull(body.Graph.NativeExport));
		var link = VerifiedLinkPlan.Create(module, [], []);
		Assert.Empty(link.GetVerifiedBitcodePaths());
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("@verified_add", ir);
		Assert.Contains("@verified_check", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-verified-exports-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified-exports", optimization,
				TestCases.PathOf("MirEmission/Fixtures/verified_exports.c")).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Changing the library provenance invalidates the exact foreign
	/// declaration before the native module changes.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsChangedForeignLibrary()
	{
		using var generator = new CodeGenerator("verified-foreign-stale", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/VerifiedForeignGlobals.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		var global = executable.Context.GlobalVariables.First(entry => entry.Symbol.IsForeign).Symbol;
		global.LibraryName = "different";

		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// The package adapter publishes all requested semantic metadata from
	/// one admitted revision. Missing defaults, unscheduled types and
	/// foreign declaration objects must fail the whole publication.
	/// </summary>
	[Theory]
	[InlineData("valid")]
	[InlineData("missing-default")]
	[InlineData("unknown-defaultability")]
	[InlineData("foreign-callable")]
	[InlineData("stale-module")]
	public void VerifiedPackagePublicationRequiresExactCompleteReceipts(string scenario)
	{
		using var generator = new CodeGenerator("verified-package-publication", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/VerifiedPublicationDefaults.cvl", generator, packagePublication: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var declaration = Assert.Single(executable.Context.DeclaredFunctionSymbols.Values
			.Distinct<Cvolo.Analysis.Symbols.FunctionSymbol>(ReferenceEqualityComparer.Instance));
		var structure = Assert.Single(executable.Context.StructTypes.Values, type => type.Name.EndsWith("Pair", StringComparison.Ordinal));
		var callables = new Dictionary<string, Cvolo.Analysis.Symbols.FunctionSymbol> { ["Advance"] = declaration };
		var defaults = new Dictionary<string, (Cvolo.Analysis.Symbols.FunctionSymbol Declaration, int Index)> { ["value"] = (declaration, 1) };
		var structures = ImmutableDictionary<string, Cvolo.Analysis.Symbols.Structs.StructTypeSymbol>.Empty.Add("Pair", structure);
		var defaultability = ImmutableDictionary<string, Cvolo.Analysis.Symbols.Base.TypeSymbol>.Empty.Add("Pair", structure);

		using var otherGenerator = new CodeGenerator("foreign-publication", new TargetLayout());
		if (scenario == "foreign-callable")
		{
			var (other, _) = Prepare("MirEmission/VerifiedPublicationDefaults.cvl", otherGenerator, packagePublication: true);
			callables["Advance"] = Assert.Single(other.Context.DeclaredFunctionSymbols.Values
				.Distinct<Cvolo.Analysis.Symbols.FunctionSymbol>(ReferenceEqualityComparer.Instance));
		}
		else if (scenario == "missing-default")
		{
			defaults["value"] = (declaration, 0);
		}
		else if (scenario == "unknown-defaultability")
		{
			defaultability = defaultability.Add("unknown", Cvolo.Analysis.Symbols.Base.TypeSymbol.Int);
		}
		else if (scenario == "stale-module")
		{
			declaration.Parameters[0].Type = Cvolo.Analysis.Symbols.Base.TypeSymbol.Long;
		}

		var types = new PackageTypePublicationRequests(structures, defaultability);
		if (scenario == "stale-module")
		{
			Assert.Throws<InvalidOperationException>(() => VerifiedPackagePublication.Capture(module, callables, defaults, types));
			return;
		}

		if (scenario != "valid")
		{
			Assert.Throws<PackageException>(() => VerifiedPackagePublication.Capture(module, callables, defaults, types));
			return;
		}

		var publication = VerifiedPackagePublication.Capture(module, callables, defaults, types);
		Assert.True(module.TryGetPublicationAbi(declaration, out var abi));
		Assert.True(abi.TryGetExternalContract(out var contract));
		Assert.Equal(contract, publication.AbiContracts["Advance"]);
		Assert.Equal("42", publication.CallableDefaults["value"].Value);
		Assert.True(module.PhysicalContracts.TryGetStructPlan(structure, out var layout));
		Assert.Same(layout, publication.StructLayouts["Pair"]);
		Assert.Equal(PackageApiDefaultability.Eligible, publication.DefaultabilityCertificates["Pair"].State);
	}

	/// <summary>
	/// Runtime reservation is a preparation contract even when the
	/// verified module needs no compiler-owned hosted runtime calls.
	/// </summary>
	[Fact]
	public void VerifiedModuleRetainsReservedRuntimeWithoutEmittingIt()
	{
		using var generator = new CodeGenerator("verified-reserved-runtime", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var reserved = module.PhysicalContracts.ReservedRuntimeAbi;

		Assert.Same(executable.PhysicalContracts.ReservedRuntimeAbi, reserved);
		Assert.Equal(5, reserved.Count);
		Assert.All(reserved.Values, plan => Assert.Same(module.Target, Assert.IsType<Cvolo.Analysis.ABI.AbiSignaturePlan>(plan).Target));
		Assert.Empty(module.Boundaries.Runtime);
		Assert.DoesNotContain("@malloc(", generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
	}

}

