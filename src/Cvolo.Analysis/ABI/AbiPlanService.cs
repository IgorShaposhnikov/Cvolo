using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Composes concrete signature transport from the existing managed aggregate
/// classifier. No LLVM types or host-dependent layout decisions enter this service.
/// </summary>
public sealed class AbiPlanService(TypeLayoutService layout)
{
	/// <summary>
	/// Produces a signature only when every required native aggregate position is
	/// supported. The caller must resolve the callable and its substitution first.
	/// </summary>
	public bool TryGetSignature(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind, string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		plan = null!;
		// Even a void-only signature requires a supported target transport.
		if (!layout.Target.IsLayoutSupported)
			return false;

		if (!TryGetValue(returnType, kind, true, out var result))
			return false;

		var values = new List<AbiValuePlan>(parameters.Count);
		foreach (var parameter in parameters)
		{
			if (!TryGetValue(parameter, kind, false, out var value))
				return false;

			values.Add(value);
		}

		var convention = kind == AbiSignatureKind.Native ? callingConvention ?? "C" : callingConvention;
		plan = new AbiSignaturePlan(layout.Target, kind, convention, isVariadic, result, values);
		return true;
	}

	/// <summary>
	/// Verifies that a bound callable agrees with the signature selected for its
	/// emitted declaration. A linkage name alone cannot authorize a different signature.
	/// </summary>
	public bool MatchesNativeCallable(AbiSignaturePlan declaration, FunctionSymbol callable)
	{
		var convention = callable.CallingConvention ?? "C";
		if (!TryGetSignature(callable.ReturnType, callable.Parameters.Select(parameter => parameter.Type).ToArray(), AbiSignatureKind.Native, convention, callable.IsVariadic, out var expected))
			return false;

		return declaration.IsCompatibleWith(expected);
	}

	/// <summary>
	/// Validates the historical source declarations of compiler-owned allocation
	/// helpers against their fixed runtime transport. Only direct calls use this
	/// adapter; function addresses and ordinary native calls retain exact identity.
	/// Existing integer argument coercion widens the allocation size to ulong.
	/// </summary>
	public bool MatchesRuntimeAllocationCall(AbiSignaturePlan declaration, FunctionSymbol callable)
	{
		if (!callable.IsExtern || callable.IsVariadic || callable.Parameters.Count != 1 || (callable.CallingConvention ?? "C") != "C")
			return false;

		var parameter = callable.Parameters[0].Type;
		switch (callable.Name)
		{
			case "malloc":
				if (callable.ReturnType is not RawPointerTypeSymbol result || !result.ElementType.Equals(TypeSymbol.Void))
					return false;

				if (!parameter.Equals(TypeSymbol.Int) && !parameter.Equals(TypeSymbol.ULong))
					return false;

				return TryGetSignature(TypeSymbol.String, [TypeSymbol.ULong], AbiSignatureKind.Native, "C", false, out var allocation)
					&& declaration.IsCompatibleWith(allocation);
			case "free":
				if (!callable.ReturnType.Equals(TypeSymbol.Void) || parameter is not RawPointerTypeSymbol pointer || !pointer.ElementType.Equals(TypeSymbol.Void))
					return false;

				return TryGetSignature(TypeSymbol.Void, [TypeSymbol.String], AbiSignatureKind.Native, "C", false, out var release)
					&& declaration.IsCompatibleWith(release);
			default:
				return false;
		}
	}

	/// <summary>
	/// Checks the native callback transport against the bound target signature.
	/// A callback cannot acquire a hidden context or a variadic tail.
	/// </summary>
	public bool MatchesNativeCallback(FunctionSymbol callable, TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, string? convention)
	{
		if (callable.IsVariadic)
			return false;

		if (!TryGetSignature(returnType, parameters, AbiSignatureKind.Native, convention, false, out var expected))
			return false;

		return MatchesNativeCallable(expected, callable);
	}

