namespace Cvolo.Core.AST.Base;

/// <summary>
/// The safety tier of a function declaration.
/// </summary>
public enum SafetyTier
{
	/// <summary>
	/// Ordinary safe code with language safety guarantees enforced.
	/// </summary>
	Safe,

	/// <summary>
	/// Code that uses unbound operations without taking a full unsafe block contract.
	/// </summary>
	Unbound,

	/// <summary>
	/// Code inside an unsafe context that may perform unsafe operations.
	/// </summary>
	Unsafe
}
