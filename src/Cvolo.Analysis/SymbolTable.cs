using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Lexical symbol table that resolves declarations in the current scope before
/// delegating unresolved names to its parent scope.
/// </summary>
public sealed class SymbolTable(SymbolTable? parent = null)
{
	/// <summary>
	/// The enclosing scope consulted when a name is not declared locally.
	/// </summary>
	private readonly SymbolTable? _parent = parent;

	/// <summary>
	/// Symbols declared directly in this lexical scope.
	/// </summary>
	private readonly Dictionary<string, Symbol> _symbols = [];

	/// <summary>
	/// Registers a symbol in this scope, replacing any existing declaration
	/// with the same name.
	/// </summary>
	public void Declare(Symbol symbol)
	{
		_symbols[symbol.Name] = symbol;
	}

	/// <summary>
	/// Resolves a name from this scope, falling back to the parent scope when
	/// no local declaration exists.
	/// </summary>
	public Symbol? Lookup(string name)
	{
		var hasLocal = _symbols.TryGetValue(name, out var symbol);
		if (hasLocal)
			return symbol;

		return _parent?.Lookup(name);
	}
}
