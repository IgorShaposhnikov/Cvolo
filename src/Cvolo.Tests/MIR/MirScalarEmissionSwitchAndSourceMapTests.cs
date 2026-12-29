using Cvolo.Analysis;
using Cvolo.Analysis.MIR;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Strategies;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;
using ReflectionBindingFlags = System.Reflection.BindingFlags;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionSwitchAndSourceMapTests : MirScalarEmissionTestBase
{
	/// <summary>
	/// Ordered enum dispatch retains aliases and actual physical edge
	/// predecessors; a borrowed NPO observes its reference word.
	/// Independently specified native outcomes cover both representations.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/EnumAliasSwitchTransport.cvl", "-O0", false, "mir_enum_alias_match")]
	[InlineData("MirEmission/EnumAliasSwitchTransport.cvl", "-O3", false, "mir_enum_alias_match")]
	[InlineData("MirEmission/BorrowedNullableReferenceSwitch.cvl", "-O0", true, "mir_npo_ref_value")]
	[InlineData("MirEmission/BorrowedNullableReferenceSwitch.cvl", "-O3", true, "mir_npo_ref_value")]
	public void VerifiedModuleRealizesExactSwitchControl(string fixture, string optimization, bool includeTaggedBase, string opcode)
	{
		using var generator = new CodeGenerator("verified-switch-control", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator, includeTaggedBase: includeTaggedBase);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var switches = module.Plan.Bodies.SelectMany(body => body.Control.Switches.Values).ToArray();
		Assert.NotEmpty(switches);
		Assert.All(module.Plan.Bodies, body => Assert.True(body.Control.MatchesGraph(body.Graph)));

		if (includeTaggedBase)
		{
			Assert.Contains(switches, selection => selection.Kind == MirPhysicalDiscriminatorKind.NullableReference && selection.Borrowed);
		}
		else
		{
			Assert.Contains(switches, selection => selection.RequiresOrderedComparison && selection.Borrowed);
			Assert.Contains(switches, selection => selection.RequiresOrderedComparison && !selection.Borrowed);
			foreach (var body in module.Plan.Bodies)
			{
				foreach (var block in body.Graph.Blocks.Where(block => block.Terminator is MirSwitch dispatch
					&& body.Control.Switches[dispatch].RequiresOrderedComparison))
				{
					var routes = body.Control.Edges.Where(route => route.Source == block.Id).ToArray();
					Assert.Equal(MirControlFlow.Successors(block.Terminator).Count(), routes.Length);
					Assert.All(routes, route => Assert.True(route.RequiresBlock));
				}
			}
		}

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains(opcode, ir);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-exact-switch-");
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
	/// Both full and partial callers select the same concrete generic
	/// transport. Another element layout gets a different ABI identity.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleRetainsConcreteGenericArrayTransport(string optimization)
	{
		using var generator = new CodeGenerator("verified-generic-array", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/GenericPartialArrayTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var relays = module.Plan.Bodies.Where(body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null)).ToArray();
		Assert.Equal(2, relays.Length);
		Assert.NotEqual(relays[0].Abi.Identity, relays[1].Abi.Identity);
		Assert.All(relays, relay =>
		{
			Assert.Equal(2, relay.Abi.Return.OwnershipState!.Extent);
			Assert.Equal(relay.Abi.Return.OwnershipState, Assert.Single(relay.Abi.Parameters).OwnershipState);
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_move_live_slot", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-generic-array-");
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
	/// The direct array ABI remains one bit per complete element even
	/// when an extracted element has its own recursive field state.
	/// The native trace distinguishes old-slot cleanup, partial transfer
	/// and reverse array / forward struct destruction order.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleTransfersCompositeArrayElements(string optimization)
	{
		const string fixture = "MirEmission/CompositeArrayOwnerTransport.cvl";
		using var generator = new CodeGenerator("verified-composite-array", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var forward = Assert.Single(module.Plan.Bodies, body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null));
		Assert.Equal(3, forward.Abi.Return.OwnershipState!.Extent);
		Assert.Equal(forward.Abi.Return.OwnershipState, Assert.Single(forward.Abi.Parameters).OwnershipState);

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_moved_whole_element", ir);
		Assert.Contains("mir_owner_slot", ir);
		Assert.Contains("mir_drop_array_check", ir);
		Assert.Contains("mir_drop_field", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-composite-array-");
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
	/// Each generated body executes its own issued MIR, while the
	/// nominal callable retains its selected context and invocation ABI.
	/// </summary>
	[Theory]
	[InlineData("Delegates/BoundDelegateCalls.cvl", "-O0", "mir_delegate_call")]
	[InlineData("Delegates/BoundDelegateCalls.cvl", "-O3", "mir_delegate_call")]
	[InlineData("Delegates/BoundMethodHir.cvl", "-O0", "mir_context_word")]
	[InlineData("Delegates/BoundMethodHir.cvl", "-O3", "mir_context_word")]
	[InlineData("Delegates/BoundLambdaBodies.cvl", "-O0", "mir_lambda_environment")]
	[InlineData("Delegates/BoundLambdaBodies.cvl", "-O3", "mir_lambda_environment")]
	[InlineData("MirEmission/DetachedAggregateLambdaCaptures.cvl", "-O0", "mir_capture_init")]
	[InlineData("MirEmission/DetachedAggregateLambdaCaptures.cvl", "-O3", "mir_capture_init")]
	[InlineData("Delegates/BoundNativeDelegate.cvl", "-O0", "mir_native_call")]
	[InlineData("Delegates/BoundNativeDelegate.cvl", "-O3", "mir_native_call")]
	[InlineData("MirEmission/StaticAndAggregateDelegateTransport.cvl", "-O0", "mir_delegate_call")]
	[InlineData("MirEmission/StaticAndAggregateDelegateTransport.cvl", "-O3", "mir_delegate_call")]
	[InlineData("Delegates/BoundLambdaCaptureIdentity.cvl", "-O0", "mir_lambda_environment")]
	[InlineData("Delegates/BoundLambdaCaptureIdentity.cvl", "-O3", "mir_lambda_environment")]
	[InlineData("MirEmission/OptionalDelegateTransport.cvl", "-O0", "mir_delegate_call", true)]
	[InlineData("MirEmission/OptionalDelegateTransport.cvl", "-O3", "mir_delegate_call", true)]
	public void ScalarMirModuleRealizesGeneratedCallables(string fixture, string optimization, string opcode, bool includeTaggedBase = false)
	{
		var mir = Emit(fixture, true, includeTaggedBase);
		Assert.Contains(opcode, mir);
		var legacy = Emit(fixture, false, includeTaggedBase);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-delegate-");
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
	/// Source paths with conflicting contents cannot acquire fabricated
	/// line numbers, and later source registrations cannot change a map.
	/// </summary>
	[Fact]
	public void VerifiedDebugSourceMapRetainsExactCoordinates()
	{
		const string path = "debug-origin.cvl";
		var source = new CompilationContext("first\nsecond\n", path);
		var map = new Cvolo.Analysis.MIR.MirDebugSources([source]);
		var revision = new Cvolo.Analysis.HIR.HirSnapshotRevision(new object());
		var origin = Cvolo.Analysis.HIR.HirOrigin.Written(path, revision, new TextSpan(7, 2));
		Assert.True(map.TryResolve(origin, out var location));
		Assert.Equal(2u, location.Line);
		Assert.Equal(2u, location.Column);
		Assert.False(map.TryResolve(Cvolo.Analysis.HIR.HirOrigin.Written(path, revision, new TextSpan(100, 0)), out _));
		var ambiguous = new Cvolo.Analysis.MIR.MirDebugSources([source, new CompilationContext("other", path)]);
		Assert.False(ambiguous.TryResolve(origin, out _));
		Assert.True(map.TryResolve(origin, out var repeated));
		Assert.Equal(location, repeated);
	}

	/// <summary>
	/// Final native mappings are a separate requirement from semantic
	/// verification. Missing or extra bindings cannot form a link plan.
	/// </summary>
	[Fact]
	public void VerifiedLinkPlanRequiresExactNativeBindings()
	{
		using var generator = new CodeGenerator("verified-link", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/VerifiedForeignGlobals.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var native = new NativeLinkInput("native", null, "native", NativeLinkInput.ApplicationOrigin);
		Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], []));
		Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], [native, native]));
		Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], [native with { FullPath = "extra" }]));
		var plan = VerifiedLinkPlan.Create(module, [], [native]);
		Assert.Equal(native, Assert.Single(plan.NativeBindings));
		Assert.Empty(plan.GetVerifiedBitcodePaths());
		executable.Context.NativeLibraries.Clear();
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Empty(plan.GetVerifiedBitcodePaths());
	}

	/// <summary>
	/// The verified native storage interface reads and writes the actual
	/// C implementation at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleExecutesForeignStorage(string optimization)
	{
		using var generator = new CodeGenerator("verified-foreign-storage", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/VerifiedForeignGlobals.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Equal(8, module.Boundaries.ForeignGlobals.Count);
		var unused = Assert.Single(module.Boundaries.ForeignGlobals.Values, receipt => receipt.Declaration.NativeName == "native_unused");
		Assert.True(unused.Declaration.SupportsIndependentForeignDeclaration(module.PhysicalContracts));
		Assert.DoesNotContain(module.Plan.Bodies, body => body.Graph.StorageShapes.ContainsKey(unused.Declaration.Type.Identity));
		Assert.All(module.Boundaries.ForeignGlobals.Values, receipt =>
		{
			Assert.False(receipt.Declaration.DefinesStorage);
			Assert.NotNull(receipt.Physical.Layout);
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("@native_counter = external global i32", ir);
		Assert.Contains("@native_flag = external global i8", ir);
		Assert.Contains("@native_pair = external global", ir);
		Assert.Contains("@native_values = external global [2 x i32]", ir);
		Assert.Contains("@native_number = external global", ir);
		Assert.Contains("@native_unused = external global", ir);
		Assert.Contains("mir_foreign_bool_read", ir);
		Assert.Contains("mir_foreign_bool_store", ir);
		Assert.Contains("@native_pointer = external global ptr", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-foreign-");
		try
		{
			var result = Execute(ir, directory.FullName, "verified-foreign", optimization,
				TestCases.PathOf("MirEmission/Fixtures/verified_globals.c"));
			Assert.Equal(0, result.ExitCode);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// A selected compiled dependency is not replaceable by an equal API
	/// or a different implementation with the same package version.
	/// </summary>
	[Fact]
	public void VerifiedPackageClosureRejectsChangedTransitiveImplementation()
	{
		var triple = TargetTriple.HostTriple();
		var leaf = new PackageImplementationInput("Leaf", "1.0.0", new string('a', 64), new string('b', 64), triple, IntPtr.Size);
		var middle = leaf with { PackageId = "Middle", ArchiveFingerprint = new string('c', 64) };
		var root = leaf with { PackageId = "Root", ArchiveFingerprint = new string('d', 64) };
		var leafReceipt = Receipt(leaf, []);
		var middleReceipt = Receipt(middle, [leaf]);
		var rootReceipt = Receipt(root, [middle]);

		PackageArtifactAuthorization.ValidateClosure([rootReceipt, middleReceipt, leafReceipt]);
		Assert.Throws<InvalidOperationException>(() => PackageArtifactAuthorization.ValidateClosure([rootReceipt, middleReceipt]));
		Assert.Throws<InvalidOperationException>(() => PackageArtifactAuthorization.ValidateClosure(
			[rootReceipt, middleReceipt, Receipt(leaf with { BitcodeFingerprint = new string('e', 64) }, [])]));
		Assert.Throws<InvalidOperationException>(() => PackageArtifactAuthorization.ValidateClosure(
			[rootReceipt, middleReceipt, Receipt(leaf with { ArchiveFingerprint = new string('f', 64) }, [])]));
		Assert.Throws<InvalidOperationException>(() => PackageArtifactAuthorization.ValidateClosure([Receipt(root, [root])]));
		Assert.Throws<InvalidOperationException>(() => PackageArtifactAuthorization.ValidateClosure([rootReceipt, rootReceipt]));

		static PackageArtifactAuthorization Receipt(PackageImplementationInput input, IReadOnlyList<PackageImplementationInput> dependencies)
		{
			return new PackageArtifactAuthorization(input, "api", new Dictionary<string, string>(), [],
				new Dictionary<string, PackageStructInterface>(), new Dictionary<string, string>(), dependencies, false);
		}
	}

	/// <summary>
	/// A different triple or data layout cannot reuse a verified module,
	/// even if the pointer width happens to agree.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsWrongTargetBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-target", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		var native = generator.Module;
		var target = native.Target;
		var layout = native.DataLayout;
		try
		{
			native.Target = target + "-different";
			var wrong = native.PrintToString();
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(wrong, native.PrintToString());

			native.Target = target;
			native.DataLayout = layout + "-i24:32";
			wrong = native.PrintToString();
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(wrong, native.PrintToString());
		}
		finally
		{
			native.Target = target;
			native.DataLayout = layout;
		}

		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// Changing the aggregate declaration schedule cannot reuse a
	/// capability issued before that change, even if the type object
	/// and its concrete layout are unchanged.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsChangedAggregateScheduleBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-aggregate-schedule", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/StaticAndAggregateDelegateTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		var type = executable.Context.StructTypes.Values.First(candidate => !executable.Context.CompileTimeOnlyBuiltinTypes.Contains(candidate.Name)
			&& !executable.Context.GenericStructTemplates.ContainsKey(candidate.Name));

		executable.Context.CompileTimeOnlyBuiltinTypes.Add(type.Name);

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
	}

	/// <summary>
	/// Frozen delegate invocation and target snapshots cannot change after
	/// binding; the issued module retains the same verified selection.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void FrozenDelegateFactsRejectChangedInvocationBinding(bool target)
	{
		using var generator = new CodeGenerator("verified-delegate-binding", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/StaticAndAggregateDelegateTransport.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		Assert.NotEmpty(executable.Context.Facts.DelegateCalls);
		var calls = executable.Context.Facts.DelegateCalls.ToArray();
		var targets = executable.Context.Facts.DelegateTargets.ToArray();
		Assert.True(executable.Context.Facts.IsFrozen);
		if (target)
		{
			var call = executable.Context.Facts.DelegateCalls.Keys.First();
			Assert.Throws<InvalidOperationException>(() => executable.Context.FactsWriter.DelegateTargets[call] = "$changed_target");
		}
		else
		{
			Assert.Throws<InvalidOperationException>(() => executable.Context.FactsWriter.DelegateCalls.Clear());
		}

		Assert.Equal(calls, executable.Context.Facts.DelegateCalls);
		Assert.Equal(targets, executable.Context.Facts.DelegateTargets);
		Assert.Same(module, executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
	}

	/// <summary>
	/// Outputs from both legacy-named callers now share the single verified
	/// MIR pipeline; no production fallback exists behind the helper.
	/// </summary>
	[Fact]
	public void ScalarEmissionHelperHasNoLegacyFallback()
	{
		var mir = Emit("MirEmission/ScalarControlFlow.cvl", true);
		var second = Emit("MirEmission/ScalarControlFlow.cvl", false);
		Assert.Contains("mir_prologue", mir, StringComparison.Ordinal);
		Assert.Contains("mir_prologue", second, StringComparison.Ordinal);
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity", ReflectionBindingFlags.Instance |
			ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Public));
	}

}

