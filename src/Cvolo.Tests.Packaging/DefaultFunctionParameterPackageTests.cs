using System.Diagnostics;
using Cvolo.Core.Packages;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

public sealed class DefaultFunctionParameterPackageTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-default-parameters-" + Guid.NewGuid().ToString("N"));

	public DefaultFunctionParameterPackageTests()
	{
		Directory.CreateDirectory(_root);
	}

	[Fact]
	public void PackedProducerDefaults_AreSerializedAndUsableByAnInstalledConsumer()
	{
		RequireClang();

		var producerDirectory = Path.Combine(_root, "producer");
		Directory.CreateDirectory(producerDirectory);
		File.WriteAllText(Path.Combine(producerDirectory, "DefaultApi.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>DefaultApi</AssemblyName>
    <PackageId>DefaultApi</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(producerDirectory, "DefaultApi.cvl"), """
namespace DefaultApi;

public int Add(int first, int second = 5)
{
    return first + second;
}
""");

		var signingKey = Path.Combine(_root, "default-parameters.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(64, 32).Select(value => (byte)value).ToArray());
		var packagePath = Path.Combine(_root, "DefaultApi.1.0.0.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});

		using (var archive = CvlArchiveReader.Read(packagePath))
		{
			var api = PackageApiMetadata.Read(archive);
			var unit = Assert.Single(api.Units);
			var function = Assert.Single(unit.Functions, candidate => candidate.Name == "Add");
			Assert.Equal(2, function.Parameters.Count);
			Assert.Null(function.Parameters[0].Default);
			var serializedDefault = function.Parameters[1].Default;
			Assert.NotNull(serializedDefault);
			Assert.Equal("Integer", serializedDefault.Kind);
			Assert.Equal("int", serializedDefault.TypeName);
			Assert.Equal("5", serializedDefault.Value);
		}

		var cache = new PackageCache(Path.Combine(_root, "cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);

		var consumerDirectory = Path.Combine(_root, "consumer");
		Directory.CreateDirectory(consumerDirectory);
		var projectPath = Path.Combine(consumerDirectory, "Consumer.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Consumer</AssemblyName>
    <PackageId>Consumer</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="DefaultApi" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(consumerDirectory, "Main.cvl"), """
using DefaultApi;

int main()
{
    return Add(1) == 6 ? 0 : 1;
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["DefaultApi"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(consumerDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, output) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, output);

		var executable = Path.Combine(consumerDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "Consumer.exe" : "Consumer");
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
			var exitCode = driver.Compile(projectPath, llvmOnly: false, isShared: false, emitIr: false, optLevel: "O0", verbose: false);
			return (exitCode, output.ToString() + error.ToString());
		}
		finally
		{
			Console.SetOut(originalOut);
			Console.SetError(originalError);
		}
	}

	private static void RequireClang()
	{
		if (NativeToolchain.FindClang() is null)
		{
			Assert.Skip("clang not available; package default-parameter integration requires clang/LLVM.");
		}
	}

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			try
			{
				Directory.Delete(_root, recursive: true);
			}
			catch (IOException)
			{
				// Compiler outputs can remain briefly locked on Windows; cleanup is best effort only.
			}
		}
	}
}
