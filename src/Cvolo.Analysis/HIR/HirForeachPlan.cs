using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// The three actual structural iteration selections, including their
/// receiver parameters. No source-name lookup is needed to identify them.
/// </summary>
internal sealed record HirEnumeratorSelection(HirSignature GetEnumerator, HirSignature MoveNext, HirSignature Current);

/// <summary>
/// Frozen iteration binding. A fixed extent denotes an array; a missing
/// extent and enumerator denote a slice. The binding type distinguishes
/// detached values from references even when Current yields a reference.
/// </summary>
internal sealed record HirForeachPlan(HirOrigin Origin, TypeIdentity Collection, TypeIdentity Element,
	TypeIdentity Binding, ForEachVariableKind BindingKind, bool IsReferenceBinding, bool CurrentReturnsReference,
	int? Extent, HirEnumeratorSelection? Enumerator);
