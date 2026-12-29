using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Evaluates defaultability independently of copy classification and physical storage.
/// Cached facts contain no symbol or formation-context objects from another revision.
/// </summary>
public sealed class DefaultabilityAnalyzer
{
	private static readonly QueryDefinition<DefaultShape, DefaultFact> DefaultQuery = new(
		"type.defaultability",
		Evaluate,
		revisionIndependent: true);
	private readonly QuerySnapshot _queries;

	/// <summary>
	/// Creates an analyzer over a standalone compilation snapshot for callers without a shared query cache.
	/// </summary>
	public DefaultabilityAnalyzer()
		: this(CompilationInputDomain.CreateStandaloneSnapshot())
	{
	}

	/// <summary>
	/// Creates an analyzer that reuses the supplied snapshot for defaultability queries.
	/// </summary>
	internal DefaultabilityAnalyzer(QuerySnapshot queries)
	{
		_queries = queries;
	}

	/// <summary>
	/// Returns whether a raw pointer default is permitted in the given formation context.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the tier is unsafe or the context is embedded; otherwise
	/// <see langword="false"/>.
	/// </returns>
	public bool CanFormRawPointerDefault(IFormationContext context, SafetyTier tier)
	{
		return tier == SafetyTier.Unsafe || context.Kind == FormationContextKind.Embedded;
	}

	/// <summary>
	/// Resolves the defaultability plan for a type in the supplied formation context.
	/// </summary>
	/// <remarks>
	/// Imported type authorization is evaluated against the current binding context through the
	/// callback rather than being retained in cached query facts.
	/// </remarks>
	public DefaultPlan GetDefaultPlan(
		TypeSymbol type,
		IFormationContext context,
		SafetyTier tier,
		Func<TypeSymbol, bool>? isImportedType = null,
		Func<TypeSymbol, CopyKind>? classify = null,
		CancellationToken cancellation = default)
	{
		var shape = Capture(type, context.Kind, tier, isImportedType, [with(ReferenceEqualityComparer.Instance)]);
		var fact = _queries.Get(DefaultQuery, shape, cancellation);

		return new DefaultPlan
		{
			Type = type ?? TypeSymbol.Int,
			Context = context,
			IsEligible = fact.State == DefaultabilityState.Eligible,
			State = fact.State,
			Reason = fact.Reason
		};
	}

	/// <summary>
	/// Checks the non-null delegate invariant for implicit global storage.
	/// Reserving storage is not default(T): legacy reference-bearing storage
	/// may be formed later by unbound code. Only an active safe delegate
	/// slot is forbidden from acquiring the implicit zero representation.
	/// </summary>
	internal string? GetImplicitGlobalStorageFailure(TypeSymbol type)
	{
		return FindImplicitDelegate(type, [with(ReferenceEqualityComparer.Instance)]);
	}

	/// <summary>
	/// Follows by-value storage, not reference targets or inactive union
	/// variants. Canonical Option formation selects None.
	/// </summary>
	private static string? FindImplicitDelegate(TypeSymbol type, HashSet<TypeSymbol> visited)
	{
		if (!visited.Add(type))
			return null;

		switch (type)
		{
			case DelegateTypeSymbol { IsNative: false }:
				return "delegates are non-null values";

			case StructTypeSymbol structure:
				foreach (var field in structure.StorageFields)
				{
					if (FindImplicitDelegate(field.Type, visited) is { } reason)
						return $"field '{field.Name}': {reason}";
				}

				break;

			case ArrayTypeSymbol { Size: > 0 } array:
				if (FindImplicitDelegate(array.ElementType, visited) is { } elementReason)
					return $"element type '{array.ElementType.Name}': {elementReason}";

				break;

			case UnionTypeSymbol { IsCanonicalOption: false, IsUnsafe: false } union:
				// The legacy zero representation selects the first variant.
				if (union.Fields.FirstOrDefault() is not { IsVoidVariant: false } first)
					break;

				if (FindImplicitDelegate(first.Type, visited) is { } variantReason)
				{
					return $"variant '{first.Name}': {variantReason}";
				}

				break;
		}

		return null;
	}

