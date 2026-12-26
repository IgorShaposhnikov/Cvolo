using System.Collections.Immutable;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Byte order explicitly carried by verified target facts. Unknown is never
/// treated as little-endian by layout, ABI or allocation validation.
/// </summary>
public enum TargetEndianness
{
	Unknown,
	Little,
	Big
}

/// <summary>
/// Plain-char signedness is an explicit target ABI fact. It is never inferred
/// from the host platform, pointer width or operating system.
/// </summary>
public enum TargetCharSignedness
{
	Unspecified,
	Signed,
	Unsigned
}

/// <summary>
/// Category of a primitive target fact used by managed layout and ABI queries.
/// </summary>
public enum TargetPrimitiveKind
{
	Integer,
	FloatingPoint,
	Boolean,
	Character,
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
	public const string StandardName = "standard";

	public static TargetAbiMode Standard { get; } = new(StandardName);

	public ImmutableArray<string> EffectiveCallingConventions
	{
		get
		{
			if (CallingConventions is { IsDefault: false } conventions && conventions.Length > 0)
				return conventions;

			return ImmutableArray.Create("C", "system");
		}
	}

	public bool IsValid => !string.IsNullOrWhiteSpace(Name)
		&& EffectiveCallingConventions.All(convention => !string.IsNullOrWhiteSpace(convention));
}
