using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Immutable type facts consumed by definite assignment. Exhaustiveness depends
/// on the variant inventory and flags policy, not on a nominal type name or layout.
/// </summary>
internal static class BodyFlowTypeQueries
{
	private static readonly QueryDefinition<ExhaustivenessKey, bool> Exhaustiveness =
		new("body.flow.switch-exhaustiveness", EvaluateExhaustiveness, revisionIndependent: true);

	/// <summary>
	/// Captures the current variant inventory before entering the query runtime.
	/// No symbol or syntax node is retained by the reusable result or its key.
	/// </summary>
	internal static bool IsExhaustive(QuerySnapshot snapshot, TypeSymbol? type, IEnumerable<string?> cases)
	{
		var variants = type switch
		{
			EnumTypeSymbol { IsFlags: false } enumeration => enumeration.Variants.Select(variant => variant.Name),
			UnionTypeSymbol union => union.Fields.Select(field => field.Name),
			_ => null
		};

		if (variants is null)
			return false;

		var key = new ExhaustivenessKey(new BindingContext.OrderedLookupNames(variants),
			new BindingContext.OrderedLookupNames(cases.OfType<string>()));
		return snapshot.Get(Exhaustiveness, key);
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
}
