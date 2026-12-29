namespace Cvolo.Core.Diagnostics;

/// <summary>
/// ANSI escape sequences and helpers for colored terminal diagnostics.
/// </summary>
public static class AnsiConsoleStyle
{
	/// <summary>
	/// Resets terminal styling to the default.
	/// </summary>
	public const string Reset = "\x1b[0m";

	/// <summary>
	/// Gray foreground color escape sequence.
	/// </summary>
	public const string Gray = "\x1b[90m";

	/// <summary>
	/// Cyan foreground color escape sequence.
	/// </summary>
	public const string Cyan = "\x1b[96m";

	/// <summary>
	/// Blue foreground color escape sequence.
	/// </summary>
	public const string Blue = "\x1b[94m";

	/// <summary>
	/// Green foreground color escape sequence.
	/// </summary>
	public const string Green = "\x1b[32m";

	/// <summary>
	/// White foreground color escape sequence.
	/// </summary>
	public const string White = "\x1b[37m";

	/// <summary>
	/// Yellow foreground color escape sequence.
	/// </summary>
	public const string Yellow = "\x1b[33m";

	/// <summary>
	/// Styles a header label with cyan foreground color.
	/// </summary>
	/// <param name="text">Text to style.</param>
	/// <returns>
	/// The styled text.
	/// </returns>
	public static string Header(string text)
	{
		return Cyan + text + Reset;
	}

	/// <summary>
	/// Styles a value with white foreground color.
	/// </summary>
	/// <param name="text">Text to style.</param>
	/// <returns>
	/// The styled text.
	/// </returns>
	public static string Value(string text)
	{
		return White + text + Reset;
	}

	/// <summary>
	/// Styles a path with gray foreground color.
	/// </summary>
	/// <param name="text">Text to style.</param>
	/// <returns>
	/// The styled text.
	/// </returns>
	public static string Path(string text)
	{
		return Gray + text + Reset;
	}

	/// <summary>
	/// Styles a success message with green foreground color.
	/// </summary>
	/// <param name="text">Text to style.</param>
	/// <returns>
	/// The styled text.
	/// </returns>
	public static string Success(string text)
	{
		return Green + text + Reset;
	}

	/// <summary>
	/// Styles muted text with gray foreground color.
	/// </summary>
	/// <param name="text">Text to style.</param>
	/// <returns>
	/// The styled text.
	/// </returns>
	public static string Muted(string text)
	{
		return Gray + text + Reset;
	}
}
