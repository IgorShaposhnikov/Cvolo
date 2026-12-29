using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Immutable typed formation-plan authority for global storage, including
/// aggregate, array, tagged-option and function-relocation storage. Scalar
/// leaf values come from the shared <see cref="ConstantResult"/> evaluator;
/// aggregate and relocation formation belongs here rather than in the scalar
/// value domain. The backend encodes these plans and never interprets
/// initializer syntax, and no plan authorizes a general compile-time heap.
/// </summary>
public union StaticInitializerPlan(StaticZeroInitializer, StaticIntegerInitializer, StaticFloatingInitializer, StaticAggregateInitializer, StaticFunctionInitializer, StaticArrayInitializer, StaticTaggedInitializer);

/// <summary>
/// Zero storage authorized by declaration/default formation, including
/// implicit global storage reserved for later unbound initialization.
/// It is not a semantic defaultability proof or an error recovery value.
/// </summary>
public sealed record StaticZeroInitializer;

/// <summary>
/// Exact destination integer bits, including boolean and character storage.
/// </summary>
public sealed record StaticIntegerInitializer(ulong Bits);

/// <summary>
/// Exact IEEE bits at the destination precision.
/// </summary>
public sealed record StaticFloatingInitializer(ulong Bits, bool IsSingle)
{
	/// <summary>
	/// Decodes the exact IEEE bits at the destination precision.
	/// </summary>
	public double Value
	{
		get => IsSingle
			? BitConverter.Int32BitsToSingle(unchecked((int)Bits))
			: BitConverter.Int64BitsToDouble(unchecked((long)Bits));
	}
}

/// <summary>
/// Field plans in logical declaration storage, independently of physical
/// layout order. The emitter must match the selected aggregate identity.
/// </summary>
public sealed record StaticAggregateInitializer(TypeIdentity Type, ImmutableDictionary<string, StaticInitializerPlan> Fields);

/// <summary>
/// A noncapturing safe delegate relocation. The selected callable name
/// identifies the already bound overload; no source lookup remains.
/// </summary>
public sealed record StaticFunctionInitializer(TypeIdentity DelegateType, string FunctionName);

/// <summary>
/// A repeated semantic default for a fixed array. The plan retains one
/// element recipe rather than allocating a separate plan per element.
/// </summary>
public sealed record StaticArrayInitializer(TypeIdentity Type, StaticInitializerPlan Element);

/// <summary>
/// A tagged empty variant with inactive payload storage. The semantic
/// discriminator is retained independently of the LLVM struct layout.
/// </summary>
public sealed record StaticTaggedInitializer(TypeIdentity Type, string Variant);
