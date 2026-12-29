namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Compiler-owned classification of a symbol surfaced by the navigation API. Independent of any
/// editor protocol symbol kind.
/// </summary>
public enum ToolingSymbolKind
{
	/// <summary>
	/// The symbol kind could not be classified.
	/// </summary>
	Unknown,

	/// <summary>
	/// A namespace declaration.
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
	/// One member of an enum declaration.
	/// </summary>
	EnumMember,

	/// <summary>
	/// An interface declaration.
	/// </summary>
	Interface,

	/// <summary>
	/// A protocol declaration.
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
	/// A compile-time namespace prefix declared by <c>using Alias = Namespace.Path;</c>.
	/// </summary>
	NamespaceAlias,

	/// <summary>
	/// A generic type parameter.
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
	/// A receiverless extension member (declared with a leading dot) that is called through its
	/// owner type. Deliberately distinct from <see cref="ExtensionMethod"/> so editor features can
	/// keep the two callable forms apart.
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
	/// A field declaration.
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
	/// An operator declaration.
	/// </summary>
	Operator,

	/// <summary>
	/// A type declaration of a kind not otherwise listed.
	/// </summary>
	OtherType,

	/// <summary>
	/// A keyword occurrence.
	/// </summary>
	Keyword,
}
