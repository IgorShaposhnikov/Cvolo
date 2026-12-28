using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Identifies the borrowed raw-byte or raw-byte-nchar representation exposed
/// by a string view member.
/// </summary>
internal enum StringViewKind
{
	/// <summary>
	/// A read-only view of the string's encoded UTF-8 bytes.
	/// </summary>
	Bytes,

	/// <summary>
	/// A read-only view of the string's encoded UTF-8 bytes interpreted as
	/// raw byte characters.
	/// </summary>
	NChars,

	/// <summary>
	/// A decoded read-only view that yields one Unicode scalar character at a
	/// time without materializing a character array.
	/// </summary>
	Chars
}

/// <summary>
/// Describes one compiler-bound borrowed view over immutable string storage.
/// </summary>
/// <param name="Kind">
/// The selected raw view contract.
/// </param>
/// <param name="ViewType">
/// The slice type presented to source code.
/// </param>
internal sealed record StringViewBinding(StringViewKind Kind, TypeSymbol ViewType);
