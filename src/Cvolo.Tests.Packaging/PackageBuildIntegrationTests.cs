using System.Diagnostics;
using Cvolo.CLI.Packages;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Packages;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

public sealed class PackageBuildIntegrationTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-package-build-" + Guid.NewGuid().ToString("N"));

	public PackageBuildIntegrationTests()
	{
		Directory.CreateDirectory(_root);
	}

	[Fact]
	public void Build_AppUsingPackedLibrary_ImportsCvoloModuleWithoutCAbi()
	{
		RequireClang();

		var libraryDirectory = Path.Combine(_root, "libfoo");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "Foo.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>Foo</AssemblyName>
    <PackageId>Foo</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "Foo.cvl"), """
namespace Foo;

public struct Pair {
    public int X;
    public int Y;
}

public enum Mode : byte {
    Slow = 0,
    Fast = 1
}

public global int Bias = 5;

public int AddPair(Pair pair) {
    return pair.X + pair.Y;
}
""");

		var signingKey = Path.Combine(_root, "dev.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(_root, "Foo.1.0.0.cvlib");
		PackPipeline.Execute(libraryDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});

		var cache = new PackageCache(Path.Combine(_root, "cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);

		var appDirectory = Path.Combine(_root, "app");
		Directory.CreateDirectory(appDirectory);
		var projectPath = Path.Combine(appDirectory, "App.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Foo" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(appDirectory, "Main.cvl"), """
using Foo;

int main() {
    Pair pair = Pair { X: 2, Y: 3 };
    Mode mode = Mode.Fast;
    return AddPair(pair) + Bias + (int)mode - 11;
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["Foo"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(appDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, buildOutput);

		var executable = Path.Combine(appDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "App.exe" : "App");
		Assert.True(File.Exists(executable), $"Expected compiler output '{executable}'.");
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Build_AppUsingGenericPackageTemplates_RehydratesSector5WithoutCAbi(bool stripSource)
	{
		RequireClang();

		var libraryDirectory = Path.Combine(_root, "libgeneric");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "Generic.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>GenericLib</AssemblyName>
    <PackageId>GenericLib</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "Generic.cvl"), """
namespace GenericLib;

public struct Box<T> {
    public T Value;
}

struct Hidden<T>
{
    T Value;
}

alias Storage<T> = Hidden<T>;

public T Identity<T>(T value)
{
    Storage<T> local = Hidden<T> { Value: value };
    return local.Value;
}
""");

		var signingKey = Path.Combine(_root, "generic.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(16, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(_root, "GenericLib.1.0.0.cvlib");
		PackPipeline.Execute(libraryDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = stripSource
		});

		var cache = new PackageCache(Path.Combine(_root, "generic-cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);

		var appDirectory = Path.Combine(_root, "generic-app");
		Directory.CreateDirectory(appDirectory);
		var projectPath = Path.Combine(appDirectory, "App.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="GenericLib" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(appDirectory, "Main.cvl"), stripSource ? """
using GenericLib;

int main()
{
    Box<int> box = Box<int> { Value: 21 };
    return Identity<int>(box.Value) - 21;
}
""" : """
using GenericLib;

int main()
{
    Box<int> box = Box<int> { Value: 21 };
    return Identity<int>(box.Value) - 21;
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["GenericLib"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(appDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath);
		if (stripSource)
		{
			Assert.NotEqual(0, exitCode);
			Assert.Contains("CVL4231", buildOutput, StringComparison.Ordinal);
			return;
		}

		Assert.True(exitCode == 0, buildOutput);

		var executable = Path.Combine(appDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "App.exe" : "App");
		Assert.True(File.Exists(executable));
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}


	[Fact]
	public void Build_AppUsingPackageContractsAndExtensions_RehydratesSector5WithoutCAbi()
	{
		RequireClang();

		var libraryDirectory = Path.Combine(_root, "libcontracts");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "Contracts.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>Contracts</AssemblyName>
    <PackageId>Contracts</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "Contracts.cvl"), """
namespace Contracts;

public interface IValue {
    int Value();
}

public protocol IOffset {
    int Offset();
}

public struct Box {
    public int N;
}

public extension Box : IValue {
    public int Value() {
        return N;
    }

    public int Offset() {
        return 2;
    }
}

public int Read(IValue value) {
    return value.Value();
}

public int ReadOffset(IOffset value) {
    return value.Offset();
}
""");

		var signingKey = Path.Combine(_root, "contracts.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(48, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(_root, "Contracts.1.0.0.cvlib");
		PackPipeline.Execute(libraryDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()]
		});

		using (var archive = CvlArchiveReader.Read(packagePath))
		{
			var api = PackageApiMetadata.Read(archive);
			var apiUnit = Assert.Single(api.Units);
			Assert.Single(apiUnit.Structs);
			Assert.Empty(apiUnit.Functions);

			var templateUnits = PackageTemplateSource.Read(archive, "Contracts", "1.0.0");
			var templateUnit = Assert.Single(templateUnits);
			var members = templateUnit.NamespaceDeclaration!.Members;
			Assert.Contains(members, member => member is InterfaceDeclarationSyntax { Name: "IValue" });
			Assert.Contains(members, member => member is ProtocolDeclarationSyntax { Name: "IOffset" });
			Assert.Contains(members, member => member is ExtensionDeclarationSyntax { ExtendedTypeName: "Box" });
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Read" });
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadOffset" });
		}

		var cache = new PackageCache(Path.Combine(_root, "contracts-cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);

		var appDirectory = Path.Combine(_root, "contracts-app");
		Directory.CreateDirectory(appDirectory);
		var projectPath = Path.Combine(appDirectory, "App.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Contracts" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(appDirectory, "Main.cvl"), """
using Contracts;

int main() {
    Box box = Box { N: 40 };
    return Read(box) + ReadOffset(box) - 42;
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["Contracts"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(appDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, buildOutput);

		var executable = Path.Combine(appDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "App.exe" : "App");
		Assert.True(File.Exists(executable));
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}

	[Fact]
	public void LocalWorkflow_PackAddBuildRun_UsesCvoloModuleImport()
	{
		RequireClang();

		var feedDirectory = Path.Combine(_root, "feed");
		Directory.CreateDirectory(feedDirectory);

		var libraryDirectory = Path.Combine(_root, "libfoo-cli");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "Foo.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>Foo</AssemblyName>
    <PackageId>Foo</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "Foo.cvl"), """
namespace Foo;

public struct Pair {
    public int X;
    public int Y;
}

public enum Mode : byte {
    Slow = 0,
    Fast = 1
}

public global int Bias = 5;

public int AddPair(Pair pair) {
    return pair.X + pair.Y;
}
""");

		var signingKey = Path.Combine(_root, "workflow.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(feedDirectory, "Foo.1.0.0.cvlib");
		using var packOutput = new StringWriter();
		using var packError = new StringWriter();
		var pack = new PackCommand(packOutput, packError);

		var packExitCode = pack.Parse($"\"{libraryDirectory}\" --output \"{packagePath}\" --sign \"{signingKey}\" --strip-source").Invoke();

		Assert.Equal(0, packExitCode);
		Assert.True(File.Exists(packagePath));
		Assert.Contains("Packed Foo 1.0.0", packOutput.ToString());
		Assert.Equal(string.Empty, packError.ToString());

		var appDirectory = Path.Combine(_root, "app-cli");
		Directory.CreateDirectory(appDirectory);
		var projectPath = Path.Combine(appDirectory, "App.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
    <LocalFeed>../feed</LocalFeed>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(appDirectory, "Main.cvl"), """
using Foo;

int main() {
    Pair pair = Pair { X: 20, Y: 22 };
    Mode mode = Mode.Fast;
    return AddPair(pair) + Bias + (int)mode - 48;
}
""");

		var cache = new PackageCache(Path.Combine(_root, "workflow-cache"));
		using var pkgOutput = new StringWriter();
		using var pkgError = new StringWriter();
		var pkg = new PkgCommand(cache, new PackageInstaller(cache), () => appDirectory, pkgOutput, pkgError);

		var addExitCode = pkg.Parse("add Foo --version ^1.0.0").Invoke();

		Assert.Equal(0, addExitCode);
		Assert.Equal(string.Empty, pkgError.ToString());
		Assert.True(File.Exists(Path.Combine(appDirectory, "cvolo.lock.json")));
		Assert.True(File.Exists(Path.Combine(cache.GetPackageDirectory("Foo", "1.0.0"), "Foo.cvlib")));
		var manifest = ProjectManifest.Load(projectPath);
		var reference = Assert.Single(manifest.Dependencies);
		Assert.Equal("Foo", reference.Id);
		Assert.Equal("^1.0.0", reference.Version);

		var lockFile = LockFile.Read(Path.Combine(appDirectory, "cvolo.lock.json"));
		Assert.True(lockFile.Packages.TryGetValue("Foo", out var locked));
		Assert.Equal("1.0.0", locked!.Resolved);
		Assert.Equal(LocalFeed.ComputeHash(packagePath), locked.ContentHash);

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (buildExitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(buildExitCode == 0, buildOutput);

		var executable = Path.Combine(appDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "App.exe" : "App");
		Assert.True(File.Exists(executable), $"Expected compiler output '{executable}'.");
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}

	private static (int ExitCode, string Output) CompileWithCapturedOutput(ICompilerDriver driver, string projectPath)
	{
		var originalOut = Console.Out;
		var originalError = Console.Error;
		using var output = new StringWriter();
		using var error = new StringWriter();
		try
		{
			Console.SetOut(output);
			Console.SetError(error);
			var exitCode = driver.Compile(projectPath, llvmOnly: false, isShared: false, emitIr: false, optLevel: "O0", verbose: true);
			return (exitCode, output.ToString() + error.ToString());
		}
		finally
		{
			Console.SetOut(originalOut);
			Console.SetError(originalError);
		}
	}

	/// <summary>
	/// Verifies that closed generic interface and protocol references survive a real package round trip.
	/// </summary>
	[Fact]
	public void Build_AppUsingGenericInterfacePackage_RehydratesClosedContract()
	{
		RequireClang();

		var libraryDirectory = Path.Combine(_root, "libgenericcontracts");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "GenericContracts.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>GenericContracts</AssemblyName>
    <PackageId>GenericContracts</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "GenericContracts.cvl"), """
namespace GenericContracts;

public interface ISource<T>
{
    int Get();
}

public struct Source<T>
{
    public int N;
}

public extension Source<T> : ISource<T>
{
    public int Get()
    {
        return N;
    }
}

public int ReadInt(ISource<int> source)
{
    return source.Get();
}

public protocol IReader<T> for ISource<T>
{
    int Get();
}

public int ReadProtocol(IReader<int> source)
{
    val local = source;
    return local.Get();
}
""");

		var signingKey = Path.Combine(_root, "generic-contracts.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(64, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(_root, "GenericContracts.1.0.0.cvlib");
		PackPipeline.Execute(libraryDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()]
		});

		using (var archive = CvlArchiveReader.Read(packagePath))
		{
			var api = PackageApiMetadata.Read(archive);
			var apiUnit = Assert.Single(api.Units);
			Assert.Empty(apiUnit.Functions);

			var templateUnits = PackageTemplateSource.Read(archive, "GenericContracts", "1.0.0");
			var templateUnit = Assert.Single(templateUnits);
			var members = templateUnit.NamespaceDeclaration!.Members;
			Assert.Contains(members, member => member is InterfaceDeclarationSyntax { Name: "ISource" });
			Assert.Contains(members, member => member is ExtensionDeclarationSyntax { ExtendedTypeName: "Source" });
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadInt" });
			Assert.Contains(members, member => member is ProtocolDeclarationSyntax { Name: "IReader" });
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadProtocol" });
		}

		var cache = new PackageCache(Path.Combine(_root, "generic-contracts-cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);

		var appDirectory = Path.Combine(_root, "generic-contracts-app");
		Directory.CreateDirectory(appDirectory);
		var projectPath = Path.Combine(appDirectory, "App.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="GenericContracts" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(appDirectory, "Main.cvl"), """
using GenericContracts;

int main()
{
    Source<int> source = Source<int>
    {
        N = 42
    };
    if (ReadInt(source) != 42)
    {
        return 1;
    }

    return ReadProtocol(source) - 42;
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["GenericContracts"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(appDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, buildOutput);

		var executable = Path.Combine(appDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "App.exe" : "App");
		Assert.True(File.Exists(executable));
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}

	/// <summary>
	/// A source-backed package retains its private definition environment while
	/// the permitted use-site evidence selects distinct concrete implementations.
	/// Equivalent evidence from another import environment executes the same result.
	/// </summary>
	[Fact]
	public void Build_AppUsingPackagedProtocol_PreservesSelectedWitnesses()
	{
		RequireClang();

		var libraryDirectory = Path.Combine(_root, "libevidence");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "EvidenceLib.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>EvidenceLib</AssemblyName>
    <PackageId>EvidenceLib</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "Contract.cvl"), """
/// <summary>
/// Feature: Imported structural evidence crosses producer-private generic calls.
/// </summary>
namespace EvidenceLib;

public protocol IWorker
{
    int Work();
}

int Offset()
{
    return 100;
}

int ForwardGeneric<T>(T worker)
    where T : IWorker
{
    val local = worker;
    return local.Work() + Offset();
}

int Forward(IWorker worker)
{
    val local = worker;
    return ForwardGeneric(local);
}

public int Use(IWorker worker)
{
    val local = worker;
    return Forward(local);
}
""");

		var signingKey = Path.Combine(_root, "evidence.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(32, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(_root, "EvidenceLib.1.0.0.cvlib");
		PackPipeline.Execute(libraryDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()]
		});

		using (var archive = CvlArchiveReader.Read(packagePath))
		{
			var template = Assert.Single(PackageTemplateSource.Read(archive, "EvidenceLib", "1.0.0"));
			var members = template.NamespaceDeclaration!.Members;
			Assert.Contains(members, member => member is ProtocolDeclarationSyntax { Name: "IWorker" });
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Use" });
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Forward" } function && function.Visibility != Visibility.Public);
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ForwardGeneric" } function && function.Visibility != Visibility.Public);
			Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Offset" } function && function.Visibility != Visibility.Public);
		}

		var cache = new PackageCache(Path.Combine(_root, "evidence-cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);

		var appDirectory = Path.Combine(_root, "evidence-app");
		Directory.CreateDirectory(appDirectory);
		var projectPath = Path.Combine(appDirectory, "App.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>App</AssemblyName>
    <PackageId>App</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="EvidenceLib" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(appDirectory, "Main.cvl"), """
/// <summary>
/// Feature: Distinct witnesses survive a package round trip and execute independently.
/// </summary>
struct Point
{
    public int X;
}

int main()
{
    val first = CallerA.Run();
    val second = CallerB.Run();
    val third = CallerAgain.Run();
    return first == 111 && second == 122 && third == 111 ? 0 : 1;
}
""");
		File.WriteAllText(Path.Combine(appDirectory, "Alpha.cvl"), """
/// <summary>
/// Feature: Alpha supplies the first use-site implementation.
/// </summary>
namespace Alpha;

extension Point
{
    int Work()
    {
        return 11;
    }
}

int Offset()
{
    return 900;
}
""");
		File.WriteAllText(Path.Combine(appDirectory, "Beta.cvl"), """
/// <summary>
/// Feature: Beta supplies a different implementation of the same requirement.
/// </summary>
namespace Beta;

extension Point
{
    int Work()
    {
        return 22;
    }
}
""");
		File.WriteAllText(Path.Combine(appDirectory, "Irrelevant.cvl"), """
/// <summary>
/// Feature: An unrelated import cannot change the producer's private helper.
/// </summary>
namespace Irrelevant;

int Offset()
{
    return 800;
}
""");
		File.WriteAllText(Path.Combine(appDirectory, "CallerA.cvl"), """
/// <summary>
/// Feature: The first consumer selects Alpha's witness.
/// </summary>
using EvidenceLib;
using Alpha;

namespace CallerA;

int Run()
{
    Point point(X: 1);
    return Use(point);
}
""");
		File.WriteAllText(Path.Combine(appDirectory, "CallerB.cvl"), """
/// <summary>
/// Feature: The second consumer selects Beta's witness.
/// </summary>
using EvidenceLib;
using Beta;

namespace CallerB;

int Run()
{
    Point point(X: 1);
    return Use(point);
}
""");
		File.WriteAllText(Path.Combine(appDirectory, "CallerAgain.cvl"), """
/// <summary>
/// Feature: Additional unrelated imports preserve equivalent evidence.
/// </summary>
using EvidenceLib;
using Alpha;
using Irrelevant;

namespace CallerAgain;

int Run()
{
    Point point(X: 1);
    return Use(point);
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["EvidenceLib"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(appDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, buildOutput);

		var executable = Path.Combine(appDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "App.exe" : "App");
		Assert.True(File.Exists(executable));
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);
		Assert.True(process!.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		Assert.Equal(0, process.ExitCode);
	}

	private static void RequireClang()
	{
		if (NativeToolchain.FindClang() is null)
			Assert.Skip("clang not available; package Sector 3 build integration requires clang/LLVM.");
	}


	public void Dispose()
	{
		try
		{
			if (Directory.Exists(_root))
				Directory.Delete(_root, recursive: true);
		}
		catch
		{
			// Best-effort cleanup; failed compiler output can remain locked briefly on Windows.
		}
	}
}
