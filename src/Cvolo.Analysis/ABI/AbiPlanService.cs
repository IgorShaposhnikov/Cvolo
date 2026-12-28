using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Composes concrete signature transport from the existing managed aggregate
/// classifier. No LLVM types or host-dependent layout decisions enter this service.
/// </summary>
/// <param name="layout">
/// Layout service providing the target profile and storage queries.
/// </param>
/// <param name="needsDestruction">
/// Optional predicate identifying elements with destruction obligations.
/// </param>
public sealed class AbiPlanService(TypeLayoutService layout, Func<TypeSymbol, bool>? needsDestruction = null)
{
	/// <summary>
	/// Produces a signature only when every required native aggregate position is
	/// supported. The caller must resolve the callable and its substitution first.
	/// </summary>
	public bool TryGetSignature(
		TypeSymbol returnType,
		IReadOnlyList<TypeSymbol> parameters,
		AbiSignatureKind kind,
		string? callingConvention,
		bool isVariadic,
		out AbiSignaturePlan plan)
	{
		plan = null!;

		if (!layout.Target.IsLayoutSupported)
			return false;

		if (kind == AbiSignatureKind.SafeDelegateThunk && HasOwnershipArrayState(returnType, parameters))
			return false;

		var returnKey = CaptureValue(returnType, kind, isReturn: true);
		if (returnKey is null)
			return false;

		var parameterKeys = new List<ValueKey>(parameters.Count);
		foreach (var parameter in parameters)
		{
			var parameterKey = CaptureValue(parameter, kind, isReturn: false);

			if (parameterKey is null)
				return false;

			parameterKeys.Add(parameterKey);
		}

		var effectiveConvention = kind == AbiSignatureKind.Native ? callingConvention ?? "C" : callingConvention;
		var signatureKey = new SignatureKey(
			layout.Target.Triple,
			layout.PointerBytes,
			kind,
			effectiveConvention,
			isVariadic,
			returnKey,
			new ParameterKeys(parameterKeys));
		var signatureFacts = layout.SemanticQueries.Get(SignatureTransport, signatureKey);

		if (signatureFacts is null)
			return false;

		// Reattach semantic identity in the current universe. Only the physical
		// transport is reusable, never a prior AbiSignaturePlan or TypeSymbol.
		var parameterPlans = new AbiValuePlan[parameters.Count];

		for (var parameterIndex = 0; parameterIndex < parameters.Count; parameterIndex++)
		{
			parameterPlans[parameterIndex] = AttachState(
				signatureFacts.Parameters[parameterIndex].Attach(parameters[parameterIndex]),
				kind);
		}

		var returnPlan = AttachState(signatureFacts.Return.Attach(returnType), kind);
		plan = new AbiSignaturePlan(
			layout.Target,
			kind,
			effectiveConvention,
			isVariadic,
			returnPlan,
			parameterPlans);

		return true;
	}

	/// <summary>
	/// Verifies that a bound callable agrees with the signature selected for its
	/// emitted declaration. A linkage name alone cannot authorize a different signature.
	/// </summary>
	public bool MatchesNativeCallable(AbiSignaturePlan declaration, FunctionSymbol callable)
	{
		var convention = callable.CallingConvention ?? "C";
		var parameterTypes = callable.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();

		if (!TryGetSignature(
			callable.ReturnType,
			parameterTypes,
			AbiSignatureKind.Native,
			convention,
			callable.IsVariadic,
			out var expected))
		{
			return false;
		}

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
		if (!callable.IsExtern)
			return false;

		if (callable.IsVariadic)
			return false;

		if (callable.Parameters.Count != 1)
			return false;

		if ((callable.CallingConvention ?? "C") != "C")
			return false;

		var parameterType = callable.Parameters[0].Type;

		return callable.Name switch
		{
			"malloc" => MatchesRuntimeMallocCall(declaration, callable.ReturnType, parameterType),
			"free" => MatchesRuntimeFreeCall(declaration, callable.ReturnType, parameterType),
			_ => false,
		};
	}

