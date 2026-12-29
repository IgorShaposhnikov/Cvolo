namespace Cvolo.Core.AST.Base;

/// <summary>
/// Identifies whether a lambda body is an expression or a block.
/// </summary>
public enum LambdaBodyKind
{
	/// <summary>
	/// The lambda body is a single expression.
	/// </summary>
	Expression,

	/// <summary>
	/// The lambda body is a statement block.
	/// </summary>
	Block,
}
