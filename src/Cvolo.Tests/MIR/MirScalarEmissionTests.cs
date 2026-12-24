using System.Collections.Immutable;
using System.Diagnostics;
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
using Cvolo.Projects;
using Cvolo.Strategies;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;
using ReflectionBindingFlags = System.Reflection.BindingFlags;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionTests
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
		var module = executable.GetVerifiedModule();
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

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
	}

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
		var graph = executable.GetVerifiedModule().Plan.Bodies.First(body => body.WholeLiveReplacements.Keys.Any(operation => operation is MirBeginReplacement)).Graph;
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
	/// Parameter-relative return facts and copied callback target proofs
	/// remain analysis-only. The actual reference and callable ABIs
	/// execute the same independent expected results on both emitters.
	/// </summary>
	[Theory]
	[InlineData("Provenance/BoundReturnedOrigins.cvl", "-O0")]
	[InlineData("Provenance/BoundReturnedOrigins.cvl", "-O3")]
	[InlineData("Delegates/BoundCopiedCallbackEffects.cvl", "-O0")]
	[InlineData("Delegates/BoundCopiedCallbackEffects.cvl", "-O3")]
	public void VerifiedModuleRealizesReturnedOriginsAndCopiedCallbacks(string fixture, string optimization)
	{
		var mir = Emit(fixture, true);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-return-origins-");
		try
		{
			Assert.Equal(0, Execute(mir, directory.FullName, "verified", optimization).ExitCode);
			Assert.Equal(0, Execute(legacy, directory.FullName, "source", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Independent normal results cover floating conversion boundaries,
	/// mixed arithmetic, signed zero, and declaration-bound defaults.
	/// Inspect the unoptimized physical form before linking both routes.
	/// </summary>
	[Theory]
	[InlineData("NumericConversions/BoundMirNumericDomains.cvl", "-O0", "fptosi")]
	[InlineData("NumericConversions/BoundMirNumericDomains.cvl", "-O3", "fptosi")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeValid.cvl", "-O0", "fptoui")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeValid.cvl", "-O3", "fptoui")]
	[InlineData("DefaultFunctionParameters/ScalarBoundBody.cvl", "-O0", "call i32")]
	[InlineData("DefaultFunctionParameters/ScalarBoundBody.cvl", "-O3", "call i32")]
	[InlineData("MirEmission/ScalarFloatingDefaults.cvl", "-O0", "fneg")]
	[InlineData("MirEmission/ScalarFloatingDefaults.cvl", "-O3", "fneg")]
	public void ScalarMirModuleRealizesNumericDefaultsAndConversions(string fixture, string optimization, string opcode)
	{
		var mir = Emit(fixture, true);
		Assert.Contains(opcode, mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-numeric-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A nested detached struct crosses value ABI boundaries and uses
	/// the physical field permutation rather than declaration ordinals.
	/// Native execution independently checks the values after mutation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarMirModuleRealizesDetachedStructTransport(string optimization)
	{
		const string fixture = "MirEmission/DetachedStructTransport.cvl";
		var mir = Emit(fixture, true);
		Assert.Contains("insertvalue", mir);
		Assert.Contains("getelementptr", mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-struct-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(baseline.StdOut, result.StdOut);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Detached fixed arrays use checked local storage; enum values cross the internal ABI.
	/// Independently specified results cover wide flags, switch dispatch,
	/// dynamic indexing and the array induction edge.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/DetachedEnumArrayTransport.cvl", "-O0")]
	[InlineData("MirEmission/DetachedEnumArrayTransport.cvl", "-O3")]
	public void ScalarMirModuleRealizesEnumAndArrayTransport(string fixture, string optimization)
	{
		var mir = Emit(fixture, true);
		Assert.Contains("switch i8", mir);
		Assert.Contains("getelementptr", mir);
		Assert.Contains("icmp ult", mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-array-");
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
			directory.Delete(recursive: true);
		}
	}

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
		var module = executable.GetVerifiedModule();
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

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var formations = module.Plan.Bodies.SelectMany(body => body.Graph.Blocks
			.SelectMany(block => block.Instructions).OfType<MirFormDefault>()
			.Select(formation => (body.Graph, Formation: formation))).ToArray();
		Assert.Contains(formations, entry => entry.Graph.StorageShapes.GetValueOrDefault(entry.Formation.Type) is HirArrayShape
			&& MirTypeContracts.IsOwned(entry.Formation.Type, entry.Graph.StorageShapes));
		Assert.Contains(formations, entry => entry.Graph.StorageShapes.GetValueOrDefault(entry.Formation.Type) is HirStructShape
			&& MirTypeContracts.IsOwned(entry.Formation.Type, entry.Graph.StorageShapes));
		Assert.All(formations.Where(entry => MirTypeContracts.IsOwned(entry.Formation.Type, entry.Graph.StorageShapes)),
			entry => Assert.True(HirDefaultRecipe.FormsWithoutActiveResources(entry.Formation.Type, entry.Graph.StorageShapes)));

		var ir = generator.Emit(module, file);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-owning-defaults-");
		try
		{
			var result = Execute(ir, directory.FullName, "mir", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Empty(result.StdOut);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Default recipes stop at absent Option payloads. A resource
	/// itself or a container with an active resource field has no
	/// structural default even when every byte can be zeroed.
	/// </summary>
	[Fact]
	public void DefaultRecipeRejectsActiveResourceFormation()
	{
		var resource = new StructTypeSymbol("Resource", [new StructFieldSymbol("Id", TypeSymbol.Int)]);
		var option = new UnionTypeSymbol("Option", [new UnionFieldSymbol("Some", resource, false), new UnionFieldSymbol("None", TypeSymbol.Void, true)]);
		var container = new StructTypeSymbol("Container", [new StructFieldSymbol("Item", resource)]);
		var empty = new StructTypeSymbol("EmptyContainer", [new StructFieldSymbol("Item", option)]);
		var shapes = new Dictionary<TypeIdentity, HirStorageShape>
		{
			[resource.Identity] = new HirStructShape(resource.Identity, [new HirStorageField("Id", TypeSymbol.Int.Identity)])
			{
				Destructor = TypeIdentity.NewDeclaration()
			},
			[option.Identity] = new HirOptionShape(option.Identity, resource.Identity, 0, 1),
			[container.Identity] = new HirStructShape(container.Identity, [new HirStorageField("Item", resource.Identity)]),
			[empty.Identity] = new HirStructShape(empty.Identity, [new HirStorageField("Item", option.Identity)])
		};

		Assert.False(HirDefaultRecipe.FormsWithoutActiveResources(resource.Identity, shapes));
		Assert.False(HirDefaultRecipe.FormsWithoutActiveResources(container.Identity, shapes));
		Assert.True(HirDefaultRecipe.FormsWithoutActiveResources(option.Identity, shapes));
		Assert.True(HirDefaultRecipe.FormsWithoutActiveResources(empty.Identity, shapes));
	}

	/// <summary>
	/// A physical edge inventory belongs to its exact graph revision,
	/// not to another graph with an equal signature and case values.
	/// </summary>
	[Fact]
	public void PhysicalControlPlanRejectsCopiedGraph()
	{
		using var generator = new CodeGenerator("verified-control-identity", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		var body = module.Plan.Bodies.First(candidate => !candidate.Control.Edges.IsEmpty);
		var copy = body.Graph with { };

		Assert.NotSame(body.Graph, copy);
		Assert.True(body.Control.MatchesGraph(body.Graph));
		Assert.False(body.Control.MatchesGraph(copy));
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// The existing semantic fixtures independently check tagged values,
	/// lazy fallback, active payload promotion and Result error branches.
	/// Both native routes consume actual SDK declarations.
	/// </summary>
	[Theory]
	[InlineData("Unions/BoundUnionDispatch.cvl", "-O0")]
	[InlineData("Unions/BoundUnionDispatch.cvl", "-O3")]
	[InlineData("Unions/BoundReferenceSwitch.cvl", "-O0")]
	[InlineData("Unions/BoundReferenceSwitch.cvl", "-O3")]
	[InlineData("Coalesce/BoundFallback/BoundFallback.cvl", "-O0")]
	[InlineData("Coalesce/BoundFallback/BoundFallback.cvl", "-O3")]
	[InlineData("Coalesce/BoundNpoFallback/BoundNpoFallback.cvl", "-O0")]
	[InlineData("Coalesce/BoundNpoFallback/BoundNpoFallback.cvl", "-O3")]
	[InlineData("TryCatch/BoundResultBody.cvl", "-O0")]
	[InlineData("TryCatch/BoundResultBody.cvl", "-O3")]
	[InlineData("MirEmission/TaggedEnumAndDefaults.cvl", "-O0")]
	[InlineData("MirEmission/TaggedEnumAndDefaults.cvl", "-O3")]
	public void ScalarMirModuleRealizesTaggedValues(string fixture, string optimization)
	{
		var mir = Emit(fixture, true, includeTaggedBase: true);
		Assert.Contains(fixture.Contains("BoundNpoFallback", StringComparison.Ordinal) ? "mir_npo_tag" : "mir_tag", mir);
		var legacy = Emit(fixture, false, includeTaggedBase: true);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-tagged-");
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Verified heap backing cleanup is edge-specific, and cleanup
	/// actions retain staged results across ordinary and counted routes.
	/// </summary>
	[Theory]
	[InlineData("Memory/BoundHeapBody.cvl", "-O0", "mir_release_backing")]
	[InlineData("Memory/BoundHeapBody.cvl", "-O3", "mir_release_backing")]
	[InlineData("Memory/BoundHeapLoops.cvl", "-O0", "mir_release_backing")]
	[InlineData("Memory/BoundHeapLoops.cvl", "-O3", "mir_release_backing")]
	[InlineData("MirEmission/CleanupRoutesAndSnapshots.cvl", "-O0", "mir_cleanup_staged")]
	[InlineData("MirEmission/CleanupRoutesAndSnapshots.cvl", "-O3", "mir_cleanup_staged")]
	[InlineData("MirEmission/FinallyStagedReturn.cvl", "-O0", "mir_cleanup_staged", true)]
	[InlineData("MirEmission/FinallyStagedReturn.cvl", "-O3", "mir_cleanup_staged", true)]
	public void ScalarMirModuleRealizesCleanupRoutes(string fixture, string optimization, string opcode, bool includeTaggedBase = false)
	{
		var mir = Emit(fixture, true, includeTaggedBase);
		Assert.Contains(opcode, mir);
		if (fixture.StartsWith("Memory/", StringComparison.Ordinal))
			Assert.Contains("call void @free", mir);

		var legacy = Emit(fixture, false, includeTaggedBase);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-cleanup-");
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
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// The direct partial-array ABI transports one lifetime bit per
	/// resource whose remaining fields are detached nested values.
	/// No extra state is added to the public object layout.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleTransfersArraysOfDetachedPayloadOwners(string optimization)
	{
		const string fixture = "MirEmission/DetachedPayloadArrayOwners.cvl";
		using var generator = new CodeGenerator("verified-detached-owner-payload", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule();
		var forward = Assert.Single(module.Plan.Bodies, body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null));
		Assert.Equal(3, forward.Abi.Return.OwnershipState!.Extent);
		Assert.Equal(forward.Abi.Return.OwnershipState, Assert.Single(forward.Abi.Parameters).OwnershipState);
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_move_live_slot", ir);
		Assert.Contains("mir_drop_array_check", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-detached-owner-payload-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var forward = Assert.Single(module.Plan.Bodies, body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null));
		Assert.Equal(4, forward.Abi.Return.OwnershipState!.Extent);
		Assert.Equal(forward.Abi.Return.OwnershipState, Assert.Single(forward.Abi.Parameters).OwnershipState);

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var relays = module.Plan.Bodies.Where(body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null)).ToArray();
		Assert.Equal(2, relays.Length);
		Assert.NotEqual(relays[0].Abi.Identity, relays[1].Abi.Identity);
		Assert.All(relays, relay =>
		{
			Assert.Equal(2, relay.Abi.Return.OwnershipState!.Extent);
			Assert.Equal(relay.Abi.Return.OwnershipState, Assert.Single(relay.Abi.Parameters).OwnershipState);
		});

		var ir = generator.Emit(module, file);
		Assert.Contains("mir_move_live_slot", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-generic-array-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Local partial struct moves must preserve the actual nested
	/// field mask across declaration and replacement, without changing
	/// the public or callable struct representation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleTransportsPartialStructState(string optimization)
	{
		const string fixture = "MirEmission/PartialStructOwnerTransport.cvl";
		using var generator = new CodeGenerator("verified-partial-struct", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule();
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_moved_field_state", ir);
		Assert.Contains("mir_moved_field_payload", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-partial-struct-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
			Assert.Equal(0, Execute(Emit(fixture, false), directory.FullName, "source", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var ir = generator.Emit(executable.GetVerifiedModule(), file);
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
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var forward = Assert.Single(module.Plan.Bodies, body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null));
		Assert.Equal(3, forward.Abi.Return.OwnershipState!.Extent);
		Assert.Equal(forward.Abi.Return.OwnershipState, Assert.Single(forward.Abi.Parameters).OwnershipState);

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Mixed detached metadata and opaque tagged fields use the same
	/// declaration-order state on both paths. A tagged array payload
	/// and a custom destructor child array retain whole-live cleanup.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/MixedCompositeOwnerTransport.cvl", "-O0", "mir_field_state")]
	[InlineData("MirEmission/MixedCompositeOwnerTransport.cvl", "-O3", "mir_field_state")]
	[InlineData("MirEmission/WholeTaggedArrayPayload.cvl", "-O0", "mir_drop_array_check")]
	[InlineData("MirEmission/WholeTaggedArrayPayload.cvl", "-O3", "mir_drop_array_check")]
	[InlineData("MirEmission/WholeDestructorArrayChild.cvl", "-O0", "mir_drop_array_check")]
	[InlineData("MirEmission/WholeDestructorArrayChild.cvl", "-O3", "mir_drop_array_check")]
	public void VerifiedModuleRealizesMixedAndNestedWholeOwners(string fixture, string optimization, string operation)
	{
		using var generator = new CodeGenerator("verified-nested-whole-owner", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var ir = generator.Emit(executable.GetVerifiedModule(), file);
		Assert.Contains(operation, ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-nested-whole-owner-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
			Assert.Equal(0, Execute(Emit(fixture, false), directory.FullName, "source", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// The selected callable and native ABI preserve receivers,
	/// constructor destinations, raw addresses and variadic promotions.
	/// </summary>
	[Theory]
	[InlineData("Objects/BoundConstructorCalls.cvl", "-O0", true, "mir_constructed")]
	[InlineData("Objects/BoundConstructorCalls.cvl", "-O3", true, "mir_constructed")]
	[InlineData("Objects/BoundMirConstructorReplacement.cvl", "-O0", false, "mir_destroy_owner")]
	[InlineData("Objects/BoundMirConstructorReplacement.cvl", "-O3", false, "mir_destroy_owner")]
	[InlineData("UnsafeCAbi/BoundNativeCalls.cvl", "-O0", false, "mir_native_call")]
	[InlineData("UnsafeCAbi/BoundNativeCalls.cvl", "-O3", false, "mir_native_call")]
	[InlineData("UnsafeCAbi/BoundVariadicCalls.cvl", "-O0", false, "@printf")]
	[InlineData("UnsafeCAbi/BoundVariadicCalls.cvl", "-O3", false, "@printf")]
	[InlineData("UnsafeCAbi/NativeAggregateRoundtrip.cvl", "-O0", false, "mir_native_value")]
	[InlineData("UnsafeCAbi/NativeAggregateRoundtrip.cvl", "-O3", false, "mir_native_value")]
	[InlineData("UnsafeCAbi/RawUnionOverlap.cvl", "-O0", false, "mir_raw_union")]
	[InlineData("UnsafeCAbi/RawUnionOverlap.cvl", "-O3", false, "mir_raw_union")]
	[InlineData("MirEmission/RawPointerTransport.cvl", "-O0", false, "mir_raw_add")]
	[InlineData("MirEmission/RawPointerTransport.cvl", "-O3", false, "mir_raw_add")]
	public void ScalarMirModuleRealizesCallableTransport(string fixture, string optimization, bool includeTaggedBase, string opcode)
	{
		var mir = Emit(fixture, true, includeTaggedBase);
		Assert.Contains(opcode, mir);
		var legacy = Emit(fixture, false, includeTaggedBase);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-callable-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.Equal(0, result.ExitCode);
			Assert.Equal(0, baseline.ExitCode);
			Assert.Equal(baseline.StdOut, result.StdOut);
			if (fixture.Contains("BoundVariadicCalls", StringComparison.Ordinal))
				Assert.Equal("1 A 7!", result.StdOut);
		}
		finally
		{
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();

		var returned = Assert.Single(module.Plan.Bodies.SelectMany(body => body.Graph.Blocks)
			.Select(block => block.Terminator).OfType<MirReturn>()
			.Where(ret => !ret.TransferredBackings.IsEmpty));
		Assert.True(returned.HasExactBackingSelection);
		Assert.Equal(2, returned.TransferredBackings.Length);
		Assert.Equal(2, returned.TransferredBackings.Distinct().Count());

		var ir = generator.Emit(module, file);
		Assert.Contains("mir_release_backing", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-readonly-descriptor-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();

		var returns = module.Plan.Bodies.SelectMany(body => body.Graph.Blocks)
			.Select(block => block.Terminator).OfType<MirReturn>()
			.Where(ret => !ret.TransferredBackings.IsEmpty).ToArray();
		Assert.Equal(2, returns.Length);
		Assert.All(returns, ret =>
		{
			Assert.True(ret.HasExactBackingSelection);
			Assert.Single(ret.TransferredBackings);
		});

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Numeric domain and bounds failures must terminate in the native process,
	/// not execute an invalid divide or return a manufactured value.
	/// Short-circuit success is covered by the normal control fixture.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/CapturedZeroSizeConflict.cvl", "-O0")]
	[InlineData("MirEmission/CapturedZeroSizeConflict.cvl", "-O3")]
	[InlineData("MirEmission/SliceWideBoundsTrap.cvl", "-O0")]
	[InlineData("MirEmission/SliceWideBoundsTrap.cvl", "-O3")]
	[InlineData("MirEmission/DetachedArrayBoundsTrap.cvl", "-O0")]
	[InlineData("MirEmission/DetachedArrayBoundsTrap.cvl", "-O3")]
	[InlineData("MirEmission/ScalarDivisionTrap.cvl", "-O0")]
	[InlineData("MirEmission/ScalarDivisionTrap.cvl", "-O3")]
	[InlineData("MirEmission/ScalarShiftTrap.cvl", "-O0")]
	[InlineData("MirEmission/ScalarShiftTrap.cvl", "-O3")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeNaN.cvl", "-O0")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeNaN.cvl", "-O3")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeOverflow.cvl", "-O0")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeOverflow.cvl", "-O3")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeUnsignedReject.cvl", "-O0")]
	[InlineData("NumericConversions/FloatingToIntegerRuntimeUnsignedReject.cvl", "-O3")]
	public void ScalarMirModuleRetainsFatalNumericGuards(string fixture, string optimization)
	{
		var mir = Emit(fixture, true);
		Assert.Contains("call void @llvm.trap()", mir);
		var legacy = Emit(fixture, false);
		var directory = Directory.CreateTempSubdirectory("cvolo-mir-trap-");
		try
		{
			var result = Execute(mir, directory.FullName, "mir", optimization);
			var baseline = Execute(legacy, directory.FullName, "source", optimization);
			Assert.NotEqual(0, baseline.ExitCode);
			Assert.Equal(baseline.ExitCode, result.ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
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
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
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

		Assert.Throws<InvalidOperationException>(() => altered.GetVerifiedModule());
	}

	/// <summary>
	/// The diagnostic parity route must obtain a verified module instead of
	/// creating an unproved plan and emitting LLVM directly.
	/// </summary>
	[Fact]
	public void ParityRouteCannotBypassVerifier()
	{
		using var generator = new CodeGenerator("parity-verifier-gate", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		var original = generator.Module.PrintToString();

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity",
			System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
		Assert.Equal(original, generator.Module.PrintToString());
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
		var module = executable.GetVerifiedModule();
		executable.Context.ResolvedFunctionConversions.Clear();

		var ir = generator.Emit(module, file);

		Assert.True(generator.VerifiedSemanticMapsDetached);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// Verified emission produces the complete module even when every mutable
	/// resolved source map is absent; the sealed MIR contract is sufficient.
	/// </summary>
	[Fact]
	public void EmissionSucceedsWithoutResolvedSourceMaps()
	{
		using var generator = new CodeGenerator("verified-empty-resolved-maps", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		ClearResolvedMaps(executable.Context);

		var module = executable.GetVerifiedModule();
		var ir = generator.Emit(module, file);

		Assert.True(generator.VerifiedSemanticMapsDetached);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	private static readonly HashSet<string> PreservedPreparationMaps =
	[
		"ResolvedCalls",
		"ResolvedNativeFunctionAddresses",
		"ResolvedLambdas",
		"ResolvedFunctionConversions",
		"ResolvedDelegateCalls",
		"ResolvedDelegateTargets"
	];

	private static void ClearResolvedMaps(Cvolo.Analysis.BindingContext context)
	{
		const ReflectionBindingFlags flags = ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic | ReflectionBindingFlags.Instance;
		foreach (var property in typeof(Cvolo.Analysis.BindingContext).GetProperties(flags))
		{
			if (!property.Name.StartsWith("Resolved", StringComparison.Ordinal)
				|| property.GetIndexParameters().Length != 0
				|| PreservedPreparationMaps.Contains(property.Name))
			{
				continue;
			}

			if (property.GetValue(context) is { } value)
			{
				value.GetType().GetMethod("Clear", flags, null, Type.EmptyTypes, null)?.Invoke(value, null);
			}
		}

		foreach (var field in typeof(Cvolo.Analysis.BindingContext).GetFields(flags))
		{
			if (!field.Name.StartsWith("Resolved", StringComparison.Ordinal)
				|| PreservedPreparationMaps.Contains(field.Name))
			{
				continue;
			}

			if (field.GetValue(context) is { } value)
			{
				value.GetType().GetMethod("Clear", flags, null, Type.EmptyTypes, null)?.Invoke(value, null);
			}
		}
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
		var module = executable.GetVerifiedModule();
		Assert.Equal(3, module.Demand.Globals.Length);
		Assert.All(module.Demand.Globals, global =>
		{
			Assert.True(global.SupportsDetachedStaticDefinition(module.PhysicalContracts));
			Assert.DoesNotContain(module.Plan.Bodies, body => body.Graph.StorageShapes.ContainsKey(global.Type.Identity));
		});

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Operation-family coverage reports each unsupported physical
	/// operation with its own block and ordinal. It must not silently
	/// collapse multiple gaps into a first-error diagnostic or mistake
	/// a verified graph for permission to emit an unsupported operation.
	/// </summary>
	[Fact]
	public void PhysicalOperationCoverageReportsAllUnsupportedOperations()
	{
		using var generator = new CodeGenerator("operation-inventory", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/BorrowedWholeOwnerReplacement.cvl", generator);
		var selected = executable.GetVerifiedModule().Plan.Bodies.First(body =>
			body.Graph.Locals.Any(local => MirTypeContracts.IsOwned(local.Type, body.Graph.StorageShapes)));
		var graph = selected.Graph;
		Assert.Empty(MirScalarModulePlan.InspectOperationCoverage(graph));
		var owner = graph.Locals.First(local => MirTypeContracts.IsOwned(local.Type, graph.StorageShapes));
		var block = graph.Blocks.First(candidate => candidate.Instructions.Length > 0);
		var first = new MirRead(block.Instructions[0].Origin, owner.Type, new MirPlaceId(block.Id, 0));
		var second = new MirRead(block.Instructions[0].Origin, owner.Type, new MirPlaceId(block.Id, 0));
		var changed = graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Instructions = block.Instructions.Add(first).Add(second) })
		};
		var gaps = MirScalarModulePlan.InspectOperationCoverage(changed);
		Assert.Equal(2, gaps.Length);
		Assert.Equal(new[] { block.Instructions.Length, block.Instructions.Length + 1 },
			gaps.Select(gap => gap.Ordinal!.Value));
		Assert.All(gaps, gap =>
		{
			Assert.Equal(block.Id, gap.Block);
			Assert.Equal(nameof(MirRead), gap.Operation);
		});
	}

	/// <summary>
	/// An unsupported physical return program is a separate exit gap.
	/// Positive graph coverage remains unchanged and each malformed
	/// cleanup cannot be admitted as a legal terminator.
	/// </summary>
	[Fact]
	public void PhysicalOperationCoverageReportsUnsupportedExit()
	{
		using var generator = new CodeGenerator("exit-inventory", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/BorrowedWholeOwnerReplacement.cvl", generator);
		var graph = executable.GetVerifiedModule().Plan.Bodies[0].Graph;
		Assert.Empty(MirScalarModulePlan.InspectOperationCoverage(graph));
		var block = graph.Blocks.First(candidate => candidate.Terminator is MirReturn);
		var returned = (MirReturn)block.Terminator;
		var local = graph.Locals[0];
		var forged = new MirBoundCleanupStep(new MirDropStep(MirDropStepKind.GuardBacking, local.Type, -1),
			graph.RootScope, local.Origin, Local: local.Id);
		var changed = graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with
			{
				Terminator = returned with { CleanupOperations = [forged] }
			})
		};
		var gaps = MirScalarModulePlan.InspectOperationCoverage(changed);
		var gap = Assert.Single(gaps);
		Assert.Equal(block.Id, gap.Block);
		Assert.Null(gap.Ordinal);
		Assert.Equal(nameof(MirReturn), gap.Operation);
	}

	/// <summary>
	/// Strict admission publishes one exact managed capability and the
	/// native consumer executes its graph schedule at both levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleExecutesExactClosedGraph(string optimization)
	{
		using var generator = new CodeGenerator("verified-module", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		Assert.Same(executable.Target, module.Target);
		Assert.Empty(typeof(VerifiedModule).GetConstructors());
		Assert.Equal(executable.Coverage.Proofs.Length, module.Plan.Bodies.Length);
		Assert.All(module.Plan.Bodies, body => Assert.Contains(executable.Coverage.Proofs, proof => ReferenceEquals(proof.Graph, body.Graph)));
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// Explicit native interfaces and nominal dispatch retain separate
	/// receipts without claiming a proof of foreign implementations.
	/// Detached static storage uses its verified logical layout.
	/// </summary>
	[Theory]
	[InlineData("UnsafeCAbi/BoundNativeCalls.cvl", "-O0", true, false)]
	[InlineData("UnsafeCAbi/BoundNativeCalls.cvl", "-O3", true, false)]
	[InlineData("UnsafeCAbi/BoundVariadicCalls.cvl", "-O0", true, false)]
	[InlineData("UnsafeCAbi/BoundVariadicCalls.cvl", "-O3", true, false)]
	[InlineData("Delegates/BoundDelegateCalls.cvl", "-O0", false, true)]
	[InlineData("Delegates/BoundDelegateCalls.cvl", "-O3", false, true)]
	[InlineData("MirEmission/StaticAndAggregateDelegateTransport.cvl", "-O0", false, true)]
	[InlineData("MirEmission/StaticAndAggregateDelegateTransport.cvl", "-O3", false, true)]
	[InlineData("Globals/Folding/TypedStaticPlan.cvl", "-O0", false, false)]
	[InlineData("Globals/Folding/TypedStaticPlan.cvl", "-O3", false, false)]
	[InlineData("FormattingContracts/BoundMemberFormatting.cvl", "-O0", true, false)]
	[InlineData("FormattingContracts/BoundMemberFormatting.cvl", "-O3", true, false)]
	public void VerifiedModuleExecutesAuthorizedBoundaries(string fixture, string optimization, bool external, bool dispatch)
	{
		using var generator = new CodeGenerator("verified-boundaries", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule();
		Assert.Equal(external, !module.Boundaries.ExternalDeclarations.IsEmpty);
		Assert.Equal(dispatch, !module.Boundaries.Dispatches.IsEmpty);
		Assert.Empty(module.Boundaries.Runtime);
		Assert.Equal(fixture.Contains("BoundMemberFormatting", StringComparison.Ordinal), module.Boundaries.Console is not null);
		Assert.All(module.Boundaries.Dispatches, receipt =>
		{
			Assert.Same(receipt.Operation, receipt.Graph.Blocks[receipt.Instruction.Block.Ordinal].Instructions[receipt.Instruction.Ordinal]);
			Assert.Same(module.Target, receipt.Abi.Target);
		});

		var ir = generator.Emit(module, file);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-boundary-");
		try
		{
			var result = Execute(ir, directory.FullName, "verified", optimization);
			Assert.Equal(0, result.ExitCode);
			if (fixture.Contains("BoundVariadicCalls", StringComparison.Ordinal))
				Assert.Equal("1 A 7!", result.StdOut);

			if (fixture.Contains("BoundMemberFormatting", StringComparison.Ordinal))
				Assert.Equal("number\n23\n", result.StdOut.Replace("\r\n", "\n"));
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();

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

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// The 64-bit allocation ABI is not a prerequisite for a scalar-only
	/// 32-bit module. This is a compile-only target transport test.
	/// </summary>
	[Fact]
	public void VerifiedScalarModuleDoesNotRequire64BitAllocationAbi()
	{
		using var generator = new CodeGenerator("verified-i686-runtime-free", new TargetLayout(), targetTriple: "i686-pc-linux-gnu");
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();

		Assert.Equal(4, module.Target.PointerBytes);
		Assert.Empty(module.Boundaries.Runtime);
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
		Assert.DoesNotContain("@malloc(", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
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
		var module = executable.GetVerifiedModule();

		Assert.Equal(4, module.Target.PointerBytes);
		Assert.Equal(2, module.Boundaries.Runtime.Count);
		var allocator = module.Boundaries.Runtime["malloc"];
		Assert.Same(executable.PhysicalContracts.ReservedRuntimeAbi["malloc"], allocator);
		Assert.Same(executable.PhysicalContracts.ReservedRuntimeAbi["free"], module.Boundaries.Runtime["free"]);
		Assert.Same(Cvolo.Analysis.Symbols.Base.TypeSymbol.UInt, Assert.Single(allocator.Parameters).SemanticType);
		Assert.Throws<InvalidOperationException>(() => module.ValidateFreestanding());

		var ir = generator.Emit(module, file);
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
	/// The real CLI orchestration requests the same admission in check
	/// and compile modes. A strict rejection must never emit a legacy body.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ScalarControlFlow.cvl", true)]
	[InlineData("MirEmission/ForeignNestedBooleanStorage.cvl", false)]
	public void VerifiedDriverUsesSameAdmissionForCheckAndCompile(string fixture, bool accepted)
	{
		AssertDriverAdmission(fixture, accepted, false);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// Freestanding check and compile accept only the currently admitted
	/// compiler runtime demand and never install a hosted fallback.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ScalarControlFlow.cvl", true)]
	[InlineData("Memory/BoundHeapBody.cvl", false)]
	public void VerifiedFreestandingDriverUsesSameAdmissionForCheckAndCompile(string fixture, bool accepted)
	{
		AssertDriverAdmission(fixture, accepted, true);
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
			directory.Delete(recursive: true);
		}
	}

	[Theory]
	[InlineData("MirEmission/ForeignNestedBooleanStorage.cvl")]
	[InlineData("Memory/BorrowFail.cvl")]
	public void DefaultCheckRejectsUnsupportedOwnershipBeforeNativeLink(string fixture)
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-default-ownership-");
		try
		{
			var path = Path.Combine(directory.FullName, Path.GetFileName(fixture));
			File.Copy(TestCases.PathOf(fixture), path);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var check = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true);
			var compile = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0");
			Assert.NotEqual(0, check);
			Assert.NotEqual(0, compile);
			Assert.Empty(Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories));
		}
		finally
		{
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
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
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void UnsupportedTargetAbiDiagnosticIsDistinctFromMissingClang()
	{
		using var generator = new CodeGenerator("unsupported-abi-diagnostic", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		var error = Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Contains("external storage", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain("no compatible linker", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain("clang", error.Message, StringComparison.OrdinalIgnoreCase);
	}

	private static void AssertDriverAdmission(string fixture, bool accepted, bool freestanding)
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-driver-");
		try
		{
			var path = Path.Combine(directory.FullName, Path.GetFileName(fixture));
			File.Copy(TestCases.PathOf(fixture), path);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")))
			{
				RequireVerifiedModule = true
			};
			var check = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", checkOnly: true, freestanding: freestanding);
			var compile = driver.Compile(path, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0", freestanding: freestanding);
			Assert.Equal(accepted, check == 0);
			Assert.Equal(accepted, compile == 0);
			var files = Directory.GetFiles(directory.FullName, "*.ll", SearchOption.AllDirectories);
			if (accepted)
			{
				Assert.Contains(files, file => File.ReadAllText(file).Contains("mir_prologue", StringComparison.Ordinal));
				if (freestanding)
				{
					Assert.All(files, file =>
					{
						var ir = File.ReadAllText(file);
						Assert.DoesNotContain("@malloc(", ir);
						Assert.DoesNotContain("@free(", ir);
					});
				}
			}
			else
			{
				Assert.Empty(files);
			}
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
		Assert.Equal(original, generator.Module.PrintToString());

		var checkedModule = executable.GetVerifiedModule(checkedFfiBounds: true);
		Assert.Empty(checkedModule.CheckedFfiEntries);
		using var uncheckedGenerator = new CodeGenerator("verified-unchecked-policy", new TargetLayout());
		var uncheckedOriginal = uncheckedGenerator.Module.PrintToString();
		Assert.Throws<InvalidOperationException>(() => uncheckedGenerator.Emit(checkedModule, file));
		Assert.Equal(uncheckedOriginal, uncheckedGenerator.Module.PrintToString());
		Assert.Contains("mir_prologue", generator.Emit(checkedModule, file));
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
		var module = executable.GetVerifiedModule(checkedFfiBounds);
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

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A package may omit unused SDK declarations without pretending
	/// they are archive-authorized imports or verified local bodies.
	/// Demanded detached interfaces retain exact final-link obligations.
	/// </summary>
	[Theory]
	[InlineData("return 0;", true)]
	[InlineData("return DeferredApi.Compute();", false)]
	[InlineData("return DeferredApi.Shared;", false)]
	[InlineData("Envelope value = Envelope { Inner: Packet { X: 3, Y: 4 }, Tag: 5 }; Envelope result = DeferredApi.ComputePacket(value); return result.Inner.X + result.Tag;", false)]
	[InlineData("Envelope value = DeferredApi.SharedPacket; return value.Inner.X + value.Tag;", false)]
	[InlineData("int[2] values = { 3, 4 }; int[2] result = DeferredApi.ComputeArray(values); return result[0] + result[1];", false)]
	[InlineData("Status result = DeferredApi.ComputeStatus(Status.Ready); return (int)result;", false)]
	public void VerifiedPackageRetainsOnlyAdmittedSdkDemand(string body, bool unused)
	{
		using var generator = new CodeGenerator("verified-package-sdk", new TargetLayout(), definedGlobalNames: new HashSet<string>());
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var native = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(native.Target, TargetLayout.ResolvePointerBits(native.DataLayout) / 8, native.DataLayout));
		var sdkFile = new CompilationContext(TestCases.ReadText("MirEmission/DeferredSdkDemand.cvl"), TestCases.PathOf("MirEmission/DeferredSdkDemand.cvl"))
		{
			Origin = SourceOrigin.SystemSdk
		};
		var projectFile = new CompilationContext("using DeferredApi; public int Execute() { " + body + " }", "consumer.cvl");
		var sdk = Assert.IsType<CompilationUnitSyntax>(parser.Parse(sdkFile));
		var project = Assert.IsType<CompilationUnitSyntax>(parser.Parse(projectFile));
		binder.Context.FileContexts.Add(sdk, sdkFile);
		binder.Context.FileContexts.Add(project, projectFile);
		var projectUnits = new HashSet<CompilationUnitSyntax> { project };
		var units = binder.PrepareExecutableSources([sdk, project], parser, false, projectUnits);
		binder.ConfigurePackageDefinitionScope(units, projectUnits);
		binder.BindAndValidateImports(units);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		units = binder.LowerExecutableSources(units, projectUnits);
		foreach (var unit in units.Where(unit => !projectUnits.Contains(unit)))
		{
			binder.Context.ExternalPackageUnits.Add(unit);
		}

		var compilation = binder.PrepareEmission(units, new HashSet<string>());
		Assert.Contains(compilation.Signatures, signature => signature.IsExternalDeclaration && signature.EmissionName.Contains("Compute", StringComparison.Ordinal));
		Assert.Contains(compilation.Globals, global => !global.DefinesStorage && global.QualifiedName.Contains("Shared", StringComparison.Ordinal));
		var module = compilation.GetVerifiedModule();
		Assert.Equal(unused ? 0 : 1, module.DeferredSdkContracts.Count);
		if (unused)
		{
			Assert.DoesNotContain(compilation.VerifiedDemand.Signatures, signature => signature.IsExternalDeclaration);
			Assert.Empty(compilation.VerifiedDemand.Globals);
		}
		else
		{
			Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], []));
			using var finalGenerator = new CodeGenerator("verified-sdk-provider", new TargetLayout());
			var finalBinder = new Binder();
			finalBinder.Context.ConfigureTarget(TargetContext.Create(native.Target, TargetLayout.ResolvePointerBits(native.DataLayout) / 8, native.DataLayout));
			var providerFile = new CompilationContext(sdkFile.Source, sdkFile.FilePath) { Origin = SourceOrigin.SystemSdk };
			var mainFile = new CompilationContext("int main() { return 0; }", "main.cvl");
			var provider = Assert.IsType<CompilationUnitSyntax>(parser.Parse(providerFile));
			var main = Assert.IsType<CompilationUnitSyntax>(parser.Parse(mainFile));
			finalBinder.Context.FileContexts.Add(provider, providerFile);
			finalBinder.Context.FileContexts.Add(main, mainFile);
			var finalUnits = finalBinder.PrepareExecutableSources([provider, main], parser, false);
			finalBinder.BindAndValidateImports(finalUnits);
			Assert.False(finalBinder.Diagnostics.HasErrors, string.Join(Environment.NewLine, finalBinder.Diagnostics.Diagnostics));
			finalUnits = finalBinder.LowerExecutableSources(finalUnits);
			var finalModule = finalBinder.PrepareEmission(finalUnits).GetVerifiedModule();
			// Exercise the persisted target envelope, not just the
			// producer's in-memory requirement dictionary.
			var target = new PackageApiTargetLayout
			{
				Target = module.Target.Triple,
				PointerBytes = module.Target.PointerBytes,
				LayoutRevision = Cvolo.Core.Layout.LayoutCompatibility.CurrentRevision,
				AbiRevision = Cvolo.Analysis.ABI.AbiSignaturePlan.ContractRevision,
				DeferredSdkContracts = module.DeferredSdkContracts
			};
			var persisted = PackageApiTargetLayout.FromProducer([], target);
			var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(persisted);
			var restored = Assert.IsType<PackageApiTargetLayout>(System.Text.Json.JsonSerializer.Deserialize<PackageApiTargetLayout>(bytes));
			restored.Resolve([], target.Target, target.PointerBytes);
			var requirements = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(restored.DeferredSdkContracts);
			finalModule.ValidateSdkContracts(requirements);
			var requirement = Assert.Single(requirements);
			Assert.Equal(Assert.Single(module.DeferredSdkContracts), requirement);
			if (body.Contains("ComputePacket", StringComparison.Ordinal) || body.Contains("ComputeArray", StringComparison.Ordinal)
				|| body.Contains("ComputeStatus", StringComparison.Ordinal))
				Assert.StartsWith("sdk-call-aggregate-v1:", requirement.Value);
			else if (body.Contains("SharedPacket", StringComparison.Ordinal))
				Assert.StartsWith("sdk-storage-aggregate-v1:", requirement.Value);

			var malformed = new PackageApiTargetLayout
			{
				Target = target.Target,
				PointerBytes = target.PointerBytes,
				LayoutRevision = target.LayoutRevision,
				AbiRevision = target.AbiRevision,
				DeferredSdkContracts = new Dictionary<string, string> { ["sdk-interface-v0:invalid"] = requirement.Value }
			};
			Assert.Throws<PackageException>(() => malformed.Resolve([], target.Target, target.PointerBytes));
			Assert.True(SdkInterfaceReceipt.IsDescriptor(requirement.Key, requirement.Value));
			if (requirement.Value.StartsWith("sdk-call-aggregate-v1:", StringComparison.Ordinal)
				|| requirement.Value.StartsWith("sdk-storage-aggregate-v1:", StringComparison.Ordinal))
			{
				Assert.False(SdkInterfaceReceipt.IsDescriptor(requirement.Key, requirement.Value + "extra"));
				Assert.False(SdkInterfaceReceipt.IsDescriptor(requirement.Key, requirement.Value[..^1]));
			}

			if (body.Contains("Packet", StringComparison.Ordinal) || body.Contains("ComputeStatus", StringComparison.Ordinal))
			{
				// Change the nested field order without changing its size,
				// linkage, nominal type or top-level ABI.
				var changedBinder = new Binder();
				changedBinder.Context.ConfigureTarget(TargetContext.Create(native.Target, TargetLayout.ResolvePointerBits(native.DataLayout) / 8, native.DataLayout));
				var newline = sdkFile.Source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
				var changedSource = body.Contains("ComputeStatus", StringComparison.Ordinal)
					? sdkFile.Source.Replace("Ready = 1", "Ready = 3", StringComparison.Ordinal)
					: sdkFile.Source.Replace($"public int X;{newline}\tpublic int Y;", $"public int Y;{newline}\tpublic int X;", StringComparison.Ordinal);
				Assert.NotEqual(sdkFile.Source, changedSource);
				var changedFile = new CompilationContext(changedSource, sdkFile.FilePath) { Origin = SourceOrigin.SystemSdk };
				var changedMainFile = new CompilationContext("int main() { return 0; }", "main.cvl");
				var changedProvider = Assert.IsType<CompilationUnitSyntax>(parser.Parse(changedFile));
				var changedMain = Assert.IsType<CompilationUnitSyntax>(parser.Parse(changedMainFile));
				changedBinder.Context.FileContexts.Add(changedProvider, changedFile);
				changedBinder.Context.FileContexts.Add(changedMain, changedMainFile);
				var changedUnits = changedBinder.PrepareExecutableSources([changedProvider, changedMain], parser, false);
				changedBinder.BindAndValidateImports(changedUnits);
				Assert.False(changedBinder.Diagnostics.HasErrors, string.Join(Environment.NewLine, changedBinder.Diagnostics.Diagnostics));
				changedUnits = changedBinder.LowerExecutableSources(changedUnits);
				var changedModule = changedBinder.PrepareEmission(changedUnits).GetVerifiedModule();
				Assert.Throws<InvalidOperationException>(() => changedModule.ValidateSdkContracts(requirements));
			}

			Assert.Throws<InvalidOperationException>(() => finalModule.ValidateSdkContracts(
				new Dictionary<string, string> { [requirement.Key] = requirement.Value + "different" }));
			Assert.Throws<InvalidOperationException>(() => finalModule.ValidateSdkContracts(
				new Dictionary<string, string> { [requirement.Key + "missing"] = requirement.Value }));
		}

		var ir = generator.Emit(module, projectFile);
		if (unused)
		{
			Assert.DoesNotContain("DeferredApi.Compute", ir);
			Assert.DoesNotContain("DeferredApi.Shared", ir);
		}
		else if (body.Contains("Compute", StringComparison.Ordinal))
		{
			Assert.Contains("mir_imported_call", ir);
			Assert.Contains("DeferredApi.Compute", ir);
		}
		else
		{
			Assert.Contains("DeferredApi.Shared", ir);
		}
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		sdkFile.Origin = SourceOrigin.Package;
		Assert.Throws<InvalidOperationException>(() => compilation.GetVerifiedModule());
	}

	/// <summary>
	/// Debug emission consumes the same graph and prepared source positions
	/// as normal verified emission, including generated delegate bodies.
	/// </summary>
	[Theory]
	[InlineData("MirEmission/ScalarControlFlow.cvl")]
	[InlineData("Delegates/BoundDelegateCalls.cvl")]
	public void VerifiedModuleEmitsDebugLocations(string fixture)
	{
		using var generator = new CodeGenerator("verified-debug", new TargetLayout(),
			debugInfo: new DebugInfoOptions { Enabled = true, PrimarySourcePath = TestCases.PathOf(fixture) });
		var (executable, file) = Prepare(fixture, generator);
		var module = executable.GetVerifiedModule();
		Assert.All(module.Plan.Bodies, body =>
		{
			Assert.NotEmpty(body.Debug.Locations);
			Assert.All(body.Debug.Locations.Values, location => Assert.True(location.Line > 0 && location.Column > 0));
		});

		var ir = generator.Emit(module, file);
		Assert.Contains("DICompileUnit(", ir);
		Assert.Contains("DISubprogram(", ir);
		Assert.Contains("DILocation(", ir);
		Assert.Contains(Path.GetFileName(fixture), ir);
		Assert.Contains("!dbg", ir);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);

		var directory = Directory.CreateTempSubdirectory("cvolo-verified-debug-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified-debug", "-O0").ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		Assert.Equal(2, module.Boundaries.Exports.Count);
		Assert.All(module.Boundaries.Exports.Values, body => Assert.NotNull(body.Graph.NativeExport));
		var link = VerifiedLinkPlan.Create(module, [], []);
		Assert.Empty(link.GetVerifiedBitcodePaths());
		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
		}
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
		var module = executable.GetVerifiedModule();
		var native = new NativeLinkInput("native", null, "native", NativeLinkInput.ApplicationOrigin);
		Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], []));
		Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], [native, native]));
		Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], [native with { FullPath = "extra" }]));
		var plan = VerifiedLinkPlan.Create(module, [], [native]);
		Assert.Equal(native, Assert.Single(plan.NativeBindings));
		Assert.Empty(plan.GetVerifiedBitcodePaths());
		executable.Context.NativeLibraries.Clear();
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Empty(plan.GetVerifiedBitcodePaths());
	}

	/// <summary>
	/// A source-backed package has no bitcode identity to rehash, but its
	/// native requirements still cannot change after final selection.
	/// Preserve the package-first resolution policy without accepting
	/// later changes hidden by logical-name deduplication.
	/// </summary>
	[Fact]
	public void VerifiedLinkRejectsChangedSourcePackageNativeRequirements()
	{
		using var generator = new CodeGenerator("verified-source-native-link", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		var libraries = new List<Cvolo.Analysis.Symbols.FFI.NativeLibraryInfo> { new("native", null, null, null) };
		var artifact = new ResolvedPackageArtifacts("source-package", "1.0.0", null, null, new PackageApiMetadata(), libraries, [], [], true);
		var binding = new NativeLinkInput("native", null, "native", artifact.PackageId);
		var plan = VerifiedLinkPlan.Create(module, [artifact], [binding]);

		Assert.Equal(binding, Assert.Single(plan.NativeBindings));
		Assert.Empty(plan.GetVerifiedBitcodePaths());

		libraries[0] = libraries[0] with { LinuxPath = "changed.so" };

		Assert.Throws<InvalidOperationException>(() => plan.GetVerifiedBitcodePaths());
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
		var module = executable.GetVerifiedModule();
		Assert.Equal(8, module.Boundaries.ForeignGlobals.Count);
		var unused = Assert.Single(module.Boundaries.ForeignGlobals.Values, receipt => receipt.Declaration.NativeName == "native_unused");
		Assert.True(unused.Declaration.SupportsIndependentForeignDeclaration(module.PhysicalContracts));
		Assert.DoesNotContain(module.Plan.Bodies, body => body.Graph.StorageShapes.ContainsKey(unused.Declaration.Type.Identity));
		Assert.All(module.Boundaries.ForeignGlobals.Values, receipt =>
		{
			Assert.False(receipt.Declaration.DefinesStorage);
			Assert.NotNull(receipt.Physical.Layout);
		});

		var ir = generator.Emit(module, file);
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
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var global = executable.Context.GlobalVariables.First(entry => entry.Symbol.IsForeign).Symbol;
		global.LibraryName = "different";

		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// Package publication selects the actual verified callable ABI and
	/// structure receipt rather than reconstructing either from source.
	/// </summary>
	[Fact]
	public void VerifiedPackagePublicationUsesAdmittedPhysicalContracts()
	{
		using var generator = new CodeGenerator("verified-publication", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/VerifiedImportedProducer.cvl", generator, packagePublication: true);
		var module = executable.GetVerifiedModule();
		module.ValidateForLink();

		var declarations = executable.Context.DeclaredFunctionSymbols.Values
			.Distinct<Cvolo.Analysis.Symbols.FunctionSymbol>(ReferenceEqualityComparer.Instance).ToArray();
		Assert.Equal(3, declarations.Length);
		foreach (var declaration in declarations)
		{
			Assert.True(executable.TryGetScheduledCallableIdentity(declaration, out var identity));
			Assert.True(module.TryGetPublicationAbi(declaration, out var abi));
			Assert.Same(module.Plan.ByCallable[identity].Abi, abi);
			Assert.True(abi.TryGetExternalContract(out _));
		}

		foreach (var structure in executable.Context.StructTypes.Values.Where(type => type.Name is "Pair" or "Envelope"))
		{
			Assert.True(executable.TryGetPreparedStructPlan(structure, out var expected));
			Assert.True(module.PhysicalContracts.TryGetStructPlan(structure, out var actual));
			Assert.Same(expected, actual);
		}
	}

	/// <summary>
	/// The strict route retains the exact generated aggregate capture
	/// environments, including value snapshots and readonly borrowing.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleExecutesDetachedAggregateLambdaCaptures(string optimization)
	{
		using var generator = new CodeGenerator("verified-aggregate-captures", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedAggregateLambdaCaptures.cvl", generator);
		var module = executable.GetVerifiedModule();
		var captures = module.Plan.Bodies.Where(body => !body.Graph.CaptureSlots.IsEmpty).ToArray();
		Assert.Equal(3, captures.Length);
		Assert.All(captures, body =>
		{
			var slot = Assert.Single(body.Graph.CaptureSlots);
			Assert.True(module.Plan.Structures.ContainsKey(slot.Type));
		});

		var ir = generator.Emit(module, file);
		Assert.Contains("mir_lambda_environment", ir);
		Assert.Contains("mir_capture_reference", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-aggregate-captures-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "verified", optimization).ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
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
		var module = executable.GetVerifiedModule();
		var declaration = Assert.Single(executable.Context.DeclaredFunctionSymbols.Values
			.Distinct<Cvolo.Analysis.Symbols.FunctionSymbol>(ReferenceEqualityComparer.Instance));

		Assert.True(module.TryGetPublicationDefaultArgument(declaration, 0, out var absent));
		Assert.Null(absent);
		Assert.True(module.TryGetPublicationDefaultArgument(declaration, 1, out var argument));
		Assert.Equal("42", Assert.IsType<Cvolo.Analysis.Symbols.BoundDefaultArgument>(argument).Value);
		Assert.True(module.TryGetPublicationDefaultArgument(declaration, 2, out var second));
		Assert.Equal("1", Assert.IsType<Cvolo.Analysis.Symbols.BoundDefaultArgument>(second).Value);
		Assert.False(module.TryGetPublicationDefaultArgument(declaration, 3, out _));

		var structure = Assert.Single(executable.Context.StructTypes.Values.Where(type => type.Name.EndsWith("Pair", StringComparison.Ordinal)));
		Assert.True(module.TryGetPublicationDefaultability(structure, out var fact));
		Assert.Equal(Cvolo.Analysis.Passes.Validation.DefaultabilityState.Eligible, fact.State);
		Assert.Null(fact.Reason);
		Assert.False(module.TryGetPublicationDefaultability(Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, out _));

		declaration.Parameters[0].Type = Cvolo.Analysis.Symbols.Base.TypeSymbol.Long;
		Assert.Throws<InvalidOperationException>(() => module.ValidateForLink());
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
		var module = executable.GetVerifiedModule();
		var declaration = Assert.Single(executable.Context.DeclaredFunctionSymbols.Values
			.Distinct<Cvolo.Analysis.Symbols.FunctionSymbol>(ReferenceEqualityComparer.Instance));
		var structure = Assert.Single(executable.Context.StructTypes.Values.Where(type => type.Name.EndsWith("Pair", StringComparison.Ordinal)));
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
	/// The immutable package closure rejects a substituted authorization
	/// or implementation even if both carry the same package version.
	/// Unknown producer runtime demand cannot authorize freestanding use.
	/// </summary>
	[Theory]
	[InlineData("valid")]
	[InlineData("substituted-input")]
	[InlineData("substituted-authorization")]
	[InlineData("unknown-runtime")]
	[InlineData("mismatched-capture")]
	public void VerifiedPackageInputsRequireExactArchiveSelection(string scenario)
	{
		var input = new PackageImplementationInput("Producer", "1.0.0", new string('a', 64), new string('b', 64),
			TargetTriple.HostTriple(), IntPtr.Size);
		var changed = input with { BitcodeFingerprint = new string('c', 64) };
		PackageArtifactAuthorization Receipt(PackageImplementationInput implementation, bool? runtime)
		{
			return new PackageArtifactAuthorization(implementation, "api", new Dictionary<string, string>(), [],
				new Dictionary<string, PackageStructInterface>(), new Dictionary<string, string>(), [], runtime);
		}

		var receipt = Receipt(scenario == "mismatched-capture" ? changed : input, scenario == "unknown-runtime" ? null : false);
		var implementations = ImmutableDictionary.Create<string, PackageImplementationInput>(StringComparer.OrdinalIgnoreCase).Add(input.PackageId, input);
		var authorizations = ImmutableDictionary.Create<string, PackageArtifactAuthorization>(StringComparer.OrdinalIgnoreCase).Add(input.PackageId, receipt);
		if (scenario == "mismatched-capture")
		{
			Assert.Throws<InvalidOperationException>(() => VerifiedPackageInputs.Capture(implementations, authorizations));
			return;
		}

		var closure = VerifiedPackageInputs.Capture(implementations, authorizations);
		Assert.Equal(input, Assert.Single(closure.Implementations));
		closure.ValidateImplementations([input]);
		closure.ValidateAuthorizations([receipt]);
		if (scenario == "substituted-input")
			Assert.Throws<InvalidOperationException>(() => closure.ValidateImplementations([changed]));
		else if (scenario == "substituted-authorization")
			Assert.Throws<InvalidOperationException>(() => closure.ValidateAuthorizations([Receipt(input, false)]));
		else if (scenario == "unknown-runtime")
			Assert.Throws<InvalidOperationException>(() => closure.ValidateFreestanding());
		else
			closure.ValidateFreestanding();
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
	/// A stripped package is consumed through its archive-issued detached
	/// interface, linked to its real producer bitcode, never a local body.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void VerifiedModuleExecutesImportedDetachedValues(string optimization)
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-package-");
		try
		{
			var producer = Path.Combine(directory.FullName, "producer");
			Directory.CreateDirectory(producer);
			File.WriteAllText(Path.Combine(producer, "ScalarApi.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>ScalarApi</AssemblyName>
    <PackageId>ScalarApi</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
			File.Copy(TestCases.PathOf("MirEmission/VerifiedImportedProducer.cvl"), Path.Combine(producer, "ScalarApi.cvl"));
			var key = Path.Combine(directory.FullName, "signing.key");
			File.WriteAllBytes(key, Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
			var package = Path.Combine(directory.FullName, "ScalarApi.1.0.0.cvlib");
			PackPipeline.Execute(producer, new PackOptions
			{
				OutputPath = package,
				SigningKeyPath = key,
				Targets = [TargetTriple.HostTriple()],
				StripSource = true
			});

			var consumer = Path.Combine(directory.FullName, "consumer");
			Directory.CreateDirectory(consumer);
			var projectPath = Path.Combine(consumer, "Consumer.cvlproj");
			File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Consumer</AssemblyName>
    <PackageId>Consumer</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="ScalarApi" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
			var cache = new PackageCache(Path.Combine(directory.FullName, "cache"));
			var installer = new PackageInstaller(cache);
			installer.InstallFromFile(package);
			var lockFile = new LockFile
			{
				Sources = [],
				Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
				{
					["ScalarApi"] = new("1.0.0", LocalFeed.ComputeHash(package), new Dictionary<string, string>())
				}
			};
			lockFile.Write(Path.Combine(consumer, "cvolo.lock.json"));
			var artifact = Assert.Single(new PackageDependencyLoader(cache, installer).Load(ProjectManifest.Load(projectPath), lockFile));

			using var generator = new CodeGenerator("verified-package", new TargetLayout());
			var (executable, file) = Prepare("MirEmission/VerifiedImportedScalar.cvl", generator, imported: artifact);
			var module = executable.GetVerifiedModule();
			Assert.Equal(3, module.Boundaries.ImportedCallables.Count);
			Assert.Contains(module.Boundaries.ImportedCallables.Values, receipt => receipt.Abi.Return.SemanticType is Cvolo.Analysis.Symbols.Structs.StructTypeSymbol);
			var input = Assert.IsType<PackageImplementationInput>(artifact.GetImplementationInput());
			Assert.All(module.Boundaries.ImportedCallables.Values, receipt => Assert.Equal(input, receipt.Authorization!.Input));
			module.ValidatePackageImplementations([input]);
			var link = VerifiedLinkPlan.Create(module, [artifact], []);
			var sdkContracts = artifact.ApiMetadata.GetDeferredSdkContracts(input.TargetTriple, input.PointerBytes);
			var authorization = Assert.IsType<PackageArtifactAuthorization>(artifact.Authorization);
			Assert.Empty(Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(sdkContracts));
			Assert.Empty(authorization.VerifiedDependencies!.Value);
			Assert.False(authorization.RequiresHostedRuntime);
			module.ValidateFreestanding();

			Assert.Equal(input, Assert.Single(module.PackageDependencies));
			Assert.Equal(artifact.BitcodePath, Assert.Single(link.GetVerifiedBitcodePaths()));
			var replacementAuthorization = ResolvedPackageArtifacts.CaptureAuthorization(input.PackageId, input.Version,
				input.ArchiveFingerprint, input.BitcodeFingerprint, input.TargetTriple, artifact.ApiMetadata);
			Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [artifact with { Authorization = replacementAuthorization }], []));
			Assert.Throws<InvalidOperationException>(() => VerifiedLinkPlan.Create(module, [], []));
			Assert.Throws<PackageException>(() => VerifiedLinkPlan.Create(module, [artifact with { ApiMetadata = new PackageApiMetadata() }], []));
			Assert.Throws<InvalidOperationException>(() => module.ValidatePackageImplementations([input with { BitcodeFingerprint = "replacement" }]));
			Assert.Throws<PackageException>(() => (artifact with { ApiMetadata = new PackageApiMetadata() }).RegisterImplementation(executable.Context));

			using var unauthorized = new CodeGenerator("unauthorized-package", new TargetLayout());
			var (uncheckedInput, _) = Prepare("MirEmission/VerifiedImportedScalar.cvl", unauthorized, imported: artifact, authorizeImport: false);
			var original = unauthorized.Module.PrintToString();
			Assert.Throws<InvalidOperationException>(() => uncheckedInput.GetVerifiedModule());
			Assert.Equal(original, unauthorized.Module.PrintToString());

			var ir = generator.Emit(module, file);
			Assert.Contains("mir_imported_call", ir);
			generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
			Assert.Equal(0, Execute(ir, directory.FullName, "verified-package", optimization, Assert.Single(link.GetVerifiedBitcodePaths())).ExitCode);

			var emitted = generator.Module.PrintToString();
			var structure = Assert.Single(executable.Context.StructTypes.Values, type => type.Name == "ScalarApi.Pair");
			structure.StorageFields[0].Visibility = Visibility.Private;
			Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
			Assert.Equal(emitted, generator.Module.PrintToString());
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	/// <summary>
	/// A cancelled verification cannot publish a capability; cancellation
	/// at consumption also leaves the destination module unchanged.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsCancellationBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-cancelled", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var original = generator.Module.PrintToString();
		Assert.Throws<OperationCanceledException>(() => executable.GetVerifiedModule(cancellation.Token));
		var module = executable.GetVerifiedModule();
		Assert.Throws<OperationCanceledException>(() => generator.Emit(module, file, cancellation.Token));
		Assert.Equal(original, generator.Module.PrintToString());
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
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var native = generator.Module;
		var target = native.Target;
		var layout = native.DataLayout;
		try
		{
			native.Target = target + "-different";
			var wrong = native.PrintToString();
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
			Assert.Equal(wrong, native.PrintToString());

			native.Target = target;
			native.DataLayout = layout + "-i24:32";
			wrong = native.PrintToString();
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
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
	/// The transitional mutable callable registry cannot invalidate the
	/// issued proof and still use the old executable authorization.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsStaleCallableRevisionBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-stale", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();

		Assert.NotEmpty(executable.Context.ResolvedCalls);
		executable.Context.ResolvedCalls.Clear();

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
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
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var type = executable.Context.StructTypes.Values.First(candidate => !executable.Context.CompileTimeOnlyBuiltinTypes.Contains(candidate.Name)
			&& !executable.Context.GenericStructTemplates.ContainsKey(candidate.Name));

		executable.Context.CompileTimeOnlyBuiltinTypes.Add(type.Name);

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
	}

	/// <summary>
	/// A change to enum semantics must invalidate a physical capability
	/// even when its underlying type, object size and alignment stay fixed.
	/// </summary>
	[Fact]
	public void VerifiedModuleRejectsChangedEnumSemanticsBeforeEmission()
	{
		using var generator = new CodeGenerator("verified-enum-revision", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedEnumArrayTransport.cvl", generator);
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var enumeration = executable.Context.EnumTypes.Values.Single(type => type.Name == "State");

		enumeration.IsFlags = !enumeration.IsFlags;

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
		Assert.Equal(original, generator.Module.PrintToString());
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
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var structure = executable.Context.StructTypes.Values.Single(type => type.Name == "Packet");

		structure.HasDestructor = true;

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// Logical type facts must remain stable independently of the
	/// object size, including declaration-only policy and field origin.
	/// </summary>
	[Theory]
	[InlineData("strict-mutability")]
	[InlineData("must-use")]
	[InlineData("visibility")]
	[InlineData("field-origin")]
	public void VerifiedModuleRejectsChangedLogicalStructPolicy(string mutation)
	{
		using var generator = new CodeGenerator("verified-logical-struct", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedStructTransport.cvl", generator);
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var structure = executable.Context.StructTypes.Values.Single(type => type.Name == "Packet");

		switch (mutation)
		{
			case "strict-mutability":
				structure.IsStrictMutability = !structure.IsStrictMutability;
				break;

			case "must-use":
				structure.IsMustUse = !structure.IsMustUse;
				break;

			case "visibility":
				structure.Visibility = structure.Visibility == Visibility.Public ? Visibility.Internal : Visibility.Public;
				break;

			case "field-origin":
				var field = structure.StorageFields[0];
				field.Origin = field.Origin == OriginKind.Local ? OriginKind.Parameter : OriginKind.Local;
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(mutation));
		}

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// A safe delegate occupies the same two words after a signature
	/// change. Its frozen invocation contract must not change with it.
	/// </summary>
	[Theory]
	[InlineData("return")]
	[InlineData("parameter")]
	[InlineData("noalias")]
	public void VerifiedModuleRejectsChangedDelegateSignature(string mutation)
	{
		using var generator = new CodeGenerator("verified-logical-delegate", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/StaticAndAggregateDelegateTransport.cvl", generator);
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var callable = module.Plan.Types.Values.OfType<DelegateTypeSymbol>().First(type => !type.IsNative && type.Parameters.Count > 0);
		Assert.True(module.PhysicalContracts.TryGetTypeRevision(callable, out var revision));
		var before = revision.DelegateParameters;
		var result = revision.DelegateReturn;

		switch (mutation)
		{
			case "return":
				callable.CompleteSignature(callable.ReturnType == TypeSymbol.Int ? TypeSymbol.UInt : TypeSymbol.Int, callable.Parameters);
				break;

			case "parameter":
				var parameter = callable.Parameters[0];
				var replacement = new ParameterSymbol(parameter.Name, parameter.Type == TypeSymbol.Int ? TypeSymbol.UInt : TypeSymbol.Int);
				callable.CompleteSignature(callable.ReturnType, [replacement, .. callable.Parameters.Skip(1)]);
				break;

			case "noalias":
				callable.Parameters[0].IsNoAlias = !callable.Parameters[0].IsNoAlias;
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(mutation));
		}

		Assert.Equal(result, revision.DelegateReturn);
		Assert.Equal(before.ToArray(), revision.DelegateParameters.ToArray());
		Assert.False(revision.Matches(callable));
		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file));
		Assert.Equal(original, generator.Module.PrintToString());
	}

	/// <summary>
	/// A changed invocation selection or target expression cannot reuse
	/// an issued module even when the delegate ABI has not changed.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void VerifiedModuleRejectsChangedDelegateInvocationBinding(bool target)
	{
		using var generator = new CodeGenerator("verified-delegate-binding", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/StaticAndAggregateDelegateTransport.cvl", generator);
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		Assert.NotEmpty(executable.Context.ResolvedDelegateCalls);
		if (target)
		{
			var call = executable.Context.ResolvedDelegateCalls.Keys.First();
			executable.Context.ResolvedDelegateTargets[call] = "$changed_target";
		}
		else
		{
			executable.Context.ResolvedDelegateCalls.Clear();
		}

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
	}

	/// <summary>
	/// A registered source or template cannot be added to an existing
	/// executable snapshot; the issued module keeps its frozen source scope.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void VerifiedModuleRejectsChangedSourceScope(bool template)
	{
		using var generator = new CodeGenerator("verified-source-scope", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		var original = generator.Module.PrintToString();
		var source = new CompilationContext("", "unregistered-source.cvl");
		var unit = new CompilationUnitSyntax(default, source, [], null, []);
		if (template)
		{
			executable.Context.PackageTemplateUnits.Add(unit);
		}
		else
		{
			executable.Context.FileContexts.Add(unit, source);
		}

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule());
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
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
	/// The verified physical consumer uses the original selected storage
	/// receipts and declaration schedule, without rebuilding either product.
	/// </summary>
	[Fact]
	public void VerifiedModulePublishesExactPhysicalReceipts()
	{
		using var generator = new CodeGenerator("verified-physical-product", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/DetachedStructTransport.cvl", generator);
		var module = executable.GetVerifiedModule();
		var structure = executable.Context.StructTypes.Values.Single(type => type.Name == "Packet");

		Assert.Same(executable.PhysicalContracts, module.PhysicalContracts);
		Assert.Same(executable.VerifiedDemand, module.Demand);
		Assert.True(executable.TryGetPreparedStructPlan(structure, out var expected));
		Assert.True(module.PhysicalContracts.TryGetStructPlan(structure, out var actual));
		Assert.Same(expected, actual);
		Assert.True(module.PhysicalContracts.TryGetStructFields(structure, out var fields));
		Assert.Equal(structure.StorageFields.Count, fields.Length);

		var ir = generator.Emit(module, file);
		Assert.Contains("mir_prologue", ir);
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
		var module = executable.GetVerifiedModule();
		var reserved = module.PhysicalContracts.ReservedRuntimeAbi;

		Assert.Same(executable.PhysicalContracts.ReservedRuntimeAbi, reserved);
		Assert.Equal(5, reserved.Count);
		Assert.All(reserved.Values, plan => Assert.Same(module.Target, Assert.IsType<Cvolo.Analysis.ABI.AbiSignaturePlan>(plan).Target));
		Assert.Empty(module.Boundaries.Runtime);
		Assert.DoesNotContain("@malloc(", generator.Emit(module, file));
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
		var module = executable.GetVerifiedModule();
		using var consumer = new CodeGenerator("verified-consumer", new TargetLayout(),
			definedGlobalNames: new HashSet<string>(StringComparer.Ordinal));
		var original = consumer.Module.PrintToString();

		Assert.Throws<InvalidOperationException>(() => consumer.Emit(module, file));
		Assert.Equal(original, consumer.Module.PrintToString());
	}

	/// <summary>
	/// Each route has its own binding snapshot and module. Bind with
	/// the exact LLVM target instead of using a synthetic host profile.
	/// </summary>
	/// <summary>
	/// The emitter boundary accepts only verified facts and exposes no
	/// prepared-source or source-map entry for reflection or clients.
	/// </summary>
	[Fact]
	public void ProductionEmitterApiAcceptsOnlyVerifiedModuleFacts()
	{
		var emit = Assert.Single(typeof(CodeGenerator).GetMethods(System.Reflection.BindingFlags.Instance |
			System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
			.Where(method => method.Name == "Emit"));
		Assert.Equal(typeof(VerifiedModule), emit.GetParameters()[0].ParameterType);
		Assert.Equal([typeof(VerifiedModule), typeof(CompilationContext), typeof(CancellationToken)],
			emit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
		var verifiedFields = typeof(VerifiedModule).GetFields(ReflectionBindingFlags.Instance | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic);
		Assert.DoesNotContain(verifiedFields, field => typeof(PreparedExecutableCompilation).IsAssignableFrom(field.FieldType)
			|| typeof(BindingContext).IsAssignableFrom(field.FieldType));
		var emitterRoot = Path.Combine(FindRepositoryRoot(), "src", "Cvolo.Emitter.LLVM");
		foreach (var file in Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
		{
			var source = File.ReadAllText(file);
			Assert.DoesNotContain("EmitScalarMirForParity", source, StringComparison.Ordinal);
			Assert.DoesNotContain("EmitCore", source, StringComparison.Ordinal);
			Assert.DoesNotContain("RequireLegacySourceResolution", source, StringComparison.Ordinal);
		}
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

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
			{
				return current.FullName;
			}
			current = current.Parent;
		}
		throw new InvalidOperationException("Could not locate repository root.");
	}

	private static string Emit(string fixture, bool mir, bool includeTaggedBase = false)
	{
		_ = mir;
		using var generator = new CodeGenerator("scalar-parity", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator, includeTaggedBase);
		var module = executable.GetVerifiedModule();
		var ir = generator.Emit(module, file);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		return ir;
	}

	private static (PreparedExecutableCompilation Executable, CompilationContext File) Prepare(string fixture, CodeGenerator generator, bool includeTaggedBase = false,
		ResolvedPackageArtifacts? imported = null, bool authorizeImport = true, bool packagePublication = false)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target, TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		if (packagePublication)
			binder.Context.SetProjectPackageModule("TestPackage", "1.0.0");
		var file = new CompilationContext(TestCases.ReadText(fixture), TestCases.PathOf(fixture));
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var units = new List<CompilationUnitSyntax> { unit };
		// Once a test loads any builtin from Base, bind the complete required
		// builtin manifest just as the real compiler does. Ordinary templates
		// and formatting implementations remain fixture-specific.
		var needsFormatting = fixture is "FormattingContracts/BoundMemberFormatting.cvl" or "MirEmission/DestructorChildReplacement.cvl";
		var needsTagged = includeTaggedBase || fixture == "Provenance/BoundReturnedOrigins.cvl";
		if (needsTagged || needsFormatting || fixture is "MirEmission/IntrinsicTransport.cvl" or "MirEmission/TypeDescriptorAndStringViews.cvl")
		{
			var project = CompilationProject.Load(TestCases.PathOf(fixture));
			foreach (var path in project.BaseSourceFiles)
			{
				var name = Path.GetFileName(path);
				var isManifest = name.EndsWith("Attribute.cvl", StringComparison.Ordinal) || name is "CompileTime.cvl" or "Type.cvl";
				if (!isManifest && !(needsTagged && name is ("Option.cvl" or "Result.cvl")) && !(needsFormatting && name == "Formatting.cvl"))
					continue;

				var source = new CompilationContext(File.ReadAllText(path), path) { Origin = SourceOrigin.BaseSdk };
				var declaration = Assert.IsType<CompilationUnitSyntax>(parser.Parse(source));
				binder.Context.FileContexts.Add(declaration, source);
				binder.Context.BaseSourcePaths.Add(Path.GetFullPath(path));
				units.Add(declaration);
			}

			if (needsFormatting)
			{
				foreach (var path in project.SystemSourceFiles.Where(path => Path.GetFileName(path) == "Console.cvl"))
				{
					var source = new CompilationContext(File.ReadAllText(path), path) { Origin = SourceOrigin.SystemSdk };
					var declaration = Assert.IsType<CompilationUnitSyntax>(parser.Parse(source));
					binder.Context.FileContexts.Add(declaration, source);
					units.Add(declaration);
				}
			}
		}

		if (imported is not null)
		{
			foreach (var (name, certificate) in imported.ApiMetadata.GetDefaultabilityCertificates())
			{
				binder.Context.ImportedDefaultCertificates.Add(name,
					new Cvolo.Analysis.Passes.Validation.ImportedDefaultCertificate(certificate.State, certificate.Reason, certificate.Fingerprint));
			}

			if (imported.StructLayouts is { } layouts)
			{
				foreach (var layout in layouts.Values)
				{
					binder.Context.LayoutService.RegisterImportedPlan(layout,
						new Cvolo.Analysis.Symbols.Base.PackageModuleKey(imported.PackageId, imported.Version));
				}
			}

			foreach (var api in imported.ApiMetadata.CreateCompilationUnits(imported.PackageId, imported.Version))
			{
				units.Add(api);
				binder.Context.FileContexts.Add(api, api.Context);
				binder.Context.ExternalPackageUnits.Add(api);
				binder.Context.RegisterPackageUnit(api.Context, imported.PackageId, imported.Version, imported.ArtifactFingerprint,
					requiresProducerLayout: imported.StructLayouts is { Count: > 0 });
				var contracts = imported.ApiMetadata.GetAbiContracts(binder.Context.NativeTargetDisplay, binder.Context.NativePointerBytes);
				Assert.NotNull(contracts);
				binder.Context.RegisterImportedAbiContracts(api.Context, contracts);
			}

			if (authorizeImport)
				imported.RegisterImplementation(binder.Context);
			else
				binder.Context.RegisterPackageImplementation(Assert.IsType<PackageImplementationInput>(imported.GetImplementationInput()));
		}

		var prepared = binder.PrepareExecutableSources(units, parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		return (binder.PrepareEmission(binder.LowerExecutableSources(prepared), packagePublication ? new HashSet<string>(StringComparer.Ordinal) : null), file);
	}

	/// <summary>
	/// Runs real LLVM IR through the existing native toolchain. Keep
	/// artifacts outside the immutable fixture tree and bound both
	/// linker and binary execution using the shared timeout helper.
	/// </summary>
	private static ProcessResult Execute(string ir, string directory, string name, string optimization, string? nativeSource = null)
	{
		var source = Path.Combine(directory, name + ".ll");
		var binary = Path.Combine(directory, name + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));
		File.WriteAllText(source, ir);
		var clang = NativeToolchain.FindClang();
		Assert.NotNull(clang);
		var start = CreateProcess(clang, directory);
		foreach (var argument in nativeSource is null ? new[] { optimization, source, "-o", binary }
			: new[] { optimization, source, nativeSource, "-o", binary })
		{
			start.ArgumentList.Add(argument);
		}

		if (OperatingSystem.IsWindows())
		{
			start.ArgumentList.Add("-Xlinker");
			start.ArgumentList.Add("/subsystem:console");
		}

		using var linker = Process.Start(start) ?? throw new InvalidOperationException("Cannot start scalar MIR parity linker.");
		var linked = CompilerHarness.ReadProcessResult(linker, $"Link scalar {name}", TimeSpan.FromMinutes(2));
		Assert.True(linked.ExitCode == 0, linked.StdOut + Environment.NewLine + linked.StdErr);

		using var process = Process.Start(CreateProcess(binary, directory)) ?? throw new InvalidOperationException("Cannot start scalar MIR parity binary.");
		return CompilerHarness.ReadProcessResult(process, $"Execute scalar {name}", TimeSpan.FromSeconds(30));
	}

	private static ProcessStartInfo CreateProcess(string executable, string directory)
	{
		return new ProcessStartInfo
		{
			FileName = executable,
			WorkingDirectory = directory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};
	}
}
