using Cvolo.Analysis.Layout;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Distinguishes native boundaries from the internal callable and safe thunk ABI.
/// </summary>
public enum AbiSignatureKind
{
	Internal,
	Native,
	SafeDelegateThunk
}

/// <summary>
/// Managed physical signature for a concrete callable shape on one immutable target.
/// Hidden return storage and thunk context are not source-level parameters.
/// </summary>
public sealed class AbiSignaturePlan
{
	internal AbiSignaturePlan(TargetContext target, AbiSignatureKind kind, string? callingConvention, bool isVariadic, AbiValuePlan returnPlan, IReadOnlyList<AbiValuePlan> parameters)
	{
		Target = target;
		Kind = kind;
		CallingConvention = callingConvention;
		IsVariadic = isVariadic;
		Return = returnPlan;
		Parameters = Array.AsReadOnly(parameters.ToArray());
	}

	public TargetContext Target { get; }
	public AbiSignatureKind Kind { get; }
	public string? CallingConvention { get; }
	public bool IsVariadic { get; }
	public AbiValuePlan Return { get; }
	public IReadOnlyList<AbiValuePlan> Parameters { get; }
	public bool HasSRet => Return.PassingMode == AbiPassingMode.IndirectAggregate;
	public bool HasHiddenContext => Kind == AbiSignatureKind.SafeDelegateThunk;
	public bool UsesSysVByVal => Kind == AbiSignatureKind.Native && Target.NativeAggregateFamily == NativeAggregateAbiFamily.SysVX64;
}
