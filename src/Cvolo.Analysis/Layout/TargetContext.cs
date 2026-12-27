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
	Unsupported,
	WindowsX64,
	SysVX64,
	AArch64
}

/// <summary>
/// Immutable target facts for one binding snapshot. Managed-only consumers use the existing
/// verified platform profiles; native compilation supplies the actual LLVM data-layout string.
/// An unrecognized architecture or operating system does not inherit host facts.
/// </summary>
public sealed class TargetContext : IEquatable<TargetContext>
{
	private readonly Dictionary<(char Kind, int Bits), int> _scalarAlignments = [];

	private TargetContext(string triple, int pointerBytes, string? dataLayout, bool allowNativeAggregates, bool explicitLayoutProbe, TargetAbiMode? abiMode = null)
	{
		Triple = string.IsNullOrWhiteSpace(triple) ? "host" : triple.Trim();
		PointerBytes = pointerBytes;
		DataLayout = string.IsNullOrWhiteSpace(dataLayout) ? null : dataLayout;
		AbiMode = abiMode ?? TargetAbiMode.Standard;
		if (!AbiMode.IsValid)
			throw new InvalidOperationException("Target ABI mode is incomplete.");
		var architecture = Triple == "host" ? HostArchitecture() : Triple.Split('-')[0].ToLowerInvariant();
		var windows = Triple == "host" ? OperatingSystem.IsWindows() : Triple.Contains("windows", StringComparison.OrdinalIgnoreCase) || Triple.Contains("mingw", StringComparison.OrdinalIgnoreCase);
		var unix = Triple == "host" ? OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() : Triple.Contains("linux", StringComparison.OrdinalIgnoreCase) || Triple.Contains("darwin", StringComparison.OrdinalIgnoreCase) || Triple.Contains("apple", StringComparison.OrdinalIgnoreCase);
		Architecture = architecture;
		IsWindows = windows;
		var x86 = architecture is "i386" or "i486" or "i586" or "i686" or "x86";
		var x64 = architecture is "x86_64" or "amd64";
		var arm64 = architecture is "aarch64" or "arm64";
		var expectedWidth = x86 ? 4 : 8;

		// Standalone layout probes historically accept an explicitly supplied 32/64-bit width.
		// Production target construction validates the triple/width pair instead.
		IsLayoutSupported = (windows || unix) && (x86 || x64 || arm64)
			&& pointerBytes is 4 or 8 && (explicitLayoutProbe || pointerBytes == expectedWidth);
		IsLittleEndian = DataLayout is null || !DataLayout.StartsWith("E", StringComparison.Ordinal);
		Endianness = DataLayout is null ? TargetEndianness.Unknown
			: DataLayout.StartsWith("E", StringComparison.Ordinal) ? TargetEndianness.Big
			: DataLayout.StartsWith("e", StringComparison.Ordinal) ? TargetEndianness.Little
			: TargetEndianness.Unknown;
		IsLittleEndian = Endianness != TargetEndianness.Big;
		IsLayoutSupported &= Endianness is TargetEndianness.Little or TargetEndianness.Unknown;
		PointerAlignment = pointerBytes;

		if (DataLayout is null)
		{
			var wideAlignment = pointerBytes == 4 && x86 && !windows ? 4 : 8;
			_scalarAlignments[('i', 64)] = wideAlignment;
			_scalarAlignments[('f', 64)] = wideAlignment;
		}
		else
		{
			// LLVM's implicit i64/f64 ABI defaults, overridden by explicit entries.
			_scalarAlignments[('i', 64)] = 4;
			_scalarAlignments[('f', 64)] = 8;
			foreach (var component in DataLayout.Split('-'))
			{
				var parts = component.Split(':');
				if (parts.Length < 2)
					continue;

				if (parts[0] is "p" or "p0")
				{
					if (parts.Length < 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bits) || bits != pointerBytes * 8)
					{
						throw new InvalidOperationException($"Default pointer width disagrees with target '{Triple}'.");
					}

					PointerAlignment = ParseAlignment(parts[2], component);
				}
				else if (parts[0].Length > 1 && parts[0][0] is 'i' or 'f'
					&& int.TryParse(parts[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var scalarBits))
				{
					// Only the currently represented scalar categories need byte alignment facts.
					if (scalarBits is 8 or 16 or 32 or 64)
					{
						_scalarAlignments[(parts[0][0], scalarBits)] = ParseAlignment(parts[1], component);
					}
				}
			}
		}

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
	public string ToolchainAbiMode => AbiMode.Name;
	public TargetCharSignedness PlainCharSignedness => AbiMode.PlainCharSignedness;
	public TargetEndianness Endianness { get; }
	public int PointerAddressSpace => 0;
	public int FunctionPointerBytes => PointerBytes;
	public int FunctionPointerAlignment => PointerAlignment;
	public int FunctionPointerAddressSpace => 0;
	public System.Collections.Immutable.ImmutableArray<string> SupportedCallingConventions => AbiMode.EffectiveCallingConventions;
	public bool ExtendsSubWordIntegerArguments => AbiMode.ExtendsSubWordIntegerArguments;
	public bool BooleanArgumentsZeroExtended => AbiMode.BooleanArgumentsZeroExtended;
	public int NativeIntegerBitWidth => PointerBytes * 8;
	public int NativeIntegerBytes => PointerBytes;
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
			facts = new TargetPrimitiveFacts(bits / 8, ScalarAlignment('f', bits), bits,
				TargetPrimitiveKind.FloatingPoint, true);
			return true;
		}

