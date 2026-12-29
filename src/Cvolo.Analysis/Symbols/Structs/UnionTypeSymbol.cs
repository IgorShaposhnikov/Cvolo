using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// A nominal tagged union or raw C-compatible union type with an ordered variant list.
/// </summary>
public sealed class UnionTypeSymbol(string name, IReadOnlyList<UnionFieldSymbol> fields, TypeIdentity? identity = null) : TypeSymbol(name, identity)
{
	private readonly List<UnionFieldSymbol> _fields = [.. fields];

	/// <summary>
	/// Open applications project variants from the current definition instead of materializing a runtime union.
	/// </summary>
	internal Func<IReadOnlyList<UnionFieldSymbol>>? ProjectOpenFields { get; init; }

	/// <summary>
	/// Ordered effective type arguments for an open or concrete generic application.
	/// Empty on the uninstantiated definition and on ordinary non-generic unions.
	/// </summary>
	internal IReadOnlyList<TypeSymbol> GenericTypeArguments { get; init; } = [];

	/// <summary>
	/// Effective variants of the union, projected from the definition for open applications.
	/// </summary>
	public IReadOnlyList<UnionFieldSymbol> Fields
	{
		get => ProjectOpenFields is null ? _fields : ProjectOpenFields();
	}

	/// <summary>
	/// Distinguishes a published declaration shell from a union with resolved storage variants.
	/// </summary>
	public bool IsLayoutComplete { get; private set; } = true;

	/// <summary>
	/// Marks the declaration shell before its variant types are resolved.
	/// </summary>
	public void MarkLayoutIncomplete()
	{
		IsLayoutComplete = false;
	}

	/// <summary>
	/// Populates variants into a placeholder symbol registered by the declaration-order-independent
	/// type predeclaration pass. Completing in place keeps references captured during forward
	/// resolution (a struct field or delegate parameter that already points at this instance)
	/// observing the final variant list.
	/// </summary>
	public void PopulateFields(IEnumerable<UnionFieldSymbol> fields)
	{
		_fields.Clear();
		_fields.AddRange(fields);
		IsLayoutComplete = true;
	}

	/// <summary>
	/// True for raw C-compatible unions declared as 'unsafe union Name { ... }': overlapping storage
	/// with no tag field and natural (non-packed) C alignment. Fields must be ABI-safe. The default
	/// tagged union carries a discriminator.
	/// </summary>
	public bool IsUnsafe { get; set; }

	/// <summary>
	/// True when unused results of this union type are rejected.
	/// </summary>
	public bool IsMustUse { get; set; } = false;

	/// <summary>
	/// Optional diagnostic message for an unused must-use result.
	/// </summary>
	public string? MustUseMessage { get; set; }

	/// <summary>
	/// True when the union carries the <c>[Error]</c> attribute. Error unions are the try/catch
	/// lowering's error type; the compiler synthesizes <c>default(ErrorUnion)</c> for catch slots
	/// (zero-init = first variant), so they are defaultable even though they are not Option-shaped.
	/// Payload variants are still recursively defaultability-checked. Non-Option, non-Error unions
	/// are rejected by the defaultability rules.
	/// </summary>
	public bool IsErrorUnion
	{
		get => IsDeclaredError;
		set => IsDeclaredError = value;
	}

	/// <summary>
	/// The declaration carries Result authorization. Consumers must additionally
	/// inspect its resolved Ok and Err variants; matching names alone are not enough.
	/// </summary>
	internal bool IsDeclaredResult { get; init; }

	/// <summary>
	/// Set only by the compiler when the Base library's own <c>Option</c> declaration is
	/// registered, and propagated through generic instantiation (Option&lt;T&gt; specializations).
	/// This is the stable declaration identity behind the default-recipe authorization;
	/// a name or shape match never grants it.
	/// </summary>
	public bool IsCanonicalOption { get; set; }

	/// <summary>
	/// Finds the variant with the given source name, or returns null when no variant matches.
	/// </summary>
	public UnionFieldSymbol? FindField(string name)
	{
		return Fields.FirstOrDefault(field => field.Name == name);
	}

	/// <summary>
	/// True when this union has the Option shape: exactly one empty (void) variant and
	/// exactly one payload variant. This is the structural stand-in for the stdlib
	/// <c>Option&lt;T&gt;</c> (replaces the old name-based <c>Contains("Option")</c> matching).
	/// </summary>
	public bool IsOption
	{
		get
		{
			var payload = PayloadVariant;
			var none = NoneVariant;

			return payload is not null && none is not null;
		}
	}

	/// <summary>
	/// The non-void payload variant (e.g. <c>Some</c>) when the union has the Option shape.
	/// </summary>
	public UnionFieldSymbol? PayloadVariant
	{
		get
		{
			var nonVoidVariants = Fields
				.Where(variant => !variant.IsVoidVariant)
				.ToList();
			if (nonVoidVariants.Count != 1)
				return null;

			return Fields.Count(variant => variant.IsVoidVariant) == 1 ? nonVoidVariants[0] : null;
		}
	}

	/// <summary>
	/// The void (empty) variant (e.g. <c>None</c>) when the union has the Option shape.
	/// </summary>
	public UnionFieldSymbol? NoneVariant
	{
		get
		{
			var voidVariants = Fields
				.Where(variant => variant.IsVoidVariant)
				.ToList();
			if (voidVariants.Count != 1)
				return null;

			return Fields.Count(variant => !variant.IsVoidVariant) == 1 ? voidVariants[0] : null;
		}
	}

	/// <summary>
	/// True when this union qualifies for Null-Pointer Optimization (NPO): an Option whose
	/// payload variant is a reference (<c>ref</c>/<c>refvar</c>, i.e. <c>PointerTypeSymbol</c>).
	/// Such options compile to a single flat 8-byte pointer (Some = non-zero, None = zero).
	/// </summary>
	public bool IsNpoEligible
	{
		get
		{
			var payload = PayloadVariant;

			return payload is not null && payload.Type is PointerTypeSymbol;
		}
	}
}
