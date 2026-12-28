using System.Globalization;
using System.Text;

namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Immutable in-process semantic type key. External encoding uses stable producer keys instead
/// of declaration tokens; constructed identities compare their full ordered components.
/// </summary>
public sealed class TypeIdentity : IEquatable<TypeIdentity>
{
	/// <summary>
	/// Discriminates the stored semantic shape of a type identity.
	/// </summary>
	private enum Kind
	{
		/// <summary>
		/// A nominal declaration handle allocated by a binder universe or detached fixture.
		/// </summary>
		Declaration = 1,

		/// <summary>
		/// A generic parameter position owned by a declaration identity.
		/// </summary>
		Parameter = 2,

		/// <summary>
		/// A nominal declaration applied to ordered argument identities.
		/// </summary>
		Constructed = 3,

		/// <summary>
		/// A safe reference to a referent with an access mode.
		/// </summary>
		Reference = 4,

		/// <summary>
		/// A raw pointer to an element identity.
		/// </summary>
		RawPointer = 5,

		/// <summary>
		/// A fixed-size array identity with an element and extent.
		/// </summary>
		Array = 6,

		/// <summary>
		/// A dynamic slice identity with an element identity.
		/// </summary>
		Slice = 7,

		/// <summary>
		/// A built-in primitive category.
		/// </summary>
		Primitive = 8,

		/// <summary>
		/// An instance identity carrying ordered witness evidence.
		/// </summary>
		Evidence = 9,

		/// <summary>
		/// A stable textual evidence token.
		/// </summary>
		Token = 10
	}

	private readonly object? _detachedDeclaration;
	private readonly string? _stableToken;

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

	/// <summary>
	/// True when this key identifies a nominal declaration allocated by a binder universe.
	/// </summary>
	internal bool IsNominalDeclaration => _kind == Kind.Declaration;

	/// <summary>
	/// True when this key carries selected witness evidence around an instance identity.
	/// </summary>
	internal bool IsEvidenceKey => _kind == Kind.Evidence;

	/// <summary>
	/// Pointee identity of a safe reference, or null for every other key kind.
	/// </summary>
	internal TypeIdentity? ReferenceReferent => _kind == Kind.Reference ? _components[0] : null;

	/// <summary>
	/// Whether a safe reference key carries mutable access capability.
	/// </summary>
	internal bool ReferenceIsMutable => _kind == Kind.Reference && _value != 0;

	/// <summary>
	/// Element identity of a raw pointer, array, or slice key, or null otherwise.
	/// </summary>
	internal TypeIdentity? ElementIdentity => _kind is Kind.RawPointer or Kind.Array or Kind.Slice ? _components[0] : null;

	/// <summary>
	/// Declared extent of a fixed-array identity. Non-array keys have no extent.
	/// </summary>
	internal int ArrayExtent => _kind == Kind.Array ? checked((int)_value) : 0;

	/// <summary>
	/// True when this key denotes a raw pointer rather than a safe reference.
	/// </summary>
	internal bool IsRawPointer => _kind == Kind.RawPointer;

	/// <summary>
	/// True when this key denotes a fixed-size array.
	/// </summary>
	internal bool IsArray => _kind == Kind.Array;

	/// <summary>
	/// True when this key denotes a slice.
	/// </summary>
	internal bool IsSlice => _kind == Kind.Slice;

	/// <summary>
	/// Checks the argument of a closed single-parameter nominal application.
	/// The declaration identity remains part of the enclosing type key.
	/// </summary>
	internal bool MatchesSingleTypeArgument(TypeIdentity argument)
	{
		if (ConstructedArity != 1)
			return false;

		return _components[1].Equals(argument);
	}

	/// <summary>
	/// Checks the logical array contract without reconstructing a symbol or
	/// consulting a layout service.
	/// </summary>
	internal bool MatchesArray(TypeIdentity element, int extent)
	{
		if (_kind != Kind.Array)
			return false;

		if (_value != extent)
			return false;

		return _components[0].Equals(element);
	}

