using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Physical transport selected for a logical argument or result.
/// </summary>
public enum AbiPassingMode
{
	Direct,
	IntegerAggregate,
	IndirectAggregate
}

/// <summary>
/// Target-specific transport of one value, independent of backend handles.
/// IntegerBits describes the coercion width for integer aggregate transport.
/// Object size and alignment describe aggregate storage, not register width.
/// </summary>
public sealed record AbiValuePlan(TypeSymbol SemanticType, AbiPassingMode PassingMode, int IntegerBits, int ObjectSize, int RequiredAlignment)
{
	/// <summary>
	/// Width of the integer load/store used to preserve the aggregate's object bytes.
	/// This is independent of its physical register width.
	/// </summary>
	public int AggregateStorageBits => PassingMode == AbiPassingMode.IntegerAggregate ? checked(ObjectSize * 8) : 0;

	/// <summary>
	/// A widened integer register carries the object bytes in its low bits.
	/// Outbound conversion zero extends; inbound conversion truncates.
	/// </summary>
	public bool RequiresAggregateWidthConversion => PassingMode == AbiPassingMode.IntegerAggregate && IntegerBits > AggregateStorageBits;
}

