using System.Globalization;
using System.Text;

namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Immutable in-process semantic type key. External encoding uses stable producer keys instead
/// of declaration tokens; constructed identities compare their full ordered components.
/// </summary>
public sealed class TypeIdentity : IEquatable<TypeIdentity>
{
	private enum Kind
	{
		Declaration = 1,
		Parameter = 2,
		Constructed = 3,
		Reference = 4,
		RawPointer = 5,
		Array = 6,
		Slice = 7,
		Primitive = 8,
		Evidence = 9
	}

	private readonly object? _detachedDeclaration;

	/// <summary>
	/// Null for shared primitives and detached descriptors created outside a binder. Production
	/// declaration handles always carry the universe that allocated them.
	/// </summary>
	internal TypeUniverse? Universe { get; }
	private readonly Kind _kind;
	private readonly long _value;
	private readonly TypeIdentity[] _components;
	private readonly int _hashCode;

	/// <summary>
	/// The stable defining key, when this declaration belongs to an identified package module.
	/// This is not an in-process arena handle and does not bind the artifact implementation.
	/// </summary>
	public PackageDeclarationKey? DeclarationKey { get; }

	/// <summary>
	/// Canonical primitive category for semantic consumers, or None for non-primitive identities.
	/// </summary>
	public PrimitiveKind Primitive => _kind == Kind.Primitive ? (PrimitiveKind)_value : PrimitiveKind.None;

	/// <summary>
	/// True when the key contains a generic parameter, even when that parameter is not stored in any field.
	/// </summary>
	internal bool IsDependent { get; }

	/// <summary>
	/// The width of an applied declaration is encoded in its ordered argument identities.
	/// Nested arguments contribute one slot each, regardless of their display spelling.
	/// </summary>
	internal int ConstructedArity => _kind == Kind.Constructed ? _components.Length - 1 : 0;

	/// <summary>
	/// Identifies the exact declaration of a constructed type, independently
	/// of the spelling of its substituted arguments.
	/// </summary>
	internal TypeIdentity? ConstructedDefinition => _kind == Kind.Constructed ? _components[0] : null;

	internal bool IsNominalDeclaration => _kind == Kind.Declaration;

	/// <summary>
	/// Checks the argument of a closed single-parameter nominal application.
	/// The declaration identity remains part of the enclosing type key.
	/// </summary>
	internal bool MatchesSingleTypeArgument(TypeIdentity argument)
	{
		return ConstructedArity == 1 && _components[1].Equals(argument);
	}

	/// <summary>
	/// Checks the logical array contract without reconstructing a symbol or
	/// consulting a layout service.
	/// </summary>
	internal bool MatchesArray(TypeIdentity element, int extent)
	{
		return _kind == Kind.Array && _value == extent && _components[0].Equals(element);
	}

	/// <summary>
	/// Checks the selected slice element without consulting mutable symbols.
	/// </summary>
	internal bool MatchesSlice(TypeIdentity element)
	{
		return _kind == Kind.Slice && _components[0].Equals(element);
	}

	/// <summary>
	/// Checks the raw-pointer pointee independently of safe reference capability.
	/// </summary>
	internal bool MatchesRawPointer(TypeIdentity element)
	{
		return _kind == Kind.RawPointer && _components[0].Equals(element);
	}

	/// <summary>
	/// Validates the referent and access capability of a safe reference key.
	/// </summary>
	internal bool MatchesReference(TypeIdentity referent, bool isMutable)
	{
		return _kind == Kind.Reference && _value == (isMutable ? 1 : 0) && _components[0].Equals(referent);
	}