	/// <summary>
	/// Checks the selected slice element without consulting mutable symbols.
	/// </summary>
	internal bool MatchesSlice(TypeIdentity element)
	{
		if (_kind != Kind.Slice)
			return false;

		return _components[0].Equals(element);
	}

	/// <summary>
	/// Checks the raw-pointer pointee independently of safe reference capability.
	/// </summary>
	internal bool MatchesRawPointer(TypeIdentity element)
	{
		if (_kind != Kind.RawPointer)
			return false;

		return _components[0].Equals(element);
	}

	/// <summary>
	/// Validates the referent and access capability of a safe reference key.
	/// </summary>
	internal bool MatchesReference(TypeIdentity referent, bool isMutable)
	{
		if (_kind != Kind.Reference)
			return false;

		if (_value != (isMutable ? 1 : 0))
			return false;

		return _components[0].Equals(referent);
	}

	/// <summary>
	/// Initializes an immutable identity, captures its universe, and computes its full semantic hash.
	/// </summary>
	private TypeIdentity(
		Kind kind,
		long value,
		IEnumerable<TypeIdentity> components,
		PackageDeclarationKey? declarationKey = null,
		TypeUniverse? universe = null,
		string? stableToken = null)
	{
		_kind = kind;
		_value = value;
		DeclarationKey = declarationKey;
		_stableToken = stableToken;
		_components = components.ToArray();
		Universe = universe ?? ResolveUniverse(_components);

		if (kind == Kind.Declaration && Universe is null)
		{
			// Public symbol constructors also support standalone layout fixtures and recovery
			// sentinels. Detached identities are unique but never become durable producer keys.
			_detachedDeclaration = new object();
		}

		IsDependent = kind == Kind.Parameter
			|| _components.Any(component => component.IsDependent);

		var hash = new HashCode();
		hash.Add(kind);
		hash.Add(value);
		hash.Add(Universe);
		hash.Add(_detachedDeclaration);
		hash.Add(_stableToken, StringComparer.Ordinal);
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

	/// <summary>
	/// Allocates a declaration token owned by a binder universe with optional stable producer key.
	/// </summary>
	internal static TypeIdentity ForDeclaration(TypeUniverse universe, long ordinal, PackageDeclarationKey? declarationKey, string? stableToken = null)
	{
		return new TypeIdentity(Kind.Declaration, ordinal, [], declarationKey, universe, stableToken);
	}

	/// <summary>
	/// Interns a stable textual evidence component without exposing a snapshot-local ordinal.
	/// Token equality is textual, so keys built from them survive package and tooling roundtrips.
	/// </summary>
	internal static TypeIdentity ForStableToken(string token)
	{
		if (string.IsNullOrEmpty(token))
			throw new ArgumentException("A stable token cannot be empty.", nameof(token));

		return new TypeIdentity(Kind.Token, 0, [], stableToken: token);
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
			{
				throw new InvalidOperationException("A compound type cannot contain handles from different compilation universes.");
			}

			owner = universe;
		}

		return owner;
	}

	/// <summary>
	/// Creates a compound identity and interns it when the components belong to a binder universe.
	/// </summary>
	private static TypeIdentity InternCompound(Kind kind, long value, TypeIdentity[] components)
	{
		var identity = new TypeIdentity(kind, value, components);
		if (identity.Universe is { } universe)
			return universe.Intern(identity);

		return identity;
	}

	/// <summary>
	/// Creates the identity key of a built-in primitive category.
	/// </summary>
	internal static TypeIdentity ForPrimitive(PrimitiveKind kind)
	{
		return new TypeIdentity(Kind.Primitive, (long)kind, []);
	}

	/// <summary>
	/// Creates the identity of a generic parameter at a declaration-owned ordinal.
	/// </summary>
	internal static TypeIdentity Parameter(TypeIdentity owner, int ordinal)
	{
		return InternCompound(Kind.Parameter, ordinal, [owner]);
	}

