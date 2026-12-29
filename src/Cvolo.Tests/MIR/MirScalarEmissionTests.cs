using Cvolo.Analysis.MIR;
using Cvolo.Drivers;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionTests : MirScalarEmissionTestBase
{
	/// <summary>
	/// Whole-live loans and direct destructor children use the original
	/// owner's storage. Native execution checks the exact destruction and
	/// installation order independently of the source backend.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/BorrowedWholeOwnerReplacement.cvl", "-O0", 4, "")]
	[InlineData("MirEmission/BorrowedWholeOwnerReplacement.cvl", "-O3", 4, "")]
	[InlineData("MirEmission/DestructorChildReplacement.cvl", "-O0", 3, "10\n1\n11\n2\n99\n12\n22\n20\n3\n11\n4")]
	[InlineData("MirEmission/DestructorChildReplacement.cvl", "-O3", 3, "10\n1\n11\n2\n99\n12\n22\n20\n3\n11\n4")]
	public void VerifiedModuleRealizesWholeLiveReplacementTransactions(string fixture, string optimization, int transactions, string expected)
	{
		using var generator = new CodeGenerator("verified-whole-live-replacement", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var admitted = module.Plan.Bodies.Where(body => !body.WholeLiveReplacements.IsEmpty).ToArray();
		Assert.Equal(transactions * 4, admitted.Sum(body => body.WholeLiveReplacements.Count));
		foreach (var body in admitted)
		{
			foreach (var (operation, destination) in body.WholeLiveReplacements)
			{
				Assert.Contains(body.Graph.Blocks.SelectMany(block => block.Instructions), instruction => ReferenceEquals(instruction, operation));
				var place = body.Graph.Blocks[destination.Block.Ordinal].Instructions[destination.Ordinal];
				if (body.Graph.DestructorOwner is null)
					Assert.IsType<MirDereferenceAddress>(place);
				else
					Assert.True(MirCallEffects.IsDestructorChildReplacementPlace(body.Graph, destination));
			}
		}

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-whole-live-");
		try
		{
			var result = Execute(ir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(expected, result.StdOut.Replace("\r\n", "\n").TrimEnd());
			Assert.Equal(expected, baseline.StdOut.Replace("\r\n", "\n").TrimEnd());
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Direct partial-array transport preserves the caller and callee
	/// state domain, with an independent exact destructor trace.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarMirModuleTransfersPartialArrayOwners(string optimization)
	{
		const string fixture = "MirEmission/PartialArrayOwnerTransport.cvl";
		var mir = Emit(fixture, true);
		Assert.Contains("owner_state", mir);
		Assert.Contains("mir_drop_array_check", mir);
		Assert.Contains("mir_move_live_slot", mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-owner-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Nested projections and tagged replacements preserve independent
	/// destruction obligations and the declared cleanup order.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/CompositeOwnerCleanup.cvl", "-O0", false)]
	[InlineData("MirEmission/CompositeOwnerCleanup.cvl", "-O3", false)]
	[InlineData("MirEmission/TaggedOwnerCleanup.cvl", "-O0", true)]
	[InlineData("MirEmission/TaggedOwnerCleanup.cvl", "-O3", true)]
	public void ScalarMirModuleRealizesCompositeOwners(string fixture, string optimization, bool includeTaggedBase)
	{
		var mir = Emit(fixture, true, includeTaggedBase);
		if (!includeTaggedBase)
			Assert.Contains("mir_field_state", mir);

		Assert.Contains("mir_drop_active_variant", mir);
		var legacy = Emit(fixture, false, includeTaggedBase);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-composite-");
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
	/// A returned readonly descriptor carries two distinct backing
	/// reservations even when one reference is repeated in its payload.
	/// Unrelated heap ownership is still discharged by the callee.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleTransportsReadonlyAggregateBacking(string optimization)
	{
		using var generator = new CodeGenerator("verified-reference-descriptor", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ReadonlyAggregateBackingTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

		var returned = Assert.Single(module.Plan.Bodies.SelectMany(body => body.Graph.Blocks)
			.Select(block => block.Terminator).OfType<MirReturn>(), ret => !ret.TransferredBackings.IsEmpty);
		Assert.True(returned.HasExactBackingSelection);
		Assert.Equal(2, returned.TransferredBackings.Length);
		Assert.Equal(2, returned.TransferredBackings.Distinct().Count());

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_release_backing", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-readonly-descriptor-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// The remaining physical leaf operations consume the actual typed
	/// MIR operands, including compiler-generated hidden arguments.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/IntrinsicTransport.cvl", "-O0", "llvm.fshl")]
	[InlineData("MirEmission/IntrinsicTransport.cvl", "-O3", "llvm.fshl")]
	[InlineData("Asm/BoundInlineAsm.cvl", "-O0", "asm sideeffect")]
	[InlineData("Asm/BoundInlineAsm.cvl", "-O3", "asm sideeffect")]
	[InlineData("MirEmission/TypeDescriptorAndStringViews.cvl", "-O0", "mir_type_name")]
	[InlineData("MirEmission/TypeDescriptorAndStringViews.cvl", "-O3", "mir_type_name")]
	[InlineData("MirEmission/TypeDescriptorAndStringViews.cvl", "-O0", "mir_string_view")]
	[InlineData("MirEmission/TypeDescriptorAndStringViews.cvl", "-O3", "mir_string_view")]
	[InlineData("FormattingContracts/BoundMemberFormatting.cvl", "-O0", "fmt_sink_write_val")]
	[InlineData("FormattingContracts/BoundMemberFormatting.cvl", "-O3", "fmt_sink_write_val")]
	public void ScalarMirModuleRealizesPhysicalLeafOperations(string fixture, string optimization, string opcode)
	{
		var mir = Emit(fixture, true);
		Assert.Contains(opcode, mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-leaf-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	[Theory]
	[InlineData("MirEmission/GeneratedBodies/ForeachBody.cvl", true)]
	[InlineData("MirEmission/GeneratedBodies/TryBody.cvl", true)]
	[InlineData("MirEmission/GeneratedBodies/DeferBody.cvl", true)]
	[InlineData("MirEmission/GeneratedBodies/ClosureBody.cvl", true)]
	[InlineData("MirEmission/GeneratedBodies/HeapOwnerBody.cvl", true)]
	[InlineData("MirEmission/GeneratedBodies/InvalidGeneratedBody.cvl", false)]
	public void DefaultCheckAndCompileAgreeOnGeneratedBodies(string fixture, bool accepted)
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-default-generated-");
		try
		{
			var path = Path.Combine(directory.FullName, Path.GetFileName(fixture));
			File.Copy(TestCases.PathOf(fixture), path);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var check = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true);
			Assert.Equal(accepted, check == 0);
			Assert.Empty(Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories));

			var compile = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0");
			Assert.Equal(check == 0, compile == 0);
			var files = Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories);
			if (accepted)
				Assert.NotEmpty(files);
			else
				Assert.Empty(files);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Package preparation captures canonical ordinary defaults and
	/// structural defaultability from the same semantic query snapshot.
	/// Missing parameters and unscheduled type identities cannot publish
	/// a certificate. Replacing a bound parameter invalidates the product.
	/// </summary>
	[Fact]
	public void VerifiedPackagePublicationRetainsSemanticDefaults()
	{
		using var generator = new CodeGenerator("verified-publication-defaults", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/VerifiedPublicationDefaults.cvl", generator, packagePublication: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var declaration = Assert.Single(executable.Context.DeclaredFunctionSymbols.Values
			.Distinct<Cvolo.Analysis.Symbols.FunctionSymbol>(ReferenceEqualityComparer.Instance));

		Assert.True(module.TryGetPublicationDefaultArgument(declaration, 0, out var absent));
		Assert.Null(absent);
		Assert.True(module.TryGetPublicationDefaultArgument(declaration, 1, out var argument));
		Assert.Equal("42", Assert.IsType<Cvolo.Analysis.Symbols.BoundDefaultArgument>(argument).Value);
		Assert.True(module.TryGetPublicationDefaultArgument(declaration, 2, out var second));
		Assert.Equal("1", Assert.IsType<Cvolo.Analysis.Symbols.BoundDefaultArgument>(second).Value);
		Assert.False(module.TryGetPublicationDefaultArgument(declaration, 3, out _));

		var structure = Assert.Single(executable.Context.StructTypes.Values, type => type.Name.EndsWith("Pair", StringComparison.Ordinal));
		Assert.True(module.TryGetPublicationDefaultability(structure, out var fact));
		Assert.Equal(Cvolo.Analysis.Passes.Validation.DefaultabilityState.Eligible, fact.State);
		Assert.Null(fact.Reason);
		Assert.False(module.TryGetPublicationDefaultability(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, out _));

		declaration.Parameters[0].Type = Cvolo.Analysis.Symbols.Base.TypeSymbol.Long;
		Assert.Throws<InvalidOperationException>(() => module.ValidateForLink());
	}

	/// <summary>
	/// A missing revision or partial inventory must not turn unknown
	/// runtime demand into a verified absence.
	/// </summary>
	[Theory]
	[InlineData(null, false, false)]
	[InlineData(1, false, false)]
	[InlineData(1, true, false)]
	[InlineData(2, true, true)]
	public void PackageClosureRejectsIncompleteInventory(int? revision, bool dependencies, bool runtime)
	{
		var layout = new PackageApiTargetLayout
		{
			Target = TargetTriple.HostTriple(),
			PointerBytes = IntPtr.Size,
			VerifiedClosureRevision = revision,
			VerifiedDependencies = dependencies ? [] : null,
			RequiresHostedRuntime = runtime ? false : null,
			DeferredSdkContracts = new Dictionary<string, string>()
		};

		if (revision is null && !dependencies && !runtime)
			layout.ValidateVerifiedClosure();
		else
			Assert.Throws<PackageException>(() => layout.ValidateVerifiedClosure());
	}

	/// <summary>
	/// The verified physical consumer uses the original selected storage
	/// receipts and declaration schedule, without rebuilding either product.
	/// </summary>
	[Fact]
	public void VerifiedModulePublishesExactPhysicalReceipts()
	{
		using var generator = new CodeGenerator("verified-physical-product", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedStructTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var structure = executable.Context.StructTypes.Values.Single(type => type.Name == "Packet");

		Assert.Same(executable.PhysicalContracts, module.PhysicalContracts);
		Assert.Same(executable.VerifiedDemand, module.Demand);
		Assert.True(executable.TryGetPreparedStructPlan(structure, out var expected));
		Assert.True(module.PhysicalContracts.TryGetStructPlan(structure, out var actual));
		Assert.Same(expected, actual);
		Assert.True(module.PhysicalContracts.TryGetStructFields(structure, out var fields));
		Assert.Equal(structure.StorageFields.Count, fields.Length);

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
	}

	[Fact]
	public void RealHeapProgramExposesVersionedRuntimeRequirements()
	{
		using var generator = new CodeGenerator("real-heap-runtime-requirements", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == Cvolo.Analysis.Link.RuntimeHookFamily.DefaultAllocator
			&& requirement.RequiredSymbolIdentity == Cvolo.Analysis.Link.RuntimeRequirementCollector.AllocatorAdapterSymbol);
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == Cvolo.Analysis.Link.RuntimeHookFamily.DefaultDeallocator
			&& requirement.RequiredSymbolIdentity == Cvolo.Analysis.Link.RuntimeRequirementCollector.DeallocatorAdapterSymbol);
		Assert.All(module.RuntimeRequirements, requirement =>
			Assert.Equal(Cvolo.Analysis.Link.RuntimeRequirementCollector.CurrentContractRevision, requirement.ContractRevision));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapAllocationEmitsCheckedStrideGuardsAtO0AndO3(string optimization)
	{
		var ir = Emit("Memory/BoundHeapBody.cvl", mir: true);
		Assert.Contains("mir_allocation_count_invalid", ir);
		Assert.Contains("mir_allocation_count_trap", ir);
		Assert.Contains("mir_allocation_size", ir);
		var directory = Directory.CreateTempSubdirectory("cvolo-allocation-layout-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "bound", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Every trap graph shares one generated versioned panic entry rather
	/// than emitting per-call fallback diagnostics or cleanup continuations.
	/// </summary>
	[Fact]
	public void SingleSharedPanicEntryIsEmittedForTrapGraphs()
	{
		var ir = Emit("MirEmission/ScalarControlFlow.cvl", mir: true);
		var definitions = ir.Split('\n')
			.Count(line => line.Contains("define ", StringComparison.Ordinal)
				&& line.Contains("@cvolo_rt_panic_v1(", StringComparison.Ordinal));
		Assert.Equal(1, definitions);
		Assert.Contains("call void @cvolo_rt_panic_v1(i32 ", ir, StringComparison.Ordinal);
		Assert.Contains("call void @llvm.trap()", ir, StringComparison.Ordinal);
	}

	[Fact]
	public void ZeroLengthHeapArrayUsesDefinedEmptyBranch()
	{
		var ir = Emit("Memory/ZstHeapArray.cvl", mir: true);
		Assert.DoesNotContain("call ptr @malloc", ir);
		Assert.DoesNotContain("@malloc(i64 0)", ir);
		Assert.Contains("@free(ptr", ir);
	}
}

