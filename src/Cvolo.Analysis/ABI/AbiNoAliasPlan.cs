using Cvolo.Analysis.Symbols;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Definition-only alias attribute and its independent evidence sources.
/// </summary>
/// <param name="Index">
/// One-based physical attribute position of the parameter.
/// </param>
/// <param name="Evidence">
/// Independent evidence sources that justify the alias attribute.
/// </param>
public sealed record AbiNoAliasPlan(int Index, NoAliasEvidence Evidence);
