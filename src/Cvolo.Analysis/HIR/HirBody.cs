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

/// <summary>
/// Origins refer to the current source revision. Inserted arguments retain the
/// triggering call span and the exact declaration parameter that supplied them.
/// </summary>
internal sealed record HirOrigin(string FilePath, TextSpan Span, int? DefaultParameter = null);

internal sealed record HirParameter(TypeIdentity Type, BoundDefaultArgument? Default, HirPassingMode PassingMode = HirPassingMode.Value);

internal sealed record HirSignature(TypeIdentity Callable, string DisplayName, TypeIdentity ReturnType, ImmutableArray<HirParameter> Parameters);

internal sealed record HirLocal(HirLocalId Id, TypeIdentity Type, HirOrigin Origin, bool IsParameter, bool IsMutable);

/// <summary>
/// Closed, typed operation vocabulary for the initial scalar binding slice.
/// Operation references address this body revision, not source syntax nodes.
/// </summary>
internal abstract record HirOperation(HirOperationId Id, HirOrigin Origin);

internal abstract record HirValue(HirOperationId Id, HirOrigin Origin, TypeIdentity Type) : HirOperation(Id, Origin);

internal sealed record HirInteger(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, ulong Value) : HirValue(Id, Origin, Type);
internal sealed record HirBoolean(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, bool Value) : HirValue(Id, Origin, Type);
internal sealed record HirDefault(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, BoundDefaultArgument Value) : HirValue(Id, Origin, Type);
internal sealed record HirLocalReference(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirLocalId Local) : HirValue(Id, Origin, Type);

/// <summary>
/// The initial scalar slice admits identity conversions only. The selected
/// builtin kind and operation type are copied from the final binary binding.
/// Logical-and/or retain their short-circuit meaning through the builtin kind.
/// </summary>
internal sealed record HirBinary(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, TypeIdentity OperationType,
	string Operator, BuiltinBinaryOperatorKind Builtin, HirOperationId Left, HirOperationId Right) : HirValue(Id, Origin, Type);

internal sealed record HirCall(HirOperationId Id, HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection,
	ImmutableArray<HirOperationId> Arguments) : HirValue(Id, Origin, Type)
{
	internal HirSignature Signature => Selection.Signature;
	internal int WrittenArgumentCount => Selection.WrittenArgumentCount;
}

internal sealed record HirDeclaration(HirOperationId Id, HirOrigin Origin, HirLocalId Local, HirOperationId Initializer) : HirOperation(Id, Origin);
internal sealed record HirReturn(HirOperationId Id, HirOrigin Origin, HirOperationId? Value) : HirOperation(Id, Origin);
internal sealed record HirExpressionStatement(HirOperationId Id, HirOrigin Origin, HirOperationId Value) : HirOperation(Id, Origin);

/// <summary>
/// One lexical region in the initial straight-line slice. Statements are
/// ordered independently of the postorder operation storage.
/// </summary>
internal sealed record HirRegion(HirOrigin Origin, ImmutableArray<HirOperationId> Statements);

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
