using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Checks the exact frozen graph, including typed operand availability,
/// scope transitions and selected scalar contracts. It does not certify
/// definite assignment of source locals or any ownership/effect proof.
/// </summary>
internal static class MirSemanticVerifier
{
	/// <summary>
	/// Rechecks a graph without optional effect evidence or backing dispositions.
	/// </summary>
	internal static bool IsValid(MirBody body)
	{
		return IsValid(body, null);
	}

	/// <summary>
	/// Rechecks a graph against optional verified source effect evidence.
	/// Ordinary standalone verification retains opaque-call barriers.
	/// </summary>
	internal static bool IsValid(MirBody body, MirCallEffects? effects,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null)
	{
		if (!MirStructuralVerifier.IsStructurallyValid(body))
			return false;

		if (!MirOwnershipPolicyVerifier.IsValid(body))
			return false;

		if (body.BodyInstanceId is null)
			return false;

		if (body.EnvironmentId is null)
			return false;

		if (body.GraphState is not (MirGraphState.CleanupElaborated or MirGraphState.Verified))
			return false;

		if (MirFunction.Create(body) is not { } function)
			return false;

		if (!function.MatchesRevision(body.Revision))
			return false;

		var checkedDispositions = backingDispositions is null && !body.PrivateBackingRelease
			? null : new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		if (!TryVerifySymbolic(body, out var expected, elaborated: true, effects: effects, backingDispositions: checkedDispositions))
			return false;

		var exitCleanup = body.ExitCleanup;
		if (exitCleanup is null)
			return false;

		if (expected.Count != exitCleanup.Count)
			return false;

		foreach (var (site, cleanup) in expected)
		{
			if (!exitCleanup.TryGetValue(site, out var actual))
				return false;

			if (actual.IsDefault)
				return false;

			if (!cleanup.SequenceEqual(actual))
				return false;
		}

		var cleanupElaboration = new MirCleanupElaboration(body, effects);
		if (!cleanupElaboration.IsValid())
			return false;

		if (backingDispositions is not null && checkedDispositions is not null)
		{
			foreach (var (site, owners) in checkedDispositions)
			{
				backingDispositions.Add(site, owners);
			}
		}

		return true;
	}

	/// <summary>
	/// Checks the symbolic graph before selecting edge cleanup obligations.
	/// The public graph verification additionally requires the exact
	/// immutable exit plan, so deleting or changing a plan cannot pass.
	/// </summary>
	internal static bool TryVerifySymbolic(MirBody body, out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup, bool elaborated = false,
		MirCallEffects? effects = null, Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>? inferredTransfers = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null)
	{
		return TryVerifySymbolicCore(body, out exitCleanup, elaborated, effects, inferredTransfers, privateRelease: body.PrivateBackingRelease, backingDispositions: backingDispositions);
	}

	/// <summary>
	/// Queries a strict subset of lexical and terminal release obligations. This
	/// cannot certify a complete graph or publish a transfer selection.
	/// Scalar-field allocations may be accessed directly without exposing
	/// a reference to their backing. An evaluated scalar field or whole
	/// non-owning scalar-field object loan used exclusively by checked
	/// non-retaining calls can also remain private.
	/// Scalar heap arrays with confined descriptor and element uses are
	/// also independent allocations.
	/// Counted and stacked actions use the same activation equations;
	/// registrations may carry scalar snapshots or independent owners
	/// with the same checked transport as exact backing inference.
	/// </summary>
	internal static bool TryVerifyPrivateBackingReleases(MirBody body, MirCallEffects effects,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> releases,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? dispositions = null)
	{
		releases = ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;
		if (body.AllowsUnsafe)
			return false;

		if (body.ConstructorOwner is not null || body.DestructorOwner is not null || body.NativeExport is not null)
			return false;

		if (!body.CaptureSlots.IsEmpty)
			return false;

		if (body.StorageShapes.GetValueOrDefault(body.Signature.ReturnType) is not (HirReferenceShape or HirStructShape or HirOptionShape or HirResultShape or HirUnionShape))
			return false;

		if (MirTypeContracts.IsOwned(body.Signature.ReturnType, body.StorageShapes))
			return false;

		if (!MirReferenceOrigins.CarriesOrigin(body, body.Signature.ReturnType))
			return false;

		if (body.Signature.Parameters.Any(parameter => !IsPrivateReleaseParameter(parameter)))
			return false;

		if (body.Locals.Any(IsRejectedPrivateReleaseLocal))
			return false;

		var instructions = body.Blocks
			.SelectMany(block => block.Instructions)
			.ToArray();
		// Local delegates still require checked formation, capture and
		// selected target evidence. Scalar arguments alone do not admit
		// an opaque callback as a private boundary.
		if (instructions.Any(instruction => instruction is MirGlobalAddress))
			return false;

		return TryVerifySymbolicCore(body, out releases, false, effects, null, privateRelease: true, backingDispositions: dispositions);

		// <summary>
		// Checks whether a non-heap owned local cannot be transported by a
		// private release activation and must be rejected.
		// </summary>
		bool IsRejectedPrivateReleaseLocal(HirLocal local)
		{
			if (local.IsHeapAllocated)
				return false;

			if (!MirTypeContracts.IsOwned(local.Type, body.StorageShapes))
				return false;

			return !HirDeferOwnerCapture.SupportsTransport(local.Type, body.StorageShapes);
		}

		// <summary>
		// Incoming references cannot designate allocations that have not
		// yet been acquired by this invocation. Raw and owning parameters
		// remain outside the subset; calls still require their own proof.
		// </summary>
		bool IsPrivateReleaseParameter(HirParameter parameter)
		{
			if (parameter.PassingMode == HirPassingMode.Value)
			{
				if (MirCallEffects.IsDetachedSnapshot(body, parameter))
					return true;

				return body.StorageShapes.GetValueOrDefault(parameter.Type) is HirSliceShape slice
					&& ScalarPrimitiveFacts.IsScalar(slice.Element);
			}

			if (parameter.PassingMode is HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
			{
				if (body.StorageShapes.GetValueOrDefault(parameter.Type) is not HirReferenceShape reference)
					return false;

				if (ScalarPrimitiveFacts.IsScalar(reference.Referent))
					return true;

				return body.StorageShapes.GetValueOrDefault(reference.Referent) is HirStructShape;
			}

			return false;
		}
	}

	/// <summary>
	/// Collects release candidates only after the graph's operand and
	/// control-flow contracts have been verified. A confined call loan
	/// does not publish the address, but the ordinary alias facts remain.
	/// </summary>
	private static ImmutableHashSet<HirLocalId> PrivateReleaseCandidates(MirBody body, MirCallEffects effects, ImmutableHashSet<MirValueId> confinedLoans)
	{
		var instructions = body.Blocks
			.SelectMany(block => block.Instructions)
			.ToArray();
		var privateArrays = PrivateScalarArrayBackings(body);
		var exposed = new HashSet<HirLocalId>();
		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var place = instruction switch
				{
					MirBorrow borrow when !confinedLoans.Contains(new MirValueId(block.Id, ordinal)) => borrow.Place,
					MirInvoke call when !effects.ProvesBackingPreservingCall(body, call) => call.Receiver,
					MirIteratorInvoke iterator => iterator.Receiver,
					MirSliceView view => view.Array,
					_ => (MirPlaceId?)null
				};
				if (place is { } selected)
				{
					if (MirDirectPlace.Resolve(body, selected) is { } direct)
					{
						exposed.Add(direct.Local);
					}
				}
			}
		}

		return instructions
			.OfType<MirHeapReserve>()
			.Where(IsPrivateReserve)
			.Select(reserve => reserve.Local)
			.ToImmutableHashSet();

