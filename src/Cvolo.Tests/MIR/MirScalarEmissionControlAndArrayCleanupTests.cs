using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Drivers;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionControlAndArrayCleanupTests : MirScalarEmissionTestBase
{
	/// <summary>
	/// Both complete routes execute the independently specified integer
	/// result at each optimization level. The MIR route additionally
	/// retains its actual SSA merge, call and trapping successors before
	/// optimization; comparison does not require equal LLVM text.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarMirModuleRealizesCheckedControlFlow(string optimization)
	{
		const string fixture = "MirEmission/ScalarControlFlow.cvl";
		var mir = Emit(fixture, true);
		Assert.Contains("mir_prologue", mir);
		Assert.Contains("phi i1", mir);
		Assert.Contains("call i32", mir);
		Assert.Contains("sdiv i32", mir);
		Assert.Contains("call void @llvm.trap()", mir);
		Assert.Contains("unreachable", mir);
		var legacy = Emit(fixture, false);

		var directory = Directory.CreateTempSubdirectory("cvolo-mir-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(0, result.ExitCode);
			Assert.Empty(baseline.StdOut);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Owning default formation creates live containers with empty
	/// active alternatives. Replacing and dropping them must not invoke
	/// a destructor for absent payloads, including array owner masks.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleRealizesEmptyOwnerDefaults(string optimization)
	{
		using var generator = new CodeGenerator("verified-owning-defaults", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/EmptyOwnerDefaults.cvl", generator, includeTaggedBase: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var formations = module.Plan.Bodies.SelectMany(body => body.Graph.Blocks
			.SelectMany(block => block.Instructions).OfType<MirFormDefault>()
			.Select(formation => (body.Graph, Formation: formation))).ToArray();
		Assert.Contains(formations, entry => entry.Graph.StorageShapes.GetValueOrDefault(entry.Formation.Type) is HirArrayShape
			&& MirTypeContracts.IsOwned(entry.Formation.Type, entry.Graph.StorageShapes));
		Assert.Contains(formations, entry => entry.Graph.StorageShapes.GetValueOrDefault(entry.Formation.Type) is HirStructShape
			&& MirTypeContracts.IsOwned(entry.Formation.Type, entry.Graph.StorageShapes));
		Assert.All(formations.Where(entry => MirTypeContracts.IsOwned(entry.Formation.Type, entry.Graph.StorageShapes)),
			entry => Assert.True(HirDefaultRecipe.FormsWithoutActiveResources(entry.Formation.Type, entry.Graph.StorageShapes)));

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-owning-defaults-");
		try
		{
			var result = Execute(ir, directory.FullName, "mir", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Empty(result.StdOut);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// An available array element can be an empty or owning tagged value.
	/// Only the active resource payload is destroyed; a moved slot is
	/// skipped before reading its discriminator.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleTransfersWholeTaggedArrayElements(string optimization)
	{
		using var generator = new CodeGenerator("verified-tagged-array", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/TaggedArrayOwnerTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var forward = Assert.Single(module.Plan.Bodies, body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null));
		Assert.Equal(4, forward.Abi.Return.OwnershipState!.Extent);
		Assert.Equal(forward.Abi.Return.OwnershipState, Assert.Single(forward.Abi.Parameters).OwnershipState);

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_drop_array_check", ir);
		Assert.Contains("mir_drop_active_variant", ir);
		Assert.Contains("mir_move_live_slot", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-tagged-array-");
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
	/// A complete array field survives a local whole-struct transfer.
	/// Its payload is copied through the recursive live-only loop, and
	/// the array is destroyed in reverse order before later fields.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleTransfersCompleteArrayFields(string optimization)
	{
		const string fixture = "MirEmission/CompleteArrayFieldTransport.cvl";
		using var generator = new CodeGenerator("verified-array-field", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var ir = generator.Emit(executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken), file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_moved_field_state", ir);
		Assert.Contains("mir_move_live_slot", ir);
		Assert.Contains("mir_drop_array_check", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-array-field-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
			Assert.Equal(0, Execute(Emit(fixture, false), directory.FullName, "source", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// P02 requires the parent destructor followed by the remaining
	/// verified children in declaration order, exactly once.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarMirModuleDischargesVerifiedDestructorChildren(string optimization)
	{
		const string fixture = "MirEmission/DestructorChildCleanup.cvl";
		var mir = Emit(fixture, true);
		Assert.Contains("mir_drop_field", mir);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-destructor-");
		try
		{
			Assert.Equal(0, Execute(mir, directory.FullName, "mir", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// A detached aggregate snapshot can participate in a closed callback
	/// without retaining the separately selected heap reservation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleRetainsDetachedCallbackBackingEffects(string optimization)
	{
		using var generator = new CodeGenerator("verified-detached-callback-backing", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedCallbackBackingTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

		var returns = module.Plan.Bodies.SelectMany(body => body.Graph.Blocks)
			.Select(block => block.Terminator).OfType<MirReturn>()
			.Where(ret => !ret.TransferredBackings.IsEmpty).ToArray();
		Assert.Equal(2, returns.Length);
		Assert.All(returns, ret =>
		{
			Assert.True(ret.HasExactBackingSelection);
			Assert.Single(ret.TransferredBackings);
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_lambda_environment", ir);
		Assert.Contains("mir_release_backing", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-detached-callback-backing-");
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
	/// A valid but unsupported aggregate global prevents all MIR module
	/// emission. Neither a supported root nor a source fallback may
	/// mutate LLVM before the whole-module admission completes.
	/// </summary>
	[Fact]
	public void ScalarMirModuleRejectsUnsupportedRootBeforeEmission()
	{
		using var generator = new CodeGenerator("scalar-mir-rejection", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		var original = generator.Module.PrintToString();
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity",
			System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// A generated closure or thunk body without a verified graph and proof
	/// receipt cannot be admitted as part of a complete executable module.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsUnverifiedGeneratedBody()
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		using var generator = new CodeGenerator("unverified-generated", new TargetLayout());
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target, TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext("""
			delegate int UnaryInt(int value);
			int Increment(int value) { return value + 1; }
			int main()
			{
				int offset = 5;
				UnaryInt snapshot = (value) => value + offset;
				UnaryInt group = Increment;
				return snapshot(2) + group(2) - 10;
			}
			""", "unverified-generated.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources(new List<CompilationUnitSyntax> { unit }, parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		var executable = binder.PrepareEmission(binder.LowerExecutableSources(prepared));
		var inspection = new PreparedMirInspection(binder.Context);
		var generated = Assert.Single(executable.Bodies, entry => entry.Mir is MirLoweredBody lowered
			&& (lowered.Body.LambdaOrigin is not null || lowered.Body.ForwardingThunk is not null));
		var graph = Assert.IsType<MirLoweredBody>(generated.Mir).Body;
		var unverified = graph with { GraphState = MirGraphState.Built, CleanupReceipt = null };
		var entries = executable.Bodies.Select(entry => ReferenceEquals(entry, generated)
			? entry with { Mir = new MirLoweredBody(unverified) }
			: entry).ToImmutableArray();
		var dependencies = binder.Context.InspectExecutableDependencies(executable.Functions, executable.Signatures, entries, executable.Globals, inspection);
		var coverage = PreparedModuleCoverage.Inspect(dependencies, executable.Functions, executable.Signatures, entries, executable.Globals, inspection, executable.Target);
		var altered = new PreparedExecutableCompilation(executable.Units, executable.Context, executable.HeapCleanupPlans, entries,
			executable.Globals, null, executable.Functions, executable.Signatures, executable.Delegates, dependencies, coverage);

		Assert.Throws<InvalidOperationException>(() => altered.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Verified emission detaches source semantic maps before declaring or
	/// emitting any MIR body and never restores them during code generation.
	/// </summary>
	[Fact]
	public void VerifiedEmissionNeverConsultsSourceSemanticMaps()
	{
		using var generator = new CodeGenerator("verified-detached-maps", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var conversions = executable.Context.Facts.FunctionConversions.ToArray();
		Assert.True(executable.Context.Facts.IsFrozen);
		Assert.Throws<InvalidOperationException>(() => executable.Context.FactsWriter);

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(conversions, executable.Context.Facts.FunctionConversions);
		Assert.True(generator.VerifiedSemanticMapsDetached);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Static aggregate formation has its own semantic root, even if
	/// no executable body mentions the aggregate type or storage.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleAdmitsIndependentStaticAggregateDefinitions(string optimization)
	{
		using var generator = new CodeGenerator("verified-static-root", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/UnrepresentedAggregateGlobal.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Equal(3, module.Demand.Globals.Length);
		Assert.All(module.Demand.Globals, global =>
		{
			Assert.True(global.SupportsDetachedStaticDefinition(module.PhysicalContracts));
			Assert.DoesNotContain(module.Plan.Bodies, body => body.Graph.StorageShapes.ContainsKey(global.Type.Identity));
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("@Unused", ir);
		Assert.Contains("@Nested", ir);
		Assert.Contains("@Repeated", ir);
		Assert.Contains("i32 1, i32 2", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-static-root-");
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
	/// Only retained compiler-owned allocation operations introduce the
	/// hosted runtime transport. Ordinary calls and static cleanup do not.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ScalarControlFlow.cvl", "-O0", false)]
	[InlineData("MirEmission/ScalarControlFlow.cvl", "-O3", false)]
	[InlineData("Memory/BoundHeapBody.cvl", "-O0", true)]
	[InlineData("Memory/BoundHeapBody.cvl", "-O3", true)]
	[InlineData("MirEmission/StackedOwnerSnapshots.cvl", "-O0", true)]
	[InlineData("MirEmission/StackedOwnerSnapshots.cvl", "-O3", true)]
	public void VerifiedModuleRetainsOnlyDemandedRuntime(string fixture, string optimization, bool allocation)
	{
		using var generator = new CodeGenerator("verified-runtime-demand", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

		if (allocation)
		{
			Assert.Equal(2, module.Boundaries.Runtime.Count);
			Assert.Contains("malloc", module.Boundaries.Runtime.Keys);
			Assert.Contains("free", module.Boundaries.Runtime.Keys);
			Assert.Throws<InvalidOperationException>(() => module.ValidateFreestanding());
		}
		else
		{
			Assert.Empty(module.Boundaries.Runtime);
			module.ValidateFreestanding();
		}

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Equal(allocation, ir.Contains("@malloc(", StringComparison.Ordinal));
		Assert.Equal(allocation, ir.Contains("@free(", StringComparison.Ordinal));
		Assert.DoesNotContain("@memset(", ir);
		Assert.DoesNotContain("@puts(", ir);
		Assert.DoesNotContain("@exit(", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-runtime-demand-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	[Fact]
	public void DefaultCompileNeverFallsBackAfterVerificationFailure()
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-default-no-fallback-");
		try
		{
			var path = Path.Combine(directory.FullName, "ForeignNestedBooleanStorage.cvl");
			File.Copy(TestCases.PathOf("MirEmission/ForeignNestedBooleanStorage.cvl"), path);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var check = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true);
			var compile = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: true, optLevel: "O0");
			Assert.NotEqual(0, check);
			Assert.NotEqual(0, compile);
			Assert.Empty(Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories));
			Assert.False(File.Exists(Path.Combine(directory.FullName, "ForeignNestedBooleanStorage.ir")));
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// The native caller passes two pointers separated by a scalar. The
	/// legacy checked policy rejects either null even if the body never
	/// dereferences it. Unchecked entry preserves the original result.
	/// </summary>
	[Theory]
	[InlineData("-O0", false, false, false)]
	[InlineData("-O3", false, true, true)]
	[InlineData("-O0", true, false, false)]
	[InlineData("-O3", true, false, false)]
	[InlineData("-O0", true, true, false)]
	[InlineData("-O3", true, false, true)]
	[InlineData("-O3", true, true, true)]
	public void VerifiedModuleExecutesCheckedNativeEntry(string optimization, bool checkedFfiBounds, bool firstNull, bool lastNull)
	{
		using var generator = new CodeGenerator("verified-checked-entry", new TargetLayout(), checkedFfiBounds: checkedFfiBounds);
		var (executable, file) = Prepare("MirEmission/CheckedNativeEntry.cvl", generator);
		var module = executable.GetVerifiedModule(checkedFfiBounds, cancellationToken: TestContext.Current.CancellationToken);
		if (checkedFfiBounds)
		{
			var entry = Assert.Single(module.CheckedFfiEntries);
			Assert.Equal(new[] { 0, 2 }, entry.Value.ToArray());
			Assert.Same(Assert.Single(module.Boundaries.Exports).Value.Graph, entry.Key);
		}
		else
		{
			Assert.Empty(module.CheckedFfiEntries);
		}

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Equal(checkedFfiBounds, ir.Contains("mir_ffi_trap", StringComparison.Ordinal));
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-checked-native-entry-");
		try
		{
			var nativeSource = Path.Combine(directory.FullName, "caller.c");
			var first = firstNull ? "0" : "&value";
			var last = lastNull ? "0" : "&value";
			File.WriteAllText(nativeSource, "extern int checked_entry(int*, int, int*);\n"
				+ "int main(void) { int value = 1; return checked_entry(" + first + ", 42, " + last + ") == 42 ? 0 : 1; }\n");
			var result = Execute(ir, directory.FullName, "verified", optimization, nativeSource);
			if (checkedFfiBounds && (firstNull || lastNull))
			{
				Assert.NotEqual(0, result.ExitCode);
				Assert.NotEqual(1, result.ExitCode);
			}
			else
			{
				Assert.Equal(0, result.ExitCode);
			}
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Verified emission rejects a changed resource contract even when
	/// the structure's physical field map and size have not changed.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsChangedDestructorContractBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-destructor-revision", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedStructTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		var structure = executable.Context.StructTypes.Values.Single(type => type.Name == "Packet");

		structure.HasDestructor = true;

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// Equal physical delegate storage does not allow a different
	/// logical signature to replace an already captured shape.
	/// </summary>
	[Fact]
	public void PreparedTypeRevisionMatchesFrozenLogicalDelegateShape()
	{
		var callable = new DelegateTypeSymbol("Callback", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)], [], [], false, null);
		var revision = PreparedPhysicalTypeRevision.Capture(callable);
		var original = new HirDelegateShape(callable.Identity, TypeSymbol.Int.Identity, [TypeSymbol.Int.Identity]);
		var changed = original with { ReturnType = TypeSymbol.UInt.Identity };

		Assert.True(revision.MatchesShape(original));
		Assert.False(revision.MatchesShape(changed));

		callable.CompleteSignature(TypeSymbol.UInt, callable.Parameters);

		Assert.True(revision.MatchesShape(original));
		Assert.False(revision.MatchesShape(changed));
		Assert.False(revision.Matches(callable));
	}

	/// <summary>
	/// The exact package storage definition demand belongs to the
	/// issued capability, not to a later emitter configuration.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsChangedDefinitionDemand()
	{
		using var producer = new CodeGenerator("verified-producer", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", producer);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		using var consumer = new CodeGenerator("verified-consumer", new TargetLayout(),
			definedGlobalNames: new HashSet<string>(StringComparer.Ordinal));
		var original = consumer.Module.PrintToString();

		Assert.Throws<InvalidOperationException>(() => consumer.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, consumer.Module.PrintToString());
	}

}

