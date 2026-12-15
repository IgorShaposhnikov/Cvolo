using System.Runtime.CompilerServices;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Memoizes the independent, fully checked lowering used to discover
/// call-effect candidates. Exact immutable HIR object identity is the
/// entire input: neither a revision label nor a callable identity is
/// sufficient. No inferred effects, backing receipts or final executable
/// graphs enter this cache. Discarded publications can be collected.
/// </summary>
internal sealed class IndependentMirLoweringCache
{
	private readonly ConditionalWeakTable<HirBody, MirLoweringResult> _results = new();

	/// <summary>
	/// Retains unavailable outcomes as well as successful independent
	/// graphs, without transferring any authority to a replacement body.
	/// </summary>
	internal MirLoweringResult Lower(HirBody body)
	{
		return _results.GetValue(body, static source => MirLowerer.Lower(new HirConcreteBody(source)));
	}
}
