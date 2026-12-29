namespace Cvolo.Core.Diagnostics;

/// <summary>
/// An immutable bridge linking a pure syntax span to its physical source file.
/// </summary>
/// <param name="context">Compilation context owning the source file.</param>
/// <param name="span">Source span within the context.</param>
public sealed class Location(CompilationContext context, TextSpan span)
{
	/// <summary>
	/// Compilation context owning the source file.
	/// </summary>
	public CompilationContext Context { get; } = context;

	/// <summary>
	/// Source span within the context.
	/// </summary>
	public TextSpan Span { get; } = span;
}
