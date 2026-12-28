namespace Cvolo.Analysis.Builtins;

/// <summary>
/// Identifies each builtin declaration recognized by the compiler.
/// </summary>
public enum BuiltinId
{
	/// <summary>
	/// Default value that represents an unrecognized builtin identifier.
	/// </summary>
	Unknown = 0,
	/// <summary>
	/// Compile-time sizeof builtin returning the layout size as a nuint.
	/// </summary>
	SizeOf,
	/// <summary>
	/// Compile-time alignof builtin returning the layout alignment as a nuint.
	/// </summary>
	AlignOf,
	/// <summary>
	/// Compile-time offsetof builtin returning a field offset as a nuint.
	/// </summary>
	OffsetOf,
	/// <summary>
	/// Compiler-provided runtime type representation struct.
	/// </summary>
	Type,
	/// <summary>
	/// Compiler-provided runtime formatter struct.
	/// </summary>
	Formatter,
	/// <summary>
	/// Marks a function body as an unsafe context.
	/// </summary>
	UnsafeBodyAttribute,
	/// <summary>
	/// Promises that annotated pointers and references do not alias; violating the promise is undefined behavior.
	/// </summary>
	NoAliasAttribute,
	/// <summary>
	/// Suppresses a named warning family for the annotated declaration.
	/// </summary>
	SuppressWarningAttribute,
	/// <summary>
	/// Marks an enum as a bit-flag set.
	/// </summary>
	FlagsAttribute,
	/// <summary>
	/// Marks a union or enum as open to future variants.
	/// </summary>
	NonExhaustiveAttribute,
	/// <summary>
	/// Requires explicit ref or refvar access to fields of the annotated struct.
	/// </summary>
	StrictMutabilityAttribute,
	/// <summary>
	/// Maps a function declaration to a compiler intrinsic for the target.
	/// </summary>
	IntrinsicAttribute,
	/// <summary>
	/// Warns when a value of the annotated type or return type is ignored.
	/// </summary>
	MustUseAttribute,
	/// <summary>
	/// Marks a type as a catchable error payload.
	/// </summary>
	ErrorAttribute,
	/// <summary>
	/// Marks a union as an Ok/Err result shape for try and catch handling.
	/// </summary>
	ResultAttribute,
	/// <summary>
	/// Hints that calls to the annotated function should be inlined.
	/// </summary>
	InlineAttribute,
	/// <summary>
	/// Prevents calls to the annotated function from being inlined.
	/// </summary>
	NeverInlineAttribute,
	/// <summary>
	/// Names target-specific native libraries for an extern declaration block.
	/// </summary>
	LibraryImportAttribute,
	/// <summary>
	/// Overrides the native symbol imported by an extern declaration.
	/// </summary>
	ImportNameAttribute,
	/// <summary>
	/// Sets the exported symbol name of a declaration.
	/// </summary>
	ExposeNameAttribute,
	/// <summary>
	/// Preserves source field order and natural alignment for the annotated type.
	/// </summary>
	SequentialLayoutAttribute,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for string values.
	/// </summary>
	FormatterWriteString,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for int values.
	/// </summary>
	FormatterWriteInt,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for float values.
	/// </summary>
	FormatterWriteFloat,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for double values.
	/// </summary>
	FormatterWriteDouble,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for nint values.
	/// </summary>
	FormatterWriteNint,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for nuint values.
	/// </summary>
	FormatterWriteNuint,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for bool values.
	/// </summary>
	FormatterWriteBool,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for char values.
	/// </summary>
	FormatterWriteChar,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for nchar values.
	/// </summary>
	FormatterWriteNchar,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for byte values.
	/// </summary>
	FormatterWriteByte,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for sbyte values.
	/// </summary>
	FormatterWriteSbyte,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for short values.
	/// </summary>
	FormatterWriteShort,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for ushort values.
	/// </summary>
	FormatterWriteUshort,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for uint values.
	/// </summary>
	FormatterWriteUint,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for long values.
	/// </summary>
	FormatterWriteLong,
	/// <summary>
	/// Compiler-lowered Formatter.Write overload for ulong values.
	/// </summary>
	FormatterWriteUlong
}

