using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// A structural (implicit) protocol type. Like an interface, a protocol has no
/// value representation and is never allocated; it is recognized so a
/// protocol-name annotation (e.g. a value/ref parameter) can be lowered to the
/// concrete conforming type at each call site. Unlike an interface, conformance
/// is structural: a concrete type satisfies a protocol iff it provides every
/// required member with a matching signature (duck typing), with no explicit
/// conformance declaration.
/// </summary>
public sealed class ProtocolTypeSymbol(
	string name,
	IReadOnlyList<ProtocolMethodDeclarationSyntax> members,
	IReadOnlyList<string> genericParameters,
	string? constraint,
	IReadOnlySet<string> canonicalMembers,
	IReadOnlyList<string>? genericTypeArguments = null, TypeIdentity? identity = null) : TypeSymbol(name, identity)
{
	private IReadOnlyList<ProtocolMethodDeclarationSyntax> _members = members;
	private IReadOnlySet<string> _canonicalMembers = canonicalMembers;

	/// <summary>
	/// Dependent protocol applications read the completed declaration shape without registering
	/// concrete conformance evidence. Bound argument identities live in OpenApplication.
	/// </summary>
	internal Func<IReadOnlyList<ProtocolMethodDeclarationSyntax>>? ProjectOpenMembers { get; init; }

	/// <summary>
	/// Dependent canonical member projection used by open protocol applications.
	/// </summary>
	internal Func<IReadOnlySet<string>>? ProjectOpenCanonicalMembers { get; init; }

	/// <summary>
	/// The required member declarations, including inherited requirements.
	/// </summary>
	public IReadOnlyList<ProtocolMethodDeclarationSyntax> Members
	{
		get => ProjectOpenMembers is null ? _members : ProjectOpenMembers();
	}

	/// <summary>
	/// The declaration family used by hierarchy and default-implementation lookup. It is not
	/// the identity of the applied protocol.
	/// </summary>
	public string TemplateName
	{
		get => OpenApplication?.Definition.Name ?? Name.Split('<')[0];
	}

	/// <summary>
	/// The protocol's generic type parameters (e.g. ["T"] for IContainer&lt;T&gt;).
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// The concrete type arguments of a generic protocol instantiation (e.g. int
	/// for IContainer&lt;int&gt;); null for definitions and dependent applications.
	/// Holds the template's declared type parameters alongside (width-lock arity),
	/// so an instantiation is still recognized as generic.
	/// </summary>
	public IReadOnlyList<string>? GenericTypeArguments { get; } = genericTypeArguments;

	/// <summary>
	/// Retains the actual bound arguments of a closed application for requirement binding.
	/// Display names are not re-resolved in the conformer's namespace.
	/// </summary>
	internal IReadOnlyList<TypeSymbol>? BoundTypeArguments { get; init; }

	/// <summary>
	/// The optional `for ...` requires-clause contract a conforming type must
	/// itself satisfy, mapped from the protocol header (null when absent).
	/// </summary>
	public string? Constraint { get; } = constraint;

	/// <summary>
	/// Canonical structural member tokens for O(1) pre-matching: each is
	/// "{Return}:{Name}({Param1},{Param2},...)" with fully-qualified type names
	/// resolved in the protocol's namespace. Generic type parameters are
	/// normalized to positional $-placeholders ($T0, $T1, ...) so structural
	/// matching is topological and independent of local parameter naming.
	/// </summary>
	public IReadOnlySet<string> CanonicalMembers
	{
		get => ProjectOpenCanonicalMembers is null ? _canonicalMembers : ProjectOpenCanonicalMembers();
	}

	/// <summary>
	/// Completes inherited members on the original declaration shell.
	/// </summary>
	internal void CompleteHierarchy(IReadOnlyList<ProtocolMethodDeclarationSyntax> effectiveMembers, IReadOnlySet<string> tokens)
	{
		_members = effectiveMembers;
		_canonicalMembers = tokens;
	}

	/// <summary>
	/// Completes canonical member tokens of a predeclared protocol identity in place.
	/// </summary>
	public void CompleteCanonicalMembers(IReadOnlySet<string> canonicalMembers)
	{
		_canonicalMembers = canonicalMembers;
	}
}