	/// <summary>
	/// Checks the native callback transport against the bound target signature.
	/// A callback cannot acquire a hidden context or a variadic tail.
	/// </summary>
	public bool MatchesNativeCallback(FunctionSymbol callable, TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, string? convention)
	{
		if (callable.IsVariadic)
			return false;

		if (!TryGetSignature(returnType, parameters, AbiSignatureKind.Native, convention, isVariadic: false, out var expected))
		{
			return false;
		}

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

		var plans = new List<AbiNoAliasPlan>();

		for (var parameterIndex = 0; parameterIndex < callable.Parameters.Count; parameterIndex++)
		{
			var evidence = callable.GetNoAliasEvidence(callable.Parameters[parameterIndex]);

			if (!isDefinition)
			{
				evidence &= NoAliasEvidence.ExplicitAssertion;
			}

			if (evidence == NoAliasEvidence.None)
				continue;

			var index = signature?.GetParameterAttributeIndex(parameterIndex) ?? parameterIndex + 1;
			plans.Add(new AbiNoAliasPlan(index, evidence));
		}

		return Array.AsReadOnly(plans.ToArray());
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
		if (IsZeroExtendedVariadicType(type))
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

		var valueKey = CaptureValue(type, kind, isReturn: isReturn);
		if (valueKey is null)
			return false;

		var transportFacts = layout.SemanticQueries.Get(ValueTransport, valueKey);
		if (transportFacts is not { } facts)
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
		if (type is not ArrayTypeSymbol { Size: > 0 } array)
			return null;

		if (array.Identity.IsDependent || array.ElementType.Identity.IsDependent)
			return null;

		if (array.OpenApplication is not null || array.ElementType.OpenApplication is not null)
			return null;

		if (needsDestruction?.Invoke(array.ElementType) != true)
			return null;

		return new OwnershipArrayStatePlan(array.Identity, array.ElementType.Identity, array.Size);
	}

	/// <summary>
	/// Validates the legacy malloc declaration against the runtime allocation signature.
	/// </summary>
	private bool MatchesRuntimeMallocCall(AbiSignaturePlan declaration, TypeSymbol returnType, TypeSymbol parameterType)
	{
		if (returnType is not RawPointerTypeSymbol returnPointer)
			return false;

		if (!returnPointer.ElementType.Equals(TypeSymbol.Void))
			return false;

		if (!parameterType.Equals(TypeSymbol.Int) && !parameterType.Equals(TypeSymbol.ULong))
			return false;

		if (!TryGetSignature(TypeSymbol.String, [TypeSymbol.ULong], AbiSignatureKind.Native, "C", isVariadic: false, out var allocationPlan))
		{
			return false;
		}

		return declaration.IsCompatibleWith(allocationPlan);
	}

	/// <summary>
	/// Validates the legacy free declaration against the runtime release signature.
	/// </summary>
	private bool MatchesRuntimeFreeCall(AbiSignaturePlan declaration, TypeSymbol returnType, TypeSymbol parameterType)
	{
		if (!returnType.Equals(TypeSymbol.Void))
			return false;

		if (parameterType is not RawPointerTypeSymbol pointer)
			return false;

		if (!pointer.ElementType.Equals(TypeSymbol.Void))
			return false;

		if (!TryGetSignature(TypeSymbol.Void, [TypeSymbol.String], AbiSignatureKind.Native, "C", isVariadic: false, out var releasePlan))
		{
			return false;
		}

		return declaration.IsCompatibleWith(releasePlan);
	}

