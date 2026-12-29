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
	/// <summary>
	/// Maps each declared type name to its spelled declaration kind.
	/// </summary>
	private readonly Dictionary<string, string> _typeKinds = new(StringComparer.Ordinal);

	/// <summary>
	/// Names of declared types carrying an <c>[Error]</c> attribute.
	/// </summary>
	private readonly HashSet<string> _errorAttributeTypes = new(StringComparer.Ordinal);

	/// <summary>
	/// Builds an index over the supplied compilation units.
	/// </summary>
	/// <param name="asts">
	/// The compilation units to scan. Their syntax is read but not mutated.
	/// </param>
	/// <returns>
	/// An index containing the types declared by the supplied units.
	/// </returns>
	public static DeclarationIndex Build(IEnumerable<CompilationUnitSyntax> asts)
	{
		var index = new DeclarationIndex();

		foreach (var ast in asts)
		{
			index.ScanUnit(ast);
		}

		return index;
	}

	/// <summary>
	/// Scans a compilation unit and its namespace members.
	/// </summary>
	private void ScanUnit(CompilationUnitSyntax unit)
	{
		ScanMembers(unit.Members);

		if (unit.NamespaceDeclaration is { } ns)
		{
			ScanMembers(ns.Members);
		}
	}

	/// <summary>
	/// Records type kinds and error attributes for one member list.
	/// </summary>
	private void ScanMembers(IReadOnlyList<SyntaxNode> members)
	{
		foreach (var member in members)
		{
			switch (member)
			{
				case EnumDeclarationSyntax enumDeclaration:
					_typeKinds[enumDeclaration.Name] = "enum";

					if (HasErrorAttribute(enumDeclaration.Attributes))
					{
						_errorAttributeTypes.Add(enumDeclaration.Name);
					}

					break;
				case StructDeclarationSyntax structDeclaration:
					_typeKinds[structDeclaration.Name] = "struct";

					if (HasErrorAttribute(structDeclaration.Attributes))
					{
						_errorAttributeTypes.Add(structDeclaration.Name);
					}

					break;
				case UnionDeclarationSyntax unionDeclaration:
					_typeKinds[unionDeclaration.Name] = "union";

					if (HasErrorAttribute(unionDeclaration.Attributes))
					{
						_errorAttributeTypes.Add(unionDeclaration.Name);
					}

					break;
				case InterfaceDeclarationSyntax interfaceDeclaration:
					_typeKinds[interfaceDeclaration.Name] = "interface";

					break;
				case ProtocolDeclarationSyntax protocolDeclaration:
					_typeKinds[protocolDeclaration.Name] = "protocol";

					break;
				case NamespaceDeclarationSyntax nestedNamespace:
					ScanMembers(nestedNamespace.Members);

					break;
			}
		}
	}

	/// <summary>
	/// Checks whether any attribute marks a declaration as an error type.
	/// </summary>
	private static bool HasErrorAttribute(IReadOnlyList<AttributeSyntax> attributes)
	{
		return attributes.Any(IsErrorAttribute);
	}

	/// <summary>
	/// Checks whether an attribute names <c>Error</c> or a qualified <c>.Error</c>.
	/// </summary>
	private static bool IsErrorAttribute(AttributeSyntax attribute)
	{
		if (attribute.Name == "Error")
		{
			return true;
		}

		return attribute.Name.EndsWith(".Error", StringComparison.Ordinal);
	}

	/// <summary>
	/// Looks up the spelled declaration kind of a type.
	/// </summary>
	/// <param name="typeName">
	/// The declared type name to look up.
	/// </param>
	/// <param name="kind">
	/// Receives the spelled declaration kind when the type is indexed.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type is indexed; otherwise <see langword="false"/>.
	/// </returns>
	public bool TryGetTypeKind(string typeName, out string kind)
	{
		return _typeKinds.TryGetValue(typeName, out kind!);
	}

	/// <summary>
	/// Checks whether a declared type carries an <c>[Error]</c> attribute.
	/// </summary>
	/// <param name="typeName">
	/// The declared type name to look up.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the type carries the attribute; otherwise <see langword="false"/>.
	/// </returns>
	public bool HasErrorAttribute(string typeName)
	{
		return _errorAttributeTypes.Contains(typeName);
	}
}
