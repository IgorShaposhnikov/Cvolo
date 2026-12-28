using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// One selected definition in the transitional source emitter schedule.
/// Lifecycle wrappers retain their original semantic declaration instead
/// of claiming an independent body identity.
/// </summary>
public sealed class PreparedFunctionBody
{
	/// <summary>
	/// Captures one scheduled function body together with its source adapter and
	/// lexical unit for the transitional source emitter.
	/// </summary>
	internal PreparedFunctionBody(
		SyntaxNode source,
		FunctionDeclarationSyntax body,
		string emissionName,
		CompilationUnitSyntax unit,
		FunctionSymbol? selectedSymbol,
		TypeIdentity? callableIdentity)
	{
		Source = source;
		Body = body;
		EmissionName = emissionName;
		Unit = unit;
		SelectedSymbol = selectedSymbol;
		CallableIdentity = callableIdentity;
	}

	/// <summary>
	/// Original callable or lifecycle declaration, before source expansion.
	/// </summary>
	public SyntaxNode Source { get; }

	/// <summary>
	/// Executable source adapter, including a lifecycle wrapper if needed.
	/// </summary>
	public FunctionDeclarationSyntax Body { get; }

	/// <summary>
	/// Exact linkage selected by the existing definition schedule.
	/// </summary>
	public string EmissionName { get; }

	/// <summary>
	/// Lexical context required by the transitional source emitter.
	/// </summary>
	public CompilationUnitSyntax Unit { get; }

	/// <summary>
	/// Explicit binding where the source emitter already consumes one.
	/// Other declarations retain their existing signature lookup contract.
	/// </summary>
	public FunctionSymbol? SelectedSymbol { get; }

	/// <summary>
	/// Semantic identity of the scheduled callable, independent of HIR
	/// publication and the temporary source adapter's symbol argument.
	/// </summary>
	internal TypeIdentity? CallableIdentity { get; }
}

public sealed partial class BindingContext
{
	private readonly Dictionary<SyntaxNode, SyntaxNode> _executionDeclarationOrigins = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Retains the original declaration through post-binding container
	/// reconstruction. This does not publish another HIR body.
	/// </summary>
	internal void RecordExecutionDeclaration(SyntaxNode original, SyntaxNode lowered)
	{
		_executionDeclarationOrigins.Add(lowered, _executionDeclarationOrigins.GetValueOrDefault(original, original));
	}

