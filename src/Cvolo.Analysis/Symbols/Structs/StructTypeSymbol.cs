using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// A nominal struct type with ordered fields, optional embedding, and layout state.
/// </summary>
public sealed class StructTypeSymbol(string name, IReadOnlyList<StructFieldSymbol> fields, StructTypeSymbol? embeddedType = null, TypeIdentity? identity = null) : TypeSymbol(name, identity)
{
	private readonly List<StructFieldSymbol> _fields = [.. fields];
	private bool _isSequentialLayout;

	/// <summary>
	/// A concrete precompiled API declaration must use its own verified producer plan.
	/// Source-backed templates and local declarations compute their current layout instead.
	/// </summary>
	internal bool RequiresProducerLayout { get; init; }

	/// <summary>
	/// Identifies the compiler-owned Base SDK formatter carrier. Only declaration
	/// registration can grant this role; identical source spellings cannot.
	/// </summary>
	public bool IsCanonicalFormatter { get; internal init; }

	/// <summary>
	/// Open applications project the current definition shape without publishing concrete fields or storage.
	/// </summary>
	internal Func<List<StructFieldSymbol>>? ProjectOpenFields { get; init; }

	/// <summary>
	/// Ordered effective type arguments for an open or concrete generic application.
	/// Empty on the uninstantiated definition and on ordinary non-generic structs.
	/// </summary>
	internal IReadOnlyList<TypeSymbol> GenericTypeArguments { get; init; } = [];

	/// <summary>
	/// Compiler-owned storage slots are separate from source-visible members.
	/// Formatter's empty source declaration describes an opaque sink carrier,
	/// not a zero-sized runtime object.
	/// </summary>
	private static readonly IReadOnlyList<StructFieldSymbol> FormatterStorageFields = Array.AsReadOnly(new[]
	{
		new StructFieldSymbol("$sinkContext", new RawPointerTypeSymbol(TypeSymbol.Void)),
		new StructFieldSymbol("$sinkWrite", new RawPointerTypeSymbol(TypeSymbol.Void))
	});

	/// <summary>
	/// Physical input fields in logical storage order, including hidden builtin slots.
	/// Source member lookup must continue to use Fields.
	/// </summary>
	public IReadOnlyList<StructFieldSymbol> StorageFields
	{
		get => IsCanonicalFormatter ? FormatterStorageFields : Fields;
	}

	/// <summary>
	/// Effective fields of the struct, projected from the definition for open applications.
	/// </summary>
	public List<StructFieldSymbol> Fields
	{
		get => ProjectOpenFields is null ? _fields : ProjectOpenFields();
	}

	/// <summary>
	/// Increments whenever a mutation can change the authoritative physical layout. Layout caches
	/// use this to avoid serving a plan built from an earlier declaration state.
	/// </summary>
	public int LayoutGeneration { get; private set; }

	/// <summary>
	/// False only for two-phase placeholders whose fields have not been resolved yet. Layout
	/// plans built while a placeholder is incomplete are never cached.
	/// </summary>
	public bool IsLayoutComplete { get; private set; } = true;

	/// <summary>
	/// Marks a symbol as an unresolved two-phase placeholder. PopulateFields restores completeness.
	/// </summary>
	public void MarkLayoutIncomplete()
	{
		IsLayoutComplete = false;
	}

	/// <summary>
	/// The resolved, flattened embedded type composition this struct
	/// inherits fields from (via the `struct T embed Base` clause), if any.
	/// </summary>
	public StructTypeSymbol? EmbeddedType { get; private set; } = embeddedType;

	/// <summary>
	/// Completes embedding without replacing the declaration referenced by earlier type resolutions.
	/// </summary>
	internal void CompleteEmbedding(StructTypeSymbol baseType, IEnumerable<StructFieldSymbol> fields)
	{
		EmbeddedType = baseType;
		PopulateFields(fields);
	}

	/// <summary>
	/// If true, disables auto-inference for extension methods.
	/// Every extension method must explicitly mark 'ref this' or 'refvar this'.
	/// </summary>
	public bool IsStrictMutability { get; set; } = false;

	/// <summary>
	/// Keeps source declaration order with natural alignment; disables automatic layout
	/// optimization for this struct and every closed generic specialization of it.
	/// </summary>
	public bool IsSequentialLayout
	{
		get => _isSequentialLayout;
		set
		{
			if (_isSequentialLayout == value)
				return;

			_isSequentialLayout = value;
			LayoutGeneration++;
		}
	}

	/// <summary>
	/// True when unused results of this struct type are rejected.
	/// </summary>
	public bool IsMustUse { get; set; } = false;

	/// <summary>
	/// Optional diagnostic message for an unused must-use result.
	/// </summary>
	public string? MustUseMessage { get; set; }

	/// <summary>
	/// True when the struct declares a destructor that participates in resource ownership.
	/// </summary>
	public bool HasDestructor { get; set; }

	/// <summary>
	/// Populates fields into a placeholder symbol during two-phase struct declaration.
	/// Keeps existing PointerTypeSymbol references to this instance intact.
	/// </summary>
	public void PopulateFields(IEnumerable<StructFieldSymbol> fields)
	{
		_fields.Clear();
		_fields.AddRange(fields);
		IsLayoutComplete = true;
		LayoutGeneration++;
	}

	/// <summary>
	/// Finds the field with the given source name, or returns null when no field matches.
	/// </summary>
	public StructFieldSymbol? FindField(string name)
	{
		return Fields.FirstOrDefault(field => field.Name == name);
	}
}
