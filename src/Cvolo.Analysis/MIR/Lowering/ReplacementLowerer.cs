using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lowers declarations, heap storage, discards and replacement stores
/// into ordered ownership and initialization operations.
/// </summary>
internal sealed partial class BodyLowerer
{
	private void LowerDeclaration(HirDeclaration declaration)
	{
		_builder.Append(new MirStorageBegin(declaration.Origin, declaration.Local));
		if (declaration.Initializer is { } initializer)
		{
			var value = LowerValue(initializer);
			_builder.Append(new MirInitialize(declaration.Origin, declaration.Local, value));
		}
	}


	/// <summary>
	/// Heap object formation reserves the actual backing allocation before
	/// evaluating fields, then initializes those fields in source order.
	/// A heap array evaluates its count first and leaves elements uninitialized.
	/// </summary>
	private void LowerHeapDeclaration(HirHeapDeclaration allocation)
	{
		var local = _source.Locals[allocation.Local.Ordinal];
		_builder.Append(new MirStorageBegin(allocation.Origin, local.Id));
		MirValueId? count = allocation.Kind == HirHeapKind.Array ? LowerValue(allocation.Operand) : null;
		var zeroSized = allocation.ElementSize == 0;
		var descriptor = new MirAllocationDescriptor(local.Type, allocation.AllocatedType,
			zeroSized ? MirAllocationProvider.Sentinel : MirAllocationProvider.Hosted,
			zeroSized ? null : MirAllocationContract.DefaultAllocatorProvider,
			allocation.Kind == HirHeapKind.Array ? 0 : 1,
			allocation.ElementSize, allocation.AllocationStride, allocation.ElementAlignment,
			allocation.LayoutProvenance, DynamicElementCount: allocation.Kind == HirHeapKind.Array);
		var place = _builder.AppendPlace(new MirHeapReserve(allocation.Origin, local.Type, local.Id, allocation.Kind, allocation.AllocatedType, count, descriptor));
		var allocateBlock = _builder.Current
			?? throw new InvalidOperationException("Heap reservation requires an open allocation block.");
		var scope = _builder.CurrentScope;
		MirBlockId successBlock;
		MirBlockId failureBlock;
		if (descriptor.Provider == MirAllocationProvider.Hosted)
		{
			successBlock = _builder.CreateBlock(scope);
			failureBlock = _builder.CreateBlock(scope);
			var succeeded = _builder.AppendValue(new MirAllocationSucceeded(allocation.Origin,
				TypeSymbol.Bool.Identity, place));
			_builder.Terminate(new MirBranch(allocation.Origin, succeeded,
				_builder.Edge(successBlock), _builder.Edge(failureBlock)));
			_builder.SelectBlock(failureBlock);
			_builder.Terminate(new MirTrap(allocation.Origin, MirTrapKind.AllocationFailure));
			_builder.SelectBlock(successBlock);
		}
		else
		{
			successBlock = allocateBlock;
			failureBlock = _builder.CreateBlock(scope);
			_builder.SelectBlock(failureBlock);
			_builder.Terminate(new MirTrap(allocation.Origin, MirTrapKind.AllocationFailure));
			_builder.SelectBlock(allocateBlock);
		}

		if (allocation.Kind == HirHeapKind.Object)
		{
			if (_source.GetOperation(allocation.Operand) is HirStructValue structure)
			{
				foreach (var field in structure.Fields)
				{
					var value = LowerValue(field.Value);
					_builder.Append(new MirHeapInitializeField(allocation.Origin, place, field.FieldOrdinal, value));
				}
			}
			else if (_source.GetOperation(allocation.Operand) is HirCall constructor)
			{
				var arguments = LowerArguments(constructor);
				_builder.AppendValue(new MirConstruct(constructor.Origin, constructor.Type, place, constructor.Selection, arguments));
			}
		}

		if (allocation.Kind == HirHeapKind.Array)
			_builder.Append(new MirHeapInitializeElements(allocation.Origin, place, allocation.AllocatedType));

		_builder.Append(new MirHeapPublish(allocation.Origin, place));
		_heapReservations[local.Id] = place;
		_allocationPlans.Add(new MirAllocationPlan(allocation.Origin, descriptor, allocateBlock,
			successBlock, failureBlock, descriptor.Provider == MirAllocationProvider.Hosted ? successBlock : null, null)
		{
			Mode = MirAllocationMode.FailFast,
			Reservation = place,
			Local = local.Id,
			AllocatorInstanceIdentity = descriptor.Provider == MirAllocationProvider.Hosted
				? MirAllocationContract.InstanceIdentity(local.Id, place) : null
		});
	}


	private bool IsOwned(TypeIdentity type)
	{
		return MirTypeContracts.IsOwned(type, _source.StorageShapes);
	}


	private void LowerDiscard(HirOperationId operand)
	{
		if (_source.GetOperation(operand) is HirOptionalChain chain && chain.Type.Equals(TypeSymbol.Void.Identity))
		{
			LowerOptionalChain(chain);
			return;
		}

		var value = LowerValue(operand);
		var source = (HirValue)_source.GetOperation(operand);
		if (IsOwned(source.Type))
		{
			_builder.Append(new MirDiscardOwner(source.Origin, value));
		}
	}


	private void LowerReplacement(HirOwnedReplace replacement)
	{
		var destination = LowerPlace(replacement.Place);
		if (_source.GetOperation(replacement.Value) is HirCall constructor
			&& constructor.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination)
		{
			if (!MirTypeContracts.SupportsCall(constructor.Selection, _source.StorageShapes))
				throw Unsupported(constructor);

			var arguments = LowerArguments(constructor);
			_builder.Append(new MirBeginConstructorReplacement(replacement.Origin, destination, constructor.Selection, arguments,
				replacement.PreviousState, replacement.Cleanup, replacement.Destructor));
			_builder.Append(new MirDestroyOld(replacement.Origin, destination));
			_builder.Append(new MirConstructInto(replacement.Origin, destination, constructor.Selection, arguments));
			_builder.Append(new MirPublishReplacement(replacement.Origin, destination));
			return;
		}

		var staged = LowerValue(replacement.Value);
		Replace(replacement.Origin, destination, staged, replacement.PreviousState, replacement.Cleanup, replacement.Destructor);
	}


	private void Replace(HirOrigin origin, MirPlaceId destination, MirValueId staged, DestinationOwnershipState? state,
		DestinationCleanupPlan cleanup, TypeIdentity? destructor)
	{
		_builder.Append(new MirBeginReplacement(origin, destination, staged, state, cleanup, destructor));
		_builder.Append(new MirDestroyOld(origin, destination));
		_builder.Append(new MirInstallReplacement(origin, destination, staged));
		_builder.Append(new MirPublishReplacement(origin, destination));
	}


	private void LowerUnionStore(HirUnionStore store)
	{
		var projection = (HirUnionPayloadPlace)_source.GetOperation(store.Place);
		var destination = LowerPlace(projection.Receiver);
		var payload = LowerValue(store.Value);

		MirValueInstruction tagged = _source.StorageShapes.GetValueOrDefault(projection.Owner) is HirResultShape
			? new MirResultValue(store.Origin, projection.Owner, projection.VariantOrdinal, payload)
			: new MirTaggedValue(store.Origin, projection.Owner, projection.VariantOrdinal, payload);

		var appended = _builder.AppendValue(tagged);
		if (store.TagAwareCleanup)
		{
			Replace(store.Origin, destination, appended, null, DestinationCleanupPlan.TagAwareUnionCleanup, null);
		}
		else
		{
			_builder.Append(new MirStore(store.Origin, destination, appended));
		}
	}
}
