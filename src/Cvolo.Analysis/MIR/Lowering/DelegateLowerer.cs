using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Owns delegate and closure formation. Each callable records an explicit
/// ABI descriptor, receiver/capture ownership and one independently lowered
/// generated body; no hidden environment allocation or identity copy is
/// synthesized here.
/// </summary>
internal sealed partial class BodyLowerer
{
	/// <summary>
	/// A free function handle carries a null context slot and an independent
	/// uniform safe forwarding graph.
	/// </summary>
	private MirValueId LowerFunctionDelegate(HirFunctionDelegate function)
	{
		var thunk = LowerGenerated(function.Thunk, function);
		var descriptor = MirDelegatePlanValidator.SafeFreeDescriptor(function.Target);

		return _builder.AppendValue(new MirFunctionDelegate(function.Origin, function.Type, function.Target, thunk)
		{
			CallableAbi = descriptor
		});
	}

	/// <summary>
	/// A bound method captures the selected read-only receiver borrow and
	/// never copies the receiver value into the closure environment.
	/// </summary>
	private MirValueId LowerBoundMethodDelegate(HirBoundMethodDelegate method)
	{
		if (method.Target.Parameters.IsEmpty)
			throw new UnsupportedOperation(method.Origin, "Bound method delegate has no receiver parameter.");

		var receiver = LowerValue(method.ReceiverBorrow);
		var thunk = LowerGenerated(method.Thunk, method);
		var receiverType = method.Target.Parameters[0].Type;
		var descriptor = MirDelegatePlanValidator.SafeBindingDescriptor(method.Target, receiverType);
		var receiverPlan = new MirDelegateReceiverPlan(receiverType, BorrowsReadonly: true, CopiesReceiver: false);

		return _builder.AppendValue(new MirBoundMethodDelegate(method.Origin, method.Type, method.Target, receiver, thunk)
		{
			CallableAbi = descriptor,
			ReceiverPlan = receiverPlan
		});
	}

	/// <summary>
	/// A lambda owns a lexical environment only for its lexical owner scope.
	/// Capture descriptors preserve snapshot, owned move and read-only borrow
	/// modes without adding a heap allocation or reference-count root.
	/// </summary>
	private MirValueId LowerLambda(HirLambda lambda)
	{
		var implementation = LowerGenerated(lambda.Implementation, lambda);
		var captures = lambda.Captures
			.Select(LowerValue)
			.ToImmutableArray();
		var plans = ImmutableArray.CreateBuilder<MirDelegateCapturePlan>(implementation.CaptureSlots.Length);

		foreach (var slot in implementation.CaptureSlots)
		{
			var owned = IsOwned(slot.Type);
			var copies = slot.Mode == LambdaCaptureMode.Default;
			var moves = slot.Mode == LambdaCaptureMode.Move;
			var borrows = slot.Mode == LambdaCaptureMode.Ref;
			plans.Add(new MirDelegateCapturePlan(
				slot.Local,
				slot.Type,
				slot.Mode,
				CopiesSnapshot: copies,
				MovesOwner: moves,
				BorrowsReadonly: borrows,
				OwnsCapture: moves && owned));
		}

		var environment = new MirDelegateEnvironmentPlan(
			_builder.CurrentScope,
			plans.MoveToImmutable(),
			OwnedByFormation: true,
			CleanupAtOwnerScope: true);

		return _builder.AppendValue(new MirLambda(lambda.Origin, lambda.Type, implementation, captures)
		{
			CallableAbi = MirDelegatePlanValidator.SafeClosureDescriptor(implementation.Signature),
			Environment = environment
		});
	}

	/// <summary>
	/// A native function address uses the selected native ABI and no safe
	/// context thunk; unsafe authority remains a lexical scope obligation.
	/// </summary>
	private MirValueId LowerNativeFunctionAddress(HirNativeFunctionAddress address)
	{
		var descriptor = MirDelegatePlanValidator.NativeDescriptor(address.Target, address.Abi);

		return _builder.AppendValue(new MirNativeFunctionAddress(address.Origin, address.Type, address.Target, address.Abi)
		{
			CallableAbi = descriptor
		});
	}

	/// <summary>
	/// Invocation evaluates the callable value before its arguments and keeps
	/// the selected uniform safe or native ABI descriptor explicit.
	/// </summary>
	private MirValueId LowerDelegateInvoke(HirOrigin origin, TypeIdentity type, HirCallSelection selection,
		MirValueId callable, ImmutableArray<MirValueId> arguments, AbiSignatureIdentity? nativeAbi)
	{
		MirCallableAbiDescriptor descriptor;

		if (selection.IsNative)
		{
			if (nativeAbi is not { } abi)
				throw new UnsupportedOperation(origin, "Native delegate invocation has no selected ABI.");

			descriptor = MirDelegatePlanValidator.NativeDescriptor(selection.Signature, abi);
		}
		else
		{
			descriptor = MirDelegatePlanValidator.SafeInvokeDescriptor(selection.Signature);
		}

		return _builder.AppendValue(new MirDelegateInvoke(origin, type, selection, callable, arguments, nativeAbi)
		{
			CallableAbi = descriptor
		});
	}
}