	/// <summary>
	/// Captures exactly the facts used by the existing default rules. Imported struct
	/// authorization is evaluated against the current binding context, never a cached callback.
	/// </summary>
	private static DefaultShape Capture(
		TypeSymbol type,
		FormationContextKind formation,
		SafetyTier tier,
		Func<TypeSymbol, bool>? isImportedType,
		HashSet<TypeSymbol> visiting)
	{
		if (type is null)
			return Reject("unknown type");

		if (type.Equals(TypeSymbol.Void))
			return Reject("void has no default value");

		if (type is PointerTypeSymbol)
			return Reject("nonnullable ref/refvar has no default");

		if (IsPrimitiveDefaultable(type))
			return Accept();

		if (type is RawPointerTypeSymbol)
		{
			if (tier == SafetyTier.Unsafe || formation == FormationContextKind.Embedded)
				return Accept();

			return Reject("raw pointer default requires an embedded struct-field slot or unsafe");
		}

		if (type is UnionTypeSymbol union)
		{
			if (union.IsUnsafe)
				return Reject("unsafe unions have no semantic default");

			if (union.IsOption && union.IsCanonicalOption)
				return Accept();

			if (union.IsErrorUnion)
			{
				return CaptureFields(
					union,
					union.Fields
						.Where(field => !field.IsVoidVariant)
						.Select(field => (field.Name, field.Type)),
					FormationContextKind.General,
					tier,
					isImportedType,
					visiting);
			}

			if (union.IsOption)
				return Reject("union matches the Option shape but is not the canonical Option<T>");

			return Reject("union is not a canonical Option nor an [Error] error union");
		}

		if (type is ArrayTypeSymbol array)
		{
			var elementShape = Capture(array.ElementType, formation, tier, isImportedType, visiting);

			return new ElementShape(array.ElementType.Name, elementShape);
		}

		if (type is StructTypeSymbol structure)
		{
			if (isImportedType is not null && isImportedType(type))
			{
				return new LeafShape(new DefaultFact(
					DefaultabilityState.Unverified,
					"imported type lacks a verified defaultability proof"));
			}

			if (structure.HasDestructor)
				return Reject("destructor/resource obligations block structural default");

			return CaptureFields(
				structure,
				structure.Fields.Select(field => (field.Name, field.Type)),
				FormationContextKind.Embedded,
				tier,
				isImportedType,
				visiting);
		}

		if (type is DelegateTypeSymbol { IsNative: true })
		{
			if (tier == SafetyTier.Unsafe)
				return Accept();

			return Reject("native delegate default requires unsafe");
		}

		if (type is DelegateTypeSymbol)
			return Reject("delegates are non-null values");

		if (type is EnumTypeSymbol)
			return Accept();

		return Reject("type family has no proven default recipe");
	}

	/// <summary>
	/// Returns whether a primitive type has a direct default representation in every context.
	/// </summary>
	/// <remarks>
	/// Checks follow the original rule order so evaluation remains short-circuited and
	/// behaviorally identical for every semantic type family.
	/// </remarks>
	private static bool IsPrimitiveDefaultable(TypeSymbol type)
	{
		if (TypeSymbol.IsIntegerType(type))
			return true;

		if (type.Equals(TypeSymbol.Bool))
			return true;

		if (TypeSymbol.IsFloatingPointType(type))
			return true;

		if (type.Equals(TypeSymbol.Float))
			return true;

		if (type.Equals(TypeSymbol.Double))
			return true;

		if (type.Equals(TypeSymbol.NInt))
			return true;

		if (type.Equals(TypeSymbol.NUInt))
			return true;

		return type.Equals(TypeSymbol.Char);
	}

	/// <summary>
	/// Captures the ordered field shapes for an aggregate while rejecting by-value self-reference.
	/// </summary>
	private static DefaultShape CaptureFields(
		TypeSymbol owner,
		IEnumerable<(string Name, TypeSymbol Type)> fields,
		FormationContextKind formation,
		SafetyTier tier,
		Func<TypeSymbol, bool>? isImportedType,
		HashSet<TypeSymbol> visiting)
	{
		if (!visiting.Add(owner))
			return Reject("type contains itself by value");

		try
		{
			DefaultShape result = Accept();

			foreach (var field in fields.Reverse())
			{
				var child = Capture(field.Type, formation, tier, isImportedType, visiting);
				result = new FieldShape(field.Name, child, result);
			}

			return result;
		}
		finally
		{
			visiting.Remove(owner);
		}
	}

	/// <summary>
	/// Demands child facts in source order and preserves the original failure reason.
	/// The first failed field is authoritative, including unverified imported facts.
	/// </summary>
	private static DefaultFact Evaluate(QueryContext context, DefaultShape shape)
	{
		while (shape is FieldShape field)
		{
			var child = context.Require(DefaultQuery, field.Child);
			if (child.State != DefaultabilityState.Eligible)
			{
				return child with { Reason = $"field '{field.Name}': {child.Reason}" };
			}

			shape = field.Next;
		}

		if (shape is ElementShape element)
		{
			var child = context.Require(DefaultQuery, element.Child);
			if (child.State == DefaultabilityState.Ineligible)
			{
				return child with { Reason = $"element type '{element.Name}' is not defaultable: {child.Reason}" };
			}

			return child;
		}

		return ((LeafShape)shape).Fact;
	}

	/// <summary>
	/// Creates an eligible leaf fact for a type with a direct default representation.
	/// </summary>
	private static LeafShape Accept()
	{
		return new LeafShape(new DefaultFact(DefaultabilityState.Eligible, null));
	}

	/// <summary>
	/// Creates an ineligible leaf fact carrying the reason the type lacks a default.
	/// </summary>
	private static LeafShape Reject(string reason)
	{
		return new LeafShape(new DefaultFact(DefaultabilityState.Ineligible, reason));
	}

	/// <summary>
	/// Cached defaultability verdict for a single type shape.
	/// </summary>
	private readonly record struct DefaultFact(DefaultabilityState State, string? Reason);

	/// <summary>
	/// Captured type shape whose defaultability is evaluated by the cached query.
	/// </summary>
	private abstract record DefaultShape;

	/// <summary>
	/// Leaf shape whose verdict is known without child evaluation.
	/// </summary>
	private sealed record LeafShape(DefaultFact Fact) : DefaultShape;

	/// <summary>
	/// Array shape whose element shape must be evaluated before the result is accepted.
	/// </summary>
	private sealed record ElementShape(string Name, DefaultShape Child) : DefaultShape;

	/// <summary>
	/// Aggregate field shape that chains the remaining fields after this one.
	/// </summary>
	private sealed record FieldShape(string Name, DefaultShape Child, DefaultShape Next) : DefaultShape;
}
