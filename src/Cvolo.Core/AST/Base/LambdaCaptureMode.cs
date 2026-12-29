namespace Cvolo.Core.AST.Base;

/// <summary>
/// The capture mode written on a lambda expression.
/// </summary>
public enum LambdaCaptureMode
{
	/// <summary>
	/// Captures values using the language default mode.
	/// </summary>
	Default,

	/// <summary>
	/// Captures captured values by moving them into the lambda.
	/// </summary>
	Move,

	/// <summary>
	/// Captures captured values by read-only reference.
	/// </summary>
	Ref,

	/// <summary>
	/// Captures captured values by mutable reference.
	/// </summary>
	RefVar,
}
