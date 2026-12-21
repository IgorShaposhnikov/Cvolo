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
	private readonly QuerySnapshot _queries;
	private static readonly QueryDefinition<DefaultShape, DefaultFact> DefaultQuery = new("type.defaultability", Evaluate, revisionIndependent: true);

	public DefaultabilityAnalyzer()
		: this(CompilationInputDomain.CreateStandaloneSnapshot())
	{
	}

	internal DefaultabilityAnalyzer(QuerySnapshot queries)
	{
		_queries = queries;
	}

	public bool CanFormRawPointerDefault(IFormationContext context, SafetyTier tier)
	{
		return tier == SafetyTier.Unsafe || context.Kind == FormationContextKind.Embedded;
	}

	public DefaultPlan GetDefaultPlan(TypeSymbol type, IFormationContext context, SafetyTier tier, Func<TypeSymbol, bool>? isImportedType = null, Func<TypeSymbol, CopyKind>? classify = null, CancellationToken cancellation = default)
	{
		var shape = Capture(type, context.Kind, tier, isImportedType, [with(ReferenceEqualityComparer.Instance)]);
		var fact = _queries.Get(DefaultQuery, shape, cancellation);
		return new DefaultPlan
		{
			Type = type ?? TypeSymbol.Int,
			Context = context,
			IsEligible = fact.State == DefaultabilityState.Eligible,
			State = fact.State,
			Reason = fact.Reason,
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
				if (union.Fields.FirstOrDefault() is { IsVoidVariant: false } first
					&& FindImplicitDelegate(first.Type, visited) is { } variantReason)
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
	private static DefaultShape Capture(TypeSymbol type, FormationContextKind formation, SafetyTier tier, Func<TypeSymbol, bool>? isImportedType, HashSet<TypeSymbol> visiting)
	{
		if (type is null)
			return Reject("unknown type");

		if (type.Equals(TypeSymbol.Void))
			return Reject("void has no default value");

		if (type is PointerTypeSymbol)
			return Reject("nonnullable ref/refvar has no default");

		if (TypeSymbol.IsIntegerType(type) || type.Equals(TypeSymbol.Bool) || TypeSymbol.IsFloatingPointType(type)
			|| type.Equals(TypeSymbol.Float) || type.Equals(TypeSymbol.Double) || type.Equals(TypeSymbol.NInt)
			|| type.Equals(TypeSymbol.NUInt) || type.Equals(TypeSymbol.Char))
			return Accept();

		if (type is RawPointerTypeSymbol)
		{
			return tier == SafetyTier.Unsafe || formation == FormationContextKind.Embedded
				? Accept()
				: Reject("raw pointer default requires an embedded struct-field slot or unsafe");
		}

		if (type is UnionTypeSymbol union)
		{
			if (union.IsUnsafe)
				return Reject("unsafe unions have no semantic default");

			if (union.IsOption && union.IsCanonicalOption)
				return Accept();

			if (union.IsErrorUnion)
				return CaptureFields(union, union.Fields.Where(field => !field.IsVoidVariant).Select(field => (field.Name, field.Type)), FormationContextKind.General, tier, isImportedType, visiting);

			return union.IsOption
				? Reject("union matches the Option shape but is not the canonical Option<T>")
				: Reject("union is not a canonical Option nor an [Error] error union");
		}

		if (type is ArrayTypeSymbol array)
		{
			var child = Capture(array.ElementType, formation, tier, isImportedType, visiting);
			return new ElementShape(array.ElementType.Name, child);
		}

		if (type is StructTypeSymbol structure)
		{
			if (isImportedType is not null && isImportedType(type))
				return new LeafShape(new DefaultFact(DefaultabilityState.Unverified, "imported type lacks a verified defaultability proof"));

			if (structure.HasDestructor)
				return Reject("destructor/resource obligations block structural default");

			return CaptureFields(structure, structure.Fields.Select(field => (field.Name, field.Type)), FormationContextKind.Embedded, tier, isImportedType, visiting);
		}

		if (type is DelegateTypeSymbol { IsNative: true })
			return tier == SafetyTier.Unsafe ? Accept() : Reject("native delegate default requires unsafe");

		if (type is DelegateTypeSymbol)
			return Reject("delegates are non-null values");

		if (type is EnumTypeSymbol)
			return Accept();

		return Reject("type family has no proven default recipe");
	}

	private static DefaultShape CaptureFields(TypeSymbol owner, IEnumerable<(string Name, TypeSymbol Type)> fields, FormationContextKind formation, SafetyTier tier, Func<TypeSymbol, bool>? isImportedType, HashSet<TypeSymbol> visiting)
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
				return child with { Reason = $"field '{field.Name}': {child.Reason}" };

			shape = field.Next;
		}

		if (shape is ElementShape element)
		{
			var child = context.Require(DefaultQuery, element.Child);
			if (child.State == DefaultabilityState.Ineligible)
				return child with { Reason = $"element type '{element.Name}' is not defaultable: {child.Reason}" };

			return child;
		}

		return ((LeafShape)shape).Fact;
	}

	private static LeafShape Accept()
	{
		return new LeafShape(new DefaultFact(DefaultabilityState.Eligible, null));
	}

	private static LeafShape Reject(string reason)
	{
		return new LeafShape(new DefaultFact(DefaultabilityState.Ineligible, reason));
	}

	private readonly record struct DefaultFact(DefaultabilityState State, string? Reason);
	private abstract record DefaultShape;
	private sealed record LeafShape(DefaultFact Fact) : DefaultShape;
	private sealed record ElementShape(string Name, DefaultShape Child) : DefaultShape;
	private sealed record FieldShape(string Name, DefaultShape Child, DefaultShape Next) : DefaultShape;
}
