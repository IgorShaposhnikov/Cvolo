using System.Globalization;
using System.Runtime.InteropServices;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Native ABI families for which the compiler has an existing aggregate transport policy.
/// This describes the selected target, not the host running the compiler.
/// </summary>
public enum NativeAggregateAbiFamily
{
	/// <summary>
	/// Native aggregate transport is not available for this target or configuration.
	/// </summary>
	Unsupported,

	/// <summary>
	/// Uses the Windows x64 aggregate argument classification and register transport.
	/// </summary>
	WindowsX64,

	/// <summary>
	/// Uses the System V AMD64 aggregate argument classification and register transport.
	/// </summary>
	SysVX64,

	/// <summary>
	/// Uses the AArch64 aggregate argument classification and register transport.
	/// </summary>
	AArch64
}

/// <summary>
/// Immutable target facts for one binding snapshot. Managed-only consumers use the existing
/// verified platform profiles; native compilation supplies the actual LLVM data-layout string.
/// An unrecognized architecture or operating system does not inherit host facts.
/// </summary>
public sealed class TargetContext : IEquatable<TargetContext>
{
	/// <summary>
	/// ABI alignment in bytes for each represented scalar kind and bit width on this target.
	/// </summary>
	private readonly Dictionary<(char Kind, int Bits), int> _scalarAlignments = [];

	/// <summary>
	/// Builds an immutable target snapshot from explicit triple, width, optional data layout,
	/// and ABI mode facts; unsupported or inconsistent inputs remain non-executable instead
	/// of borrowing host defaults.
	/// </summary>
	private TargetContext(
		string triple,
		int pointerBytes,
		string? dataLayout,
		bool allowNativeAggregates,
		bool explicitLayoutProbe,
		TargetAbiMode? abiMode = null)
	{
		Triple = string.IsNullOrWhiteSpace(triple) ? "host" : triple.Trim();
		PointerBytes = pointerBytes;
		DataLayout = string.IsNullOrWhiteSpace(dataLayout) ? null : dataLayout;
		AbiMode = abiMode ?? TargetAbiMode.Standard;

		if (!AbiMode.IsValid)
			throw new InvalidOperationException("Target ABI mode is incomplete.");

		var architecture = Triple == "host"
			? HostArchitecture()
			: Triple.Split('-')[0].ToLowerInvariant();
		var windows = Triple == "host"
			? OperatingSystem.IsWindows()
			: IsWindowsTriple(Triple);
		var unix = Triple == "host"
			? OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
			: IsUnixTriple(Triple);
		Architecture = architecture;
		IsWindows = windows;
		var x86 = architecture is "i386" or "i486" or "i586" or "i686" or "x86";
		var x64 = architecture is "x86_64" or "amd64";
		var arm64 = architecture is "aarch64" or "arm64";
		var expectedWidth = x86 ? 4 : 8;

		// Standalone layout probes historically accept an explicitly supplied 32/64-bit width.
		// Production target construction validates the triple/width pair instead.
		var isRecognizedPlatform = windows || unix;
		var isRecognizedArchitecture = x86 || x64 || arm64;
		var hasExpectedPointerWidth = explicitLayoutProbe || pointerBytes == expectedWidth;
		var isLayoutSupported = isRecognizedPlatform && isRecognizedArchitecture;
		isLayoutSupported &= pointerBytes is 4 or 8;
		isLayoutSupported &= hasExpectedPointerWidth;

		Endianness = ResolveEndianness(DataLayout);
		IsLittleEndian = Endianness != TargetEndianness.Big;
		isLayoutSupported &= Endianness is TargetEndianness.Little or TargetEndianness.Unknown;
		IsLayoutSupported = isLayoutSupported;
		var managedWideAlignment = pointerBytes == 4 && x86 && !windows ? 4 : 8;
		PointerAlignment = InitializeScalarAlignments(DataLayout, pointerBytes, managedWideAlignment);

		if (!IsLayoutSupported || !allowNativeAggregates || pointerBytes != 8)
		{
			NativeAggregateFamily = NativeAggregateAbiFamily.Unsupported;
		}
		else if (x64)
		{
			NativeAggregateFamily = windows ? NativeAggregateAbiFamily.WindowsX64 : NativeAggregateAbiFamily.SysVX64;
		}
		else if (arm64)
		{
			NativeAggregateFamily = NativeAggregateAbiFamily.AArch64;
		}
	}