	/// <summary>
	/// Selects definition-only alias attributes from established evidence.
	/// Inferred definition facts never become call-site preconditions.
	/// </summary>
	public IReadOnlyList<AbiNoAliasPlan> GetDefinitionNoAlias(FunctionSymbol callable, AbiSignaturePlan? signature)
	{
		if (signature is not null && signature.Parameters.Count != callable.Parameters.Count)
			throw new InvalidOperationException("Alias evidence does not match the callable signature.");

		var result = new List<AbiNoAliasPlan>();
		for (var i = 0; i < callable.Parameters.Count; i++)
		{
			var evidence = callable.GetNoAliasEvidence(callable.Parameters[i]);
			if (evidence == NoAliasEvidence.None)
				continue;

			var index = signature?.GetParameterAttributeIndex(i) ?? i + 1;
			result.Add(new AbiNoAliasPlan(index, evidence));
		}

		return Array.AsReadOnly(result.ToArray());
	}

	/// <summary>
	/// Describes the existing scalar promotions for native variadic arguments.
	/// Fixed arguments are governed by their declared parameter types instead.
	/// </summary>
	public static AbiScalarConversion GetVariadicScalarConversion(TypeSymbol type)
	{
		if (type.Identity.Equals(TypeSymbol.Bool.Identity) || type.Identity.Equals(TypeSymbol.Char.Identity))
			return AbiScalarConversion.ZeroExtendToInt32;

		return AbiScalarConversion.None;
	}

	/// <summary>
	/// Selects the position-dependent transport without introducing new ABI families.
	/// </summary>
	public bool TryGetValue(TypeSymbol type, AbiSignatureKind kind, bool isReturn, out AbiValuePlan plan)
	{
		plan = null!;
		if (type.Identity.IsDependent || type.OpenApplication is not null || type.Equals(TypeSymbol.Null))
			return false;

		if (type.Equals(TypeSymbol.Void) && !isReturn)
			return false;

		// A recovery sentinel or an unresolved nominal name is not a runtime type.
		if (type.GetType() == typeof(TypeSymbol) && type.Identity.Primitive == PrimitiveKind.None)
			return false;

		if (kind != AbiSignatureKind.Native || !NativeAbiAggregateClassification.RequiresTargetClassification(type))
		{
			if (type.Equals(TypeSymbol.Void))
			{
				plan = new AbiValuePlan(type, AbiPassingMode.Direct, 0, 0, 0);
				return true;
			}

			var storage = layout.SemanticQueries.Get(DirectTransport, layout.CaptureStorageQuery(type));
			if (storage is not { } facts)
				return false;

			plan = new AbiValuePlan(type, AbiPassingMode.Direct, 0, facts.Size, facts.Alignment);
			return true;
		}

		if (!NativeAbiAggregateClassification.TryGetPlan(type, layout, layout.Target.SupportsNativeAggregateAbi, isReturn, out var aggregate))
			return false;

		var mode = aggregate.Kind == NativeAggregatePassKind.DirectInteger ? AbiPassingMode.IntegerAggregate : AbiPassingMode.IndirectAggregate;
		plan = new AbiValuePlan(type, mode, aggregate.IntegerBits, aggregate.Size, aggregate.Alignment);
		return true;
	}

	private readonly record struct DirectTransportFacts(int Size, int Alignment);

	/// <summary>
	/// Direct transport uses the same concrete storage dependency as layout constants.
	/// Semantic type identity is attached by the caller in the current universe.
	/// </summary>
	private static readonly QueryDefinition<TypeLayoutService.StorageQueryKey, DirectTransportFacts?> DirectTransport = new("abi.direct.storage", (query, key) =>
	{
		var storage = query.Require(TypeLayoutService.ConcreteStorage, key);
		if (storage is not { } physical || physical.Size > int.MaxValue || physical.Alignment > int.MaxValue)
			return null;

		return new DirectTransportFacts((int)physical.Size, (int)physical.Alignment);
	}, revisionIndependent: true);
}