/// <summary>
/// Specifies how the compiler realizes a builtin declaration.
/// </summary>
public enum BuiltinImplementationPolicy
{
	/// <summary>
	/// Builtin exists only during compile-time analysis and has no runtime implementation.
	/// </summary>
	CompileTimeOnly,
	/// <summary>
	/// Builtin call is evaluated at compile time and replaced with a constant value.
	/// </summary>
	ConstantFolded,
	/// <summary>
	/// Builtin call is rewritten by the compiler into lowered operations or runtime calls.
	/// </summary>
	CompilerLowered,
	/// <summary>
	/// Builtin is represented by a compiler-provided runtime type.
	/// </summary>
	RuntimeType,
	/// <summary>
	/// Builtin call is emitted as a target-specific backend intrinsic.
	/// </summary>
	BackendIntrinsic
}

/// <summary>
/// Identifies the declaration form exposed by a builtin.
/// </summary>
public enum BuiltinDeclarationKind
{
	/// <summary>
	/// Builtin is declared as a callable function.
	/// </summary>
	Function,
	/// <summary>
	/// Builtin is declared as a struct type.
	/// </summary>
	Struct,
	/// <summary>
	/// Builtin is declared as a union type.
	/// </summary>
	Union,
	/// <summary>
	/// Builtin is declared as an enum type.
	/// </summary>
	Enum
}

/// <summary>
/// Describes one named builtin declaration recognized by name resolution.
/// </summary>
/// <param name="Id">
/// Stable identifier assigned to the builtin for analysis and lowering.
/// </param>
/// <param name="Name">
/// Source-visible spelling matched by the catalog.
/// </param>
/// <param name="Kind">
/// Declaration form presented to semantic analysis.
/// </param>
/// <param name="Policy">
/// Implementation strategy that determines how the compiler realizes the builtin.
/// </param>
public sealed record BuiltinEntry(
	BuiltinId Id,
	string Name,
	BuiltinDeclarationKind Kind,
	BuiltinImplementationPolicy Policy);

/// <summary>
/// Represents the structural identity of a source-declared builtin extension method.
/// Parameter names are not part of the identity; receiver, method name, return type,
/// parameter types, and generic arity are.
/// </summary>
public sealed record BuiltinExtensionSignature
{
	/// <summary>
	/// Creates a structural signature from its type names and generic arity.
	/// </summary>
	/// <param name="receiver">
	/// Name of the receiver type that declares the extension method.
	/// </param>
	/// <param name="name">
	/// Extension method name from the source declaration.
	/// </param>
	/// <param name="returnType">
	/// Source-level return type name.
	/// </param>
	/// <param name="parameterTypes">
	/// Source-level parameter type names in declaration order; copied into a read-only list.
	/// </param>
	/// <param name="genericArity">
	/// Number of generic type parameters declared by the method; zero for a non-generic method.
	/// </param>
	public BuiltinExtensionSignature(
		string receiver,
		string name,
		string returnType,
		IReadOnlyList<string> parameterTypes,
		int genericArity)
	{
		Receiver = receiver;
		Name = name;
		ReturnType = returnType;
		ParameterTypes = Array.AsReadOnly(parameterTypes.ToArray());
		GenericArity = genericArity;
	}

