namespace Cvolo.Packaging;

/// <summary>
/// Thrown when a packaging operation violates the package-manager contract.
/// The <see cref="Code"/> identifies the exact CVLP3xxx diagnostic.
/// </summary>
/// <param name="code">
/// The CVLP3xxx diagnostic code that identifies the failure.
/// </param>
/// <param name="message">
/// The human-readable failure description prefixed with the diagnostic code.
/// </param>
/// <param name="detail">
/// Optional extended technical context, such as expected versus actual values.
/// </param>
public sealed class PackageException(string code, string message, string? detail = null)
	: Exception($"{code}: {message}")
{
	/// <summary>
	/// Stores the raw failure message so formatting can add the diagnostic code prefix once.
	/// </summary>
	private readonly string _message = message;

	/// <summary>
	/// The CVLP3xxx diagnostic code identifying the failure.
	/// </summary>
	public string Code { get; } = code;

	/// <summary>
	/// Extended technical context (e.g. expected vs actual values).
	/// </summary>
	public string? Detail { get; } = detail;

	/// <summary>
	/// Formats the exception with the diagnostic code and appends the optional detail
	/// when technical context was supplied.
	/// </summary>
	/// <returns>
	/// The formatted diagnostic text, including the detail section when present.
	/// </returns>
	public override string ToString()
	{
		var baseString = $"[{Code}]: {_message}";

		return Detail is not null ? $"{baseString}\nDetail: {Detail}" : baseString;
	}
}
