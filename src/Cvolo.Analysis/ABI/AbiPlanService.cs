using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Composes concrete signature transport from the existing managed aggregate
/// classifier. No LLVM types or host-dependent layout decisions enter this service.
/// </summary>
public sealed class AbiPlanService(TypeLayoutService layout, Func<TypeSymbol, bool>? needsDestruction = null)
{
	/// <summary>
	/// Produces a signature only when every required native aggregate position is
	/// supported. The caller must resolve the callable and its substitution first.
	/// </summary>
	public bool TryGetSignature(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind, string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		plan = null!;
		if (!layout.Target.IsLayoutSupported
			|| kind == AbiSignatureKind.SafeDelegateThunk && (GetOwnershipArrayState(returnType) is not null
				|| parameters.Any(parameter => GetOwnershipArrayState(parameter) is not null)))
			return false;

		var resultKey = CaptureValue(returnType, kind, true);
		if (resultKey is null)
			return false;

		var keys = new List<ValueKey>(parameters.Count);
		foreach (var parameter in parameters)
		{
			var key = CaptureValue(parameter, kind, false);
			if (key is null)
				return false;

			keys.Add(key);
		}

		var convention = kind == AbiSignatureKind.Native ? callingConvention ?? "C" : callingConvention;
		var signature = new SignatureKey(layout.Target.Triple, layout.PointerBytes, kind, convention, isVariadic, resultKey, new ParameterKeys(keys));
		var transport = layout.SemanticQueries.Get(SignatureTransport, signature);
		if (transport is null)
			return false;

		// Reattach semantic identity in the current universe. Only the physical
		// transport is reusable, never a prior AbiSignaturePlan or TypeSymbol.
		var values = parameters.Select((parameter, index) => AttachState(transport.Parameters[index].Attach(parameter), kind)).ToArray();
		plan = new AbiSignaturePlan(layout.Target, kind, convention, isVariadic, AttachState(transport.Return.Attach(returnType), kind), values);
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
	/// Inferred definition facts never become call-site preconditions
	/// or attributes of an imported declaration without its local body.
	/// </summary>
	public IReadOnlyList<AbiNoAliasPlan> GetDefinitionNoAlias(FunctionSymbol callable, AbiSignaturePlan? signature, bool isDefinition = true)
	{
		if (signature is not null && signature.Parameters.Count != callable.Parameters.Count)
			throw new InvalidOperationException("Alias evidence does not match the callable signature.");

		var result = new List<AbiNoAliasPlan>();
		for (var i = 0; i < callable.Parameters.Count; i++)
		{
			var evidence = callable.GetNoAliasEvidence(callable.Parameters[i]);
			if (!isDefinition)
				evidence &= NoAliasEvidence.ExplicitAssertion;

			if (evidence == NoAliasEvidence.None)
				continue;

			var index = signature?.GetParameterAttributeIndex(i) ?? i + 1;
			result.Add(new AbiNoAliasPlan(index, evidence));
		}

		return Array.AsReadOnly(result.ToArray());
	}

	/// <summary>
	/// Describes C default scalar argument promotions for the native variadic tail.
	/// Fixed arguments are governed by their declared parameter types instead.
	/// </summary>
	public static AbiScalarConversion GetVariadicScalarConversion(TypeSymbol type)
	{
		return GetVariadicScalarConversion(type.Identity);
	}

	/// <summary>
	/// Applies the same transport rule to a frozen semantic identity.
	/// </summary>
	internal static AbiScalarConversion GetVariadicScalarConversion(TypeIdentity type)
	{
		if (type.Equals(TypeSymbol.Bool.Identity) || type.Equals(TypeSymbol.Char.Identity)
			|| type.Equals(TypeSymbol.Byte.Identity) || type.Equals(TypeSymbol.UShort.Identity))
			return AbiScalarConversion.ZeroExtendToInt32;

		if (type.Equals(TypeSymbol.SByte.Identity) || type.Equals(TypeSymbol.Short.Identity))
			return AbiScalarConversion.SignExtendToInt32;

		if (type.Equals(TypeSymbol.Float.Identity))
			return AbiScalarConversion.FloatToDouble;

		return AbiScalarConversion.None;
	}

	/// <summary>
	/// Selects the position-dependent transport without introducing new ABI families.
	/// </summary>
	public bool TryGetValue(TypeSymbol type, AbiSignatureKind kind, bool isReturn, out AbiValuePlan plan)
	{
		plan = null!;
		var key = CaptureValue(type, kind, isReturn);
		if (key is null)
			return false;

		var value = layout.SemanticQueries.Get(ValueTransport, key);
		if (value is not { } facts)
			return false;

		if (kind == AbiSignatureKind.SafeDelegateThunk && GetOwnershipArrayState(type) is not null)
			return false;

		plan = AttachState(facts.Attach(type), kind);
		return true;
	}

	/// <summary>
	/// Selects the direct owning fixed-array contract from the concrete
	/// type and bound destruction obligation, never caller liveness.
	/// </summary>
	public OwnershipArrayStatePlan? GetOwnershipArrayState(TypeSymbol type)
	{
		return type is ArrayTypeSymbol { Size: > 0 } array
			&& !array.Identity.IsDependent && !array.ElementType.Identity.IsDependent
			&& array.OpenApplication is null && array.ElementType.OpenApplication is null
			&& needsDestruction?.Invoke(array.ElementType) == true
			? new OwnershipArrayStatePlan(array.Identity, array.ElementType.Identity, array.Size) : null;
	}

	private AbiValuePlan AttachState(AbiValuePlan plan, AbiSignatureKind kind)
	{
		return kind == AbiSignatureKind.Internal
			? plan with { OwnershipState = GetOwnershipArrayState(plan.SemanticType) } : plan;
	}

	private ValueKey? CaptureValue(TypeSymbol type, AbiSignatureKind kind, bool isReturn)
	{
		if (type.Identity.IsDependent || type.OpenApplication is not null || type.Equals(TypeSymbol.Null))
			return null;

		if (type.Equals(TypeSymbol.Void))
			return isReturn ? new ValueKey(null, null) : null;

		if (type.GetType() == typeof(TypeSymbol) && type.Identity.Primitive == PrimitiveKind.None)
			return null;

		if (kind != AbiSignatureKind.Native || !NativeAbiAggregateClassification.RequiresTargetClassification(type))
			return new ValueKey(layout.CaptureStorageQuery(type), null);

		var native = NativeAbiAggregateClassification.CaptureTransport(type, layout, layout.Target.SupportsNativeAggregateAbi, isReturn);
		return native is null ? null : new ValueKey(null, native);
	}

	private sealed record ValueKey(TypeLayoutService.StorageQueryKey? Direct, NativeAbiAggregateClassification.NativeTransportKey? Native);

	private readonly record struct ValueFacts(AbiPassingMode Mode, int IntegerBits, int Size, int Alignment)
	{
		public AbiValuePlan Attach(TypeSymbol type)
		{
			return new AbiValuePlan(type, Mode, IntegerBits, Size, Alignment);
		}
	}

	private static readonly QueryDefinition<ValueKey, ValueFacts?> ValueTransport = new("abi.value", EvaluateValue, revisionIndependent: true);

	private static ValueFacts? EvaluateValue(QueryContext query, ValueKey key)
	{
		if (key.Native is { } native)
		{
			var aggregate = query.Require(NativeAbiAggregateClassification.NativeTransport, native);
			if (aggregate is not { } facts)
				return null;

			var mode = facts.Kind == NativeAggregatePassKind.DirectInteger ? AbiPassingMode.IntegerAggregate : AbiPassingMode.IndirectAggregate;
			return new ValueFacts(mode, facts.IntegerBits, facts.Size, facts.Alignment);
		}

		if (key.Direct is not { } direct)
			return new ValueFacts(AbiPassingMode.Direct, 0, 0, 0);

		var storage = query.Require(DirectTransport, direct);
		return storage is { } value ? new ValueFacts(AbiPassingMode.Direct, 0, value.Size, value.Alignment) : null;
	}

	private sealed record SignatureKey(string TargetTriple, int PointerBytes, AbiSignatureKind Kind, string? Convention, bool IsVariadic, ValueKey Return, ParameterKeys Parameters);

	private sealed record SignatureFacts(ValueFacts Return, IReadOnlyList<ValueFacts> Parameters);

	private sealed class ParameterKeys(IEnumerable<ValueKey> keys) : IEquatable<ParameterKeys>
	{
		public IReadOnlyList<ValueKey> Items { get; } = Array.AsReadOnly(keys.ToArray());

		public bool Equals(ParameterKeys? other)
		{
			return other is not null && Items.SequenceEqual(other.Items);
		}

		public override bool Equals(object? obj)
		{
			return obj is ParameterKeys other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			foreach (var key in Items)
				hash.Add(key);

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Composes the full ordered physical signature through the value and storage
	/// queries. Unsupported positions reject the complete signature, not a partial plan.
	/// </summary>
	private static readonly QueryDefinition<SignatureKey, SignatureFacts?> SignatureTransport = new("abi.signature", (query, key) =>
	{
		var result = query.Require(ValueTransport, key.Return);
		if (result is not { } returnFacts)
			return null;

		var parameters = new List<ValueFacts>();
		foreach (var parameter in key.Parameters.Items)
		{
			var value = query.Require(ValueTransport, parameter);
			if (value is not { } facts)
				return null;

			parameters.Add(facts);
		}

		return new SignatureFacts(returnFacts, parameters.AsReadOnly());
	}, revisionIndependent: true);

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
