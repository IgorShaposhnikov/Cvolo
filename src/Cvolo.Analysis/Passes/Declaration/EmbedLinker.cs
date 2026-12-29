using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Resolves and flattens declaration-time struct embedding after raw type symbols exist.
/// </summary>
/// <remarks>
/// Embedded fields are prepended recursively so layout, field lookup, literals, and byte-size
/// calculations observe the same flattened field sequence. This service deliberately owns only
/// Pass 0c layout linking; promoted extension methods remain in the later function-registration phase.
/// </remarks>
internal sealed class EmbedLinker(BindingContext context)
{
	/// <summary>
	/// Links all <c>struct T embed Base</c> clauses, reporting invalid generic, unknown, cyclic,
	/// and field-conflict cases while preserving the original struct when linking fails.
	/// </summary>
	/// <param name="units">
	/// Compilation units whose raw struct symbols were already registered.
	/// </param>
	public void Link(IEnumerable<CompilationUnitSyntax> units)
	{
		var structDeclarations = new Dictionary<string, (CompilationUnitSyntax Unit, StructDeclarationSyntax Declaration)>();

		foreach (var unit in units)
		{
			var members = unit.NamespaceDeclaration is not null ? unit.NamespaceDeclaration.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is StructDeclarationSyntax structDeclaration)
				{
					var mangledName = context.GetMangledName(structDeclaration.Name, unit.NamespaceDeclaration?.Name);
					structDeclarations[mangledName] = (unit, structDeclaration);
				}
			}
		}

		var flattened = new Dictionary<string, List<StructFieldSymbol>>();

		foreach (var (mangledName, structEntry) in structDeclarations)
		{
			if (structEntry.Declaration.EmbeddedType is null)
				continue;

			FlattenStructFields(
				mangledName,
				structEntry.Unit,
				structEntry.Declaration,
				structDeclarations,
				flattened,
				new HashSet<string>());
		}
	}

	/// <summary>
	/// Recursively materializes the flattened field list for one struct and completes its published
	/// symbol with the resolved base struct.
	/// </summary>
	private List<StructFieldSymbol> FlattenStructFields(
		string mangledName,
		CompilationUnitSyntax unit,
		StructDeclarationSyntax declaration,
		Dictionary<string, (CompilationUnitSyntax Unit, StructDeclarationSyntax Declaration)> structDeclarations,
		Dictionary<string, List<StructFieldSymbol>> flattened,
		HashSet<string> stack)
	{
		if (flattened.TryGetValue(mangledName, out var cached))
			return cached;

		using var resolution = context.EnterResolutionEnvironment(unit);
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		var ownFields = context.StructTypes[mangledName].Fields.ToList();

		if (declaration.EmbeddedType is null)
		{
			flattened[mangledName] = ownFields;

			return ownFields;
		}

		if (context.GenericStructTemplates.ContainsKey(mangledName))
		{
			var message = $"Cannot use embed in generic struct template '{declaration.Name}'.";
			context.Diagnostics.Report(
				currentFileContext,
				declaration.Span,
				message,
				DiagnosticIds.CannotUseEmbedInGenericStructTemplate);
			flattened[mangledName] = ownFields;

			return ownFields;
		}

		var embeddedName = declaration.EmbeddedType;
		var baseType = context.ResolveType(embeddedName) as StructTypeSymbol;
		if (baseType is null || !structDeclarations.ContainsKey(baseType.Name))
		{
			var message = $"Unknown struct '{embeddedName}' in embed clause of struct '{declaration.Name}'.";
			context.Diagnostics.Report(
				currentFileContext,
				declaration.Span,
				message,
				DiagnosticIds.UnknownStructInEmbedClauseOfStruct);
			flattened[mangledName] = ownFields;

			return ownFields;
		}

		if (context.GenericStructTemplates.ContainsKey(baseType.Name))
		{
			var message = $"Cannot embed generic struct template '{embeddedName}' in struct '{declaration.Name}'.";
			context.Diagnostics.Report(
				currentFileContext,
				declaration.Span,
				message,
				DiagnosticIds.CannotEmbedGenericStructTemplateInStruct);
			flattened[mangledName] = ownFields;

			return ownFields;
		}

		if (!stack.Add(baseType.Name))
		{
			var message = $"Circular embed clause involving struct '{declaration.Name}'.";
			context.Diagnostics.Report(
				currentFileContext,
				declaration.Span,
				message,
				DiagnosticIds.CircularEmbedClauseInvolvingStruct);
			flattened[mangledName] = ownFields;

			return ownFields;
		}

		var (baseUnit, baseDeclaration) = structDeclarations[baseType.Name];
		var baseFields = FlattenStructFields(
			baseType.Name,
			baseUnit,
			baseDeclaration,
			structDeclarations,
			flattened,
			stack);
		stack.Remove(baseType.Name);

		// <summary>
		// Reports whether an embedded base field shares the given name.
		// </summary>
		bool HasEmbeddedFieldNamed(string fieldName)
		{
			return baseFields.Any(baseField => baseField.Name == fieldName);
		}

		var conflict = ownFields.FirstOrDefault(ownField => HasEmbeddedFieldNamed(ownField.Name));
		if (conflict is not null)
		{
			var message = $"Field '{conflict.Name}' of struct '{declaration.Name}' conflicts with embedded field from '{embeddedName}'.";
			context.Diagnostics.Report(
				currentFileContext,
				declaration.Span,
				message,
				DiagnosticIds.FieldOfStructConflictsWithEmbeddedFieldFrom);
			flattened[mangledName] = ownFields;

			return ownFields;
		}

		var combined = new List<StructFieldSymbol>(baseFields.Count + ownFields.Count);
		combined.AddRange(baseFields);
		combined.AddRange(ownFields);

		context.StructTypes[mangledName].CompleteEmbedding(baseType, combined);
		flattened[mangledName] = combined;

		return combined;
	}
}
