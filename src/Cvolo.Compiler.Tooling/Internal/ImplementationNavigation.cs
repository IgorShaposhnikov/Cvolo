using Cvolo.Analysis;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// The concrete places that satisfy a contract. An interface is implemented nominally: only an
/// <c>extension X : I</c> conforms. A protocol is conformed to structurally: any concrete type
/// whose members satisfy the contract does, wherever the declaring block happens to live. The
/// structural half is answered by the compiler's own <see cref="ContractService"/> rather than by
/// matching member names here, so the editor and the compiler agree on what conforms.
/// </summary>
internal static class ImplementationNavigation
{
	/// <summary>
	/// Resolves every concrete implementation or conformance of a contract symbol.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing navigation and semantic analysis data.
	/// </param>
	/// <param name="symbol">
	/// The interface, protocol, or contract member symbol to resolve.
	/// </param>
	/// <returns>
	/// The concrete implementation locations, or an empty list when the symbol is unsupported.
	/// </returns>
	internal static IReadOnlyList<ToolingImplementation> GetImplementations(ProjectSnapshot snapshot, SymbolId symbol)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		var navigation = snapshot.GetNavigationIndex();
		if (!navigation.Owns(symbol))
		{
			return [];
		}

		var declaration = navigation.Declaration(symbol);
		var definitions = navigation.Definitions(symbol);
		if (declaration is null || definitions.Count == 0)
		{
			return [];
		}

		var context = snapshot.GetAnalysis().BinderContext;
		if (context is null)
		{
			return [];
		}

