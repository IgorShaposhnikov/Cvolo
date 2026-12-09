using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Cvolo.Packaging;

public sealed record LockedPackage(string Resolved, string ContentHash, IReadOnlyDictionary<string, string> Dependencies);

public sealed class LockFile
{
	private static readonly JsonSerializerOptions Options = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	public int Version { get; init; } = 1;
	public IReadOnlyList<string> Sources { get; init; } = [];
	public IReadOnlyDictionary<string, LockedPackage> Packages { get; init; } = new SortedDictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase);

	public static string GetPath(ProjectManifest manifest) => Path.Combine(manifest.ProjectDirectory, "cvolo.lock.json");

	public static LockFile Read(string path)
	{
		// Readers can retain the old file while a writer atomically replaces its path.
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		using var reader = new StreamReader(stream);
		var lockFile = JsonSerializer.Deserialize<LockFile>(reader.ReadToEnd(), Options)
			?? throw new InvalidDataException("Invalid cvolo.lock.json.");
		if (lockFile.Version != 1)
			throw new InvalidDataException($"Unsupported cvolo.lock.json version {lockFile.Version}.");
		if (lockFile.Sources is null)
			throw new InvalidDataException("cvolo.lock.json is missing sources.");
		if (lockFile.Packages is null)
			throw new InvalidDataException("cvolo.lock.json is missing packages.");
		foreach (var package in lockFile.Packages)
		{
			if (string.IsNullOrWhiteSpace(package.Key))
				throw new InvalidDataException("cvolo.lock.json contains a package with an empty id.");
			if (string.IsNullOrWhiteSpace(package.Value.Resolved))
				throw new InvalidDataException($"cvolo.lock.json package '{package.Key}' is missing resolved.");
			if (string.IsNullOrWhiteSpace(package.Value.ContentHash))
				throw new InvalidDataException($"cvolo.lock.json package '{package.Key}' is missing contentHash.");
			if (package.Value.Dependencies is null)
				throw new InvalidDataException($"cvolo.lock.json package '{package.Key}' is missing dependencies.");
		}

		return new LockFile
		{
			Version = lockFile.Version,
			Sources = lockFile.Sources.ToArray(),
			Packages = lockFile.Packages.ToDictionary(
				p => p.Key,
				p => new LockedPackage(
					p.Value.Resolved,
					p.Value.ContentHash,
					p.Value.Dependencies.ToDictionary(d => d.Key, d => d.Value, StringComparer.OrdinalIgnoreCase)),
				StringComparer.OrdinalIgnoreCase)
		};
	}

	/// <summary>
	/// Publishes a complete normalized lock using a same-directory replacement.
	/// Concurrent readers see the preceding or new complete JSON, not a truncated file.
	/// </summary>
	public void Write(string path)
	{
		var normalized = new LockFile
		{
			Version = Version,
			Sources = Sources.Order(StringComparer.Ordinal).ToArray(),
			Packages = Packages
				.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(
					p => p.Key,
					p => new LockedPackage(
						p.Value.Resolved,
						p.Value.ContentHash,
						p.Value.Dependencies.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(d => d.Key, d => d.Value, StringComparer.OrdinalIgnoreCase)),
					StringComparer.OrdinalIgnoreCase)
		};
		var fullPath = Path.GetFullPath(path);
		var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

		try
		{
			File.WriteAllText(temporaryPath, JsonSerializer.Serialize(normalized, Options) + Environment.NewLine);
			if (OperatingSystem.IsWindows())
				ReplaceOnWindows(temporaryPath, fullPath);
			else
				File.Move(temporaryPath, fullPath, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
				File.Delete(temporaryPath);
		}
	}

	/// <summary>
	/// Uses the Windows POSIX rename operation so a reader sharing deletion
	/// retains the old file while new opens resolve to the replacement.
	/// Unlike MoveFileEx, this supports an open destination on modern Windows.
	/// </summary>
	private static void ReplaceOnWindows(string source, string destination)
	{
		const uint DeleteAccess = 0x00010000;
		const uint OpenExisting = 3;
		const int FileRenameInfoEx = 22;
		const int ReplaceIfExists = 1;
		const int PosixSemantics = 2;

		using var handle = CreateFileW(source, DeleteAccess, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
		if (handle.IsInvalid)
			throw new IOException($"Cannot open temporary package lock '{source}' for replacement.", new Win32Exception(Marshal.GetLastWin32Error()));

		// FILE_RENAME_INFO has a pointer-aligned RootDirectory followed by
		// a DWORD byte count and a variable-length UTF-16 file name.
		var fileNameLengthOffset = 2 * IntPtr.Size;
		var fileNameOffset = fileNameLengthOffset + sizeof(int);
		var fileNameLength = Encoding.Unicode.GetByteCount(destination);
		var buffer = new byte[fileNameOffset + fileNameLength + sizeof(char)];
		BinaryPrimitives.WriteInt32LittleEndian(buffer, ReplaceIfExists | PosixSemantics);
		BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(fileNameLengthOffset), fileNameLength);
		Encoding.Unicode.GetBytes(destination.AsSpan(), buffer.AsSpan(fileNameOffset));

		if (!SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, (uint)buffer.Length))
			throw new IOException($"Cannot atomically replace package lock '{destination}'.", new Win32Exception(Marshal.GetLastWin32Error()));
	}

	[DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

	[DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] information, uint bufferSize);
}