	/// <summary>
	/// Gets the receiver type name compared ordinally as part of the structural identity.
	/// </summary>
	public string Receiver { get; }
	/// <summary>
	/// Gets the method name compared ordinally as part of the structural identity.
	/// </summary>
	public string Name { get; }
	/// <summary>
	/// Gets the return type name compared ordinally as part of the structural identity.
	/// </summary>
	public string ReturnType { get; }
	/// <summary>
	/// Gets the parameter type names in declaration order, compared ordinally.
	/// </summary>
	public IReadOnlyList<string> ParameterTypes { get; }
	/// <summary>
	/// Gets the number of generic type parameters; zero indicates a non-generic method.
	/// </summary>
	public int GenericArity { get; }
	/// <summary>
	/// Gets a human-readable form of the signature including generic arity, parameter types,
	/// and return type.
	/// </summary>
	public string DisplayText
	{
		get
		{
			if (GenericArity == 0)
			{
				return $"{Receiver}.{Name}({string.Join(", ", ParameterTypes)}) -> {ReturnType}";
			}

			return $"{Receiver}.{Name}<{new string(',', GenericArity - 1)}>({string.Join(", ", ParameterTypes)}) -> {ReturnType}";
		}
	}

	/// <summary>
	/// Determines whether another signature has the same structural identity.
	/// </summary>
	/// <param name="other">
	/// Signature to compare with this instance.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when all structural identity components match; otherwise <see langword="false"/>.
	/// </returns>
	public bool Equals(BuiltinExtensionSignature? other)
	{
		if (ReferenceEquals(this, other))
		{
			return true;
		}

		if (other is null)
		{
			return false;
		}

		if (!string.Equals(Receiver, other.Receiver, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(Name, other.Name, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(ReturnType, other.ReturnType, StringComparison.Ordinal))
		{
			return false;
		}

		if (GenericArity != other.GenericArity)
		{
			return false;
		}

		return ParameterTypes.SequenceEqual(other.ParameterTypes, StringComparer.Ordinal);
	}

	/// <summary>
	/// Computes an ordinal hash code over the structural identity components.
	/// </summary>
	/// <returns>
	/// Hash code consistent with <see cref="Equals(BuiltinExtensionSignature)"/>.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(Receiver, StringComparer.Ordinal);
		hash.Add(Name, StringComparer.Ordinal);
		hash.Add(ReturnType, StringComparer.Ordinal);
		hash.Add(GenericArity);

		foreach (var parameterType in ParameterTypes)
		{
			hash.Add(parameterType, StringComparer.Ordinal);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// Describes a builtin extension method and the implementation policy used for its calls.
/// </summary>
/// <param name="Id">
/// Builtin identifier assigned to the extension method.
/// </param>
/// <param name="Receiver">
/// Receiver type name used in the structural signature.
/// </param>
/// <param name="Name">
/// Extension method name used in the structural signature.
/// </param>
/// <param name="ReturnType">
/// Source-level return type name used in the structural signature.
/// </param>
/// <param name="ParameterTypes">
/// Source-level parameter type names in declaration order.
/// </param>
/// <param name="GenericArity">
/// Number of generic type parameters; zero for a non-generic method.
/// </param>
/// <param name="Policy">
/// Implementation strategy used when calls to the extension method are lowered.
/// </param>
public sealed record BuiltinExtensionEntry(
	BuiltinId Id,
	string Receiver,
	string Name,
	string ReturnType,
	IReadOnlyList<string> ParameterTypes,
	int GenericArity,
	BuiltinImplementationPolicy Policy)
{
	/// <summary>
	/// Gets the structural signature built from the entry's receiver, method name, return type,
	/// parameter types, and generic arity.
	/// </summary>
	public BuiltinExtensionSignature Signature
	{
		get => new(Receiver, Name, ReturnType, ParameterTypes, GenericArity);
	}
}

/// <summary>
/// Looks up builtin declarations and builtin extension methods recognized by the compiler.
/// </summary>
public static class BuiltinCatalog
{
	// Maps source-visible builtin names to their declaration metadata.
	private static readonly Dictionary<string, BuiltinEntry> _entriesByName = new(StringComparer.Ordinal)
	{
		["sizeof"] = new(BuiltinId.SizeOf, "sizeof", BuiltinDeclarationKind.Function, BuiltinImplementationPolicy.ConstantFolded),
		["alignof"] = new(BuiltinId.AlignOf, "alignof", BuiltinDeclarationKind.Function, BuiltinImplementationPolicy.ConstantFolded),
		["offsetof"] = new(BuiltinId.OffsetOf, "offsetof", BuiltinDeclarationKind.Function, BuiltinImplementationPolicy.ConstantFolded),
		["Type"] = new(BuiltinId.Type, "Type", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.RuntimeType),
		["Formatter"] = new(BuiltinId.Formatter, "Formatter", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.RuntimeType),
		["UnsafeBodyAttribute"] = new(BuiltinId.UnsafeBodyAttribute, "UnsafeBodyAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["NoAliasAttribute"] = new(BuiltinId.NoAliasAttribute, "NoAliasAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["SuppressWarningAttribute"] = new(BuiltinId.SuppressWarningAttribute, "SuppressWarningAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["FlagsAttribute"] = new(BuiltinId.FlagsAttribute, "FlagsAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["NonExhaustiveAttribute"] = new(BuiltinId.NonExhaustiveAttribute, "NonExhaustiveAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["StrictMutabilityAttribute"] = new(BuiltinId.StrictMutabilityAttribute, "StrictMutabilityAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["IntrinsicAttribute"] = new(BuiltinId.IntrinsicAttribute, "IntrinsicAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["MustUseAttribute"] = new(BuiltinId.MustUseAttribute, "MustUseAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["ErrorAttribute"] = new(BuiltinId.ErrorAttribute, "ErrorAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["ResultAttribute"] = new(BuiltinId.ResultAttribute, "ResultAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["InlineAttribute"] = new(BuiltinId.InlineAttribute, "InlineAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["NeverInlineAttribute"] = new(BuiltinId.NeverInlineAttribute, "NeverInlineAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["LibraryImportAttribute"] = new(BuiltinId.LibraryImportAttribute, "LibraryImportAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["ImportNameAttribute"] = new(BuiltinId.ImportNameAttribute, "ImportNameAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["ExposeNameAttribute"] = new(BuiltinId.ExposeNameAttribute, "ExposeNameAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly),
		["SequentialLayoutAttribute"] = new(BuiltinId.SequentialLayoutAttribute, "SequentialLayoutAttribute", BuiltinDeclarationKind.Struct, BuiltinImplementationPolicy.CompileTimeOnly)
	};

	// Contains every compiler-lowered Formatter.Write extension method in catalog order.
	private static readonly BuiltinExtensionEntry[] _extensionEntries =
	[
		CreateExtension(BuiltinId.FormatterWriteString, "Formatter", "Write", "void", ["string"]),
		CreateExtension(BuiltinId.FormatterWriteInt, "Formatter", "Write", "void", ["int"]),
		CreateExtension(BuiltinId.FormatterWriteFloat, "Formatter", "Write", "void", ["float"]),
		CreateExtension(BuiltinId.FormatterWriteDouble, "Formatter", "Write", "void", ["double"]),
		CreateExtension(BuiltinId.FormatterWriteNint, "Formatter", "Write", "void", ["nint"]),
		CreateExtension(BuiltinId.FormatterWriteNuint, "Formatter", "Write", "void", ["nuint"]),
		CreateExtension(BuiltinId.FormatterWriteBool, "Formatter", "Write", "void", ["bool"]),
		CreateExtension(BuiltinId.FormatterWriteChar, "Formatter", "Write", "void", ["char"]),
		CreateExtension(BuiltinId.FormatterWriteNchar, "Formatter", "Write", "void", ["nchar"]),
		CreateExtension(BuiltinId.FormatterWriteByte, "Formatter", "Write", "void", ["byte"]),
		CreateExtension(BuiltinId.FormatterWriteSbyte, "Formatter", "Write", "void", ["sbyte"]),
		CreateExtension(BuiltinId.FormatterWriteShort, "Formatter", "Write", "void", ["short"]),
		CreateExtension(BuiltinId.FormatterWriteUshort, "Formatter", "Write", "void", ["ushort"]),
		CreateExtension(BuiltinId.FormatterWriteUint, "Formatter", "Write", "void", ["uint"]),
		CreateExtension(BuiltinId.FormatterWriteLong, "Formatter", "Write", "void", ["long"]),
		CreateExtension(BuiltinId.FormatterWriteUlong, "Formatter", "Write", "void", ["ulong"])
	];

	// Exposes the extension entries as a read-only collection that callers cannot mutate.
	private static readonly IReadOnlyCollection<BuiltinExtensionEntry> _allExtensions = Array.AsReadOnly(_extensionEntries);

	// Indexes extension methods by structural signature for overload lookup.
	private static readonly Dictionary<BuiltinExtensionSignature, BuiltinExtensionEntry> _extensionsBySignature =
		_extensionEntries.ToDictionary(extensionEntry => extensionEntry.Signature);

	// Indexes extension methods by builtin identifier for direct lookup.
	private static readonly Dictionary<BuiltinId, BuiltinExtensionEntry> _extensionsById = 		_extensionEntries.ToDictionary(extensionEntry => extensionEntry.Id);

	/// <summary>
	/// Creates a builtin extension entry for a compiler-lowered Formatter.Write overload.
	/// The entry fixes generic arity at zero and copies the parameter type names into a read-only list.
	/// </summary>
	/// <returns>
	/// A new builtin extension entry using the compiler-lowered implementation policy.
	/// </returns>
	private static BuiltinExtensionEntry CreateExtension(
		BuiltinId id,
		string receiver,
		string name,
		string returnType,
		IReadOnlyList<string> parameterTypes)
	{
		return new BuiltinExtensionEntry(
			id,
			receiver,
			name,
			returnType,
			Array.AsReadOnly(parameterTypes.ToArray()),
			0,
			BuiltinImplementationPolicy.CompilerLowered);
	}

	/// <summary>
	/// Looks up a named builtin declaration by its source-visible name.
	/// </summary>
	/// <param name="name">
	/// Source-visible builtin name matched with ordinal comparison.
	/// </param>
	/// <param name="entry">
	/// Receives the matching builtin entry when found; otherwise, the default value.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a builtin declaration with the specified name exists; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryGet(string name, out BuiltinEntry entry)
	{
		return _entriesByName.TryGetValue(name, out entry!);
	}

	/// <summary>
	/// Gets read-only access to all known builtin declarations.
	/// </summary>
	public static IReadOnlyCollection<BuiltinEntry> All
	{
		get => _entriesByName.Values;
	}

	/// <summary>
	/// Looks up a builtin extension method by its structural signature.
	/// </summary>
	/// <param name="signature">
	/// Structural signature whose receiver, method name, return type, parameter types, and generic arity must match.
	/// </param>
	/// <param name="entry">
	/// Receives the matching extension entry when found; otherwise, the default value.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an extension method with the specified signature exists; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryGetExtension(BuiltinExtensionSignature signature, out BuiltinExtensionEntry entry)
	{
		return _extensionsBySignature.TryGetValue(signature, out entry!);
	}

	/// <summary>
	/// Looks up a builtin extension method by its builtin identifier.
	/// </summary>
	/// <param name="id">
	/// Builtin identifier of the extension method; non-extension builtin identifiers return <see langword="false"/>.
	/// </param>
	/// <param name="entry">
	/// Receives the matching extension entry when found; otherwise, the default value.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when an extension method with the specified identifier exists; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryGetExtension(BuiltinId id, out BuiltinExtensionEntry entry)
	{
		return _extensionsById.TryGetValue(id, out entry!);
	}

	/// <summary>
	/// Gets read-only access to all known builtin extension methods.
	/// </summary>
	public static IReadOnlyCollection<BuiltinExtensionEntry> AllExtensions
	{
		get => _allExtensions;
	}
}
