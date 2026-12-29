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
	private readonly ParameterEvidence[] _parameters = symbol.Parameters
		.Select(parameter => new ParameterEvidence(parameter.Name, parameter.Type.Identity, parameter.DefaultArgument, parameter.IsNoAlias))
		.ToArray();

	/// <summary>
	/// Captures immutable semantic evidence for a callable symbol before it enters a lookup cache.
	/// </summary>
	/// <param name="symbol">
	/// The callable symbol whose signature and declaration facts are captured.
	/// </param>
	/// <returns>
	/// A value-comparable evidence snapshot of the symbol.
	/// </returns>
	public static CallableLookupEvidence Capture(FunctionSymbol symbol)
	{
		return new CallableLookupEvidence(symbol);
	}

	/// <summary>
	/// Compares every captured signature, declaration, and default field for value equality.
	/// </summary>
	/// <param name="other">
	/// The other evidence snapshot to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both snapshots describe the same callable; otherwise <see langword="false"/>.
	/// </returns>
	public bool Equals(CallableLookupEvidence? other)
	{
		if (other is null)
			return false;

		if (_name != other._name || _file != other._file)
			return false;

		if (!_returnType.Equals(other._returnType))
			return false;

		if (_variadic != other._variadic || _extern != other._extern)
			return false;

		if (_kind != other._kind || _nativeAbi != other._nativeAbi)
			return false;

		if (_convention != other._convention || _noAlias != other._noAlias)
			return false;

		if (_unsafeBody != other._unsafeBody || _mustUse != other._mustUse)
			return false;

		if (_mustUseMessage != other._mustUseMessage)
			return false;

		if (_visibility != other._visibility || _safety != other._safety)
			return false;

		return _parameters.SequenceEqual(other._parameters);
	}

	/// <summary>
	/// Compares this evidence snapshot with another object for value equality.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the object is an equal evidence snapshot; otherwise <see langword="false"/>.
	/// </returns>
	public override bool Equals(object? obj)
	{
		if (obj is not CallableLookupEvidence other)
			return false;

		return Equals(other);
	}

	/// <summary>
	/// Computes a hash code over every captured signature and declaration field.
	/// </summary>
	/// <returns>
	/// A deterministic hash code for the evidence snapshot.
	/// </returns>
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
		{
			hash.Add(parameter);
		}

		return hash.ToHashCode();
	}

	/// <summary>
	/// Captures the immutable signature and default evidence of one callable parameter.
	/// </summary>
	private sealed record ParameterEvidence(string Name, TypeIdentity Type, BoundDefaultArgument? Default, bool NoAlias);
}
