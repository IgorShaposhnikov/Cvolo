namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Developer inspection dump of one declaration's MIR product: either a
/// deterministic verified/elaborated graph or an explicit unavailable
/// reason. The text is diagnostics, not an executable or provable artifact.
/// </summary>
public sealed record ToolingMirDump(string Declaration, string DisplayName, string Text);
