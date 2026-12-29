using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Immutable type facts consumed by definite assignment. Exhaustiveness depends
/// on the variant inventory and flags policy, not on a nominal type name or layout.
/// </summary>
internal static class BodyFlowTypeQueries
{
	private static readonly QueryDefinition<ExhaustivenessKey, bool> _exhaustiveness =
		new("body.flow.switch-exhaustiveness", EvaluateExhaustiveness, revisionIndependent: true);

	/// <summary>
	/// Captures the current variant inventory before entering the query runtime.
	/// No symbol or syntax node is retained by the reusable result or its key.
	/// </summary>
	internal static bool IsExhaustive(QuerySnapshot snapshot, TypeSymbol? type, IEnumerable<string?> cases)
	{
		return IsExhaustive(type, cases, key => snapshot.Get(_exhaustiveness, key));
	}

	/// <summary>
	/// Evaluates switch exhaustiveness through the active query runtime while
	/// keeping only immutable ordered variant and case names in the key.
	/// </summary>
	internal static bool IsExhaustive(QueryContext query, TypeSymbol? type, IEnumerable<string?> cases)
	{
		return IsExhaustive(type, cases, key => query.Require(_exhaustiveness, key));
	}

	/// <summary>
	/// Projects an enum or union type into ordered variant names and evaluates
	/// exhaustiveness through the supplied cached lookup.
	/// </summary>
	private static bool IsExhaustive(TypeSymbol? type, IEnumerable<string?> cases, Func<ExhaustivenessKey, bool> evaluate)
	{
		var variants = type switch
		{
			EnumTypeSymbol { IsFlags: false } enumeration => enumeration.Variants.Select(variant => variant.Name),
			UnionTypeSymbol union => union.Fields.Select(field => field.Name),
			_ => null
		};
		if (variants is null)
			return false;

		var variantNames = new BindingContext.OrderedLookupNames(variants);
		var caseNames = new BindingContext.OrderedLookupNames(cases.OfType<string>());

		return evaluate(new ExhaustivenessKey(variantNames, caseNames));
	}

	/// <summary>
	/// Preserves the existing coverage rule: every variant must have a matching
	/// case. Default cases are handled by the caller before demanding this fact.
	/// </summary>
	private static bool EvaluateExhaustiveness(QueryContext query, ExhaustivenessKey key)
	{
		var cases = key.Cases.Names.ToHashSet(StringComparer.Ordinal);

		foreach (var variant in key.Variants.Names)
		{
			query.CheckCancellation();

			if (!cases.Contains(variant))
				return false;
		}

		return true;
	}

	private sealed record ExhaustivenessKey(BindingContext.OrderedLookupNames Variants, BindingContext.OrderedLookupNames Cases);

	private static readonly QueryDefinition<MemberKey, int> _memberIndex =
		new("body.flow.member-index", EvaluateMemberIndex, revisionIndependent: true);

	private static readonly QueryDefinition<TaggedUnionKey, bool> _taggedUnion =
		new("body.flow.tagged-union", (query, key) => !key.IsUnsafe, revisionIndependent: true);

	/// <summary>
	/// Selects the first matching source member using immutable ordered names.
	/// The selected slot is reattached to the captured current field inventory,
	/// so a replacement payload type never returns an older symbol.
	/// </summary>
	internal static TypeSymbol? GetMemberType(QuerySnapshot snapshot, TypeSymbol? type, string? name)
	{
		return GetMemberType(type, name, key => snapshot.Get(_memberIndex, key));
	}

	/// <summary>
	/// Resolves the member type through the active query runtime using the
	/// captured immutable field inventory.
	/// </summary>
	internal static TypeSymbol? GetMemberType(QueryContext query, TypeSymbol? type, string? name)
	{
		return GetMemberType(type, name, key => query.Require(_memberIndex, key));
	}

