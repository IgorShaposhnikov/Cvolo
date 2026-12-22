using System.Diagnostics;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// Package and native parity for checked Result calls across an installed package
/// boundary, sharing the producer's selected signatures and default metadata.
/// </summary>
public sealed class TryCatchPackageAcceptanceTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-try-result-package-" + Guid.NewGuid().ToString("N"));

	public TryCatchPackageAcceptanceTests()
	{
		Directory.CreateDirectory(_root);
	}

	[Fact]
	public void PackedResultProducerAndConsumerShareSelectedCheckedSemantics()
	{
		RequireClang();

		var producerDirectory = Path.Combine(_root, "producer");
		Directory.CreateDirectory(producerDirectory);
		File.WriteAllText(Path.Combine(producerDirectory, "ResultApi.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>ResultApi</AssemblyName>
    <PackageId>ResultApi</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(producerDirectory, "ResultApi.cvl"), """
namespace ResultApi;

public Result<int, TError> Read<TError>(int value, TError error)
{
    if (value < 0)
        return Result<int, TError> { Err: error };

    return Result<int, TError> { Ok: value };
}
""");

		var signingKey = Path.Combine(_root, "result.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(10, 32).Select(value => (byte)value).ToArray());
		var packagePath = Path.Combine(_root, "ResultApi.1.0.0.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = false
		});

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
    <PackageReference Include="ResultApi" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(consumerDirectory, "Main.cvl"), """
using ResultApi;

[Error]
enum LocalFailure : int
{
    Failed = 1
}

int main()
{
    var int result = 0;
    try
    {
        var int checkedValue = Read<LocalFailure>(-1, LocalFailure.Failed);
        result = checkedValue;
    }
    catch (LocalFailure.Failed)
    {
        result = result + 7;
    }

    var Result<int, LocalFailure> raw = Read<LocalFailure>(-1, LocalFailure.Failed);
    if (raw is Err)
    {
        result = result + 2;
    }

    try
    {
        var int value = Read<LocalFailure>(5, LocalFailure.Failed);
        result = result + value;
    }
    catch (LocalFailure.Failed)
    {
        result = -1;
    }

    return result == 14 ? 0 : 1;
}
""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["ResultApi"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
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
			Assert.Skip("clang not available; package checked-Result integration requires clang/LLVM.");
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
