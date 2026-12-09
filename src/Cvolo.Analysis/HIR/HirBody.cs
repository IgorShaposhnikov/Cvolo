using System.Collections.Immutable;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// A body-local revision token. Rebuilding the same callable creates a distinct
/// token even within the same binding universe.
/// </summary>
internal sealed class HirBodyRevision
{
}

internal readonly record struct HirOperationId(HirBodyRevision Revision, int Ordinal);
internal readonly record struct HirLocalId(HirBodyRevision Revision, int Ordinal);
internal readonly record struct HirRegionId(HirBodyRevision Revision, int Ordinal);

/// <summary>
/// Origins refer to the current source revision. Inserted arguments retain the
/// triggering call span and the exact declaration parameter that supplied them.
/// </summary>
internal sealed record HirOrigin(string FilePath, TextSpan Span, int? DefaultParameter = null);

internal sealed record HirParameter(TypeIdentity Type, BoundDefaultArgument? Default, HirPassingMode PassingMode = HirPassingMode.Value);

internal sealed record HirSignature(TypeIdentity Callable, string DisplayName, TypeIdentity ReturnType, ImmutableArray<HirParameter> Parameters);

internal sealed record HirLocal(HirLocalId Id, TypeIdentity Type, HirOrigin Origin, bool IsParameter, bool IsMutable);

/// <summary>
/// Closed, typed operation vocabulary for scalar expressions and structured control.
/// Operation references address this body revision, not source syntax nodes.
/// </summary>
internal abstract record HirOperation(HirOperationId Id, HirOrigin Origin);

internal abstract record HirValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type) : HirOperation(Id, Origin);

internal sealed record HirInteger(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, ulong Value) : HirValue(Id, Origin, Type);
internal sealed record HirBoolean(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool Value) : HirValue(Id, Origin, Type);
internal sealed record HirDefault(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, BoundDefaultArgument Value) : HirValue(Id, Origin, Type);
internal sealed record HirLocalReference(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirLocalId Local) : HirValue(Id, Origin, Type);

/// <summary>
/// An integer width adjustment selected by binding. The operand is evaluated
/// once in its original type, before conversion to the destination type.
/// </summary>
internal sealed record HirIntegerConversion(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	TypeIdentity SourceType, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// A selected nonmutating unary operation, including an explicit signed
/// integer cast. Unlike an implicit conversion it has its own source origin.
/// </summary>
internal sealed record HirUnary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ResolvedScalarUnary Selection, HirOperationId Operand) : HirValue(Id, Origin, Type);

/// <summary>
/// Reads and updates one mutable place exactly once. The selected prefix
/// or postfix kind determines whether the old or new value is returned.
/// </summary>
internal sealed record HirMutation(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	ResolvedScalarUnary Selection, HirOperationId Place) : HirValue(Id, Origin, Type);

/// <summary>
/// Runtime obligations copied from the selected integer operation. The shift
/// domain uses the original left-value width, not the promoted operand width.
/// </summary>
internal readonly record struct HirIntegerEdgeChecks(bool DivisorNonZero, bool SignedMinMinusOne, bool ShiftCountDomain, int ValueBitWidth);

/// <summary>
/// The selected builtin kind, operation type and edge obligations are copied
/// from the final binary binding. Logical-and/or retain short-circuit meaning.
/// </summary>
internal sealed record HirBinary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, TypeIdentity OperationType,
	string Operator, BuiltinBinaryOperatorKind Builtin, HirOperationId Left, HirOperationId Right,
	HirIntegerEdgeChecks EdgeChecks) : HirValue(Id, Origin, Type);

/// <summary>
/// Only the selected branch is evaluated after the condition. Operand
/// storage order does not imply eager evaluation of either branch.
/// </summary>
internal sealed record HirConditional(HirOperationId Id, HirOrigin Origin, TypeIdentity Type,
	HirOperationId Condition, HirOperationId Then, HirOperationId Else) : HirValue(Id, Origin, Type);

internal sealed record HirCall(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection,
	ImmutableArray<HirOperationId> Arguments) : HirValue(Id, Origin, Type)
{
	internal HirSignature Signature => Selection.Signature;
	internal int WrittenArgumentCount => Selection.WrittenArgumentCount;
}

/// <summary>
/// An addressable local is distinct from reading its value. The assignment
/// consumes the place without implicitly loading its previous contents.
/// </summary>
internal sealed record HirLocalPlace(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirLocalId Local) : HirOperation(Id, Origin);

internal sealed record HirAssignment(HirOperationId Id, HirOrigin Origin, HirOperationId Place, HirOperationId Value) : HirOperation(Id, Origin);
internal sealed record HirBlock(HirOperationId Id, HirOrigin Origin, HirRegion Body, bool IsBreakTarget) : HirOperation(Id, Origin);
internal sealed record HirIf(HirOperationId Id, HirOrigin Origin, HirOperationId Condition, HirRegion Then, HirRegion? Else) : HirOperation(Id, Origin);
internal sealed record HirWhile(HirOperationId Id, HirOrigin Origin, HirOperationId Condition, HirRegion Body) : HirOperation(Id, Origin);

/// <summary>
/// The initializer introduces a local in the loop scope. The increment runs
/// after normal body completion or a continue targeting this loop, not a break.
/// </summary>
internal sealed record HirFor(HirOperationId Id, HirOrigin Origin, HirOperationId Initializer, HirOperationId Condition,
	HirRegion Body, HirOperationId Increment) : HirOperation(Id, Origin);

/// <summary>
/// A control exit names the enclosing region identity, never a source label.
/// Continue targets a loop body; the loop operation determines whether
/// its increment must execute before reevaluating the condition.
/// </summary>
internal sealed record HirJump(HirOperationId Id, HirOrigin Origin, HirRegionId Target, bool IsContinue) : HirOperation(Id, Origin);

/// <summary>
/// A declaration without an initializer introduces storage without a value.
/// Definite assignment is a downstream flow obligation, not a default value.
/// </summary>
internal sealed record HirDeclaration(HirOperationId Id, HirOrigin Origin, HirLocalId Local, HirOperationId? Initializer) : HirOperation(Id, Origin);
internal sealed record HirReturn(HirOperationId Id, HirOrigin Origin, HirOperationId? Value) : HirOperation(Id, Origin);
internal sealed record HirExpressionStatement(HirOperationId Id, HirOrigin Origin, HirOperationId Value) : HirOperation(Id, Origin);

/// <summary>
/// A body-local lexical region. Statement order is independent of postorder
/// storage; loop conditions are evaluated again on each iteration.
/// </summary>
internal sealed record HirRegion(HirRegionId Id, HirOrigin Origin, ImmutableArray<HirOperationId> Statements);

/// <summary>
/// Immutable binding product for a completely represented body. It establishes
/// selected semantics, not flow safety or permission to emit executable code.
/// Unsupported or erroneous bodies are not published as concrete HIR.
/// </summary>
internal sealed record HirBody(HirBodyRevision Revision, HirSignature Signature, ImmutableArray<HirLocal> Locals,
	HirRegion Root, ImmutableArray<HirOperation> Operations)
{
	internal HirOperation GetOperation(HirOperationId id)
	{
		if (!ReferenceEquals(id.Revision, Revision) || id.Ordinal < 0 || id.Ordinal >= Operations.Length)
			throw new ArgumentException("Operation belongs to a different body revision or is outside the body.", nameof(id));

		return Operations[id.Ordinal];
	}
}
