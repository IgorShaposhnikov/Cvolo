using Cvolo.Analysis.Symbols;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Definition-only alias attribute and its independent evidence sources.
/// </summary>
public sealed record AbiNoAliasPlan(int Index, NoAliasEvidence Evidence);
