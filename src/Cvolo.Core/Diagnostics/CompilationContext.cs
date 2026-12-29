using Cvolo.Core.AST.Base;

namespace Cvolo.Core.Diagnostics;

/// <summary>
/// Identifies where a compilation unit originated in the source pipeline.
/// </summary>
public enum SourceOrigin
{
	/// <summary>
	/// Declared by the base SDK.
	/// </summary>
	BaseSdk,

	/// <summary>
	/// Declared by the system SDK.
	/// </summary>
	SystemSdk,

	/// <summary>
	/// Declared directly by a project source file.
	/// </summary>
	Project,

	/// <summary>
	/// Provided by an imported package.
	/// </summary>
	Package
}

/// <summary>
/// Captures the source text, file path, origin, and parser metadata for one compilation unit.
/// </summary>
/// <param name="source">Full source text of the compilation unit.</param>
/// <param name="filePath">Path associated with the compilation unit.</param>
public sealed class CompilationContext(string source, string filePath)
{
	/// <summary>
	/// Full source text of the compilation unit.
	/// </summary>
	public string Source { get; } = source;

	/// <summary>
	/// Path associated with the compilation unit.
	/// </summary>
	public string FilePath { get; } = filePath;

	/// <summary>
	/// Source origin used to scope implementation authority.
	/// </summary>
	public SourceOrigin Origin { get; set; } = SourceOrigin.Project;

	/// <summary>
	/// Structured extent expressions for static array types declared in this unit, keyed by the
	/// canonical flattened type name (for example <c>int[2+3*4]</c>). The parser records these so the
	/// binder can evaluate an extent with ordinary expression precedence, instead of re-parsing the
	/// serialized size text with an ad-hoc operator splitter.
	/// </summary>
	public Dictionary<string, ExpressionSyntax> ArrayExtentExpressions { get; } = [];

	/// <summary>
	/// Converts a source offset to a one-based line and column pair.
	/// </summary>
	/// <param name="position">Zero-based offset in the source text.</param>
	/// <returns>
	/// One-based line and column coordinates for the offset.
	/// </returns>
	public (int Line, int Col) GetCoordinates(int position)
	{
		int line = 1, col = 1;

		for (var i = 0; i < position && i < Source.Length; i++)
		{
			if (Source[i] == '\n')
			{
				line++;
				col = 1;
			}
			else
			{
				col++;
			}
		}

		return (line, col);
	}

	/// <summary>
	/// Returns the trimmed source text for one one-based line index.
	/// </summary>
	/// <param name="lineIndex">One-based line number to read.</param>
	/// <returns>
	/// The source line without a trailing carriage return, or an empty string when out of range.
	/// </returns>
	public string GetSourceLine(int lineIndex)
	{
		var lines = Source.Split('\n');

		return lineIndex >= 1 && lineIndex <= lines.Length ? lines[lineIndex - 1].TrimEnd('\r') : "";
	}

	/// <summary>
	/// Formats one diagnostic into ANSI-colored console lines.
	/// </summary>
	/// <param name="header">Diagnostic header label.</param>
	/// <param name="message">Human-readable diagnostic message.</param>
	/// <param name="span">Source span associated with the diagnostic.</param>
	/// <param name="prependNewLine">Whether to emit a leading blank line.</param>
	/// <param name="appendNewLine">Whether to emit a trailing blank line.</param>
	/// <param name="compact">Whether to use the single-line compact layout.</param>
	/// <returns>
	/// Formatted console lines for the diagnostic.
	/// </returns>
	public List<string> FormatDiagnostic(string header, string message, TextSpan span, bool prependNewLine = false, bool appendNewLine = true, bool compact = false)
	{
		var (lineNum, colNum) = GetCoordinates(span.Start);

		// ANSI color codes mapping to standard console colors.
		var red = "\x1b[31m";       // ConsoleColor.Red
		var gray = "\x1b[90m";      // ConsoleColor.DarkGray
		var reset = "\x1b[0m";      // Console.ResetColor()

		if (compact)
		{
			var yellow = "\x1b[33m";  // ConsoleColor.Yellow

			return
			[
				..(prependNewLine ? [""] : Array.Empty<string>()),
				$"{yellow}[{header}]:{reset}",
				$"{gray}  1. [Line {lineNum}, Col {colNum}]: {message}{reset}",
				..(appendNewLine ? [""] : Array.Empty<string>()),
			];
		}

		var originalLine = GetSourceLine(lineNum);
		var lineText = originalLine.TrimStart();
		var trimmedCount = originalLine.Length - lineText.Length;

		var darkCyan = "\x1b[36m";  // ConsoleColor.DarkCyan
		var cyan = "\x1b[96m";      // ConsoleColor.Cyan
		var blue = "\x1b[94m";      // ConsoleColor.Blue
		var white = "\x1b[37m";     // ConsoleColor.White

		var coordStr = $"({lineNum},{colNum})";
		var paddedCoordStr = coordStr.PadRight(16); // Aligns file paths.

		return
		[
			..(prependNewLine ? [""] : Array.Empty<string>()),
			$"{red}[{header}]:{reset}",
			$"{gray}  1. [Line {lineNum}, Col {colNum}]: {white}{message}{reset}",
			"",
			$"{gray}     |-- error: {message}{reset}",
			$"{gray}     |   {white}{lineText}{reset}",
			$"{gray}     |   {red}{new string(' ', Math.Max(0, colNum - trimmedCount - 1))}{new string('^', span.Length)}{reset}",
			"",
			$"{cyan}  Source files for errors:{reset}",
			$"{gray}    [1] {darkCyan}{paddedCoordStr} {blue}{FilePath}{reset}",
			..(appendNewLine ? [""] : Array.Empty<string>()),
		];
	}
}
