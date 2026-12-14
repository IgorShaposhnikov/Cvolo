using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

/// <summary>
/// One preparation-local strict lowering per exact frozen HIR object.
/// The source adapter and inventory consume the same final graph
/// and reservation receipts. Provisional release queries stay separate.
/// </summary>
internal sealed class PreparedMirInspection(BindingContext context)
{
	private MirCallEffects? _effects;
	private readonly Dictionary<HirBody, InspectedMirBody> _bodies = new(ReferenceEqualityComparer.Instance);

	internal MirCallEffects Effects => _effects ??= MirCallEffects.Analyze(context);

	/// <summary>
	/// Preserves both verified and unavailable outcomes. No graph is
	/// manufactured for an unsupported body or failed final verifier.
	/// </summary>
	internal InspectedMirBody Lower(HirBody body)
	{
		if (_bodies.TryGetValue(body, out var existing))
			return existing;

		var dispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		var result = MirLowerer.Lower(new HirConcreteBody(body), Effects, dispositions);
		var inspected = new InspectedMirBody(result, dispositions.ToImmutableDictionary());
		_bodies.Add(body, inspected);
		return inspected;
	}
}

internal sealed record InspectedMirBody(MirLoweringResult Result, ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> Dispositions);

internal enum PreparedBodyKind
{
	Source,
	Generated,
	Lambda
}

/// <summary>
/// A declaration-level migration observation, not an executable
/// capability. Selected bodies can be missing HIR or fail strict MIR;
/// excluded bodies never receive an inferred executable status.
/// </summary>
internal sealed record PreparedBodyEntry(SyntaxNode Declaration, PreparedBodyKind Kind, CompilationUnitSyntax? SourceUnit,
	CompilationUnitSyntax? ExecutionUnit, MonomorphizationState? Specialization, bool Selected, HirBodyResult? Hir, MirLoweringResult? Mir)
{
	/// <summary>
	/// Checks exact frozen body identity and specialization state rather
	/// than accepting an equal signature or replacement revision.
	/// </summary>
	internal bool MatchesCurrentPublication(BindingContext context)
	{
		var current = context.GetHirBodyResult(Declaration);
		var same = (Hir, current) switch
		{
			(HirConcreteBody original, HirConcreteBody replacement) => ReferenceEquals(original.Body, replacement.Body),
			(HirUnavailableBody original, HirUnavailableBody replacement) => ReferenceEquals(original, replacement),
			(null, null) => true,
			_ => false
		};

		if (!same)
			return false;

		if (Kind == PreparedBodyKind.Generated)
		{
			var symbol = context.FindGeneratedFunctionSymbol(Declaration);
			if (symbol is null || context.GetMonomorphizationState(symbol) != Specialization)
				return false;
		}

		return Mir is not MirLoweredBody lowered || Hir is HirConcreteBody concrete
			&& ReferenceEquals(lowered.Body.SourceRevision, concrete.Body.Revision);
	}
}
