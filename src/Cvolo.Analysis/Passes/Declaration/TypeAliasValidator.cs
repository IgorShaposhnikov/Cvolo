using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Registers and validates Cvolo type aliases during declaration analysis.
/// </summary>
/// <remarks>
/// Alias names are registered before ordinary type declarations are resolved, then validated after
/// real type symbols have been registered. Resolution and cycle tracking remain owned by
/// <see cref="BindingContext"/>; this service owns declaration-phase alias rules and diagnostics.
/// </remarks>
internal sealed class TypeAliasValidator(BindingContext context)
{
	/// <summary>
	/// Registers a type alias under its namespace-aware name during declaration Pass 0a-pre.
	/// </summary>
	/// <remarks>
	/// Underlying-type validation is intentionally deferred until <see cref="Validate"/>, after raw
	/// struct, union, enum, interface, protocol, and delegate symbols have been registered.
	/// </remarks>
	public void Declare(TypeAliasDeclarationSyntax aliasDeclaration)
	{
		var mangledName = context.GetMangledName(aliasDeclaration.Name, context.CurrentNamespace);
		if (!context.TypeAliases.TryAdd(mangledName, aliasDeclaration))
		{
			var message = $"Duplicate type alias '{aliasDeclaration.Name}'";
			var conflict = context.DescribeProducerConflict(context.SymbolUnits.GetValueOrDefault(mangledName), context.CurrentUnit);
			if (conflict is not null)
			{
				message += $". Declarations from {conflict} cannot be distinguished by current lookup.";
			}

			Report(aliasDeclaration, message, DiagnosticIds.DuplicateTypeAlias);

			return;
		}

		context.SymbolUnits[mangledName] = context.CurrentUnit!;
	}

	/// <summary>
	/// Validates every registered alias after real type names are available during Pass 0a-post.
	/// </summary>
	/// <remarks>
	/// The existing rules reject aliases that shadow real types, unknown or cyclic alias targets,
	/// and aliases used as generic-parameter constraints. Generic aliases are resolved through the
	/// validation-specific BindingContext path so template state is not polluted by type parameters.
	/// </remarks>
	public void Validate(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			ValidateConstraintAliases(members);

			foreach (var member in members)
			{
				if (member is not TypeAliasDeclarationSyntax aliasDeclaration)
					continue;

				var mangledName = context.GetMangledName(aliasDeclaration.Name, context.CurrentNamespace);

				if (ResolvesToRealType(aliasDeclaration.Name, out var existingTypeUnit))
				{
					var message = $"Type alias '{aliasDeclaration.Name}' conflicts with an existing type name.";
					var conflict = context.DescribeProducerConflict(existingTypeUnit, context.CurrentUnit);
					if (conflict is not null)
					{
						message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
					}

					Report(
						aliasDeclaration,
						message,
						DiagnosticIds.TypeAliasConflictsWithAnExistingTypeName);

					continue;
				}

				// Generic aliases are validated using dependent arguments, not invented concrete instances.
				var resolvedAlias = context.ResolveAliasForValidation(mangledName, aliasDeclaration);
				if (resolvedAlias is not null)
					continue;

				if (context.ReportedAliasCycles.Contains(mangledName))
					continue;

				var unresolvedMessage = $"Cannot resolve type alias '{aliasDeclaration.Name}'. Referenced type does not exist.";
				Report(aliasDeclaration, unresolvedMessage, DiagnosticIds.UnknownTypeAlias);
			}
		}
	}

	/// <summary>
	/// Reports aliases used in generic-parameter constraints, which are forbidden by CVL1202.
	/// </summary>
	private void ValidateConstraintAliases(IReadOnlyList<SyntaxNode> members)
	{
		// Structs, unions, and extensions all retain generic-parameter constraints after the
		// generic-constraint parity rework, so alias bounds are rejected uniformly across them.
		foreach (var member in members)
		{
			IReadOnlyDictionary<string, List<string>>? constraints = member switch
			{
				StructDeclarationSyntax structDeclaration => structDeclaration.GenericParameterConstraints,
				UnionDeclarationSyntax unionDeclaration => unionDeclaration.GenericParameterConstraints,
				ExtensionDeclarationSyntax extensionDeclaration => extensionDeclaration.GenericParameterConstraints,
				_ => null,
			};

			if (constraints is null)
				continue;

			foreach (var constraint in constraints.Values.SelectMany(constraintNames => constraintNames))
			{
				if (!context.IsAliasReference(constraint))
					continue;

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Type alias '{constraint}' cannot be used as a generic parameter constraint.";
				context.Diagnostics.Report(
					currentFileContext,
					member.Span,
					message,
					DiagnosticIds.AliasAsConstraint);
			}
		}
	}

	/// <summary>
	/// Returns whether a primitive or registered real type already claims the alias's source name,
	/// retaining the competing declaration unit when one exists so producer collisions can be named.
	/// </summary>
	private bool ResolvesToRealType(string name, out CompilationUnitSyntax? existingUnit)
	{
		existingUnit = null;

		if (TypeSymbol.FromName(name) is not null)
			return true;

		var currentUnit = context.CurrentUnit;

		if (context.CurrentNamespace is not null)
		{
			var localMangled = context.GetMangledName(name, context.CurrentNamespace);
			if (IsRegisteredTypeName(localMangled))
			{
				existingUnit = context.SymbolUnits.GetValueOrDefault(localMangled);

				return true;
			}
		}

		if (IsRegisteredTypeName(name))
		{
			existingUnit = context.SymbolUnits.GetValueOrDefault(name);

			return true;
		}

		if (currentUnit is null)
			return false;

		foreach (var namespaceName in context.GetActiveUsings(currentUnit))
		{
			var importedMangled = context.GetMangledName(name, namespaceName);
			if (IsRegisteredTypeName(importedMangled))
			{
				existingUnit = context.SymbolUnits.GetValueOrDefault(importedMangled);

				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Returns whether a fully resolved name belongs to a non-alias semantic type registry.
	/// </summary>
	private bool IsRegisteredTypeName(string name)
	{
		if (context.StructTypes.ContainsKey(name))
			return true;

		if (context.UnionTypes.ContainsKey(name))
			return true;

		if (context.EnumTypes.ContainsKey(name))
			return true;

		if (context.InterfaceTypes.ContainsKey(name))
			return true;

		if (context.ProtocolTypes.ContainsKey(name))
			return true;

		return context.DelegateTypes.ContainsKey(name);
	}

	/// <summary>
	/// Reports an alias diagnostic with its stable diagnostic identifier.
	/// </summary>
	private void Report(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);
	}
}
