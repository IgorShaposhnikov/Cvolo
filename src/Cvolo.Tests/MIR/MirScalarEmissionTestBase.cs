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

public abstract class MirScalarEmissionTestBase
{
	protected static readonly HashSet<string> PreservedPreparationMaps =
	[
		"ResolvedCalls",
		"ResolvedNativeFunctionAddresses",
		"ResolvedLambdas",
		"ResolvedFunctionConversions",
		"ResolvedDelegateCalls",
		"ResolvedDelegateTargets"
	];

	protected static void ClearResolvedMaps(Cvolo.Analysis.BindingContext context)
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

	protected static void AssertDriverAdmission(string fixture, bool accepted, bool freestanding)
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

	protected static string FindRepositoryRoot()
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

	protected static string Emit(string fixture, bool mir, bool includeTaggedBase = false)
	{
		_ = mir;
		using var generator = new CodeGenerator("scalar-parity", new TargetLayout());
		var (executable, file) = Prepare(fixture, generator, includeTaggedBase);
		var module = executable.GetVerifiedModule();
		var ir = generator.Emit(module, file);
		generator.Module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		return ir;
	}

	protected static (PreparedExecutableCompilation Executable, CompilationContext File) Prepare(string fixture, CodeGenerator generator, bool includeTaggedBase = false,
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
	protected static ProcessResult Execute(string ir, string directory, string name, string optimization, string? nativeSource = null)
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

	protected static ProcessStartInfo CreateProcess(string executable, string directory)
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