	/// <summary>
	/// Creates the identity of a nominal declaration applied to ordered type arguments.
	/// </summary>
	internal static TypeIdentity Constructed(TypeIdentity definition, IEnumerable<TypeSymbol> arguments)
	{
		var argumentIdentities = arguments
			.Select(argument => argument.Identity)
			.ToArray();

		return InternCompound(Kind.Constructed, 0, [definition, .. argumentIdentities]);
	}

	/// <summary>
	/// Attaches an ordered, structured proof to an instance or requirement identity.
	/// This is an in-process semantic key; witness declaration handles are not exported.
	/// </summary>
	internal static TypeIdentity WithEvidence(TypeIdentity subject, IEnumerable<TypeIdentity> evidence)
	{
		return InternCompound(Kind.Evidence, 0, [subject, .. evidence]);
	}

	/// <summary>
	/// Creates the identity of a safe reference with the requested mutability capability.
	/// </summary>
	internal static TypeIdentity Reference(TypeSymbol referent, bool isMutable)
	{
		return InternCompound(Kind.Reference, isMutable ? 1 : 0, [referent.Identity]);
	}

	/// <summary>
	/// Creates the identity of a raw pointer to the given element type.
	/// </summary>
	internal static TypeIdentity RawPointer(TypeSymbol element)
	{
		return InternCompound(Kind.RawPointer, 0, [element.Identity]);
	}

	/// <summary>
	/// Creates the identity of a fixed-size array with the given element and extent.
	/// </summary>
	internal static TypeIdentity Array(TypeSymbol element, int extent)
	{
		return InternCompound(Kind.Array, extent, [element.Identity]);
	}

	/// <summary>
	/// Creates the identity of a dynamic slice with the given element type.
	/// </summary>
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

	/// <summary>
	/// Projects stable human-readable evidence components for tooling display. Only producer-stable
	/// tokens and declaration names are exposed; arena ordinals never become presentation text.
	/// </summary>
	internal IReadOnlyList<string> GetEvidenceDisplayTerms()
	{
		var terms = new List<string>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		CollectEvidenceDisplayTerms(this, terms, seen);

		return terms;
	}

	/// <summary>
	/// Collects stable display terms from token and declaration components while filtering duplicates.
	/// </summary>
	private static void CollectEvidenceDisplayTerms(TypeIdentity identity, List<string> terms, HashSet<string> seen)
	{
		if (identity._kind == Kind.Token && identity._stableToken is { Length: > 0 } token)
		{
			if (IsDisplayTermToken(token))
			{
				if (seen.Add(token))
				{
					terms.Add(token);
				}
			}

			return;
		}

		if (identity._kind == Kind.Declaration)
		{
			var name = identity.DeclarationKey?.QualifiedName ?? identity._stableToken;
			if (!string.IsNullOrWhiteSpace(name))
			{
				if (seen.Add(name))
				{
					terms.Add(name);
				}
			}

			return;
		}

		foreach (var component in identity._components)
		{
			CollectEvidenceDisplayTerms(component, terms, seen);
		}
	}

	/// <summary>
	/// Checks whether a stable token carries a tooling-visible evidence prefix.
	/// </summary>
	private static bool IsDisplayTermToken(string token)
	{
		if (token.StartsWith("requirement:", StringComparison.Ordinal))
			return true;

		return token.StartsWith("member:", StringComparison.Ordinal);
	}

