using System.Collections.Immutable;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Byte order explicitly carried by verified target facts. Unknown is never
/// treated as little-endian by layout, ABI or allocation validation.
/// </summary>
public enum TargetEndianness
{
	/// <summary>
	/// The byte order is not known from verified target facts.
	/// </summary>
	Unknown,

	/// <summary>
	/// Multi-byte scalars are stored least-significant byte first.
	/// </summary>
	Little,

	/// <summary>
	/// Multi-byte scalars are stored most-significant byte first.
	/// </summary>
	Big
}

/// <summary>
/// Plain-char signedness is an explicit target ABI fact. It is never inferred
/// from the host platform, pointer width or operating system.
/// </summary>
public enum TargetCharSignedness
{
	/// <summary>
	/// Plain-char signedness is not fixed by the selected ABI mode.
	/// </summary>
	Unspecified,

	/// <summary>
	/// Plain char is a signed 8-bit integer.
	/// </summary>
	Signed,

	/// <summary>
	/// Plain char is an unsigned 8-bit integer.
	/// </summary>
	Unsigned
}

/// <summary>
/// Category of a primitive target fact used by managed layout and ABI queries.
/// </summary>
public enum TargetPrimitiveKind
{
	/// <summary>
	/// An integer scalar with an explicit storage width and signedness.
	/// </summary>
	Integer,

	/// <summary>
	/// A floating-point scalar with an explicit storage width.
	/// </summary>
	FloatingPoint,

	/// <summary>
	/// A logical boolean value stored in one byte.
	/// </summary>
	Boolean,

	/// <summary>
	/// A character scalar, including plain char and Unicode code units.
	/// </summary>
	Character,

	/// <summary>
	/// A pointer-sized address scalar.
	/// </summary>
	Pointer
}

/// <summary>
/// Target-specific storage, alignment, value width and signedness facts for a
/// primitive. Storage width and logical value width remain distinct.
/// </summary>
public readonly record struct TargetPrimitiveFacts(
	int StorageBytes,
	int Alignment,
	int ValueBits,
	TargetPrimitiveKind Kind,
	bool? IsSigned);

/// <summary>
/// Toolchain ABI mode participating in target identity. Modes that change
/// signedness, calling convention or layout are explicit target inputs.
/// </summary>
public sealed record TargetAbiMode(
	string Name,
	TargetCharSignedness PlainCharSignedness = TargetCharSignedness.Unspecified,
	bool ExtendsSubWordIntegerArguments = false,
	bool BooleanArgumentsZeroExtended = false,
	ImmutableArray<string>? CallingConventions = null)
{
	/// <summary>
	/// The canonical name used by the default standard ABI mode.
	/// </summary>
	public const string StandardName = "standard";

	/// <summary>
	/// The default ABI mode used when a target supplies no explicit mode.
	/// </summary>
	public static TargetAbiMode Standard { get; } = new(StandardName);

	/// <summary>
	/// The calling conventions this mode supports, falling back to the standard C and system conventions.
	/// </summary>
	public ImmutableArray<string> EffectiveCallingConventions
	{
		get
		{
			if (CallingConventions is { IsDefault: false, Length: > 0 } conventions)
				return conventions;

			return ImmutableArray.Create("C", "system");
		}
	}

	/// <summary>
	/// Checks that the mode has a non-blank name and no blank calling convention entries.
	/// </summary>
	public bool IsValid
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Name))
				return false;

			return EffectiveCallingConventions.All(convention => !string.IsNullOrWhiteSpace(convention));
		}
	}
}
