using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis;

/// <summary>
/// One ordered signature request of the transitional executable
/// product. Preserves source/native form, lexical context, selected
/// linkage inputs and optional constructor/export obligations. Physical
/// ABI lowering remains the responsibility of the backend.
/// </summary>
public sealed class PreparedFunctionSignature
{
	/// <summary>
	/// Stores one ordered signature request together with its selected
	/// declaration, linkage inputs, and optional export or constructor obligation.
	/// </summary>
	internal PreparedFunctionSignature(SyntaxNode declaration, string emissionName, CompilationUnitSyntax? unit,
		bool isExternalDeclaration, bool forceExternalDefinition, FunctionSymbol? selectedSymbol, string? exportAlias,
		ConstructorDeclarationSyntax? initializer, TypeIdentity? callableIdentity)
	{
		Declaration = declaration;
		EmissionName = emissionName;
		Unit = unit;
		IsExternalDeclaration = isExternalDeclaration;
		ForceExternalDefinition = forceExternalDefinition;
		SelectedSymbol = selectedSymbol;
		ExportAlias = exportAlias;
		Initializer = initializer;
		CallableIdentity = callableIdentity;
	}

	/// <summary>
	/// The exact source declaration represented by this signature request.
	/// </summary>
	public SyntaxNode Declaration { get; }

	/// <summary>
	/// The backend emission name assigned to this callable.
	/// </summary>
	public string EmissionName { get; }

	/// <summary>
	/// The compilation unit that declared the callable, when available.
	/// </summary>
	public CompilationUnitSyntax? Unit { get; }

	/// <summary>
	/// Indicates whether this request represents an external declaration.
	/// </summary>
	public bool IsExternalDeclaration { get; }

	/// <summary>
	/// Indicates whether the declaration must receive external definition linkage.
	/// </summary>
	public bool ForceExternalDefinition { get; }

	/// <summary>
	/// The selected function symbol captured before dependency traversal.
	/// </summary>
	public FunctionSymbol? SelectedSymbol { get; }

	/// <summary>
	/// The export alias requested for this declaration, when exported.
	/// </summary>
	public string? ExportAlias { get; }

	/// <summary>
	/// The constructor declaration carrying initializer requirements, when applicable.
	/// </summary>
	public ConstructorDeclarationSyntax? Initializer { get; }

	/// <summary>
	/// Exact selected declaration identity, captured before dependency
	/// traversal. This is not evidence of the implementation's effects.
	/// </summary>
	internal TypeIdentity? CallableIdentity { get; }
}

public sealed partial class BindingContext
{
	/// <summary>
	/// Selects the complete existing top-level signature sequence before
	/// native emission, including declarations without a local body.
	/// Duplicate requests preserve their original order because the
	/// physical registry and constructor initialization retain it.
	/// </summary>
	public ImmutableArray<PreparedFunctionSignature> PrepareFunctionSignatures(IReadOnlyList<CompilationUnitSyntax> units)
	{
		var result = ImmutableArray.CreateBuilder<PreparedFunctionSignature>();
		var externalUnits = ExternalPackageUnits.Where(unit => !units.Contains(unit));
		var declarationUnits = units.Concat(externalUnits);

		foreach (var unit in declarationUnits)
		{
			using var resolution = EnterResolutionEnvironment(unit);
			var currentNamespace = unit.NamespaceDeclaration?.Name;
			var isExternalPackageUnit = ExternalPackageUnits.Contains(unit);
			var isSdkUnit = IsSdkUnit(unit);
			var members = currentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				switch (member)
				{
					case ExternDeclarationSyntax externDeclaration:
						Add(externDeclaration, externDeclaration.Name, dependencySymbol: Globals.Lookup(externDeclaration.Name) as FunctionSymbol);

						break;

					case ExternBlockSyntax externBlock:
						AddExternBlockFunctions(externBlock, currentNamespace);

						break;

					case FunctionDeclarationSyntax function when function.GenericParameters.Count == 0 && !function.Name.Contains('<'):
						AddSourceFunction(function, currentNamespace, isExternalPackageUnit, isSdkUnit);

						break;

					case ExposeExternBlockSyntax exportBlock:
						SelectExports(exportBlock, currentNamespace);

						break;

					case ExtensionDeclarationSyntax extension:
						SelectExtension(extension, currentNamespace, isExternalPackageUnit, isSdkUnit);

						break;
				}
			}
		}

