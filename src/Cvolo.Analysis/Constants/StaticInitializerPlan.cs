using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Immutable, declaration-bound static storage formation. The backend
/// encodes these values and never interprets numeric initializer syntax.
/// </summary>
public union StaticInitializerPlan(StaticZeroInitializer, StaticIntegerInitializer, StaticFloatingInitializer, StaticAggregateInitializer, StaticFunctionInitializer);

/// <summary>
/// A zero-initialization explicitly authorized by declaration/default formation.
/// It is not an error recovery value.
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
	public double Value => IsSingle
		? BitConverter.Int32BitsToSingle(unchecked((int)Bits))
		: BitConverter.Int64BitsToDouble(unchecked((long)Bits));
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
