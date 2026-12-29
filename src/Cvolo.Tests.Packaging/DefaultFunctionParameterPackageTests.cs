using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Compiler.Tooling;
using Cvolo.Core.AST.Expressions;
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
		var producerSourcePath = Path.Combine(producerDirectory, "DefaultApi.cvl");
		File.WriteAllText(producerSourcePath, """
namespace DefaultApi;

public int Add(int first, int second = 5)
{
    return first + second;
}

public ulong Half(ulong value = 18446744073709551615UL / 2UL)
{
    return value;
}

public long Wrapped(long value = 2147483647 + 1)
{
    return value;
}

public double Rounded(double value = 16777217.0f)
{
    return value;
}

public enum Mode : ulong
{
    High = 9223372036854775808UL
}

public Mode Select(Mode value = Mode.High)
{
    return value;
}

enum HiddenMode : byte
{
    First,
    Second
}

public int CountModes(int value = HiddenMode.Count)
{
    return value;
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

			var half = Assert.Single(unit.Functions, candidate => candidate.Name == "Half");
			Assert.Equal("9223372036854775807", Assert.Single(half.Parameters).Default!.Value);

			var wrapped = Assert.Single(unit.Functions, candidate => candidate.Name == "Wrapped");
			Assert.Equal("-2147483648", Assert.Single(wrapped.Parameters).Default!.Value);

			var rounded = Assert.Single(unit.Functions, candidate => candidate.Name == "Rounded");
			Assert.Equal("4170000000000000", Assert.Single(rounded.Parameters).Default!.FloatingBits);

			var select = Assert.Single(unit.Functions, candidate => candidate.Name == "Select");
			var enumDefault = Assert.Single(select.Parameters).Default!;
			Assert.StartsWith("type-key-v1:", enumDefault.EnumIdentity);
			Assert.Equal("8000000000000000", enumDefault.EnumBits);

			Assert.DoesNotContain(unit.Enums, candidate => candidate.Name == "HiddenMode");
			var countModes = Assert.Single(unit.Functions, candidate => candidate.Name == "CountModes");
			var countDefault = Assert.Single(countModes.Parameters).Default!;
			Assert.Equal("Integer", countDefault.Kind);
			Assert.Equal("int", countDefault.TypeName);
			Assert.Equal("2", countDefault.Value);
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
    return Add(1) == 6 && Half() == 9223372036854775807UL
        && Half() == Half(18446744073709551615UL / 2UL)
        && Wrapped() == (-2147483647L - 1L)
        && Wrapped() == Wrapped(2147483647 + 1)
        && Rounded() == 16777216.0 && Rounded() == Rounded(16777217.0f)
        && Select() == Mode.High && Select() == Select(Mode.High)
        && CountModes() == 2 && CountModes() == CountModes(2) ? 0 : 1;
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

		// Change only the producer-private dependency, not the public signature.
		// A new build must bake the new value while the original archive remains unchanged.
		var producerSource = File.ReadAllText(producerSourcePath);
		var updatedSource = producerSource.Replace("    Second", "    Second,\n    Third", StringComparison.Ordinal);
		Assert.NotEqual(producerSource, updatedSource);
		File.WriteAllText(producerSourcePath, updatedSource);

		var rebuiltPackagePath = Path.Combine(_root, "DefaultApi.rebuilt.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = rebuiltPackagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});

		AssertPrivateEnumDefault(packagePath, "2");
		AssertPrivateEnumDefault(rebuiltPackagePath, "3");
	}

	/// <summary>
	/// A prebuilt caller keeps the baked default from its producer archive while a
	/// caller recompiled against the updated public default obtains the new value;
	/// explicit full-arity calls remain unchanged across the producer update.
	/// </summary>
	[Fact]
	public void PrebuiltCallerRetainsBakedDefaultWhenProducerUpdatesPublicDefault()
	{
		RequireClang();

		var producerDirectory = Path.Combine(_root, "swap-producer");
		Directory.CreateDirectory(producerDirectory);
		File.WriteAllText(Path.Combine(producerDirectory, "SwapApi.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>SwapApi</AssemblyName>
    <PackageId>SwapApi</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		var producerSourcePath = Path.Combine(producerDirectory, "SwapApi.cvl");
		File.WriteAllText(producerSourcePath, """
namespace SwapApi;

public int Add(int first, int second = 10)
{
    return first + second;
}
""");
		var signingKey = Path.Combine(_root, "swap.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(128, 32).Select(value => (byte)value).ToArray());
		var firstArchive = Path.Combine(_root, "SwapApi.first.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = firstArchive,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});
		Assert.Equal("10", ReadAddDefault(firstArchive));

		var firstExecutable = CompileConsumerWithDefault("first", firstArchive, expectedDefaultSum: 12);
		var prebuiltExecutable = Path.Combine(_root, "prebuilt-consumer" + Path.GetExtension(firstExecutable));
		File.Copy(firstExecutable, prebuiltExecutable, overwrite: true);
		RunExecutableAndAssertZero(firstExecutable);

		var originalSource = File.ReadAllText(producerSourcePath);
		var updatedSource = originalSource.Replace("second = 10", "second = 20", StringComparison.Ordinal);
		Assert.NotEqual(originalSource, updatedSource);
		File.WriteAllText(producerSourcePath, updatedSource);
		var secondArchive = Path.Combine(_root, "SwapApi.second.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = secondArchive,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});
		Assert.Equal("10", ReadAddDefault(firstArchive));
		Assert.Equal("20", ReadAddDefault(secondArchive));

		var rebuiltExecutable = CompileConsumerWithDefault("second", secondArchive, expectedDefaultSum: 22);
		RunExecutableAndAssertZero(rebuiltExecutable);
		RunExecutableAndAssertZero(prebuiltExecutable);
	}

	private static string ReadAddDefault(string packagePath)
	{
		using var archive = CvlArchiveReader.Read(packagePath);
		var api = PackageApiMetadata.Read(archive);
		var function = Assert.Single(Assert.Single(api.Units).Functions, candidate => candidate.Name == "Add");
		var parameter = Assert.Single(function.Parameters, candidate => candidate.Name == "second");
		Assert.NotNull(parameter.Default);
		return parameter.Default!.Value;
	}

	private string CompileConsumerWithDefault(string suffix, string packagePath, int expectedDefaultSum)
	{
		var root = Path.Combine(_root, "swap-consumer-" + suffix);
		Directory.CreateDirectory(root);
		var cache = new PackageCache(Path.Combine(root, "cache"));
		new PackageInstaller(cache).InstallFromFile(packagePath);
		var projectDirectory = Path.Combine(root, "project");
		Directory.CreateDirectory(projectDirectory);
		var projectPath = Path.Combine(projectDirectory, "Consumer.cvlproj");
		File.WriteAllText(projectPath, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Consumer</AssemblyName>
    <PackageId>Consumer</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SwapApi" Version="1.0.0" />
  </ItemGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(projectDirectory, "Main.cvl"), $"using SwapApi;\nint main() {{ return Add(2) == {expectedDefaultSum} && Add(2, 20) == 22 && Add(2, 10) == 12 ? 0 : 1; }}\n");
		new LockFile
		{
			Sources = [],
			Packages = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase)
			{
				["SwapApi"] = new("1.0.0", LocalFeed.ComputeHash(packagePath), new Dictionary<string, string>())
			}
		}.Write(Path.Combine(projectDirectory, "cvolo.lock.json"));

		var driverType = typeof(ICompilerDriver).Assembly.GetType("Cvolo.Drivers.CompilerDriver", throwOnError: true)!;
		var driver = Assert.IsAssignableFrom<ICompilerDriver>(Activator.CreateInstance(driverType, cache));
		var (exitCode, output) = CompileWithCapturedOutput(driver, projectPath);
		Assert.True(exitCode == 0, output);
		var executable = Path.Combine(projectDirectory, "bin", "Debug", OperatingSystem.IsWindows() ? "Consumer.exe" : "Consumer");
		Assert.True(File.Exists(executable), $"Expected compiler output '{executable}'.");
		return executable;
	}

	private static void RunExecutableAndAssertZero(string executable)
	{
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
	/// Source declarations, stripped package metadata, and the tooling capture
	/// consumer agree on canonical floating bits, enum identity/variant bits,
	/// and private-enum lowering.
	/// </summary>
	[Fact]
	public void SourceStrippedPackageAndToolingCaptureAgreeOnCanonicalDefaults()
	{
		RequireClang();

		var producerDirectory = Path.Combine(_root, "parity-producer");
		Directory.CreateDirectory(producerDirectory);
		File.WriteAllText(Path.Combine(producerDirectory, "Parity.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>Parity</AssemblyName>
    <PackageId>Parity</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(producerDirectory, "Parity.cvl"), """
namespace Parity;

public float NegativeZero(float value = -0.0f)
{
    return value;
}

public double NegativeZeroDouble(double value = -0.0)
{
    return value;
}

public enum Mode : ulong
{
    High = 9223372036854775808UL
}

public Mode Select(Mode value = Mode.High)
{
    return value;
}

enum HiddenMode : byte
{
    First,
    Second
}

public int CountModes(int value = HiddenMode.Count)
{
    return value;
}
""");
		var signingKey = Path.Combine(_root, "parity.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(96, 32).Select(value => (byte)value).ToArray());
		var packagePath = Path.Combine(_root, "Parity.1.0.0.cvlib");
		PackPipeline.Execute(producerDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()],
			StripSource = true
		});

		var sourceProject = CvoloWorkspace.Create().OpenProject(producerDirectory);
		var sourceDefaults = ReadSourceDefaults(sourceProject.InitialSnapshot, "Parity");
		PackageApiMetadata api;
		using (var archive = CvlArchiveReader.Read(packagePath))
		{
			api = PackageApiMetadata.Read(archive);
		}

		var packageDefaults = api.GetCallableDefaults();
		Assert.Equal(packageDefaults.Count, sourceDefaults.Count);
		foreach (var (key, packageDefault) in packageDefaults)
		{
			var sourceDefault = sourceDefaults[key];
			Assert.Equal(packageDefault.Kind, sourceDefault.Kind);
			Assert.Equal(packageDefault.TypeName, sourceDefault.TypeName);
			Assert.Equal(packageDefault.Value, sourceDefault.Value);
			Assert.Equal(packageDefault.EnumTypeName, sourceDefault.EnumTypeName);
			Assert.Equal(packageDefault.FloatingBits, sourceDefault.FloatingBits);
			Assert.Equal(packageDefault.EnumBits, sourceDefault.EnumBits);
			Assert.Equal(packageDefault.DisplayText, sourceDefault.DisplayText);
			Assert.True(sourceDefault.EnumIdentity is null || sourceDefault.EnumIdentity == packageDefault.EnumIdentity);
		}

		var consumerDirectory = Path.Combine(_root, "parity-consumer");
		Directory.CreateDirectory(consumerDirectory);
		var consumerProject = Path.Combine(consumerDirectory, "Consumer.cvlproj");
		File.WriteAllText(consumerProject, """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Consumer</AssemblyName>
    <PackageId>Consumer</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(consumerDirectory, "Main.cvl"), "using Parity;\nint main() { return 0; }\n");
		File.Delete(consumerProject);
		var workspace = CvoloWorkspace.Create();
		var capture = Assert.IsType<CaptureResult.Captured>(
			workspace.CaptureUniverseV1(
				new ToolingCaptureRequest(consumerDirectory, LibraryPaths: [packagePath]),
				FileSystemCompilerInputReader.Instance, cancellation: TestContext.Current.CancellationToken));
		var ready = Assert.IsType<BuildResult.Ready>(workspace.BuildSnapshotFromCaptureV1(capture.Capture, cancellation: TestContext.Current.CancellationToken));
		var external = Assert.Single(ready.Snapshot.ExternalUnits, unit => unit.PackageId == "Parity");
		var capturedDefaults = external.CallableDefaults;
		Assert.NotNull(capturedDefaults);
		Assert.Equal(packageDefaults.Count, capturedDefaults!.Count);
		foreach (var (key, packageDefault) in packageDefaults)
		{
			Assert.Equal(packageDefault, capturedDefaults[key]);
		}

		var floatDefault = Assert.Single(packageDefaults, pair => pair.Value.TypeName == "float").Value;
		Assert.Equal("-0", floatDefault.Value);
		Assert.Equal("80000000", floatDefault.FloatingBits);
		var doubleDefault = Assert.Single(packageDefaults, pair => pair.Value.TypeName == "double").Value;
		Assert.Equal("-0", doubleDefault.Value);
		Assert.Equal("8000000000000000", doubleDefault.FloatingBits);
		var enumDefault = Assert.Single(packageDefaults, pair => pair.Value.Kind == BoundDefaultArgumentKind.EnumValue).Value;
		Assert.StartsWith("type-key-v1:", enumDefault.EnumIdentity);
		Assert.Equal("8000000000000000", enumDefault.EnumBits);
		var hiddenDefault = Assert.Single(packageDefaults, pair => pair.Key.Contains("CountModes", StringComparison.Ordinal)).Value;
		Assert.Equal(BoundDefaultArgumentKind.Integer, hiddenDefault.Kind);
		Assert.Equal("2", hiddenDefault.Value);
	}

	private static IReadOnlyDictionary<string, BoundDefaultArgument> ReadSourceDefaults(ProjectSnapshot snapshot, string namespaceName)
	{
		var context = snapshot.GetAnalysis().BinderContext!;
		var result = new Dictionary<string, BoundDefaultArgument>(StringComparer.Ordinal);
		foreach (var (declaration, symbol) in context.DeclaredFunctionSymbols)
		{
			var parameters = declaration.Parameters;
			var parameterTypes = parameters.Select(parameter => parameter.Type).ToArray();
			for (var index = 0; index < parameters.Count; index++)
			{
				var parameter = symbol.DeclaredParameters[index];
				if (parameter.DefaultArgument is not { } defaultArgument)
				{
					continue;
				}

				result[PackageApiMetadata.DefaultArgumentKey(namespaceName, declaration.Name, parameterTypes, index)] = defaultArgument;
			}
		}

		return result;
	}

	/// <summary>
	/// The public default payload is a canonical integer; the private enum
	/// that produced it is not needed to reconstruct the public callable.
	/// </summary>
	private static void AssertPrivateEnumDefault(string packagePath, string expected)
	{
		using var archive = CvlArchiveReader.Read(packagePath);
		var api = PackageApiMetadata.Read(archive);
		var unit = Assert.Single(api.Units);
		Assert.DoesNotContain(unit.Enums, candidate => candidate.Name == "HiddenMode");
		var function = Assert.Single(unit.Functions, candidate => candidate.Name == "CountModes");
		var payload = Assert.Single(function.Parameters).Default!;
		Assert.Equal("Integer", payload.Kind);
		Assert.Equal("int", payload.TypeName);
		Assert.Equal(expected, payload.Value);
	}

	/// <summary>
	/// Bit patterns survive metadata serialization and synthetic argument
	/// formation, including signed zero at either source precision.
	/// </summary>
	[Theory]
	[InlineData("float", "-0", "80000000", long.MinValue)]
	[InlineData("double", "-0", "8000000000000000", long.MinValue)]
	[InlineData("double", "16777216", "4170000000000000", 0x4170000000000000L)]
	public void FloatingDefaultMetadataPreservesBits(string type, string text, string bits, long expected)
	{
		var original = new BoundDefaultArgument(BoundDefaultArgumentKind.Floating, type, text) { FloatingBits = bits };
		var metadata = PackageApiParameterDefault.From(original);
		var decoded = JsonSerializer.Deserialize<PackageApiParameterDefault>(JsonSerializer.Serialize(metadata));
		var bound = Assert.IsType<BoundDefaultArgument>(decoded!.ToBoundArgument());
		Assert.Equal(original, bound);

		var expression = Assert.IsType<DoubleLiteralExpressionSyntax>(bound.CreateExpression(default));
		Assert.Equal(expected, BitConverter.DoubleToInt64Bits(expression.Value));
	}

	/// <summary>
	/// Corrupt payloads cannot become default values or silently disappear
	/// when reconstructing the callable.
	/// </summary>
	[Theory]
	[InlineData("Integer", "byte", "256", null)]
	[InlineData("Integer", "ulong", "-1", null)]
	[InlineData("Integer", "int", "invalid", null)]
	[InlineData("Boolean", "bool", "1", null)]
	[InlineData("Character", "char", "ab", null)]
	[InlineData("Floating", "float", "1", "3F80000000000000")]
	[InlineData("Floating", "float", "1", "00000000")]
	[InlineData("Floating", "double", "-0", "0000000000000000")]
	[InlineData("Unknown", "int", "0", null)]
	public void InvalidDefaultMetadataIsRejected(string kind, string type, string value, string? bits)
	{
		var serialized = new PackageApiParameterDefault(kind, type, value) { FloatingBits = bits };
		Assert.Null(serialized.ToBoundArgument());
	}

	/// <summary>
	/// The imported payload is checked against the actual destination and
	/// target before the reconstructed literal/cast can perform narrowing.
	/// </summary>
	[Theory]
	[InlineData("int", "long", "5", 8, false)]
	[InlineData("byte", "int", "256", 8, false)]
	[InlineData("nuint", "nuint", "4294967295", 4, true)]
	[InlineData("nuint", "nuint", "4294967296", 4, false)]
	[InlineData("nuint", "nuint", "4294967296", 8, true)]
	[InlineData("nint", "nint", "-2147483649", 4, false)]
	[InlineData("nint", "nint", "-2147483648", 4, true)]
	[InlineData("nint", "nint", "2147483648", 4, false)]
	[InlineData("nint", "nint", "4294967295", 8, true)]
	public void ImportedDefaultChecksDestinationAndNativeWidth(string parameterType, string payloadType, string value, int pointerBytes, bool valid)
	{
		var metadata = new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "DefaultApi",
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Read",
							ReturnType = parameterType,
							Parameters = [new PackageApiParameter(parameterType, "value", new PackageApiParameterDefault("Integer", payloadType, value))]
						}
					]
				}
			]
		};

		var unit = Assert.Single(metadata.CreateCompilationUnits("DefaultApi", "1.0.0", cancellation: TestContext.Current.CancellationToken));
		var binder = new Binder();
		var triple = pointerBytes == 4 ? "i686-pc-linux-gnu" : "x86_64-pc-linux-gnu";
		binder.Context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		binder.Context.FileContexts[unit] = unit.Context;
		binder.Context.ExternalPackageUnits.Add(unit);
		binder.Bind([unit]);

		if (valid)
			Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		else
			Assert.Contains(binder.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL4227");
	}

	/// <summary>
	/// A default derived from a producer-private enum is serialized as its
	/// canonical scalar value, binds without the private declaration, and a
	/// corrupted range is rejected at metadata binding time.
	/// </summary>
	[Fact]
	public void PrivateEnumConstantDefaultSurvivesStrippedConsumer()
	{
		var metadata = BuildPrivateEnumDefaultMetadata("9");
		var bytes = metadata.Serialize();
		var json = Encoding.UTF8.GetString(bytes);
		Assert.DoesNotContain("HiddenMode", json, StringComparison.Ordinal);

		var restored = JsonSerializer.Deserialize<PackageApiMetadata>(bytes)!;
		var argument = Assert.Single(restored.GetCallableDefaults().Values);
		Assert.Equal(BoundDefaultArgumentKind.Integer, argument.Kind);
		Assert.Equal("byte", argument.TypeName);
		Assert.Equal("9", argument.Value);

		var valid = BindPackage(restored);
		Assert.False(valid.Diagnostics.HasErrors, string.Join(Environment.NewLine, valid.Diagnostics.Diagnostics));
		Assert.Equal("9", Assert.Single(restored.GetCallableDefaults().Values).Value);

		var corrupt = BuildPrivateEnumDefaultMetadata("256");
		var exception = Assert.Throws<PackageException>(() => BindPackage(corrupt));
		Assert.Contains("CVLP3024", exception.Message, StringComparison.Ordinal);
	}

	private static PackageApiMetadata BuildPrivateEnumDefaultMetadata(string defaultValue)
	{
		return new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "DefaultApi",
					Functions =
					[
						new PackageApiFunction
						{
							Name = "CountModes",
							ReturnType = "byte",
							Parameters = [new PackageApiParameter("byte", "value", new PackageApiParameterDefault("Integer", "byte", defaultValue))]
						}
					]
				}
			]
		};
	}

	private static Binder BindPackage(PackageApiMetadata metadata)
	{
		var unit = Assert.Single(metadata.CreateCompilationUnits("DefaultApi", "1.0.0"));
		var binder = new Binder();
		binder.Context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		binder.Context.FileContexts[unit] = unit.Context;
		binder.Context.ExternalPackageUnits.Add(unit);
		binder.Context.RegisterPackageUnit(unit.Context, "DefaultApi", "1.0.0", artifactFingerprint: null);
		binder.Bind([unit]);
		return binder;
	}

	/// <summary>
	/// An enum's external identity and variant bits survive metadata
	/// roundtrip and participate in default payload equality.
	/// </summary>
	[Fact]
	public void EnumDefaultMetadataRetainsProducerFacts()
	{
		var original = new BoundDefaultArgument(BoundDefaultArgumentKind.EnumValue, "Api.Mode", "High", "Api.Mode")
		{
			EnumIdentity = "type-key-v1:producer",
			EnumBits = "8000000000000000"
		};

		var serialized = PackageApiParameterDefault.From(original)!;
		var decoded = JsonSerializer.Deserialize<PackageApiParameterDefault>(JsonSerializer.Serialize(serialized))!;
		Assert.Equal(original, decoded.ToBoundArgument());
		Assert.NotEqual(original, (decoded with { EnumIdentity = "type-key-v1:other" }).ToBoundArgument());
		Assert.NotEqual(original, (decoded with { EnumBits = "0000000000000000" }).ToBoundArgument());
		Assert.Null((decoded with { EnumBits = "not-bits" }).ToBoundArgument());
		Assert.Null((decoded with { EnumBits = null }).ToBoundArgument());
	}

	/// <summary>
	/// Imported enum defaults must match the producer declaration and variant,
	/// even when the consumer presents the same namespace and type name.
	/// Legacy payloads without an external key remain readable.
	/// </summary>
	[Theory]
	[InlineData("DefaultApi", "1.0.0", 1, true)]
	[InlineData("OtherApi", "1.0.0", 1, false)]
	[InlineData("DefaultApi", "2.0.0", 1, false)]
	[InlineData("DefaultApi", "1.0.0", 2, false)]
	public void ImportedEnumDefaultChecksProducerIdentityAndVariant(string packageId, string version, int variantValue, bool valid)
	{
		var legacy = new PackageApiParameterDefault("EnumValue", "DefaultApi.Mode", "High", "DefaultApi.Mode");
		var producer = BindEnumDefault("DefaultApi", "1.0.0", 1, legacy);
		Assert.False(producer.Diagnostics.HasErrors, string.Join(Environment.NewLine, producer.Diagnostics.Diagnostics));

		var enumType = producer.Context.EnumTypes["DefaultApi.Mode"];
		Assert.True(enumType.Identity.TryGetExternalKey(out var identity));

		var payload = legacy with { EnumIdentity = identity, EnumBits = "0000000000000001" };
		var consumer = BindEnumDefault(packageId, version, variantValue, payload);

		if (valid)
		{
			Assert.False(consumer.Diagnostics.HasErrors, string.Join(Environment.NewLine, consumer.Diagnostics.Diagnostics));
		}
		else
		{
			Assert.Contains(consumer.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL4227");
		}
	}

	/// <summary>
	/// Rehydrates a fresh external declaration and its default through the
	/// same metadata and binding boundary used by installed packages.
	/// </summary>
	private static Binder BindEnumDefault(string packageId, string version, int variantValue, PackageApiParameterDefault payload)
	{
		var metadata = new PackageApiMetadata
		{
			Units =
			[
				new PackageApiUnit
				{
					Namespace = "DefaultApi",
					Enums =
					[
						new PackageApiEnum
						{
							Name = "Mode",
							StorageType = "ulong",
							Variants =
							[
								new PackageApiEnumVariant
								{
									Name = "High",
									Value = new PackageApiEnumExpression { Kind = "integer", IntegerValue = (ulong)variantValue, IntegerType = "ulong" }
								}
							]
						}
					],
					Functions =
					[
						new PackageApiFunction
						{
							Name = "Select",
							ReturnType = "DefaultApi.Mode",
							Parameters = [new PackageApiParameter("DefaultApi.Mode", "value", payload)]
						}
					]
				}
			]
		};

		var unit = Assert.Single(metadata.CreateCompilationUnits(packageId, version));
		var binder = new Binder();
		binder.Context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		binder.Context.FileContexts[unit] = unit.Context;
		binder.Context.ExternalPackageUnits.Add(unit);
		binder.Context.RegisterPackageUnit(unit.Context, packageId, version, artifactFingerprint: null);
		binder.Bind([unit]);
		return binder;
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