	/// <summary>
	/// Captures ordered struct or union member names, selects the first matching
	/// index, and reattaches the current member's type symbol.
	/// </summary>
	private static TypeSymbol? GetMemberType(TypeSymbol? type, string? name, Func<MemberKey, int> select)
	{
		var members = type switch
		{
			StructTypeSymbol structure => structure.Fields
				.Select(field => (field.Name, field.Type))
				.ToArray(),
			UnionTypeSymbol union => union.Fields
				.Select(field => (field.Name, field.Type))
				.ToArray(),
			_ => null
		};
		if (members is null)
			return null;

		var names = new BindingContext.OrderedLookupNames(members.Select(member => member.Name));
		var index = select(new MemberKey(names, name));

		return index < 0 ? null : members[index].Type;
	}

	/// <summary>
	/// Determines whether the current union has a discriminator. The caller
	/// retains the current symbol solely for local projection and diagnostics.
	/// </summary>
	internal static UnionTypeSymbol? GetTaggedUnion(QuerySnapshot snapshot, TypeSymbol? type)
	{
		return GetTaggedUnion(type, key => snapshot.Get(_taggedUnion, key));
	}

	/// <summary>
	/// Resolves the current union discriminator policy through the active query
	/// runtime while retaining the local symbol for the caller.
	/// </summary>
	internal static UnionTypeSymbol? GetTaggedUnion(QueryContext query, TypeSymbol? type)
	{
		return GetTaggedUnion(type, key => query.Require(_taggedUnion, key));
	}

	/// <summary>
	/// Checks whether the supplied union type has safe tagged-union semantics
	/// through the cached policy query.
	/// </summary>
	private static UnionTypeSymbol? GetTaggedUnion(TypeSymbol? type, Func<TaggedUnionKey, bool> evaluate)
	{
		if (type is not UnionTypeSymbol union)
			return null;

		return evaluate(new TaggedUnionKey(union.IsUnsafe)) ? union : null;
	}

	/// <summary>
	/// Evaluates the first ordinal whose captured member name matches the
	/// requested name exactly, returning -1 when no member matches.
	/// </summary>
	private static int EvaluateMemberIndex(QueryContext query, MemberKey key)
	{
		for (var index = 0; index < key.Names.Names.Count; index++)
		{
			query.CheckCancellation();

			if (string.Equals(key.Names.Names[index], key.Name, StringComparison.Ordinal))
				return index;
		}

		return -1;
	}

	private sealed record MemberKey(BindingContext.OrderedLookupNames Names, string? Name);

	private sealed record TaggedUnionKey(bool IsUnsafe);

	private static readonly QueryDefinition<BindingContext.OrderedLookupNames, IReadOnlyList<ProjectionStep>> _fieldProjections =
		new("body.flow.aggregate-fields", EvaluateFieldProjections, revisionIndependent: true);

	/// <summary>
	/// Captures the ordered source fields once. The projection plan contains no
	/// symbols; the child types belong exclusively to the current analysis.
	/// </summary>
	internal static bool AreStructFieldsAssigned(QuerySnapshot snapshot, StructTypeSymbol structure, Func<ProjectionStep, TypeSymbol, bool> isAssigned)
	{
		var fields = structure.Fields.ToArray();
		var names = new BindingContext.OrderedLookupNames(fields.Select(field => field.Name));
		var projections = snapshot.Get(_fieldProjections, names);
		if (projections.Count == 0)
			return false;

		for (var index = 0; index < projections.Count; index++)
		{
			if (!isAssigned(projections[index], fields[index].Type))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Array projections are enumerated lazily, preserving early exit without
	/// allocating a plan proportional to the declared array extent.
	/// </summary>
	internal static bool AreArrayElementsAssigned(ArrayTypeSymbol array, Func<ProjectionStep, TypeSymbol, bool> isAssigned)
	{
		if (array.Size == 0)
			return false;

		for (var index = 0; index < array.Size; index++)
		{
			if (!isAssigned(ProjectionStep.FixedIndex(index), array.ElementType))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Builds the ordered field projection steps from the captured member names
	/// while observing cancellation for every requested step.
	/// </summary>
	private static IReadOnlyList<ProjectionStep> EvaluateFieldProjections(QueryContext query, BindingContext.OrderedLookupNames key)
	{
		var projections = new ProjectionStep[key.Names.Count];

		for (var index = 0; index < projections.Length; index++)
		{
			query.CheckCancellation();
			projections[index] = ProjectionStep.Field(key.Names[index]);
		}

		return Array.AsReadOnly(projections);
	}
}
