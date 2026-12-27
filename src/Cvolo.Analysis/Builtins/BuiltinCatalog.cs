namespace Cvolo.Analysis.Builtins;

public enum BuiltinId
{
	Unknown = 0,
	SizeOf,
	AlignOf,
	OffsetOf,
	Type,
	Formatter,
	UnsafeBodyAttribute,
	NoAliasAttribute,
	SuppressWarningAttribute,
	FlagsAttribute,
	NonExhaustiveAttribute,
	StrictMutabilityAttribute,
	IntrinsicAttribute,
	MustUseAttribute,
	ErrorAttribute,
	ResultAttribute,
	InlineAttribute,
	NeverInlineAttribute,
	LibraryImportAttribute,
	ImportNameAttribute,
	ExposeNameAttribute,
	SequentialLayoutAttribute,
	FormatterWriteString,
	FormatterWriteInt,
	FormatterWriteFloat,
	FormatterWriteDouble,
	FormatterWriteNint,
	FormatterWriteNuint,
	FormatterWriteBool,
	FormatterWriteChar,
	FormatterWriteNchar,
	FormatterWriteByte,
	FormatterWriteSbyte,
	FormatterWriteShort,
	FormatterWriteUshort,
	FormatterWriteUint,
	FormatterWriteLong,
	FormatterWriteUlong
}

public enum BuiltinImplementationPolicy
{
	CompileTimeOnly,
	ConstantFolded,
	CompilerLowered,
	RuntimeType,
	BackendIntrinsic
}

public enum BuiltinDeclarationKind
{
	Function,
	Struct,
	Union,
	Enum
}

public sealed record BuiltinEntry(BuiltinId Id, string Name, BuiltinDeclarationKind Kind, BuiltinImplementationPolicy Policy);

/// <summary>
/// Structural identity for a source-declared builtin extension method. Parameter names are not part
/// of the identity; receiver, method name, return type, parameter types, and generic arity are.
/// </summary>
public sealed record BuiltinExtensionSignature
{
	public BuiltinExtensionSignature(string receiver, string name, string returnType, IReadOnlyList<string> parameterTypes, int genericArity)
	{
		Receiver = receiver;
		Name = name;
		ReturnType = returnType;
		ParameterTypes = Array.AsReadOnly(parameterTypes.ToArray());
		GenericArity = genericArity;
	}

	public string Receiver { get; }
	public string Name { get; }
	public string ReturnType { get; }
	public IReadOnlyList<string> ParameterTypes { get; }
	public int GenericArity { get; }

	public string DisplayText => GenericArity == 0
		? $"{Receiver}.{Name}({string.Join(", ", ParameterTypes)}) -> {ReturnType}"
		: $"{Receiver}.{Name}<{new string(',', GenericArity - 1)}>({string.Join(", ", ParameterTypes)}) -> {ReturnType}";

	public bool Equals(BuiltinExtensionSignature? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		if (other is null)
			return false;

		return string.Equals(Receiver, other.Receiver, StringComparison.Ordinal)
			&& string.Equals(Name, other.Name, StringComparison.Ordinal)
			&& string.Equals(ReturnType, other.ReturnType, StringComparison.Ordinal)
			&& GenericArity == other.GenericArity
			&& ParameterTypes.SequenceEqual(other.ParameterTypes, StringComparer.Ordinal);
	}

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

public sealed record BuiltinExtensionEntry(
	BuiltinId Id,
	string Receiver,
	string Name,
	string ReturnType,
	IReadOnlyList<string> ParameterTypes,
	int GenericArity,
	BuiltinImplementationPolicy Policy)
{
	public BuiltinExtensionSignature Signature => new(Receiver, Name, ReturnType, ParameterTypes, GenericArity);
}

public static class BuiltinCatalog
{
	private static readonly Dictionary<string, BuiltinEntry> Entries = new(StringComparer.Ordinal)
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

	private static readonly BuiltinExtensionEntry[] ExtensionEntries =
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

	private static readonly Dictionary<BuiltinExtensionSignature, BuiltinExtensionEntry> ExtensionLookup =
		ExtensionEntries.ToDictionary(entry => entry.Signature);

	private static readonly Dictionary<BuiltinId, BuiltinExtensionEntry> ExtensionById =
		ExtensionEntries.ToDictionary(entry => entry.Id);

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

	public static bool TryGet(string name, out BuiltinEntry entry) => Entries.TryGetValue(name, out entry!);

	public static IReadOnlyCollection<BuiltinEntry> All => Entries.Values;

	public static bool TryGetExtension(BuiltinExtensionSignature signature, out BuiltinExtensionEntry entry)
	{
		return ExtensionLookup.TryGetValue(signature, out entry!);
	}

	public static bool TryGetExtension(BuiltinId id, out BuiltinExtensionEntry entry)
	{
		return ExtensionById.TryGetValue(id, out entry!);
	}

	public static IReadOnlyCollection<BuiltinExtensionEntry> AllExtensions => ExtensionEntries;
}
