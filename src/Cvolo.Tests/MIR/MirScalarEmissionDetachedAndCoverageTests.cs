using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Strategies;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;
using ReflectionBindingFlags = System.Reflection.BindingFlags;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionDetachedAndCoverageTests : MirScalarEmissionTestBase
{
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
		var selected = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken).Plan.Bodies.First(body =>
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Same(executable.Target, module.Target);
		Assert.Empty(typeof(VerifiedModule).GetConstructors());
		Assert.Equal(executable.Coverage.Proofs.Length, module.Plan.Bodies.Length);
		Assert.All(module.Plan.Bodies, body => Assert.Contains(executable.Coverage.Proofs, proof => ReferenceEquals(proof.Graph, body.Graph)));
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-verified-");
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
	/// The 64-bit allocation ABI is not a prerequisite for a scalar-only
	/// 32-bit module. This is a compile-only target transport test.
	/// </summary>
	[Fact]
	public void VerifiedScalarModuleDoesNotRequire64BitAllocationAbi()
	{
		using var generator = new CodeGenerator("verified-i686-runtime-free", new TargetLayout(), targetTriple: "i686-pc-linux-gnu");
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(4, module.Target.PointerBytes);
		Assert.Empty(module.Boundaries.Runtime);
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
		Assert.DoesNotContain("@malloc(", ir);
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

	[Fact]
	public void UnsupportedTargetAbiDiagnosticIsDistinctFromMissingClang()
	{
		using var generator = new CodeGenerator("unsupported-abi-diagnostic", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ForeignNestedBooleanStorage.cvl", generator);
		var error = Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Contains("external storage", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain("no compatible linker", error.Message, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain("clang", error.Message, StringComparison.OrdinalIgnoreCase);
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.All(module.Plan.Bodies, body =>
		{
			Assert.NotEmpty(body.Debug.Locations);
			Assert.All(body.Debug.Locations.Values, location => Assert.True(location.Line > 0 && location.Column > 0));
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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
	/// Package publication selects the actual verified callable ABI and
	/// structure receipt rather than reconstructing either from source.
	/// </summary>
	[Fact]
	public void VerifiedPackagePublicationUsesAdmittedPhysicalContracts()
	{
		using var generator = new CodeGenerator("verified-publication", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/VerifiedImportedProducer.cvl", generator, packagePublication: true);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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
		var emits = typeof(CodeGenerator).GetMethods(ReflectionBindingFlags.Instance |
			ReflectionBindingFlags.Static | ReflectionBindingFlags.Public | ReflectionBindingFlags.NonPublic)
			.Where(method => method.Name == "Emit")
			.ToArray();
		Assert.Equal(2, emits.Length);
		Assert.All(emits, emit => Assert.Equal(typeof(VerifiedModule), emit.GetParameters()[0].ParameterType));
		var publicEmit = Assert.Single(emits, emit => emit.IsPublic);
		Assert.Equal([typeof(VerifiedModule), typeof(CompilationContext), typeof(CancellationToken)],
			publicEmit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
		var runtimeEmit = Assert.Single(emits, emit => !emit.IsPublic);
		Assert.Equal(
			[typeof(VerifiedModule), typeof(CompilationContext), typeof(RuntimePlanResolution), typeof(FinalRuntimeInputs), typeof(CancellationToken)],
			runtimeEmit.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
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

}

