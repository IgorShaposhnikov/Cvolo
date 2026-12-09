using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.Resolution;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Contracts;

/// <summary>
/// Materializes the exact inherited implementation selected by structural conformance.
/// A generated method is not an independent competing protocol witness.
/// </summary>
internal sealed class ProtocolDefaultMaterializer(BindingContext context)
{
	/// <summary>
	/// Resolves a selected member to the concrete callable consumed by body binding.
	/// Defaults are deduplicated by concrete receiver and defining declaration.
	/// </summary>
	internal FunctionSymbol? MaterializeWitness(TypeSymbol subject, ProtocolMemberWitness witness)
	{
		if (witness.Implementation is { } implementation)
			return implementation;

		var declaration = witness.Default!;
		var baseType = subject is PointerTypeSymbol pointer ? pointer.ReferencedType : subject;
		if (baseType is not (StructTypeSymbol or UnionTypeSymbol))
			return null;

		if (context.TryGetProtocolDefaultImplementation(baseType, declaration, out var existing))
			return existing;

		var origin = context.GetProtocolDefaultOrigin(declaration);
		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		try
		{
			context.CurrentUnit = origin.Unit;
			context.CurrentNamespace = origin.Unit.NamespaceDeclaration?.Name;
			return MaterializeDefault(baseType, declaration, origin.Owner);
		}
		finally
		{
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}
	}

	private FunctionSymbol? MaterializeDefault(TypeSymbol baseType, FunctionDeclarationSyntax declaration, string owner)
	{
		// Consume the exact signature selected during conformance. Only the implicit
		// receiver changes; the declaration's explicit parameters are not re-resolved.
		var original = context.FindDeclaredExtensionSymbol(declaration);
		if (original is null || original.Parameters.Count != declaration.Parameters.Count + 1)
			return null;

		var baseMangledName = $"{baseType.Name}.{declaration.Name}";
		var parameters = new List<ParameterSymbol> { new("this", new PointerTypeSymbol(baseType, isMutable: false)) };
		foreach (var parameter in original.Parameters.Skip(1))
		{
			parameters.Add(new ParameterSymbol(parameter.Name, parameter.Type));
		}

		var returnType = original.ReturnType;

		var overloadedName = context.GetOverloadedMangledName(baseMangledName, parameters.Select(parameter => parameter.Type).ToList());
		// Preserve the protocol owner in the linkage. Different contracts can provide
		// the same member signature without having the same implementation.
		overloadedName += "$default$" + owner;
		if (context.Globals.Lookup(overloadedName) is not null)
			return null;

		var symbol = new FunctionSymbol(overloadedName, returnType, parameters)
		{
			Visibility = declaration.Visibility,
			DeclaringUnit = context.CurrentUnit,
			CallableKind = CallableKind.InstanceExtension
		};
		context.Globals.Declare(symbol);

		if (!context.OverloadedFunctions.TryGetValue(baseMangledName, out var candidates))
		{
			candidates = [];
			context.OverloadedFunctions[baseMangledName] = candidates;
		}

		candidates.Add(symbol);
		context.SymbolUnits[overloadedName] = context.CurrentUnit!;
		var generated = new FunctionDeclarationSyntax(
			declaration.Span,
			declaration.ReturnType,
			overloadedName,
			[],
			declaration.Parameters,
			new GenericSyntaxSpecializer(new Dictionary<string, TypeSymbol>()).RewriteBlock(declaration.Body),
			declaration.Attributes,
			declaration.Modifier,
			visibility: declaration.Visibility);
		context.RegisterGeneratedExtension(generated, symbol, baseType);
		context.SetMonomorphizationState(symbol, MonomorphizationState.Pending);
		context.RegisterProtocolDefaultImplementation(baseType, declaration, symbol);
		return symbol;
	}
}
