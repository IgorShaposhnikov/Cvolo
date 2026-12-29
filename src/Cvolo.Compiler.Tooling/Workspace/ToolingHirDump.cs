namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Developer inspection dump of one source declaration's published HIR
/// product: a concrete verified body, an explicit recovery/dependent state,
/// or a missing publication. The text is deterministic developer diagnostics,
/// not a stable machine schema.
/// </summary>
public sealed record ToolingHirDump(string Declaration, string DisplayName, string Text);
