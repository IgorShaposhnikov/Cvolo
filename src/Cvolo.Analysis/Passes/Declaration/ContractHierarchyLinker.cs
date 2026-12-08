using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Links interface and protocol inheritance after all raw contract symbols have been registered.
/// </summary>
/// <remarks>
/// This service owns only declaration-time contract hierarchy semantics. It validates contract base
/// clauses, detects protocol inheritance cycles, computes transitive protocol member sets, and rebuilds
/// protocol symbols with canonical effective-member metadata. Interface/protocol conformance of concrete
/// types is handled later by validation services and is intentionally outside this declaration layer.
/// </remarks>
internal sealed class ContractHierarchyLinker(BindingContext context)
{
	/// <summary>
	/// Links all protocol and interface declarations while preserving compilation-unit namespace context.
	/// </summary>
	/// <param name="units">Compilation units whose raw contract symbols were already registered.</param>
	public void Link(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			context.CurrentUnit = unit;
			context.CurrentNamespace = unit.NamespaceDeclaration?.Name;

			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;
			foreach (var member in members)
			{
				if (member is ProtocolDeclarationSyntax protocolDecl)
					LinkProtocol(protocolDecl);
				else if (member is InterfaceDeclarationSyntax interfaceDecl)
					LinkInterface(interfaceDecl);
			}
		}
	}

	/// <summary>Runs <paramref name="action"/> with a declaration's generic parameters in scope.</summary>
	private void WithGenericScope(string kind, string name, IEnumerable<string> parameters, SyntaxNode declaration, Action action)
	{
		context.PushGenericScope(kind, name, parameters, declaration);
		try
		{
			action();
		}
		finally
		{
			context.PopGenericScope();
		}
	}

	/// <summary>
	/// Validates one protocol base clause graph and computes the protocol's effective transitive
	/// member list with child declarations taking precedence over inherited members of the same name.
	/// </summary>
	private void LinkProtocol(ProtocolDeclarationSyntax protocolDecl)
	{
		var mangledName = context.GetMangledName(protocolDecl.Name, context.CurrentNamespace);
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		WithGenericScope("protocol", protocolDecl.Name, protocolDecl.GenericParameters, protocolDecl, () =>
		{
			foreach (var baseName in protocolDecl.Bases)
			{
				if (context.ResolveType(baseName) is not ProtocolTypeSymbol)
				{
					context.Diagnostics.Report(currentFileContext, protocolDecl.Span,
						$"Unknown protocol '{baseName}' in base clause of protocol '{protocolDecl.Name}'.", DiagnosticIds.UnknownProtocolInBaseClauseOfProtocol);
				}
			}
		});

		var effective = new List<(string Owner, ProtocolMethodDeclarationSyntax Member)>();
		effective.AddRange(protocolDecl.Members.Select(member => (mangledName, member)));

		if (protocolDecl.Bases.Count > 0)
		{
			var visited = new HashSet<string>();
			var stack = new HashSet<string>();
			WithGenericScope("protocol", protocolDecl.Name, protocolDecl.GenericParameters, protocolDecl, () =>
			{
				foreach (var baseName in protocolDecl.Bases)
					CollectProtocolBaseMembers(mangledName, baseName, visited, stack, effective, protocolDecl.Span);
			});
		}

		context.ProtocolEffectiveMembers[mangledName] = effective;

		var canonical = new HashSet<string>();
		foreach (var (owner, member) in effective)
		{
			var ownerGenerics = owner == mangledName
				? protocolDecl.GenericParameters
				: context.ProtocolTemplates.TryGetValue(owner, out var ownerDecl)
					? ownerDecl.GenericParameters
					: protocolDecl.GenericParameters;
			canonical.Add(ProtocolCanonicalizer.BuildMemberToken(member, ownerGenerics, context, selfReplacement: null));
		}

		context.ProtocolTypes[mangledName].CompleteHierarchy(effective.Select(entry => entry.Member).ToList(), canonical);
	}

	/// <summary>
	/// Recursively appends members inherited from a protocol base while detecting cycles and avoiding
	/// duplicate traversal. Existing child/member names remain authoritative and suppress inherited copies.
	/// </summary>
	private void CollectProtocolBaseMembers(
		string childMangledName,
		string baseName,
		HashSet<string> visited,
		HashSet<string> stack,
		List<(string Owner, ProtocolMethodDeclarationSyntax Member)> effective,
		TextSpan span)
	{
		if (context.ResolveType(baseName) is not ProtocolTypeSymbol protoBase)
			return;

		// Hierarchy edges name declarations; the application retains its arguments separately.
		var baseDefinitionName = protoBase.TemplateName;
		var openBracket = baseName.IndexOf('<');
		var closeBracket = baseName.LastIndexOf('>');
		var baseArguments = openBracket > 0 && closeBracket > openBracket
			&& BindingContext.TrySplitTypeArguments(baseName[(openBracket + 1)..closeBracket], out var splitArguments)
				? splitArguments
				: [];
		context.ProtocolBaseEdges.TryGetValue(childMangledName, out var childEdges);
		childEdges ??= [];
		childEdges.Add((baseDefinitionName, baseArguments));
		context.ProtocolBaseEdges[childMangledName] = childEdges;

		if (!stack.Add(baseDefinitionName))
		{
			context.Diagnostics.Report(context.FileContexts[context.CurrentUnit!], span,
				$"Circular protocol inheritance involving '{baseName}'.", DiagnosticIds.CircularProtocolInheritanceInvolving);
			return;
		}

		if (visited.Add(baseDefinitionName))
		{
			if (context.ProtocolTemplates.TryGetValue(baseDefinitionName, out var baseDecl))
			{
				foreach (var baseOfBase in baseDecl.Bases)
					CollectProtocolBaseMembers(baseDefinitionName, baseOfBase, visited, stack, effective, span);

				foreach (var member in baseDecl.Members)
				{
					if (effective.Any(entry => entry.Member.Name == member.Name))
						continue;
					effective.Add((baseDefinitionName, member));
				}
			}
		}

		stack.Remove(baseDefinitionName);
	}

	/// <summary>
	/// Validates that every interface base names another interface or a protocol. Effective interface
	/// members remain lazily composed later during interface-conformance registration, matching the
	/// existing declaration pipeline.
	/// </summary>
	private void LinkInterface(InterfaceDeclarationSyntax interfaceDecl)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		WithGenericScope("interface", interfaceDecl.Name, interfaceDecl.GenericParameters, interfaceDecl, () =>
		{
			foreach (var baseName in interfaceDecl.Bases)
			{
				var baseType = context.ResolveType(baseName);
				if (baseType is not (InterfaceTypeSymbol or ProtocolTypeSymbol))
				{
					context.Diagnostics.Report(currentFileContext, interfaceDecl.Span,
						$"Unknown contract '{baseName}' in base clause of interface '{interfaceDecl.Name}'.", DiagnosticIds.UnknownContractInBaseClauseOfInterface);
				}
			}
		});
	}
}
