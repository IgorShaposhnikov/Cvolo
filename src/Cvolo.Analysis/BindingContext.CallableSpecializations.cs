using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionDeclarationSyntax, CompilationUnitSyntax> _functionTemplateUnits = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<TypeIdentity, FunctionSymbol> _functionSpecializations = [];
	private readonly Dictionary<FunctionDeclarationSyntax, FunctionSymbol> _generatedFunctionSymbols = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, ExplicitFunctionSpecialization> _explicitFunctionSpecializations = new(StringComparer.Ordinal);

	private sealed record ExplicitFunctionSpecialization(string TemplateName, TypeSymbol[] Arguments, FunctionSymbol Symbol);

	/// <summary>
	/// Retains the exact generated declaration for validation of an explicit specialization.
	/// Its source spelling can differ from the canonical linkage spelling (e.g. an alias).
	/// </summary>
	internal Dictionary<FunctionDeclarationSyntax, FunctionDeclarationSyntax> ExplicitFunctionSpecializationDeclarations { get; } = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Records the lexical context of the selected declaration, independently of the shared
	/// name index which may also contain ordinary overloads.
	/// </summary>
	internal void RegisterFunctionTemplateUnit(FunctionDeclarationSyntax declaration, CompilationUnitSyntax unit)
	{
		_functionTemplateUnits.Add(declaration, unit);
	}

	/// <summary>
	/// Gets the recorded declaration origin without repeating source lookup.
	/// </summary>
	internal CompilationUnitSyntax RequireFunctionTemplateUnit(FunctionDeclarationSyntax declaration)
	{
		return _functionTemplateUnits[declaration];
	}

	/// <summary>
	/// The specialization belongs to the exact defining declaration and ordered semantic
	/// arguments in this universe. Neither its display name nor its signature is its identity.
	/// Reuse the owner handle already allocated for the declaration's generic parameters.
	/// </summary>
	internal TypeIdentity GetFunctionSpecializationKey(FunctionDeclarationSyntax declaration, IReadOnlyList<TypeSymbol> arguments)
	{
		return TypeIdentity.Constructed(GetGenericOwner(declaration), arguments);
	}

	/// <summary>
	/// Queries the semantic cache first. The existing name index is used only to detect
	/// collisions in the currently supported linkage/lookup spelling, never as an equality oracle.
	/// True with a null symbol means the collision was diagnosed and must not be materialized.
	/// </summary>
	internal bool TryGetFunctionSpecialization(TypeIdentity key, string name, FunctionDeclarationSyntax declaration, out FunctionSymbol? symbol)
	{
		if (_functionSpecializations.TryGetValue(key, out symbol))
			return true;

		if (!MonomorphizedFunctions.TryGetValue(name, out var conflictingSymbol)
			&& Globals.Lookup(name) is not FunctionSymbol)
		{
			return false;
		}

		var unit = RequireFunctionTemplateUnit(declaration);
		var conflict = DescribeProducerConflict(conflictingSymbol?.DeclaringUnit, unit);
		var message = $"Specialization '{name}' has a conflicting semantic identity; current linkage cannot distinguish the declarations.";
		if (conflict is not null)
		{
			message += $" Conflicting declarations originate from {conflict}.";
		}

		Diagnostics.Report(FileContexts[unit], declaration.NameSpan, message, DiagnosticIds.DuplicateDefinitionOf);
		return true;
	}

	/// <summary>
	/// Publishes a generated specialization before recursive body validation. The semantic
	/// cache owns reuse; the existing name index serves consumers of the emitted symbol.
	/// </summary>
	internal void RegisterFunctionSpecialization(TypeIdentity key, FunctionSymbol symbol)
	{
		_functionSpecializations.Add(key, symbol);
		MonomorphizedFunctions.Add(symbol.Name, symbol);
	}

	/// <summary>
	/// Records explicitly declared specializations during declaration collection. The defining
	/// template may occur later in the same compilation, so its identity is bound separately.
	/// </summary>
	internal void RegisterExplicitFunctionSpecialization(FunctionDeclarationSyntax source, FunctionDeclarationSyntax generated, string templateName, TypeSymbol[] arguments, FunctionSymbol symbol)
	{
		_explicitFunctionSpecializations[symbol.Name] = new ExplicitFunctionSpecialization(templateName, arguments, symbol);
		ExplicitFunctionSpecializationDeclarations[source] = generated;
		MonomorphizedFunctions[symbol.Name] = symbol;
		RegisterGeneratedFunction(generated, symbol);
		SymbolUnits[symbol.Name] = symbol.DeclaringUnit!;
	}

	/// <summary>
	/// Records the exact symbol of every generated free-function body, including
	/// inherited protocol defaults that are ordinary overloads rather than generic
	/// specializations. Emission must consume this binding instead of inferring
	/// provenance from a name or assuming all generated bodies share one cache.
	/// </summary>
	internal void RegisterGeneratedFunction(FunctionDeclarationSyntax declaration, FunctionSymbol symbol)
	{
		_generatedFunctionSymbols.Add(declaration, symbol);
		MonomorphizedFunctionDecls.Add(declaration);
	}

	/// <summary>
	/// Gets the symbol recorded when this generated declaration was registered.
	/// Missing bindings are compiler invariant violations, not name lookup requests.
	/// </summary>
	public FunctionSymbol GetGeneratedFunctionSymbol(FunctionDeclarationSyntax declaration)
	{
		return _generatedFunctionSymbols[declaration];
	}

	/// <summary>
	/// Connects declared specializations to their selected template before any body can demand
	/// an instance. Existing explicit-specialization selection and linkage rules are retained.
	/// </summary>
	internal void BindExplicitFunctionSpecializations()
	{
		foreach (var specialization in _explicitFunctionSpecializations.Values)
		{
			if (!GenericFunctionTemplates.TryGetValue(specialization.TemplateName, out var template))
				continue;

			var key = GetFunctionSpecializationKey(template, specialization.Arguments);
			_functionSpecializations.Add(key, specialization.Symbol);
		}
	}
}
