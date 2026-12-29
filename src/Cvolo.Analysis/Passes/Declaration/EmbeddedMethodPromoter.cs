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
				if (member is not ExtensionDeclarationSyntax extensionDeclaration)
					continue;

				if (context.ResolveType(extensionDeclaration.ExtendedTypeName) is not StructTypeSymbol targetType)
					continue;

				if (!extensionsByType.TryGetValue(targetType.Identity, out var extensions))
				{
					extensions = [];
					extensionsByType[targetType.Identity] = extensions;
				}

				extensions.Add((unit, extensionDeclaration));
			}
		}

		var promotedAny = new HashSet<TypeIdentity>();

		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);
			var members = unit.NamespaceDeclaration is not null ? unit.NamespaceDeclaration.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is not StructDeclarationSyntax outerDeclaration || outerDeclaration.EmbeddedType is null)
					continue;

				var outerName = context.GetMangledName(outerDeclaration.Name, unit.NamespaceDeclaration?.Name);
				if (context.StructTypes.TryGetValue(outerName, out var outerSymbol))
				{
					if (outerSymbol is StructTypeSymbol outerStruct)
					{
						PromoteForStruct(outerStruct, unit, extensionsByType, promotedAny);
					}
				}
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
			if (!extensionsByType.TryGetValue(baseStruct.Identity, out var baseExtensions))
				continue;

			foreach (var (sourceUnit, extensionDeclaration) in baseExtensions)
			{
				var candidateMethods = extensionDeclaration.Methods
					.Concat(extensionDeclaration.Destructors.Select(static destructor => destructor.ToFunctionDeclaration()));

				foreach (var method in candidateMethods)
				{
					if (method.Body is not { } methodBody)
						continue;

					// Resolve the embedded method's explicit parameter types against
					// its declaring unit's context (namespace-sensitive types).
					var mutatesReceiver = method.Receiver == ReceiverContract.Refvar;
					if (!mutatesReceiver && method.Receiver != ReceiverContract.Ref)
					{
						mutatesReceiver = MutatesStructure(methodBody, baseStruct);
					}

					var parameters = new List<ParameterSymbol>
					{
						new("this", new PointerTypeSymbol(outerStruct, isMutable: mutatesReceiver))
					};
					var parameterValid = true;
					TypeSymbol? returnType;

					using (context.EnterResolutionEnvironment(sourceUnit))
					{
						foreach (var param in method.Parameters)
						{
							var paramType = context.ResolveType(param.Type);
							if (paramType is null)
							{
								parameterValid = false;

								break;
							}

							parameters.Add(new ParameterSymbol(param.Name, paramType));
						}

						returnType = parameterValid ? context.ResolveType(method.ReturnType) : null;
					}

					if (!parameterValid || returnType is null)
						continue;

					// Register under the OUTER struct's method key so `w.Method(...)`
					// resolves through the existing dotted-extension machinery.
					// Associated functions are never promoted across embedding per spec §18.
					if (method.IsAssociated)
						continue;

					var baseKey = context.GetMangledName($"{outerStruct.Name}.{method.Name}", outerBaseNamespace);
					var overloadedName = context.GetOverloadedMangledName(
						baseKey,
						parameters
							.Select(parameter => parameter.Type)
							.ToList());

					// The outer struct already declares this signature, so its own method wins.
					if (context.Globals.Lookup(overloadedName) is not null)
						continue;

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

					var copiedBody = new GenericSyntaxCloner().RewriteBlock(methodBody);
					var copiedDeclaration = new FunctionDeclarationSyntax(
						method.Span,
						method.ReturnType,
						overloadedName,
						[],
						method.Parameters,
						copiedBody,
						method.Attributes,
						method.Modifier,
						visibility: method.Visibility);
					context.RegisterGeneratedExtension(copiedDeclaration, newSymbol, outerStruct);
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
		if (node is BinaryExpressionSyntax { Operator: "=" } assignment)
		{
			var baseName = BaseIdentifierName(assignment.Left);
			if (baseName is not null && structure.FindField(baseName) is not null)
				return true;
		}

		foreach (var child in node.GetChildren())
		{
			if (MutatesStructure(child, structure))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Returns the root identifier name of a member-access, borrow, or identifier expression chain.
	/// </summary>
	private static string? BaseIdentifierName(ExpressionSyntax expression)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				return identifier.Name;

			case MemberAccessExpressionSyntax memberAccess:
				return BaseIdentifierName(memberAccess.Expression);

			case BorrowExpressionSyntax borrowExpression:
				return BaseIdentifierName(borrowExpression.Expression);

			default:
				return null;
		}
	}
}
