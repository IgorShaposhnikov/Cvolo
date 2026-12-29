namespace Cvolo.Core.AST.Base;

/// <summary>
/// The three-tier visibility model (Visibility &amp; Access Control Specification):
/// <c>private</c> = file scope, <c>internal</c> = module scope, <c>public</c> = universal ABI scope.
/// </summary>
public enum Visibility
{
	/// <summary>
	/// Visible only within the declaring file.
	/// </summary>
	Private,

	/// <summary>
	/// Visible within the declaring module.
	/// </summary>
	Internal,

	/// <summary>
	/// Visible to every module through the universal ABI contract.
	/// </summary>
	Public
}
