namespace Cvolo.Core.Diagnostics;

/// <summary>
/// Half-open span of source text identified by a start offset and length.
/// </summary>
/// <param name="start">Inclusive start offset.</param>
/// <param name="length">Number of characters covered by the span.</param>
public readonly struct TextSpan(int start, int length)
{
	/// <summary>
	/// Inclusive start offset.
	/// </summary>
	public int Start { get; } = start;

	/// <summary>
	/// Number of characters covered by the span.
	/// </summary>
	public int Length { get; } = length;

	/// <summary>
	/// Exclusive end offset computed from the start and length.
	/// </summary>
	public int End => Start + Length;

	/// <summary>
	/// Creates a span from inclusive start and exclusive end offsets.
	/// </summary>
	/// <param name="start">Inclusive start offset.</param>
	/// <param name="end">Exclusive end offset.</param>
	/// <returns>
	/// The span covering the requested bounds.
	/// </returns>
	public static TextSpan FromBounds(int start, int end)
	{
		return new(start, end - start);
	}
}