	private TypeIdentity(Kind kind, long value, IEnumerable<TypeIdentity> components, PackageDeclarationKey? declarationKey = null, TypeUniverse? universe = null)
	{
		_kind = kind;
		_value = value;
		DeclarationKey = declarationKey;
		_components = components.ToArray();
		Universe = universe ?? ResolveUniverse(_components);

		if (kind == Kind.Declaration && Universe is null)
		{
			// Public symbol constructors also support standalone layout fixtures and recovery
			// sentinels. Detached identities are unique but never become durable producer keys.
			_detachedDeclaration = new object();
		}

		IsDependent = kind == Kind.Parameter || _components.Any(component => component.IsDependent);

		var hash = new HashCode();
		hash.Add(kind);
		hash.Add(value);
		hash.Add(Universe);
		hash.Add(_detachedDeclaration);
		foreach (var component in _components)
		{
			hash.Add(component);
		}

		_hashCode = hash.ToHashCode();
	}

	/// <summary>
	/// Allocates a distinct declaration token before any dependent signature or field is resolved.
	/// </summary>
	internal static TypeIdentity NewDeclaration()
	{
		return new TypeIdentity(Kind.Declaration, 0, []);
	}

	internal static TypeIdentity ForDeclaration(TypeUniverse universe, long ordinal, PackageDeclarationKey? declarationKey)
	{
		return new TypeIdentity(Kind.Declaration, ordinal, [], declarationKey, universe);
	}

	/// <summary>
	/// Checks compound key boundaries before interning. Shared primitives and detached
	/// descriptors have no allocated arena index; two different owned arenas must never mix.
	/// </summary>
	private static TypeUniverse? ResolveUniverse(IEnumerable<TypeIdentity> components)
	{
		TypeUniverse? owner = null;
		foreach (var component in components)
		{
			if (component.Universe is not { } universe)
				continue;

			if (owner is not null && !ReferenceEquals(owner, universe))
				throw new InvalidOperationException("A compound type cannot contain handles from different compilation universes.");

			owner = universe;
		}

		return owner;
	}

	private static TypeIdentity InternCompound(Kind kind, long value, TypeIdentity[] components)
	{
		var identity = new TypeIdentity(kind, value, components);
		return identity.Universe is { } universe ? universe.Intern(identity) : identity;
	}

	internal static TypeIdentity ForPrimitive(PrimitiveKind kind)
	{
		return new TypeIdentity(Kind.Primitive, (long)kind, []);
	}

	internal static TypeIdentity Parameter(TypeIdentity owner, int ordinal)
	{
		return InternCompound(Kind.Parameter, ordinal, [owner]);
	}

	internal static TypeIdentity Constructed(TypeIdentity definition, IEnumerable<TypeSymbol> arguments)
	{
		return InternCompound(Kind.Constructed, 0, [definition, .. arguments.Select(argument => argument.Identity)]);
	}

	/// <summary>
	/// Attaches an ordered, structured proof to an instance or requirement identity.
	/// This is an in-process semantic key; witness declaration handles are not exported.
	/// </summary>
	internal static TypeIdentity WithEvidence(TypeIdentity subject, IEnumerable<TypeIdentity> evidence)
	{
		return InternCompound(Kind.Evidence, 0, [subject, .. evidence]);
	}

	internal static TypeIdentity Reference(TypeSymbol referent, bool isMutable)
	{
		return InternCompound(Kind.Reference, isMutable ? 1 : 0, [referent.Identity]);
	}

	internal static TypeIdentity RawPointer(TypeSymbol element)
	{
		return InternCompound(Kind.RawPointer, 0, [element.Identity]);
	}

	internal static TypeIdentity Array(TypeSymbol element, int extent)
	{
		return InternCompound(Kind.Array, extent, [element.Identity]);
	}

	internal static TypeIdentity Slice(TypeSymbol element)
	{
		return InternCompound(Kind.Slice, 0, [element.Identity]);
	}

	/// <summary>
	/// Deterministic developer-facing spelling for bound HIR/MIR inspection. It exposes no
	/// process hash or arena address; declarations without a package key retain their
	/// snapshot-local ordinal so repeated inspection of one snapshot stays stable.
	/// </summary>
	internal string ToDebugString()
	{
		var builder = new StringBuilder();
		AppendDebugString(builder);
		return builder.ToString();
	}

