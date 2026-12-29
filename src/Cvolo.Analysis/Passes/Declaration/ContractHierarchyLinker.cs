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
	/// <param name="units">
	/// Compilation units whose raw contract symbols were already registered.
	/// </param>
	public void Link(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				if (member is ProtocolDeclarationSyntax protocolDeclaration)
				{
					LinkProtocol(protocolDeclaration);
				}
				else if (member is InterfaceDeclarationSyntax interfaceDeclaration)
				{
					LinkInterface(interfaceDeclaration);
				}
			}
		}
	}

	/// <summary>
	/// Runs <paramref name="action"/> with a declaration's generic parameters in scope.
	/// </summary>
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

		// <summary>
		// Validates that every protocol base clause names another protocol.
		// </summary>
		void ValidateBaseClauses()
		{
			foreach (var baseName in protocolDecl.Bases)
			{
				if (context.ResolveType(baseName) is ProtocolTypeSymbol)
					continue;

				var message = $"Unknown protocol '{baseName}' in base clause of protocol '{protocolDecl.Name}'.";
				context.Diagnostics.Report(
					currentFileContext,
					protocolDecl.Span,
					message,
					DiagnosticIds.UnknownProtocolInBaseClauseOfProtocol);
			}
		}

		WithGenericScope("protocol", protocolDecl.Name, protocolDecl.GenericParameters, protocolDecl, ValidateBaseClauses);

		var effective = new List<(string Owner, ProtocolMethodDeclarationSyntax Member)>();
		effective.AddRange(protocolDecl.Members.Select(member => (mangledName, member)));

		if (protocolDecl.Bases.Count > 0)
		{
			var visited = new HashSet<string>();
			var stack = new HashSet<string>();

			// <summary>
			// Collects inherited protocol members while tracking visited and active base protocols.
			// </summary>
			void CollectBaseMembers()
			{
				foreach (var baseName in protocolDecl.Bases)
				{
					CollectProtocolBaseMembers(mangledName, baseName, visited, stack, effective, protocolDecl.Span);
				}
			}

			WithGenericScope("protocol", protocolDecl.Name, protocolDecl.GenericParameters, protocolDecl, CollectBaseMembers);
		}

		context.ProtocolEffectiveMembers[mangledName] = effective;

		var canonical = new HashSet<string>();

		foreach (var (owner, member) in effective)
		{
			var ownerGenerics = owner == mangledName
				? protocolDecl.GenericParameters
				: context.ProtocolTemplates.TryGetValue(owner, out var ownerDeclaration)
					? ownerDeclaration.GenericParameters
					: protocolDecl.GenericParameters;
			canonical.Add(ProtocolCanonicalizer.BuildMemberToken(member, ownerGenerics, context, selfReplacement: null));
		}

		var effectiveMembers = effective
			.Select(entry => entry.Member)
			.ToList();
		context.ProtocolTypes[mangledName].CompleteHierarchy(effectiveMembers, canonical);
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
		var baseArguments = ResolveBaseArguments(baseName);
		context.ProtocolBaseEdges.TryGetValue(childMangledName, out var childEdges);
		childEdges ??= [];
		childEdges.Add((baseDefinitionName, baseArguments));
		context.ProtocolBaseEdges[childMangledName] = childEdges;

		if (!stack.Add(baseDefinitionName))
		{
			var message = $"Circular protocol inheritance involving '{baseName}'.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				span,
				message,
				DiagnosticIds.CircularProtocolInheritanceInvolving);

			return;
		}

		if (visited.Add(baseDefinitionName))
		{
			if (context.ProtocolTemplates.TryGetValue(baseDefinitionName, out var baseDeclaration))
			{
				foreach (var baseOfBase in baseDeclaration.Bases)
				{
					CollectProtocolBaseMembers(baseDefinitionName, baseOfBase, visited, stack, effective, span);
				}

				foreach (var member in baseDeclaration.Members)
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
	/// Resolves the written type arguments of a generic protocol base clause.
	/// </summary>
	private static List<string> ResolveBaseArguments(string baseName)
	{
		var openBracket = baseName.IndexOf('<');
		var closeBracket = baseName.LastIndexOf('>');
		if (openBracket <= 0 || closeBracket <= openBracket)
			return [];

		if (!BindingContext.TrySplitTypeArguments(baseName[(openBracket + 1)..closeBracket], out var splitArguments))
			return [];

		return splitArguments;
	}

	/// <summary>
	/// Validates that every interface base names another interface or a protocol. Effective interface
	/// members remain lazily composed later during interface-conformance registration, matching the
	/// existing declaration pipeline.
	/// </summary>
	private void LinkInterface(InterfaceDeclarationSyntax interfaceDeclaration)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		// <summary>
		// Validates that every interface base clause names another interface or protocol.
		// </summary>
		void ValidateBaseClauses()
		{
			foreach (var baseName in interfaceDeclaration.Bases)
			{
				var baseType = context.ResolveType(baseName);
				if (baseType is InterfaceTypeSymbol or ProtocolTypeSymbol)
					continue;

				var message = $"Unknown contract '{baseName}' in base clause of interface '{interfaceDeclaration.Name}'.";
				context.Diagnostics.Report(
					currentFileContext,
					interfaceDeclaration.Span,
					message,
					DiagnosticIds.UnknownContractInBaseClauseOfInterface);
			}
		}

		WithGenericScope("interface", interfaceDeclaration.Name, interfaceDeclaration.GenericParameters, interfaceDeclaration, ValidateBaseClauses);
	}
}
