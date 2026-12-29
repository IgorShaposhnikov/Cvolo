using System.Diagnostics;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// Producer/consumer coverage for the per-slice layout contract. The producer packs one host slice
/// and one 32-bit slice, persists a separate authoritative plan set for each, and the consumer
/// links and runs the host slice at both optimization levels.
/// </summary>
public sealed class TargetSpecificLayoutIntegrationTests : IDisposable
{
	private const string Expected = """
		Data: 8/4/0/1250
		Sequenced: 12/0/4337
		Nested: 0/1250
		Word: 16/8
		Generic: 8/116
		Padded: 24/16/24
		""";

	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-target-layout-" + Guid.NewGuid().ToString("N"));

	public TargetSpecificLayoutIntegrationTests()
	{
		Directory.CreateDirectory(_root);
	}

	/// <summary>
	/// Published slices carry distinct layout metadata, and the installed host slice executes with
	/// the producer's field order for optimized, sequential, nested and generic aggregates.
	/// </summary>
	[Fact]
	public void PackedLayouts_AreTargetSpecific_AndHostSliceExecutesWithProducerFieldOrder()
	{
		RequireClang();

		var host = TargetTriple.HostTriple();
		var secondary = SecondaryTarget();
		var producerDirectory = Path.Combine(_root, "producer");
		Directory.CreateDirectory(producerDirectory);

		File.WriteAllText(Path.Combine(producerDirectory, "LayoutAbi.cvlproj"), """
		<Project Sdk="Cvolo.Sdk">
		  <PropertyGroup>
		    <OutputType>Library</OutputType>
		    <AssemblyName>LayoutAbi</AssemblyName>
		    <PackageId>LayoutAbi</PackageId>
		    <Version>1.0.0</Version>
		  </PropertyGroup>
		</Project>
		""");

		// The byte/int/byte structs pin optimized versus sequential order. Word is deliberately
		// pointer-sized so the two published slices must persist different byte facts. Container
		// embeds an optimized struct, and Box<T> exercises a generic template in the consumer.
		File.WriteAllText(Path.Combine(producerDirectory, "LayoutAbi.cvl"), """
		namespace LayoutAbi;

		public struct Data
		{
		    public byte Kind;
		    public int Value;
		    public byte Flags;
		}

		[SequentialLayout]
		public struct Sequenced
		{
		    public byte Kind;
		    public int Value;
		    public byte Flags;
		}

		public struct Container
		{
		    public byte Tag;
		    public Data Item;
		    public byte Tail;
		}

		public struct Word
		{
		    public byte Marker;
		    public nint Pointer;
		}

		// The wide scalar must use the target ABI, not the host or pointer alignment.
		[SequentialLayout]
		public struct Wide
		{
		    public byte Kind;
		    public long Value;
		    public byte Flags;
		}

		public struct Box<T>
		{
		    public byte Marker;
		    public T Value;
		}

		[SequentialLayout]
		public struct PaddedCopy
		{
		    public byte Kind;
		    public long Value;
		    public int Count;
		}

		public int Sum(Data value) { return value.Kind + value.Value + value.Flags; }
		public int SumSequenced(Sequenced value) { return value.Kind + value.Value + value.Flags; }
		public int ReadContainer(Container value) { return value.Tag + value.Item.Value + value.Tail; }
		public int ReadBox(Box<int> value) { return value.Marker + value.Value; }
		public int ReadPaddedCopy(PaddedCopy value) { return value.Count; }
		""");

		var packagePath = Path.Combine(_root, "LayoutAbi.1.0.0.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = packagePath,
			Targets = [host, secondary],
		});

