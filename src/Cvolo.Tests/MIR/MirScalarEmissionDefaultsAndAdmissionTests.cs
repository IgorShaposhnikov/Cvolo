using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Drivers;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Strategies;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;
using LLVMSharp.Interop;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarEmissionDefaultsAndAdmissionTests : MirScalarEmissionTestBase
{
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
			TestFileSystem.DeleteDirectory(directory.FullName);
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
		var module = compilation.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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
			var finalModule = finalBinder.PrepareEmission(finalUnits).GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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
				var changedModule = changedBinder.PrepareEmission(changedUnits).GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
				Assert.Throws<InvalidOperationException>(() => changedModule.ValidateSdkContracts(requirements));
			}

			Assert.Throws<InvalidOperationException>(() => finalModule.ValidateSdkContracts(
				new Dictionary<string, string> { [requirement.Key] = requirement.Value + "different" }));
			Assert.Throws<InvalidOperationException>(() => finalModule.ValidateSdkContracts(
				new Dictionary<string, string> { [requirement.Key + "missing"] = requirement.Value }));
		}

		var ir = generator.Emit(module, projectFile, cancellationToken: TestContext.Current.CancellationToken);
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
		Assert.Throws<InvalidOperationException>(() => compilation.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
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
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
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

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
		Assert.Throws<InvalidOperationException>(() => generator.Emit(module, file, cancellationToken: TestContext.Current.CancellationToken));
		Assert.Equal(original, generator.Module.PrintToString());
	}

}

