namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// Option flags that modify an inline assembly expression.
/// </summary>
[Flags]
public enum AsmOptions
{
	/// <summary>
	/// No assembly options are set.
	/// </summary>
	None = 0,

	/// <summary>
	/// Marks the assembly as volatile so it is not removed or moved.
	/// </summary>
	Volatile = 1 << 0,

	/// <summary>
	/// Requests realignment of the stack before the assembly runs.
	/// </summary>
	AlignStack = 1 << 1,

	/// <summary>
	/// Uses Intel assembly syntax instead of the default syntax.
	/// </summary>
	Intel = 1 << 2,
}
