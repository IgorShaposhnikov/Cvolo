using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Captures immutable callable evidence, including bound default values and
/// the exact semantic type identities. The lookup result still contains only
/// indices into the current registration table.
/// </summary>
internal sealed class CallableLookupEvidence(FunctionSymbol symbol) : IEquatable<CallableLookupEvidence>
{
	private readonly string _name = symbol.Name;
	private readonly string? _file = symbol.DeclaringUnit?.Context.FilePath;
	private readonly TypeIdentity _returnType = symbol.ReturnType.Identity;
	private readonly bool _variadic = symbol.IsVariadic;
	private readonly bool _extern = symbol.IsExtern;
	private readonly CallableKind _kind = symbol.CallableKind;
	private readonly bool _nativeAbi = symbol.IsNativeAbi;
	private readonly string? _convention = symbol.CallingConvention;
	private readonly bool _noAlias = symbol.IsNoAlias;
	private readonly bool _unsafeBody = symbol.IsUnsafeBody;
	private readonly bool _mustUse = symbol.IsMustUse;
	private readonly string? _mustUseMessage = symbol.MustUseMessage;
	private readonly string _visibility = symbol.Visibility.ToString();
	private readonly string _safety = symbol.SafetyTier.ToString();
	private readonly ParameterEvidence[] _parameters = symbol.Parameters.Select(parameter =>
		new ParameterEvidence(parameter.Name, parameter.Type.Identity, parameter.DefaultArgument, parameter.IsNoAlias)).ToArray();

	public static CallableLookupEvidence Capture(FunctionSymbol symbol)
	{
		return new CallableLookupEvidence(symbol);
	}

	public bool Equals(CallableLookupEvidence? other)
	{
		return other is not null && _name == other._name && _file == other._file
			&& _returnType.Equals(other._returnType) && _variadic == other._variadic
			&& _extern == other._extern && _kind == other._kind
			&& _nativeAbi == other._nativeAbi && _convention == other._convention
			&& _noAlias == other._noAlias && _unsafeBody == other._unsafeBody
			&& _mustUse == other._mustUse && _mustUseMessage == other._mustUseMessage
			&& _visibility == other._visibility && _safety == other._safety
			&& _parameters.SequenceEqual(other._parameters);
	}

	public override bool Equals(object? obj)
	{
		return obj is CallableLookupEvidence other && Equals(other);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(_name, StringComparer.Ordinal);
		hash.Add(_file, StringComparer.Ordinal);
		hash.Add(_returnType);
		hash.Add(_variadic);
		hash.Add(_extern);
		hash.Add(_kind);
		hash.Add(_nativeAbi);
		hash.Add(_convention, StringComparer.Ordinal);
		hash.Add(_noAlias);
		hash.Add(_unsafeBody);
		hash.Add(_mustUse);
		hash.Add(_mustUseMessage, StringComparer.Ordinal);
		hash.Add(_visibility, StringComparer.Ordinal);
		hash.Add(_safety, StringComparer.Ordinal);
		foreach (var parameter in _parameters)
			hash.Add(parameter);

		return hash.ToHashCode();
	}

	private sealed record ParameterEvidence(string Name, TypeIdentity Type, BoundDefaultArgument? Default, bool NoAlias);
}
