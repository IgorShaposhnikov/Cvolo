using System.Runtime.InteropServices;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Resolves one managed target profile from explicit triple and pointer width.
/// The same layout string is used for semantic checks and native emission
/// inputs so check and compile never bind against different target facts.
/// </summary>
public static class CompilationTargetProfile
{
	private const string WindowsX64Layout = "e-m:w-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128";
	private const string LinuxX64Layout = "e-m:e-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128";
	private const string MacX64Layout = "e-m:o-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128";
	private const string WindowsArm64Layout = "e-m:w-p270:32:32-p271:32:32-p272:64:64-p:64:64-i32:32-i64:64-i128:128-n32:64-S128-Fn32";
	private const string LinuxArm64Layout = "e-m:e-p270:32:32-p271:32:32-p272:64:64-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32";
	private const string MacArm64Layout = "e-m:o-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-n32:64-S128-Fn32";
	private const string WindowsX86Layout = "e-m:x-p:32:32-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32-a:0:32-S32";
	private const string LinuxX86Layout = "e-m:e-p:32:32-p270:32:32-p271:32:32-p272:64:64-i128:128-f64:32:64-f80:32-n8:16:32-S128";

	/// <summary>
	/// Resolves the canonical host triple from the running platform for test
	/// and standalone harness entry points. Production clients still pass an explicit input.
	/// </summary>
	public static string HostTriple()
	{
		var arch = RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => "x86_64",
			Architecture.Arm64 => "aarch64",
			Architecture.X86 => "i686",
			_ => "x86_64"
		};
		if (OperatingSystem.IsWindows())
			return $"{arch}-pc-windows-msvc";

		if (OperatingSystem.IsMacOS())
			return $"{arch}-apple-darwin";

		return $"{arch}-pc-linux-gnu";
	}

	/// <summary>Resolves the managed host target profile from explicit host platform facts.</summary>
	public static TargetContext ResolveHost()
	{
		return Resolve(HostTriple(), IntPtr.Size);
	}

	/// <summary>
	/// Resolves the canonical managed pointer width for a supported target triple.
	/// </summary>
	public static int ResolvePointerBytes(string triple)
	{
		var normalized = triple.Trim().ToLowerInvariant();
		if (normalized.StartsWith("i386", StringComparison.Ordinal)
			|| normalized.StartsWith("i486", StringComparison.Ordinal)
			|| normalized.StartsWith("i586", StringComparison.Ordinal)
			|| normalized.StartsWith("i686", StringComparison.Ordinal)
			|| normalized.StartsWith("x86-", StringComparison.Ordinal))
			return 4;

		return 8;
	}

	/// <summary>
	/// Resolves the managed layout profile for the explicit target triple and pointer width.
	/// A contained target without a known profile keeps its explicit pointer width and leaves
	/// layout availability to the shared target contract rather than guessing host values.
	/// </summary>
	public static TargetContext Resolve(string triple, int pointerBytes, TargetAbiMode? abiMode = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(triple);
		var dataLayout = ResolveDataLayout(triple, pointerBytes, abiMode);
		return TargetContext.Create(triple, pointerBytes, dataLayout, abiMode: abiMode);
	}

	/// <summary>
	/// Resolves the canonical managed data layout string for a supported target profile.
	/// Unknown targets return null; they must not inherit the host triple's layout.
	/// </summary>
	public static string? ResolveDataLayout(string triple, int pointerBytes, TargetAbiMode? abiMode = null)
	{
		_ = abiMode;
		var normalized = triple.Trim().ToLowerInvariant();
		var windows = normalized.Contains("windows", StringComparison.Ordinal)
			|| normalized.Contains("mingw", StringComparison.Ordinal);
		var mac = normalized.Contains("darwin", StringComparison.Ordinal)
			|| normalized.Contains("apple", StringComparison.Ordinal)
			|| normalized.Contains("macos", StringComparison.Ordinal);
		var x86 = normalized.StartsWith("i386", StringComparison.Ordinal)
			|| normalized.StartsWith("i486", StringComparison.Ordinal)
			|| normalized.StartsWith("i586", StringComparison.Ordinal)
			|| normalized.StartsWith("i686", StringComparison.Ordinal)
			|| normalized.StartsWith("x86-", StringComparison.Ordinal);
		var x64 = normalized.StartsWith("x86_64", StringComparison.Ordinal)
			|| normalized.StartsWith("amd64", StringComparison.Ordinal);
		var arm64 = normalized.StartsWith("aarch64", StringComparison.Ordinal)
			|| normalized.StartsWith("arm64", StringComparison.Ordinal);
		if (pointerBytes == 4 && x86)
			return windows ? WindowsX86Layout : LinuxX86Layout;

		if (pointerBytes == 8 && x64)
		{
			if (windows)
				return WindowsX64Layout;

			return mac ? MacX64Layout : LinuxX64Layout;
		}

		if (pointerBytes == 8 && arm64)
		{
			if (windows)
				return WindowsArm64Layout;

			return mac ? MacArm64Layout : LinuxArm64Layout;
		}

		return null;
	}
}
