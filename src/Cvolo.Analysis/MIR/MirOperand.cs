using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Optional continuation outcome produced by one MIR operation when it
/// terminates a fragment.
/// </summary>
internal sealed record MirContinuationResult(bool Terminated, MirValueId? Value = null, MirPlaceId? Place = null,
	MirFormatSinkId? FormatSink = null);

/// <summary>
/// Closed operand classes of the normalized MIR operation schema. Values
/// and places are distinct from ownership, storage, callable, edge and
/// selected-plan references.
/// </summary>
internal enum MirOperandClass
{
	/// <summary>
	/// Refers to a typed SSA value.
	/// </summary>
	Value,

	/// <summary>
	/// Refers to an addressable place.
	/// </summary>
	Place,

	/// <summary>
	/// Refers to an owned local.
	/// </summary>
	Owner,

	/// <summary>
	/// Refers to a local storage slot.
	/// </summary>
	Storage,

	/// <summary>
	/// Refers to a callable selection.
	/// </summary>
	Callable,

	/// <summary>
	/// Refers to a control-flow edge target.
	/// </summary>
	Edge,

	/// <summary>
	/// Refers to a selected plan contract.
	/// </summary>
	PlanRef
}

/// <summary>
/// Base type for the closed set of MIR operand references.
/// </summary>
internal abstract record MirOperand(MirOperandClass Class);

/// <summary>
/// Operand reference to a typed MIR value.
/// </summary>
internal sealed record MirValueOperand(MirValueId Id, TypeIdentity Type) : MirOperand(MirOperandClass.Value);

/// <summary>
/// Operand reference to a MIR place with its writability.
/// </summary>
internal sealed record MirPlaceOperand(MirPlaceId Id, TypeIdentity Type, bool IsWritable) : MirOperand(MirOperandClass.Place);

/// <summary>
/// Operand reference to an owned local of a given type.
/// </summary>
internal sealed record MirOwnerOperand(HirLocalId Owner, TypeIdentity Type) : MirOperand(MirOperandClass.Owner);

/// <summary>
/// Operand reference to one local storage slot.
/// </summary>
internal sealed record MirStorageOperand(HirLocalId? Local, TypeIdentity Type) : MirOperand(MirOperandClass.Storage);

/// <summary>
/// Operand reference to one resolved callable selection.
/// </summary>
internal sealed record MirCallableOperand(HirCallSelection Selection) : MirOperand(MirOperandClass.Callable);

/// <summary>
/// Operand reference to one target block identity.
/// </summary>
internal sealed record MirEdgeOperand(MirBlockId Target) : MirOperand(MirOperandClass.Edge);

/// <summary>
/// Operand reference to one selected plan key and contract.
/// </summary>
internal sealed record MirPlanRefOperand(string PlanKey, string Contract) : MirOperand(MirOperandClass.PlanRef)
{
	/// <summary>
	/// Checks that both the plan key and the contract name are non-empty.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(PlanKey))
				return false;

			return !string.IsNullOrWhiteSpace(Contract);
		}
	}
}
