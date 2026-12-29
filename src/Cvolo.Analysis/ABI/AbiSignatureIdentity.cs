using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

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

	/// <summary>
	/// Creates a frozen identity for one concrete transport and its ownership states.
	/// </summary>
	internal AbiSignatureIdentity(
		TargetContext target,
		AbiSignatureKind kind,
		string? callingConvention,
		bool isVariadic,
		TypeIdentity returnType,
		IEnumerable<TypeIdentity> parameters,
		OwnershipArrayStatePlan? returnState,
		IEnumerable<OwnershipArrayStatePlan?> parameterStates)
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
		if (_kind != AbiSignatureKind.Native)
			return false;

		if (_callingConvention != "C")
			return false;

		if (_isVariadic != isVariadic)
			return false;

		if (!_returnType.Equals(returnType))
			return false;

		return _parameters.SequenceEqual(parameters);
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
		var returnType = findType(_returnType);
		var parameters = _parameters
			.Select(findType)
			.ToArray();

		if (returnType is null || !returnType.Identity.Equals(_returnType))
			return null;

		var resolvedParameters = new TypeSymbol[parameters.Length];

		for (var parameterIndex = 0; parameterIndex < parameters.Length; parameterIndex++)
		{
			var parameter = parameters[parameterIndex];

			if (parameter is null || !parameter.Identity.Equals(_parameters[parameterIndex]))
				return null;

			resolvedParameters[parameterIndex] = parameter;
		}

		if (!service.TryGetSignature(
			returnType,
			resolvedParameters,
			_kind,
			_callingConvention,
			_isVariadic,
			out var plan))
		{
			return null;
		}

		if (!Equals(plan.Identity))
			return null;

		return plan;
	}

	/// <summary>
	/// Compares two frozen identities for structural equality.
	/// </summary>
	public bool Equals(AbiSignatureIdentity? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		if (other is null)
			return false;

		if (!_target.Equals(other._target))
			return false;

		if (_kind != other._kind)
			return false;

		if (!string.Equals(_callingConvention, other._callingConvention, StringComparison.Ordinal))
			return false;

		if (_isVariadic != other._isVariadic)
			return false;

		if (!_returnType.Equals(other._returnType))
			return false;

		if (!_parameters.SequenceEqual(other._parameters))
			return false;

		if (!Equals(_returnState, other._returnState))
			return false;

		return _parameterStates.SequenceEqual(other._parameterStates);
	}

	/// <summary>
	/// Compares this identity with another object by type and value.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return Equals(obj as AbiSignatureIdentity);
	}

	/// <summary>
	/// Returns the cached snapshot-local identity hash.
	/// </summary>
	public override int GetHashCode()
	{
		return _hashCode;
	}
}
