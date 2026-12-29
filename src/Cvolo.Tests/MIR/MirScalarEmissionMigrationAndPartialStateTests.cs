using Cvolo.Analysis;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Strategies;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionMigrationAndPartialStateTests : MirScalarEmissionTestBase
{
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var forward = Assert.Single(module.Plan.Bodies, body => body.Graph.Signature.ReturnArrayState is not null
			&& body.Graph.Signature.Parameters.Any(parameter => parameter.ArrayState is not null));
		Assert.Equal(3, forward.Abi.Return.OwnershipState!.Extent);
		Assert.Equal(forward.Abi.Return.OwnershipState, Assert.Single(forward.Abi.Parameters).OwnershipState);
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
		var ir = generator.Emit(executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken), file, cancellationToken: TestContext.Current.CancellationToken);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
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

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Null(typeof(CodeGenerator).GetMethod("EmitScalarMirForParity",
			System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
		Assert.Equal(original, generator.Module.PrintToString());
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

		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(generator.VerifiedSemanticMapsDetached);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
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
		var graph = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken).Plan.Bodies[0].Graph;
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Equal(external, !module.Boundaries.ExternalDeclarations.IsEmpty);
		Assert.Equal(dispatch, !module.Boundaries.Dispatches.IsEmpty);
		Assert.Empty(module.Boundaries.Runtime);
		Assert.Equal(fixture.Contains("BoundMemberFormatting", StringComparison.Ordinal), module.Boundaries.Console is not null);
		Assert.All(module.Boundaries.Dispatches, receipt =>
		{
			Assert.Same(receipt.Operation, receipt.Graph.Blocks[receipt.Instruction.Block.Ordinal].Instructions[receipt.Instruction.Ordinal]);
			Assert.Same(module.Target, receipt.Abi.Target);
		});

		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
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
			var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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
			Assert.Throws<InvalidOperationException>(() => uncheckedInput.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(original, unauthorized.Module.PrintToString());

			var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
			Assert.Contains("mir_imported_call", ir);
			generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
			Assert.Equal(0, Execute(ir, directory.FullName, "verified-package", optimization, Assert.Single(link.GetVerifiedBitcodePaths())).ExitCode);

			var emitted = generator.Module.PrintToString();
			var structure = Assert.Single(executable.Context.StructTypes.Values, type => type.Name == "ScalarApi.Pair");
			structure.StorageFields[0].Visibility = Visibility.Private;
			Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
			Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(emitted, generator.Module.PrintToString());
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var original = generator.Module.PrintToString();
		var enumeration = executable.Context.EnumTypes.Values.Single(type => type.Name == "State");

		enumeration.IsFlags = !enumeration.IsFlags;

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
		var ir = generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains("mir_prologue", ir);
	}

}

