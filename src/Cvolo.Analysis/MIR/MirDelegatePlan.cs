using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Identifies whether a callable value transports a safe context-bearing
/// closure or a direct native function pointer.
/// </summary>
internal enum MirCallableAbiKind
{
	SafeUniformContext,
	NativePointer
}

/// <summary>
/// Explicit callable transport descriptor. Safe callables always carry one
/// uniform context slot; only a free function handle may supply a null
/// context, while native callables use the selected target ABI and no
/// hidden context slot.
/// </summary>
internal sealed record MirCallableAbiDescriptor(
	MirCallableAbiKind Kind,
	bool HasContextSlot,
	bool ContextMayBeNull,
	TypeIdentity? ContextType,
	AbiSignatureIdentity? NativeAbi,
	TypeIdentity ReturnType,
	ImmutableArray<TypeIdentity> Parameters);

/// <summary>
/// Selected capture contract for one closure environment slot. Borrowed
/// captures are read-only loans and never own or destroy their referent.
/// </summary>
internal sealed record MirDelegateCapturePlan(
	HirLocalId Local,
	TypeIdentity Type,
	LambdaCaptureMode Mode,
	bool CopiesSnapshot,
	bool MovesOwner,
	bool BorrowsReadonly,
	bool OwnsCapture);

/// <summary>
/// Owns the lexical lifetime of a closure environment. The environment is
/// released at the owner scope cleanup, independently of delegate handle
/// copies, and never allocated through a hidden heap path.
/// </summary>
internal sealed record MirDelegateEnvironmentPlan(
	HirRegionId OwnerScope,
	ImmutableArray<MirDelegateCapturePlan> Captures,
	bool OwnedByFormation,
	bool CleanupAtOwnerScope);

/// <summary>
/// Selected receiver contract for a bound method delegate. The receiver is
/// always a read-only borrow and is never copied into the closure.
/// </summary>
internal sealed record MirDelegateReceiverPlan(TypeIdentity Type, bool BorrowsReadonly, bool CopiesReceiver);

