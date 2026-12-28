using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Scalar promotion applied to a logical argument or result at a native boundary.
/// </summary>
public enum AbiScalarConversion
{
	/// <summary>
	/// Keeps the scalar in its original representation.
	/// </summary>
	None,

	/// <summary>
	/// Promotes a smaller unsigned scalar to a zero-extended 32-bit integer.
	/// </summary>
	ZeroExtendToInt32,

	/// <summary>
	/// Promotes a signed subword scalar to a sign-extended 32-bit integer.
	/// </summary>
	SignExtendToInt32,

	/// <summary>
	/// Promotes a single-precision float to a double in a variadic argument.
	/// </summary>
	FloatToDouble
}

/// <summary>
/// Physical transport selected for a logical argument or result.
/// </summary>
public enum AbiPassingMode
{
	/// <summary>
	/// Passes a scalar directly in a register or stack slot.
	/// </summary>
	Direct,

	/// <summary>
	/// Passes aggregate bytes in a widened integer register.
	/// </summary>
	IntegerAggregate,

	/// <summary>
	/// Passes a pointer to aggregate storage owned by the caller.
	/// </summary>
	IndirectAggregate
}

/// <summary>
/// Target-specific transport of one value, independent of backend handles.
/// IntegerBits describes the coercion width for integer aggregate transport.
/// Object size and alignment describe physical object storage, not register width.
/// Only a void result has no storage alignment.
/// </summary>
/// <remarks>
/// Logical position is supplied by the containing return or parameter slot rather than
/// duplicated on each value. <see cref="PassingMode"/> selects the single admitted
/// physical piece shape: direct scalar transport, an integer register carrying
/// <see cref="IntegerBits"/> with <see cref="AggregateStorageBits"/> object bytes, or an
/// indirect pointer. Coercion and boundary conversions are expressed by the producer's
/// passing mode, width facts and <see cref="AbiScalarConversion"/> rather than a second
/// mutable conversion pipeline. Signature attributes remain centralized on
/// <see cref="AbiSignaturePlan.Attributes"/>, and <see cref="OwnershipState"/> is the
/// explicit runtime-transport seam.
/// </remarks>
/// <param name="SemanticType">
/// Managed semantic type transported at this slot.
/// </param>
/// <param name="PassingMode">
/// Physical piece shape selected for the value.
/// </param>
/// <param name="IntegerBits">
/// Integer coercion width in bits for aggregate transport; zero for direct scalar transport.
/// </param>
/// <param name="ObjectSize">
/// Physical object size in bytes.
/// </param>
/// <param name="RequiredAlignment">
/// Required storage alignment in bytes, or zero for a void result.
/// </param>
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
	public bool IsBooleanValue
	{
		get => PassingMode == AbiPassingMode.Direct
			&& SemanticType.Identity.Equals(TypeSymbol.Bool.Identity);
	}

	/// <summary>
	/// A widened integer register carries the object bytes in its low bits.
	/// Outbound conversion zero extends; inbound conversion truncates.
	/// </summary>
	public bool RequiresAggregateWidthConversion => PassingMode == AbiPassingMode.IntegerAggregate && IntegerBits > AggregateStorageBits;
}

