namespace Cvolo.Core.Packages;

/// <summary>
/// Thrown when a .cvlib archive violates structural bounds, the magic signature,
/// Merkle verification, or any other format contract. Format errors are non-recoverable
/// by contract. Derives from <see cref="System.IO.IOException"/> because
/// <see cref="System.IO.InvalidDataException"/> is sealed in modern .NET.
/// </summary>
/// <param name="code">
/// The CVLF19xx diagnostic code identifying the exact format violation.
/// </param>
/// <param name="offset">
/// The physical byte offset where the anomaly was detected.
/// </param>
/// <param name="message">
/// A concise description of the format violation, without the diagnostic code prefix.
/// </param>
/// <param name="detail">
/// Optional extended technical context such as expected versus actual values.
/// </param>
public sealed class CvlFormatException(string code, long offset, string message, string? detail = null)
	: IOException($"{code}: {message}")
{
	/// <summary>
	/// Stores the unstamped message so <see cref="ToString"/> can format it with code and offset.
	/// </summary>
	private readonly string _message = message;

	/// <summary>
	/// The CVLF19xx diagnostic code identifying the exact format violation.
	/// </summary>
	public string Code { get; } = code;

	/// <summary>
	/// The physical byte offset where the anomaly was detected.
	/// </summary>
	public long Offset { get; } = offset;

	/// <summary>
	/// Extended technical context (expected vs actual values, etc.).
	/// </summary>
	public string? Detail { get; } = detail;

	/// <summary>
	/// Formats the diagnostic code, offset, message, and optional detail into a readable failure string.
	/// </summary>
	/// <returns>
	/// A header line with the code and offset, followed by the detail on a second line when present.
	/// </returns>
	public override string ToString()
	{
		var baseString = $"[{Code} at offset 0x{Offset:X8}]: {_message}";

		return Detail is not null ? $"{baseString}\nDetail: {Detail}" : baseString;
	}
}