/// <summary>
/// Validates delegate, closure, and generated thunk ABI/environment
/// descriptors against the frozen storage shapes of the parent graph.
/// </summary>
internal static class MirDelegatePlanValidator
{
	internal static bool IsValidSafeDescriptor(MirCallableAbiDescriptor descriptor, HirSignature signature)
	{
		return descriptor is { Kind: MirCallableAbiKind.SafeUniformContext, HasContextSlot: true, NativeAbi: null }
			&& !descriptor.Parameters.IsDefault
			&& descriptor.ReturnType is not null
			&& descriptor.ReturnType.Equals(signature.ReturnType)
			&& descriptor.Parameters.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type));
	}

	internal static bool IsValidSafeInvokeDescriptor(MirCallableAbiDescriptor descriptor, HirSignature signature)
	{
		return descriptor is
		{
			Kind: MirCallableAbiKind.SafeUniformContext, HasContextSlot: true, ContextMayBeNull: true,
			ContextType: null, NativeAbi: null
		}
			&& IsValidSafeDescriptor(descriptor, signature);
	}

	internal static bool IsValidNativeDescriptor(MirCallableAbiDescriptor descriptor, HirSignature signature, AbiSignatureIdentity abi)
	{
		return descriptor is { Kind: MirCallableAbiKind.NativePointer, HasContextSlot: false, NativeAbi: not null }
			&& descriptor.NativeAbi.Equals(abi)
			&& descriptor.ReturnType.Equals(signature.ReturnType)
			&& !descriptor.Parameters.IsDefault
			&& descriptor.Parameters.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type))
			&& abi.MatchesNativeSourceSignature(signature.ReturnType, signature.Parameters.Select(parameter => parameter.Type));
	}

	internal static MirCallableAbiDescriptor SafeFreeDescriptor(HirSignature target)
	{
		return new MirCallableAbiDescriptor(MirCallableAbiKind.SafeUniformContext, true, true, null, null,
			target.ReturnType, target.Parameters.Select(parameter => parameter.Type).ToImmutableArray());
	}

	internal static MirCallableAbiDescriptor SafeBindingDescriptor(HirSignature target, TypeIdentity contextType)
	{
		return new MirCallableAbiDescriptor(MirCallableAbiKind.SafeUniformContext, true, false, contextType, null,
			target.ReturnType, target.Parameters.Skip(1).Select(parameter => parameter.Type).ToImmutableArray());
	}

	internal static MirCallableAbiDescriptor SafeClosureDescriptor(HirSignature signature)
	{
		return new MirCallableAbiDescriptor(MirCallableAbiKind.SafeUniformContext, true, false, null, null,
			signature.ReturnType, signature.Parameters.Select(parameter => parameter.Type).ToImmutableArray());
	}

	internal static MirCallableAbiDescriptor SafeInvokeDescriptor(HirSignature signature)
	{
		return new MirCallableAbiDescriptor(MirCallableAbiKind.SafeUniformContext, true, true, null, null,
			signature.ReturnType, signature.Parameters.Select(parameter => parameter.Type).ToImmutableArray());
	}

	internal static MirCallableAbiDescriptor NativeDescriptor(HirSignature signature, AbiSignatureIdentity abi)
	{
		return new MirCallableAbiDescriptor(MirCallableAbiKind.NativePointer, false, false, null, abi,
			signature.ReturnType, signature.Parameters.Select(parameter => parameter.Type).ToImmutableArray());
	}

	internal static bool MatchesFormationShape(MirCallableAbiDescriptor descriptor, HirDelegateShape shape, HirSignature target,
		bool bound, bool closure)
	{
		if (shape.NativeAbi is not null)
			return false;

		if (descriptor.Kind != MirCallableAbiKind.SafeUniformContext || descriptor.NativeAbi is not null
			|| !descriptor.HasContextSlot || !descriptor.ReturnType.Equals(shape.ReturnType) || descriptor.Parameters.IsDefault)
			return false;

		var parameters = bound ? target.Parameters.RemoveAt(0) : target.Parameters;
		if (!parameters.IsDefault && !descriptor.Parameters.SequenceEqual(parameters.Select(parameter => parameter.Type)))
			return false;

		if (closure)
			return !descriptor.ContextMayBeNull;

		if (bound)
			return !descriptor.ContextMayBeNull && descriptor.ContextType is { } context
				&& context.Equals(target.Parameters[0].Type);

		return descriptor.ContextMayBeNull && descriptor.ContextType is null
			&& !descriptor.Parameters.IsDefault
			&& descriptor.Parameters.SequenceEqual(target.Parameters.Select(parameter => parameter.Type));
	}

	internal static bool IsValidCapture(MirDelegateCapturePlan plan, HirCaptureSlot slot,
		IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (plan.Local != slot.Local || !plan.Type.Equals(slot.Type) || plan.Mode != slot.Mode)
			return false;

		var owned = MirTypeContracts.IsOwned(slot.Type, shapes);
		return plan.Mode switch
		{
			LambdaCaptureMode.Ref => plan.BorrowsReadonly && !plan.OwnsCapture && !plan.MovesOwner && !plan.CopiesSnapshot,
			LambdaCaptureMode.Default => plan.CopiesSnapshot && !plan.MovesOwner && !plan.BorrowsReadonly && !plan.OwnsCapture && !owned,
			LambdaCaptureMode.Move => plan.MovesOwner && !plan.CopiesSnapshot && !plan.BorrowsReadonly
				&& plan.OwnsCapture == owned,
			_ => false
		};
	}

	internal static bool IsValidEnvironment(MirDelegateEnvironmentPlan plan, MirBody parent,
		ImmutableArray<HirCaptureSlot> slots, IReadOnlyDictionary<TypeIdentity, HirStorageShape> parentShapes)
	{
		if (!plan.CleanupAtOwnerScope || !plan.OwnedByFormation || plan.Captures.IsDefault)
		{
			return false;
		}

		if (!parent.Scopes.Any(scope => scope.Id == plan.OwnerScope) || plan.Captures.Length != slots.Length)
		{
			return false;
		}

		for (var index = 0; index < slots.Length; index++)
		{
			var capture = plan.Captures[index];
			var slot = slots[index];
			if (!IsValidCapture(capture, slot, parentShapes))
				return false;

			if (capture.OwnsCapture && !MirTypeContracts.SupportsValue(slot.Type, parentShapes))
				return false;
		}

		return true;
	}

	internal static bool IsValidReceiver(MirDelegateReceiverPlan plan, MirValueInstruction receiver)
	{
		return receiver is MirBorrow { IsMutable: false }
			&& plan.BorrowsReadonly && !plan.CopiesReceiver
			&& plan.Type.Equals(receiver.Type);
	}
}
