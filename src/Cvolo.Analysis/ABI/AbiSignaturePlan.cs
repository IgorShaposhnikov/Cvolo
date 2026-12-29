using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Distinguishes native boundaries from the internal callable and safe thunk ABI.
/// </summary>
public enum AbiSignatureKind
{
	/// <summary>
	/// Internal callable transport without a native boundary contract.
	/// </summary>
	Internal,

	/// <summary>
	/// Native C boundary transport with target-specific ABI rules.
	/// </summary>
	Native,

	/// <summary>
	/// Managed safe delegate thunk transport with hidden context.
	/// </summary>
	SafeDelegateThunk
}

/// <summary>
/// Managed physical signature for a concrete callable shape on one immutable target.
/// Hidden return storage and thunk context are not source-level parameters.
/// </summary>
/// <remarks>
/// The signature contract fields map onto this record as follows: the target key is
/// <see cref="Target"/>, the callable identity remains the separate declaration identity
/// rather than a transport key, and convention/variadic policy are
/// <see cref="CallingConvention"/> and <see cref="IsVariadic"/>. Hidden return and thunk
/// context pieces are derived once from <see cref="HasSRet"/> and
/// <see cref="HasHiddenContext"/> through <see cref="PhysicalParameterCount"/> and
/// <see cref="GetParameterAttributeIndex"/>. Backend attributes are published in
/// <see cref="Attributes"/> with their final physical indices, and
/// <see cref="ContractRevision"/> versions the durable encoding.
/// </remarks>
public sealed class AbiSignaturePlan
{
	/// <summary>
	/// Creates a physical signature plan and derives its identity and backend attributes.
	/// </summary>
	internal AbiSignaturePlan(
		TargetContext target,
		AbiSignatureKind kind,
		string? callingConvention,
		bool isVariadic,
		AbiValuePlan returnPlan,
		IReadOnlyList<AbiValuePlan> parameters)
	{
		Target = target;
		Kind = kind;
		CallingConvention = callingConvention;
		IsVariadic = isVariadic;
		Return = returnPlan;
		Parameters = Array.AsReadOnly(parameters.ToArray());
		Identity = new AbiSignatureIdentity(
			target,
			kind,
			callingConvention,
			isVariadic,
			returnPlan.SemanticType.Identity,
			Parameters.Select(parameter => parameter.SemanticType.Identity),
			returnPlan.OwnershipState,
			Parameters.Select(parameter => parameter.OwnershipState));
		Attributes = BuildAttributes();
	}

	/// <summary>
	/// Revision of the durable external contract encoding.
	/// </summary>
	public const int ContractRevision = 3;

	/// <summary>
	/// Creates a durable descriptor only for signatures with external semantic type keys
	/// and a supported explicit target profile. Local identities cannot cross package boundaries.
	/// </summary>
	public bool TryGetExternalContract(out string contract)
	{
		return AbiExternalContract.TryEncode(this, out contract);
	}

	/// <summary>
	/// Snapshot-local identity of this concrete transport.
	/// </summary>
	public AbiSignatureIdentity Identity { get; }

	/// <summary>
	/// Immutable target layout profile used for this transport.
	/// </summary>
	public TargetContext Target { get; }

	/// <summary>
	/// Checks complete transport compatibility, not merely equal display names
	/// or equal parameter counts. Definition identity remains separate.
	/// </summary>
	public bool IsCompatibleWith(AbiSignaturePlan other)
	{
		if (!Identity.Equals(other.Identity))
			return false;

		if (!Return.Equals(other.Return))
			return false;

		if (!Parameters.SequenceEqual(other.Parameters))
			return false;

		return Attributes.SequenceEqual(other.Attributes);
	}

	/// <summary>
	/// Kind of callable boundary represented by this signature.
	/// </summary>
	public AbiSignatureKind Kind { get; }

	/// <summary>
	/// Calling convention selected for the boundary, or null when unspecified.
	/// </summary>
	public string? CallingConvention { get; }

	/// <summary>
	/// Whether the signature accepts additional variadic arguments.
	/// </summary>
	public bool IsVariadic { get; }

	/// <summary>
	/// Physical transport plan for the result value.
	/// </summary>
	public AbiValuePlan Return { get; }

	/// <summary>
	/// Physical transport plans for the fixed logical parameters.
	/// </summary>
	public IReadOnlyList<AbiValuePlan> Parameters { get; }

	/// <summary>
	/// Backend attributes in their final physical positions.
	/// </summary>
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
		ArgumentOutOfRangeException.ThrowIfNegative(logicalIndex);
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(logicalIndex, Parameters.Count);

		return logicalIndex + 1 + (HasSRet ? 1 : 0) + (HasHiddenContext ? 1 : 0);
	}

	/// <summary>
	/// Whether the result uses hidden caller-allocated return storage.
	/// </summary>
	public bool HasSRet => Return.PassingMode == AbiPassingMode.IndirectAggregate;

	/// <summary>
	/// Whether a safe delegate thunk receives hidden context.
	/// </summary>
	public bool HasHiddenContext => Kind == AbiSignatureKind.SafeDelegateThunk;

	/// <summary>
	/// Whether SysV x64 by-value aggregate attributes apply.
	/// </summary>
	public bool UsesSysVByVal => Kind == AbiSignatureKind.Native && Target.NativeAggregateFamily == NativeAggregateAbiFamily.SysVX64;

	/// <summary>
	/// Builds backend attributes from the finalized physical positions and target policy.
	/// </summary>
	private IReadOnlyList<AbiAttributePlan> BuildAttributes()
	{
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

		for (var parameterIndex = 0; parameterIndex < Parameters.Count; parameterIndex++)
		{
			var parameter = Parameters[parameterIndex];
			var index = GetParameterAttributeIndex(parameterIndex);

			if (UsesSysVByVal && parameter.PassingMode == AbiPassingMode.IndirectAggregate)
			{
				attributes.Add(new AbiAttributePlan(index, AbiAttributeKind.ByValue, parameter.SemanticType));
			}

			if (boolZeroExtension && parameter.SemanticType.Equals(TypeSymbol.Bool))
			{
				attributes.Add(new AbiAttributePlan(index, AbiAttributeKind.ZeroExtend));
			}
		}

		return Array.AsReadOnly(attributes.ToArray());
	}
}
