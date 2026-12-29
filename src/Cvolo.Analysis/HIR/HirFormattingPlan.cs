using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Frozen formatting selections for the finite value domain. Composite
/// alternatives refer to logical variants, never physical tag encodings.
/// Only the active payload is formatted, using its own selected operation.
/// </summary>
internal abstract record HirFormattingPlan(TypeIdentity Type);

/// <summary>
/// Formats a scalar primitive value using the canonical primitive formatter.
/// </summary>
internal sealed record HirPrimitiveFormatting(TypeIdentity Type) : HirFormattingPlan(Type);

/// <summary>
/// Formats an immutable string value using the canonical string formatter.
/// </summary>
internal sealed record HirStringFormatting(TypeIdentity Type) : HirFormattingPlan(Type);

/// <summary>
/// The selected conformance member and its receiver contract. Format
/// receives the compiler-owned sink; ToString returns the string to write.
/// The sink identity is absent for ToString and is never a user value slot.
/// </summary>
internal sealed record HirMemberFormatting(TypeIdentity Type, FormattingOperationKind Kind, HirSignature Target,
	TypeIdentity? Formatter) : HirFormattingPlan(Type);

/// <summary>
/// Formats an Option value by selecting the active variant and formatting
/// its payload through the nested plan.
/// </summary>
internal sealed record HirOptionFormatting(TypeIdentity Type, int SomeOrdinal, int NoneOrdinal,
	HirFormattingPlan Payload, string Open, string Close, string NoneText) : HirFormattingPlan(Type);

/// <summary>
/// Formats a Result value by selecting its active Ok or Err variant and
/// formatting the payload through the matching nested plan.
/// </summary>
internal sealed record HirResultFormatting(TypeIdentity Type, int OkOrdinal, int ErrOrdinal,
	HirFormattingPlan Success, HirFormattingPlan Error, string Open, string AlternateOpen, string Close) : HirFormattingPlan(Type);