		return declaration switch
		{
			InterfaceDeclarationSyntax iface => NominalConformers(snapshot, navigation, context, iface.Name),
			ProtocolDeclarationSyntax protocol => StructuralConformers(snapshot, navigation, context, protocol.Name),
			InterfaceMethodDeclarationSyntax member => InterfaceMemberImplementations(snapshot, navigation, context, member),
			ProtocolMethodDeclarationSyntax member => ProtocolMemberImplementations(snapshot, navigation, context, member),
			_ => [],
		};
	}

	/// <summary>
	/// The extension blocks that name a conforming type. A type may inherit an interface through a
	/// base interface, so the test is the compiler's conformance set, not the literal <c>: I</c>.
	/// </summary>
	private static IReadOnlyList<ToolingImplementation> NominalConformers(
		ProjectSnapshot snapshot,
		NavigationIndex navigation,
		BindingContext context,
		string interfaceName)
	{
		var analysis = snapshot.GetAnalysis();
		var results = new List<ToolingImplementation>();
		var seen = new HashSet<(DocumentId, int)>();

		if (ResolveInterface(context, analysis, interfaceName) is not { } interfaceSymbol)
		{
			return [];
		}

		foreach (var (documentId, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			UnderUnit(context, unit, () => CollectNominalConformers(context, interfaceSymbol, documentId, unit, results, seen));
		}

		return results;
	}

	/// <summary>
	/// Collects the conforming extension blocks of one compilation unit inside its resolution
	/// environment so nominal conformance filtering stays separate from unit traversal.
	/// </summary>
	/// <param name="context">
	/// The binder context used to resolve and check extension types.
	/// </param>
	/// <param name="interfaceSymbol">
	/// The interface symbol whose conformance set is checked.
	/// </param>
	/// <param name="documentId">
	/// The document identifier owning the unit.
	/// </param>
	/// <param name="unit">
	/// The compilation unit whose extensions are inspected.
	/// </param>
	/// <param name="results">
	/// The implementation accumulator.
	/// </param>
	/// <param name="seen">
	/// The set of implementation starts already recorded.
	/// </param>
	private static void CollectNominalConformers(
		BindingContext context,
		InterfaceTypeSymbol interfaceSymbol,
		DocumentId documentId,
		CompilationUnitSyntax unit,
		List<ToolingImplementation> results,
		HashSet<(DocumentId, int)> seen)
	{
		foreach (var extension in Descendants(unit).OfType<ExtensionDeclarationSyntax>())
		{
			if (string.IsNullOrEmpty(extension.ConformsTo))
			{
				continue;
			}

			var concrete = context.ResolveType(context.NormalizeGenericName(extension.ExtendedTypeName));
			if (concrete is null)
			{
				continue;
			}

			if (!context.HasInterfaceConformance(concrete, interfaceSymbol))
			{
				continue;
			}

			var isNewConformer = seen.Add((documentId, extension.NameSpan.Start));
			if (isNewConformer)
			{
				results.Add(new ToolingImplementation(
					ToolingImplementationKind.Implements,
					new SymbolDefinition(
						documentId,
						new TextSpan(extension.Span.Start, extension.Span.Length),
						new TextSpan(extension.NameSpan.Start, extension.NameSpan.Length)),
					extension.ExtendedTypeName));
			}
		}
	}

	/// <summary>
	/// Resolves the concrete extension methods that implement one interface member.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis data.
	/// </param>
	/// <param name="navigation">
	/// The navigation index associated with the snapshot.
	/// </param>
	/// <param name="context">
	/// The binder context used to resolve the owning interface and conforming types.
	/// </param>
	/// <param name="member">
	/// The interface member declaration whose implementations are requested.
	/// </param>
	/// <returns>
	/// The matching extension method implementations.
	/// </returns>
	private static IReadOnlyList<ToolingImplementation> InterfaceMemberImplementations(
		ProjectSnapshot snapshot,
		NavigationIndex navigation,
		BindingContext context,
		InterfaceMethodDeclarationSyntax member)
	{
		var analysis = snapshot.GetAnalysis();
		if (FindOwningInterface(analysis, member) is not var (documentId, unit, iface))
		{
			return [];
		}

		var results = new List<ToolingImplementation>();
		var seen = new HashSet<(DocumentId, int)>();

		if (ResolveInterface(context, analysis, iface.Name) is not { } interfaceSymbol)
		{
			return [];
		}

		foreach (var extension in ConformingExtensions(context, analysis, interfaceSymbol))
		{
			foreach (var method in extension.Extension.Methods)
			{
				if (!Implements(method, member))
				{
					continue;
				}

				var isNewImplementation = seen.Add((extension.DocumentId, method.NameSpan.Start));
				if (isNewImplementation)
				{
					results.Add(new ToolingImplementation(
						ToolingImplementationKind.Implements,
						new SymbolDefinition(
							extension.DocumentId,
							new TextSpan(method.Span.Start, method.Span.Length),
							new TextSpan(method.NameSpan.Start, method.NameSpan.Length)),
						$"{extension.Extension.ExtendedTypeName}.{method.Name}"));
				}
			}
		}

		return results;
	}

	/// <summary>
	/// Resolves the concrete types that structurally conform to one protocol.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing navigation and analysis data.
	/// </param>
	/// <param name="navigation">
	/// The navigation index used to locate each concrete declaration.
	/// </param>
	/// <param name="context">
	/// The binder context providing the protocol and concrete types.
	/// </param>
	/// <param name="protocolName">
	/// The protocol name whose conformers are requested.
	/// </param>
	/// <returns>
	/// The distinct conforming concrete type declarations.
	/// </returns>
	private static IReadOnlyList<ToolingImplementation> StructuralConformers(
		ProjectSnapshot snapshot,
		NavigationIndex navigation,
		BindingContext context,
		string protocolName)
	{
		var analysis = snapshot.GetAnalysis();
		var contracts = new ContractService(context);
		var results = new List<ToolingImplementation>();
		var seen = new HashSet<(DocumentId, int)>();

		if (ResolveProtocol(context, analysis, protocolName) is not { } protocolSymbol)
		{
			return [];
		}

		foreach (var type in ConcreteTypes(context))
		{
			if (!ConformsAnywhere(context, analysis, contracts, type, protocolSymbol))
			{
				continue;
			}

			var definition = DeclarationOf(navigation, type);
			if (definition is null)
			{
				continue;
			}

			var isNewConformer = seen.Add((definition.DocumentId, definition.SelectionSpan.Start));
			if (isNewConformer)
			{
				results.Add(new ToolingImplementation(
					ToolingImplementationKind.ConformsTo,
					definition,
					TypeLayoutView.LeafType(type.Name)));
			}
		}

		return results;
	}

	/// <summary>
	/// Resolves the concrete extension methods that satisfy one protocol member.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis data.
	/// </param>
	/// <param name="navigation">
	/// The navigation index associated with the snapshot.
	/// </param>
	/// <param name="context">
	/// The binder context used to resolve the protocol and concrete types.
	/// </param>
	/// <param name="member">
	/// The protocol member declaration whose implementations are requested.
	/// </param>
	/// <returns>
	/// The matching extension method implementations with ambiguity facts.
	/// </returns>
	private static IReadOnlyList<ToolingImplementation> ProtocolMemberImplementations(
		ProjectSnapshot snapshot,
		NavigationIndex navigation,
		BindingContext context,
		ProtocolMethodDeclarationSyntax member)
	{
		var analysis = snapshot.GetAnalysis();
		if (FindOwningProtocol(analysis, member) is not var (documentId, unit, protocol))
		{
			return [];
		}

		var contracts = new ContractService(context);
		var results = new List<ToolingImplementation>();
		var seen = new HashSet<(DocumentId, int)>();

		if (ResolveProtocol(context, analysis, protocol.Name) is not { } protocolSymbol)
		{
			return [];
		}

		foreach (var type in ConcreteTypes(context))
		{
			if (!ConformsAnywhere(context, analysis, contracts, type, protocolSymbol))
			{
				continue;
			}

			var leaf = TypeLayoutView.LeafType(type.Name);
			var ambiguous = contracts.TryFindAmbiguousProtocolMember(type, protocolSymbol, out _);

			foreach (var extension in ExtensionsOf(context, analysis, leaf))
			{
				foreach (var method in extension.Extension.Methods)
				{
					if (!MemberMatches(method, member))
					{
						continue;
					}

					var isNewImplementation = seen.Add((extension.DocumentId, method.NameSpan.Start));
					if (isNewImplementation)
					{
						results.Add(new ToolingImplementation(
							ToolingImplementationKind.ConformsTo,
							new SymbolDefinition(
								extension.DocumentId,
								new TextSpan(method.Span.Start, method.Span.Length),
								new TextSpan(method.NameSpan.Start, method.NameSpan.Length)),
							$"{extension.Extension.ExtendedTypeName}.{method.Name}",
							ambiguous));
					}
				}
			}
		}

		return results;
	}

	/// <summary>
	/// Enumerates extension blocks that nominally conform to one interface.
	/// </summary>
	/// <param name="context">
	/// The binder context used to check interface conformance.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project whose units are scanned.
	/// </param>
	/// <param name="interfaceSymbol">
	/// The interface symbol whose conforming extensions are enumerated.
	/// </param>
	/// <returns>
	/// The conforming extension blocks paired with their owning document and unit.
	/// </returns>
	private static IEnumerable<(DocumentId DocumentId, CompilationUnitSyntax Unit, ExtensionDeclarationSyntax Extension)> ConformingExtensions(
		BindingContext context,
		AnalyzedProject analysis,
		InterfaceTypeSymbol interfaceSymbol)
	{
		foreach (var (documentId, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			foreach (var extension in Descendants(unit).OfType<ExtensionDeclarationSyntax>())
			{
				if (string.IsNullOrEmpty(extension.ConformsTo))
				{
					continue;
				}

				var concrete = context.ResolveType(context.NormalizeGenericName(extension.ExtendedTypeName));
				if (concrete is null)
				{
					continue;
				}

				if (context.HasInterfaceConformance(concrete, interfaceSymbol))
				{
					yield return (documentId, unit, extension);
				}
			}
		}
	}

	/// <summary>
	/// Enumerates extension blocks whose extended type resolves to one leaf type name.
	/// </summary>
	/// <param name="context">
	/// The binder context used to resolve extension receiver types.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project whose units are scanned.
	/// </param>
	/// <param name="leafName">
	/// The leaf type name shared by matching extension receivers.
	/// </param>
	/// <returns>
	/// The matching extension blocks paired with their owning document.
	/// </returns>
	private static IEnumerable<(DocumentId DocumentId, ExtensionDeclarationSyntax Extension)> ExtensionsOf(
		BindingContext context,
		AnalyzedProject analysis,
		string leafName)
	{
		foreach (var (documentId, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			foreach (var extension in Descendants(unit).OfType<ExtensionDeclarationSyntax>())
			{
				var concrete = context.ResolveType(context.NormalizeGenericName(extension.ExtendedTypeName));
				if (concrete is not null && TypeLayoutView.LeafType(concrete.Name) == leafName)
				{
					yield return (documentId, extension);
				}
			}
		}
	}

	/// <summary>
	/// Checks whether a concrete type conforms to a protocol at any declaration unit owning the
	/// conformance decision.
	/// </summary>
	/// <param name="context">
	/// The binder context used to enter each unit environment.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project whose units are checked.
	/// </param>
	/// <param name="contracts">
	/// The contract service used for structural conformance checks.
	/// </param>
	/// <param name="type">
	/// The concrete type to validate.
	/// </param>
	/// <param name="protocol">
	/// The protocol symbol to check against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type conforms in any unit environment; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool ConformsAnywhere(
		BindingContext context,
		AnalyzedProject analysis,
		ContractService contracts,
		TypeSymbol type,
		ProtocolTypeSymbol protocol)
	{
		foreach (var (_, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			var conforms = false;
			UnderUnit(context, unit, () => conforms = contracts.ConformsToProtocol(type, protocol));

			if (conforms)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Enumerates the distinct concrete struct and union types visible to the binder.
	/// </summary>
	/// <param name="context">
	/// The binder context providing concrete type tables.
	/// </param>
	/// <returns>
	/// The distinct concrete types in struct-then-union order.
	/// </returns>
	private static IEnumerable<TypeSymbol> ConcreteTypes(BindingContext context)
	{
		var seen = new HashSet<string>(StringComparer.Ordinal);

		foreach (var type in context.StructTypes.Values)
		{
			if (seen.Add(type.Name))
			{
				yield return type;
			}
		}

		foreach (var type in context.UnionTypes.Values)
		{
			if (seen.Add(type.Name))
			{
				yield return type;
			}
		}
	}

	/// <summary>
	/// Resolves an interface symbol inside the compilation unit that declares it.
	/// </summary>
	/// <param name="context">
	/// The binder context used for type resolution.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project used to choose the declaring unit.
	/// </param>
	/// <param name="name">
	/// The interface type name to resolve.
	/// </param>
	/// <returns>
	/// The resolved interface symbol, or <see langword="null"/> when it does not resolve.
	/// </returns>
	private static InterfaceTypeSymbol? ResolveInterface(BindingContext context, AnalyzedProject analysis, string name)
	{
		var declared = FindDeclaringUnit(analysis, name);
		if (declared is null)
		{
			return null;
		}

		InterfaceTypeSymbol? symbol = null;
		UnderUnit(context, declared, () => symbol = context.ResolveType(context.NormalizeGenericName(name)) as InterfaceTypeSymbol);

		return symbol;
	}

	/// <summary>
	/// Resolves a protocol symbol inside the compilation unit that declares it.
	/// </summary>
	/// <param name="context">
	/// The binder context used for type resolution.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project used to choose the declaring unit.
	/// </param>
	/// <param name="name">
	/// The protocol type name to resolve.
	/// </param>
	/// <returns>
	/// The resolved protocol symbol, or <see langword="null"/> when it does not resolve.
	/// </returns>
	private static ProtocolTypeSymbol? ResolveProtocol(BindingContext context, AnalyzedProject analysis, string name)
	{
		var declared = FindDeclaringUnit(analysis, name);
		if (declared is null)
		{
			return null;
		}

		ProtocolTypeSymbol? symbol = null;
		UnderUnit(context, declared, () => symbol = context.ResolveType(context.NormalizeGenericName(name)) as ProtocolTypeSymbol);

		return symbol;
	}

	/// <summary>
	/// Finds the first compilation unit declaring a matching interface or protocol name, falling
	/// back to the first parsed unit when no declaration exists.
	/// </summary>
	/// <param name="analysis">
	/// The analyzed project whose units are checked.
	/// </param>
	/// <param name="name">
	/// The interface or protocol name to locate.
	/// </param>
	/// <returns>
	/// The declaring unit, or the first available parsed unit.
	/// </returns>
	private static CompilationUnitSyntax? FindDeclaringUnit(AnalyzedProject analysis, string name)
	{
		foreach (var unit in analysis.UnitsByDocument.Values)
		{
			if (unit is not null && DeclarationExists(unit, name))
			{
				return unit;
			}
		}

		return analysis.UnitsByDocument.Values.FirstOrDefault(static unit => unit is not null);
	}

	/// <summary>
	/// Checks whether a compilation unit contains a declaration with the requested interface or
	/// protocol name.
	/// </summary>
	/// <param name="unit">
	/// The compilation unit to scan.
	/// </param>
	/// <param name="name">
	/// The declaration name to find.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a matching declaration exists; otherwise <see langword="false"/>.
	/// </returns>
	private static bool DeclarationExists(CompilationUnitSyntax unit, string name)
	{
		return Descendants(unit).Any(node => node switch
		{
			InterfaceDeclarationSyntax iface => iface.Name == name,
			ProtocolDeclarationSyntax protocol => protocol.Name == name,
			_ => false,
		});
	}

	/// <summary>
	/// Finds the interface declaration and unit that own an interface member.
	/// </summary>
	/// <param name="analysis">
	/// The analyzed project whose units are searched.
	/// </param>
	/// <param name="member">
	/// The interface member declaration to locate.
	/// </param>
	/// <returns>
	/// The owning document, unit, and interface declaration, or <see langword="null"/> when absent.
	/// </returns>
	private static (DocumentId DocumentId, CompilationUnitSyntax Unit, InterfaceDeclarationSyntax Interface)? FindOwningInterface(
		AnalyzedProject analysis,
		InterfaceMethodDeclarationSyntax member)
	{
		foreach (var (documentId, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			foreach (var iface in Descendants(unit).OfType<InterfaceDeclarationSyntax>())
			{
				if (iface.Members.Any(candidate => ReferenceEquals(candidate, member)))
				{
					return (documentId, unit, iface);
				}
			}
		}

		return null;
	}

	/// <summary>
	/// Finds the protocol declaration and unit that own a protocol member.
	/// </summary>
	/// <param name="analysis">
	/// The analyzed project whose units are searched.
	/// </param>
	/// <param name="member">
	/// The protocol member declaration to locate.
	/// </param>
	/// <returns>
	/// The owning document, unit, and protocol declaration, or <see langword="null"/> when absent.
	/// </returns>
	private static (DocumentId DocumentId, CompilationUnitSyntax Unit, ProtocolDeclarationSyntax Protocol)? FindOwningProtocol(
		AnalyzedProject analysis,
		ProtocolMethodDeclarationSyntax member)
	{
		foreach (var (documentId, unit) in analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				continue;
			}

			foreach (var protocol in Descendants(unit).OfType<ProtocolDeclarationSyntax>())
			{
				if (protocol.Members.Any(candidate => ReferenceEquals(candidate, member)))
				{
					return (documentId, unit, protocol);
				}
			}
		}

		return null;
	}

	/// <summary>
	/// Resolves the first source definition of a concrete type.
	/// </summary>
	/// <param name="navigation">
	/// The navigation index providing type symbols and definitions.
	/// </param>
	/// <param name="type">
	/// The concrete type whose declaration is requested.
	/// </param>
	/// <returns>
	/// The first symbol definition, or <see langword="null"/> when no definition exists.
	/// </returns>
	private static SymbolDefinition? DeclarationOf(NavigationIndex navigation, TypeSymbol type)
	{
		var leaf = TypeLayoutView.LeafType(type.Name);
		if (leaf.Length == 0)
		{
			return null;
		}

		if (navigation.FindTypeSymbol(leaf) is not { } symbol)
			return null;

		if (navigation.Definitions(symbol) is not { Count: > 0 } found)
			return null;

		return found[0];
	}

	/// <summary>
	/// Runs a side-effecting action inside the resolution environment of one compilation unit.
	/// </summary>
	/// <param name="context">
	/// The binder context entering the unit environment.
	/// </param>
	/// <param name="unit">
	/// The compilation unit whose environment is entered.
	/// </param>
	/// <param name="action">
	/// The action executed inside that environment.
	/// </param>
	private static void UnderUnit(BindingContext context, CompilationUnitSyntax unit, Action action)
	{
		using var resolution = context.EnterResolutionEnvironment(unit);
		action();
	}

	/// <summary>
	/// Checks whether an extension method implements an interface member by name, return type, and
	/// parameter types.
	/// </summary>
	/// <param name="method">
	/// The candidate extension method.
	/// </param>
	/// <param name="member">
	/// The interface member declaration to match.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the method implements the member; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool Implements(FunctionDeclarationSyntax method, InterfaceMethodDeclarationSyntax member)
	{
		if (method.Name != member.Name)
			return false;

		if (method.ReturnType != member.ReturnType)
			return false;

		return TypesMatch(method.Parameters, member.Parameters);
	}

	/// <summary>
	/// Checks whether an extension method satisfies a protocol member by name, return type, and
	/// parameter types.
	/// </summary>
	/// <param name="method">
	/// The candidate extension method.
	/// </param>
	/// <param name="member">
	/// The protocol member declaration to match.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the method matches the member; otherwise <see langword="false"/>.
	/// </returns>
	private static bool MemberMatches(FunctionDeclarationSyntax method, ProtocolMethodDeclarationSyntax member)
	{
		if (method.Name != member.Name)
			return false;

		if (method.ReturnType != member.ReturnType)
			return false;

		return TypesMatch(method.Parameters, member.Parameters);
	}

	/// <summary>
	/// Compares two parameter lists by count and declared parameter type.
	/// </summary>
	/// <param name="method">
	/// The candidate method's parameter list.
	/// </param>
	/// <param name="member">
	/// The contract member's parameter list.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both parameter lists have identical types; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TypesMatch(IReadOnlyList<ParameterSyntax> method, IReadOnlyList<ParameterSyntax> member)
	{
		if (method.Count != member.Count)
		{
			return false;
		}

		for (var i = 0; i < member.Count; i++)
		{
			if (method[i].Type != member[i].Type)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Enumerates a syntax node and all descendants in parent-first order.
	/// </summary>
	/// <param name="node">
	/// The root node whose descendants are enumerated.
	/// </param>
	/// <returns>
	/// The descendant nodes in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		foreach (var child in node.GetChildren())
		{
			yield return child;

			foreach (var nested in Descendants(child))
			{
				yield return nested;
			}
		}
	}
}