	private void AppendDebugString(StringBuilder builder)
	{
		switch (_kind)
		{
			case Kind.Primitive:
				builder.Append("primitive(").Append(Primitive).Append(')');
				break;
			case Kind.Declaration:
				if (DeclarationKey is { } declaration)
					builder.Append("declaration(").Append(declaration.Module.PackageId).Append('@')
						.Append(declaration.Module.Version).Append(':').Append(declaration.Kind)
						.Append(':').Append(declaration.QualifiedName).Append(')');
				else
					builder.Append("declaration(#").Append(_value).Append(')');
				break;
			case Kind.Parameter:
				builder.Append("parameter(").Append(_components[0].ToDebugString()).Append(',').Append(_value).Append(')');
				break;
			case Kind.Constructed:
				builder.Append("constructed(");
				for (var index = 0; index < _components.Length; index++)
				{
					if (index != 0) builder.Append(',');
					_components[index].AppendDebugString(builder);
				}
				builder.Append(')');
				break;
			case Kind.Reference:
				builder.Append(_value == 0 ? "ref(" : "refvar(").Append(_components[0].ToDebugString()).Append(')');
				break;
			case Kind.RawPointer:
				builder.Append("rawptr(").Append(_components[0].ToDebugString()).Append(')');
				break;
			case Kind.Array:
				builder.Append("array(").Append(_components[0].ToDebugString()).Append(',').Append(_value).Append(')');
				break;
			case Kind.Slice:
				builder.Append("slice(").Append(_components[0].ToDebugString()).Append(')');
				break;
			case Kind.Evidence:
				builder.Append("evidence(");
				for (var index = 0; index < _components.Length; index++)
				{
					if (index != 0) builder.Append(',');
					_components[index].AppendDebugString(builder);
				}
				builder.Append(')');
				break;
		}
	}

	/// <summary>
	/// Encodes a type in the versioned external key domain. A local/generated declaration with
	/// no stable producer identity cannot be exported. Length-prefixed strings avoid delimiter
	/// collisions; all numbers use invariant formatting, never a process hash or allocation ID.
	/// </summary>
	public bool TryGetExternalKey(out string key)
	{
		var builder = new StringBuilder("type-key-v1:");
		if (!AppendExternalKey(builder))
		{
			key = string.Empty;
			return false;
		}

		key = builder.ToString();
		return true;
	}

	private bool AppendExternalKey(StringBuilder builder)
	{
		if (_kind == Kind.Evidence)
			return false;

		AppendNumber(builder, (int)_kind);
		if (_kind == Kind.Declaration)
		{
			if (DeclarationKey is not { } declaration)
				return false;

			AppendString(builder, declaration.Module.PackageId);
			AppendString(builder, declaration.Module.Version);
			AppendNumber(builder, (int)declaration.Kind);
			AppendString(builder, declaration.QualifiedName);
			return true;
		}

		AppendNumber(builder, _value);
		AppendNumber(builder, _components.Length);
		foreach (var component in _components)
		{
			if (!component.AppendExternalKey(builder))
				return false;
		}

		return true;
	}

	private static void AppendNumber(StringBuilder builder, long value)
	{
		builder.Append(value.ToString(CultureInfo.InvariantCulture)).Append(':');
	}

	private static void AppendString(StringBuilder builder, string value)
	{
		AppendNumber(builder, value.Length);
		builder.Append(value);
	}

	public bool Equals(TypeIdentity? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		return other is not null && _kind == other._kind && _value == other._value
			&& ReferenceEquals(Universe, other.Universe)
			&& ReferenceEquals(_detachedDeclaration, other._detachedDeclaration)
			&& _components.SequenceEqual(other._components);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as TypeIdentity);
	}

	public override int GetHashCode()
	{
		return _hashCode;
	}
}
