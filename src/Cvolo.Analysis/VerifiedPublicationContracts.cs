using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis;

/// <summary>
/// Declaration-bound publication facts from final executable admission.
/// Symbol references are exact lookup keys; the answers are the captured
/// plans and values, not a later read of mutable semantic declarations.
/// </summary>
internal sealed class VerifiedPublicationContracts(
	ImmutableDictionary<FunctionSymbol, AbiSignaturePlan> abis,
	ImmutableDictionary<FunctionSymbol, ImmutableArray<BoundDefaultArgument?>> defaults,
	ImmutableDictionary<TypeSymbol, (DefaultabilityState State, string? Reason)> defaultability)
{
	internal bool TryGetAbi(FunctionSymbol declaration, out AbiSignaturePlan abi)
	{
		return abis.TryGetValue(declaration, out abi!);
	}

	/// <summary>
	/// A known parameter with no default is different from an unknown
	/// declaration or a parameter outside its captured ordinary signature.
	/// </summary>
	internal bool TryGetDefaultArgument(FunctionSymbol declaration, int index, out BoundDefaultArgument? argument)
	{
		argument = null;
		if (!defaults.TryGetValue(declaration, out var arguments) || index < 0 || index >= arguments.Length)
			return false;

		argument = arguments[index];
		return true;
	}

	internal bool TryGetDefaultability(TypeSymbol type, out (DefaultabilityState State, string? Reason) fact)
	{
		return defaultability.TryGetValue(type, out fact);
	}
}
