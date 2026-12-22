using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Syntax;

/// <summary>
/// Lightweight syntax-only declaration navigation. The index records the
/// spelled kind of declared types and whether a declaration carries the
/// <c>[Error]</c> attribute. It has no callable signatures, overload ranking,
/// Result payload prediction or default-argument metadata, so it cannot select
/// a callable or decide a semantic Result type.
/// </summary>
public sealed class DeclarationIndex
{
	private readonly Dictionary<string, string> _typeKinds = new(StringComparer.Ordinal);
	private readonly HashSet<string> _errorAttributeTypes = new(StringComparer.Ordinal);

	public static DeclarationIndex Build(IEnumerable<CompilationUnitSyntax> asts)
	{
		var index = new DeclarationIndex();
		foreach (var ast in asts)
		{
			index.ScanUnit(ast);
		}

		return index;
	}

	private void ScanUnit(CompilationUnitSyntax unit)
	{
		ScanMembers(unit.Members);
		if (unit.NamespaceDeclaration is { } ns)
		{
			ScanMembers(ns.Members);
		}
	}

	private void ScanMembers(IReadOnlyList<SyntaxNode> members)
	{
		foreach (var member in members)
		{
			switch (member)
			{
				case EnumDeclarationSyntax en:
					_typeKinds[en.Name] = "enum";
					if (HasErrorAttribute(en.Attributes))
					{
						_errorAttributeTypes.Add(en.Name);
					}

					break;
				case StructDeclarationSyntax st:
					_typeKinds[st.Name] = "struct";
					if (HasErrorAttribute(st.Attributes))
					{
						_errorAttributeTypes.Add(st.Name);
					}

					break;
				case UnionDeclarationSyntax un:
					_typeKinds[un.Name] = "union";
					if (HasErrorAttribute(un.Attributes))
					{
						_errorAttributeTypes.Add(un.Name);
					}

					break;
				case InterfaceDeclarationSyntax ifce:
					_typeKinds[ifce.Name] = "interface";
					break;
				case ProtocolDeclarationSyntax pr:
					_typeKinds[pr.Name] = "protocol";
					break;
				case NamespaceDeclarationSyntax nested:
					ScanMembers(nested.Members);
					break;
			}
		}
	}

	private static bool HasErrorAttribute(IReadOnlyList<AttributeSyntax> attributes)
	{
		return attributes.Any(attribute => attribute.Name == "Error"
			|| attribute.Name.EndsWith(".Error", StringComparison.Ordinal));
	}

	public bool TryGetTypeKind(string typeName, out string kind)
	{
		return _typeKinds.TryGetValue(typeName, out kind!);
	}

	public bool HasErrorAttribute(string typeName)
	{
		return _errorAttributeTypes.Contains(typeName);
	}
}