	/// <summary>
	/// Appends a deterministic diagnostic spelling for this identity without exposing arena addresses.
	/// </summary>
	private void AppendDebugString(StringBuilder builder)
	{
		switch (_kind)
		{
			case Kind.Primitive:
				builder.Append("primitive(").Append(Primitive).Append(')');
				break;

			case Kind.Declaration:
				AppendDeclarationDebugString(builder);
				break;

			case Kind.Parameter:
				builder.Append("parameter(").Append(_components[0].ToDebugString()).Append(',').Append(_value).Append(')');
				break;

			case Kind.Constructed:
				AppendComponentListDebugString(builder, "constructed(");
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

			case Kind.Token:
				builder.Append("token(").Append(_stableToken).Append(')');
				break;

			case Kind.Evidence:
				AppendComponentListDebugString(builder, "evidence(");
				break;
		}
	}

	/// <summary>
	/// Appends the debug spelling of a declaration with its package identity or detached ordinal.
	/// </summary>
	private void AppendDeclarationDebugString(StringBuilder builder)
	{
		if (DeclarationKey is { } declaration)
		{
			builder.Append("declaration(").Append(declaration.Module.PackageId).Append('@')
				.Append(declaration.Module.Version).Append(':').Append(declaration.Kind)
				.Append(':').Append(declaration.QualifiedName).Append(')');

			return;
		}

		builder.Append("declaration(#").Append(_value).Append(')');
	}