		if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt))
		{
			var signed = type.Equals(TypeSymbol.NInt);
			facts = new TargetPrimitiveFacts(PointerBytes, PointerAlignment, PointerBytes * 8,
				TargetPrimitiveKind.Integer, signed);
			return true;
		}

		if (type is RawPointerTypeSymbol or PointerTypeSymbol || type.Equals(TypeSymbol.String))
		{
			facts = new TargetPrimitiveFacts(PointerBytes, PointerAlignment, PointerBytes * 8,
				TargetPrimitiveKind.Pointer, false);
			return true;
		}

		if (!TypeSymbol.IsIntegerType(type))
			return false;

		var width = GetIntegerBitWidth(type);
		var isSigned = type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Short)
			|| type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.Long);
		facts = new TargetPrimitiveFacts(width / 8, ScalarAlignment('i', width), width,
			TargetPrimitiveKind.Integer, isSigned);
		return true;
	}
	public bool IsLayoutSupported { get; }
	public NativeAggregateAbiFamily NativeAggregateFamily { get; }
	public bool SupportsNativeAggregateAbi => NativeAggregateFamily != NativeAggregateAbiFamily.Unsupported;

	/// <summary>
	/// Compares the effective immutable target facts so independently rehydrated
	/// snapshots can share ABI identities without sharing object instances.
	/// </summary>
	public bool Equals(TargetContext? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		return other is not null
			&& string.Equals(Triple, other.Triple, StringComparison.Ordinal)
			&& PointerBytes == other.PointerBytes
			&& string.Equals(DataLayout, other.DataLayout, StringComparison.Ordinal)
			&& string.Equals(Architecture, other.Architecture, StringComparison.Ordinal)
			&& IsWindows == other.IsWindows
			&& IsLittleEndian == other.IsLittleEndian
			&& Endianness == other.Endianness
			&& IsLayoutSupported == other.IsLayoutSupported
			&& PointerAlignment == other.PointerAlignment
			&& NativeAggregateFamily == other.NativeAggregateFamily
			&& AbiMode == other.AbiMode;
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as TargetContext);
	}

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
	public static TargetContext Create(string triple, int pointerBytes, string? dataLayout = null, bool allowNativeAggregates = true,
		TargetAbiMode? abiMode = null)
	{
		return new TargetContext(triple, pointerBytes, dataLayout, allowNativeAggregates, explicitLayoutProbe: false, abiMode);
	}

	/// <summary>
	/// Preserves the explicit-width standalone layout inspection API. A synthetic width is
	/// not a validated compilation target and must not be used to configure a binder.
	/// </summary>
	internal static TargetContext CreateLayoutProbe(string? triple, int pointerBytes, string? dataLayout, TargetAbiMode? abiMode = null)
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

	private static int ParseAlignment(string text, string component)
	{
		if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bits)
			|| bits <= 0 || bits % 8 != 0 || (bits & (bits - 1)) != 0)
		{
			throw new InvalidOperationException($"Invalid ABI alignment '{component}'.");
		}

		return bits / 8;
	}
}
