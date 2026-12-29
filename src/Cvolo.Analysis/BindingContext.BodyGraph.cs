using Cvolo.Analysis.Symbols;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Exposes the stable declaration identities and source facts needed by the
/// complete body graph query boundary. The methods intentionally return only
/// syntax and symbol facts owned by the binder.
/// </summary>
public sealed partial class BindingContext
{
	/// <summary>
	/// Enumerates every source declaration that owns an ordinary body.
	/// </summary>
	internal IReadOnlyList<KeyValuePair<SyntaxNode, CompilationUnitSyntax>> GetBodyGraphSourceDeclarations()
	{
		return [.. _sourceBodyUnits];
	}

	/// <summary>
	/// Enumerates every generated specialization declaration that owns a body.
	/// </summary>
	internal IReadOnlyList<KeyValuePair<SyntaxNode, FunctionSymbol>> GetBodyGraphGeneratedDeclarations()
	{
		return [.. _generatedFunctionSymbols];
	}

	/// <summary>
	/// Returns the source file that owns a declaration body, when available.
	/// </summary>
	internal string? GetBodyGraphFilePath(SyntaxNode declaration)
	{
		if (_sourceBodyUnits.TryGetValue(declaration, out var sourceUnit))
		{
			if (FileContexts.TryGetValue(sourceUnit, out var sourceFile))
			{
				return sourceFile.FilePath;
			}
		}

		if (FindGeneratedFunctionSymbol(declaration)?.DeclaringUnit is { } generatedUnit)
		{
			if (FileContexts.TryGetValue(generatedUnit, out var generatedFile))
			{
				return generatedFile.FilePath;
			}
		}

		if (declaration is FunctionDeclarationSyntax function)
		{
			var symbol = DeclaredFunctionSymbols.GetValueOrDefault(function) ?? FindDeclaredExtensionSymbol(function);
			if (symbol?.DeclaringUnit is { } functionUnit)
			{
				if (FileContexts.TryGetValue(functionUnit, out var functionFile))
				{
					return functionFile.FilePath;
				}
			}
		}

		return null;
	}

	/// <summary>
	/// Resolves the callable symbol that owns a body declaration.
	/// </summary>
	internal FunctionSymbol? FindBodyGraphCallable(SyntaxNode declaration)
	{
		if (FindGeneratedFunctionSymbol(declaration) is { } generated)
		{
			return generated;
		}

		return declaration switch
		{
			FunctionDeclarationSyntax function => DeclaredFunctionSymbols.GetValueOrDefault(function) ?? FindDeclaredExtensionSymbol(function),
			ConstructorDeclarationSyntax constructor => FindConstructorSymbol(constructor),
			DestructorDeclarationSyntax destructor => FindDeclaredDestructor(destructor),
			OperatorDeclarationSyntax operation => _declaredOperatorSymbols.GetValueOrDefault(operation),
			_ => null
		};
	}

	/// <summary>
	/// Returns a stable display name for a declaration body. Ordinary and
	/// generated callables prefer the binder symbol name so unrelated edits do
	/// not change their query identity.
	/// </summary>
	internal string GetBodyGraphCallableName(SyntaxNode declaration)
	{
		if (FindBodyGraphCallable(declaration) is { } symbol)
		{
			return symbol.Name;
		}

		return declaration switch
		{
			FunctionDeclarationSyntax function => function.Name,
			_ => declaration.GetType().Name
		};
	}

	/// <summary>
	/// Returns the monomorphization state for generated declarations only.
	/// </summary>
	internal string? GetBodyGraphSpecialization(SyntaxNode declaration)
	{
		var symbol = FindGeneratedFunctionSymbol(declaration);
		if (symbol is null)
		{
			return null;
		}

		return GetMonomorphizationState(symbol).ToString();
	}

	/// <summary>
	/// Returns the source or generated unit that owns a declaration body.
	/// </summary>
	internal CompilationUnitSyntax? GetBodyGraphSourceUnit(SyntaxNode declaration)
	{
		if (_sourceBodyUnits.TryGetValue(declaration, out var sourceUnit))
		{
			return sourceUnit;
		}

		return FindGeneratedFunctionSymbol(declaration)?.DeclaringUnit;
	}

	/// <summary>
	/// Reports whether a declaration body belongs to an external package
	/// boundary where complete local graph publication is unavailable.
	/// </summary>
	internal bool IsBodyGraphExternal(SyntaxNode declaration)
	{
		var sourceUnit = GetBodyGraphSourceUnit(declaration);
		if (sourceUnit is null)
		{
			return false;
		}

		return ExternalPackageUnits.Contains(sourceUnit);
	}

	/// <summary>
	/// Returns the current number of generated body declarations.
	/// </summary>
	internal int GetBodyGraphGeneratedDeclarationCount()
	{
		return _generatedFunctionSymbols.Count;
	}

	/// <summary>
	/// Returns a deterministic summary of generated declaration names for
	/// complete body graph inventory fingerprints.
	/// </summary>
	internal string GetBodyGraphGeneratedSummary()
	{
		var names = _generatedFunctionSymbols.Values
			.Select(symbol => symbol.Name)
			.OrderBy(name => name, StringComparer.Ordinal);

		return string.Join(",", names);
	}
}