		// <summary>
		// Checks whether a heap reserve keeps its backing private and admits
		// the storage shape required by its heap kind.
		// </summary>
		bool IsPrivateReserve(MirHeapReserve reserve)
		{
			if (exposed.Contains(reserve.Local))
				return false;

			if (reserve.Kind == HirHeapKind.Object)
			{
				return body.StorageShapes.GetValueOrDefault(reserve.Type) is HirStructShape shape
					&& shape.SupportsHeapFormation(body.StorageShapes);
			}

			if (reserve.Kind == HirHeapKind.Array)
				return privateArrays.Contains(reserve.Local);

			return false;
		}
	}

	/// <summary>
	/// A scalar heap slice remains private when its descriptor slot is
	/// only read and every evaluated descriptor is confined to length,
	/// checked indexing and scalar iteration. Passing, storing or borrowing
	/// the descriptor or an element is not a scalar observation. The complete
	/// use set is checked over the verified graph, including edge arguments.
	/// This proves neither a returned backing nor permission to free a view.
	/// </summary>
	private static ImmutableHashSet<HirLocalId> PrivateScalarArrayBackings(MirBody body)
	{
		var candidates = body.Blocks
			.SelectMany(block => block.Instructions)
			.OfType<MirHeapReserve>()
			.Where(IsScalarArrayReserve)
			.Select(reserve => reserve.Local)
			.ToImmutableHashSet();
		if (candidates.IsEmpty)
			return candidates;

		var addresses = new Dictionary<MirPlaceId, HirLocalId>();
		var descriptors = new Dictionary<MirValueId, HirLocalId>();
		var excluded = new HashSet<HirLocalId>();
		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				if (block.Instructions[ordinal] is MirLocalAddress address && candidates.Contains(address.Local))
				{
					addresses.Add(new MirPlaceId(block.Id, ordinal), address.Local);
				}
			}
		}

		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirRead read)
				{
					if (addresses.TryGetValue(read.Place, out var owner))
					{
						descriptors.Add(new MirValueId(block.Id, ordinal), owner);
					}
					else
					{
						ExcludeSlots(MirOperandUses.Places(instruction));
					}
				}
				else
				{
					ExcludeSlots(MirOperandUses.Places(instruction));
				}

				// These operations name local slots directly, rather than
				// through a place operand. Only reserve/publish may form
				// the backing descriptor in this release-only subset.
				switch (instruction)
				{
					case MirInitialize initialize:
						excluded.Add(initialize.Local);

						break;

					case MirDeferCaptureAddress capture:
						excluded.Add(capture.Local);

						break;

					case MirDeferRegister registration:
						excluded.UnionWith(registration.Captures);
						foreach (var snapshot in registration.Snapshots)
						{
							excluded.Add(snapshot.Local);
							if (snapshot.Destination is { } destination)
							{
								excluded.Add(destination);
							}
						}

						break;
				}
			}

			ExcludeSlots(MirOperandUses.Places(block.Terminator));
		}

		foreach (var block in body.Blocks)
		{
			foreach (var instruction in block.Instructions)
			{
				foreach (var operand in MirOperandUses.Values(body, instruction))
				{
					if (descriptors.TryGetValue(operand, out var owner))
					{
						if (!IsScalarAccess(instruction, operand))
						{
							excluded.Add(owner);
						}
					}
				}
			}

			foreach (var operand in MirOperandUses.Values(body, block.Terminator))
			{
				if (!descriptors.TryGetValue(operand, out var owner))
					continue;

				var allowed = block.Terminator switch
				{
					MirSliceBoundsBranch bounds => bounds.Slice == operand,
					MirSliceIterationBranch iteration => iteration.Slice == operand,
					_ => false
				};
				if (!allowed)
				{
					excluded.Add(owner);
				}
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				foreach (var argument in edge.Arguments)
				{
					if (descriptors.TryGetValue(argument, out var owner))
					{
						excluded.Add(owner);
					}
				}
			}
		}

		return candidates.Except(excluded);

		// <summary>
		// Checks whether a heap reserve allocates a scalar slice backing.
		// </summary>
		bool IsScalarArrayReserve(MirHeapReserve reserve)
		{
			if (reserve.Kind != HirHeapKind.Array)
				return false;

			if (body.StorageShapes.GetValueOrDefault(reserve.Type) is not HirSliceShape slice)
				return false;

			return ScalarPrimitiveFacts.IsScalar(slice.Element);
		}

		// <summary>
		// Excludes the backing owners of pointer places referenced by an
		// instruction that names local slots directly.
		// </summary>
		void ExcludeSlots(IEnumerable<MirPlaceId> places)
		{
			foreach (var place in places)
			{
				if (addresses.TryGetValue(place, out var owner))
				{
					excluded.Add(owner);
				}
			}
		}

		// <summary>
		// Checks whether an instruction reads or writes a confined scalar
		// descriptor or element without exposing it.
		// </summary>
		bool IsScalarAccess(MirInstruction instruction, MirValueId descriptor)
		{
			return instruction switch
			{
				MirSliceLength length => length.Slice == descriptor,
				MirSliceAddress address => address.Slice == descriptor && ScalarPrimitiveFacts.IsScalar(address.Type),
				MirRead read => IsScalarElement(read.Place, descriptor),
				MirStore store => store.Value != descriptor && IsScalarElement(store.Place, descriptor),
				_ => false
			};
		}

		// <summary>
		// Checks that a place instruction addresses a scalar element of the
		// selected descriptor.
		// </summary>
		bool IsScalarElement(MirPlaceId place, MirValueId descriptor)
		{
			if (body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] is not MirSliceAddress address)
				return false;

			if (address.Slice != descriptor)
				return false;

			return ScalarPrimitiveFacts.IsScalar(address.Type);
		}
	}

	/// <summary>
	/// A loan is confined when every evaluated use is a checked non-retaining
	/// call, a scalar payload access or a closed transport to such a use.
	/// A private reference
	/// slot may have one static initializer, direct rebinds and direct reads.
	/// A preceding direct write selects the local slot version. Ordinary
	/// CFG predecessors supply all possible incoming writes; invocation-
	/// sensitive cleanup paths retain the conservative all-writer relation.
	/// Ordinary same-scope reference block arguments and closed reference
	/// descriptors share a component-sensitive complete-use relation. A descriptor slot
	/// admits initialization, direct whole and projected descriptor replacement,
	/// copies, field reads and scalar sibling stores. Indirect reference writes,
	/// address escape, captures, general aggregates and cleanup
	/// continuation arguments remain barriers. Closed tagged formation,
	/// tag observation and checked by-value extraction use logical
	/// variant components. Ordinary origin and
	/// activation checks still apply.
	/// </summary>
	private static ImmutableHashSet<MirValueId> FindConfinedCallLoans(MirBody body, MirCallEffects effects, MirControlFlow flow)
	{
		var paths = new Dictionary<TypeIdentity, List<ImmutableArray<int>>?>();
		var visiting = new HashSet<TypeIdentity>();
		var slots = body.Locals
			.Where(IsLoanSlot)
			.Select(local => local.Id)
			.ToHashSet();
		var initializers = body.Blocks
			.SelectMany(block => block.Instructions)
			.OfType<MirInitialize>()
			.ToLookup(initialize => initialize.Local);
		slots.RemoveWhere(slot => initializers[slot].Count() != 1);

		var reads = new Dictionary<HirLocalId, List<(MirValueId Value, int ValueLeaf, int SlotLeaf)>>();
		var localSources = new Dictionary<(MirValueId Value, int Leaf), (MirValueId Value, int Leaf)>();
		var lastWrites = new Dictionary<(MirBlockId Block, HirLocalId Slot, int Leaf), (MirValueId Value, int Leaf)>();
		var storageBegins = new HashSet<(MirBlockId Block, HirLocalId Slot)>();
		var storageScopes = body.Blocks
			.SelectMany(block => block.Instructions
				.OfType<MirStorageBegin>()
				.Select(begin => (begin.Local, block.Scope)))
			.ToLookup(begin => begin.Local, begin => begin.Scope);

		// <summary>
		// Selects non-parameter, non-heap locals whose storage carries a
		// reference or a closed loan descriptor.
		// </summary>
		bool IsLoanSlot(HirLocal local)
		{
			if (local.IsParameter)
				return false;

			if (local.IsHeapAllocated)
				return false;

			if (body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape)
				return true;

			return IsLoanDescriptor(local.Type);
		}

		foreach (var slot in slots)
		{
			reads.Add(slot, []);
		}

		foreach (var block in body.Blocks)
		{
			// A block-local write defines only the selected logical leaves.
			// Record exit writes per leaf for predecessor queries.
			var writes = new Dictionary<(HirLocalId Slot, int Leaf), (MirValueId Value, int Leaf)>();
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirRead read && ReadSlot(read.Place) is { } slot && reads.TryGetValue(slot, out var uses))
				{
					if (MirReferenceOrigins.CarriesOrigin(body, read.Type))
					{
						var loaded = new MirValueId(block.Id, ordinal);
						if (MirDirectPlace.Resolve(body, read.Place) is not { } direct)
						{
							slots.Remove(slot);
						}
						else if (MapSlotComponents(slot, loaded, FieldPrefix(direct)) is not { } mapping)
						{
							slots.Remove(slot);
						}
						else
						{
							foreach (var (slotLeaf, valueLeaf) in mapping)
							{
								uses.Add((loaded, valueLeaf, slotLeaf));
								if (writes.TryGetValue((slot, slotLeaf), out var written))
								{
									localSources.Add((loaded, valueLeaf), written);
								}
							}
						}
					}
				}
				else if (instruction is MirFieldAddress field && IsDescriptorField(field))
				{
					// Formation alone does not expose the descriptor slot.
					// All actual consumers are checked below.
				}
				else if (instruction is MirStore store)
				{
					if (!IsDescriptorScalarStore(store) && DescriptorStorePlace(store) is null)
					{
						ExcludeSlots(MirOperandUses.Places(instruction));
					}
				}
				else if (instruction is MirRebindReference rebind)
				{
					if (Slot(rebind.Slot) is not { } destinationSlot || !slots.Contains(destinationSlot))
					{
						ExcludeSlots(MirOperandUses.Places(instruction));
					}
				}
				else
				{
					ExcludeSlots(MirOperandUses.Places(instruction));
				}

				switch (instruction)
				{
					case MirStorageBegin begin:
						var previousKeys = writes.Keys
							.Where(key => key.Slot == begin.Local)
							.ToArray();
						foreach (var key in previousKeys)
						{
							writes.Remove(key);
						}
						if (slots.Contains(begin.Local))
						{
							storageBegins.Add((block.Id, begin.Local));
						}

						break;

					case MirInitialize initialize when slots.Contains(initialize.Local):
						RecordWrite(writes, initialize.Local, initialize.Value, []);

						break;

					case MirRebindReference binding when Slot(binding.Slot) is { } rebound && slots.Contains(rebound):
						RecordWrite(writes, rebound, binding.Value, []);

						break;

					case MirStore replacement when DescriptorStorePlace(replacement) is { } replaced:
						RecordWrite(writes, replaced.Local, replacement.Value, FieldPrefix(replaced));

						break;

					case MirDeferCaptureAddress capture:
						slots.Remove(capture.Local);

						break;

					case MirDeferRegister registration:
						slots.ExceptWith(registration.Captures);
						foreach (var snapshot in registration.Snapshots)
						{
							slots.Remove(snapshot.Local);
							if (snapshot.Destination is { } destination)
							{
								slots.Remove(destination);
							}
						}

						break;
				}
			}

			ExcludeSlots(MirOperandUses.Places(block.Terminator));
			foreach (var (key, written) in writes)
			{
				lastWrites.Add((block.Id, key.Slot, key.Leaf), written);
			}
		}

		// Missing evidence retains every static writer. A read before a
		// local write may still have an exact incoming set on the CFG.
		var incomingSources = new Dictionary<(MirValueId Value, int Leaf), HashSet<(MirValueId Value, int Leaf)>>();
		if (body.CleanupActions.IsEmpty)
		{
			foreach (var slot in slots)
			{
				if (storageScopes[slot].Count() != 1)
					continue;

				var scope = storageScopes[slot].Single();
				foreach (var (loaded, valueLeaf, slotLeaf) in reads[slot])
				{
					var component = (loaded, valueLeaf);
					if (localSources.ContainsKey(component))
						continue;

					if (BeginsBeforeRead(loaded, slot))
						continue;

					if (FindIncomingWrites(loaded.Block, slot, slotLeaf, scope) is not { Count: > 0 } sources)
						continue;

					incomingSources.Add(component, sources);
				}
			}
		}

		// Either every incoming edge of a parameter participates in the
		// relation or none do. A mixed scope/cleanup join must not hide an
		// unproved input from the downstream reborrow check.
		var blockedJoins = body.Blocks
			.SelectMany(block => MirControlFlow.Successors(block.Terminator))
			.Where(IsBlockedJoin)
			.Select(edge => edge.Target)
			.ToHashSet();

		// <summary>
		// Checks whether an edge leaves or enters scopes or crosses a cleanup
		// boundary, which blocks join transport.
		// </summary>
		bool IsBlockedJoin(MirEdge edge)
		{
			if (!edge.ExitedScopes.IsEmpty)
				return true;

			if (!edge.EnteredScopes.IsEmpty)
				return true;

			return edge.CleanupBoundary is not null;
		}

		var transports = new List<((MirValueId Value, int Leaf) Source, (MirValueId Value, int Leaf) Target)>();
		var blocked = new HashSet<(MirValueId Value, int Leaf)>();
		var confinedUses = new HashSet<(MirValueId Value, int Leaf)>();
		var roots = new HashSet<(MirValueId Value, int Leaf)>();
		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var id = new MirValueId(block.Id, ordinal);
				switch (instruction)
				{
					case MirInvoke call when effects.ProvesBackingPreservingCall(body, call):
						// The selected closed summary covers both declared
						// arguments and the evaluated receiver place.
						confinedUses.UnionWith(MirOperandUses.Values(body, call).SelectMany(Components));

						break;

					case MirInvoke forwarding when effects.ReturnedReferenceParameters(body, forwarding) is { } returnedParameters:
						// A closed read-only definition can retain a reference
						// only in its returned value. Every actual argument
						// remains a use; follow the returned alternatives to
						// their eventual consumers before granting confinement.
						confinedUses.UnionWith(MirOperandUses.Values(body, forwarding).SelectMany(Components));
						foreach (var parameter in returnedParameters)
						{
							Connect(forwarding.Arguments[parameter], id, [], []);
						}

						break;

					case MirInitialize initialize when slots.Contains(initialize.Local):
						AddSlotTransport(initialize.Local, initialize.Value, []);

						break;

					case MirRebindReference rebind when Slot(rebind.Slot) is { } slot && slots.Contains(slot):
						AddSlotTransport(slot, rebind.Value, []);

						break;

					case MirStore replacement when DescriptorStorePlace(replacement) is { } replaced:
						AddSlotTransport(replaced.Local, replacement.Value, FieldPrefix(replaced));

						break;

					case MirQualifyReference qualify:
						Connect(qualify.Operand, id, [], []);

						break;

					case MirTaggedValue { Payload: { } payload } tagged when IsTaggedLoanDescriptor(tagged.Type):
						if (MirReferenceOrigins.CarriesOrigin(body, ValueType(payload)))
						{
							Connect(payload, id, [], [tagged.VariantOrdinal]);
						}

						break;

					case MirResultValue { Payload: { } payload } result when IsTaggedLoanDescriptor(result.Type):
						if (MirReferenceOrigins.CarriesOrigin(body, ValueType(payload)))
						{
							Connect(payload, id, [], [result.VariantOrdinal]);
						}

						break;

					case MirResultPayload extracted when IsTaggedLoanDescriptor(ValueType(extracted.Result)):
						if (LoanPaths(extracted.Type) is not null)
						{
							Connect(extracted.Result, id, [extracted.VariantOrdinal], []);
						}
						else if (MirReferenceOrigins.CarriesOrigin(body, extracted.Type))
						{
							blocked.UnionWith(Components(extracted.Result));
						}

						break;

					case MirOptionPayload extracted when IsTaggedLoanDescriptor(ValueType(extracted.Option))
						&& body.StorageShapes[ValueType(extracted.Option)] is HirOptionShape optionShape:
						Connect(extracted.Option, id, [optionShape.SomeOrdinal], []);

						break;

					case MirValueField field when IsLoanDescriptor(ValueType(field.Receiver)):
						if (LoanPaths(field.Type) is not null)
						{
							Connect(field.Receiver, id, [field.FieldOrdinal], []);
						}
						else if (MirReferenceOrigins.CarriesOrigin(body, field.Type))
						{
							blocked.UnionWith(Components(field.Receiver));
						}

						break;

					case MirPatternPayload pattern when ValueType(pattern.Subject).Equals(pattern.Owner)
						&& IsTaggedLoanDescriptor(pattern.Owner):
						if (LoanPaths(pattern.Type) is not null)
						{
							Connect(pattern.Subject, id, [pattern.VariantOrdinal], []);
						}
						else if (MirReferenceOrigins.CarriesOrigin(body, pattern.Type))
						{
							blocked.UnionWith(Components(pattern.Subject));
						}

						break;

					case MirVariantTest test when IsTaggedLoanDescriptor(ValueType(test.Operand)):
						// A verified discriminant observation does not publish the loan.
						confinedUses.UnionWith(Components(test.Operand));

						break;

					case MirStructValue structure when IsLoanDescriptor(structure.Type):
						foreach (var field in structure.Fields)
						{
							var operand = (MirValueInstruction)body.Blocks[field.Value.Block.Ordinal].Instructions[field.Value.Ordinal];
							if (MirReferenceOrigins.CarriesOrigin(body, operand.Type))
							{
								Connect(field.Value, id, [], [field.FieldOrdinal]);
							}
						}

						break;

					case MirBorrow { CapturesIndex: false, ConflictingLoans.IsEmpty: true } borrow
						when LoanSource(borrow.Place) is { } source:
						Connect(source, id, [], []);

						break;

					case MirDereferenceAddress:
					case MirFieldAddress when FindLoanBase(new MirPlaceId(block.Id, ordinal)) is not null:
						// These address formations do not publish a handle.
						// Actual place consumers repeat the evaluated address
						// dependency in MirOperandUses.Values.
						break;

					case MirRead read when IsScalarLoanAccess(read.Place):
						confinedUses.UnionWith(MirOperandUses.Values(body, instruction).SelectMany(Components));

						break;

					case MirStore store when IsScalarLoanAccess(store.Place)
						&& body.Blocks[store.Value.Block.Ordinal].Instructions[store.Value.Ordinal] is MirValueInstruction value
						&& ScalarPrimitiveFacts.IsScalar(value.Type):
						confinedUses.UnionWith(MirOperandUses.Values(body, instruction).SelectMany(Components));

						break;

					default:
						blocked.UnionWith(MirOperandUses.Values(body, instruction).SelectMany(Components));
						if (instruction is MirBorrow { CapturesIndex: false } root && IsDirectHeapLoan(root))
						{
							roots.Add((id, 0));
						}

						break;
				}
			}

			if (block.Terminator is MirOptionBranch optionBranch && IsTaggedLoanDescriptor(ValueType(optionBranch.Option)))
			{
				confinedUses.UnionWith(Components(optionBranch.Option));
			}
			else if (block.Terminator is MirResultBranch resultBranch && IsTaggedLoanDescriptor(ValueType(resultBranch.Result)))
			{
				confinedUses.UnionWith(Components(resultBranch.Result));
			}
			else if (block.Terminator is MirSwitch dispatch && ValueType(dispatch.Subject).Equals(dispatch.Owner)
				&& IsTaggedLoanDescriptor(dispatch.Owner))
			{
				confinedUses.UnionWith(Components(dispatch.Subject));
			}
			else
			{
				blocked.UnionWith(MirOperandUses.Values(body, block.Terminator).SelectMany(Components));
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				for (var index = 0; index < edge.Arguments.Length; index++)
				{
					var argument = edge.Arguments[index];
					if (CanConnectParameterArgument(edge, index))
					{
						Connect(argument, new MirValueId(edge.Target, index), [], []);
					}
					else
					{
						blocked.UnionWith(Components(argument));
					}
				}
			}
		}

		// Propagate any disallowed downstream use back to every possible
		// input. The finite worklist also handles cycles in the use relation.
		var predecessors = transports.ToLookup(edge => edge.Target, edge => edge.Source);
		var unsafeUses = Reach(blocked, predecessors);
		var reachesConfinedUse = Reach(confinedUses, predecessors);
		roots.IntersectWith(reachesConfinedUse);
		roots.ExceptWith(unsafeUses);
		var successors = transports.ToLookup(edge => edge.Source, edge => edge.Target);
		var confined = Reach(roots, successors);

		// A read may also receive a value from an unproved writer.
		// Do not suppress exposure at a shared downstream reborrow.
		var unconfinedSources = transports
			.Select(edge => edge.Source)
			.Where(source => !confined.Contains(source));
		var mixed = Reach(unconfinedSources, successors);

		return confined
			.Where(IsConfinedComponent)
			.Select(component => component.Value)
			.ToImmutableHashSet();

		// <summary>
		// Checks whether an edge argument can connect to a reference or loan
		// block parameter through a clean join.
		// </summary>
		bool CanConnectParameterArgument(MirEdge edge, int index)
		{
			if (!body.CleanupActions.IsEmpty)
				return false;

			if (blockedJoins.Contains(edge.Target))
				return false;

			if (body.Blocks[edge.Target.Ordinal].Instructions[index] is not MirBlockParameter parameter)
				return false;

			if (body.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape)
				return true;

			return IsLoanDescriptor(parameter.Type);
		}

		// <summary>
		// Keeps confined components that are unblocked and originate at a
		// borrow or invoke instruction.
		// </summary>
		bool IsConfinedComponent((MirValueId Value, int Leaf) component)
		{
			if (mixed.Contains(component))
				return false;

			if (unsafeUses.Contains(component))
				return false;

			var instruction = body.Blocks[component.Value.Block.Ordinal].Instructions[component.Value.Ordinal];

			return instruction is MirBorrow or MirInvoke;
		}

		// <summary>
		// Maps each selected slot leaf to the matching evaluated value leaf
		// using logical field ordinals. A partial write cannot define an
		// unselected sibling.
		// </summary>
		List<(int SlotLeaf, int ValueLeaf)>? MapSlotComponents(HirLocalId slot, MirValueId value, ImmutableArray<int> prefix)
		{
			var slotPaths = LoanPaths(body.Locals[slot.Ordinal].Type);
			var valuePaths = ValuePaths(value);
			if (slotPaths is null || valuePaths is null)
				return null;

			var mapping = new List<(int SlotLeaf, int ValueLeaf)>();
			for (var leaf = 0; leaf < valuePaths.Count; leaf++)
			{
				var selected = slotPaths.FindIndex(path => path.SequenceEqual(prefix.Concat(valuePaths[leaf])));
				if (selected < 0)
					return null;

				mapping.Add((selected, leaf));
			}

			var expected = slotPaths.Count(path => path.Take(prefix.Length).SequenceEqual(prefix));

			return mapping.Count == expected && expected > 0 ? mapping : null;
		}

		// <summary>
		// Returns the logical field ordinal prefix of a direct place.
		// </summary>
		ImmutableArray<int> FieldPrefix(MirDirectPlace direct)
		{
			return direct.Projections
				.Select(projection => projection.Ordinal)
				.ToImmutableArray();
		}

		// <summary>
		// Records a write to the selected slot leaves or drops the slot when
		// the written value does not match its closed shape.
		// </summary>
		void RecordWrite(Dictionary<(HirLocalId Slot, int Leaf), (MirValueId Value, int Leaf)> writes,
			HirLocalId slot, MirValueId written, ImmutableArray<int> prefix)
		{
			if (MapSlotComponents(slot, written, prefix) is not { } mapping)
			{
				slots.Remove(slot);
				return;
			}

			foreach (var (slotLeaf, valueLeaf) in mapping)
			{
				writes[(slot, slotLeaf)] = (written, valueLeaf);
			}
		}

		// <summary>
		// Connects a slot write to matching reads or blocks the written
		// components when its shape is not closed.
		// </summary>
		void AddSlotTransport(HirLocalId slot, MirValueId written, ImmutableArray<int> prefix)
		{
			if (MapSlotComponents(slot, written, prefix) is not { } mapping)
			{
				blocked.UnionWith(Components(written));
				return;
			}

			foreach (var (slotLeaf, valueLeaf) in mapping)
			{
				var source = (written, valueLeaf);
				foreach (var (loaded, loadedLeaf, readSlotLeaf) in reads[slot])
				{
					if (readSlotLeaf != slotLeaf)
						continue;

					var target = (loaded, loadedLeaf);
					if (localSources.TryGetValue(target, out var preceding))
					{
						if (preceding != source)
							continue;
					}
					else if (incomingSources.TryGetValue(target, out var incoming) && !incoming.Contains(source))
					{
						continue;
					}

					transports.Add((source, target));
				}
			}
		}

		// <summary>
		// An initialization in a previous activation is not a definition of a
		// read following the current storage begin.
		// </summary>
		bool BeginsBeforeRead(MirValueId read, HirLocalId slot)
		{
			return body.Blocks[read.Block.Ordinal].Instructions
				.Take(read.Ordinal)
				.OfType<MirStorageBegin>()
				.Any(begin => begin.Local == slot);
		}

		// <summary>
		// Searches backwards through the existing verified CFG, stopping at
		// the last direct writer on each path. Repeated nodes need not be
		// expanded twice: this is a finite may-set of static value sites,
		// not a claim about a particular dynamic loop iteration.
		// </summary>
		HashSet<(MirValueId Value, int Leaf)>? FindIncomingWrites(MirBlockId target, HirLocalId slot, int leaf, HirRegionId scope)
		{
			var result = new HashSet<(MirValueId Value, int Leaf)>();
			var visited = new HashSet<MirBlockId>();
			var pending = new Queue<MirBlockId>();
			if (!AddPredecessors(target))
				return null;

			while (pending.TryDequeue(out var current))
			{
				if (!visited.Add(current))
					continue;

				if (lastWrites.TryGetValue((current, slot, leaf), out var written))
				{
					result.Add(written);
					continue;
				}

				if (storageBegins.Contains((current, slot)) || !AddPredecessors(current))
					return null;
			}

			return result;

			// <summary>
			// Enqueues all reachable predecessors of a block unless the walk
			// crosses a scope-exiting edge.
			// </summary>
			bool AddPredecessors(MirBlockId block)
			{
				var predecessors = flow.Predecessors(block);
				if (!flow.IsReachable(block) || predecessors.Count == 0)
					return false;

				foreach (var predecessor in predecessors)
				{
					var edges = MirControlFlow.Successors(body.Blocks[predecessor.Ordinal].Terminator)
						.Where(edge => edge.Target == block);
					if (edges.Any(edge => edge.ExitedScopes.Contains(scope)))
						return false;

					pending.Enqueue(predecessor);
				}

				return true;
			}
		}

		// <summary>
		// Returns the local slot directly named by a place instruction, or null
		// for projected or non-local places.
		// </summary>
		HirLocalId? Slot(MirPlaceId place)
		{
			return Instruction(place) is MirLocalAddress address ? address.Local : null;
		}

		// <summary>
		// Enumerates logical reference leaves of a closed non-owning
		// descriptor. Unsupported shapes and recursive value paths do not
		// establish component transport. Limit expansion of wide shapes;
		// losing precision here cannot grant a release.
		// </summary>
		List<ImmutableArray<int>>? LoanPaths(TypeIdentity type)
		{
			if (paths.TryGetValue(type, out var cached))
				return cached;

			if (body.StorageShapes.GetValueOrDefault(type) is HirReferenceShape)
				return paths[type] = [ImmutableArray<int>.Empty];

			var shape = body.StorageShapes.GetValueOrDefault(type);
			IEnumerable<(int Ordinal, TypeIdentity Type)>? components = shape switch
			{
				HirStructShape { Destructor: null } structure => structure.Fields.Select((field, ordinal) => (ordinal, field.Type)),
				HirOptionShape option => [(option.SomeOrdinal, option.Payload)],
				HirUnionShape union => union.Variants.Select((variant, ordinal) => (ordinal, variant.Type)),
				HirResultShape result => [(result.Ok.Ordinal, result.Ok.Payload), (result.Err.Ordinal, result.Err.Payload)],
				_ => null
			};
			if (components is null || !visiting.Add(type))
				return null;

			var leaves = new List<ImmutableArray<int>>();
			foreach (var (ordinal, component) in components)
			{
				if (shape is HirUnionShape or HirResultShape && component.Equals(TypeSymbol.Void.Identity))
					continue;

				var componentShape = body.StorageShapes.GetValueOrDefault(component);
				if (componentShape is HirEnumShape)
					continue;

				if (componentShape is not HirReferenceShape && ScalarPrimitiveFacts.IsScalar(component))
					continue;

				var nested = LoanPaths(component);
				if (nested is null || leaves.Count + nested.Count > 64)
				{
					visiting.Remove(type);
					return paths[type] = null;
				}

				foreach (var path in nested)
				{
					leaves.Add([ordinal, .. path]);
				}
			}

			visiting.Remove(type);

			return paths[type] = leaves.Count == 0 ? null : leaves;
		}

		// <summary>
		// Checks that only closed, copyable tagged values with known reference
		// paths participate. A reference to tagged storage is a different
		// value and cannot use the by-value payload rule.
		// </summary>
		bool IsTaggedLoanDescriptor(TypeIdentity type)
		{
			if (body.StorageShapes.GetValueOrDefault(type) is not (HirOptionShape or HirUnionShape or HirResultShape))
				return false;

			return LoanPaths(type) is not null;
		}

		// <summary>
		// Checks whether a struct or tagged type has closed reference leaves.
		// </summary>
		bool IsLoanDescriptor(TypeIdentity type)
		{
			if (body.StorageShapes.GetValueOrDefault(type) is not HirStructShape && !IsTaggedLoanDescriptor(type))
				return false;

			return LoanPaths(type) is not null;
		}

		// <summary>
		// Returns the declared type of an evaluated value instruction.
		// </summary>
		TypeIdentity ValueType(MirValueId value)
		{
			return ((MirValueInstruction)body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal]).Type;
		}

		// <summary>
		// Returns the reference leaf paths of the evaluated value.
		// </summary>
		List<ImmutableArray<int>>? ValuePaths(MirValueId value)
		{
			return LoanPaths(ValueType(value));
		}

		// <summary>
		// Whole-value consumers observe every logical reference leaf.
		// Unsupported value types keep a conservative opaque node.
		// </summary>
		IEnumerable<(MirValueId Value, int Leaf)> Components(MirValueId value)
		{
			var count = ValuePaths(value)?.Count ?? 1;

			return Enumerable.Range(0, count)
				.Select(leaf => (value, leaf));
		}

		// <summary>
		// Links only matching logical subpaths of the selected source and
		// target. Formation prefixes a field; extraction removes that prefix;
		// a copy preserves it. Missing evidence blocks the entire source
		// rather than silently dropping a dependency.
		// </summary>
		void Connect(MirValueId source, MirValueId target, ImmutableArray<int> sourcePrefix, ImmutableArray<int> targetPrefix)
		{
			var sourcePaths = ValuePaths(source);
			var targetPaths = ValuePaths(target);
			if (sourcePaths is null || targetPaths is null)
			{
				blocked.UnionWith(Components(source));
				return;
			}

			var matches = 0;
			for (var leaf = 0; leaf < sourcePaths.Count; leaf++)
			{
				var path = sourcePaths[leaf];
				if (!path.Take(sourcePrefix.Length).SequenceEqual(sourcePrefix))
					continue;

				var relative = path.Skip(sourcePrefix.Length);
				var targetLeaf = targetPaths.FindIndex(candidate => candidate.SequenceEqual(targetPrefix.Concat(relative)));
				if (targetLeaf < 0)
				{
					blocked.UnionWith(Components(source));
					return;
				}

				transports.Add(((source, leaf), (target, targetLeaf)));
				matches++;
			}

			var expected = targetPaths.Count(path => path.Take(targetPrefix.Length).SequenceEqual(targetPrefix));
			if (matches == 0 || matches != expected)
			{
				blocked.UnionWith(Components(source));
			}
		}

		// <summary>
		// Resolves only direct field paths rooted in a closed reference
		// descriptor. Dereferences and indexed paths are not slot reads.
		// </summary>
		HirLocalId? DescriptorSlot(MirFieldAddress field)
		{
			if (MirDirectPlace.Resolve(body, field.Receiver) is not { } direct)
				return null;

			if (!direct.Projections.All(projection => projection.Kind == MirProjectionKind.Field))
				return null;

			if (!IsLoanDescriptor(direct.RootType))
				return null;

			return direct.Local;
		}

		// <summary>
		// Checks whether a field address is rooted in a closed descriptor slot.
		// </summary>
		bool IsDescriptorField(MirFieldAddress field)
		{
			return DescriptorSlot(field) is not null;
		}

		// <summary>
		// Returns the closed descriptor slot read through a place, or null when
		// the place is not a descriptor read.
		// </summary>
		HirLocalId? ReadSlot(MirPlaceId place)
		{
			return Instruction(place) is MirFieldAddress field ? DescriptorSlot(field) : Slot(place);
		}

		// <summary>
		// Whole and projected writes of a closed descriptor define only the
		// reference leaves of the exact direct destination. Indirect, indexed
		// and reference-slot writes remain outside this seam.
		// </summary>
		MirDirectPlace? DescriptorStorePlace(MirStore store)
		{
			if (MirDirectPlace.Resolve(body, store.Place) is not { } direct)
				return null;

			if (!slots.Contains(direct.Local))
				return null;

			if (!IsLoanDescriptor(direct.RootType))
				return null;

			if (direct.Projections.Any(projection => projection.Kind != MirProjectionKind.Field))
				return null;

			if (Instruction(store.Place) is not MirPlaceInstruction destination)
				return null;

			if (!IsLoanDescriptor(destination.Type))
				return null;

			if (body.Blocks[store.Value.Block.Ordinal].Instructions[store.Value.Ordinal] is not MirValueInstruction value)
				return null;

			if (!value.Type.Equals(destination.Type))
				return null;

			return direct;
		}

		// <summary>
		// A direct scalar sibling store cannot replace a reference component or
		// expose its containing descriptor. Reference writes and indirect stores
		// still invalidate the closed-slot proof.
		// </summary>
		bool IsDescriptorScalarStore(MirStore store)
		{
			if (Instruction(store.Place) is not MirFieldAddress field)
				return false;

			if (!ScalarPrimitiveFacts.IsScalar(field.Type))
				return false;

			if (MirReferenceOrigins.CarriesOrigin(body, field.Type))
				return false;

			if (DescriptorSlot(field) is not { } slot)
				return false;

			if (!slots.Contains(slot))
				return false;

			if (body.Blocks[store.Value.Block.Ordinal].Instructions[store.Value.Ordinal] is not MirValueInstruction value)
				return false;

			return field.Type.Equals(value.Type);
		}

		// <summary>
		// Excludes the closed slot of every direct place used by an unsupported
		// consumer, invalidating the descriptor proof.
		// </summary>
		void ExcludeSlots(IEnumerable<MirPlaceId> places)
		{
			foreach (var place in places)
			{
				// A reference write, borrow or other unsupported projected
				// consumer invalidates the entire descriptor's closed-slot proof.
				if (MirDirectPlace.Resolve(body, place) is { } direct)
				{
					slots.Remove(direct.Local);
				}
			}
		}

		// <summary>
		// Returns the instruction defined at a place identity.
		// </summary>
		MirInstruction Instruction(MirPlaceId place)
		{
			return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
		}

		// <summary>
		// Finds the evaluated reference through a chain of detached inline
		// fields. Reference-bearing and owning intermediate values, indexed
		// projections and raw addresses are barriers. The graph's field
		// contracts have already been checked.
		// </summary>
		MirValueId? FindLoanBase(MirPlaceId place)
		{
			var instruction = Instruction(place);
			while (instruction is MirFieldAddress field)
			{
				if (!ScalarPrimitiveFacts.IsScalar(field.Type))
				{
					if (body.StorageShapes.GetValueOrDefault(field.Type) is not HirStructShape)
						return null;

					if (!HirCopyableCallValue.SupportsDetachedStorage(field.Type, body.StorageShapes))
						return null;
				}

				instruction = Instruction(field.Receiver);
			}

			return instruction is MirDereferenceAddress dereference ? dereference.Reference : null;
		}

		// <summary>
		// Reborrowing a scalar leaf retains the evaluated parent loan.
		// Every downstream use participates in the same relation.
		// </summary>
		MirValueId? LoanSource(MirPlaceId place)
		{
			if (Instruction(place) is MirDereferenceAddress dereference)
				return dereference.Reference;

			return Instruction(place) is MirPlaceInstruction leaf && ScalarPrimitiveFacts.IsScalar(leaf.Type)
				? FindLoanBase(place) : null;
		}

		// <summary>
		// Checks whether a place accesses a scalar payload of a confined loan.
		// </summary>
		bool IsScalarLoanAccess(MirPlaceId place)
		{
			if (Instruction(place) is not MirPlaceInstruction payload)
				return false;

			if (!ScalarPrimitiveFacts.IsScalar(payload.Type))
				return false;

			return FindLoanBase(place) is not null;
		}

		// <summary>
		// Checks whether a borrow directly loans a heap local or one of its
		// detached struct fields without dynamic indexing.
		// </summary>
		bool IsDirectHeapLoan(MirBorrow borrow)
		{
			if (MirDirectPlace.Resolve(body, borrow.Place) is not { } direct)
				return false;

			if (!body.Locals[direct.Local.Ordinal].IsHeapAllocated)
				return false;

			if (!direct.Projections.All(projection => projection.Kind == MirProjectionKind.Field))
				return false;

			if (Instruction(borrow.Place) is not MirPlaceInstruction place)
				return false;

			if (direct.Projections.IsEmpty)
			{
				if (body.StorageShapes.GetValueOrDefault(place.Type) is not HirStructShape)
					return false;

				return HirCopyableCallValue.SupportsDetachedStorage(place.Type, body.StorageShapes);
			}

			return ScalarPrimitiveFacts.IsScalar(place.Type);
		}
	}

	/// <summary>
	/// Computes the finite reachability closure of seed components over the
	/// transport relation.
	/// </summary>
	private static HashSet<(MirValueId Value, int Leaf)> Reach(IEnumerable<(MirValueId Value, int Leaf)> seeds,
		ILookup<(MirValueId Value, int Leaf), (MirValueId Value, int Leaf)> edges)
	{
		var visited = seeds.ToHashSet();
		var pending = new Queue<(MirValueId Value, int Leaf)>(visited);
		while (pending.TryDequeue(out var current))
		{
			foreach (var next in edges[current])
			{
				if (visited.Add(next))
				{
					pending.Enqueue(next);
				}
			}
		}

		return visited;
	}

	/// <summary>
	/// Runs the common structural and fixed-point verification. The
	/// private-release mode is reachable only by the subset query above.
	/// </summary>
	private static bool TryVerifySymbolicCore(MirBody body, out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup,
		bool elaborated, MirCallEffects? effects, Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>? inferredTransfers,
		bool privateRelease, Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null)
	{
		exitCleanup = ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;
		if (!MirStructuralVerifier.IsStructurallyValid(body))
			return false;

		if (body.BodyInstanceId is not { } instance)
			return false;

		if (!ReferenceEquals(instance.Revision, body.Revision))
			return false;

		if (instance.Source.Snapshot is null)
			return false;

		if (instance.Source.Ordinal < 0)
			return false;

		if (body.EnvironmentId is not { } environment)
			return false;

		if (environment.Source.Snapshot is null)
			return false;

		if (string.IsNullOrWhiteSpace(environment.Source.ResolutionKey))
			return false;

		if (environment.Source.SubstitutionKey is null)
			return false;

		if (body.NativeIntegerBits is not (32 or 64))
			return false;

		if (body.Signature.Callable.IsDependent)
			return false;

		if (!MirTypeContracts.SupportsSignature(body.Signature, body.StorageShapes))
			return false;

		if (body.Blocks.IsDefaultOrEmpty || body.Scopes.IsDefaultOrEmpty || body.Locals.IsDefault)
			return false;

		if (body.Locals.Length < body.Signature.Parameters.Length)
			return false;

		if (!IsBlock(body.Entry))
			return false;

		if (body.GlobalStorage.Any(pair => !IsValidGlobalEntry(pair)))
			return false;

		var scopes = new Dictionary<HirRegionId, MirScope>();
		foreach (var scope in body.Scopes)
		{
			if (!ReferenceEquals(scope.Id.Revision, body.SourceRevision))
				return false;

			if (scope.Id.Ordinal < 0)
				return false;

			if (scope.Parent is { } parent)
			{
				if (!scopes.ContainsKey(parent))
					return false;
			}
			else if (scope.Id != body.RootScope)
			{
				return false;
			}

			if (!scopes.TryAdd(scope.Id, scope))
				return false;
		}

		if (!scopes.TryGetValue(body.RootScope, out var root))
			return false;

		if (root.Parent is not null)
			return false;

		if (body.Blocks[body.Entry.Ordinal].Scope != body.RootScope)
			return false;

		if (body.CaptureSlots.IsDefault)
			return false;

		var lambdaOrigin = body.LambdaOrigin;
		if (lambdaOrigin is null && !body.CaptureSlots.IsEmpty)
			return false;

		if (lambdaOrigin is not null)
		{
			if (body.ForwardingThunk is not null || body.NativeExport is not null)
				return false;

			if (lambdaOrigin is not HirGeneratedOrigin
				{
					Purpose: HirGeneratedPurpose.LambdaBody,
					Role: HirGeneratedRole.ClosureBody
				})
			{
				return false;
			}

			if (body.AllowsUnsafe)
				return false;

			if (body.Receiver is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null)
				return false;

			if (lambdaOrigin.FilePath != root.Origin.FilePath)
				return false;
		}

		if (body.ForwardingThunk is { } forwarding)
		{
			if (body.AllowsUnsafe || body.NativeExport is not null)
				return false;

			if (body.Receiver is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null)
				return false;

			if (forwarding.ContextReceiver is { } contextSlot)
			{
				if (contextSlot != new HirLocalId(body.SourceRevision, body.Signature.Parameters.Length))
					return false;
			}

			var expectedLocals = body.Signature.Parameters.Length + (forwarding.ContextReceiver.HasValue ? 1 : 0);
			if (body.Locals.Length != expectedLocals)
				return false;
		}

		if (body.Locals.Length < body.Signature.Parameters.Length + body.CaptureSlots.Length)
			return false;

		if (root.IsUnsafe)
			return false;

		if (body.NativeExport is { } export)
		{
			if (string.IsNullOrWhiteSpace(export.LinkageName))
				return false;

			if (body.Receiver is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null)
				return false;

			if (body.Signature.Parameters.Any(parameter => parameter.PassingMode is not (HirPassingMode.Value or HirPassingMode.RawPointer) || parameter.Default is not null))
				return false;

			var parameterTypes = body.Signature.Parameters.Select(parameter => parameter.Type);
			if (!export.Abi.MatchesNativeSourceSignature(body.Signature.ReturnType, parameterTypes))
				return false;
		}

		if (body.Receiver is { } receiver)
		{
			if (body.Signature.Parameters.IsEmpty)
				return false;

			if (receiver != body.Locals[0].Id)
				return false;

			if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape)
				return false;
		}

		// An incoming instance receiver predates every local reservation.
		// Admit only an immutable descriptor of a scalar-field, non-owning
		// struct. The ordinary reference-origin entry fact then accounts for
		// its external backing; call/store retention checks remain mandatory.
		// Check the same boundary on the final exact graph, not only inference.
		if (body.Receiver is not null)
		{
			var requiresIncomingDescriptor = privateRelease || inferredTransfers is not null
				|| body.Blocks.Any(block => block.Terminator is MirReturn { HasExactBackingSelection: true });
			if (requiresIncomingDescriptor)
			{
				if (body.ConstructorOwner is not null || body.DestructorOwner is not null)
					return false;

				if (body.Locals[0] is not { IsParameter: true, IsMutable: false, IsHeapAllocated: false })
					return false;

				if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape incoming)
					return false;

				if (body.StorageShapes.GetValueOrDefault(incoming.Referent) is not HirStructShape { Destructor: null } receiverShape)
					return false;

				if (!receiverShape.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
					return false;
			}
		}

		if (body.ConstructorOwner is { } constructor)
		{
			if (body.Receiver is null)
				return false;

			if (body.DestructorOwner is not null)
				return false;

			if (!body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
				return false;

			if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape { IsMutable: true } constructionReference)
				return false;

			if (!constructionReference.Referent.Equals(constructor))
				return false;
		}

		if (body.DestructorOwner is { } destructor)
		{
			if (body.Receiver is null)
				return false;

			if (body.ConstructorOwner is not null)
				return false;

			if (body.Signature.Parameters.Length != 1)
				return false;

			if (!body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
				return false;

			if (body.StorageShapes.GetValueOrDefault(body.Locals[0].Type) is not HirReferenceShape destructorReference)
				return false;

			if (!destructorReference.Referent.Equals(destructor))
				return false;

			if (body.StorageShapes.GetValueOrDefault(destructor) is not HirStructShape { Destructor: { } selectedDestructor })
				return false;

			if (!selectedDestructor.Equals(body.Signature.Callable))
				return false;
		}

		var declarations = new Dictionary<HirLocalId, HirRegionId>();
		var declarationSites = new Dictionary<HirLocalId, (MirBlockId Block, int Ordinal)>();
		var initializationSites = new Dictionary<HirLocalId, (MirBlockId Block, int Ordinal)>();
		var delegations = 0;
		var heapReservations = new Dictionary<HirLocalId, MirPlaceId>();
		var heapPublications = new Dictionary<MirPlaceId, MirValueId>();
		var heapFields = new Dictionary<MirPlaceId, List<(MirValueId Id, MirHeapInitializeField Field)>>();
		var heapConstructed = new HashSet<MirPlaceId>();
		var freshPlaces = new HashSet<MirPlaceId>();
		var constructedPlaces = new HashSet<MirPlaceId>();
		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			var isParameter = index < body.Signature.Parameters.Length;
			var captureIndex = index - body.Signature.Parameters.Length;
			var isCapture = captureIndex >= 0 && captureIndex < body.CaptureSlots.Length;
			var isContext = body.ForwardingThunk?.ContextReceiver == local.Id;
			if (local.Id != new HirLocalId(body.SourceRevision, index))
				return false;

			if (!MirTypeContracts.SupportsValue(local.Type, body.StorageShapes))
				return false;

			if (local.IsHeapAllocated && local.IsParameter)
				return false;

			if (local.IsParameter != (isParameter || isCapture || isContext))
				return false;

			if (!OriginIsValid(local.Origin))
				return false;

			if (isParameter)
			{
				if (local.IsMutable)
					return false;

				if (!local.Type.Equals(body.Signature.Parameters[index].Type))
					return false;
			}

			if (isCapture)
			{
				var slot = body.CaptureSlots[captureIndex];
				if (slot.Local != local.Id)
					return false;

				if (local.IsMutable)
					return false;

				if (!slot.Type.Equals(local.Type))
					return false;

				if (!HirCopyableCallValue.SupportsCaptureStorage(slot.Type, body.StorageShapes))
					return false;

				if (slot.Mode is not (LambdaCaptureMode.Default or LambdaCaptureMode.Move or LambdaCaptureMode.Ref))
					return false;
			}

			if (isContext)
			{
				if (local.IsMutable)
					return false;

				if (body.StorageShapes.GetValueOrDefault(local.Type) is not HirReferenceShape { IsMutable: false })
					return false;
			}

			if (local.IsParameter)
			{
				declarations.Add(local.Id, body.RootScope);
			}
		}

		for (var index = 0; index < body.Blocks.Length; index++)
		{
			var block = body.Blocks[index];
			if (block.Id != new MirBlockId(body.Revision, index))
				return false;

			if (!scopes.ContainsKey(block.Scope))
				return false;

			if (block.Instructions.IsDefault)
				return false;

			if (!MirInstructionSchema.IsAdmitted(block.Terminator))
				return false;

			if (block.Instructions.Any(instruction => !MirInstructionSchema.IsAdmitted(instruction)))
				return false;

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirStorageBegin begin)
				{
					if (GetLocal(begin.Local) is not { IsParameter: false })
						return false;

					if (!declarations.TryAdd(begin.Local, block.Scope))
						return false;

					if (!declarationSites.TryAdd(begin.Local, (block.Id, ordinal)))
						return false;
				}

				if (instruction is MirInitialize initialize)
				{
					if (!initializationSites.TryAdd(initialize.Local, (block.Id, ordinal)))
						return false;
				}

				if (instruction is MirInvoke { Selection.Receiver.Source.Kind: HirReceiverKind.DelegatingDestination })
				{
					delegations++;
				}

				if (instruction is MirHeapReserve reserve)
				{
					if (!heapReservations.TryAdd(reserve.Local, new MirPlaceId(block.Id, ordinal)))
						return false;
				}

				if (instruction is MirHeapPublish publish)
				{
					if (!heapPublications.TryAdd(publish.Allocation, new MirValueId(block.Id, ordinal)))
						return false;
				}

				if (instruction is MirHeapInitializeField field)
				{
					if (!heapFields.TryGetValue(field.Allocation, out var fields))
					{
						fields = [];
						heapFields.Add(field.Allocation, fields);
					}

					fields.Add((new MirValueId(block.Id, ordinal), field));
				}

				if (instruction is MirConstructionAddress)
				{
					freshPlaces.Add(new MirPlaceId(block.Id, ordinal));
				}

				if (instruction is MirConstruct construct)
				{
					var constructDestination = body.Blocks[construct.Destination.Block.Ordinal].Instructions[construct.Destination.Ordinal];
					if (constructDestination is MirConstructionAddress)
					{
						if (!constructedPlaces.Add(construct.Destination))
							return false;
					}
					else if (constructDestination is MirHeapReserve { Kind: HirHeapKind.Object }
						&& !heapConstructed.Add(construct.Destination))
					{
						return false;
					}
				}

				if (instruction is MirBlockParameter)
				{
					if (block.Id == body.Entry)
						return false;

					if (ordinal > 0 && block.Instructions[ordinal - 1] is not MirBlockParameter)
						return false;
				}
			}
		}

		var reservedLocals = heapReservations.Keys.ToHashSet();
		var allocatedLocals = body.Locals
			.Where(local => local.IsHeapAllocated)
			.Select(local => local.Id);
		if (!reservedLocals.SetEquals(allocatedLocals))
			return false;

		var publishedReservations = heapReservations.Values.ToHashSet();
		if (!publishedReservations.SetEquals(heapPublications.Keys))
			return false;

		if (heapFields.Keys.Any(key => !heapPublications.ContainsKey(key)))
			return false;

		foreach (var plan in body.AllocationPlans)
		{
			if (!MirAllocationPlanValidator.IsValid(body, plan))
				return false;

			if (plan.Mode != MirAllocationMode.Synthetic)
			{
				if (plan.Local is not { } plannedLocal)
					return false;

				if (!heapReservations.TryGetValue(plannedLocal, out var reservation))
					return false;

				if (reservation != plan.Reservation)
					return false;
			}
		}

		if (delegations != (body.HasDelegation ? 1 : 0))
			return false;

		if (body.HasDelegation && body.ConstructorOwner is null)
			return false;

		if (!freshPlaces.SetEquals(constructedPlaces))
			return false;

		if (declarations.Count != body.Locals.Length)
			return false;

		if (scopes.Values.Any(scope => !OriginIsValid(scope.Origin) || scope.OwnedCleanup.IsDefault))
			return false;

		foreach (var scope in scopes.Values)
		{
			var expected = body.Locals
				.Where(local => IsOwnedCleanupLocal(local, scope.Id))
				.Reverse()
				.Select(local => local.Id);
			if (!scope.OwnedCleanup.SequenceEqual(expected))
				return false;
		}

		if (inferredTransfers is not null || privateRelease)
		{
			if (elaborated && !body.PrivateBackingRelease)
				return false;

			if (body.AllowsUnsafe)
				return false;

			if (body.Scopes.Any(scope => scope.IsUnsafe))
				return false;

			var queryInstructions = body.Blocks
				.SelectMany(block => block.Instructions);
			if (queryInstructions.Any(IsRejectedPrivateQueryInstruction))
				return false;

			var queryReturns = body.Blocks
				.Select(block => block.Terminator)
				.OfType<MirReturn>();
			if (queryReturns.Any(IsRejectedPrivateQueryReturn))
				return false;
		}

		var flow = MirControlFlow.Create(body);
		if (flow is null)
			return false;

		var cleanup = MirCleanupRouting.Create(body, flow, scopes);
		if (cleanup is null)
			return false;

		if (!body.Blocks.All(VerifyBlock))
			return false;

		if (!VerifyForwardingBody())
			return false;

		if (!VerifyReplacementSources(body, flow))
			return false;

		if (elaborated && !MirDropRecipes.Matches(body, effects))
			return false;

		// Receiver children enter whole-live. Only the closed destructor
		// vocabulary and selected leaf drop evidence establish that every
		// transaction restores this invariant before another operation.
		if (body.DestructorOwner is not null)
		{
			var hasChildReplacement = body.Blocks
				.SelectMany(block => block.Instructions)
				.OfType<MirBeginReplacement>()
				.Any(begin => MirCallEffects.IsDestructorChildReplacementPlace(body, begin.Destination));
			if (hasChildReplacement && !MirCallEffects.PreservesDestructorChildren(body, effects))
				return false;
		}

		if (!privateRelease)
			return MirCleanupActivationVerifier.TryAnalyze(body, scopes, out exitCleanup, elaborated, flow, effects, inferredTransfers, backingDispositions: backingDispositions);

		if (effects is null)
			return false;

		var strict = PrivateReleaseCandidates(body, effects, ImmutableHashSet<MirValueId>.Empty);
		var confinedLoans = FindConfinedCallLoans(body, effects, flow);
		var expanded = confinedLoans.IsEmpty ? strict : PrivateReleaseCandidates(body, effects, confinedLoans);
		var checkedCleanup = ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? checkedDispositions = null;

		// Prefer one whole-graph verification in the common case. If an
		// otherwise eligible owner defeats isolation, retain independently
		// proved releases rather than rejecting every unrelated owner.
		// Each extension rechecks the entire selected set; never merge
		// receipts from incompatible hypothetical executions.
		var selected = MirPrivateReleaseSelection.Select(strict, expanded, VerifyCandidates, backingDispositions is not null);
		if (selected is null)
			return false;

		exitCleanup = checkedCleanup;
		if (backingDispositions is not null && checkedDispositions is not null)
		{
			foreach (var (site, owners) in checkedDispositions)
			{
				backingDispositions.Add(site, owners);
			}
		}

		return true;

		// <summary>
		// Checks that a global declaration identity, universe, name, linkage
		// and type are valid for this graph.
		// </summary>
		bool IsValidGlobalEntry(KeyValuePair<TypeIdentity, HirGlobalStorage> entry)
		{
			var key = entry.Key;
			var global = entry.Value;
			if (!key.Equals(global.Identity))
				return false;

			if (!key.IsNominalDeclaration)
				return false;

			if (!ReferenceEquals(key.Universe, body.Signature.Callable.Universe))
				return false;

			if (string.IsNullOrWhiteSpace(global.QualifiedName))
				return false;

			if (!ValidGlobalLinkage(global))
				return false;

			if (!MirTypeContracts.SupportsValue(global.Type, body.StorageShapes))
				return false;

			return !IsOwned(global.Type);
		}

		// <summary>
		// Checks whether a local belongs to one scope and requires lexical
		// cleanup ownership.
		// </summary>
		bool IsOwnedCleanupLocal(HirLocal local, HirRegionId scopeId)
		{
			if (declarations[local.Id] != scopeId)
				return false;

			if (local.IsHeapAllocated)
				return true;

			if (!IsOwned(local.Type))
				return false;

			if (local.IsParameter && local.Type.Equals(TypeSymbol.String.Identity))
				return false;

			return true;
		}

		// <summary>
		// Checks whether an instruction falls outside the admitted private
		// release query set after applying detached-value exceptions.
		// </summary>
		bool IsRejectedPrivateQueryInstruction(MirInstruction instruction)
		{
			if (instruction is (MirStorageBegin or MirHeapReserve or MirHeapInitializeField or MirHeapPublish or MirHeapInitializeElements
				or MirAllocationSucceeded or MirAllocationErrorCode
				or MirLocalAddress or MirGlobalAddress or MirFieldAddress or MirIndexAddress or MirDereferenceAddress or MirBorrow or MirQualifyReference
				or MirSliceLength or MirSliceAddress
				or MirDeferRegister or MirDeferCaptureAddress or MirCleanupValue or MirFinallyActivate
				or MirStageMove or MirTakeDeferOwner
				or MirRead or MirInitialize or MirRebindReference or MirStore or MirBlockParameter
				or MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant or MirEnumConstant
				or MirScalarUnary or MirScalarBinary or MirIntegerConvert or MirFloatingConvert
				or MirStructValue or MirArrayValue or MirTaggedValue or MirResultValue or MirFormDefault or MirInvoke or MirIteratorInvoke or MirEnumTest
				// Formation and invocation are still checked by VerifyBlock
				// and the activation verifier's retention/effect contracts.
				or MirFunctionDelegate or MirLambda or MirBoundMethodDelegate or MirDelegateInvoke))
			{
				return false;
			}

			// These operations can form only detached values in this
			// query. Their scalar/enum conversion and guard contracts
			// are still independently checked by VerifyBlock.
			if (instruction is (MirDefaultConstant or MirEnumUnary or MirEnumBinary)
				&& instruction is MirValueInstruction value
				&& HirCopyableCallValue.SupportsDetachedStorage(value.Type, body.StorageShapes))
			{
				return false;
			}

			if (instruction is MirResultPayload payload
				&& (ScalarPrimitiveFacts.IsScalar(payload.Type)
					|| body.StorageShapes.GetValueOrDefault(payload.Type) is HirEnumShape))
			{
				return false;
			}

			if ((privateRelease || inferredTransfers is not null) && IsPrivateTaggedObservation(instruction))
				return false;

			if (inferredTransfers is not null
				&& instruction is MirConstruct construct
				&& body.Blocks[construct.Destination.Block.Ordinal].Instructions[construct.Destination.Ordinal] is MirHeapReserve { Kind: HirHeapKind.Object })
			{
				return false;
			}

			return true;
		}

		// <summary>
		// Checks whether a return terminator is rejected by the private release
		// query selection rules.
		// </summary>
		bool IsRejectedPrivateQueryReturn(MirReturn returned)
		{
			if (!body.PrivateBackingRelease && !returned.HasExactBackingSelection)
				return true;

			if (!returned.TransferredBackings.IsEmpty)
				return true;

			return returned.Value is null;
		}

		// <summary>
		// Checks one candidate set of private release owners and stores its
		// obligations and receipts.
		// </summary>
		bool VerifyCandidates(ImmutableHashSet<HirLocalId> candidates, bool useConfinement)
		{
			var receipts = backingDispositions is null ? null : new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
			if (!MirCleanupActivationVerifier.TryAnalyze(body, scopes, out var obligations, elaborated, flow, effects, inferredTransfers,
				candidates, useConfinement ? confinedLoans : null, receipts))
			{
				return false;
			}

			if (receipts is not null && !MirBackingReceipts.MatchesPrivate(body, obligations, receipts))
				return false;

			checkedCleanup = obligations;
			checkedDispositions = receipts;

			return true;
		}

		// <summary>
		// By-value tagged observations may participate in the partial
		// release proof. The ordinary block verifier still checks the
		// exact variant, payload type and matched predecessor. A reference
		// to tagged storage does not establish the same transport.
		// </summary>
		bool IsPrivateTaggedObservation(MirInstruction instruction)
		{
			var subject = instruction switch
			{
				MirVariantTest test => (MirValueId?)test.Operand,
				MirPatternPayload pattern => pattern.Subject,
				MirOptionPayload payload => payload.Option,
				MirResultPayload payload => payload.Result,
				MirValueField field => field.Receiver,
				_ => null
			};
			if (subject is not { } value)
				return false;

			if (value.Block.Ordinal < 0 || value.Block.Ordinal >= body.Blocks.Length)
				return false;

			if (value.Ordinal < 0 || value.Ordinal >= body.Blocks[value.Block.Ordinal].Instructions.Length)
				return false;

			if (body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal] is not MirValueInstruction operand)
				return false;

			if (instruction is MirValueField)
			{
				if (operand is not MirOptionPayload)
					return false;

				if (IsOwned(operand.Type))
					return false;

				return body.StorageShapes.GetValueOrDefault(operand.Type) is HirStructShape;
			}

			if (body.StorageShapes.GetValueOrDefault(operand.Type) is not (HirOptionShape or HirUnionShape or HirResultShape))
				return false;

			if (!MirTypeContracts.SupportsValue(operand.Type, body.StorageShapes))
				return false;

			return !IsOwned(operand.Type);
		}

		// <summary>
		// Checks the synthetic forwarding thunk body against its target callable and arguments.
		// </summary>
		bool VerifyForwardingBody()
		{
			if (body.ForwardingThunk is not { } thunk)
				return true;

			var offset = thunk.ContextReceiver.HasValue ? 1 : 0;
			if (body.Blocks.Length != 1)
				return false;

			if (!body.Signature.Callable.IsNominalDeclaration)
				return false;

			if (body.Signature.Callable.Equals(thunk.Target.Callable))
				return false;

			if (thunk.Target.Callable.IsDependent)
				return false;

			if (thunk.DelegateType.IsDependent)
				return false;

			if (!ReferenceEquals(body.Signature.Callable.Universe, thunk.Target.Callable.Universe))
				return false;

			if (!body.Signature.ReturnType.Equals(thunk.Target.ReturnType))
				return false;

			if (thunk.Target.Parameters.Length != body.Signature.Parameters.Length + offset)
				return false;

			if (!body.Signature.Parameters.SequenceEqual(thunk.Target.Parameters.Skip(offset)))
				return false;

			var entry = body.Blocks[body.Entry.Ordinal];
			var invokes = entry.Instructions
				.OfType<MirInvoke>()
				.ToArray();
			if (invokes.Length != 1)
				return false;

			if (entry.Terminator is not MirReturn returned)
				return false;

			var call = invokes[0];
			if (!call.Selection.Signature.Callable.Equals(thunk.Target.Callable))
				return false;

			if (!call.Type.Equals(thunk.Target.ReturnType))
				return false;

			if (call.Selection.ReceiverParameterCount != offset)
				return false;

			if (call.Arguments.Length != body.Signature.Parameters.Length)
				return false;

			if (entry.Instructions.Length != body.Signature.Parameters.Length * 2 + 1 + offset * 3)
				return false;

			var identity = new MirValueId(entry.Id, entry.Instructions.IndexOf(call));
			if (call.Type.Equals(TypeSymbol.Void.Identity))
			{
				if (returned.Value is not null)
					return false;
			}
			else if (returned.Value != identity)
			{
				return false;
			}

			for (var index = 0; index < call.Arguments.Length; index++)
			{
				if (!ReadsSlot(call.Arguments[index], body.Locals[index].Id))
					return false;
			}

			if (thunk.ContextReceiver is { } receiver)
			{
				if (call.Receiver is not { } place)
					return false;

				if (entry.Instructions[place.Ordinal] is not MirDereferenceAddress dereference)
					return false;

				if (!ReadsSlot(dereference.Reference, receiver))
					return false;

				return call.Selection.Receiver?.ParameterType.Equals(thunk.Target.Parameters[0].Type) == true;
			}

			return call.Receiver is null;

			// <summary>
			// Checks that a value reads a direct local slot through a local address.
			// </summary>
			bool ReadsSlot(MirValueId value, HirLocalId slot)
			{
				if (value.Block != entry.Id)
					return false;

				if (entry.Instructions[value.Ordinal] is not MirRead read)
					return false;

				if (read.Place.Block != entry.Id)
					return false;

				if (entry.Instructions[read.Place.Ordinal] is not MirLocalAddress address)
					return false;

				return address.Local == slot;
			}
		}

		// <summary>
		// Checks foreign and non-foreign global linkage declarations against the graph.
		// </summary>
		bool ValidGlobalLinkage(HirGlobalStorage global)
		{
			if (!global.IsForeign)
				return global.ForeignLinkage is null;

			if (!MirTypeContracts.IsNativeObject(global.Type, body.StorageShapes))
				return false;

			if (global.ForeignLinkage is not { } linkage)
				return false;

			if (string.IsNullOrWhiteSpace(linkage.Library) || string.IsNullOrWhiteSpace(linkage.Symbol))
				return false;

			if (linkage.CallingConvention is not ("C" or "system"))
				return false;

			return linkage.IsByteBoolean == global.Type.Equals(TypeSymbol.Bool.Identity);
		}

		// <summary>
		// Checks whether a type is owned under the graph storage shapes.
		// </summary>
		bool IsOwned(TypeIdentity type)
		{
			return MirTypeContracts.IsOwned(type, body.StorageShapes);
		}

		// <summary>
		// Checks that an origin belongs to the same source file as the root scope.
		// </summary>
		bool OriginIsValid(HirOrigin origin)
		{
			return origin is not null && origin.FilePath == root.Origin.FilePath;
		}

		// <summary>
		// Checks that a block identity belongs to the current graph revision.
		// </summary>
		bool IsBlock(MirBlockId id)
		{
			return ReferenceEquals(id.Revision, body.Revision) && id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
		}

		// <summary>
		// Returns the local declared at the given identity, or null when out of range.
		// </summary>
		HirLocal? GetLocal(HirLocalId id)
		{
			return ReferenceEquals(id.Revision, body.SourceRevision) && id.Ordinal >= 0 && id.Ordinal < body.Locals.Length
				? body.Locals[id.Ordinal] : null;
		}

		// <summary>
		// Checks one block instruction list, terminator, edge arguments and deferred state rules.
		// </summary>
		bool VerifyBlock(MirBlock block)
		{
			var scopePath = MirScopeTransitions.ExitPath(scopes, block.Scope);
			var allowsUnsafe = body.AllowsUnsafe || scopePath.Any(id => scopes[id].IsUnsafe);
			for (var index = 0; index < block.Instructions.Length; index++)
			{
				var instruction = block.Instructions[index];
				if (instruction is null || !OriginIsValid(instruction.Origin))
					return false;

				switch (instruction)
				{
					case MirStorageBegin begin when GetLocal(begin.Local) is { } storage
						&& (body.StorageShapes.GetValueOrDefault(storage.Type) is not HirRawPointerShape || allowsUnsafe):
						break;

					case MirFinallyActivate:
						break;

					case MirDeferRegister registration when VerifyDeferRegistration(registration, index):
						break;

					case MirTakeDeferOwner take when VerifyDeferOwnerTake(take, index):
						break;

					case MirCleanupValue staged when cleanup!.IsContinuationValue(block.Id, index, staged):
						break;

					case MirInitialize initialize when LocalAvailable(initialize.Local, index)
						&& GetLocal(initialize.Local) is { IsParameter: false, IsHeapAllocated: false } local && Value(initialize.Value, index) is { } initial
						&& initial.Type.Equals(local.Type):
						break;

					case MirLocalAddress address when GetLocal(address.Local) is { } addressed && LocalAvailable(address.Local, index)
						&& HeapAvailable(address.Local, index) && addressed.Type.Equals(address.Type) && addressed.IsMutable == address.IsWritable:
						break;

					case MirDeferCaptureAddress address when ValidCaptureAddress(address):
						break;

					case MirGlobalAddress address when ValidGlobal(address):
						break;

					case MirConstructionAddress destination when SupportsConstruction(destination.Type):
						break;

					case MirConstruct construct when VerifyConstruct(construct, index):
						break;

					case MirDereferenceAddress dereference when Value(dereference.Reference, index) is { } reference
						&& body.StorageShapes.GetValueOrDefault(reference.Type) is HirReferenceShape referenceShape
						&& referenceShape.Referent.Equals(dereference.Type) && referenceShape.IsMutable == dereference.IsWritable
						&& reference.Origin == dereference.Origin:
						break;

					case MirBorrow borrow when VerifyBorrow(borrow, index):
						break;

					case MirQualifyReference qualification when Value(qualification.Operand, index) is { } qualified
						&& qualified.Type.Equals(qualification.SourceType) && qualified.Origin == qualification.Origin
						&& body.StorageShapes.GetValueOrDefault(qualification.SourceType) is HirReferenceShape { IsMutable: true } from
						&& body.StorageShapes.GetValueOrDefault(qualification.Type) is HirReferenceShape { IsMutable: false } to
						&& from.Referent.Equals(to.Referent):
						break;

					case MirRebindReference rebind when Place(rebind.Slot, index) is { } rebindSlot
						&& ValidReferenceRebind(rebindSlot)
						&& Value(rebind.Value, index) is { } rebound && rebound.Type.Equals(rebindSlot.Type):
						break;

					case MirFieldAddress field when VerifyField(field, index):
						break;

					case MirHeapReserve reserve when VerifyHeapReserve(reserve, index):
						break;

					case MirHeapInitializeField field when VerifyHeapField(field, index):
						break;

					case MirHeapPublish publish when VerifyHeapPublish(publish, index):
						break;

					case MirAllocationSucceeded succeeded when Allocation(succeeded.Allocation, index) is { } succeededReserve
						&& succeeded.Type.Equals(TypeSymbol.Bool.Identity) && succeeded.Origin == succeededReserve.Origin:
						break;

					case MirAllocationErrorCode error when Allocation(error.Allocation, index) is { } failedReserve
						&& error.Type.Equals(TypeSymbol.Int.Identity) && error.Origin == failedReserve.Origin:
						break;

					case MirHeapInitializeElements elements when Allocation(elements.Allocation, index) is { Kind: HirHeapKind.Array } arrayReserve
						&& elements.ElementType.Equals(arrayReserve.AllocatedType)
						&& elements.Origin == arrayReserve.Origin
						&& HirDefaultRecipe.FormsWithoutActiveResources(elements.ElementType, body.StorageShapes):
						break;

					case MirSliceView view when Place(view.Array, index) is { } backing
						&& body.StorageShapes.GetValueOrDefault(backing.Type) is HirArrayShape backingShape
						&& body.StorageShapes.GetValueOrDefault(view.Type) is HirSliceShape sliceShape
						&& backingShape.Extent == view.Extent && backingShape.Element.Equals(sliceShape.Element)
						&& backing.Origin == view.Origin:
						break;

					case MirSliceLength length when Value(length.Slice, index) is { } slice
						&& body.StorageShapes.GetValueOrDefault(slice.Type) is HirSliceShape:
						break;

					case MirSliceAddress sliceAddress when VerifySliceAddress(sliceAddress, index):
						break;

					case MirPayloadAddress payloadAddress when Place(payloadAddress.Receiver, index) is { } container
						&& body.StorageShapes.GetValueOrDefault(container.Type) is not HirOptionShape { IsNpo: true }
						&& MirTypeContracts.VariantPayload(container.Type, payloadAddress.VariantOrdinal, body.StorageShapes) is { } payloadType
						&& !payloadType.Equals(TypeSymbol.Void.Identity) && payloadAddress.Type.Equals(payloadType)
						&& payloadAddress.IsWritable == ProjectionWritable(container):
						break;

					case MirIndexAddress projection when VerifyIndex(projection, index):
						break;

					case MirStageMove move when VerifyMove(move, index):
						break;

					case MirIsLive query when Place(query.Array, index) is MirLocalAddress arrayAddress
						&& GetLocal(arrayAddress.Local) is { } queriedArray && (queriedArray.IsParameter || queriedArray.IsMutable)
						&& body.StorageShapes.GetValueOrDefault(arrayAddress.Type) is HirArrayShape arrayShape
						&& IsOwned(arrayShape.Element) && query.Extent == arrayShape.Extent
						&& Value(query.Index, index) is { } subscript && ScalarPrimitiveFacts.IsInteger(subscript.Type)
						&& query.Type.Equals(TypeSymbol.Bool.Identity):
						break;

					case MirStructValue structure when VerifyStruct(structure, index):
						break;

					case MirArrayValue array when VerifyArray(array, index):
						break;

					case MirTaggedValue tagged when VerifyTagged(tagged, index):
						break;

					case MirDiscardOwner discard when Value(discard.Value, index) is { } discarded && IsOwned(discarded.Type):
						break;

					case MirBeginReplacement begin when VerifyReplacement(begin, index):
						index += 3;
						break;

					case MirBeginConstructorReplacement begin when VerifyConstructorReplacement(begin, index):
						index += 3;
						break;

					case MirRead read when Place(read.Place, index) is { } readPlace && readPlace.Type.Equals(read.Type)
						&& (!IsOwned(read.Type) || read.Type.Equals(TypeSymbol.String.Identity) || read.BorrowOnly):
						break;

					case MirStore store when Place(store.Place, index) is { IsWritable: true } target
						&& Value(store.Value, index) is { } stored && target.Type.Equals(stored.Type)
						&& (!IsOwned(stored.Type) || IsConstructorTaggedStore(target, stored))
						&& body.StorageShapes.GetValueOrDefault(stored.Type) is not HirReferenceShape:
						break;

					case MirOwnedExternalStore externalStore when Place(externalStore.Place, index) is { IsWritable: true } externalTarget
						&& Value(externalStore.Value, index) is { } externalStored && externalTarget.Type.Equals(externalStored.Type)
						&& IsOwned(externalStored.Type)
						&& body.StorageShapes.GetValueOrDefault(externalStored.Type) is not HirReferenceShape:
						break;

					case MirTypeDescriptor descriptor when !descriptor.Subject.IsDependent && !string.IsNullOrWhiteSpace(descriptor.Name)
						&& descriptor.NameId == TypeofConstant.ComputeId(descriptor.Name)
						&& body.StorageShapes.GetValueOrDefault(descriptor.Type) is HirStructShape { Destructor: null } descriptorShape
						&& descriptorShape.Fields.Length == 2 && descriptorShape.Fields[0].Name == "id"
						&& descriptorShape.Fields[0].Type.Equals(TypeSymbol.UInt.Identity) && descriptorShape.Fields[1].Name == "name"
						&& descriptorShape.Fields[1].Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirEnumUnary enumUnary when VerifyEnumUnary(enumUnary, index):
						break;

					case MirEnumBinary enumBinary when VerifyEnumBinary(enumBinary, index):
						break;

					case MirIntrinsic intrinsic when VerifyIntrinsic(intrinsic, index):
						break;

					case MirFormatSink sink when VerifyFormatSink(sink, index):
						break;

					case MirFormatText text when text.Text is not null && Sink(text.Sink, index) is not null:
						break;

					case MirFormatPart part when Sink(part.Sink, index) is not null && Value(part.Value, index) is { } formatted
						&& formatted.Type.Equals(part.Selection.Type) && VerifyFormatPart(part.Selection):
						break;

					case MirFormatStringFinish finish when finish.Type.Equals(TypeSymbol.String.Identity)
						&& Sink(finish.Sink, index) is { Context: FormattingContextKind.StringInterpolation }:
						break;

					case MirStringConstant literal when literal.Type.Equals(TypeSymbol.String.Identity) && literal.Value is not null:
						break;

					case MirStringView view when VerifyStringView(view, index):
						break;

					case MirStringComparison comparison when comparison.Operator is "==" or "!="
						&& Value(comparison.Left, index) is { } leftText && leftText.Type.Equals(TypeSymbol.String.Identity)
						&& Value(comparison.Right, index) is { } rightText && rightText.Type.Equals(TypeSymbol.String.Identity)
						&& Before(comparison.Left, comparison.Right):
						break;

					case MirStringConcatenation concatenation when Value(concatenation.Left, index) is { } leftText
						&& leftText.Type.Equals(TypeSymbol.String.Identity)
						&& Value(concatenation.Right, index) is { } rightText
						&& rightText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringLength length when Value(length.Value, index) is { } lengthText
						&& lengthText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringClone clone when Value(clone.Value, index) is { } clonedText
						&& clonedText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringAsCString cString when allowsUnsafe && Value(cString.Value, index) is { } cStringText
						&& cStringText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringAsUtf8Pointer utf8Pointer when allowsUnsafe && Value(utf8Pointer.Value, index) is { } utf8Text
						&& utf8Text.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringTryAsCString tryAsCString when allowsUnsafe && Value(tryAsCString.Value, index) is { } tryText
						&& tryText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringByteView byteView when Value(byteView.Value, index) is { } viewedText
						&& viewedText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringScalarAt scalarAt when Value(scalarAt.Value, index) is { } scalarText
						&& scalarText.Type.Equals(TypeSymbol.String.Identity)
						&& Value(scalarAt.Index, index) is { } scalarSubscript
						&& scalarSubscript.Type.Equals(TypeSymbol.Int.Identity)
						&& Before(scalarAt.Value, scalarAt.Index):
						break;

					case MirStringByteLength byteLength when Value(byteLength.Value, index) is { } byteLengthText
						&& byteLengthText.Type.Equals(TypeSymbol.String.Identity):
						break;

					case MirStringScalarAtOffset scalarAtOffset when Value(scalarAtOffset.Value, index) is { } offsetText
						&& offsetText.Type.Equals(TypeSymbol.String.Identity)
						&& Value(scalarAtOffset.Offset, index) is { } scalarOffset
						&& scalarOffset.Type.Equals(TypeSymbol.Int.Identity)
						&& Before(scalarAtOffset.Value, scalarAtOffset.Offset):
						break;

					case MirStringScalarWidthAt scalarWidth when Value(scalarWidth.Value, index) is { } widthText
						&& widthText.Type.Equals(TypeSymbol.String.Identity)
						&& Value(scalarWidth.Offset, index) is { } widthOffset
						&& widthOffset.Type.Equals(TypeSymbol.Int.Identity)
						&& Before(scalarWidth.Value, scalarWidth.Offset):
						break;

					case MirRawNull rawNull when body.StorageShapes.GetValueOrDefault(rawNull.Type) is HirDelegateShape { NativeAbi: not null }
						|| allowsUnsafe && body.StorageShapes.GetValueOrDefault(rawNull.Type) is HirRawPointerShape:
						break;

					case MirRawAddress rawAddress when allowsUnsafe && Place(rawAddress.Place, index) is { } rawTarget
						&& body.StorageShapes.GetValueOrDefault(rawAddress.Type) is HirRawPointerShape pointer
						&& pointer.Element.Equals(rawTarget.Type):
						break;

					case MirRawCast cast when VerifyRawCast(cast, index):
						break;

					case MirRawBinary binary when VerifyRawBinary(binary, index):
						break;

					case MirRawDereference rawDereference when allowsUnsafe && RawPointee(rawDereference.Pointer, index, rawDereference.Type):
						break;

					case MirRawIndex rawIndex when allowsUnsafe && RawPointee(rawIndex.Pointer, index, rawIndex.Type)
						&& Value(rawIndex.Index, index) is { } rawSubscript && ScalarPrimitiveFacts.IsInteger(rawSubscript.Type)
						&& Before(rawIndex.Pointer, rawIndex.Index):
						break;

					case MirRawUnionAddress rawField when allowsUnsafe && Place(rawField.Receiver, index) is { } rawReceiver
						&& body.StorageShapes.GetValueOrDefault(rawReceiver.Type) is HirRawUnionShape rawUnion
						&& rawField.FieldOrdinal >= 0 && rawField.FieldOrdinal < rawUnion.Fields.Length
						&& rawField.Type.Equals(rawUnion.Fields[rawField.FieldOrdinal].Type)
						&& rawField.IsWritable == ProjectionWritable(rawReceiver):
						break;

					case MirRawUnionValue rawValue when body.StorageShapes.GetValueOrDefault(rawValue.Type) is HirRawUnionShape rawShape
						&& rawValue.FieldOrdinal >= 0 && rawValue.FieldOrdinal < rawShape.Fields.Length
						&& Value(rawValue.Value, index) is { } rawMember && rawMember.Type.Equals(rawShape.Fields[rawValue.FieldOrdinal].Type):
						break;

					case MirFunctionDelegate function when VerifyThunk(function.Type, function.Target, function.Thunk, function.Origin, false, function.CallableAbi):
						break;

					case MirBoundMethodDelegate method when VerifyBoundMethod(method, index):
						break;

					case MirLambda lambda when VerifyLambda(lambda, index):
						break;

					case MirNativeFunctionAddress address when allowsUnsafe
						&& body.StorageShapes.GetValueOrDefault(address.Type) is HirDelegateShape { NativeAbi: { } abi }
						&& abi.Equals(address.Abi) && !address.Target.Callable.IsDependent
						&& ReferenceEquals(address.Target.Callable.Universe, body.Signature.Callable.Universe)
						&& MirTypeContracts.MatchesDelegateSignature((HirDelegateShape)body.StorageShapes[address.Type], address.Target)
						&& address.CallableAbi is { } descriptor
						&& MirDelegatePlanValidator.IsValidNativeDescriptor(descriptor, address.Target, address.Abi):
						break;

					case MirDelegateInvoke invoke when VerifyDelegateInvoke(invoke, index):
						break;

					case MirNativeInvoke native when VerifyNativeInvoke(native, index):
						break;

					case MirInlineAsm assembly when allowsUnsafe && VerifyAssembly(assembly, index):
						break;

					case MirIntegerConstant literal when IsIntegerConstant(literal):
						break;

					case MirBooleanConstant literal when literal.Type.Equals(TypeSymbol.Bool.Identity):
						break;

					case MirFloatingConstant literal when literal.Type.Equals(TypeSymbol.Double.Identity)
						|| literal.Type.Equals(TypeSymbol.Float.Identity) && literal.Bits <= uint.MaxValue:
						break;

					case MirBlockParameter parameter when MirTypeContracts.SupportsValue(parameter.Type, body.StorageShapes):
						break;

					case MirEnumConstant enumeration when body.StorageShapes.GetValueOrDefault(enumeration.Type) is HirEnumShape shape
						&& MirTypeContracts.SupportsValue(enumeration.Type, body.StorageShapes)
						&& enumeration.VariantOrdinal >= 0 && enumeration.VariantOrdinal < shape.Values.Length:
						break;

					case MirEnumTest test when Value(test.Operand, index) is { } tested
						&& body.StorageShapes.GetValueOrDefault(tested.Type) is HirEnumShape enumeration
						&& test.VariantOrdinal >= 0 && test.VariantOrdinal < enumeration.Values.Length:
						break;

					case MirResultValue result when VerifyResult(result, index):
						break;

					case MirResultPayload payload when VerifyPayload(payload, index):
						break;

					case MirCharacterConstant literal when literal.Type.Equals(TypeSymbol.Char.Identity):
						break;

					case MirDefaultConstant literal when HirVerifier.IsValidDefault(body.NativeIntegerBits, literal.Type, literal.Value, body.StorageShapes):
						break;

					case MirFormDefault formation when formation.Formation is FormationContextKind.General or FormationContextKind.Embedded
						&& MirTypeContracts.SupportsValue(formation.Type, body.StorageShapes)
						&& HirDefaultRecipe.IsSupported(formation.Type, body.StorageShapes):
						break;

					case MirIntegerConvert conversion when Value(conversion.Operand, index) is { } original
						&& original.Type.Equals(conversion.SourceType) && ScalarPrimitiveFacts.IsInteger(conversion.SourceType)
						&& ScalarPrimitiveFacts.IsInteger(conversion.Type) && !conversion.SourceType.Equals(conversion.Type):
						break;

					case MirFloatingConvert conversion when Value(conversion.Operand, index) is { } floating
						&& floating.Type.Equals(conversion.SourceType) && ValidFloatingConversion(conversion):
						break;

					case MirOptionPayload payload when VerifyOptionPayload(payload, index):
						break;

					case MirPatternPayload pattern when VerifyPattern(pattern, index):
						break;

					case MirValueField field when Value(field.Receiver, index) is MirOptionPayload receiverPayload
						&& !IsOwned(receiverPayload.Type)
						&& body.StorageShapes.GetValueOrDefault(receiverPayload.Type) is HirStructShape receiverShape
						&& field.FieldOrdinal >= 0 && field.FieldOrdinal < receiverShape.Fields.Length
						&& field.Type.Equals(receiverShape.Fields[field.FieldOrdinal].Type):
						break;

					case MirOptionalInvoke optionalCall when VerifyOptionalInvoke(optionalCall, index):
						break;

					case MirIteratorInvoke iteration when VerifyIteratorInvoke(iteration, index):
						break;

					case MirVariantTest test when Value(test.Operand, index) is { } testedVariant
						&& MirTypeContracts.PatternOwner(testedVariant.Type, body.StorageShapes) is { } owner
						&& MirTypeContracts.VariantPayload(owner, test.VariantOrdinal, body.StorageShapes) is not null
						&& test.Type.Equals(TypeSymbol.Bool.Identity):
						break;

					case MirScalarUnary unary when VerifyUnary(unary, index):
						break;

					case MirScalarBinary binary when VerifyBinary(binary, index):
						break;

					case MirInvoke call when VerifyCall(call, index):
						break;

					default:
						return false;
				}
			}

			if (block.Terminator is null || !OriginIsValid(block.Terminator.Origin))
				return false;

			switch (block.Terminator)
			{
				case MirGoto jump:
					return VerifyEdge(jump.Edge);

				case MirBranch branch:
					return Value(branch.Condition, block.Instructions.Length) is { } condition
						&& condition.Type.Equals(TypeSymbol.Bool.Identity) && VerifyEdge(branch.WhenTrue) && VerifyEdge(branch.WhenFalse);

				case MirDeferPending pending:
					return pending.Pending.Target != pending.Empty.Target && VerifyEdge(pending.Pending) && VerifyEdge(pending.Empty)
						&& pending.Pending.ExitedScopes.IsEmpty && pending.Pending.EnteredScopes.IsEmpty
						&& pending.Empty.ExitedScopes.IsEmpty && pending.Empty.EnteredScopes.IsEmpty;

				case MirDeferDispatch dispatch:
					return dispatch.Owner == block.Scope && !dispatch.Arms.IsDefaultOrEmpty
						&& dispatch.Arms.All(arm => arm is not null && VerifyEdge(arm.Edge)
							&& arm.Edge.ExitedScopes.IsEmpty && arm.Edge.EnteredScopes.IsEmpty)
						&& dispatch.Arms.Select(arm => arm.Action).Distinct().Count() == dispatch.Arms.Length
						&& dispatch.Arms.Select(arm => arm.Edge.Target).Append(dispatch.Empty.Target).Distinct().Count() == dispatch.Arms.Length + 1
						&& VerifyEdge(dispatch.Empty) && dispatch.Empty.ExitedScopes.IsEmpty && dispatch.Empty.EnteredScopes.IsEmpty;

				case MirResultBranch resultBranch:
					return Value(resultBranch.Result, block.Instructions.Length) is { } tagged
						&& body.StorageShapes.GetValueOrDefault(tagged.Type) is HirResultShape
						&& resultBranch.Ok.Target != resultBranch.Err.Target && VerifyEdge(resultBranch.Ok) && VerifyEdge(resultBranch.Err);

				case MirBoundsBranch bounds:
					return bounds.Extent > 0 && Value(bounds.Index, block.Instructions.Length) is { } captured
						&& ScalarPrimitiveFacts.IsInteger(captured.Type) && VerifyGuard(bounds.Valid, bounds.Invalid, MirTrapKind.Bounds);

				case MirLiveBranch live:
					return Place(live.Place, block.Instructions.Length) is MirIndexAddress selected
						&& IsOwned(selected.Type) && VerifyGuard(live.Live, live.Unavailable, MirTrapKind.UnavailableOwner);

				case MirIndexConflictBranch conflict:
					return VerifyIndexConflicts(conflict.Place, conflict.IsMutable, conflict.ConflictingLoans, block.Instructions.Length)
						&& VerifyGuard(conflict.Disjoint, conflict.Conflict, MirTrapKind.IndexConflict)
						&& body.Blocks[conflict.Disjoint.Target.Ordinal].Instructions.FirstOrDefault() is MirBorrow { CapturesIndex: true } guardedLoan
						&& guardedLoan.Place == conflict.Place && guardedLoan.IsMutable == conflict.IsMutable
						&& guardedLoan.ConflictingLoans.SequenceEqual(conflict.ConflictingLoans);

				case MirIntegerBranch integer:
					return integer.Checks != default && Value(integer.Left, block.Instructions.Length) is { } left
						&& Value(integer.Right, block.Instructions.Length) is { } right
						&& ScalarPrimitiveFacts.IsInteger(left.Type) && left.Type.Equals(right.Type)
						&& VerifyGuard(integer.Valid, integer.Invalid, MirTrapKind.IntegerDomain)
						&& body.Blocks[integer.Valid.Target.Ordinal].Instructions.FirstOrDefault() is MirScalarBinary guardedBinary
						&& guardedBinary.Left == integer.Left && guardedBinary.Right == integer.Right && guardedBinary.EdgeChecks == integer.Checks;

				case MirFloatCastBranch cast:
					return Value(cast.Operand, block.Instructions.Length) is { } floatingSource && ScalarPrimitiveFacts.IsFloating(floatingSource.Type)
						&& ScalarPrimitiveFacts.IsInteger(cast.Target) && VerifyGuard(cast.Valid, cast.Invalid, MirTrapKind.FloatingIntegerRange)
						&& body.Blocks[cast.Valid.Target.Ordinal].Instructions.FirstOrDefault() is MirScalarUnary guardedCast
						&& guardedCast.Operand == cast.Operand && guardedCast.Type.Equals(cast.Target)
						&& guardedCast.Selection.Kind == ScalarUnaryKind.NumericCast;

				case MirSliceBoundsBranch sliceBounds:
					return ValidSliceIndex(sliceBounds.Slice, sliceBounds.Index, sliceBounds.Length, block.Instructions.Length)
						&& VerifyGuard(sliceBounds.Valid, sliceBounds.Invalid, MirTrapKind.Bounds);

				case MirSliceIterationBranch sliceIteration:
					return ValidSliceIndex(sliceIteration.Slice, sliceIteration.Index, sliceIteration.Length, block.Instructions.Length)
						&& VerifyInduction(sliceIteration.Index, sliceIteration.InRange, sliceIteration.Exhausted);

				case MirArrayIterationBranch iteration:
					return VerifyArrayIteration(iteration);

				case MirSwitch dispatch:
					return VerifySwitch(dispatch);

				case MirOptionBranch optional:
					return Value(optional.Option, block.Instructions.Length) is { } option
						&& body.StorageShapes.GetValueOrDefault(option.Type) is HirOptionShape
						&& optional.Some.Target != optional.None.Target && VerifyEdge(optional.Some) && VerifyEdge(optional.None);

				case MirTrap trap:
					var hasOnlyTerminalIntrinsic = block.Instructions.Length == 0
						|| block.Instructions.Length == 1 && block.Instructions[0] is MirIntrinsic { Selection.Intrinsic: { } operation }
							&& MirIntrinsicContract.IsNonReturning(operation.Operation);
					return hasOnlyTerminalIntrinsic && flow!.Predecessors(block.Id) is { Count: 1 } sources
						&& (body.Blocks[sources[0].Ordinal].Terminator switch
						{
							MirBoundsBranch guard => trap.Kind == MirTrapKind.Bounds && guard.Invalid.Target == block.Id,
							MirSliceBoundsBranch guard => trap.Kind == MirTrapKind.Bounds && guard.Invalid.Target == block.Id,
							MirLiveBranch guard => trap.Kind == MirTrapKind.UnavailableOwner && guard.Unavailable.Target == block.Id,
							MirIndexConflictBranch guard => trap.Kind == MirTrapKind.IndexConflict && guard.Conflict.Target == block.Id,
							MirIntegerBranch guard => trap.Kind == MirTrapKind.IntegerDomain && guard.Invalid.Target == block.Id,
							MirFloatCastBranch guard => trap.Kind == MirTrapKind.FloatingIntegerRange && guard.Invalid.Target == block.Id,
							MirSwitch dispatch => trap.Kind == MirTrapKind.UnmatchedEnum && dispatch.TrapUnmatched && dispatch.Otherwise.Target == block.Id,
							MirBranch branch when trap.Kind == MirTrapKind.AllocationFailure => branch.WhenFalse.Target == block.Id
								&& IsAllocationSuccessCondition(branch.Condition),
							_ => false
						});

				case MirEnterCleanup enter:
					return (enter.Staged is not { } staged || Value(staged, block.Instructions.Length) is not null)
						&& VerifyEdge(enter.Entry);

				case MirResumeCleanup resume:
					return !resume.Routes.IsDefault && resume.Routes.All(route => VerifyEdge(route.Continuation));

				case MirReturn returned:
					return !returned.ExitedScopes.IsDefault && returned.ExitedScopes.SequenceEqual(scopePath)
						&& !returned.TransferredBackings.IsDefault
						&& returned.TransferredBackings.Distinct().Count() == returned.TransferredBackings.Length
						&& (returned.Value is { } result
							? Value(result, block.Instructions.Length) is { } value && value.Type.Equals(body.Signature.ReturnType)
								&& (body.StorageShapes.GetValueOrDefault(value.Type) is not HirOptionShape { IsNpo: true }
									|| value is MirTaggedValue or MirFormDefault or MirBlockParameter or MirCleanupValue || IsLocalDescriptorRead(value))
								&& returned.TransferredBackings.All(backing => VerifyBackingReturn(backing, value))
							: !returned.HasExactBackingSelection && returned.TransferredBackings.IsEmpty && body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity));

				default:
					return false;
			}

			// A descriptor read does not transfer its own lexical storage.
			// Activation analysis still checks the evaluated contents against
			// the exact backing set, independently of this structural gate.
			bool IsLocalDescriptorRead(MirValueInstruction value)
			{
				return body.StorageShapes.GetValueOrDefault(value.Type) is HirStructShape or HirOptionShape or HirResultShape or HirUnionShape
					&& value is MirRead read && Place(read.Place, block.Instructions.Length) is MirLocalAddress slot
					&& GetLocal(slot.Local) is { IsParameter: false, IsHeapAllocated: false }
					&& slot.Type.Equals(value.Type) && !IsOwned(slot.Type);
			}

			// <summary>
			// Checks that a returned backing points to an active owned heap reservation.
			// </summary>
			bool VerifyBackingReturn(MirPlaceId selected, MirValueInstruction resultValue)
			{
				var use = block.Instructions.Length;
				if (Allocation(selected, use) is not { Kind: HirHeapKind.Object } reservation
					|| !scopePath.Any(scope => scopes[scope].OwnedCleanup.Contains(reservation.Local)) || IsOwned(reservation.Type))
				{
					return false;
				}

				// Cleanup continuations preserve the already evaluated return
				// operand. Dynamic drains also carry it through typed block
				// parameters. The routing and activation verifiers check the
				// actual invocation, type and restored exact origin set.
				if (resultValue is MirCleanupValue || resultValue is MirBlockParameter
					&& body.StorageShapes.GetValueOrDefault(resultValue.Type) is HirReferenceShape)
				{
					return !IsOwned(resultValue.Type);
				}

				// Composite formation is checked by the typed operands and
				// the complete evaluated origin set in activation analysis.
				if (resultValue is MirStructValue or MirTaggedValue or MirResultValue || IsLocalDescriptorRead(resultValue)
					|| resultValue is MirBlockParameter && body.StorageShapes.GetValueOrDefault(resultValue.Type) is HirStructShape or HirOptionShape or HirResultShape or HirUnionShape)
				{
					return !IsOwned(resultValue.Type);
				}

				if (resultValue is MirRead descriptorRead && !IsOwned(resultValue.Type)
					&& Place(descriptorRead.Place, use) is MirLocalAddress descriptorSlot
					&& descriptorSlot.Local == reservation.Local && descriptorSlot.Type.Equals(resultValue.Type))
				{
					return true;
				}

				if (body.StorageShapes.GetValueOrDefault(resultValue.Type) is not HirReferenceShape reference)
					return false;

				// The referent may be a field of the allocation. Resolve
				// its logical root; the activation verifier independently
				// requires the exact complete origin for descriptor reads.
				return resultValue switch
				{
					MirBorrow borrow => Place(borrow.Place, use) is { } referent && reference.Referent.Equals(referent.Type)
						&& MirDirectPlace.Resolve(body, borrow.Place) is { } direct
						&& direct.Local == reservation.Local && direct.RootType.Equals(reservation.Type)
						&& direct.Projections.All(projection => projection.Kind == MirProjectionKind.Field),
					MirRead read => Place(read.Place, use) is MirLocalAddress slot
						&& GetLocal(slot.Local) is { IsParameter: false, IsHeapAllocated: false }
						&& slot.Type.Equals(resultValue.Type),
					_ => false
				};
			}

			// <summary>
			// Checks matched guard edges and the trap reached by the invalid edge.
			// </summary>
			bool VerifyGuard(MirEdge valid, MirEdge invalid, MirTrapKind kind)
			{
				return valid.Target != invalid.Target && VerifyEdge(valid) && VerifyEdge(invalid)
					&& valid.ExitedScopes.IsEmpty && valid.EnteredScopes.IsEmpty
					&& invalid.ExitedScopes.IsEmpty && invalid.EnteredScopes.IsEmpty
					&& body.Blocks[invalid.Target.Ordinal].Terminator is MirTrap trap && trap.Kind == kind;
			}

			// <summary>
			// Checks an edge scope transitions, cleanup boundary and block parameter arguments.
			// </summary>
			bool VerifyEdge(MirEdge edge)
			{
				if (!IsBlock(edge.Target) || edge.ExitedScopes.IsDefault || edge.EnteredScopes.IsDefault || edge.Arguments.IsDefault)
					return false;

				var expected = MirScopeTransitions.Between(scopes, block.Scope, body.Blocks[edge.Target.Ordinal].Scope, edge.Target);
				if (!edge.ExitedScopes.SequenceEqual(expected.ExitedScopes) || !edge.EnteredScopes.SequenceEqual(expected.EnteredScopes))
					return false;

				// Source-error metadata cannot disguise an ordinary jump or
				// a different intermediate cleanup boundary.
				if (block.Terminator is MirGoto { SourceError: { } error } errorJump
					&& (!ReferenceEquals(error.Revision, body.SourceRevision) || error.Ordinal < 0
						|| errorJump.SourceJump is not null || edge.CompletedScope is not null
						|| edge.CleanupBoundary is not null || edge.ExitedScopes.IsEmpty || edge.Arguments.Length != 1))
				{
					return false;
				}

				if (edge.CompletedScope is { } completed && (completed != block.Scope || edge.ExitedScopes.Length != 1
					|| edge.ExitedScopes[0] != completed || !scopes[completed].OwnedCleanup.Any(local => body.Locals[local.Ordinal].IsHeapAllocated)
					|| !(block.Terminator is MirGoto { SourceJump: null } or MirBranch
						|| block.Terminator is MirResumeCleanup resume && resume.Action == completed)))
				{
					return false;
				}

				if (edge.CleanupBoundary is { } boundary && (!ReferenceEquals(boundary.Transfer.Revision, body.SourceRevision)
					|| boundary.Transfer.Ordinal < 0 || boundary.Ordinal < 0 || edge.CompletedScope is not null
					|| block.Terminator is not (MirGoto { SourceJump: null } or MirEnterCleanup)))
				{
					return false;
				}

				var parameters = body.Blocks[edge.Target.Ordinal].Instructions.TakeWhile(instruction => instruction is MirBlockParameter)
					.Cast<MirBlockParameter>().ToArray();
				if (edge.Arguments.Length != parameters.Length)
					return false;

				for (var index = 0; index < parameters.Length; index++)
				{
					if (Value(edge.Arguments[index], block.Instructions.Length) is not { } argument
						|| !argument.Type.Equals(parameters[index].Type))
					{
						return false;
					}
				}

				return true;
			}

			// <summary>
			// Checks that a definition dominates or precedes a use inside the block.
			// </summary>
			bool Available(MirBlockId definition, int ordinal, int use)
			{
				return IsBlock(definition) && ordinal >= 0 && ordinal < body.Blocks[definition.Ordinal].Instructions.Length
					&& (definition == block.Id ? ordinal < use : flow!.Dominates(definition, block.Id));
			}

			// <summary>
			// Each transported capture must carry the evaluated scalar value
			// or staged owner from its initialized registration-local storage,
			// in the bound capture order.
			// </summary>
			bool VerifyDeferRegistration(MirDeferRegister registration, int use)
			{
				if (registration.Captures.IsDefault || registration.Snapshots.IsDefault
					|| !registration.Captures.All(capture => GetLocal(capture) is { IsParameter: false, IsMutable: false }
						&& LocalAvailable(capture, use)))
				{
					return false;
				}

				var stacked = body.CleanupActions.Single(action => action.Scope == registration.Action).IsStacked;
				var expected = registration.Captures.Where(capture => ScalarPrimitiveFacts.IsScalar(GetLocal(capture)!.Type)
					|| stacked && IsOwned(GetLocal(capture)!.Type));
				if (!registration.Snapshots.Select(snapshot => snapshot.Local).SequenceEqual(expected))
					return false;

				foreach (var snapshot in registration.Snapshots)
				{
					var value = Value(snapshot.Value, use);
					if (snapshot.Value.Block != block.Id || value is null || value.Origin != registration.Origin
						|| !initializationSites.TryGetValue(snapshot.Local, out var initialized)
						|| !Available(initialized.Block, initialized.Ordinal, snapshot.Value.Ordinal))
					{
						return false;
					}

					MirPlaceId source;
					if (snapshot.Destination is { } destination)
					{
						if (!stacked || value is not MirStageMove { RuntimeSelected: false } move
							|| GetLocal(destination) is not { IsMutable: false, IsParameter: false, IsHeapAllocated: false } local
							|| !local.Type.Equals(value.Type) || declarations[destination] != registration.Action
							|| !HirDeferOwnerCapture.SupportsTransport(value.Type, body.StorageShapes)
							|| snapshot.FieldStateCount != HirDeferOwnerCapture.GetFieldStateCount(value.Type, body.StorageShapes))
						{
							return false;
						}

						source = move.Source;
					}
					else
					{
						if (value is not MirRead read || !ScalarPrimitiveFacts.IsScalar(value.Type) || snapshot.FieldStateCount != 0)
							return false;

						source = read.Place;
					}

					if (Place(source, snapshot.Value.Ordinal) is not MirLocalAddress { IsWritable: false } address
						|| address.Local != snapshot.Local || !address.Type.Equals(value.Type))
					{
						return false;
					}
				}

				return true;
			}

			// <summary>
			// Checks a deferred owner take against its local, field state and cleanup routing.
			// </summary>
			bool VerifyDeferOwnerTake(MirTakeDeferOwner take, int use)
			{
				return GetLocal(take.Source) is { IsParameter: false, IsMutable: false, IsHeapAllocated: false } local
					&& local.Type.Equals(take.Type) && HirDeferOwnerCapture.SupportsTransport(take.Type, body.StorageShapes)
					&& take.FieldStateCount == HirDeferOwnerCapture.GetFieldStateCount(take.Type, body.StorageShapes)
					&& cleanup!.AllowsOwnerTake(block.Id, use, take, body);
			}

			// <summary>
			// Checks whether a value is produced by an allocation-success instruction.
			// </summary>
			bool IsAllocationSuccessCondition(MirValueId condition)
			{
				if (condition.Block.Ordinal < 0 || condition.Block.Ordinal >= body.Blocks.Length)
					return false;

				var block = body.Blocks[condition.Block.Ordinal];
				return condition.Ordinal >= 0 && condition.Ordinal < block.Instructions.Length
					&& block.Instructions[condition.Ordinal] is MirAllocationSucceeded;
			}

			// <summary>
			// Checks a deferred capture address against its local and cleanup routing.
			// </summary>
			bool ValidCaptureAddress(MirDeferCaptureAddress address)
			{
				return GetLocal(address.Local) is { IsMutable: false, IsParameter: false } local
					&& local.Type.Equals(address.Type) && ScalarPrimitiveFacts.IsScalar(address.Type)
					&& cleanup!.AllowsSnapshot(scopePath, address.Action, address.Local);
			}

			// <summary>
			// Checks that a local is declared and available at a use with allowed cleanup.
			// </summary>
			bool LocalAvailable(HirLocalId id, int use)
			{
				return GetLocal(id) is { } local && scopePath.Contains(declarations[id])
					&& cleanup!.AllowsLocal(scopePath, declarations[id], id)
					&& (local.IsParameter || declarationSites.TryGetValue(id, out var site)
						&& StorageAvailable(id, site.Block, site.Ordinal, use));
			}

			// <summary>
			// Detached cleanup bodies have no executable predecessor. Outer
			// storage must dominate their activation rather than their body;
			// inner storage and ordinary uses still require CFG dominance.
			// </summary>
			bool StorageAvailable(HirLocalId local, MirBlockId definition, int ordinal, int use)
			{
				if (Available(definition, ordinal, use))
					return true;

				return !flow!.IsReachable(block.Id) && cleanup!.TryGetDetachedActivation(scopePath, declarations[local], out var activation)
					&& (definition == activation.Block ? ordinal < activation.Ordinal : flow.Dominates(definition, activation.Block));
			}

			// <summary>
			// Returns a supported value instruction when it is available at a use, or null.
			// </summary>
			MirValueInstruction? Value(MirValueId id, int use)
			{
				return Available(id.Block, id.Ordinal, use)
					&& body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is MirValueInstruction value
					&& MirTypeContracts.SupportsValue(value.Type, body.StorageShapes) ? value : null;
			}

			// <summary>
			// Returns an admitted place instruction when it is available at a use, or null.
			// </summary>
			MirPlaceInstruction? Place(MirPlaceId id, int use)
			{
				if (!Available(id.Block, id.Ordinal, use))
					return null;

				return body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] switch
				{
					MirLocalAddress address when LocalAvailable(address.Local, use) && HeapAvailable(address.Local, use) => address,
					MirDeferCaptureAddress address when ValidCaptureAddress(address) => address,
					MirConstructionAddress address when SupportsConstruction(address.Type) => address,
					MirGlobalAddress address when ValidGlobal(address) => address,
					MirFieldAddress field when BeforePlace(field.Receiver, id) && Place(field.Receiver, use) is not null => field,
					MirIndexAddress projection when BeforePlace(projection.Receiver, id) && Place(projection.Receiver, use) is not null => projection,
					MirPayloadAddress payload when BeforePlace(payload.Receiver, id) && Place(payload.Receiver, use) is not null => payload,
					MirSliceAddress slice when Value(slice.Slice, use) is not null && Value(slice.Index, use) is not null && Value(slice.Length, use) is not null => slice,
					MirDereferenceAddress dereference when Value(dereference.Reference, use) is not null => dereference,
					MirRawDereference dereference when allowsUnsafe && RawPointee(dereference.Pointer, use, dereference.Type) => dereference,
					MirRawIndex rawIndex when allowsUnsafe && RawPointee(rawIndex.Pointer, use, rawIndex.Type)
						&& Value(rawIndex.Index, use) is not null => rawIndex,
					MirRawUnionAddress field when allowsUnsafe && BeforePlace(field.Receiver, id) && Place(field.Receiver, use) is not null => field,
					_ => null
				};
			}

			// <summary>
			// Checks that a heap local has a valid reservation or publication available.
			// </summary>
			bool HeapAvailable(HirLocalId local, int use)
			{
				return !heapReservations.TryGetValue(local, out var reservation)
					|| heapPublications.TryGetValue(reservation, out var publication) && StorageAvailable(local, publication.Block, publication.Ordinal, use);
			}

			// <summary>
			// Returns the available heap reservation behind a place, or null.
			// </summary>
			MirHeapReserve? Allocation(MirPlaceId id, int use)
			{
				return Available(id.Block, id.Ordinal, use)
					&& body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is MirHeapReserve reserve
					&& LocalAvailable(reserve.Local, use) ? reserve : null;
			}

			// <summary>
			// Checks a heap reserve local, descriptor and kind-specific allocation shape.
			// </summary>
			bool VerifyHeapReserve(MirHeapReserve reserve, int use)
			{
				if (GetLocal(reserve.Local) is not { IsHeapAllocated: true, IsParameter: false } local
					|| !LocalAvailable(local.Id, use) || !local.Type.Equals(reserve.Type))
				{
					return false;
				}

				if (reserve.Descriptor is not { } descriptor
					|| !descriptor.IsValid()
					|| !descriptor.Type.Equals(reserve.Type)
					|| !descriptor.ElementType.Equals(reserve.AllocatedType)
					|| string.IsNullOrWhiteSpace(descriptor.LayoutProvenance)
					|| descriptor.DynamicElementCount != (reserve.Kind == HirHeapKind.Array))
				{
					return false;
				}

				return reserve.Kind switch
				{
					HirHeapKind.Object => reserve.Count is null && reserve.Type.Equals(reserve.AllocatedType)
						&& descriptor.ElementCount == 1
						&& body.StorageShapes.GetValueOrDefault(reserve.Type) is HirStructShape structure
						&& structure.SupportsHeapFormation(body.StorageShapes),
					HirHeapKind.Array => reserve.Count is { } count && Value(count, use) is { } operand
						&& operand.Type.Equals(TypeSymbol.Int.Identity)
						&& body.StorageShapes.GetValueOrDefault(reserve.Type) is HirSliceShape slice
						&& slice.Element.Equals(reserve.AllocatedType),
					_ => false
				};
			}

			// <summary>
			// Checks a heap field initialization against its object shape and value order.
			// </summary>
			bool VerifyHeapField(MirHeapInitializeField field, int use)
			{
				return Allocation(field.Allocation, use) is { Kind: HirHeapKind.Object } allocation
					&& body.StorageShapes.GetValueOrDefault(allocation.Type) is HirStructShape shape
					&& field.FieldOrdinal >= 0 && field.FieldOrdinal < shape.Fields.Length
					&& Value(field.Value, use) is { } value && value.Type.Equals(shape.Fields[field.FieldOrdinal].Type)
					&& Before(new MirValueId(field.Allocation.Block, field.Allocation.Ordinal), field.Value)
					&& field.Origin == allocation.Origin;
			}

			// <summary>
			// Checks that a heap publish binds every field of its object shape.
			// </summary>
			bool VerifyHeapPublish(MirHeapPublish publish, int use)
			{
				if (Allocation(publish.Allocation, use) is not { } reserve || reserve.Origin != publish.Origin)
					return false;

				var fields = heapFields.GetValueOrDefault(publish.Allocation);
				if (reserve.Kind == HirHeapKind.Array)
					return fields is null;

				if (body.StorageShapes.GetValueOrDefault(reserve.Type) is not HirStructShape structure)
					return false;

				if (fields is null || fields.Count != structure.Fields.Length)
					return heapConstructed.Contains(publish.Allocation);

				return fields.Select(field => field.Field.FieldOrdinal).Distinct().Count() == fields.Count
					&& fields.All(field => Available(field.Id.Block, field.Id.Ordinal, use));
			}

			// <summary>
			// Checks that a slice index and length refer to a valid slice descriptor.
			// </summary>
			bool ValidSliceIndex(MirValueId slice, MirValueId index, MirValueId length, int use)
			{
				return Value(slice, use) is { } descriptor && body.StorageShapes.GetValueOrDefault(descriptor.Type) is HirSliceShape
					&& Value(index, use) is { } subscript && ScalarPrimitiveFacts.IsInteger(subscript.Type)
					&& Value(length, use) is MirSliceLength captured && captured.Slice == slice;
			}

			// <summary>
			// Checks a slice element address against its guard predecessor.
			// </summary>
			bool VerifySliceAddress(MirSliceAddress address, int use)
			{
				return ValidSliceIndex(address.Slice, address.Index, address.Length, use)
					&& Value(address.Slice, use) is { } descriptor
					&& body.StorageShapes.GetValueOrDefault(descriptor.Type) is HirSliceShape shape
					&& address.Type.Equals(shape.Element) && flow!.Predecessors(block.Id) is { Count: 1 } predecessors
					&& (body.Blocks[predecessors[0].Ordinal].Terminator switch
					{
						MirSliceBoundsBranch guard => guard.Valid.Target == block.Id && guard.Slice == address.Slice
							&& guard.Index == address.Index && guard.Length == address.Length,
						MirSliceIterationBranch iteration => iteration.InRange.Target == block.Id && iteration.Slice == address.Slice
							&& iteration.Index == address.Index && iteration.Length == address.Length,
						_ => false
					});
			}

			// <summary>
			// Checks a borrow shape, captured index conflicts and live guard placement.
			// </summary>
			bool VerifyBorrow(MirBorrow borrow, int use)
			{
				if (Place(borrow.Place, use) is not { } borrowed
					|| body.StorageShapes.GetValueOrDefault(borrow.Type) is not HirReferenceShape shape
					|| !shape.Referent.Equals(borrowed.Type) || shape.IsMutable != borrow.IsMutable
					|| borrow.IsMutable && !borrowed.IsWritable)
				{
					return false;
				}

				if (borrow.ConflictingLoans.IsDefault || !borrow.CapturesIndex && !borrow.ConflictingLoans.IsEmpty)
					return false;

				if (borrow.CapturesIndex)
				{
					if (CapturedIndex(borrowed, use, out _) is not { } captured
						|| Place(captured.Receiver, use) is not MirLocalAddress { IsWritable: true } root
						|| GetLocal(root.Local) is not { IsParameter: false })
					{
						return false;
					}

					var needsLive = IsOwned(captured.Type);
					if (borrow.ConflictingLoans.IsEmpty)
						return !needsLive || HasLiveGuard(block.Id, borrow.Place);

					return VerifyIndexConflicts(borrow.Place, borrow.IsMutable, borrow.ConflictingLoans, use)
						&& flow!.Predecessors(block.Id) is { Count: 1 } conflictPredecessors
						&& body.Blocks[conflictPredecessors[0].Ordinal].Terminator is MirIndexConflictBranch conflict
						&& conflict.Disjoint.Target == block.Id && conflict.Place == borrow.Place && conflict.IsMutable == borrow.IsMutable
						&& conflict.ConflictingLoans.SequenceEqual(borrow.ConflictingLoans)
						&& (!needsLive || HasLiveGuard(conflictPredecessors[0], borrow.Place));
				}

				if (borrowed is not MirIndexAddress index || !IsOwned(index.Type) || Value(index.Index, use) is MirIntegerConstant)
					return true;

				return HasLiveGuard(block.Id, borrow.Place);
			}

			// A field suffix may only extend a non-owning scalar aggregate.
			// Owning elements keep the independent whole-slot live guard.
			MirIndexAddress? CapturedIndex(MirPlaceInstruction? candidate, int use, out ImmutableArray<int> path)
			{
				var suffix = new Stack<int>();
				while (candidate is MirFieldAddress field)
				{
					candidate = Place(field.Receiver, use);
					suffix.Push(field.FieldOrdinal);
				}

				path = [.. suffix];
				if (candidate is not MirIndexAddress selected)
					return null;

				return HirCopyableCallValue.Supports(selected.Type, body.StorageShapes, includeEnums: false)
					|| path.IsEmpty && IsOwned(selected.Type) ? selected : null;
			}

			// <summary>
			// Checks that a block uses a live-object guard for the exact borrow place.
			// </summary>
			bool HasLiveGuard(MirBlockId target, MirPlaceId place)
			{
				return flow!.Predecessors(target) is { Count: 1 } predecessors
					&& body.Blocks[predecessors[0].Ordinal].Terminator is MirLiveBranch guard
					&& guard.Live.Target == target && guard.Place == place;
			}

			// <summary>
			// Checks that an index conflict branch lists distinct valid captured loans.
			// </summary>
			bool VerifyIndexConflicts(MirPlaceId place, bool isMutable, ImmutableArray<MirValueId> loans, int use)
			{
				if (loans.IsDefaultOrEmpty || loans.Distinct().Count() != loans.Length
					|| CapturedIndex(Place(place, use), use, out var fields) is not { } index
					|| Place(index.Receiver, use) is not MirLocalAddress { IsWritable: true } root
					|| GetLocal(root.Local) is not { IsParameter: false })
				{
					return false;
				}

				foreach (var loan in loans)
				{
					if (Value(loan, use) is not MirBorrow { CapturesIndex: true } previous
						|| !isMutable && !previous.IsMutable
						|| CapturedIndex(Place(previous.Place, use), use, out var priorFields) is not { } prior
						|| Place(prior.Receiver, use) is not MirLocalAddress priorRoot || priorRoot.Local != root.Local
						|| prior.Extent != index.Extent || !prior.Type.Equals(index.Type)
						|| CapturedIndexLoan.AreFieldsDisjoint(fields, priorFields)
						|| Value(index.Index, use) is MirIntegerConstant && Value(prior.Index, use) is MirIntegerConstant)
					{
						return false;
					}
				}

				return true;
			}

			// <summary>
			// Checks that a type can be constructed in place as a struct or tagged shape.
			// </summary>
			bool SupportsConstruction(TypeIdentity type)
			{
				return MirTypeContracts.SupportsValue(type, body.StorageShapes)
					&& body.StorageShapes.GetValueOrDefault(type) is HirStructShape or HirOptionShape or HirResultShape;
			}

			// <summary>
			// Checks that one place precedes another in the same block or by dominance.
			// </summary>
			bool BeforePlace(MirPlaceId earlier, MirPlaceId later)
			{
				return IsBlock(earlier.Block) && (earlier.Block == later.Block
					? earlier.Ordinal < later.Ordinal : flow!.Dominates(earlier.Block, later.Block));
			}

			// <summary>
			// Checks whether a place instruction is writable directly or through a local projection.
			// </summary>
			bool ProjectionWritable(MirPlaceInstruction receiver)
			{
				return receiver.IsWritable || receiver is MirLocalAddress local && GetLocal(local.Local) is { AllowsProjectionWrite: true };
			}

			// <summary>
			// Checks a field address against its receiver struct shape and writability.
			// </summary>
			bool VerifyField(MirFieldAddress field, int use)
			{
				return Place(field.Receiver, use) is { } receiver
					&& body.StorageShapes.GetValueOrDefault(receiver.Type) is HirStructShape shape
					&& field.FieldOrdinal >= 0 && field.FieldOrdinal < shape.Fields.Length
					&& field.Type.Equals(shape.Fields[field.FieldOrdinal].Type)
					&& field.IsWritable == ProjectionWritable(receiver);
			}

			// <summary>
			// Checks an array index address against its receiver shape and bounds guard.
			// </summary>
			bool VerifyIndex(MirIndexAddress projection, int use)
			{
				if (Place(projection.Receiver, use) is not { } receiver
					|| body.StorageShapes.GetValueOrDefault(receiver.Type) is not HirArrayShape shape
					|| !projection.Type.Equals(shape.Element) || projection.Extent != shape.Extent
					|| projection.IsWritable != ProjectionWritable(receiver)
					|| Value(projection.Index, use) is not { } index || !ScalarPrimitiveFacts.IsInteger(index.Type))
				{
					return false;
				}

				if (index is MirIntegerConstant literal && literal.Value < (ulong)shape.Extent)
					return true;

				return flow!.Predecessors(block.Id) is { Count: 1 } predecessors
					&& (body.Blocks[predecessors[0].Ordinal].Terminator switch
					{
						MirBoundsBranch guard => guard.Valid.Target == block.Id && guard.Index == projection.Index && guard.Extent == shape.Extent,
						MirArrayIterationBranch iteration => iteration.InRange.Target == block.Id && iteration.Array == projection.Receiver
							&& iteration.Index == projection.Index && iteration.Extent == shape.Extent,
						_ => false
					});
			}

			// <summary>
			// Checks whether a stored tagged value initializes the constructor receiver.
			// </summary>
			bool IsConstructorTaggedStore(MirPlaceInstruction target, MirValueInstruction stored)
			{
				var taggedType = stored switch
				{
					MirTaggedValue tagged => (TypeIdentity?)tagged.Type,
					MirResultValue result => result.Type,
					_ => null
				};

				return body.ConstructorOwner is { } constructor && taggedType is { } taggedTypeValue
					&& taggedTypeValue.Equals(constructor) && body.Receiver is { } receiver
					&& receiver == new HirLocalId(body.SourceRevision, 0) && target is MirDereferenceAddress dereference
					&& body.Blocks[dereference.Reference.Block.Ordinal].Instructions[dereference.Reference.Ordinal] is MirRead read
					&& Place(read.Place, block.Instructions.Length) is MirLocalAddress slot && slot.Local == receiver;
			}

			// <summary>
			// Checks that a move source is an owned direct place for the runtime mode.
			// </summary>
			bool OwnedSource(MirPlaceInstruction place, int use, bool runtime)
			{
				switch (place)
				{
					case MirLocalAddress:
						return !runtime;

					case MirFieldAddress field:
						return !runtime && Place(field.Receiver, use) is { } receiver
							&& receiver is MirLocalAddress or MirFieldAddress
							&& body.StorageShapes.GetValueOrDefault(receiver.Type) is HirStructShape { Destructor: null }
							&& IsOwned(receiver.Type) && OwnedSource(receiver, use, false);

					case MirIndexAddress projection:
						return Place(projection.Receiver, use) is MirLocalAddress array
							&& IsOwned(array.Type) && (runtime
								? array.IsWritable && GetLocal(array.Local) is { IsParameter: false }
									&& Value(projection.Index, use) is not MirIntegerConstant
								: Value(projection.Index, use) is MirIntegerConstant literal && literal.Value < (ulong)projection.Extent);

					default:
						return false;
				}
			}

			// <summary>
			// Checks a staged move source, array state and optional live guard.
			// </summary>
			bool VerifyMove(MirStageMove move, int use)
			{
				if (Place(move.Source, use) is not { } source || !source.Type.Equals(move.Type) || !IsOwned(move.Type)
					|| source.Origin != move.Origin || !OwnedSource(source, use, move.RuntimeSelected)
					|| !OwnershipArrayStatePlan.Matches(move.ArrayState, body.StorageShapes.GetValueOrDefault(move.Type)))
				{
					return false;
				}

				return !move.RuntimeSelected || flow!.Predecessors(block.Id) is { Count: 1 } predecessors
					&& body.Blocks[predecessors[0].Ordinal].Terminator is MirLiveBranch guard
					&& guard.Live.Target == block.Id && guard.Place == move.Source;
			}

			// <summary>
			// Checks a struct value fields for completeness, types and order.
			// </summary>
			bool VerifyStruct(MirStructValue structure, int use)
			{
				if (!MirTypeContracts.SupportsValue(structure.Type, body.StorageShapes)
					|| body.StorageShapes.GetValueOrDefault(structure.Type) is not HirStructShape shape
					|| structure.Fields.IsDefault || structure.Fields.Length != shape.Fields.Length)
				{
					return false;
				}

				var initialized = new HashSet<int>();
				MirValueId? previous = null;
				foreach (var field in structure.Fields)
				{
					if (field.FieldOrdinal < 0 || field.FieldOrdinal >= shape.Fields.Length || !initialized.Add(field.FieldOrdinal)
						|| Value(field.Value, use) is not { } value || !value.Type.Equals(shape.Fields[field.FieldOrdinal].Type)
						|| previous is { } earlier && !Before(earlier, field.Value))
					{
						return false;
					}

					previous = field.Value;
				}

				return true;
			}

			// <summary>
			// Checks an array value element count, types and evaluation order.
			// </summary>
			bool VerifyArray(MirArrayValue array, int use)
			{
				if (!MirTypeContracts.SupportsValue(array.Type, body.StorageShapes)
					|| body.StorageShapes.GetValueOrDefault(array.Type) is not HirArrayShape shape
					|| array.Elements.IsDefault || array.Elements.Length != shape.Extent)
				{
					return false;
				}

				MirValueId? previous = null;
				foreach (var element in array.Elements)
				{
					if (Value(element, use) is not { } value || !value.Type.Equals(shape.Element)
						|| previous is { } earlier && !Before(earlier, element))
					{
						return false;
					}

					previous = element;
				}

				return true;
			}

			// <summary>
			// Checks a tagged value variant payload against its option or union shape.
			// </summary>
			bool VerifyTagged(MirTaggedValue tagged, int use)
			{
				if (!MirTypeContracts.SupportsValue(tagged.Type, body.StorageShapes)
					|| body.StorageShapes.GetValueOrDefault(tagged.Type) is not (HirOptionShape or HirUnionShape)
					|| MirTypeContracts.VariantPayload(tagged.Type, tagged.VariantOrdinal, body.StorageShapes) is not { } type)
				{
					return false;
				}

				return tagged.Payload is { } operand
					? Value(operand, use) is { } payload && payload.Type.Equals(type)
					: type.Equals(TypeSymbol.Void.Identity);
			}

			// <summary>
			// Checks a replacement prefix, destination source and cleanup plan consistency.
			// </summary>
			bool VerifyReplacement(MirBeginReplacement begin, int use)
			{
				if (Place(begin.Destination, use) is not { IsWritable: true } destination
					|| Value(begin.Staged, use) is not { } staged || !destination.Type.Equals(staged.Type)
					|| !IsOwned(destination.Type) || !(OwnedSource(destination, use,
						destination is MirIndexAddress index && Value(index.Index, use) is not MirIntegerConstant)
						|| (destination is MirDereferenceAddress && staged is MirStructValue
							|| MirCallEffects.IsDestructorChildReplacementPlace(body, begin.Destination)
								&& staged is MirStructValue or MirInvoke { Receiver: null })
							&& begin.PreviousState == DestinationOwnershipState.WholeLive && begin.Cleanup == DestinationCleanupPlan.WholeLive
							&& body.StorageShapes.GetValueOrDefault(destination.Type) is HirStructShape { Destructor: not null } leaf
							&& leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
					|| use + 3 >= block.Instructions.Length
					|| block.Instructions[use + 1] is not MirDestroyOld destroy || destroy.Destination != begin.Destination || destroy.Origin != begin.Origin
					|| block.Instructions[use + 2] is not MirInstallReplacement install || install.Destination != begin.Destination
					|| install.Staged != begin.Staged || install.Origin != begin.Origin
					|| block.Instructions[use + 3] is not MirPublishReplacement publish || publish.Destination != begin.Destination || publish.Origin != begin.Origin)
				{
					return false;
				}

				if (!Before(new MirValueId(begin.Destination.Block, begin.Destination.Ordinal), begin.Staged))
					return false;

				return VerifyCleanupPlan(begin.Destination, destination, begin.PreviousState, begin.Cleanup, begin.Destructor);
			}

			// <summary>
			// Checks a constructor replacement prefix, selection and cleanup plan consistency.
			// </summary>
			bool VerifyConstructorReplacement(MirBeginConstructorReplacement begin, int use)
			{
				if (Place(begin.Destination, use) is not { IsWritable: true } destination || !IsOwned(destination.Type)
					|| !(OwnedSource(destination, use,
						destination is MirIndexAddress index && Value(index.Index, use) is not MirIntegerConstant)
						|| destination is MirDereferenceAddress
							&& begin.PreviousState == DestinationOwnershipState.WholeLive && begin.Cleanup == DestinationCleanupPlan.WholeLive
							&& body.StorageShapes.GetValueOrDefault(destination.Type) is HirStructShape { Destructor: not null } leaf
							&& leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type))
							&& begin.Selection.Signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value
								&& ScalarPrimitiveFacts.IsScalar(parameter.Type)))
					|| !SupportsConstruction(destination.Type)
					|| !VerifyConstructorSelection(begin.Selection, destination.Type)
					|| !VerifyArguments(begin.Selection, begin.Arguments, use, begin.Destination)
					|| !VerifyCleanupPlan(begin.Destination, destination, begin.PreviousState, begin.Cleanup, begin.Destructor)
					|| use + 3 >= block.Instructions.Length
					|| block.Instructions[use + 1] is not MirDestroyOld destroy || destroy.Destination != begin.Destination || destroy.Origin != begin.Origin
					|| block.Instructions[use + 2] is not MirConstructInto construct || construct.Destination != begin.Destination
					|| !ReferenceEquals(construct.Selection, begin.Selection) || !construct.Arguments.SequenceEqual(begin.Arguments)
					|| construct.Origin != begin.Origin
					|| block.Instructions[use + 3] is not MirPublishReplacement publish || publish.Destination != begin.Destination || publish.Origin != begin.Origin)
				{
					return false;
				}

				return true;
			}

			bool VerifyCleanupPlan(MirPlaceId place, MirPlaceInstruction destination, DestinationOwnershipState? previous,
				DestinationCleanupPlan cleanupPlan, TypeIdentity? destructor)
			{
				var shape = body.StorageShapes.GetValueOrDefault(destination.Type);
				if (!Equals(destructor, (shape as HirStructShape)?.Destructor))
					return false;

				if (shape is HirOptionShape or HirResultShape or HirUnionShape)
					return cleanupPlan == (previous == DestinationOwnershipState.Unavailable
						? DestinationCleanupPlan.None : DestinationCleanupPlan.TagAwareUnionCleanup);

				return (previous, cleanupPlan) switch
				{
					(DestinationOwnershipState.Unavailable, DestinationCleanupPlan.None) => true,
					(DestinationOwnershipState.WholeLive, DestinationCleanupPlan.WholeLive) => true,
					(DestinationOwnershipState.Partial, DestinationCleanupPlan.ProjectionAware) => shape is HirStructShape { Destructor: null },
					(DestinationOwnershipState.Conditional, DestinationCleanupPlan.ConditionalProjectionAware) => destination is MirIndexAddress || shape is HirArrayShape
						|| destination is MirLocalAddress && shape is HirStructShape { Destructor: not null }
						|| MirDirectPlace.Resolve(body, place) is { } direct
							&& direct.Projections.All(projection => projection.Kind == MirProjectionKind.Field)
							&& !OwnershipStructStatePlan.Create(direct.RootType, body.StorageShapes).IsEmpty,
					(null, DestinationCleanupPlan.ConditionalProjectionAware) => true,
					_ => false
				};
			}

			// <summary>
			// Checks that a reference slot may be rebound in place.
			// </summary>
			bool ValidReferenceRebind(MirPlaceInstruction slot)
			{
				if (!slot.IsWritable || body.StorageShapes.GetValueOrDefault(slot.Type) is not HirReferenceShape)
					return false;

				if (slot is MirGlobalAddress or MirFieldAddress)
					return true;

				return slot is MirLocalAddress local && GetLocal(local.Local) is { IsParameter: false };
			}

			// <summary>
			// Checks that a global address matches the declared global and mutability.
			// </summary>
			bool ValidGlobal(MirGlobalAddress address)
			{
				return body.GlobalStorage.TryGetValue(address.Global, out var global) && global.Type.Equals(address.Type)
					&& global.IsMutable == address.IsWritable && (!global.IsForeign || allowsUnsafe);
			}

			// <summary>
			// Checks that one value precedes another in the same block or by dominance.
			// </summary>
			bool Before(MirValueId earlier, MirValueId later)
			{
				return earlier.Block == later.Block ? earlier.Ordinal < later.Ordinal : flow!.Dominates(earlier.Block, later.Block);
			}

			// <summary>
			// Checks a result value variant payload against its result shape.
			// </summary>
			bool VerifyResult(MirResultValue result, int use)
			{
				if (!MirTypeContracts.SupportsValue(result.Type, body.StorageShapes)
					|| body.StorageShapes.GetValueOrDefault(result.Type) is not HirResultShape shape)
				{
					return false;
				}

				var variant = result.VariantOrdinal == shape.Ok.Ordinal ? shape.Ok
					: result.VariantOrdinal == shape.Err.Ordinal ? shape.Err : null;
				return variant is not null && (result.Payload is { } operand
					? Value(operand, use) is { } payload && payload.Type.Equals(variant.Payload)
					: variant.Payload.Equals(TypeSymbol.Void.Identity));
			}

			// <summary>
			// Checks a result payload extraction against its branch guard and variant ordinal.
			// </summary>
			bool VerifyPayload(MirResultPayload payload, int use)
			{
				if (Value(payload.Result, use) is not { } result
					|| body.StorageShapes.GetValueOrDefault(result.Type) is not HirResultShape shape
					|| flow!.Predecessors(block.Id) is not { Count: 1 } predecessors
					|| body.Blocks[predecessors[0].Ordinal].Terminator is not MirResultBranch guard
					|| guard.Result != payload.Result)
				{
					return false;
				}

				var variant = guard.Ok.Target == block.Id ? shape.Ok : guard.Err.Target == block.Id ? shape.Err : null;
				return variant is not null && payload.VariantOrdinal == variant.Ordinal
					&& payload.Type.Equals(variant.Payload) && !payload.Type.Equals(TypeSymbol.Void.Identity);
			}

			// <summary>
			// Checks a floating conversion kind against its source and target types.
			// </summary>
			bool ValidFloatingConversion(MirFloatingConvert conversion)
			{
				return conversion.Kind switch
				{
					BinaryNumericConversionKind.IntegerToFloating => ScalarPrimitiveFacts.IsInteger(conversion.SourceType)
						&& ScalarPrimitiveFacts.IsFloating(conversion.Type),
					BinaryNumericConversionKind.FloatToDouble => conversion.SourceType.Equals(TypeSymbol.Float.Identity)
						&& conversion.Type.Equals(TypeSymbol.Double.Identity),
					_ => false
				};
			}

			// <summary>
			// Checks a scalar unary operation and optional float-cast guard.
			// </summary>
			bool VerifyUnary(MirScalarUnary unary, int use)
			{
				if (Value(unary.Operand, use) is not { } operand || !unary.Selection.IsValid() || unary.Selection.IsMutation
					|| !operand.Type.Equals(unary.Selection.OperandType) || !unary.Type.Equals(unary.Selection.ResultType))
				{
					return false;
				}

				if (unary.Selection.Kind != ScalarUnaryKind.NumericCast || !ScalarPrimitiveFacts.IsFloating(operand.Type)
					|| !ScalarPrimitiveFacts.IsInteger(unary.Type))
				{
					return true;
				}

				return flow!.Predecessors(block.Id) is { Count: 1 } predecessors
					&& body.Blocks[predecessors[0].Ordinal].Terminator is MirFloatCastBranch guard
					&& guard.Valid.Target == block.Id && guard.Operand == unary.Operand && guard.Target.Equals(unary.Type);
			}

			// <summary>
			// Checks an array iteration branch against its array shape and induction.
			// </summary>
			bool VerifyArrayIteration(MirArrayIterationBranch iteration)
			{
				var use = block.Instructions.Length;
				return Place(iteration.Array, use) is { } array
					&& body.StorageShapes.GetValueOrDefault(array.Type) is HirArrayShape shape
					&& shape.Extent == iteration.Extent && !IsOwned(shape.Element)
					&& VerifyInduction(iteration.Index, iteration.InRange, iteration.Exhausted);
			}

			// <summary>
			// Checks an induction parameter initial zero and increment predecessors.
			// </summary>
			bool VerifyInduction(MirValueId indexId, MirEdge inRange, MirEdge exhausted)
			{
				if (Value(indexId, block.Instructions.Length) is not MirBlockParameter index || !index.Type.Equals(TypeSymbol.Int.Identity)
					|| indexId.Block != block.Id || inRange.Target == exhausted.Target
					|| !VerifyEdge(inRange) || !VerifyEdge(exhausted))
				{
					return false;
				}

				// Every incoming edge supplies either the initial zero or
				// the exact increment of this induction value.
				var initial = 0;
				foreach (var predecessor in flow!.Predecessors(block.Id))
				{
					var source = body.Blocks[predecessor.Ordinal];
					if (source.Terminator is not MirGoto jump || jump.Edge.Target != block.Id
						|| jump.Edge.Arguments.Length != 1 || indexId.Ordinal != 0)
					{
						return false;
					}

					var argument = jump.Edge.Arguments[0];
					if (!IsBlock(argument.Block) || argument.Ordinal < 0 || argument.Ordinal >= body.Blocks[argument.Block.Ordinal].Instructions.Length)
						return false;

					var instruction = body.Blocks[argument.Block.Ordinal].Instructions[argument.Ordinal];
					if (instruction is MirIntegerConstant { Value: 0 } && !flow.Dominates(block.Id, source.Id))
					{
						initial++;
						continue;
					}

					if (instruction is not MirScalarBinary { Operator: "+", Builtin: BuiltinBinaryOperatorKind.IntegerArithmetic } increment
						|| increment.Left != indexId || !flow.Dominates(inRange.Target, source.Id)
						|| !IsBlock(increment.Right.Block) || increment.Right.Ordinal < 0
						|| increment.Right.Ordinal >= body.Blocks[increment.Right.Block.Ordinal].Instructions.Length
						|| body.Blocks[increment.Right.Block.Ordinal].Instructions[increment.Right.Ordinal] is not MirIntegerConstant { Value: 1 })
					{
						return false;
					}
				}

				return initial == 1;
			}

			// <summary>
			// Checks an iterator invoke phase, selection and syntactic placement.
			// </summary>
			bool VerifyIteratorInvoke(MirIteratorInvoke iteration, int use)
			{
				var selection = iteration.Selection;
				if (GetLocal(iteration.Iterator) is not { IsParameter: false, IsMutable: true } iterator
					|| !iterator.Type.Equals(selection.GetEnumerator.ReturnType)
					|| body.StorageShapes.GetValueOrDefault(iterator.Type) is not HirStructShape
					|| !selection.MoveNext.ReturnType.Equals(TypeSymbol.Bool.Identity)
					|| Place(iteration.Receiver, use) is not { } receiver)
				{
					return false;
				}

				var signature = iteration.Phase switch
				{
					MirIteratorPhase.GetEnumerator => selection.GetEnumerator,
					MirIteratorPhase.MoveNext => selection.MoveNext,
					MirIteratorPhase.Current => selection.Current,
					_ => null
				};
				if (signature is null || !signature.ReturnType.Equals(iteration.Type)
					|| !MirTypeContracts.SupportsSignature(signature, body.StorageShapes) || signature.Parameters.Length != 1
					|| !signature.Callable.IsNominalDeclaration || !ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe)
					|| body.StorageShapes.GetValueOrDefault(signature.Parameters[0].Type) is not HirReferenceShape reference
					|| !reference.Referent.Equals(receiver.Type) || reference.IsMutable && !receiver.IsWritable)
				{
					return false;
				}

				var identity = new MirValueId(block.Id, use);
				if (iteration.Phase == MirIteratorPhase.GetEnumerator)
				{
					return LocalAvailable(iterator.Id, use) && !IsOwned(receiver.Type)
						&& body.StorageShapes.GetValueOrDefault(receiver.Type) is HirStructShape
						&& use + 1 < block.Instructions.Length
						&& block.Instructions[use + 1] is MirInitialize initialize && initialize.Local == iterator.Id && initialize.Value == identity;
				}

				if (receiver is not MirLocalAddress slot || slot.Local != iterator.Id)
					return false;

				var definitions = body.Blocks
					.SelectMany(candidate => candidate.Instructions.OfType<MirIteratorInvoke>())
					.Where(candidate => candidate.Iterator == iterator.Id && candidate.Phase == MirIteratorPhase.GetEnumerator)
					.ToArray();
				if (definitions.Length != 1 || definitions[0].Selection != selection)
					return false;

				if (iteration.Phase == MirIteratorPhase.MoveNext)
					return block.Terminator is MirBranch branch && branch.Condition == identity;

				if (flow!.Predecessors(block.Id) is not { Count: 1 } incoming
					|| body.Blocks[incoming[0].Ordinal].Terminator is not MirBranch guard
					|| guard.WhenTrue.Target != block.Id || guard.WhenFalse.Target == block.Id
					|| Value(guard.Condition, use) is not MirIteratorInvoke moveNext)
				{
					return false;
				}

				return moveNext.Phase == MirIteratorPhase.MoveNext && moveNext.Receiver == iteration.Receiver
					&& moveNext.Iterator == iteration.Iterator && moveNext.Selection == selection;
			}

			// <summary>
			// Checks a switch terminator subject, owner, arms and unmatched trap.
			// </summary>
			bool VerifySwitch(MirSwitch dispatch)
			{
				if (Value(dispatch.Subject, block.Instructions.Length) is not { } subject
					|| !Equals(MirTypeContracts.PatternOwner(subject.Type, body.StorageShapes), dispatch.Owner)
					|| dispatch.Cases.IsDefault || !VerifyEdge(dispatch.Otherwise)
					|| dispatch.Cases.Select(arm => arm.VariantOrdinal).Distinct().Count() != dispatch.Cases.Length
					|| dispatch.Cases.Select(arm => arm.Edge.Target).Append(dispatch.Otherwise.Target).Distinct().Count() != dispatch.Cases.Length + 1)
				{
					return false;
				}

				var enumeration = body.StorageShapes.GetValueOrDefault(dispatch.Owner) as HirEnumShape;
				if (dispatch.TrapUnmatched && enumeration is null)
					return false;

				foreach (var arm in dispatch.Cases)
				{
					var valid = enumeration is not null ? arm.VariantOrdinal >= 0 && arm.VariantOrdinal < enumeration.Values.Length
						: MirTypeContracts.VariantPayload(dispatch.Owner, arm.VariantOrdinal, body.StorageShapes) is not null;
					if (!valid || !VerifyEdge(arm.Edge))
						return false;
				}

				return !dispatch.TrapUnmatched || body.Blocks[dispatch.Otherwise.Target.Ordinal].Terminator is MirTrap { Kind: MirTrapKind.UnmatchedEnum };
			}

			// <summary>
			// Checks a pattern payload extraction against its matched predecessor and promoted type.
			// </summary>
			bool VerifyPattern(MirPatternPayload pattern, int use)
			{
				if (Value(pattern.Subject, use) is not { } subject
					|| !Equals(MirTypeContracts.PatternOwner(subject.Type, body.StorageShapes), pattern.Owner)
					|| MirTypeContracts.VariantPayload(pattern.Owner, pattern.VariantOrdinal, body.StorageShapes) is not { } payload
					|| payload.Equals(TypeSymbol.Void.Identity)
					|| IsOwned(pattern.Type) && !pattern.Type.Equals(TypeSymbol.String.Identity)
					|| !MirTypeContracts.SupportsValue(pattern.Type, body.StorageShapes)
					|| flow!.Predecessors(block.Id) is not { Count: 1 } incoming)
				{
					return false;
				}

				var predecessor = body.Blocks[incoming[0].Ordinal];
				var matched = predecessor.Terminator switch
				{
					MirSwitch dispatch => dispatch.Subject == pattern.Subject && dispatch.Owner.Equals(pattern.Owner)
						&& dispatch.Cases.Any(arm => arm.VariantOrdinal == pattern.VariantOrdinal && arm.Edge.Target == block.Id),
					MirBranch branch => branch.WhenTrue.Target == block.Id && branch.WhenFalse.Target != block.Id
						&& IsBlock(branch.Condition.Block) && branch.Condition.Ordinal >= 0
						&& branch.Condition.Ordinal < body.Blocks[branch.Condition.Block.Ordinal].Instructions.Length
						&& body.Blocks[branch.Condition.Block.Ordinal].Instructions[branch.Condition.Ordinal] is MirVariantTest test
						&& test.Operand == pattern.Subject && test.VariantOrdinal == pattern.VariantOrdinal,
					_ => false
				};
				if (!matched)
					return false;

				if (subject.Type.Equals(pattern.Owner) || body.StorageShapes.GetValueOrDefault(pattern.Owner) is HirOptionShape { IsNpo: true })
					return pattern.Type.Equals(payload) && (!IsOwned(payload) || payload.Equals(TypeSymbol.String.Identity));

				return body.StorageShapes.GetValueOrDefault(subject.Type) is HirReferenceShape reference
					&& body.StorageShapes.GetValueOrDefault(pattern.Type) is HirReferenceShape promoted
					&& promoted.Referent.Equals(payload) && promoted.IsMutable == reference.IsMutable;
			}

			// <summary>
			// Checks an optional invoke receiver, signature, arguments and ownership.
			// </summary>
			bool VerifyOptionalInvoke(MirOptionalInvoke call, int use)
			{
				var signature = call.Signature;
				if (Value(call.Receiver, use) is not MirOptionPayload receiver || IsOwned(receiver.Type)
					|| signature.Callable.IsDependent || !ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe)
					|| signature.Parameters.IsDefaultOrEmpty || call.Arguments.IsDefault || signature.Parameters.Length != call.Arguments.Length + 1
					|| !signature.ReturnType.Equals(call.Type)
					|| IsOwned(call.Type) && (body.StorageShapes.GetValueOrDefault(call.Type) is not HirStructShape { Destructor: not null } owner
						|| owner.Fields.Any(field => IsOwned(field.Type)))
					|| !(call.Type.Equals(TypeSymbol.Void.Identity) || MirTypeContracts.SupportsValue(call.Type, body.StorageShapes))
					|| signature.Parameters[0].PassingMode != HirPassingMode.ReadOnlyReference)
				{
					return false;
				}

				var receiverOwner = body.StorageShapes.GetValueOrDefault(receiver.Type) is HirReferenceShape loan
					? loan.Referent : receiver.Type;
				if (IsOwned(receiverOwner) || body.StorageShapes.GetValueOrDefault(receiverOwner) is not HirStructShape
					|| !signature.Parameters[0].Type.MatchesReference(receiverOwner, false))
				{
					return false;
				}

				var previous = call.Receiver;
				for (var ordinal = 0; ordinal < call.Arguments.Length; ordinal++)
				{
					var argument = call.Arguments[ordinal];
					var parameter = signature.Parameters[ordinal + 1];
					if (!Before(previous, argument) || Value(argument, use) is not { } value
						|| parameter.PassingMode != HirPassingMode.Value || parameter.ArrayState is not null
						|| !HirCopyableCallValue.Supports(parameter.Type, body.StorageShapes)
						|| !MirTypeContracts.SupportsValue(parameter.Type, body.StorageShapes) || !parameter.Type.Equals(value.Type))
					{
						return false;
					}

					previous = argument;
				}

				return true;
			}

			// <summary>
			// Checks an option payload extraction against its shape and branch guard.
			// </summary>
			bool VerifyOptionPayload(MirOptionPayload payload, int use)
			{
				if (Value(payload.Option, use) is not { } operand
					|| body.StorageShapes.GetValueOrDefault(operand.Type) is not HirOptionShape shape
					|| !shape.Payload.Equals(payload.Type))
				{
					return false;
				}

				if (shape.IsNpo)
					return true;

				return flow!.Predecessors(block.Id) is { Count: 1 } predecessors
					&& body.Blocks[predecessors[0].Ordinal].Terminator is MirOptionBranch guard
					&& guard.Some.Target == block.Id && guard.Option == payload.Option;
			}

			// <summary>
			// Checks a scalar binary operation and optional integer guard.
			// </summary>
			bool VerifyBinary(MirScalarBinary binary, int use)
			{
				var left = Value(binary.Left, use);
				var right = Value(binary.Right, use);
				if (left is null || right is null || !Before(binary.Left, binary.Right)
					|| !left.Type.Equals(binary.OperationType) || !right.Type.Equals(binary.OperationType)
					|| binary.Builtin is BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr)
				{
					return false;
				}

				var leftType = left is MirIntegerConvert leftConversion ? leftConversion.SourceType : left.Type;
				var rightType = right is MirIntegerConvert rightConversion ? rightConversion.SourceType : right.Type;
				if (!HirVerifier.IsValidPrimitiveBinary(body.NativeIntegerBits, binary.OperationType, binary.Type, binary.Operator,
					binary.Builtin, binary.EdgeChecks, binary.UseUnsignedIntegerSemantics, leftType, rightType))
				{
					return false;
				}

				return binary.EdgeChecks == default || flow!.Predecessors(block.Id) is { Count: 1 } predecessors
					&& body.Blocks[predecessors[0].Ordinal].Terminator is MirIntegerBranch guard
					&& guard.Valid.Target == block.Id && guard.Left == binary.Left && guard.Right == binary.Right
					&& guard.Checks == binary.EdgeChecks;
			}

			// <summary>
			// Checks a constructor call selection against the constructed type and universe.
			// </summary>
			bool VerifyConstructorSelection(HirCallSelection selection, TypeIdentity type)
			{
				return MirTypeContracts.SupportsCall(selection, body.StorageShapes)
					&& !selection.Signature.Callable.IsDependent
					&& ReferenceEquals(selection.Signature.Callable.Universe, body.Signature.Callable.Universe)
					&& selection.Signature.ReturnType.Equals(type)
					&& selection.Receiver is { PassingMode: HirPassingMode.MutableReference, Source.Kind: HirReceiverKind.ConstructorDestination } receiver
					&& Equals(receiver.Source.Type, type) && receiver.ParameterType.MatchesReference(type, true);
			}

			// <summary>
			// Checks a construct instruction destination, selection and arguments.
			// </summary>
			bool VerifyConstruct(MirConstruct construct, int use)
			{
				if (!Available(construct.Destination.Block, construct.Destination.Ordinal, use))
					return false;

				var destination = body.Blocks[construct.Destination.Block.Ordinal].Instructions[construct.Destination.Ordinal];
				var validDestination = destination switch
				{
					MirConstructionAddress address => address.Type.Equals(construct.Type) && address.Origin == construct.Origin,
					MirHeapReserve reserve => reserve.Kind == HirHeapKind.Object && reserve.Type.Equals(construct.Type)
						&& reserve.Type.Equals(reserve.AllocatedType),
					_ => false
				};
				return validDestination
					&& VerifyConstructorSelection(construct.Selection, construct.Type)
					&& construct.Selection.Receiver!.Origin == construct.Origin
					&& VerifyArguments(construct.Selection, construct.Arguments, use, construct.Destination);
			}

			// <summary>
			// Checks a format sink context and receiver storage shape.
			// </summary>
			bool VerifyFormatSink(MirFormatSink sink, int use)
			{
				if (sink.Context is FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine
					or FormattingContextKind.StringInterpolation)
				{
					return sink.Receiver is null;
				}

				return sink.Context == FormattingContextKind.FormatterWrite && sink.Receiver is { } receiver
					&& LocalAvailable(receiver, use) && GetLocal(receiver) is { } local
					&& (body.StorageShapes.GetValueOrDefault(local.Type) is HirFormatterShape
						|| body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape reference
							&& body.StorageShapes.GetValueOrDefault(reference.Referent) is HirFormatterShape);
			}

			// <summary>
			// Returns the available format sink referenced by an identifier, or null.
			// </summary>
			MirFormatSink? Sink(MirFormatSinkId id, int use)
			{
				return Available(id.Block, id.Ordinal, use)
					&& scopePath.Contains(body.Blocks[id.Block.Ordinal].Scope)
					&& body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is MirFormatSink sink && VerifyFormatSink(sink, use)
					? sink : null;
			}

			// <summary>
			// Checks a formatting plan against its target signature and ownership rules.
			// </summary>
			bool VerifyFormatPart(HirFormattingPlan plan)
			{
				if (IsOwned(plan.Type) && !plan.Type.Equals(TypeSymbol.String.Identity) && plan is not HirMemberFormatting)
					return false;

				switch (plan)
				{
					case HirPrimitiveFormatting primitive:
						return ScalarPrimitiveFacts.IsScalar(primitive.Type);

					case HirStringFormatting text:
						return text.Type.Equals(TypeSymbol.String.Identity);

					case HirMemberFormatting member:
						{
							var signature = member.Target;
							if (signature.Callable.IsDependent || !ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe)
								|| signature.Parameters.IsDefaultOrEmpty || signature.Parameters.Any(parameter => parameter.Default is not null)
								|| !MirTypeContracts.SupportsValue(member.Type, body.StorageShapes))
							{
								return false;
							}

							var receiver = signature.Parameters[0];
							if (receiver.PassingMode is not (HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
								|| !receiver.Type.MatchesReference(member.Type, receiver.PassingMode == HirPassingMode.MutableReference))
							{
								return false;
							}

							if (member.Kind == FormattingOperationKind.IStringable)
								return member.Formatter is null && signature.Parameters.Length == 1 && signature.ReturnType.Equals(TypeSymbol.String.Identity);

							return member.Kind == FormattingOperationKind.IFormattable && signature.Parameters.Length == 2
								&& signature.ReturnType.Equals(TypeSymbol.Void.Identity) && member.Formatter is { IsNominalDeclaration: true } formatter
								&& ReferenceEquals(formatter.Universe, body.Signature.Callable.Universe)
								&& body.StorageShapes.GetValueOrDefault(formatter) is HirFormatterShape
								&& signature.Parameters[1] is { PassingMode: HirPassingMode.MutableReference } sink
								&& sink.Type.MatchesReference(formatter, true);
						}

					default:
						return false;
				}
			}

			// <summary>
			// Checks an enum unary operation against its enum shape and mask rules.
			// </summary>
			bool VerifyEnumUnary(MirEnumUnary unary, int use)
			{
				if (Value(unary.Operand, use) is not { } operand || !operand.Type.Equals(unary.SourceType)
					|| body.StorageShapes.GetValueOrDefault(unary.Enum) is not HirEnumShape enumeration)
				{
					return false;
				}

				if (unary.Kind == EnumUnaryKind.FlagsComplement)
					return enumeration.IsFlags && unary.Type.Equals(unary.Enum) && unary.SourceType.Equals(unary.Enum)
						&& unary.Mask == enumeration.Values.Aggregate(0L, (bits, value) => bits | value);

				if (unary.Mask != 0)
					return false;

				return unary.Kind switch
				{
					EnumUnaryKind.EnumToInteger => unary.SourceType.Equals(unary.Enum) && ScalarPrimitiveFacts.IsInteger(unary.Type),
					EnumUnaryKind.EnumToEnum => unary.Type.Equals(unary.Enum) && body.StorageShapes.GetValueOrDefault(unary.SourceType) is HirEnumShape,
					EnumUnaryKind.UncheckedIntegerToEnum => allowsUnsafe && unary.Type.Equals(unary.Enum) && ScalarPrimitiveFacts.IsInteger(unary.SourceType),
					EnumUnaryKind.CheckedIntegerToEnum => !allowsUnsafe && ScalarPrimitiveFacts.IsInteger(unary.SourceType)
						&& body.StorageShapes.GetValueOrDefault(unary.Type) is HirOptionShape option && option.Payload.Equals(unary.Enum),
					_ => false
				};
			}

			// <summary>
			// Checks an enum binary operation against its enum shape and operator kind.
			// </summary>
			bool VerifyEnumBinary(MirEnumBinary binary, int use)
			{
				if (Value(binary.Left, use) is not { } left || Value(binary.Right, use) is not { } right
					|| !Before(binary.Left, binary.Right) || !left.Type.Equals(binary.Enum) || !right.Type.Equals(binary.Enum)
					|| body.StorageShapes.GetValueOrDefault(binary.Enum) is not HirEnumShape enumeration)
				{
					return false;
				}

				return binary.Builtin switch
				{
					BuiltinBinaryOperatorKind.EnumComparison => binary.Type.Equals(TypeSymbol.Bool.Identity) && binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=",
					BuiltinBinaryOperatorKind.FlagsBitwise => enumeration.IsFlags && binary.Type.Equals(binary.Enum) && binary.Operator is "&" or "|" or "^",
					_ => false
				};
			}

			// <summary>
			// Checks a string view conversion against its backing array or slice storage.
			// </summary>
			bool VerifyStringView(MirStringView view, int use)
			{
				if (!view.Type.Equals(TypeSymbol.String.Identity) || Place(view.Storage, use) is not { } backing || backing.Origin != view.Origin)
					return false;

				return body.StorageShapes.GetValueOrDefault(backing.Type) switch
				{
					HirArrayShape array => view.Kind == CallArgumentConversionKind.ArrayToString && array.Element.Equals(TypeSymbol.Char.Identity),
					HirSliceShape slice => view.Kind == CallArgumentConversionKind.SliceToString && slice.Element.Equals(TypeSymbol.Char.Identity),
					_ => false
				};
			}

			// <summary>
			// Checks that a raw pointer value points to the expected element type.
			// </summary>
			bool RawPointee(MirValueId pointer, int use, TypeIdentity type)
			{
				return Value(pointer, use) is { } value && body.StorageShapes.GetValueOrDefault(value.Type) is HirRawPointerShape shape
					&& shape.Element.Equals(type) && MirTypeContracts.SupportsValue(type, body.StorageShapes);
			}

			// <summary>
			// Checks a raw cast kind against its source and target pointer or handle types.
			// </summary>
			bool VerifyRawCast(MirRawCast cast, int use)
			{
				if (Value(cast.Operand, use) is not { } operand || !operand.Type.Equals(cast.SourceType)
					|| !MirTypeContracts.SupportsValue(cast.Type, body.StorageShapes))
				{
					return false;
				}

				var sourcePointer = cast.SourceType.Equals(TypeSymbol.String.Identity)
			|| body.StorageShapes.GetValueOrDefault(cast.SourceType) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
				var targetPointer = body.StorageShapes.GetValueOrDefault(cast.Type) is HirRawPointerShape or HirDelegateShape { NativeAbi: not null };
				return cast.Kind switch
				{
					HirRawCastKind.Reinterpret => sourcePointer && targetPointer,
					HirRawCastKind.PointerToInteger => sourcePointer && ScalarPrimitiveFacts.IsInteger(cast.Type),
					HirRawCastKind.IntegerToPointer => targetPointer && ScalarPrimitiveFacts.IsInteger(cast.SourceType),
					HirRawCastKind.HandleToPointer => targetPointer
						&& body.StorageShapes.GetValueOrDefault(cast.SourceType) is HirStructShape { Fields.Length: > 0 } handle
						&& body.StorageShapes.GetValueOrDefault(handle.Fields[0].Type) is HirReferenceShape or HirRawPointerShape or HirDelegateShape { NativeAbi: not null },
					_ => false
				};
			}

			// <summary>
			// Checks a raw binary operation on native pointers or delegates.
			// </summary>
			bool VerifyRawBinary(MirRawBinary binary, int use)
			{
				if (Value(binary.Left, use) is not { } left || Value(binary.Right, use) is not { } right
					|| !Before(binary.Left, binary.Right) || body.StorageShapes.GetValueOrDefault(binary.PointerType) is not HirRawPointerShape pointer)
				{
					if (binary.Builtin == BuiltinBinaryOperatorKind.NativeDelegateEquality
						&& Value(binary.Left, use) is { } delegateLeft && Value(binary.Right, use) is { } delegateRight
						&& Before(binary.Left, binary.Right)
						&& body.StorageShapes.GetValueOrDefault(binary.PointerType) is HirDelegateShape { NativeAbi: not null }
						&& binary.Type.Equals(TypeSymbol.Bool.Identity) && delegateLeft.Type.Equals(binary.PointerType)
						&& delegateRight.Type.Equals(binary.PointerType) && binary.Operator is "==" or "!="
						&& !(delegateLeft is MirRawNull && delegateRight is MirRawNull))
					{
						return true;
					}

					return false;
				}

				if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerComparison)
				{
					return binary.Type.Equals(TypeSymbol.Bool.Identity) && left.Type.Equals(binary.PointerType)
						&& body.StorageShapes.GetValueOrDefault(right.Type) is HirRawPointerShape
						&& binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">="
						&& (left is not MirRawNull && right is not MirRawNull || binary.Operator is "==" or "!=")
						&& !(left is MirRawNull && right is MirRawNull);
				}

				if (!binary.Type.Equals(binary.PointerType) || pointer.Element.Equals(TypeSymbol.Void.Identity))
					return false;

				return binary.Builtin switch
				{
					BuiltinBinaryOperatorKind.RawPointerAdd => binary.Operator == "+" && left.Type.Equals(binary.PointerType) && ScalarPrimitiveFacts.IsInteger(right.Type),
					BuiltinBinaryOperatorKind.RawPointerSubtract => binary.Operator == "-" && left.Type.Equals(binary.PointerType) && ScalarPrimitiveFacts.IsInteger(right.Type),
					BuiltinBinaryOperatorKind.RawPointerAddReversed => binary.Operator == "+" && right.Type.Equals(binary.PointerType) && ScalarPrimitiveFacts.IsInteger(left.Type),
					_ => false
				};
			}

			// Signature parameter arrays are independently frozen in the parent and generated body.
			// Compare their semantic contents, not the backing ImmutableArray identity.
			bool VerifyThunk(TypeIdentity type, HirSignature target, MirBody thunk, HirOrigin origin, bool bound,
				MirCallableAbiDescriptor? descriptor)
			{
				if (body.StorageShapes.GetValueOrDefault(type) is not HirDelegateShape { NativeAbi: null } shape
					|| descriptor is null
					|| !MirDelegatePlanValidator.MatchesFormationShape(descriptor, shape, target, bound, closure: false)
					|| target.Callable.IsDependent || !ReferenceEquals(target.Callable.Universe, body.Signature.Callable.Universe)
					|| ReferenceEquals(thunk.Revision, body.Revision) || ReferenceEquals(thunk.SourceRevision, body.SourceRevision)
					|| thunk.GraphState != MirGraphState.Verified
					|| !ReferenceEquals(thunk.Signature.Callable.Universe, body.Signature.Callable.Universe)
					|| thunk.ForwardingThunk is not { } forwarding || !forwarding.DelegateType.Equals(type)
					|| !forwarding.Target.Callable.Equals(target.Callable) || !forwarding.Target.ReturnType.Equals(target.ReturnType)
					|| !forwarding.Target.Parameters.SequenceEqual(target.Parameters) || forwarding.ContextReceiver.HasValue != bound
					|| thunk.Scopes.IsDefaultOrEmpty
					|| !HirOrigin.IsGeneratedFrom(thunk.Scopes[0].Origin, origin,
						HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter) || !IsValid(thunk))
				{
					return false;
				}

				if (bound && target.Parameters.IsDefaultOrEmpty)
					return false;

				return MirTypeContracts.MatchesDelegateSignature(shape, bound ? target with { Parameters = target.Parameters.RemoveAt(0) } : target);
			}

			// <summary>
			// Checks a bound method delegate thunk, receiver plan and receiver type.
			// </summary>
			bool VerifyBoundMethod(MirBoundMethodDelegate method, int use)
			{
				return VerifyThunk(method.Type, method.Target, method.Thunk, method.Origin, true, method.CallableAbi)
					&& method.ReceiverPlan is { } receiverPlan
					&& Value(method.Receiver, use) is MirBorrow { IsMutable: false } receiver
					&& MirDelegatePlanValidator.IsValidReceiver(receiverPlan, receiver)
					&& !method.Target.Parameters.IsEmpty
					&& method.Target.Parameters[0] is { PassingMode: HirPassingMode.ReadOnlyReference, Default: null } parameter
					&& parameter.Type.Equals(receiver.Type);
			}

			// <summary>
			// Checks a lambda delegate shape, environment, captures and child body.
			// </summary>
			bool VerifyLambda(MirLambda lambda, int use)
			{
				var child = lambda.Implementation;
				if (body.StorageShapes.GetValueOrDefault(lambda.Type) is not HirDelegateShape { NativeAbi: null } shape
					|| lambda.CallableAbi is not { } descriptor
					|| !MirDelegatePlanValidator.MatchesFormationShape(descriptor, shape, child.Signature, bound: false, closure: true)
					|| lambda.Environment is not { } environment || environment.OwnerScope != block.Scope
					|| !MirDelegatePlanValidator.IsValidEnvironment(environment, body, child.CaptureSlots, body.StorageShapes)
					|| !HirOrigin.IsGeneratedFrom(child.LambdaOrigin, lambda.Origin,
						HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody) || ReferenceEquals(child.Revision, body.Revision)
					|| ReferenceEquals(child.SourceRevision, body.SourceRevision)
					|| child.GraphState != MirGraphState.Verified
					|| !ReferenceEquals(child.Signature.Callable.Universe, body.Signature.Callable.Universe)
					|| !MirTypeContracts.MatchesDelegateSignature(shape, child.Signature)
					|| lambda.Captures.IsDefault || child.CaptureSlots.IsDefault || lambda.Captures.Length != child.CaptureSlots.Length
					|| environment.Captures.Length != child.CaptureSlots.Length || !IsValid(child))
				{
					return false;
				}

				MirValueId? previous = null;
				for (var index = 0; index < lambda.Captures.Length; index++)
				{
					var id = lambda.Captures[index];
					var slot = child.CaptureSlots[index];
					var capturePlan = environment.Captures[index];
					if (!MirDelegatePlanValidator.IsValidCapture(capturePlan, slot, body.StorageShapes)
						|| Value(id, use) is not { } captured || !HirCopyableCallValue.SupportsCaptureStorage(slot.Type, body.StorageShapes)
						|| previous is { } earlier && !Before(earlier, id))
					{
						return false;
					}

					if (slot.Mode == LambdaCaptureMode.Ref)
					{
						if (captured is not MirBorrow { IsMutable: false }
							|| !captured.Type.MatchesReference(slot.Type, false))
						{
							return false;
						}
					}
					else if (capturePlan.MovesOwner && IsOwned(slot.Type))
					{
						if (captured is not MirStageMove move || !move.Type.Equals(slot.Type)
							|| captured.Origin != lambda.Origin)
						{
							return false;
						}
					}
					else if (captured is not MirRead read || Place(read.Place, use) is not MirLocalAddress
						|| !captured.Type.Equals(slot.Type))
					{
						return false;
					}

					previous = id;
				}

				return true;
			}

			// <summary>
			// Checks a delegate invoke selection, callable storage and arguments.
			// </summary>
			bool VerifyDelegateInvoke(MirDelegateInvoke call, int use)
			{
				var selection = call.Selection;
				if (!MirTypeContracts.SupportsDelegateCall(selection, body.StorageShapes)
					|| !call.Type.Equals(selection.Signature.ReturnType)
					|| Value(call.Callable, use) is not { } callable || callable.Origin != call.Origin
					|| !callable.Type.Equals(selection.Signature.Callable)
					|| body.StorageShapes.GetValueOrDefault(callable.Type) is not HirDelegateShape shape
					|| !Equals(shape.NativeAbi, call.NativeAbi) || selection.IsNative && !allowsUnsafe
					|| call.CallableAbi is not { } descriptor
					|| !(selection.IsNative
						? call.NativeAbi is { } nativeAbi
							&& MirDelegatePlanValidator.IsValidNativeDescriptor(descriptor, selection.Signature, nativeAbi)
						: MirDelegatePlanValidator.IsValidSafeInvokeDescriptor(descriptor, selection.Signature))
					|| call.Arguments.IsDefault || call.Arguments.Any(argument => !Before(call.Callable, argument)))
				{
					return false;
				}

				// The projected callable is already guarded by its exact Some
				// edge. It is not a local/global delegate storage read.
				if (callable is MirOptionPayload)
					return !selection.IsNative && selection.DelegateGlobal is null
						&& VerifyArguments(selection, call.Arguments, use, null);

				if (callable is not MirRead read)
					return false;

				if (selection.DelegateGlobal is { } global)
				{
					if (Place(read.Place, use) is not MirGlobalAddress address || !address.Global.Equals(global.Identity)
						|| !Equals(body.GlobalStorage.GetValueOrDefault(global.Identity), global))
					{
						return false;
					}
				}
				else if (Place(read.Place, use) is not (MirLocalAddress or MirFieldAddress))
				{
					return false;
				}

				return VerifyArguments(selection, call.Arguments, use, null);
			}

			// <summary>
			// Checks a native invoke selection, arguments, defaults and variadic conversions.
			// </summary>
			bool VerifyNativeInvoke(MirNativeInvoke call, int use)
			{
				var selection = call.Selection;
				var signature = selection.Signature;
				if (!MirTypeContracts.SupportsNativeCall(selection, body.StorageShapes)
					|| !selection.IsSafeExportCall && !selection.IsSafeNativeImport && !selection.IsSafeStandaloneExtern && !allowsUnsafe
					|| !ReferenceEquals(signature.Callable.Universe, body.Signature.Callable.Universe)
					|| !call.Type.Equals(signature.ReturnType) || call.Arguments.IsDefault || call.Arguments.Length != selection.Arguments.Length
					|| call.VariadicConversions.IsDefault || call.VariadicConversions.Length != call.Arguments.Length - signature.Parameters.Length
					|| !call.Abi.MatchesNativeSourceSignature(signature.ReturnType, signature.Parameters.Select(parameter => parameter.Type), selection.IsVariadic))
				{
					return false;
				}

				MirValueId? previous = null;
				for (var ordinal = 0; ordinal < call.Arguments.Length; ordinal++)
				{
					var id = call.Arguments[ordinal];
					var argument = selection.Arguments[ordinal];
					if (Value(id, use) is not { } value || value.Origin != argument.Origin || previous is { } earlier && !Before(earlier, id))
						return false;

					if (ordinal >= signature.Parameters.Length)
					{
						if (argument.Conversion is not { Kind: CallArgumentConversionKind.Variadic, Source: { } source, Target: null }
							|| !value.Type.Equals(source) || !ScalarPrimitiveFacts.IsScalar(source) && !source.Equals(TypeSymbol.String.Identity) || value is MirDefaultConstant
							|| call.VariadicConversions[ordinal - signature.Parameters.Length] != AbiPlanService.GetVariadicScalarConversion(source))
						{
							return false;
						}
					}
					else if (!value.Type.Equals(argument.ParameterType) || (value is MirDefaultConstant) != (argument.Default is not null)
						|| argument.Default is { } defaultValue && (value is not MirDefaultConstant literal || literal.Value != defaultValue))
					{
						return false;
					}

					previous = id;
				}

				return true;
			}

			// <summary>
			// Checks inline assembly operands, constraints, outputs and result type.
			// </summary>
			bool VerifyAssembly(MirInlineAsm assembly, int use)
			{
				if (assembly.Template is null || assembly.Operands.IsDefault || assembly.Clobbers.IsDefault
					|| (assembly.Options & ~(AsmOptions.Volatile | AsmOptions.AlignStack | AsmOptions.Intel)) != 0
					|| !assembly.Clobbers.All(InlineAsmValidator.IsValidClobber))
				{
					return false;
				}

				var outputs = 0;
				MirValueId? previous = null;
				foreach (var operand in assembly.Operands)
				{
					if (!ScalarPrimitiveFacts.IsScalar(operand.Type) || !InlineAsmValidator.IsValidConstraint(operand.Constraint))
						return false;

					if (operand.Constraint.StartsWith('='))
					{
						if (operand.Input is not null || operand.Output is not { } output || !LocalAvailable(output, use)
							|| GetLocal(output) is not { IsHeapAllocated: false } slot || !slot.Type.Equals(operand.Type)
							|| !assembly.Type.Equals(operand.Type) || ++outputs != 1)
						{
							return false;
						}
					}
					else
					{
						if (operand.Output is not null || operand.Input is not { } input || Value(input, use) is not { } value
							|| !value.Type.Equals(operand.Type) || previous is { } earlier && !Before(earlier, input))
						{
							return false;
						}

						previous = input;
					}
				}

				return (outputs == 0) == assembly.Type.Equals(TypeSymbol.Void.Identity);
			}

			// <summary>
			// Checks an invoke call selection, receiver and arguments.
			// </summary>
			bool VerifyCall(MirInvoke call, int use)
			{
				var selection = call.Selection;
				if (!MirTypeContracts.SupportsCall(selection, body.StorageShapes) || selection.Signature.Callable.IsDependent
					|| !ReferenceEquals(selection.Signature.Callable.Universe, body.Signature.Callable.Universe)
					|| (selection.Receiver is not null) != call.Receiver.HasValue
					|| selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination)
				{
					return false;
				}

				var delegation = selection.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination;
				if (delegation ? !body.HasDelegation || !Equals(body.ConstructorOwner, selection.Signature.ReturnType)
						|| !call.Type.Equals(TypeSymbol.Void.Identity)
					: !call.Type.Equals(selection.Signature.ReturnType))
				{
					return false;
				}

				if (call.Receiver is { } receiverId && (Place(receiverId, use) is not { } receiverPlace
					|| selection.Receiver is not { } receiver || receiver.Origin != call.Origin
					|| receiverPlace.Origin != call.Origin
					|| !receiver.ParameterType.MatchesReference(receiverPlace.Type, receiver.PassingMode == HirPassingMode.MutableReference)
					|| receiver.PassingMode == HirPassingMode.MutableReference && !receiverPlace.IsWritable
						&& !(receiverPlace is MirLocalAddress projectionLocal
							&& GetLocal(projectionLocal.Local) is { AllowsProjectionWrite: true })
					|| receiver.Source.UsesConstraintWitness && receiver.Source.ConstraintWitnesses.Any(witness => !witness.Subject.Equals(receiverPlace.Type))
					|| !MatchesReceiver(receiverPlace, receiver.Source, use)))
				{
					return false;
				}

				return VerifyArguments(selection, call.Arguments, use, call.Receiver);
			}

			// <summary>
			// Checks the evaluated receiver place against its selected receiver source.
			// </summary>
			bool MatchesReceiver(MirPlaceInstruction place, HirReceiverSource source, int use)
			{
				if (source.ReceiverField is { } field)
				{
					return source.Kind == HirReceiverKind.ExplicitValue && place is MirFieldAddress projection
						&& projection.Type.Equals(field.Type) && projection.FieldOrdinal == field.Ordinal
						&& Place(projection.Receiver, use) is MirDereferenceAddress owner && owner.Type.Equals(field.Owner)
						&& ReceiverSlot(owner, use) is { } slot && slot.Local == body.Receiver;
				}

				if (place is MirGlobalAddress global)
				{
					return source.Kind == HirReceiverKind.ExplicitValue && source.StoragePath is { } globalPath
						&& body.GlobalStorage.TryGetValue(global.Global, out var storage)
						&& global.Type.Equals(source.Type) && global.IsWritable == source.IsMutable
						&& (string.Equals(storage.QualifiedName, globalPath, StringComparison.Ordinal)
							|| storage.QualifiedName.EndsWith("." + globalPath, StringComparison.Ordinal));
				}

				var local = place is MirDereferenceAddress dereference ? ReceiverSlot(dereference, use) : place as MirLocalAddress;
				if (local is null)
					return false;

				return source.Kind switch
				{
					HirReceiverKind.ExplicitValue => local.Type.Equals(source.Type)
						&& ((place is MirDereferenceAddress ? place.IsWritable : local.IsWritable) == source.IsMutable
							|| (source.IsMutable == true && place is MirLocalAddress && GetLocal(local.Local) is { AllowsProjectionWrite: true })),
					HirReceiverKind.ImplicitThis => place is MirDereferenceAddress && local.Local == body.Receiver
						&& local.Type.Equals(source.Type) && source.StoragePath == "this" && place.IsWritable == source.IsMutable,
					HirReceiverKind.DelegatingDestination => place is MirDereferenceAddress && local.Local == body.Receiver
						&& place.IsWritable && place.Type.Equals(source.Type) && Equals(body.ConstructorOwner, place.Type),
					_ => false
				};
			}

			// <summary>
			// Resolves a dereference to its direct local receiver slot.
			// </summary>
			MirLocalAddress? ReceiverSlot(MirDereferenceAddress dereference, int use)
			{
				return Value(dereference.Reference, use) is MirRead read
					&& Place(read.Place, use) is MirLocalAddress local && local.Origin == dereference.Origin
					&& read.Origin == dereference.Origin ? local : null;
			}

			// <summary>
			// Checks an intrinsic selection, arguments and terminal placement.
			// </summary>
			bool VerifyIntrinsic(MirIntrinsic intrinsic, int use)
			{
				if (intrinsic.Selection.Intrinsic is not { } selected
					|| !intrinsic.Type.Equals(intrinsic.Selection.Signature.ReturnType)
					|| !ReferenceEquals(intrinsic.Selection.Signature.Callable.Universe, body.Signature.Callable.Universe))
				{
					return false;
				}

				if (MirIntrinsicContract.IsClosedOperation(selected.Operation))
					return selected.Matches(intrinsic.Selection) && VerifyArguments(intrinsic.Selection, intrinsic.Arguments, use, null);

				if (!MirIntrinsicContract.IsNonReturning(selected.Operation) || !intrinsic.Type.Equals(TypeSymbol.Void.Identity)
					|| !intrinsic.Selection.Signature.Parameters.IsEmpty || !intrinsic.Selection.Arguments.IsEmpty
					|| intrinsic.Selection.WrittenArgumentCount != 0 || !intrinsic.Arguments.IsEmpty)
				{
					return false;
				}

				var trap = body.Blocks[block.Id.Ordinal].Terminator is MirTrap
					&& !MirControlFlow.Successors(body.Blocks[block.Id.Ordinal].Terminator).Any();
				return trap && use == block.Instructions.Length - 1;
			}

			bool VerifyArguments(HirCallSelection selection, ImmutableArray<MirValueId> arguments,
				int use, MirPlaceId? receiver)
			{
				if (arguments.IsDefault || arguments.Length != selection.Arguments.Length)
					return false;

				MirValueId? previous = receiver is { } captured ? new MirValueId(captured.Block, captured.Ordinal) : null;
				for (var index = 0; index < arguments.Length; index++)
				{
					var id = arguments[index];
					var argument = selection.Arguments[index];
					if (previous is { } earlier && !Before(earlier, id) || Value(id, use) is not { } actual
						|| !actual.Type.Equals(argument.ParameterType) || actual.Origin != argument.Origin
						|| (actual is MirDefaultConstant) != (argument.Default is not null)
						|| argument.Default is { } defaultValue && (actual is not MirDefaultConstant literal
							|| literal.Value != defaultValue || literal.Origin != argument.Origin))
					{
						return false;
					}

					previous = id;
				}

				return true;
			}

		}

		// <summary>
		// Checks whether an integer constant fits its declared bit width.
		// </summary>
		bool IsIntegerConstant(MirIntegerConstant constant)
		{
			var width = ScalarPrimitiveFacts.IntegerWidth(constant.Type, body.NativeIntegerBits);
			if (width == 0)
				return false;

			if (ScalarPrimitiveFacts.IsSignedInteger(constant.Type))
			{
				width--;
			}

			return width == 64 || constant.Value <= (1UL << width);
		}
	}

	/// <summary>
	/// Checks every staged move reaching a replacement, after verifying
	/// all operand references and edges. Joins and suspended cleanup
	/// continuations do not erase the original source place.
	/// </summary>
	private static bool VerifyReplacementSources(MirBody body, MirControlFlow flow)
	{
		var replacements = body.Blocks
			.SelectMany(block => block.Instructions)
			.OfType<MirBeginReplacement>();
		foreach (var replacement in replacements)
		{
			var pending = new Stack<MirValueId>();
			var visited = new HashSet<MirValueId>();
			pending.Push(replacement.Staged);
			while (pending.TryPop(out var value))
			{
				if (!visited.Add(value))
					continue;

				switch (Instruction(value.Block, value.Ordinal))
				{
					case MirStageMove move:
						if (!MirDirectPlace.AreStaticallyDisjoint(body, replacement.Destination, move.Source))
							return false;

						break;

					case MirBlockParameter:
						foreach (var predecessor in flow.Predecessors(value.Block))
						{
							foreach (var edge in MirControlFlow.Successors(body.Blocks[predecessor.Ordinal].Terminator))
							{
								if (edge.Target == value.Block)
								{
									pending.Push(edge.Arguments[value.Ordinal]);
								}
							}
						}

						break;

					case MirCleanupValue resumed:
						if (body.Blocks[resumed.Invocation.Ordinal].Terminator is not MirEnterCleanup { Staged: { } staged })
							return false;

						pending.Push(staged);

						break;
				}
			}
		}

		return true;

		// <summary>
		// Returns the instruction defined at a block identity and ordinal.
		// </summary>
		MirInstruction Instruction(MirBlockId block, int ordinal)
		{
			return body.Blocks[block.Ordinal].Instructions[ordinal];
		}
	}
}
