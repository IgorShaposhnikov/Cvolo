using System.Numerics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// A scalar integer with its selected semantic type, normalized mathematical
/// value and target width. Native values cannot be formed without a target.
/// </summary>
internal readonly record struct IntegerConstant(TypeSymbol Type, BigInteger Value, int Width)
{
	internal BigInteger Bits => IntegerConstantOperations.Normalize(Value, Width, false);
}

/// <summary>
/// A concrete numeric value or an explicit non-value outcome. No failure
/// can accidentally expose a default integer or floating value. Cancellation
/// remains an exception outside this semantic result.
/// </summary>
internal union ConstantResult(IntegerConstant, FloatingConstant, BooleanConstant, CharacterConstant, StringConstant, EnumConstant, ConstantDependent, ConstantNotConstant, ConstantInvalid, ConstantUnsupported, ConstantResourceLimit);

/// <summary>
/// A concrete boolean value, including the result of a selected comparison.
/// </summary>
internal readonly record struct BooleanConstant(bool Value);

/// <summary>
/// A character in the existing language representation, before INC10.
/// </summary>
internal readonly record struct CharacterConstant(char Value);

/// <summary>
/// Immutable text in the existing literal representation, without a native address.
/// </summary>
internal sealed record StringConstant(string Value);

/// <summary>
/// A selected nominal enum variant and its underlying storage value.
/// Equal underlying values do not erase the declaration identity.
/// </summary>
internal sealed record EnumConstant(TypeIdentity Type, string TypeName, string Variant, long Value);

/// <summary>
/// The selected operation needs additional type or target information.
/// The identity is retained without retaining a mutable declaration symbol.
/// </summary>
internal sealed record ConstantDependent(string Obligation, TypeIdentity Type);

/// <summary>
/// The expression denotes runtime data rather than a static value.
/// </summary>
internal sealed record ConstantNotConstant(string Reason);

/// <summary>
/// The expression cannot produce a value under the selected semantics.
/// Consumer-specific diagnostic selection may refine the optional diagnostic.
/// </summary>
internal sealed record ConstantInvalid(string Reason, string? DiagnosticId = null);

/// <summary>
/// The operation is outside the current evaluator or consumer policy.
/// </summary>
internal sealed record ConstantUnsupported(string Reason);

/// <summary>
/// Evaluation stopped at a deterministic work or depth limit.
/// </summary>
internal sealed record ConstantResourceLimit(string Reason);
