using System.Collections.Immutable;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// Static storage selection for the current managed executable product.
/// The initializer is the existing bound semantic plan, not an LLVM
/// constant or a second interpretation of the initializer expression.
/// </summary>
public sealed class PreparedGlobalStorage
{
	private readonly GlobalVariableDeclarationSyntax _declaration;
	private readonly VariableSymbol _symbol;
	private readonly CompilationUnitSyntax? _declaringUnit;
	private readonly HirGlobalInitializer? _boundInitializer;
	private readonly Visibility _visibility;
	private readonly string? _library;
	private readonly string? _callingConvention;
	private readonly (string? Windows, string? Linux, string? Mac) _libraryPaths;

	internal PreparedGlobalStorage(GlobalVariableDeclarationSyntax declaration, VariableSymbol symbol, HirGlobalStorage storage, bool definesStorage, bool externalLinkage)
	{
		_declaration = declaration;
		_symbol = symbol;
		_declaringUnit = symbol.DeclaringUnit;
		_boundInitializer = symbol.BoundStaticInitializer;
		Storage = storage;
		_visibility = symbol.Visibility;
		_library = symbol.LibraryName;
		_callingConvention = symbol.CallingConvention;
		_libraryPaths = (symbol.WinPath, symbol.LinuxPath, symbol.MacPath);
		QualifiedName = symbol.QualifiedGlobalName;
		ShortName = symbol.Name;
		NativeName = symbol.IsForeign ? symbol.ImportName ?? symbol.Name : QualifiedName;
		Type = symbol.Type;
		IsForeign = symbol.IsForeign;
		IsConstant = !symbol.IsForeign && !symbol.IsMutable;
		DefinesStorage = definesStorage;
		ExternalLinkage = externalLinkage;
	}

	public string QualifiedName { get; }
	public string ShortName { get; }
	public string NativeName { get; }
	public TypeSymbol Type { get; }
	public bool IsForeign { get; }
	public bool IsConstant { get; }
	public bool DefinesStorage { get; }
	public bool ExternalLinkage { get; }

	/// <summary>
	/// Exact semantic storage identity, including imported object linkage.
	/// </summary>
	internal HirGlobalStorage Storage { get; }
	internal HirGlobalInitializer? BoundInitializer => _boundInitializer;

	/// <summary>
	/// The foreign declaration is an interface, not a local definition.
	/// The physical consumer supports scalar and raw-pointer objects.
	/// Foreign boolean bytes require a dedicated load/store adapter.
	/// </summary>
	internal bool SupportsForeignTransport => IsForeign && !DefinesStorage && ExternalLinkage && !IsConstant
		&& BoundInitializer is null && Storage.IsForeign && Storage.Type.Equals(Type.Identity)
		&& Storage.ForeignLinkage is { } linkage && linkage.IsByteBoolean == Type.Identity.Equals(TypeSymbol.Bool.Identity)
		&& !string.IsNullOrEmpty(_library) && linkage.Library == _library && linkage.Symbol == NativeName
		&& linkage.CallingConvention == (_callingConvention ?? "C")
		&& (Cvolo.Analysis.Semantics.ScalarPrimitiveFacts.IsScalar(Type.Identity)
			|| Type is RawPointerTypeSymbol);

	/// <summary>
	/// External declarations have no initializer demand in this module.
	/// A defined zero initializer remains distinct from an absent plan.
	/// </summary>
	public StaticInitializerPlan? Initializer => DefinesStorage ? _boundInitializer?.Plan : null;

	/// <summary>
	/// A different declaration, symbol, storage plan or linkage input
	/// cannot replace this prepared selection by matching its spelling.
	/// </summary>
	internal bool MatchesCurrent(GlobalVariableDeclarationSyntax declaration, VariableSymbol symbol)
	{
		return ReferenceEquals(_declaration, declaration) && ReferenceEquals(_symbol, symbol)
			&& ReferenceEquals(_declaringUnit, symbol.DeclaringUnit)
			&& ReferenceEquals(_boundInitializer, symbol.BoundStaticInitializer)
			&& ReferenceEquals(Type, symbol.Type) && _visibility == symbol.Visibility
			&& QualifiedName == symbol.QualifiedGlobalName && IsForeign == symbol.IsForeign
			&& Storage.IsMutable == symbol.IsMutable && _library == symbol.LibraryName && _callingConvention == symbol.CallingConvention
			&& _libraryPaths == (symbol.WinPath, symbol.LinuxPath, symbol.MacPath)
			&& IsConstant == (!symbol.IsForeign && !symbol.IsMutable)
			&& NativeName == (symbol.IsForeign ? symbol.ImportName ?? symbol.Name : symbol.QualifiedGlobalName);
	}
}

public sealed partial class BindingContext
{
	/// <summary>
	/// Selects global storage for the retained isolated emitter entry.
	/// Production clients use the overload with exact unit reconstruction.
	/// </summary>
	public ImmutableArray<PreparedGlobalStorage> PrepareGlobalStorage(IReadOnlySet<string>? definedGlobalNames = null)
	{
		return PrepareGlobalStorage(definedGlobalNames, [], []);
	}

	/// <summary>
	/// Resolves actual module definition demand before native emission.
	/// Source symbols keep their declaration unit when executable source
	/// expansion replaces containers; use the exact pairing for membership
	/// and origin rather than treating the old unit as a new definition.
	/// </summary>
	internal ImmutableArray<PreparedGlobalStorage> PrepareGlobalStorage(IReadOnlySet<string>? definedGlobalNames,
		IReadOnlyList<CompilationUnitSyntax> sourceUnits, IReadOnlyList<CompilationUnitSyntax> executionUnits)
	{
		var units = new Dictionary<CompilationUnitSyntax, CompilationUnitSyntax>(ReferenceEqualityComparer.Instance);
		for (var index = 0; index < sourceUnits.Count; index++)
		{
			units.Add(sourceUnits[index], executionUnits[index]);
		}

		var result = ImmutableArray.CreateBuilder<PreparedGlobalStorage>(GlobalVariables.Count);
		foreach (var (declaration, symbol) in GlobalVariables)
		{
			var source = symbol.DeclaringUnit;
			var execution = source is null ? null : units.GetValueOrDefault(source, source);
			var imported = source is not null && ExternalPackageUnits.Contains(source)
				|| execution is not null && ExternalPackageUnits.Contains(execution);
			var storage = GetHirGlobalStorage(symbol)
				?? throw new InvalidOperationException($"Global '{symbol.QualifiedGlobalName}' has no registered storage identity.");
			var definesStorage = !symbol.IsForeign && !imported
				&& (definedGlobalNames is null || definedGlobalNames.Contains(symbol.QualifiedGlobalName));

			if (definesStorage)
			{
				var initializer = symbol.BoundStaticInitializer;
				if (initializer is null || !initializer.MatchesStorage(symbol.Type, Target.PointerBytes * 8)
					|| initializer.Storage != storage)
					throw new InvalidOperationException($"Global '{symbol.QualifiedGlobalName}' has no matching bound static initializer.");
			}

			var sdk = execution is not null && FileContexts.TryGetValue(execution, out var file)
				&& file.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
			var externalLinkage = !definesStorage || sdk || definedGlobalNames is not null && symbol.Visibility == Visibility.Public;
			result.Add(new PreparedGlobalStorage(declaration, symbol, storage, definesStorage, externalLinkage));
		}

		return result.ToImmutable();
	}
}
