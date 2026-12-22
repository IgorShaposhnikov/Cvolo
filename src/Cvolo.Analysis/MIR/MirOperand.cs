using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

internal sealed record MirContinuationResult(bool Terminated, MirValueId? Value = null, MirPlaceId? Place = null,
	MirFormatSinkId? FormatSink = null);

/// <summary>
/// Closed operand classes of the normalized MIR operation schema. Values
/// and places are distinct from ownership, storage, callable, edge and
/// selected-plan references.
/// </summary>
internal enum MirOperandClass
{
	Value,
	Place,
	Owner,
	Storage,
	Callable,
	Edge,
	PlanRef
}

internal abstract record MirOperand(MirOperandClass Class);

internal sealed record MirValueOperand(MirValueId Id, TypeIdentity Type) : MirOperand(MirOperandClass.Value);

internal sealed record MirPlaceOperand(MirPlaceId Id, TypeIdentity Type, bool IsWritable) : MirOperand(MirOperandClass.Place);

internal sealed record MirOwnerOperand(HirLocalId Owner, TypeIdentity Type) : MirOperand(MirOperandClass.Owner);

internal sealed record MirStorageOperand(HirLocalId? Local, TypeIdentity Type) : MirOperand(MirOperandClass.Storage);

internal sealed record MirCallableOperand(HirCallSelection Selection) : MirOperand(MirOperandClass.Callable);

internal sealed record MirEdgeOperand(MirBlockId Target) : MirOperand(MirOperandClass.Edge);

internal sealed record MirPlanRefOperand(string PlanKey, string Contract) : MirOperand(MirOperandClass.PlanRef)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(PlanKey) && !string.IsNullOrWhiteSpace(Contract);
}
