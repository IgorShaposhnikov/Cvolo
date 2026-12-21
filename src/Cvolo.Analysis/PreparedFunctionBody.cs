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
	internal PreparedFunctionBody(SyntaxNode source, FunctionDeclarationSyntax body, string emissionName,
		CompilationUnitSyntax unit, FunctionSymbol? selectedSymbol, TypeIdentity? callableIdentity)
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
		{
			// Preserve the existing source and specialization definition order.
			var emittedFunctionNames = new HashSet<string>();

			foreach (var unit in units)
			{
				// Package API units are declarations only. Their implementations live in
				// Sector 3 bitcode and are linked after this module is emitted.
				if (ExternalPackageUnits.Contains(unit))
					continue;

				using var resolution = EnterResolutionEnvironment(unit);
				var ns = unit.NamespaceDeclaration?.Name;

				var members = ns != null ? unit.NamespaceDeclaration!.Members : unit.Members;
				foreach (var member in members)
				{
					if (member is FunctionDeclarationSyntax func && func.GenericParameters.Count == 0 && !func.Name.Contains('<'))
					{
						// Interface-parameterized functions are implicit templates (no value representation);
						// their monomorphized instances are emitted separately in Pass E.
						var ifaceTemplateName = GetMangledName(func.Name, ns);
						if (InterfaceFunctionTemplates.ContainsKey(ifaceTemplateName))
							continue;

						// Protocol-parameterized functions are implicit templates too (no value representation);
						// their monomorphized instances are emitted separately in Pass E.
						if (ProtocolFunctionTemplates.ContainsKey(ifaceTemplateName))
							continue;

						// Keep 'main' / 'Main' global and unmangled
						var mangledName = (func.Name == "main" || func.Name == "Main")
							? "main"
							: GetMangledName(func.Name, ns);

						// --- FIX: Generate function bodies using their overloaded mangled names ---
						var paramTypes = func.Parameters.Select(p => ResolveType(p.Type)!).ToList();
						var overloadedMangledName = GetOverloadedMangledName(mangledName, paramTypes);

						if (emittedFunctionNames.Add(overloadedMangledName))
						{
							Add(func, func, overloadedMangledName, unit);
						}
					}
					else if (member is ExposeExternBlockSyntax exportBlock)
					{
						foreach (var exportFunc in exportBlock.Functions)
						{
							if (exportFunc.GenericParameters.Count > 0 || exportFunc.Name.Contains('<'))
								continue;

							var exportIfaceTemplateName = GetMangledName(exportFunc.Name, ns);
							if (InterfaceFunctionTemplates.ContainsKey(exportIfaceTemplateName)
								|| ProtocolFunctionTemplates.ContainsKey(exportIfaceTemplateName))
								continue;

							if (DeclaredFunctionSymbols.TryGetValue(exportFunc, out var symbol)
								&& symbol.IsExported && emittedFunctionNames.Add(symbol.Name))
							{
								Add(exportFunc, exportFunc, symbol.Name, unit);
							}
						}
					}
					else if (member is ExtensionDeclarationSyntax extDecl)
					{
						// Default implementations written on a protocol definition are
						// never emitted standalone (their receiver is abstract); a
						// substituted copy is materialized onto each conforming type.
						if (ResolveType(extDecl.ExtendedTypeName) is ProtocolTypeSymbol)
							continue;

						// Ordinary method bodies belong to their bound declarations, not every
						// concrete candidate currently present in the member's overload bucket.
						foreach (var method in extDecl.Methods)
						{
							var symbol = FindDeclaredExtensionSymbol(method);
							if (symbol is not null && emittedFunctionNames.Add(symbol.Name))
							{
								Add(method, method, symbol.Name, unit, symbol);
							}
						}

						foreach (var (origin, method) in extDecl.Destructors.Select(static declaration => (Origin: (SyntaxNode)declaration, Body: declaration.ToFunctionDeclaration()))
							.Concat(extDecl.Operators.Select(static declaration => (Origin: (SyntaxNode)declaration, Body: declaration.ToFunctionDeclaration()))))
						{
							// Instance and associated overload sets are disjoint, but they can share a source
							// name, so the candidate table is chosen by the declared callable form. Consulting
							// both tables would emit this method's body under a candidate belonging to the
							// other form (and skip the candidate that actually belongs to this one).
							var baseMangledName = GetMangledName($"{extDecl.ExtendedTypeName}.{method.Name}", ns);
							var candidatesByForm = method.IsAssociated
								? AssociatedFunctions
								: OverloadedFunctions;

							if (candidatesByForm.TryGetValue(baseMangledName, out var candidates))
							{
								foreach (var candidate in candidates)
								{
									if (method.IsAssociated != (candidate.CallableKind == CallableKind.Associated))
										continue;

									if (emittedFunctionNames.Add(candidate.Name))
									{
										Add(origin, method, candidate.Name, unit, dependencySymbol: candidate);
									}
								}
							}
						}

						var ctorBaseMangledName = GetMangledName(extDecl.ExtendedTypeName, ns);
						if (OverloadedFunctions.TryGetValue(ctorBaseMangledName, out var ctorCandidates))
						{
							foreach (var candidate in ctorCandidates)
							{
								if (emittedFunctionNames.Add(candidate.Name))
								{
									var ctorDecl = FindEmissionConstructor(extDecl.Constructors, candidate);
									if (ctorDecl is not null)
										Add(ctorDecl, ctorDecl.ToFunctionDeclaration(), candidate.Name, unit, dependencySymbol: candidate);
								}
							}
						}
					}
				}
			}

			var emittedSpecializationSymbols = new HashSet<FunctionSymbol>(ReferenceEqualityComparer.Instance);
			foreach (var instDecl in MonomorphizedFunctionDecls)
			{
				// Pending, Rejected and Invalidated bodies must not be emitted. Explicit
				// specializations and protocol defaults still use their existing validation path.
				var symbol = GetGeneratedFunctionSymbol(instDecl);
				var state = GetMonomorphizationState(symbol);
				if (state is not (MonomorphizationState.Absent or MonomorphizationState.Ready))
					continue;

				if (!emittedSpecializationSymbols.Add(symbol))
					continue;

				var canonicalName = NormalizeGenericName(instDecl.Name);
				var originalUnit = symbol.DeclaringUnit
					?? throw new InvalidOperationException($"Specialization '{canonicalName}' has no declaring unit.");
				if (ExternalPackageUnits.Contains(originalUnit))
					continue;

				if (emittedFunctionNames.Add(canonicalName))
				{
					using var resolution = EnterResolutionEnvironment(originalUnit);
					Add(instDecl, instDecl, instDecl.Name, originalUnit, symbol);
				}
			}

			// Emit monomorphized extension methods and constructors
			foreach (var decl in MonomorphizedExtensionDecls)
			{
				var symbol = GetGeneratedFunctionSymbol(decl);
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

					if (decl is FunctionDeclarationSyntax func)
					{
						Add(decl, func, emitName, originalUnit, symbol);
					}
					else if (decl is ConstructorDeclarationSyntax ctor)
					{
						Add(decl, ctor.ToFunctionDeclaration(), emitName, originalUnit, dependencySymbol: symbol);
					}
				}
			}
			return result.ToImmutable();
		}

		void Add(SyntaxNode origin, FunctionDeclarationSyntax body, string name, CompilationUnitSyntax unit, FunctionSymbol? symbol = null, FunctionSymbol? dependencySymbol = null)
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
		var candidateParameters = candidate.Parameters[0].Type is PointerTypeSymbol
			? [.. candidate.Parameters.Skip(1).Select(p => p.Type.Name)]
			: candidate.Parameters.Select(p => p.Type.Name).ToList();

		foreach (var constructor in constructors)
		{
			if (constructor.Parameters.Count != candidateParameters.Count)
			{
				continue;
			}

			var matches = true;
			for (var i = 0; i < candidateParameters.Count; i++)
			{
				var resolved = ResolveType(constructor.Parameters[i].Type)?.Name;
				if ((resolved ?? constructor.Parameters[i].Type) != candidateParameters[i])
				{
					matches = false;
					break;
				}
			}

			if (matches)
			{
				return constructor;
			}
		}

		return null;
	}

}
