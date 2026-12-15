using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Physical transport selected for a logical argument or result.
/// </summary>
public enum AbiScalarConversion
{
	None,
	ZeroExtendToInt32,
	SignExtendToInt32,
	FloatToDouble
}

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
/// Object size and alignment describe physical object storage, not register width.
/// Only a void result has no storage alignment.
/// </summary>
public sealed record AbiValuePlan(TypeSymbol SemanticType, AbiPassingMode PassingMode, int IntegerBits, int ObjectSize, int RequiredAlignment)
{
	/// <summary>
	/// Compiler-private state transported alongside a direct owning array.
	/// ObjectSize and RequiredAlignment still describe the payload alone.
	/// </summary>
	public OwnershipArrayStatePlan? OwnershipState { get; init; }

	/// <summary>
	/// Width of the integer load/store used to preserve the aggregate's object bytes.
	/// This is independent of its physical register width.
	/// </summary>
	public int AggregateStorageBits => PassingMode == AbiPassingMode.IntegerAggregate ? checked(ObjectSize * 8) : 0;

	/// <summary>
	/// The canonical native boolean value uses one bit, independently of object storage.
	/// </summary>
	public bool IsBooleanValue => PassingMode == AbiPassingMode.Direct && SemanticType.Identity.Equals(TypeSymbol.Bool.Identity);

	/// <summary>
	/// A widened integer register carries the object bytes in its low bits.
	/// Outbound conversion zero extends; inbound conversion truncates.
	/// </summary>
	public bool RequiresAggregateWidthConversion => PassingMode == AbiPassingMode.IntegerAggregate && IntegerBits > AggregateStorageBits;
}