	/// <summary>
	/// Appends a comma-delimited child component list in the debug spelling.
	/// </summary>
	private void AppendComponentListDebugString(StringBuilder builder, string prefix)
	{
		builder.Append(prefix);
		for (var index = 0; index < _components.Length; index++)
		{
			if (index != 0)
			{
				builder.Append(',');
			}

			_components[index].AppendDebugString(builder);
		}

		builder.Append(')');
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

	/// <summary>
	/// Appends the versioned external key body for this identity, failing for non-exportable declarations.
	/// </summary>
	private bool AppendExternalKey(StringBuilder builder)
	{
		AppendNumber(builder, (int)_kind);

		if (_kind == Kind.Token)
		{
			if (_stableToken is not { Length: > 0 } token)
				return false;

			AppendString(builder, token);

			return true;
		}

		if (_kind == Kind.Declaration)
		{
			if (DeclarationKey is { } declaration)
			{
				AppendString(builder, declaration.Module.PackageId);
				AppendString(builder, declaration.Module.Version);
				AppendNumber(builder, (int)declaration.Kind);
				AppendString(builder, declaration.QualifiedName);

				return true;
			}

			if (_stableToken is not { Length: > 0 } stable)
				return false;

			AppendString(builder, "@stable");
			AppendString(builder, stable);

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

	/// <summary>
	/// Appends a length-prefixed invariant number to the external key builder.
	/// </summary>
	private static void AppendNumber(StringBuilder builder, long value)
	{
		builder.Append(value.ToString(CultureInfo.InvariantCulture)).Append(':');
	}

	/// <summary>
	/// Appends a length-prefixed string to the external key builder.
	/// </summary>
	private static void AppendString(StringBuilder builder, string value)
	{
		AppendNumber(builder, value.Length);
		builder.Append(value);
	}

	/// <summary>
	/// Compares two type identities by full semantic key equality.
	/// </summary>
	public bool Equals(TypeIdentity? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		if (other is null)
			return false;

		if (_kind != other._kind || _value != other._value)
			return false;

		if (!ReferenceEquals(Universe, other.Universe))
			return false;

		if (!ReferenceEquals(_detachedDeclaration, other._detachedDeclaration))
			return false;

		if (!string.Equals(_stableToken, other._stableToken, StringComparison.Ordinal))
			return false;

		return _components.SequenceEqual(other._components);
	}

	/// <summary>
	/// Validates an external key produced by <see cref="TryGetExternalKey"/> without allocating
	/// a binder universe. Metadata readers use this to reject malformed or hand-written keys.
	/// </summary>
	public static bool TryValidateExternalKey(string? key, out string? error)
	{
		error = null;
		if (string.IsNullOrEmpty(key))
		{
			error = "The external type key is empty.";

			return false;
		}

		const string prefix = "type-key-v1:";
		if (!key.StartsWith(prefix, StringComparison.Ordinal))
		{
			error = "The external type key has an unsupported version prefix.";

			return false;
		}

		var position = prefix.Length;
		if (!ReadKind(key, ref position, out var kind, out error))
			return false;

		if (!ReadNodeBody(key, ref position, kind, out error))
			return false;

		if (position != key.Length)
		{
			error = "The external type key has trailing data.";

			return false;
		}

		return true;
	}

	/// <summary>
	/// Parses one external key node body and validates its kind-specific payload shape.
	/// </summary>
	private static bool ReadNodeBody(string text, ref int position, int kind, out string? error)
	{
		error = null;
		if (kind is < 1 or > 10)
		{
			error = "The external type key has an unknown kind.";

			return false;
		}

		if (kind == 10)
			return ReadNonEmptyString(text, ref position, out error);

		if (kind == 1)
		{
			if (!ReadString(text, ref position, out var first, out error))
				return false;

			if (string.Equals(first, "@stable", StringComparison.Ordinal))
				return ReadNonEmptyString(text, ref position, out error);

			if (first.Length == 0)
			{
				error = "The declaration package identifier is empty.";

				return false;
			}

			if (!ReadString(text, ref position, out _, out error))
				return false;

			if (!ReadNumber(text, ref position, out _, out error))
				return false;

			return ReadNonEmptyString(text, ref position, out error);
		}

		if (!ReadNumber(text, ref position, out _, out error))
			return false;

		if (!ReadNumber(text, ref position, out var count, out error))
			return false;

		if (count < 0 || count > 100000)
			return false;

		for (var index = 0; index < count; index++)
		{
			if (!ReadKind(text, ref position, out var childKind, out error))
				return false;

			if (!ReadNodeBody(text, ref position, childKind, out error))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Reads the numeric kind field of an external node and rejects malformed numbers.
	/// </summary>
	private static bool ReadKind(string text, ref int position, out int kind, out string? error)
	{
		if (!ReadNumber(text, ref position, out var value, out error))
		{
			kind = 0;

			return false;
		}

		kind = (int)value;

		return true;
	}

	/// <summary>
	/// Reads a colon-terminated invariant integer using the current key position.
	/// </summary>
	private static bool ReadNumber(string text, ref int position, out long value, out string? error)
	{
		error = null;
		var separator = text.IndexOf(':', position);
		if (separator <= position)
		{
			value = 0;
			error = "The external type key has a malformed number.";

			return false;
		}

		var slice = text[position..separator];
		if (!long.TryParse(slice, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
		{
			error = "The external type key has a malformed number.";

			return false;
		}

		position = separator + 1;

		return true;
	}

	/// <summary>
	/// Reads a length-prefixed string payload from the external key and advances the position.
	/// </summary>
	private static bool ReadString(string text, ref int position, out string value, out string? error)
	{
		if (!ReadNumber(text, ref position, out var length, out error))
		{
			value = string.Empty;

			return false;
		}

		if (length < 0 || length > int.MaxValue)
		{
			value = string.Empty;

			return false;
		}

		if (length > text.Length - position)
		{
			value = string.Empty;
			error = "The external type key has a truncated string.";

			return false;
		}

		value = text.Substring(position, (int)length);
		position += (int)length;

		return true;
	}

	/// <summary>
	/// Reads a length-prefixed string and requires the payload to be non-empty.
	/// </summary>
	private static bool ReadNonEmptyString(string text, ref int position, out string? error)
	{
		if (!ReadString(text, ref position, out var value, out error))
			return false;

		if (value.Length == 0)
		{
			error = "The external type key has an empty required identifier.";

			return false;
		}

		return true;
	}

	/// <summary>
	/// Checks semantic identity equality against an arbitrary object.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return Equals(obj as TypeIdentity);
	}

	/// <summary>
	/// Returns the cached full semantic hash code of this identity.
	/// </summary>
	public override int GetHashCode()
	{
		return _hashCode;
	}
}
