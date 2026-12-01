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
		Primitive = 8
	}

	private static long _nextDeclaration;
	private readonly Kind _kind;
	private readonly long _value;
	private readonly TypeIdentity[] _components;
	private readonly int _hashCode;

	/// <summary>
	/// The stable defining key, when this declaration belongs to an identified package module.
	/// This is not an in-process arena handle and does not bind the artifact implementation.
	/// </summary>
	public PackageDeclarationKey? DeclarationKey { get; }

	internal PrimitiveKind Primitive => _kind == Kind.Primitive ? (PrimitiveKind)_value : PrimitiveKind.None;

	/// <summary>
	/// True when the key contains a generic parameter, even when that parameter is not stored in any field.
	/// </summary>
	internal bool IsDependent { get; }

	private TypeIdentity(Kind kind, long value, IEnumerable<TypeIdentity> components, PackageDeclarationKey? declarationKey = null)
	{
		_kind = kind;
		_value = value;
		DeclarationKey = declarationKey;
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
	internal static TypeIdentity NewDeclaration(PackageDeclarationKey? declarationKey = null)
	{
		return new TypeIdentity(Kind.Declaration, Interlocked.Increment(ref _nextDeclaration), [], declarationKey);
	}

	internal static TypeIdentity ForPrimitive(PrimitiveKind kind)
	{
		return new TypeIdentity(Kind.Primitive, (long)kind, []);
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
