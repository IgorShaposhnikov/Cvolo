using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Syntax;

/// <summary>
/// Contract for a syntax parser backend: turns source text into a Core AST.
/// Implementations must be single-use per source: create one instance per Parse call.
/// </summary>
public interface ISyntaxParser
{
	/// <summary>
	/// Diagnostics produced by the most recent parse.
	/// </summary>
	DiagnosticBag Diagnostics { get; }

	/// <summary>
	/// Parses source text into a compilation unit.
	/// </summary>
	/// <param name="context">
	/// The source unit to parse. Spans in the returned tree are absolute character offsets into its source.
	/// </param>
	/// <returns>
	/// The parsed compilation unit, or <see langword="null"/> when parsing produced diagnostics.
	/// </returns>
	/// <remarks>
	/// All diagnostics from the parse are available through <see cref="Diagnostics"/>.
	/// </remarks>
	CompilationUnitSyntax? Parse(CompilationContext context);
}