	/// <summary>
	/// Selects the existing top-level definition schedule on the managed
	/// side. This is not yet a transitive MIR demand closure: signature
	/// declarations and backend-created helper functions remain separate.
	/// </summary>
	public ImmutableArray<PreparedFunctionBody> PrepareFunctionBodies(IReadOnlyList<CompilationUnitSyntax> units)
	{
		var result = ImmutableArray.CreateBuilder<PreparedFunctionBody>();
		// Preserve the existing source and specialization definition order.
		var emittedFunctionNames = new HashSet<string>();

		foreach (var unit in units)
		{
			// Package API units are declarations only. Their implementations live in
			// Sector 3 bitcode and are linked after this module is emitted.
			if (ExternalPackageUnits.Contains(unit))
				continue;

			using var resolution = EnterResolutionEnvironment(unit);
			var namespaceName = unit.NamespaceDeclaration?.Name;
			var members = namespaceName != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is FunctionDeclarationSyntax function)
				{
					AddTopLevelFunction(function, unit, namespaceName);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					AddExposeExternBlock(exportBlock, unit, namespaceName);
				}
				else if (member is ExtensionDeclarationSyntax extensionDeclaration)
				{
					AddExtensionDeclarations(extensionDeclaration, unit, namespaceName);
				}
			}
		}

		var emittedSpecializationSymbols = new HashSet<FunctionSymbol>(ReferenceEqualityComparer.Instance);

		foreach (var instanceDeclaration in MonomorphizedFunctionDecls)
		{
			// Pending, Rejected and Invalidated bodies must not be emitted. Explicit
			// specializations and protocol defaults still use their existing validation path.
			var symbol = GetGeneratedFunctionSymbol(instanceDeclaration);
			var state = GetMonomorphizationState(symbol);
			if (state is not (MonomorphizationState.Absent or MonomorphizationState.Ready))
				continue;

			if (!emittedSpecializationSymbols.Add(symbol))
				continue;

			var canonicalName = NormalizeGenericName(instanceDeclaration.Name);
			var originalUnit = symbol.DeclaringUnit
				?? throw new InvalidOperationException($"Specialization '{canonicalName}' has no declaring unit.");
			if (ExternalPackageUnits.Contains(originalUnit))
				continue;

			if (emittedFunctionNames.Add(canonicalName))
			{
				using var resolution = EnterResolutionEnvironment(originalUnit);
				AddPreparedBody(instanceDeclaration, instanceDeclaration, instanceDeclaration.Name, originalUnit, symbol);
			}
		}

		// Emit monomorphized extension methods and constructors.
		foreach (var declaration in MonomorphizedExtensionDecls)
		{
			var symbol = GetGeneratedFunctionSymbol(declaration);
			if (GetMonomorphizationState(symbol) != MonomorphizationState.Ready)
				continue;

			if (!emittedSpecializationSymbols.Add(symbol))
				continue;

			var emitName = symbol.Name;
			var originalUnit = symbol.DeclaringUnit ?? SymbolUnits.GetValueOrDefault(emitName)
				?? throw new InvalidOperationException($"Generated extension '{emitName}' has no declaring unit.");
			if (ExternalPackageUnits.Contains(originalUnit))
				continue;

			if (emittedFunctionNames.Add(emitName))
			{
				using var resolution = EnterResolutionEnvironment(originalUnit);

				if (declaration is FunctionDeclarationSyntax function)
				{
					AddPreparedBody(declaration, function, emitName, originalUnit, symbol);
				}
				else if (declaration is ConstructorDeclarationSyntax constructor)
				{
					AddPreparedBody(declaration, constructor.ToFunctionDeclaration(), emitName, originalUnit, dependencySymbol: symbol);
				}
			}
		}

		return result.ToImmutable();

		// <summary>
		// Adds a top-level function after rejecting implicit templates and reserving
		// its overload-mangled name in the emitted-function set.
		// </summary>
		void AddTopLevelFunction(FunctionDeclarationSyntax function, CompilationUnitSyntax unit, string? namespaceName)
		{
			if (function.GenericParameters.Count != 0)
				return;

			if (function.Name.Contains('<'))
				return;

			// Interface-parameterized functions are implicit templates (no value representation);
			// their monomorphized instances are emitted separately in Pass E.
			var interfaceTemplateName = GetMangledName(function.Name, namespaceName);
			if (InterfaceFunctionTemplates.ContainsKey(interfaceTemplateName))
				return;

			// Protocol-parameterized functions are implicit templates too (no value representation);
			// their monomorphized instances are emitted separately in Pass E.
			if (ProtocolFunctionTemplates.ContainsKey(interfaceTemplateName))
				return;

			// Keep 'main' / 'Main' global and unmangled.
			var mangledName = function.Name is "main" or "Main"
				? "main"
				: GetMangledName(function.Name, namespaceName);

			// Generate function bodies using their overloaded mangled names.
			var parameterTypes = function.Parameters
				.Select(parameter => ResolveType(parameter.Type)!)
				.ToList();
			var overloadedMangledName = GetOverloadedMangledName(mangledName, parameterTypes);
			if (emittedFunctionNames.Add(overloadedMangledName))
			{
				AddPreparedBody(function, function, overloadedMangledName, unit);
			}
		}

		// <summary>
		// Adds exported extern block functions that are declared symbols and reserve
		// their emitted names after template and export checks.
		// </summary>
		void AddExposeExternBlock(ExposeExternBlockSyntax exportBlock, CompilationUnitSyntax unit, string? namespaceName)
		{
			foreach (var exportFunction in exportBlock.Functions)
			{
				if (exportFunction.GenericParameters.Count != 0)
					continue;

				if (exportFunction.Name.Contains('<'))
					continue;

				var exportTemplateName = GetMangledName(exportFunction.Name, namespaceName);
				if (InterfaceFunctionTemplates.ContainsKey(exportTemplateName))
					continue;

				if (ProtocolFunctionTemplates.ContainsKey(exportTemplateName))
					continue;

				if (!DeclaredFunctionSymbols.TryGetValue(exportFunction, out var symbol))
					continue;

				if (!symbol.IsExported)
					continue;

				if (emittedFunctionNames.Add(symbol.Name))
				{
					AddPreparedBody(exportFunction, exportFunction, symbol.Name, unit);
				}
			}
		}

		// <summary>
		// Adds extension methods, operator and destructor candidates, and
		// constructors for a non-protocol extension declaration.
		// </summary>
		void AddExtensionDeclarations(ExtensionDeclarationSyntax extensionDeclaration, CompilationUnitSyntax unit, string? namespaceName)
		{
			// Default implementations written on a protocol definition are never emitted
			// standalone (their receiver is abstract); a substituted copy is materialized
			// onto each conforming type.
			if (ResolveType(extensionDeclaration.ExtendedTypeName) is ProtocolTypeSymbol)
				return;

			// Ordinary method bodies belong to their bound declarations, not every
			// concrete candidate currently present in the member's overload bucket.
			foreach (var method in extensionDeclaration.Methods)
			{
				var symbol = FindDeclaredExtensionSymbol(method);
				if (symbol is null)
					continue;

				if (!emittedFunctionNames.Add(symbol.Name))
					continue;

				AddPreparedBody(method, method, symbol.Name, unit, symbol);
			}

			foreach (var destructor in extensionDeclaration.Destructors)
			{
				AddExtensionCallableCandidates(
					extensionDeclaration,
					unit,
					namespaceName,
					destructor,
					destructor.ToFunctionDeclaration());
			}

			foreach (var operation in extensionDeclaration.Operators)
			{
				AddExtensionCallableCandidates(
					extensionDeclaration,
					unit,
					namespaceName,
					operation,
					operation.ToFunctionDeclaration());
			}

			var constructorBaseName = GetMangledName(extensionDeclaration.ExtendedTypeName, namespaceName);
			if (!OverloadedFunctions.TryGetValue(constructorBaseName, out var constructorCandidates))
				return;

			foreach (var candidate in constructorCandidates)
			{
				if (!emittedFunctionNames.Add(candidate.Name))
					continue;

				var constructorDeclaration = FindEmissionConstructor(extensionDeclaration.Constructors, candidate);
				if (constructorDeclaration is null)
					continue;

				AddPreparedBody(
					constructorDeclaration,
					constructorDeclaration.ToFunctionDeclaration(),
					candidate.Name,
					unit,
					dependencySymbol: candidate);
			}
		}

		// <summary>
		// Adds overload candidates matching the associated-versus-instance callable
		// form of an extension destructor or operator declaration.
		// </summary>
		void AddExtensionCallableCandidates(ExtensionDeclarationSyntax extensionDeclaration, CompilationUnitSyntax unit, string? namespaceName,
			SyntaxNode origin, FunctionDeclarationSyntax method)
		{
			// Instance and associated overload sets are disjoint, but they can share a source
			// name, so the candidate table is chosen by the declared callable form. Consulting
			// both tables would emit this method's body under a candidate belonging to the
			// other form (and skip the candidate that actually belongs to this one).
			var baseMangledName = GetMangledName($"{extensionDeclaration.ExtendedTypeName}.{method.Name}", namespaceName);
			var candidatesByForm = method.IsAssociated
				? AssociatedFunctions
				: OverloadedFunctions;
			if (!candidatesByForm.TryGetValue(baseMangledName, out var candidates))
				return;

			foreach (var candidate in candidates)
			{
				if (method.IsAssociated != (candidate.CallableKind == CallableKind.Associated))
					continue;

				if (emittedFunctionNames.Add(candidate.Name))
				{
					AddPreparedBody(origin, method, candidate.Name, unit, dependencySymbol: candidate);
				}
			}
		}

		// <summary>
		// Records a prepared body after resolving its source origin, callable
		// identity, and dependency symbol while preserving name reservation order.
		// </summary>
		void AddPreparedBody(SyntaxNode origin, FunctionDeclarationSyntax body, string name, CompilationUnitSyntax unit,
			FunctionSymbol? symbol = null, FunctionSymbol? dependencySymbol = null)
		{
			// Preserve the old name reservation order, including prototypes,
			// but do not count bodyless declarations as executable demand.
			if (!body.HasBody)
				return;

			var source = _executionDeclarationOrigins.GetValueOrDefault(origin, origin);
			var callable = dependencySymbol ?? symbol ?? FindPreparedCallable(source);
			var identity = callable is null ? null : GetSelectedCallableIdentity(callable);
			result.Add(new PreparedFunctionBody(source, body, name, unit, symbol, identity));
		}
	}

	/// <summary>
	/// Reuses declaration-bound symbols for the managed demand schedule.
	/// Lifecycle candidates without a direct declaration binding must be
	/// supplied by the schedule that already selected them.
	/// </summary>
	private FunctionSymbol? FindPreparedCallable(SyntaxNode declaration)
	{
		return FindGeneratedFunctionSymbol(declaration) ?? (declaration switch
		{
			FunctionDeclarationSyntax function => DeclaredFunctionSymbols.GetValueOrDefault(function) ?? FindDeclaredExtensionSymbol(function),
			DestructorDeclarationSyntax destructor => FindDeclaredDestructor(destructor),
			OperatorDeclarationSyntax operation => _declaredOperatorSymbols.GetValueOrDefault(operation),
			_ => null
		});
	}

	/// <summary>
	/// Shares the existing constructor signature matching between managed
	/// body selection and native signature declaration. This temporary
	/// adapter retains the existing receiver and overload rules.
	/// </summary>
	public ConstructorDeclarationSyntax? FindEmissionConstructor(IReadOnlyList<ConstructorDeclarationSyntax> constructors, FunctionSymbol candidate)
	{
		var candidateParameterTypeNames = candidate.Parameters[0].Type is PointerTypeSymbol
			? candidate.Parameters
				.Skip(1)
				.Select(parameter => parameter.Type.Name)
				.ToList()
			: candidate.Parameters
				.Select(parameter => parameter.Type.Name)
				.ToList();

		foreach (var constructor in constructors)
		{
			if (MatchesConstructorSignature(constructor))
				return constructor;
		}

		return null;

		// <summary>
		// Checks that a constructor has the same parameter count and resolved
		// parameter type names as the selected candidate.
		// </summary>
		bool MatchesConstructorSignature(ConstructorDeclarationSyntax constructor)
		{
			if (constructor.Parameters.Count != candidateParameterTypeNames.Count)
				return false;

			for (var index = 0; index < candidateParameterTypeNames.Count; index++)
			{
				var resolved = ResolveType(constructor.Parameters[index].Type)?.Name;
				var parameterType = resolved ?? constructor.Parameters[index].Type;
				if (parameterType != candidateParameterTypeNames[index])
					return false;
			}

			return true;
		}
	}
}