		foreach (var specializedDeclaration in MonomorphizedFunctionDecls)
		{
			// Pending and failed bodies are skipped. Explicit specializations and protocol
			// defaults still use their existing validation path.
			var symbol = GetGeneratedFunctionSymbol(specializedDeclaration);
			var state = GetMonomorphizationState(symbol);
			if (state is not (MonomorphizationState.Absent or MonomorphizationState.Ready))
				continue;

			var originalUnit = symbol.DeclaringUnit
				?? throw new InvalidOperationException($"Specialization '{specializedDeclaration.Name}' has no declaring unit.");
			using var resolution = EnterResolutionEnvironment(originalUnit);
			var isExternalUnit = originalUnit is not null && ExternalPackageUnits.Contains(originalUnit);
			var isSdkUnit = IsSdkUnit(originalUnit);
			Add(specializedDeclaration, specializedDeclaration.Name, isExternalUnit, isSdkUnit, symbol);
		}

		foreach (var decl in MonomorphizedExtensionDecls)
		{
			var symbol = GetGeneratedFunctionSymbol(decl);
			if (GetMonomorphizationState(symbol) != MonomorphizationState.Ready)
				continue;

			var emitName = symbol.Name;
			var originalUnit = symbol.DeclaringUnit ?? SymbolUnits.GetValueOrDefault(emitName);
			using var resolution = EnterResolutionEnvironment(originalUnit);
			var isExternalUnit = originalUnit is not null && ExternalPackageUnits.Contains(originalUnit);
			var isSdkUnit = IsSdkUnit(originalUnit);

			if (decl is FunctionDeclarationSyntax function)
			{
				Add(function, emitName, isExternalUnit, isSdkUnit, dependencySymbol: symbol);
			}
			else if (decl is ConstructorDeclarationSyntax constructor)
			{
				Add(constructor.ToFunctionDeclaration(), emitName, isExternalUnit, isSdkUnit,
					initializer: constructor.HasConstructorInitializer ? constructor : null, dependencySymbol: symbol);
			}
		}

		return result.ToImmutable();

		// <summary>
		// Appends one ordered signature request using the declaration origin and
		// selected callable identity captured before dependency traversal.
		// </summary>
		void Add(
			SyntaxNode declaration,
			string emissionName,
			bool isExternalDeclaration = false,
			bool forceExternalDefinition = false,
			FunctionSymbol? symbol = null,
			string? exportAlias = null,
			ConstructorDeclarationSyntax? initializer = null,
			FunctionSymbol? dependencySymbol = null)
		{
			var source = _executionDeclarationOrigins.GetValueOrDefault(declaration, declaration);
			var callable = dependencySymbol ?? symbol ?? FindPreparedCallable(source);
			var identity = callable is null ? null : GetSelectedCallableIdentity(callable);
			result.Add(new PreparedFunctionSignature(
				declaration,
				emissionName,
				CurrentUnit,
				isExternalDeclaration,
				forceExternalDefinition,
				symbol,
				exportAlias,
				initializer,
				identity));
		}

		// <summary>
		// Schedules the resolved functions of an extern block with their
		// existing symbol names.
		// </summary>
		void AddExternBlockFunctions(ExternBlockSyntax block, string? currentNamespace)
		{
			foreach (var function in block.Functions)
			{
				var sourceName = GetMangledName(function.Name, currentNamespace);
				if (Globals.Lookup(sourceName) is not FunctionSymbol symbol)
					continue;

				Add(function, symbol.Name, symbol: symbol);
			}
		}

		// <summary>
		// Schedules one source function after filtering templates, bodyless
		// declarations, and compiler intrinsic attributes.
		// </summary>
		void AddSourceFunction(FunctionDeclarationSyntax function, string? currentNamespace, bool isExternalPackageUnit, bool isSdkUnit)
		{
			var ifaceTemplateName = GetMangledName(function.Name, currentNamespace);
			if (InterfaceFunctionTemplates.ContainsKey(ifaceTemplateName))
				return;

			if (ProtocolFunctionTemplates.ContainsKey(ifaceTemplateName))
				return;

			if (!function.HasBody && !isExternalPackageUnit)
				return;

			if (HasIntrinsicAttribute(function))
				return;

			var mangledName = function.Name is "main" or "Main"
				? "main"
				: GetMangledName(function.Name, currentNamespace);
			var paramTypes = function.Parameters
				.Select(parameter => ResolveType(parameter.Type)!)
				.ToList();
			Add(function, GetOverloadedMangledName(mangledName, paramTypes), isExternalPackageUnit, isSdkUnit);
		}

