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
public sealed record AbiValuePlan(TypeSymbol SemanticType, AbiPassingMode PassingMode, int IntegerBits, int ObjectSize, int RequiredAlignment);