	public string Triple { get; }

	public string Architecture { get; }

	public bool IsWindows { get; }

	public int PointerBytes { get; }

	public TargetAbiMode AbiMode { get; }

	public string ToolchainAbiMode
	{
		get => AbiMode.Name;
	}

	public TargetCharSignedness PlainCharSignedness
	{
		get => AbiMode.PlainCharSignedness;
	}

	public TargetEndianness Endianness { get; }

	public int PointerAddressSpace => 0;

	public int FunctionPointerBytes
	{
		get => PointerBytes;
	}

	public int FunctionPointerAlignment
	{
		get => PointerAlignment;
	}

	public int FunctionPointerAddressSpace => 0;

	public System.Collections.Immutable.ImmutableArray<string> SupportedCallingConventions
	{
		get => AbiMode.EffectiveCallingConventions;
	}

	public bool ExtendsSubWordIntegerArguments
	{
		get => AbiMode.ExtendsSubWordIntegerArguments;
	}

	public bool BooleanArgumentsZeroExtended
	{
		get => AbiMode.BooleanArgumentsZeroExtended;
	}

	public int NativeIntegerBitWidth => PointerBytes * 8;

	public int NativeIntegerBytes
	{
		get => PointerBytes;
	}

	public string LayoutProvenance => $"{Triple}/{PointerBytes}/{DataLayout ?? "none"}/{ToolchainAbiMode}/{PlainCharSignedness}";

