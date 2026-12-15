using System.Diagnostics;
using System.Globalization;

namespace Cvolo.Drivers;

/// <summary>
/// Optional per-invocation timing receipt for test performance measurements.
/// Disabled by default and independent of diagnostics and compiler results.
/// </summary>
internal sealed class CompilerPhaseTimings : IDisposable
{
	private readonly string? _path;
	private readonly List<string>? _entries;
	private long _previous;

	private CompilerPhaseTimings(string? path)
	{
		_path = path;
		if (path is not null)
		{
			_entries = [];
			_previous = Stopwatch.GetTimestamp();
		}
	}

	internal static CompilerPhaseTimings Start()
	{
		var path = Environment.GetEnvironmentVariable("CVOLO_COMPILER_TIMINGS_PATH");
		return new CompilerPhaseTimings(string.IsNullOrWhiteSpace(path) ? null : path);
	}

	/// <summary>
	/// Records the elapsed interval since the preceding completed phase.
	/// </summary>
	internal void Mark(string phase)
	{
		if (_entries is null)
			return;

		var now = Stopwatch.GetTimestamp();
		var elapsed = Stopwatch.GetElapsedTime(_previous, now).TotalMilliseconds;
		_entries.Add(phase + "\t" + elapsed.ToString("F3", CultureInfo.InvariantCulture));
		_previous = now;
	}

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
