using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Snapshot-local identity of a concrete transport signature. This does not
/// identify a callable declaration or provide a durable package fingerprint.
/// </summary>
public sealed class AbiSignatureIdentity : IEquatable<AbiSignatureIdentity>
{
	private readonly TargetContext _target;
	private readonly AbiSignatureKind _kind;
	private readonly string? _callingConvention;
	private readonly bool _isVariadic;
	private readonly TypeIdentity _returnType;
	private readonly TypeIdentity[] _parameters;
	private readonly OwnershipArrayStatePlan? _returnState;
	private readonly OwnershipArrayStatePlan?[] _parameterStates;
	private readonly int _hashCode;

	internal AbiSignatureIdentity(TargetContext target, AbiSignatureKind kind, string? callingConvention, bool isVariadic, TypeIdentity returnType, IEnumerable<TypeIdentity> parameters, OwnershipArrayStatePlan? returnState, IEnumerable<OwnershipArrayStatePlan?> parameterStates)
	{
		_target = target;
		_kind = kind;
		_callingConvention = callingConvention;
		_isVariadic = isVariadic;
		_returnType = returnType;
		_parameters = parameters.ToArray();
		_returnState = returnState;
		_parameterStates = parameterStates.ToArray();

		var hash = new HashCode();
		hash.Add(_target);
		hash.Add(_kind);
		hash.Add(_callingConvention, StringComparer.Ordinal);
		hash.Add(_isVariadic);
		hash.Add(_returnType);
		hash.Add(_returnState);
		foreach (var state in _parameterStates)
		{
			hash.Add(state);
		}
		hash.Add(AbiSignaturePlan.ContractRevision);
		foreach (var parameter in _parameters)
		{
			hash.Add(parameter);
		}

		_hashCode = hash.ToHashCode();
	}

	/// <summary>
	/// Checks the fixed source signature of a frozen native transport
	/// without reconstructing a target or consulting mutable symbols.
	/// </summary>
	internal bool MatchesNativeSourceSignature(TypeIdentity returnType, IEnumerable<TypeIdentity> parameters, bool isVariadic = false)
	{
		return _kind == AbiSignatureKind.Native && _callingConvention == "C" && _isVariadic == isVariadic
			&& _returnType.Equals(returnType) && _parameters.SequenceEqual(parameters);
	}

	/// <summary>
	/// Enumerates only the fixed logical storage demand of this frozen
	/// transport. Variadic operands have their own selected conversions.
	/// </summary>
	internal IEnumerable<TypeIdentity> EnumerateTypes()
	{
		yield return _returnType;
		foreach (var parameter in _parameters)
		{
			yield return parameter;
		}
	}

	/// <summary>
	/// Obtains physical transport from the authoritative ABI service
	/// using the frozen semantic identities. Equal pointer widths or
	/// parameter counts cannot substitute another target or contract.
	/// </summary>
	internal AbiSignaturePlan? ResolvePreparedPlan(AbiPlanService service, Func<TypeIdentity, TypeSymbol?> findType)
	{
		var result = findType(_returnType);
		var parameters = _parameters.Select(findType).ToArray();
		if (result is null || !result.Identity.Equals(_returnType)
			|| parameters.Where((parameter, index) => parameter is null || !parameter.Identity.Equals(_parameters[index])).Any())
			return null;

		if (!service.TryGetSignature(result, parameters.OfType<TypeSymbol>().ToArray(), _kind, _callingConvention, _isVariadic, out var plan)
			|| !Equals(plan.Identity))
			return null;

		return plan;
	}

	public bool Equals(AbiSignatureIdentity? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		return other is not null
			&& ReferenceEquals(_target, other._target)
			&& _kind == other._kind
			&& string.Equals(_callingConvention, other._callingConvention, StringComparison.Ordinal)
			&& _isVariadic == other._isVariadic
			&& _returnType.Equals(other._returnType)
			&& _parameters.SequenceEqual(other._parameters)
			&& Equals(_returnState, other._returnState)
			&& _parameterStates.SequenceEqual(other._parameterStates);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as AbiSignatureIdentity);
	}

	public override int GetHashCode()
	{
		return _hashCode;
	}
}
