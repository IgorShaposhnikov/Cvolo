using System.Diagnostics;
using System.Globalization;

namespace Cvolo.Drivers;

/// <summary>
/// Optional per-invocation timing receipt for test performance measurements.
/// Disabled by default and independent of diagnostics and compiler results.
/// </summary>
internal sealed class CompilerPhaseTimings : IDisposable
{
	/// <summary>
	/// Optional output path receiving measured phase timings.
	/// </summary>
	private readonly string? _path;

	/// <summary>
	/// Collected timing entries, or null when timing is disabled.
	/// </summary>
	private readonly List<string>? _entries;

	/// <summary>
	/// Monotonic timestamp of the previous completed phase.
	/// </summary>
	private long _previous;

	/// <summary>
	/// Creates a timing receipt writing to an optional output path.
	/// </summary>
	/// <param name="path">Destination file path, or null when timing is disabled.</param>
	private CompilerPhaseTimings(string? path)
	{
		_path = path;

		if (path is not null)
		{
			_entries = [];
			_previous = Stopwatch.GetTimestamp();
		}
	}

	/// <summary>
	/// Starts optional phase timing from the environment-configured output path.
	/// </summary>
	/// <returns>
	/// A timing receipt, enabled only when the environment variable is set.
	/// </returns>
	internal static CompilerPhaseTimings Start()
	{
		var path = Environment.GetEnvironmentVariable("CVOLO_COMPILER_TIMINGS_PATH");

		return new CompilerPhaseTimings(string.IsNullOrWhiteSpace(path) ? null : path);
	}

	/// <summary>
	/// Records the elapsed interval since the preceding completed phase.
	/// </summary>
	/// <param name="phase">Name of the phase that just completed.</param>
	internal void Mark(string phase)
	{
		if (_entries is null)
			return;

		var now = Stopwatch.GetTimestamp();
		var elapsed = Stopwatch.GetElapsedTime(_previous, now).TotalMilliseconds;
		var elapsedText = elapsed.ToString("F3", CultureInfo.InvariantCulture);
		_entries.Add(phase + "\t" + elapsedText);
		_previous = now;
	}

	/// <summary>
	/// Records the remaining phase and writes the timing receipt when enabled.
	/// </summary>
	public void Dispose()
	{
		if (_entries is null)
			return;

		Mark("remaining");

		try
		{
			File.WriteAllLines(_path!, _entries);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// Optional measurements must not change a compilation outcome.
		}
	}
}
