using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Derives internal parameter-relative result provenance from the actual
/// checked local MIR definition. This is a closed read-only effect subset,
/// not a new source-level return-borrow, retention or delegate contract.
/// Formal reference roots are symbolic during analysis and are substituted
/// with evaluated caller origins only at the matching invocation.
/// </summary>
internal static class MirReturnedOrigins
{
	internal static MirOriginFact? Analyze(MirBody body, Func<MirInvoke, bool> isReadOnlyCall,
		Func<MirBody, MirInvoke, MirReferenceOrigins, MirOriginFact?> returnAtCall)
	{
		if (!SupportsBody(body, isReadOnlyCall) || MirControlFlow.Create(body) is not { } flow)
			return null;

		var parameters = body.Locals.Where(local => local.IsParameter
			&& body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape).Select(local => local.Id).ToImmutableHashSet();
		var entry = MirReferenceOrigins.Empty with
		{
			Locals = parameters.ToImmutableDictionary(parameter => parameter, parameter => new MirOriginFact(ImmutableHashSet.Create(parameter)))
		};
		var declarations = body.Blocks.SelectMany(block => block.Instructions.OfType<MirStorageBegin>()
			.Select(begin => (block.Scope, begin.Local))).ToLookup(item => item.Scope, item => item.Local);
		var incoming = new Dictionary<MirBlockId, MirReferenceOrigins> { [body.Entry] = entry };
		var returned = new Dictionary<MirBlockId, MirOriginFact>();
		var pending = new Queue<MirBlockId>();
		var queued = new HashSet<MirBlockId> { body.Entry };
		pending.Enqueue(body.Entry);

		// The existing finite local origin lattice supplies joins and
		// generation expiration. A local nonreturning SCC does not create
		// a fictional normal result; its operations still pass admission.
		while (pending.TryDequeue(out var id))
		{
			queued.Remove(id);
			var block = body.Blocks[id.Ordinal];
			var state = incoming[id];
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var result = instruction is MirInvoke call ? returnAtCall(body, call, state) : null;
				state = state.Apply(body, block, ordinal, returnedOrigin: result);
			}

			if (block.Terminator is MirReturn { Value: { } value })
			{
				returned[id] = state.Values.GetValueOrDefault(value, MirOriginFact.Unknown);
				continue;
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!flow.IsReachable(edge.Target))
					continue;

				var ended = edge.ExitedScopes.SelectMany(scope => declarations[scope]).ToImmutableHashSet();
				var next = state.Follow(edge, ended, ended);
				if (incoming.TryGetValue(edge.Target, out var previous))
				{
					next = previous.Join(next);
					if (previous.Equivalent(next))
						continue;
				}

				incoming[edge.Target] = next;
				if (queued.Add(edge.Target))
					pending.Enqueue(edge.Target);
			}
		}

		MirOriginFact? summary = null;
		foreach (var fact in returned.Values)
		{
			// Unknown result regions and local storage dependencies cannot
			// become a complete parameter-relative summary.
			if (!fact.HasCompleteBackingOrigins || fact.MayBeExpired || !fact.Roots.IsSubsetOf(parameters))
				return null;

			summary = summary is null ? fact : summary.Join(fact);
		}

		return summary;
	}

	/// <summary>
	/// Substitute the source parameter numbering, including a synthetic
	/// receiver slot where applicable. A receiver address is not the
	/// contents of a reference-bearing receiver field.
	/// </summary>
	internal static MirOriginFact Instantiate(MirBody caller, MirInvoke call, MirReferenceOrigins origins, MirOriginFact summary)
	{
		return summary.SubstituteParameters(parameter =>
		{
			var receiverCount = call.Selection.ReceiverParameterCount;
			if (parameter.Ordinal < receiverCount)
				return call.Receiver is { } receiver ? origins.AddressOrigin(caller, receiver) : MirOriginFact.Unknown;

			var index = parameter.Ordinal - receiverCount;
			return index >= 0 && index < call.Arguments.Length
				? origins.Values.GetValueOrDefault(call.Arguments[index], MirOriginFact.Unknown) : MirOriginFact.Unknown;
		});
	}

	/// <summary>
	/// Every admitted operation must be incapable of publishing or
	/// mutating caller descriptors. A known readonly closed call can
	/// still return a retained dependency; that fact is not non-retention.
	/// Unknown calls, resource cleanup, native and raw operations are
	/// deliberately outside this proof. Ordinary source rules run first.
	/// </summary>
	private static bool SupportsBody(MirBody body, Func<MirInvoke, bool> isReadOnlyCall)
	{
		if (body.AllowsUnsafe || body.NativeExport is not null || body.ConstructorOwner is not null
			|| body.DestructorOwner is not null || body.LambdaOrigin is not null || body.ForwardingThunk is not null
			|| !body.CaptureSlots.IsEmpty || !body.CleanupActions.IsEmpty
			|| body.Scopes.Any(scope => scope.IsUnsafe || !scope.OwnedCleanup.IsEmpty)
			|| body.ExitCleanup.Values.Any(owners => !owners.IsEmpty)
			|| body.Locals.Any(local => local.IsHeapAllocated || MirTypeContracts.IsOwned(local.Type, body.StorageShapes))
			|| MirTypeContracts.IsOwned(body.Signature.ReturnType, body.StorageShapes)
			|| !MirReferenceOrigins.CarriesOrigin(body, body.Signature.ReturnType)
			|| body.Signature.Parameters.Any(parameter => parameter.PassingMode switch
			{
				HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference =>
					body.StorageShapes.GetValueOrDefault(parameter.Type) is not HirReferenceShape,
				HirPassingMode.Value => !HirCopyableCallValue.SupportsDetachedStorage(parameter.Type, body.StorageShapes),
				_ => true
			}))
			return false;

		foreach (var block in body.Blocks)
		{
			if (block.Terminator is not (MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch
				or MirBoundsBranch or MirOptionBranch or MirResultBranch or MirSwitch or MirReturn or MirTrap))
				return false;

			foreach (var instruction in block.Instructions)
			{
				if (!SupportsInstruction(instruction))
					return false;
			}
		}

		return true;

		bool IsPrivate(MirPlaceId place)
		{
			return MirDirectPlace.Resolve(body, place) is { } direct && !body.Locals[direct.Local.Ordinal].IsParameter;
		}

		bool SupportsInstruction(MirInstruction instruction)
		{
			return instruction switch
			{
				MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant or MirEnumConstant
					or MirDefaultConstant or MirFormDefault or MirIntegerConvert or MirFloatingConvert or MirScalarUnary or MirScalarBinary
					or MirEnumUnary or MirEnumBinary or MirEnumTest or MirBlockParameter or MirLocalAddress
					or MirDereferenceAddress or MirFieldAddress or MirIndexAddress or MirPayloadAddress
					or MirRead or MirQualifyReference or MirValueField or MirVariantTest
					or MirStructValue or MirArrayValue or MirTaggedValue or MirResultValue
					or MirOptionPayload or MirResultPayload or MirPatternPayload => true,
				MirGlobalAddress global => body.GlobalStorage.GetValueOrDefault(global.Global) is { IsForeign: false },
				// A formal root denotes the incoming referent, not the
				// address of the callee's own parameter descriptor slot.
				MirBorrow borrow => MirDirectPlace.Resolve(body, borrow.Place) is not { } direct
					|| !body.Locals[direct.Local.Ordinal].IsParameter,
				MirStorageBegin begin => !body.Locals[begin.Local.Ordinal].IsParameter,
				MirInitialize initialize => !body.Locals[initialize.Local.Ordinal].IsParameter,
				MirRebindReference rebind => IsPrivate(rebind.Slot),
				MirStore store => IsPrivate(store.Place),
				MirInvoke call => isReadOnlyCall(call),
				_ => false
			};
		}
	}
}
