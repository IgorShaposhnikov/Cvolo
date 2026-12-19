namespace Cvolo.Tests.Shared;

/// <summary>Shared native-tool discovery used by integration tests that require clang/lld.</summary>
public static class NativeToolchain
{
	public static string? FindClang() => FindExecutable(OperatingSystem.IsWindows()
		? ["clang.exe", "clang"]
		: ["clang"]);

	public static string? FindLldLink() => FindExecutable(OperatingSystem.IsWindows()
		? ["lld-link.exe", "lld-link"]
		: ["ld.lld", "lld"]);

	private static string? FindExecutable(IReadOnlyList<string> names)
	{
		foreach (var name in names)
		{
			var besideTests = Path.Combine(AppContext.BaseDirectory, name);
			if (File.Exists(besideTests))
				return besideTests;
		}

		foreach (var directory in Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [])
		{
			if (FindInDirectory(directory, names) is { } found)
				return found;
		}

		foreach (var directory in GetFallbackDirectories())
		{
			if (FindInDirectory(directory, names) is { } found)
				return found;
		}

		return null;
	}

	private static string? FindInDirectory(string directory, IReadOnlyList<string> names)
	{
		if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
			return null;

		foreach (var name in names)
		{
			var candidate = Path.Combine(directory, name);
			if (File.Exists(candidate))
				return candidate;
		}

		return null;
	}

	private static IEnumerable<string> GetFallbackDirectories()
	{
		if (OperatingSystem.IsWindows())
		{
			foreach (var variable in new[] { "LLVM_HOME", "LLVM_DIR" })
			{
				var root = Environment.GetEnvironmentVariable(variable);
				if (!string.IsNullOrWhiteSpace(root))
				{
					yield return Path.Combine(root, "bin");
					yield return root;
				}
			}

			foreach (var variable in new[] { "ProgramFiles", "ProgramFiles(x86)" })
			{
				var programFiles = Environment.GetEnvironmentVariable(variable);
				if (!string.IsNullOrWhiteSpace(programFiles))
					yield return Path.Combine(programFiles, "LLVM", "bin");
			}

			yield return @"C:\Program Files\LLVM\bin";
			yield return @"C:\Program Files (x86)\LLVM\bin";
		}
		else
		{
			yield return "/usr/bin";
			yield return "/usr/local/bin";
			yield return "/usr/lib/llvm/bin";
		}
	}
}
