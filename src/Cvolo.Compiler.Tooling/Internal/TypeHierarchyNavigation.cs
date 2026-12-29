using Cvolo.Analysis;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Answers the declared contract hierarchy for <c>textDocument/prepareTypeHierarchy</c> and the
/// <c>typeHierarchy/supertypes|subtypes</c> follow-ups. Only the <c>:</c> base clauses of interface
/// and protocol declarations are edges; a concrete type that structurally satisfies a protocol is
/// deliberately absent, because that relation belongs to Implementation, not Hierarchy (Ã‚Â§13, Ã‚Â§15).
/// </summary>
internal static class TypeHierarchyNavigation
{
	/// <summary>
	/// Resolves the hierarchy item for the declaration at a document position.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing navigation data.
	/// </param>
	/// <param name="document">
	/// The document containing the requested position.
	/// </param>
	/// <param name="position">
	/// The source position whose declaration is resolved.
	/// </param>
	/// <returns>
	/// The hierarchy item for an interface or protocol declaration, or <see langword="null"/> when
	/// the position is not on one.
	/// </returns>
	internal static ToolingHierarchyItem? At(ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(document);

		var navigation = snapshot.GetNavigationIndex();
		SymbolLookupResult? resolved = navigation.Lookup(document.Id, position);
		if (resolved is null)
		{
			return null;
		}

		ToolingSymbolKind? kind = KindOf(navigation.Declaration(resolved.SymbolId));

		return kind is null ? null : Item(navigation, resolved.SymbolId, resolved.Name, kind.Value);
	}

	/// <summary>
	/// Resolves the hierarchy item for an interface or protocol named within an anchor document.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing navigation data.
	/// </param>
	/// <param name="anchor">
	/// The document establishing the type lookup scope.
	/// </param>
	/// <param name="name">
	/// The type name to resolve.
	/// </param>
	/// <returns>
	/// The hierarchy item for the named declaration, or <see langword="null"/> when it is not found.
	/// </returns>
	internal static ToolingHierarchyItem? ByName(ProjectSnapshot snapshot, DocumentSnapshot anchor, string name)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(anchor);

		if (string.IsNullOrWhiteSpace(name))
		{
			return null;
		}

		var navigation = snapshot.GetNavigationIndex();
		string leaf = TypeLayoutView.LeafType(name);
		if (leaf.Length == 0)
		{
			return null;
		}

		SymbolId? symbol = navigation.FindTypeSymbol(leaf, anchor.Id);
		if (symbol is null)
		{
			return null;
		}

		ToolingSymbolKind? kind = KindOf(navigation.Declaration(symbol.Value));

