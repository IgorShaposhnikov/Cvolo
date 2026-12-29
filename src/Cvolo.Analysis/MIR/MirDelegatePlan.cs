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
	/// <summary>
	/// Transports a safe callable using the uniform context slot convention.
	/// </summary>
	SafeUniformContext,

	/// <summary>
	/// Transports a native function pointer without a hidden context slot.
	/// </summary>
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
	/// <summary>
	/// Validates the common shape and signature of a safe callable descriptor.
	/// </summary>
	internal static bool IsValidSafeDescriptor(MirCallableAbiDescriptor descriptor, HirSignature signature)
	{
		if (descriptor is not { Kind: MirCallableAbiKind.SafeUniformContext, HasContextSlot: true, NativeAbi: null })
		{
			return false;
		}

		if (descriptor.Parameters.IsDefault)
		{
			return false;
		}

		if (descriptor.ReturnType is null)
		{
			return false;
		}

		if (!descriptor.ReturnType.Equals(signature.ReturnType))
		{
			return false;
		}

		var parameterTypes = signature.Parameters
			.Select(parameter => parameter.Type);

		return descriptor.Parameters.SequenceEqual(parameterTypes);
	}

	/// <summary>
	/// Validates a safe invoke descriptor, which additionally carries a
	/// nullable context without a concrete context type.
	/// </summary>
	internal static bool IsValidSafeInvokeDescriptor(MirCallableAbiDescriptor descriptor, HirSignature signature)
	{
		if (descriptor is not
			{
				Kind: MirCallableAbiKind.SafeUniformContext,
				HasContextSlot: true,
				ContextMayBeNull: true,
				ContextType: null,
				NativeAbi: null
			})
		{
			return false;
		}

		return IsValidSafeDescriptor(descriptor, signature);
	}

	/// <summary>
	/// Validates a native function pointer descriptor against the selected
	/// ABI signature and source signature.
	/// </summary>
	internal static bool IsValidNativeDescriptor(MirCallableAbiDescriptor descriptor, HirSignature signature,
		AbiSignatureIdentity abi)
	{
		if (descriptor is not
			{
				Kind: MirCallableAbiKind.NativePointer,
				HasContextSlot: false,
				NativeAbi: { } nativeAbi
			})
		{
			return false;
		}

		if (!nativeAbi.Equals(abi))
		{
			return false;
		}

		if (!descriptor.ReturnType.Equals(signature.ReturnType))
		{
			return false;
		}

		if (descriptor.Parameters.IsDefault)
		{
			return false;
		}

		var parameterTypes = signature.Parameters
			.Select(parameter => parameter.Type);
		if (!descriptor.Parameters.SequenceEqual(parameterTypes))
		{
			return false;
		}

		return abi.MatchesNativeSourceSignature(signature.ReturnType, signature.Parameters.Select(parameter => parameter.Type));
	}

	/// <summary>
	/// Creates the descriptor for a free safe callable whose context slot is
	/// optional and carries no context type.
	/// </summary>
	internal static MirCallableAbiDescriptor SafeFreeDescriptor(HirSignature target)
	{
		var parameterTypes = target.Parameters
			.Select(parameter => parameter.Type)
			.ToImmutableArray();

		return new MirCallableAbiDescriptor(
			Kind: MirCallableAbiKind.SafeUniformContext,
			HasContextSlot: true,
			ContextMayBeNull: true,
			ContextType: null,
			NativeAbi: null,
			ReturnType: target.ReturnType,
			Parameters: parameterTypes);
	}

	/// <summary>
	/// Creates the descriptor for a safe bound method that carries one
	/// required receiver context.
	/// </summary>
	internal static MirCallableAbiDescriptor SafeBindingDescriptor(HirSignature target, TypeIdentity contextType)
	{
		var parameterTypes = target.Parameters
			.Skip(1)
			.Select(parameter => parameter.Type)
			.ToImmutableArray();

		return new MirCallableAbiDescriptor(
			Kind: MirCallableAbiKind.SafeUniformContext,
			HasContextSlot: true,
			ContextMayBeNull: false,
			ContextType: contextType,
			NativeAbi: null,
			ReturnType: target.ReturnType,
			Parameters: parameterTypes);
	}

	/// <summary>
	/// Creates the descriptor for a safe closure with a required environment
	/// context slot.
	/// </summary>
	internal static MirCallableAbiDescriptor SafeClosureDescriptor(HirSignature signature)
	{
		var parameterTypes = signature.Parameters
			.Select(parameter => parameter.Type)
			.ToImmutableArray();

		return new MirCallableAbiDescriptor(
			Kind: MirCallableAbiKind.SafeUniformContext,
			HasContextSlot: true,
			ContextMayBeNull: false,
			ContextType: null,
			NativeAbi: null,
			ReturnType: signature.ReturnType,
			Parameters: parameterTypes);
	}

	/// <summary>
	/// Creates the descriptor for a safe invoke operation with an optional
	/// context slot.
	/// </summary>
	internal static MirCallableAbiDescriptor SafeInvokeDescriptor(HirSignature signature)
	{
		var parameterTypes = signature.Parameters
			.Select(parameter => parameter.Type)
			.ToImmutableArray();

		return new MirCallableAbiDescriptor(
			Kind: MirCallableAbiKind.SafeUniformContext,
			HasContextSlot: true,
			ContextMayBeNull: true,
			ContextType: null,
			NativeAbi: null,
			ReturnType: signature.ReturnType,
			Parameters: parameterTypes);
	}

	/// <summary>
	/// Creates the descriptor for a native function pointer using the
	/// selected target ABI.
	/// </summary>
	internal static MirCallableAbiDescriptor NativeDescriptor(HirSignature signature, AbiSignatureIdentity abi)
	{
		var parameterTypes = signature.Parameters
			.Select(parameter => parameter.Type)
			.ToImmutableArray();

		return new MirCallableAbiDescriptor(
			Kind: MirCallableAbiKind.NativePointer,
			HasContextSlot: false,
			ContextMayBeNull: false,
			ContextType: null,
			NativeAbi: abi,
			ReturnType: signature.ReturnType,
			Parameters: parameterTypes);
	}

	/// <summary>
	/// Checks whether a safe descriptor matches the delegate shape formed by
	/// a free, bound, or closure target.
	/// </summary>
	internal static bool MatchesFormationShape(MirCallableAbiDescriptor descriptor, HirDelegateShape shape,
		HirSignature target, bool bound, bool closure)
	{
		if (shape.NativeAbi is not null)
		{
			return false;
		}

		if (descriptor.Kind != MirCallableAbiKind.SafeUniformContext)
		{
			return false;
		}

		if (descriptor.NativeAbi is not null)
		{
			return false;
		}

		if (!descriptor.HasContextSlot)
		{
			return false;
		}

		if (!descriptor.ReturnType.Equals(shape.ReturnType))
		{
			return false;
		}

		if (descriptor.Parameters.IsDefault)
		{
			return false;
		}

		var parameters = bound ? target.Parameters.RemoveAt(0) : target.Parameters;
		if (!parameters.IsDefault)
		{
			var parameterTypes = parameters
				.Select(parameter => parameter.Type);
			if (!descriptor.Parameters.SequenceEqual(parameterTypes))
			{
				return false;
			}
		}

		if (closure)
			return !descriptor.ContextMayBeNull;

		if (bound)
		{
			if (descriptor.ContextMayBeNull)
				return false;

			if (descriptor.ContextType is not { } context)
				return false;

			return context.Equals(target.Parameters[0].Type);
		}

		if (!descriptor.ContextMayBeNull)
			return false;

		if (descriptor.ContextType is not null)
			return false;

		if (descriptor.Parameters.IsDefault)
			return false;

		return descriptor.Parameters.SequenceEqual(target.Parameters.Select(parameter => parameter.Type));
	}

	/// <summary>
	/// Validates one capture plan against its slot mode, ownership, and
	/// transfer flags.
	/// </summary>
	internal static bool IsValidCapture(MirDelegateCapturePlan plan, HirCaptureSlot slot,
		IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (plan.Local != slot.Local || !plan.Type.Equals(slot.Type) || plan.Mode != slot.Mode)
			return false;

		var owned = MirTypeContracts.IsOwned(slot.Type, shapes);

		switch (plan.Mode)
		{
			case LambdaCaptureMode.Ref:
				if (!plan.BorrowsReadonly)
					return false;

				if (plan.OwnsCapture)
					return false;

				if (plan.MovesOwner)
					return false;

				return !plan.CopiesSnapshot;

			case LambdaCaptureMode.Default:
				if (!plan.CopiesSnapshot)
					return false;

				if (plan.MovesOwner)
					return false;

				if (plan.BorrowsReadonly)
					return false;

				if (plan.OwnsCapture)
					return false;

				return !owned;

			case LambdaCaptureMode.Move:
				if (!plan.MovesOwner)
					return false;

				if (plan.CopiesSnapshot)
					return false;

				if (plan.BorrowsReadonly)
					return false;

				return plan.OwnsCapture == owned;

			default:
				return false;
		}
	}

	/// <summary>
	/// Validates the lexical cleanup and capture plan for one closure
	/// environment.
	/// </summary>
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

	/// <summary>
	/// Validates the read-only receiver borrow contract for a bound method
	/// delegate.
	/// </summary>
	internal static bool IsValidReceiver(MirDelegateReceiverPlan plan, MirValueInstruction receiver)
	{
		if (receiver is not MirBorrow { IsMutable: false })
			return false;

		if (!plan.BorrowsReadonly || plan.CopiesReceiver)
			return false;

		return plan.Type.Equals(receiver.Type);
	}
}
