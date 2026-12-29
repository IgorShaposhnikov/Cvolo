namespace Cvolo.Analysis.Symbols;

/// <summary>
/// Storage origin of a variable binding within a compiled declaration.
/// </summary>
public enum OriginKind
{
	/// <summary>
	/// A local variable declared inside a function or block.
	/// </summary>
	Local,
	/// <summary>
	/// A function parameter or synthetic receiver.
	/// </summary>
	Parameter,
	/// <summary>
	/// A module-level global variable.
	/// </summary>
	Global
}