	/// <summary>
	/// Reports whether the return or any parameter carries an owning fixed-array
	/// state that safe delegate thunks cannot transport.
	/// </summary>
	private bool HasOwnershipArrayState(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters)
	{
		if (GetOwnershipArrayState(returnType) is not null)
			return true;

		foreach (var parameter in parameters)
		{
			if (GetOwnershipArrayState(parameter) is not null)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Attaches internal ownership state only to plans crossing an internal boundary.
	/// </summary>
	private AbiValuePlan AttachState(AbiValuePlan valuePlan, AbiSignatureKind kind)
	{
		if (kind != AbiSignatureKind.Internal)
			return valuePlan;

		return valuePlan with { OwnershipState = GetOwnershipArrayState(valuePlan.SemanticType) };
	}

	/// <summary>
	/// Captures the layout-independent physical facts needed to build a value plan.
	/// </summary>
	private ValueKey? CaptureValue(TypeSymbol type, AbiSignatureKind kind, bool isReturn)
	{
		if (type.Identity.IsDependent)
			return null;

		if (type.OpenApplication is not null)
			return null;

		if (type.Equals(TypeSymbol.Null))
			return null;

		if (type.Equals(TypeSymbol.Void))
			return isReturn ? new ValueKey(null, null) : null;

		if (type.GetType() == typeof(TypeSymbol) && type.Identity.Primitive == PrimitiveKind.None)
			return null;

		if (kind != AbiSignatureKind.Native || !NativeAbiAggregateClassification.RequiresTargetClassification(type))
			return new ValueKey(layout.CaptureStorageQuery(type), null);

		var nativeTransport = NativeAbiAggregateClassification.CaptureTransport(
			type,
			layout,
			layout.Target.SupportsNativeAggregateAbi,
			isReturn
		);

		if (nativeTransport is null)
			return null;

		return new ValueKey(null, nativeTransport);
	}

	/// <summary>
	/// Reports whether C default variadic promotion zero-extends this scalar type.
	/// </summary>
	private static bool IsZeroExtendedVariadicType(TypeIdentity type)
	{
		if (type.Equals(TypeSymbol.Bool.Identity))
			return true;

		if (type.Equals(TypeSymbol.Char.Identity))
			return true;

		if (type.Equals(TypeSymbol.Byte.Identity))
			return true;

		return type.Equals(TypeSymbol.UShort.Identity);
	}

	// Query key for direct storage or native aggregate transport facts.
	private sealed record ValueKey(TypeLayoutService.StorageQueryKey? Direct, NativeAbiAggregateClassification.NativeTransportKey? Native);

	// Cached physical width facts used to materialize a value plan.
	private readonly record struct ValueFacts(AbiPassingMode Mode, int IntegerBits, int Size, int Alignment)
	{
		/// <summary>
		/// Materializes the cached transport facts for the current semantic type.
		/// </summary>
		public AbiValuePlan Attach(TypeSymbol type)
		{
			return new AbiValuePlan(type, Mode, IntegerBits, Size, Alignment);
		}
	}

	// Caches physical transport facts for a captured value query key.
	private static readonly QueryDefinition<ValueKey, ValueFacts?> ValueTransport = new("abi.value", EvaluateValue, revisionIndependent: true);

	/// <summary>
	/// Resolves native aggregate or direct storage transport for a captured value key.
	/// </summary>
	private static ValueFacts? EvaluateValue(QueryContext query, ValueKey valueKey)
	{
		if (valueKey.Native is { } nativeKey)
		{
			var aggregate = query.Require(NativeAbiAggregateClassification.NativeTransport, nativeKey);

			if (aggregate is not { } aggregateFacts)
				return null;

			var passingMode = aggregateFacts.Kind == NativeAggregatePassKind.DirectInteger
				? AbiPassingMode.IntegerAggregate
				: AbiPassingMode.IndirectAggregate;

			return new ValueFacts(passingMode, aggregateFacts.IntegerBits, aggregateFacts.Size, aggregateFacts.Alignment);
		}

		if (valueKey.Direct is not { } directKey)
			return new ValueFacts(AbiPassingMode.Direct, 0, 0, 0);

		var directStorage = query.Require(DirectTransport, directKey);
		if (directStorage is not { } directFacts)
			return null;

		return new ValueFacts(AbiPassingMode.Direct, 0, directFacts.Size, directFacts.Alignment);
	}

	// Query key for one complete captured physical signature.
	private sealed record SignatureKey(string TargetTriple, int PointerBytes, AbiSignatureKind Kind, string? Convention, bool IsVariadic, ValueKey Return, ParameterKeys Parameters);

	// Cached physical facts for the return and ordered parameter transports.
	private sealed record SignatureFacts(ValueFacts Return, IReadOnlyList<ValueFacts> Parameters);

	// Value equality wrapper for the ordered captured parameter keys.
	private sealed class ParameterKeys(IEnumerable<ValueKey> parameterKeys) : IEquatable<ParameterKeys>
	{
		// Ordered parameter keys used by signature equality and hashing.
		public IReadOnlyList<ValueKey> Keys { get; } = Array.AsReadOnly(parameterKeys.ToArray());

		/// <summary>
		/// Compares the ordered parameter keys for value equality.
		/// </summary>
		public bool Equals(ParameterKeys? other)
		{
			if (other is null)
				return false;

			return Keys.SequenceEqual(other.Keys);
		}

		/// <summary>
		/// Compares this key with another object by type and parameter values.
		/// </summary>
		public override bool Equals(object? obj)
		{
			if (obj is not ParameterKeys other)
				return false;

			return Equals(other);
		}

		/// <summary>
		/// Computes a combined hash code in parameter order.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();

			foreach (var parameterKey in Keys)
			{
				hash.Add(parameterKey);
			}

			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Composes the full ordered physical signature through the value and storage
	/// queries. Unsupported positions reject the complete signature, not a partial plan.
	/// </summary>
	private static readonly QueryDefinition<SignatureKey, SignatureFacts?> SignatureTransport =
		new("abi.signature", EvaluateSignature, revisionIndependent: true);

	/// <summary>
	/// Evaluates every return and parameter value transport in logical order.
	/// </summary>
	private static SignatureFacts? EvaluateSignature(QueryContext query, SignatureKey signatureKey)
	{
		var returnValueFacts = query.Require(ValueTransport, signatureKey.Return);

		if (returnValueFacts is not { } returnFacts)
			return null;

		var parameterFacts = new List<ValueFacts>();

		foreach (var parameterKey in signatureKey.Parameters.Keys)
		{
			var parameterValueFacts = query.Require(ValueTransport, parameterKey);

			if (parameterValueFacts is not { } parameterTransportFacts)
				return null;

			parameterFacts.Add(parameterTransportFacts);
		}

		return new SignatureFacts(returnFacts, parameterFacts.AsReadOnly());
	}

	// Cached byte size and alignment for direct storage transport.
	private readonly record struct DirectTransportFacts(int Size, int Alignment);

	/// <summary>
	/// Direct transport uses the same concrete storage dependency as layout constants.
	/// Semantic type identity is attached by the caller in the current universe.
	/// </summary>
	private static readonly QueryDefinition<TypeLayoutService.StorageQueryKey, DirectTransportFacts?> DirectTransport = new(
		"abi.direct.storage",
		EvaluateDirectTransport,
		revisionIndependent: true);

	/// <summary>
	/// Resolves concrete storage bounds and rejects values outside the int range.
	/// </summary>
	private static DirectTransportFacts? EvaluateDirectTransport(QueryContext query, TypeLayoutService.StorageQueryKey storageKey)
	{
		var concreteStorage = query.Require(TypeLayoutService.ConcreteStorage, storageKey);

		if (concreteStorage is not { } physical)
			return null;

		if (physical.Size > int.MaxValue || physical.Alignment > int.MaxValue)
			return null;

		return new DirectTransportFacts((int)physical.Size, (int)physical.Alignment);
	}
}
