using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Identifies one compiler-owned immutable string operation selected during binding.
/// </summary>
internal enum StringCallOperation
{
	/// <summary>
	/// Creates an independent immutable copy when the source storage is owned.
	/// </summary>
	Clone,

	/// <summary>
	/// Extracts a NUL-terminated native pointer, rejecting interior NUL bytes.
	/// </summary>
	AsCString,

	/// <summary>
	/// Returns a pointer to the UTF-8 payload without requiring NUL termination.
	/// </summary>
	AsUtf8Pointer,

	/// <summary>
	/// Attempts NUL-terminated extraction without panicking or allocating; rejects interior NUL.
	/// </summary>
	TryAsCString
}

/// <summary>
/// Frozen binding result for a built-in string operation. The result type is fixed at
/// binding time so HIR, MIR, completion and tooling share one semantic answer.
/// </summary>
internal sealed record StringCallBinding(StringCallOperation Operation, TypeSymbol ResultType);
