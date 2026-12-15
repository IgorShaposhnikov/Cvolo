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

	public SyntaxNode Declaration { get; }
	public string EmissionName { get; }
	public CompilationUnitSyntax? Unit { get; }
	public bool IsExternalDeclaration { get; }
	public bool ForceExternalDefinition { get; }
	public FunctionSymbol? SelectedSymbol { get; }
	public string? ExportAlias { get; }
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
		var previousUnit = CurrentUnit;
		var previousNamespace = CurrentNamespace;
		var result = ImmutableArray.CreateBuilder<PreparedFunctionSignature>();
		try
		{
			var declarationUnits = units.Concat(ExternalPackageUnits.Where(unit => !units.Contains(unit)));
			foreach (var unit in declarationUnits)
			{
				var ns = unit.NamespaceDeclaration?.Name;
				CurrentUnit = unit;
				CurrentNamespace = ns;
				var isExternalPackageUnit = ExternalPackageUnits.Contains(unit);
				var isSdkUnit = FileContexts.TryGetValue(unit, out var unitContext)
					&& unitContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
				var members = ns != null ? unit.NamespaceDeclaration!.Members : unit.Members;

				foreach (var member in members)
				{
					switch (member)
					{
						case ExternDeclarationSyntax ext:
							Add(ext, ext.Name, dependencySymbol: Globals.Lookup(ext.Name) as FunctionSymbol);
							break;
						case ExternBlockSyntax extBlock:
							foreach (var fn in extBlock.Functions)
							{
								var sourceName = GetMangledName(fn.Name, ns);
								if (Globals.Lookup(sourceName) is not FunctionSymbol funcSym)
								{
									continue;
								}

								Add(fn, funcSym.Name, symbol: funcSym);
							}

							break;
						case FunctionDeclarationSyntax func when func.GenericParameters.Count == 0 && !func.Name.Contains('<'):
							var ifaceTemplateName = GetMangledName(func.Name, ns);
							if (InterfaceFunctionTemplates.ContainsKey(ifaceTemplateName)
								|| ProtocolFunctionTemplates.ContainsKey(ifaceTemplateName)
								|| (!func.HasBody && !isExternalPackageUnit)
								|| func.Attributes.Any(a => a.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute"))
							{
								continue;
							}

							var mangledName = func.Name is "main" or "Main"
								? "main"
								: GetMangledName(func.Name, ns);
							var paramTypes = func.Parameters.Select(p => ResolveType(p.Type)!).ToList();
							Add(func, GetOverloadedMangledName(mangledName, paramTypes), isExternalPackageUnit, isSdkUnit);
							break;
						case ExposeExternBlockSyntax exportBlock:
							SelectExports(exportBlock, ns);
							break;
						case ExtensionDeclarationSyntax extDecl:
							SelectExtension(extDecl, ns, isExternalPackageUnit, isSdkUnit);
							break;
					}
				}
			}

			foreach (var instDecl in MonomorphizedFunctionDecls)
			{
				// Pending and failed bodies are skipped. Explicit specializations and protocol
				// defaults still use their existing validation path.
				var symbol = GetGeneratedFunctionSymbol(instDecl);
				var state = GetMonomorphizationState(symbol);
				if (state is not (MonomorphizationState.Absent or MonomorphizationState.Ready))
					continue;

				var originalUnit = symbol.DeclaringUnit
					?? throw new InvalidOperationException($"Specialization '{instDecl.Name}' has no declaring unit.");
				CurrentUnit = originalUnit;
				CurrentNamespace = originalUnit?.NamespaceDeclaration?.Name;
				var isExternalUnit = originalUnit is not null && ExternalPackageUnits.Contains(originalUnit);
				var isSdkUnit = originalUnit is not null
					&& FileContexts.TryGetValue(originalUnit, out var originalContext)
					&& originalContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
				Add(instDecl, instDecl.Name, isExternalUnit, isSdkUnit, symbol);
			}

			foreach (var decl in MonomorphizedExtensionDecls)
			{
				var symbol = GetGeneratedFunctionSymbol(decl);
				if (GetMonomorphizationState(symbol) != MonomorphizationState.Ready)
					continue;

				var emitName = symbol.Name;
				var originalUnit = symbol.DeclaringUnit ?? SymbolUnits.GetValueOrDefault(emitName);
				CurrentUnit = originalUnit;
				CurrentNamespace = originalUnit?.NamespaceDeclaration?.Name;
				var isExternalUnit = originalUnit is not null && ExternalPackageUnits.Contains(originalUnit);
				var isSdkUnit = originalUnit is not null
					&& FileContexts.TryGetValue(originalUnit, out var originalContext)
					&& originalContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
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
		}
		finally
		{
			CurrentUnit = previousUnit;
			CurrentNamespace = previousNamespace;
		}

		void Add(SyntaxNode declaration, string emissionName, bool isExternalDeclaration = false, bool forceExternalDefinition = false,
			FunctionSymbol? symbol = null, string? exportAlias = null, ConstructorDeclarationSyntax? initializer = null, FunctionSymbol? dependencySymbol = null)
		{
			var source = _executionDeclarationOrigins.GetValueOrDefault(declaration, declaration);
			var callable = dependencySymbol ?? symbol ?? FindPreparedCallable(source);
			var identity = callable is null ? null : GetSelectedCallableIdentity(callable);
			result.Add(new PreparedFunctionSignature(declaration, emissionName, CurrentUnit, isExternalDeclaration, forceExternalDefinition,
				symbol, exportAlias, initializer, identity));
		}

		void SelectExports(ExposeExternBlockSyntax exportBlock, string? currentNamespace)
		{
			foreach (var exportFunction in exportBlock.Functions)
			{
				var templateName = GetMangledName(exportFunction.Name, currentNamespace);
				if (InterfaceFunctionTemplates.ContainsKey(templateName)
					|| ProtocolFunctionTemplates.ContainsKey(templateName)
					|| !exportFunction.HasBody
					|| exportFunction.Attributes.Any(a => a.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute"))
				{
					continue;
				}

				if (!DeclaredFunctionSymbols.TryGetValue(exportFunction, out var symbol) || !symbol.IsExported)
					continue;

				Add(exportFunction, symbol.Name, symbol: symbol, exportAlias: symbol.ExposeName ?? exportFunction.Name, dependencySymbol: symbol);
			}
		}

		void SelectExtension(ExtensionDeclarationSyntax extension, string? currentNamespace, bool isExternalDeclaration, bool forceExternalDefinition)
		{
			if (ResolveType(extension.ExtendedTypeName) is ProtocolTypeSymbol)
				return;

			foreach (var method in extension.Methods)
			{
				var symbol = FindDeclaredExtensionSymbol(method);
				if (symbol is not null)
					Add(method, symbol.Name, isExternalDeclaration, forceExternalDefinition, dependencySymbol: symbol);
			}

			foreach (var method in extension.Destructors.Select(static d => d.ToFunctionDeclaration())
				.Concat(extension.Operators.Select(static o => o.ToFunctionDeclaration())))
			{
				var baseName = GetMangledName($"{extension.ExtendedTypeName}.{method.Name}", currentNamespace);
				// Instance and associated overload sets are disjoint but may share a source name, so the
				// candidate table is selected by the declared callable form. Consulting both tables would
				// declare this signature's prototype under a candidate of the other form.
				var candidatesByForm = method.IsAssociated
					? AssociatedFunctions
					: OverloadedFunctions;

				if (candidatesByForm.TryGetValue(baseName, out var candidates))
				{
					foreach (var candidate in candidates)
					{
						if (method.IsAssociated != (candidate.CallableKind == CallableKind.Associated))
							continue;

						Add(method, candidate.Name, isExternalDeclaration, forceExternalDefinition, dependencySymbol: candidate);
					}
				}
			}

			foreach (var constructor in extension.Constructors)
			{
				var baseName = GetMangledName(extension.ExtendedTypeName, currentNamespace);
				if (!OverloadedFunctions.TryGetValue(baseName, out var candidates))
				{
					continue;
				}

				foreach (var candidate in candidates)
				{
					var matchingDeclaration = FindEmissionConstructor(extension.Constructors, candidate) ?? constructor;
					Add(matchingDeclaration.ToFunctionDeclaration(), candidate.Name, isExternalDeclaration, forceExternalDefinition,
						initializer: matchingDeclaration.HasConstructorInitializer ? matchingDeclaration : null, dependencySymbol: candidate);
				}
			}
		}
	}
}