		// <summary>
		// Selects exported functions from an expose block after excluding
		// templates, bodyless declarations, intrinsics, and unexported symbols.
		// </summary>
		void SelectExports(ExposeExternBlockSyntax exportBlock, string? currentNamespace)
		{
			foreach (var exportFunction in exportBlock.Functions)
			{
				var templateName = GetMangledName(exportFunction.Name, currentNamespace);
				if (InterfaceFunctionTemplates.ContainsKey(templateName))
					continue;

				if (ProtocolFunctionTemplates.ContainsKey(templateName))
					continue;

				if (!exportFunction.HasBody)
					continue;

				if (HasIntrinsicAttribute(exportFunction))
					continue;

				if (!DeclaredFunctionSymbols.TryGetValue(exportFunction, out var symbol))
					continue;

				if (!symbol.IsExported)
					continue;

				Add(
					exportFunction,
					symbol.Name,
					symbol: symbol,
					exportAlias: symbol.ExposeName ?? exportFunction.Name,
					dependencySymbol: symbol);
			}
		}

		// <summary>
		// Schedules extension methods, destructors, operators, and constructors
		// against the overload table selected for each declaration form.
		// </summary>
		void SelectExtension(ExtensionDeclarationSyntax extension, string? currentNamespace, bool isExternalDeclaration, bool forceExternalDefinition)
		{
			var extendedType = ResolveType(extension.ExtendedTypeName);
			if (extendedType is ProtocolTypeSymbol)
				return;

			foreach (var method in extension.Methods)
			{
				var symbol = FindDeclaredExtensionSymbol(method);
				if (symbol is null)
					continue;

				if (symbol.IsBuiltin)
					continue;

				Add(method, symbol.Name, isExternalDeclaration, forceExternalDefinition, dependencySymbol: symbol);
			}

			var destructorAndOperatorDeclarations = extension.Destructors
				.Select(static destructor => destructor.ToFunctionDeclaration())
				.Concat(extension.Operators.Select(static operatorDeclaration => operatorDeclaration.ToFunctionDeclaration()));

			foreach (var method in destructorAndOperatorDeclarations)
			{
				var baseName = GetMangledName($"{extension.ExtendedTypeName}.{method.Name}", currentNamespace);
				// Instance and associated overload sets are disjoint but may share a source name, so the
				// candidate table is selected by the declared callable form. Consulting both tables would
				// declare this signature's prototype under a candidate of the other form.
				var candidatesByForm = method.IsAssociated
					? AssociatedFunctions
					: OverloadedFunctions;
				if (!candidatesByForm.TryGetValue(baseName, out var candidates))
					continue;

				foreach (var candidate in candidates)
				{
					if (method.IsAssociated != (candidate.CallableKind == CallableKind.Associated))
						continue;

					Add(method, candidate.Name, isExternalDeclaration, forceExternalDefinition, dependencySymbol: candidate);
				}
			}

			var constructorLookupName = GetMangledName(extension.ExtendedTypeName, currentNamespace);
			if (!OverloadedFunctions.TryGetValue(constructorLookupName, out var constructorCandidates))
				return;

			foreach (var candidate in constructorCandidates)
			{
				var matchingDeclaration = FindEmissionConstructor(extension.Constructors, candidate);
				if (matchingDeclaration is not null)
				{
					Add(
						matchingDeclaration.ToFunctionDeclaration(),
						candidate.Name,
						isExternalDeclaration,
						forceExternalDefinition,
						initializer: matchingDeclaration.HasConstructorInitializer ? matchingDeclaration : null,
						dependencySymbol: candidate);
				}
			}
		}

		// <summary>
		// Resolves whether a compilation unit belongs to a base or system SDK
		// through the prepared file context map.
		// </summary>
		bool IsSdkUnit(CompilationUnitSyntax? unit)
		{
			if (unit is null)
				return false;

			if (!FileContexts.TryGetValue(unit, out var unitContext))
				return false;

			return unitContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
		}

		// <summary>
		// Recognizes compiler intrinsic attributes on a function declaration before
		// any source or export signature is scheduled.
		// </summary>
		bool HasIntrinsicAttribute(FunctionDeclarationSyntax function)
		{
			return function.Attributes.Any(IsIntrinsicAttributeName);
		}

		// <summary>
		// Checks whether an attribute name denotes a compiler intrinsic marker.
		// </summary>
		bool IsIntrinsicAttributeName(AttributeSyntax attribute)
		{
			return attribute.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute";
		}
	}
}
