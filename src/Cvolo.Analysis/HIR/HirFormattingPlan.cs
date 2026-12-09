using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Frozen formatting selections for the finite value domain. Composite
/// alternatives refer to logical variants, never physical tag encodings.
/// Only the active payload is formatted, using its own selected operation.
/// </summary>
internal abstract record HirFormattingPlan(TypeIdentity Type);

internal sealed record HirPrimitiveFormatting(TypeIdentity Type) : HirFormattingPlan(Type);
internal sealed record HirStringFormatting(TypeIdentity Type) : HirFormattingPlan(Type);

internal sealed record HirOptionFormatting(TypeIdentity Type, int SomeOrdinal, int NoneOrdinal,
	HirFormattingPlan Payload, string Open, string Close, string NoneText) : HirFormattingPlan(Type);

internal sealed record HirResultFormatting(TypeIdentity Type, int OkOrdinal, int ErrOrdinal,
	HirFormattingPlan Success, HirFormattingPlan Error, string Open, string AlternateOpen, string Close) : HirFormattingPlan(Type);