		using (var archive = CvlArchiveReader.Read(packagePath))
		{
			var api = PackageApiMetadata.Read(archive);
			Assert.NotEmpty(api.ResolveStructLayouts(host, IntPtr.Size));
			Assert.Equal(2, api.TargetLayouts.Count);

			var hostLayout = Assert.Single(api.TargetLayouts, layout => layout.Target == host);
			var secondaryLayout = Assert.Single(api.TargetLayouts, layout => layout.Target == secondary);
			Assert.Equal(LayoutCompatibility.CurrentRevision, hostLayout.LayoutRevision);
			Assert.Equal(LayoutCompatibility.CurrentRevision, secondaryLayout.LayoutRevision);
			Assert.Equal(IntPtr.Size, hostLayout.PointerBytes);
			Assert.Equal(4, secondaryLayout.PointerBytes);

			var hostWord = Assert.Single(hostLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Word");
			var secondaryWord = Assert.Single(secondaryLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Word");
			Assert.Equal(16, hostWord.Size);
			Assert.Equal(8, hostWord.Alignment);
			Assert.Equal(8, FieldOffset(hostWord, "Pointer"));
			Assert.Equal(8, secondaryWord.Size);
			Assert.Equal(4, secondaryWord.Alignment);
			Assert.Equal(4, FieldOffset(secondaryWord, "Pointer"));
			Assert.NotEqual(hostWord.Fingerprint, secondaryWord.Fingerprint);

			var secondaryWide = Assert.Single(secondaryLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Wide");
			var wideAlignment = OperatingSystem.IsWindows() ? 8 : 4;
			Assert.Equal(wideAlignment, secondaryWide.Alignment);
			Assert.Equal(wideAlignment == 8 ? 24 : 16, secondaryWide.Size);
			Assert.Equal(wideAlignment, FieldOffset(secondaryWide, "Value"));
			Assert.Equal(wideAlignment + 8, FieldOffset(secondaryWide, "Flags"));

			var hostData = Assert.Single(hostLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Data");
			Assert.Equal("Optimized", hostData.Policy);
			Assert.Equal(8, hostData.Size);
			Assert.Equal(4, FieldOffset(hostData, "Kind"));
			Assert.Equal(0, FieldOffset(hostData, "Value"));
			Assert.Equal(5, FieldOffset(hostData, "Flags"));

			var hostSequenced = Assert.Single(hostLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Sequenced");
			Assert.Equal("Sequential", hostSequenced.Policy);
			Assert.Equal(12, hostSequenced.Size);
			Assert.Equal(0, FieldOffset(hostSequenced, "Kind"));

			var hostContainer = Assert.Single(hostLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Container");
			Assert.Equal(12, hostContainer.Size);
			Assert.Equal(0, FieldOffset(hostContainer, "Item"));

			var hostPaddedCopy = Assert.Single(hostLayout.StructLayouts, layout => layout.Name == "LayoutAbi.PaddedCopy");
			Assert.Equal("Sequential", hostPaddedCopy.Policy);
			Assert.Equal(24, hostPaddedCopy.Size);
			Assert.Equal(0, FieldOffset(hostPaddedCopy, "Kind"));
			Assert.Equal(8, FieldOffset(hostPaddedCopy, "Value"));
			Assert.Equal(16, FieldOffset(hostPaddedCopy, "Count"));

			// Generic templates have no single concrete plan; their closed specializations are
			// computed by the consumer from the same service that consumes imported struct plans.
			Assert.DoesNotContain(hostLayout.StructLayouts, layout => layout.Name == "LayoutAbi.Box`1");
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
		    <PackageReference Include="LayoutAbi" Version="1.0.0" />
		  </ItemGroup>
		</Project>
		""");
		File.WriteAllText(Path.Combine(consumerDirectory, "Main.cvl"), """
		using System;
		using LayoutAbi;

		int main()
		{
		    val Data data = Data { Kind: (byte)7, Value: 1234, Flags: (byte)9 };
		    val Sequenced sequenced = Sequenced { Kind: (byte)5, Value: 4321, Flags: (byte)11 };
		    val Container container = Container { Tag: (byte)3, Item: data, Tail: (byte)13 };
		    val Box<int> box = Box<int> { Marker: (byte)17, Value: 99 };
		    val PaddedCopy padded = PaddedCopy { Kind: (byte)2, Value: (long)123456789, Count: 24 };

		    Console.WriteLine($"Data: {sizeof<Data>()}/{offsetof<Data>(Kind)}/{offsetof<Data>(Value)}/{Sum(data)}");
		    Console.WriteLine($"Sequenced: {sizeof<Sequenced>()}/{offsetof<Sequenced>(Kind)}/{SumSequenced(sequenced)}");
		    Console.WriteLine($"Nested: {offsetof<Container>(Item)}/{ReadContainer(container)}");
		    Console.WriteLine($"Word: {sizeof<Word>()}/{offsetof<Word>(Pointer)}");
		    Console.WriteLine($"Generic: {sizeof<Box<int>>()}/{ReadBox(box)}");
		    Console.WriteLine($"Padded: {sizeof<PaddedCopy>()}/{offsetof<PaddedCopy>(Count)}/{ReadPaddedCopy(padded)}");
		    return 0;
		}
		""");

		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["LayoutAbi"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(consumerDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var executable = Path.Combine(consumerDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "Consumer.exe" : "Consumer");

		foreach (var optLevel in new[] { "O0", "O3" })
		{
			var (exitCode, buildOutput) = CompileWithCapturedOutput(driver, projectPath, optLevel);
			Assert.True(exitCode == 0, buildOutput);
			Assert.True(File.Exists(executable), $"Expected compiler output '{executable}'.");
			Assert.Single(System.Text.RegularExpressions.Regex.Matches(buildOutput, "CVL1003"));
			Assert.Contains("is 24 bytes", buildOutput);

			var (runCode, stdout, stderr) = RunExecutable(executable);
			Assert.Equal(0, runCode);
			Assert.Equal(string.Empty, stderr);
			Assert.Equal(Expected.Replace("\r\n", "\n"), stdout.Replace("\r\n", "\n").Trim());
		}
	}

	private static long FieldOffset(PackageStructLayout layout, string name)
	{
		var field = Assert.Single(layout.Fields, candidate => candidate.Name == name);
		return field.Offset;
	}

	private static string SecondaryTarget()
	{
		if (OperatingSystem.IsWindows())
			return "i686-pc-windows-msvc";
		return OperatingSystem.IsMacOS() ? "i686-apple-darwin" : "i686-pc-linux-gnu";
	}

	private static void RequireClang()
	{
		if (NativeToolchain.FindClang() is null)
			Assert.Skip("clang not available; target-specific package integration requires clang/LLVM.");
	}

	private static (int ExitCode, string Output) CompileWithCapturedOutput(
		ICompilerDriver driver,
		string projectPath,
		string optLevel)
	{
		var originalOut = Console.Out;
		var originalError = Console.Error;
		using var output = new StringWriter();
		using var error = new StringWriter();
		try
		{
			Console.SetOut(output);
			Console.SetError(error);
			var exitCode = driver.Compile(projectPath, llvmOnly: false, isShared: false, emitIr: false, optLevel: optLevel, verbose: true);
			return (exitCode, output.ToString() + error.ToString());
		}
		finally
		{
			Console.SetOut(originalOut);
			Console.SetError(originalError);
		}
	}

	private static (int ExitCode, string Stdout, string Stderr) RunExecutable(string executable)
	{
		using var process = Process.Start(new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});
		Assert.NotNull(process);

		var stdout = process!.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		Assert.True(process.WaitForExit(10_000), $"Compiled app '{executable}' did not exit within 10 seconds.");
		return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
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
			// Compiler outputs can remain briefly locked on Windows; cleanup is best effort only.
		}
	}
}
