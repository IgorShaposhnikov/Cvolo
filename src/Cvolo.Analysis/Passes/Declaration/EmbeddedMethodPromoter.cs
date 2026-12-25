using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Promotes extension methods from embedded struct types onto the outer struct during
/// declaration binding, preserving the existing flat-prefix layout and method-resolution rules.
/// </summary>
internal sealed class EmbeddedMethodPromoter(BindingContext context)
{
	/// <summary>
	/// Registers copies of embedded-type extension methods for every struct that embeds them.
	/// Outer declarations win on signature collisions, and nominal interface conformance remains
	/// non-transitive because this step only populates ordinary function/extension lookup tables.
	/// </summary>
	public void Promote(IEnumerable<CompilationUnitSyntax> units)
	{
		var extensionsByType = new Dictionary<TypeIdentity, List<(CompilationUnitSyntax Unit, ExtensionDeclarationSyntax Decl)>>();
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);
			var members = unit.NamespaceDeclaration is not null ? unit.NamespaceDeclaration.Members : unit.Members;
			foreach (var member in members)
			{
				if (member is not ExtensionDeclarationSyntax extDecl)
					continue;
				if (context.ResolveType(extDecl.ExtendedTypeName) is not StructTypeSymbol targetType)
					continue;

				if (!extensionsByType.TryGetValue(targetType.Identity, out var list))
				{
					list = [];
					extensionsByType[targetType.Identity] = list;
				}

				list.Add((unit, extDecl));
			}
		}

		var promotedAny = new HashSet<TypeIdentity>();
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);
			var members = unit.NamespaceDeclaration is not null ? unit.NamespaceDeclaration.Members : unit.Members;
			foreach (var member in members)
			{
				if (member is not StructDeclarationSyntax outerDecl || outerDecl.EmbeddedType is null)
					continue;

				var outerName = context.GetMangledName(outerDecl.Name, unit.NamespaceDeclaration?.Name);
				if (context.StructTypes.TryGetValue(outerName, out var outerSym) && outerSym is StructTypeSymbol outerStruct)
					PromoteForStruct(outerStruct, unit, extensionsByType, promotedAny);
			}
		}
	}

	/// <summary>
	/// Walks one outer struct's embedded-type chain and registers each inherited extension
	/// signature against the outer receiver while retaining the source declaration for body reuse.
	/// </summary>
	private void PromoteForStruct(
		StructTypeSymbol outerStruct,
		CompilationUnitSyntax outerUnit,
		Dictionary<TypeIdentity, List<(CompilationUnitSyntax Unit, ExtensionDeclarationSyntax Decl)>> extensionsByType,
		HashSet<TypeIdentity> promotedAny)
	{
		var chain = new List<StructTypeSymbol>();
		var cursor = outerStruct.EmbeddedType;
		while (cursor is not null)
		{
			chain.Add(cursor);
			cursor = cursor.EmbeddedType;
		}

		if (chain.Count == 0)
			return;

		if (!promotedAny.Add(outerStruct.Identity))
			return;

		using var outerResolution = context.EnterResolutionEnvironment(outerUnit);

		var outerBaseNamespace = outerUnit.NamespaceDeclaration?.Name;

		foreach (var baseStruct in chain)
		{
			if (!extensionsByType.TryGetValue(baseStruct.Identity, out var extList))
				continue;

			foreach (var (sourceUnit, extDecl) in extList)
			{
				foreach (var method in extDecl.Methods.Concat(extDecl.Destructors.Select(static d => d.ToFunctionDeclaration())))
				{
					// Resolve the embedded method's explicit parameter types against
					// its declaring unit's context (namespace-sensitive types).
					var mutatesReceiver = method.Receiver == ReceiverContract.Refvar
						|| method.Receiver != ReceiverContract.Ref && MutatesStructure(method.Body, baseStruct);
					var parameters = new List<ParameterSymbol>
					{
						new("this", new PointerTypeSymbol(outerStruct, isMutable: mutatesReceiver))
					};
					var paramOk = true;
					TypeSymbol? returnType;
					using (context.EnterResolutionEnvironment(sourceUnit))
					{
						foreach (var param in method.Parameters)
						{
							var paramType = context.ResolveType(param.Type);
							if (paramType is null)
							{
								paramOk = false;
								break;
							}

							parameters.Add(new ParameterSymbol(param.Name, paramType));
						}

						returnType = paramOk ? context.ResolveType(method.ReturnType) : null;
					}

					if (!paramOk || returnType is null)
						continue;

					// Register under the OUTER struct's method key so `w.Method(...)`
					// resolves through the existing dotted-extension machinery.
					if (method.IsAssociated)
						continue; // associated functions are never promoted across embedding per spec §18

					var baseKey = context.GetMangledName($"{outerStruct.Name}.{method.Name}", outerBaseNamespace);
					var overloadedName = context.GetOverloadedMangledName(baseKey, parameters.Select(p => p.Type).ToList());

					if (context.Globals.Lookup(overloadedName) is not null)
						continue; // outer already declares this signature — own method wins

					var newSymbol = new FunctionSymbol(overloadedName, returnType, parameters)
					{
						Visibility = method.Visibility,
						DeclaringUnit = sourceUnit,
						CallableKind = CallableKind.InstanceExtension
					};
					context.Globals.Declare(newSymbol);

					if (!context.OverloadedFunctions.TryGetValue(baseKey, out var candidates))
					{
						candidates = [];
						context.OverloadedFunctions[baseKey] = candidates;
					}

					candidates.Add(newSymbol);

					context.SymbolUnits[overloadedName] = outerUnit;

					var copiedBody = new GenericSyntaxCloner().RewriteBlock(method.Body);
					var copiedDecl = new FunctionDeclarationSyntax(method.Span, method.ReturnType, overloadedName, [], method.Parameters, copiedBody, method.Attributes, method.Modifier, visibility: method.Visibility);
					context.RegisterGeneratedExtension(copiedDecl, newSymbol, outerStruct);
				}
			}
		}
	}

	/// <summary>
	/// Mirrors the extension receiver mutability inferred by body validation
	/// so a promoted method exists with its final receiver contract before
	/// any caller selection captures it.
	/// </summary>
	private static bool MutatesStructure(SyntaxNode node, StructTypeSymbol structure)
	{
		if (node is BinaryExpressionSyntax { Operator: "=" } assignment
			&& BaseIdentifierName(assignment.Left) is { } baseName
			&& structure.FindField(baseName) is not null)
			return true;

		foreach (var child in node.GetChildren())
		{
			if (MutatesStructure(child, structure))
				return true;
		}

		return false;
	}

	private static string? BaseIdentifierName(ExpressionSyntax expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => identifier.Name,
			MemberAccessExpressionSyntax member => BaseIdentifierName(member.Expression),
			BorrowExpressionSyntax borrow => BaseIdentifierName(borrow.Expression),
			_ => null
		};
	}
}
