using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Compiler-owned classification of a resolved symbol. Internal to the language-server backend
/// boundary; it is deliberately independent of any LSP symbol kind.
/// </summary>
public enum ResolvedSymbolKind
{
	/// <summary>
	/// The symbol classification could not be determined.
	/// </summary>
	Unknown,

	/// <summary>
	/// A namespace declaration or path.
	/// </summary>
	Namespace,

	/// <summary>
	/// A module declaration.
	/// </summary>
	Module,

	/// <summary>
	/// A struct type declaration.
	/// </summary>
	Struct,

	/// <summary>
	/// A union type declaration.
	/// </summary>
	Union,

	/// <summary>
	/// An enum type declaration.
	/// </summary>
	Enum,

	/// <summary>
	/// A variant declared by an enum.
	/// </summary>
	EnumMember,

	/// <summary>
	/// An interface type declaration.
	/// </summary>
	Interface,

	/// <summary>
	/// A protocol type declaration.
	/// </summary>
	Protocol,

	/// <summary>
	/// A delegate type declaration.
	/// </summary>
	Delegate,

	/// <summary>
	/// A type alias declaration.
	/// </summary>
	TypeAlias,

	/// <summary>
	/// A namespace alias declared by a using directive.
	/// </summary>
	NamespaceAlias,

	/// <summary>
	/// A generic type parameter declaration.
	/// </summary>
	TypeParameter,

	/// <summary>
	/// A free function declaration.
	/// </summary>
	Function,

	/// <summary>
	/// A method declaration.
	/// </summary>
	Method,

	/// <summary>
	/// An extension method declaration.
	/// </summary>
	ExtensionMethod,

	/// <summary>
	/// An associated function called through its owner type.
	/// </summary>
	AssociatedFunction,

	/// <summary>
	/// A constructor declaration.
	/// </summary>
	Constructor,

	/// <summary>
	/// A destructor declaration.
	/// </summary>
	Destructor,

	/// <summary>
	/// A struct or union field declaration.
	/// </summary>
	Field,

	/// <summary>
	/// A parameter declaration.
	/// </summary>
	Parameter,

	/// <summary>
	/// A local variable declaration.
	/// </summary>
	Local,

	/// <summary>
	/// A global variable declaration.
	/// </summary>
	Global,

	/// <summary>
	/// A constant declaration.
	/// </summary>
	Constant,

	/// <summary>
	/// A user-defined operator declaration.
	/// </summary>
	Operator,

	/// <summary>
	/// A type-like declaration outside the dedicated type categories.
	/// </summary>
	OtherType
}

/// <summary>
/// The semantic symbol bound at a source position: its classification, the declaration node that
/// defines it, the subject span of the occurrence, and a compiler-owned display string.
/// </summary>
public sealed record ResolvedSymbol(
	ResolvedSymbolKind Kind,
	string Name,
	string? OwnerTypeName,
	TextSpan SubjectSpan,
	SyntaxNode Declaration,
	string DisplayText,
	string? Documentation = null,
	TypeSymbol? ResolvedType = null);