	/// <summary>
	/// Returns the integer value width, not its padded storage extent.
	/// Native integers follow the selected compilation target.
	/// </summary>
	public int GetIntegerBitWidth(TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt))
			return PointerBytes * 8;

		return TypeSymbol.IntegerBitWidth(type);
	}

	public int PointerAlignment { get; }

	public string? DataLayout { get; }

	public bool IsLittleEndian { get; }

	/// <summary>
	/// Exposes storage, alignment, value width and signedness facts for a
	/// primitive type from this target only. Bool storage remains one byte
	/// while its logical value width stays one bit; plain-char signedness is
	/// reported only from the explicit ABI mode.
	/// </summary>
	public bool TryGetPrimitiveFacts(TypeSymbol type, out TargetPrimitiveFacts facts)
	{
		facts = default;

		if (type is null)
			return false;

		if (type.Equals(TypeSymbol.Bool))
		{
			facts = new TargetPrimitiveFacts(1, 1, 1, TargetPrimitiveKind.Boolean, false);

			return true;
		}

		if (type.Equals(TypeSymbol.Char))
		{
			facts = new TargetPrimitiveFacts(4, ScalarAlignment('i', 32), 32, TargetPrimitiveKind.Character, false);

			return true;
		}

		if (type.Equals(TypeSymbol.NChar))
		{
			bool? signed = AbiMode.PlainCharSignedness switch
			{
				TargetCharSignedness.Signed => true,
				TargetCharSignedness.Unsigned => false,
				_ => null
			};
			facts = new TargetPrimitiveFacts(1, 1, 8, TargetPrimitiveKind.Character, signed);

			return true;
		}

		if (type.Equals(TypeSymbol.Float) || type.Equals(TypeSymbol.Double))
		{
			var bits = type.Equals(TypeSymbol.Float) ? 32 : 64;
			facts = new TargetPrimitiveFacts(
				bits / 8,
				ScalarAlignment('f', bits),
				bits,
				TargetPrimitiveKind.FloatingPoint,
				true);

			return true;
		}

		if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt))
		{
			var signed = type.Equals(TypeSymbol.NInt);
			facts = new TargetPrimitiveFacts(
				PointerBytes,
				PointerAlignment,
				PointerBytes * 8,
				TargetPrimitiveKind.Integer,
				signed);

			return true;
		}

		if (IsPointerLike(type))
		{
			facts = new TargetPrimitiveFacts(
				PointerBytes,
				PointerAlignment,
				PointerBytes * 8,
				TargetPrimitiveKind.Pointer,
				false);

			return true;
		}

		if (!TypeSymbol.IsIntegerType(type))
			return false;

		var width = GetIntegerBitWidth(type);
		var isSigned = IsSignedInteger(type);
		facts = new TargetPrimitiveFacts(
			width / 8,
			ScalarAlignment('i', width),
			width,
			TargetPrimitiveKind.Integer,
			isSigned);

		return true;
	}

	public bool IsLayoutSupported { get; }

	public NativeAggregateAbiFamily NativeAggregateFamily { get; }

	public bool SupportsNativeAggregateAbi => NativeAggregateFamily != NativeAggregateAbiFamily.Unsupported;

	/// <summary>
	/// Compares the effective immutable target facts so independently rehydrated
	/// snapshots can share ABI identities without sharing object instances.
	/// </summary>
	/// <param name="other">
	/// The target snapshot to compare against; <see langword="null"/> is never equal.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when every effective target fact matches; otherwise <see langword="false"/>.
	/// </returns>
	public bool Equals(TargetContext? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		if (other is null)
			return false;

		if (!string.Equals(Triple, other.Triple, StringComparison.Ordinal))
			return false;

		if (PointerBytes != other.PointerBytes)
			return false;

		if (!string.Equals(DataLayout, other.DataLayout, StringComparison.Ordinal))
			return false;

		if (!string.Equals(Architecture, other.Architecture, StringComparison.Ordinal))
			return false;

		if (IsWindows != other.IsWindows)
			return false;

		if (IsLittleEndian != other.IsLittleEndian)
			return false;

		if (Endianness != other.Endianness)
			return false;

		if (IsLayoutSupported != other.IsLayoutSupported)
			return false;

		if (PointerAlignment != other.PointerAlignment)
			return false;

		if (NativeAggregateFamily != other.NativeAggregateFamily)
			return false;

		return AbiMode == other.AbiMode;
	}

	/// <summary>
	/// Compares this target snapshot with another object through the strong target contract.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return Equals(obj as TargetContext);
	}

	/// <summary>
	/// Produces a hash code consistent with the effective target fact comparison.
	/// </summary>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(Triple, StringComparer.Ordinal);
		hash.Add(PointerBytes);
		hash.Add(DataLayout, StringComparer.Ordinal);
		hash.Add(Architecture, StringComparer.Ordinal);
		hash.Add(IsWindows);
		hash.Add(IsLittleEndian);
		hash.Add(Endianness);
		hash.Add(IsLayoutSupported);
		hash.Add(PointerAlignment);
		hash.Add(NativeAggregateFamily);
		hash.Add(AbiMode);

		return hash.ToHashCode();
	}

	/// <summary>
	/// Creates a production target from the selected triple and either a verified managed
	/// profile or native target data. Unsupported combinations have no executable layout.
	/// </summary>
	public static TargetContext Create(
		string triple,
		int pointerBytes,
		string? dataLayout = null,
		bool allowNativeAggregates = true,
		TargetAbiMode? abiMode = null)
	{
		return new TargetContext(triple, pointerBytes, dataLayout, allowNativeAggregates, explicitLayoutProbe: false, abiMode);
	}

	/// <summary>
	/// Preserves the explicit-width standalone layout inspection API. A synthetic width is
	/// not a validated compilation target and must not be used to configure a binder.
	/// </summary>
	internal static TargetContext CreateLayoutProbe(
		string? triple,
		int pointerBytes,
		string? dataLayout,
		TargetAbiMode? abiMode = null)
	{
		return new TargetContext(triple ?? "host", pointerBytes, dataLayout, allowNativeAggregates: true, explicitLayoutProbe: true, abiMode);
	}

	/// <summary>
	/// Gets the ABI alignment of a supported scalar storage category from this target alone.
	/// The physical object layout adds trailing padding when alignment exceeds store size.
	/// </summary>
	internal int ScalarAlignment(char kind, int bits)
	{
		if (_scalarAlignments.TryGetValue((kind, bits), out var alignment))
			return alignment;

		return bits / 8;
	}

	/// <summary>
	/// Checks whether the raw triple contains a Windows or MinGW platform tag.
	/// </summary>
	private static bool IsWindowsTriple(string triple)
	{
		if (triple.Contains("windows", StringComparison.OrdinalIgnoreCase))
			return true;

		return triple.Contains("mingw", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Checks whether the raw triple contains a Linux, Darwin, or Apple platform tag.
	/// </summary>
	private static bool IsUnixTriple(string triple)
	{
		if (triple.Contains("linux", StringComparison.OrdinalIgnoreCase))
			return true;

		if (triple.Contains("darwin", StringComparison.OrdinalIgnoreCase))
			return true;

		return triple.Contains("apple", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Resolves the byte order declared by the optional LLVM data-layout string.
	/// </summary>
	private static TargetEndianness ResolveEndianness(string? dataLayout)
	{
		if (dataLayout is null)
			return TargetEndianness.Unknown;

		if (dataLayout.StartsWith("E", StringComparison.Ordinal))
			return TargetEndianness.Big;

		if (dataLayout.StartsWith("e", StringComparison.Ordinal))
			return TargetEndianness.Little;

		return TargetEndianness.Unknown;
	}

	/// <summary>
	/// Initializes scalar alignment facts from managed defaults or the explicit LLVM
	/// data layout and returns the pointer alignment declared by that layout.
	/// </summary>
	private int InitializeScalarAlignments(string? dataLayout, int pointerBytes, int managedWideAlignment)
	{
		if (dataLayout is null)
		{
			_scalarAlignments[('i', 64)] = managedWideAlignment;
			_scalarAlignments[('f', 64)] = managedWideAlignment;

			return pointerBytes;
		}

		// LLVM's implicit i64/f64 ABI defaults, overridden by explicit entries.
		_scalarAlignments[('i', 64)] = 4;
		_scalarAlignments[('f', 64)] = 8;
		var pointerAlignment = pointerBytes;

		foreach (var component in dataLayout.Split('-'))
		{
			var parts = component.Split(':');
			if (parts.Length < 2)
				continue;

			if (parts[0] is "p" or "p0")
			{
				pointerAlignment = ParsePointerAlignment(component, parts, pointerBytes);

				continue;
			}

			if (TryParseScalarComponent(parts[0], out var kind, out var scalarBits))
			{
				// Only the currently represented scalar categories need byte alignment facts.
				if (scalarBits is 8 or 16 or 32 or 64)
				{
					_scalarAlignments[(kind, scalarBits)] = ParseAlignment(parts[1], component);
				}
			}
		}

		return pointerAlignment;
	}

	/// <summary>
	/// Validates the default pointer entry of one data-layout component and returns its
	/// declared byte alignment while keeping malformed widths as hard target errors.
	/// </summary>
	private int ParsePointerAlignment(string component, string[] parts, int pointerBytes)
	{
		var mismatchMessage = $"Default pointer width disagrees with target '{Triple}'.";

		if (parts.Length < 3)
			throw new InvalidOperationException(mismatchMessage);

		if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bits))
			throw new InvalidOperationException(mismatchMessage);

		if (bits != pointerBytes * 8)
			throw new InvalidOperationException(mismatchMessage);

		return ParseAlignment(parts[2], component);
	}

	/// <summary>
	/// Recognizes a scalar data-layout entry such as "i64" and separates its kind and bit
	/// width without accepting malformed or truncated names.
	/// </summary>
	private static bool TryParseScalarComponent(string part, out char kind, out int bits)
	{
		kind = default;
		bits = default;

		if (part.Length <= 1)
			return false;

		if (part[0] is not ('i' or 'f'))
			return false;

		if (!int.TryParse(part.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out bits))
			return false;

		kind = part[0];
		return true;
	}

	/// <summary>
	/// Checks whether the type is a string or pointer represented by a single opaque address.
	/// </summary>
	private static bool IsPointerLike(TypeSymbol type)
	{
		if (type is RawPointerTypeSymbol or PointerTypeSymbol)
			return true;

		return type.Equals(TypeSymbol.String);
	}

	/// <summary>
	/// Checks whether the integer type is one of the signed built-in integer scalars.
	/// </summary>
	private static bool IsSignedInteger(TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Short))
			return true;

		if (type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.Long))
			return true;

		return false;
	}

	/// <summary>
	/// Resolves the architecture name of the process hosting the compiler.
	/// </summary>
	private static string HostArchitecture()
	{
		return RuntimeInformation.ProcessArchitecture switch
		{
			System.Runtime.InteropServices.Architecture.X64 => "x86_64",
			System.Runtime.InteropServices.Architecture.X86 => "i686",
			System.Runtime.InteropServices.Architecture.Arm64 => "aarch64",
			_ => "unsupported"
		};
	}

	/// <summary>
	/// Parses one LLVM alignment entry as a positive power-of-two byte count.
	/// </summary>
	private static int ParseAlignment(string text, string component)
	{
		var message = $"Invalid ABI alignment '{component}'.";

		if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bits))
			throw new InvalidOperationException(message);

		if (bits <= 0 || bits % 8 != 0 || (bits & (bits - 1)) != 0)
			throw new InvalidOperationException(message);

		return bits / 8;
	}
}