		return kind is null ? null : Item(navigation, symbol.Value, leaf, kind.Value);
	}

	/// <summary>
	/// Resolves the directly declared base interfaces and protocols of one hierarchy symbol.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing navigation and semantic data.
	/// </param>
	/// <param name="symbol">
	/// The interface or protocol symbol whose supertypes are requested.
	/// </param>
	/// <returns>
	/// The distinct resolved supertype items in declaration order.
	/// </returns>
	internal static IReadOnlyList<ToolingHierarchyItem> Supertypes(ProjectSnapshot snapshot, SymbolId symbol)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		var navigation = snapshot.GetNavigationIndex();
		SyntaxNode? declaration = navigation.Declaration(symbol);
		if (KindOf(declaration) is null)
		{
			return [];
		}

		AnalyzedProject analysis = snapshot.GetAnalysis();
		BindingContext? context = analysis.BinderContext;
		CompilationUnitSyntax? unit = FindUnit(analysis, declaration!);
		if (context is null || unit is null)
		{
			return [];
		}

		var items = new List<ToolingHierarchyItem>();

		foreach (string baseName in BasesOf(declaration!))
		{
			(string Name, ToolingSymbolKind Kind)? contract = ResolveContract(context, unit, baseName);

			if (contract is null)
			{
				continue;
			}

			SymbolId? baseSymbol = navigation.FindTypeSymbol(contract.Value.Name, null);
			if (baseSymbol is null)
			{
				continue;
			}

			ToolingHierarchyItem? item = Item(navigation, baseSymbol.Value, contract.Value.Name, contract.Value.Kind);
			if (item is not null && !Contains(items, item))
			{
				items.Add(item);
			}
		}

		return items;
	}

	/// <summary>
	/// Resolves the directly declared interface and protocol subtypes of one hierarchy symbol.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing navigation and semantic data.
	/// </param>
	/// <param name="symbol">
	/// The interface or protocol symbol whose subtypes are requested.
	/// </param>
	/// <returns>
	/// The distinct resolved subtype items in document traversal order.
	/// </returns>
	internal static IReadOnlyList<ToolingHierarchyItem> Subtypes(ProjectSnapshot snapshot, SymbolId symbol)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		var navigation = snapshot.GetNavigationIndex();
		SyntaxNode? target = navigation.Declaration(symbol);
		string? targetName = KindOf(target) is null ? null : DeclaredName(target!);
		if (targetName is null)
		{
			return [];
		}

		AnalyzedProject analysis = snapshot.GetAnalysis();
		BindingContext? context = analysis.BinderContext;
		if (context is null)
		{
			return [];
		}

		var items = new List<ToolingHierarchyItem>();

		foreach ((DocumentId documentId, CompilationUnitSyntax? unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			foreach (SyntaxNode declaration in Descendants(unit))
			{
				if (KindOf(declaration) is not { } childKind || !BasesOf(declaration).Any())
				{
					continue;
				}

				foreach (string baseName in BasesOf(declaration))
				{
					(string Name, ToolingSymbolKind Kind)? baseContract = ResolveContract(context, unit, baseName);

					if (baseContract is null || !string.Equals(baseContract.Value.Name, targetName, StringComparison.Ordinal))
					{
						continue;
					}

					string childName = DeclaredName(declaration) ?? baseContract.Value.Name;
					if (navigation.FindTypeSymbol(childName, documentId) is not { } childSymbol)
					{
						continue;
					}

					ToolingHierarchyItem? item = Item(navigation, childSymbol, childName, childKind);
					if (item is not null && !Contains(items, item))
					{
						items.Add(item);
					}

					break;
				}
			}
		}

		return items;
	}

	/// <summary>
	/// Builds a hierarchy item from the first definition of a symbol.
	/// </summary>
	/// <param name="navigation">
	/// The navigation index providing symbol definitions.
	/// </param>
	/// <param name="symbol">
	/// The symbol represented by the item.
	/// </param>
	/// <param name="name">
	/// The display name for the item.
	/// </param>
	/// <param name="kind">
	/// The symbol kind reported by the item.
	/// </param>
	/// <returns>
	/// The hierarchy item, or <see langword="null"/> when the symbol has no definition.
	/// </returns>
	private static ToolingHierarchyItem? Item(NavigationIndex navigation, SymbolId symbol, string name, ToolingSymbolKind kind)
	{
		IReadOnlyList<SymbolDefinition> definitions = navigation.Definitions(symbol);

		return definitions.Count == 0 ? null : new ToolingHierarchyItem(symbol, kind, name, definitions[0]);
	}

	/// <summary>
	/// Checks whether an item with the same definition location is already present in a list.
	/// </summary>
	/// <param name="items">
	/// The accumulated hierarchy items.
	/// </param>
	/// <param name="item">
	/// The candidate item to check.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an equivalent item is already present; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool Contains(IReadOnlyList<ToolingHierarchyItem> items, ToolingHierarchyItem item)
	{
		foreach (ToolingHierarchyItem existing in items)
		{
			if (existing.Definition.DocumentId == item.Definition.DocumentId
				&& existing.Definition.SelectionSpan.Start == item.Definition.SelectionSpan.Start)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Gets the declared name of an interface or protocol declaration.
	/// </summary>
	/// <param name="declaration">
	/// The syntax declaration to inspect.
	/// </param>
	/// <returns>
	/// The declared type name, or <see langword="null"/> for other declaration kinds.
	/// </returns>
	private static string? DeclaredName(SyntaxNode declaration)
	{
		return declaration switch
		{
			InterfaceDeclarationSyntax iface => iface.Name,
			ProtocolDeclarationSyntax protocol => protocol.Name,
			_ => null,
		};
	}

	/// <summary>
	/// Classifies an interface or protocol declaration for hierarchy participation.
	/// </summary>
	/// <param name="declaration">
	/// The syntax declaration to classify.
	/// </param>
	/// <returns>
	/// The hierarchy symbol kind, or <see langword="null"/> for other declaration kinds.
	/// </returns>
	private static ToolingSymbolKind? KindOf(SyntaxNode? declaration)
	{
		return declaration switch
		{
			InterfaceDeclarationSyntax => ToolingSymbolKind.Interface,
			ProtocolDeclarationSyntax => ToolingSymbolKind.Protocol,
			_ => null,
		};
	}

	/// <summary>
	/// Lists the declared base contracts of an interface or protocol declaration.
	/// </summary>
	/// <param name="declaration">
	/// The syntax declaration to inspect.
	/// </param>
	/// <returns>
	/// The declared base contract names, or an empty list for other declaration kinds.
	/// </returns>
	private static IReadOnlyList<string> BasesOf(SyntaxNode declaration)
	{
		return declaration switch
		{
			InterfaceDeclarationSyntax iface => iface.Bases,
			ProtocolDeclarationSyntax protocol => protocol.Bases,
			_ => [],
		};
	}

	/// <summary>
	/// Resolves one base contract name inside the compilation unit that declares the hierarchy item.
	/// </summary>
	/// <param name="context">
	/// The binder context used to resolve the base name.
	/// </param>
	/// <param name="unit">
	/// The compilation unit providing the type resolution environment.
	/// </param>
	/// <param name="baseName">
	/// The declared base contract name.
	/// </param>
	/// <returns>
	/// The resolved contract name and hierarchy kind, or <see langword="null"/> when it does not
	/// resolve to an interface or protocol.
	/// </returns>
	private static (string Name, ToolingSymbolKind Kind)? ResolveContract(
		BindingContext context,
		CompilationUnitSyntax unit,
		string baseName)
	{
		TypeSymbol? type = UnderUnit(context, unit, () => context.ResolveType(context.NormalizeGenericName(baseName)));

		return type switch
		{
			InterfaceTypeSymbol => (TypeLayoutView.LeafType(type.Name), ToolingSymbolKind.Interface),
			ProtocolTypeSymbol => (TypeLayoutView.LeafType(type.Name), ToolingSymbolKind.Protocol),
			_ => null,
		};
	}

	/// <summary>
	/// Finds the compilation unit that contains a hierarchy declaration.
	/// </summary>
	/// <param name="analysis">
	/// The analyzed project whose units are searched.
	/// </param>
	/// <param name="declaration">
	/// The declaration to locate.
	/// </param>
	/// <returns>
	/// The containing compilation unit, or <see langword="null"/> when none contains it.
	/// </returns>
	private static CompilationUnitSyntax? FindUnit(AnalyzedProject analysis, SyntaxNode declaration)
	{
		foreach ((_, CompilationUnitSyntax? unit) in analysis.UnitsByDocument)
		{
			if (unit is not null && Contains(unit, declaration))
			{
				return unit;
			}
		}

		return null;
	}

	/// <summary>
	/// Checks whether a syntax root contains a specific node by reference identity.
	/// </summary>
	/// <param name="root">
	/// The root node whose subtree is searched.
	/// </param>
	/// <param name="node">
	/// The node to find.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the node is the root or one of its descendants; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool Contains(SyntaxNode root, SyntaxNode node)
	{
		if (ReferenceEquals(root, node))
		{
			return true;
		}

		foreach (SyntaxNode child in Descendants(root))
		{
			if (ReferenceEquals(child, node))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Enumerates the descendants of a syntax node in parent-first order.
	/// </summary>
	/// <param name="node">
	/// The node whose descendants are enumerated.
	/// </param>
	/// <returns>
	/// The descendant nodes in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		foreach (SyntaxNode child in node.GetChildren())
		{
			yield return child;

			foreach (SyntaxNode nested in Descendants(child))
			{
				yield return nested;
			}
		}
	}

	/// <summary>
	/// Runs a resolution action inside the type environment of one compilation unit.
	/// </summary>
	/// <param name="context">
	/// The binder context entering the unit environment.
	/// </param>
	/// <param name="unit">
	/// The compilation unit whose environment is entered.
	/// </param>
	/// <param name="action">
	/// The resolution action executed inside that environment.
	/// </param>
	/// <returns>
	/// The value returned by <paramref name="action"/>.
	/// </returns>
	private static T UnderUnit<T>(BindingContext context, CompilationUnitSyntax unit, Func<T> action)
	{
		using var resolution = context.EnterResolutionEnvironment(unit);

		return action();
	}
}
