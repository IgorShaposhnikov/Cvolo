namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Immutable in-process semantic type key. Declaration tokens are never serialized; constructed
/// keys compare their full ordered components, independently of spelling or completed storage.
/// </summary>
public sealed class TypeIdentity : IEquatable<TypeIdentity>
{
	private enum Kind
	{
		Declaration,
		Parameter,
		Constructed,
		Reference,
		RawPointer,
		Array,
		Slice
	}

	private static long _nextDeclaration;
	private readonly Kind _kind;
	private readonly long _value;
	private readonly TypeIdentity[] _components;
	private readonly int _hashCode;

	/// <summary>
	/// True when the key contains a generic parameter, even when that parameter is not stored in any field.
	/// </summary>
	internal bool IsDependent { get; }

	private TypeIdentity(Kind kind, long value, IEnumerable<TypeIdentity> components)
	{
		_kind = kind;
		_value = value;
		_components = components.ToArray();
		IsDependent = kind == Kind.Parameter || _components.Any(component => component.IsDependent);

		var hash = new HashCode();
		hash.Add(kind);
		hash.Add(value);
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
		return new TypeIdentity(Kind.Declaration, Interlocked.Increment(ref _nextDeclaration), []);
	}

	internal static TypeIdentity Parameter(TypeIdentity owner, int ordinal)
	{
		return new TypeIdentity(Kind.Parameter, ordinal, [owner]);
	}

	internal static TypeIdentity Constructed(TypeIdentity definition, IEnumerable<TypeSymbol> arguments)
	{
		return new TypeIdentity(Kind.Constructed, 0, [definition, .. arguments.Select(argument => argument.Identity)]);
	}

	internal static TypeIdentity Reference(TypeSymbol referent, bool isMutable)
	{
		return new TypeIdentity(Kind.Reference, isMutable ? 1 : 0, [referent.Identity]);
	}

	internal static TypeIdentity RawPointer(TypeSymbol element)
	{
		return new TypeIdentity(Kind.RawPointer, 0, [element.Identity]);
	}

	internal static TypeIdentity Array(TypeSymbol element, int extent)
	{
		return new TypeIdentity(Kind.Array, extent, [element.Identity]);
	}

	internal static TypeIdentity Slice(TypeSymbol element)
	{
		return new TypeIdentity(Kind.Slice, 0, [element.Identity]);
	}

	public bool Equals(TypeIdentity? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		return other is not null && _kind == other._kind && _value == other._value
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
