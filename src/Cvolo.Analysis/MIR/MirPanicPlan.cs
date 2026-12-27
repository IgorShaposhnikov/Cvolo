using System.Text;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Link;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Versioned reason codes carried by a verified panic plan. The numeric
/// values are a stable part of the runtime panic adapter payload and never
/// encode an owning string or heap allocation.
/// </summary>
internal enum MirPanicReasonCode
{
	None = 0,
	Bounds = 1,
	UnavailableOwner = 2,
	IntegerDomain = 3,
	FloatingIntegerRange = 4,
	UnmatchedEnum = 5,
	IndexConflict = 6,
	AllocationFailure = 7,
	InteriorNul = 8
}

/// <summary>
/// Allocation-free panic payload metadata. Diagnostic bytes, when present,
/// are static compiler text with a validated UTF-8 byte length; source
/// location coordinates stay optional and are resolved from debug metadata.
/// </summary>
internal sealed record MirPanicPayload(int Revision, MirPanicReasonCode Reason, string? StaticDiagnostic, int StaticDiagnosticByteLength)
{
	internal const int CurrentRevision = 1;

	internal static MirPanicPayload None { get; } = new(CurrentRevision, MirPanicReasonCode.None, null, 0);

	internal static MirPanicPayload ForTrap(MirTrap trap)
	{
		return ForReason(ReasonFor(trap.Kind));
	}

	internal static MirPanicPayload ForReason(MirPanicReasonCode reason)
	{
		var kind = reason switch
		{
			MirPanicReasonCode.Bounds => MirTrapKind.Bounds,
			MirPanicReasonCode.UnavailableOwner => MirTrapKind.UnavailableOwner,
			MirPanicReasonCode.IntegerDomain => MirTrapKind.IntegerDomain,
			MirPanicReasonCode.FloatingIntegerRange => MirTrapKind.FloatingIntegerRange,
			MirPanicReasonCode.UnmatchedEnum => MirTrapKind.UnmatchedEnum,
			MirPanicReasonCode.IndexConflict => MirTrapKind.IndexConflict,
			MirPanicReasonCode.AllocationFailure => MirTrapKind.AllocationFailure,
			MirPanicReasonCode.InteriorNul => MirTrapKind.InteriorNul,
			_ => (MirTrapKind?)null
		};
		if (kind is not { } trapKind)
			return None;

		var diagnostic = DiagnosticFor(trapKind);
		return new MirPanicPayload(CurrentRevision, reason, diagnostic, Encoding.UTF8.GetByteCount(diagnostic));
	}

	internal static MirPanicReasonCode ReasonFor(MirTrapKind kind)
	{
		return kind switch
		{
			MirTrapKind.Bounds => MirPanicReasonCode.Bounds,
			MirTrapKind.UnavailableOwner => MirPanicReasonCode.UnavailableOwner,
			MirTrapKind.IntegerDomain => MirPanicReasonCode.IntegerDomain,
			MirTrapKind.FloatingIntegerRange => MirPanicReasonCode.FloatingIntegerRange,
			MirTrapKind.UnmatchedEnum => MirPanicReasonCode.UnmatchedEnum,
			MirTrapKind.IndexConflict => MirPanicReasonCode.IndexConflict,
			MirTrapKind.AllocationFailure => MirPanicReasonCode.AllocationFailure,
			MirTrapKind.InteriorNul => MirPanicReasonCode.InteriorNul,
			_ => MirPanicReasonCode.None
		};
	}

	internal static string DiagnosticFor(MirTrapKind kind)
	{
		return kind switch
		{
			MirTrapKind.Bounds => "Index was outside the bounds of the array.",
			MirTrapKind.UnavailableOwner => "Borrow of an unavailable array element.",
			MirTrapKind.IntegerDomain => "Integer arithmetic domain overflow.",
			MirTrapKind.FloatingIntegerRange => "Floating-point to integer conversion is out of range.",
			MirTrapKind.UnmatchedEnum => "Enum switch has no matching arm.",
			MirTrapKind.IndexConflict => "Conflicting indexed borrow.",
			MirTrapKind.AllocationFailure => "Allocation failed.",
			MirTrapKind.InteriorNul => "String contains an interior NUL byte.",
			_ => string.Empty
		};
	}

	internal bool IsValidFor(MirTrapKind kind)
	{
		if (Revision != CurrentRevision || Reason is MirPanicReasonCode.None)
			return false;

		if (Reason != ReasonFor(kind))
			return false;

		if (StaticDiagnostic is null)
			return StaticDiagnosticByteLength == 0;

		return StaticDiagnosticByteLength == Encoding.UTF8.GetByteCount(StaticDiagnostic)
			&& StaticDiagnosticByteLength == Encoding.UTF8.GetByteCount(DiagnosticFor(kind));
	}
}

/// <summary>
/// Verified non-returning panic contract. The panic block must terminate
/// through a trap terminator with no normal continuation; cleanup or return
/// paths cannot be entered by fallthrough. The handler identity names the
/// unresolved canonical panic adapter or a selected final provider resolved
/// only at the application boundary.
/// </summary>
internal sealed record MirPanicPlan(HirOrigin Origin, string HandlerIdentity, MirBlockId PanicBlock, MirPanicPayload Payload)
{
	internal MirPanicPlan(HirOrigin origin, string handlerIdentity, MirBlockId panicBlock)
		: this(origin, handlerIdentity, panicBlock, MirPanicPayload.None)
	{
	}

	internal static MirPanicPlan ForTrap(MirTrap trap, MirBlockId block)
	{
		return new MirPanicPlan(trap.Origin, RuntimeRequirementCollector.PanicAdapterSymbol, block, MirPanicPayload.ForTrap(trap));
	}
}

/// <summary>
/// Validates panic plans against the exact graph revision and the terminal
/// trap contract. A missing handler identity, invalid payload version or a
/// fallthrough successor is rejected instead of being replaced by an
/// implicit default.
/// </summary>
internal static class MirPanicPlanValidator
{
	internal static bool IsValid(MirBody body, MirPanicPlan plan)
	{
		if (plan is null || string.IsNullOrWhiteSpace(plan.HandlerIdentity) || plan.Origin is null
			|| plan.Payload is null)
			return false;

		if (!body.Scopes.Any(scope => scope.Origin.FilePath == plan.Origin.FilePath)
			|| !ReferenceEquals(plan.PanicBlock.Revision, body.Revision)
			|| plan.PanicBlock.Ordinal < 0 || plan.PanicBlock.Ordinal >= body.Blocks.Length)
			return false;

		var block = body.Blocks[plan.PanicBlock.Ordinal];
		if (block.Terminator is not MirTrap trap || MirControlFlow.Successors(block.Terminator).Any())
			return false;

		if (!Equals(plan.Origin, trap.Origin))
			return false;

		return plan.Payload.Reason == MirPanicReasonCode.None || plan.Payload.IsValidFor(trap.Kind);
	}
}
