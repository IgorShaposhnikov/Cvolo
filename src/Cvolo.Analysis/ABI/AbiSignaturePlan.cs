using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;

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
		Identity = new AbiSignatureIdentity(target, kind, callingConvention, isVariadic, returnPlan.SemanticType.Identity, Parameters.Select(parameter => parameter.SemanticType.Identity),
			returnPlan.OwnershipState, Parameters.Select(parameter => parameter.OwnershipState));

		var attributes = new List<AbiAttributePlan>();
		if (HasSRet)
		{
			attributes.Add(new AbiAttributePlan(1, AbiAttributeKind.StructureReturn, Return.SemanticType));
		}

		var boolZeroExtension = Kind == AbiSignatureKind.Native && NativeBoolAbiPolicy.UsesZeroExtension(Target.Triple);
		if (boolZeroExtension && Return.SemanticType.Equals(TypeSymbol.Bool))
		{
			attributes.Add(new AbiAttributePlan(0, AbiAttributeKind.ZeroExtend));
		}

		for (var i = 0; i < Parameters.Count; i++)
		{
			var parameter = Parameters[i];
			var index = GetParameterAttributeIndex(i);
			if (UsesSysVByVal && parameter.PassingMode == AbiPassingMode.IndirectAggregate)
			{
				attributes.Add(new AbiAttributePlan(index, AbiAttributeKind.ByValue, parameter.SemanticType));
			}

			if (boolZeroExtension && parameter.SemanticType.Equals(TypeSymbol.Bool))
			{
				attributes.Add(new AbiAttributePlan(index, AbiAttributeKind.ZeroExtend));
			}
		}

		Attributes = Array.AsReadOnly(attributes.ToArray());
	}

	public const int ContractRevision = 3;

	/// <summary>
	/// Creates a durable descriptor only for signatures with external semantic type keys
	/// and a supported explicit target profile. Local identities cannot cross package boundaries.
	/// </summary>
	public bool TryGetExternalContract(out string contract)
	{
		return AbiExternalContract.TryEncode(this, out contract);
	}

	public AbiSignatureIdentity Identity { get; }

	public TargetContext Target { get; }

	/// <summary>
	/// Checks complete transport compatibility, not merely equal display names
	/// or equal parameter counts. Definition identity remains separate.
	/// </summary>
	public bool IsCompatibleWith(AbiSignaturePlan other)
	{
		return Identity.Equals(other.Identity)
			&& Return.Equals(other.Return)
			&& Parameters.SequenceEqual(other.Parameters)
			&& Attributes.SequenceEqual(other.Attributes);
	}
	public AbiSignatureKind Kind { get; }
	public string? CallingConvention { get; }
	public bool IsVariadic { get; }
	public AbiValuePlan Return { get; }
	public IReadOnlyList<AbiValuePlan> Parameters { get; }
	public IReadOnlyList<AbiAttributePlan> Attributes { get; }

	/// <summary>
	/// Number of fixed physical parameters, including hidden ABI pieces.
	/// </summary>
	public int PhysicalParameterCount => Parameters.Count + (HasSRet ? 1 : 0) + (HasHiddenContext ? 1 : 0);

	/// <summary>
	/// Returns the one-based backend attribute position of a logical parameter.
	/// Position zero is reserved for return attributes.
	/// </summary>
	public int GetParameterAttributeIndex(int logicalIndex)
	{
		if (logicalIndex < 0 || logicalIndex >= Parameters.Count)
			throw new ArgumentOutOfRangeException(nameof(logicalIndex));

		return logicalIndex + 1 + (HasSRet ? 1 : 0) + (HasHiddenContext ? 1 : 0);
	}

	public bool HasSRet => Return.PassingMode == AbiPassingMode.IndirectAggregate;
	public bool HasHiddenContext => Kind == AbiSignatureKind.SafeDelegateThunk;
	public bool UsesSysVByVal => Kind == AbiSignatureKind.Native && Target.NativeAggregateFamily == NativeAggregateAbiFamily.SysVX64;
}
