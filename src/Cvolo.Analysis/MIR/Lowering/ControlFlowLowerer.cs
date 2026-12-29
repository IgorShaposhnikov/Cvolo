using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lowers explicit structured control flow, scopes, exits and cleanup
/// continuations into typed MIR edges and terminators.
/// </summary>
internal sealed partial class BodyLowerer
{
	/// <summary>
	/// Lowers one structured HIR region, registers dynamic defer actions and discharges frame exits.
	/// </summary>
	private MirValueId? LowerRegion(HirRegion region, TryFrame? attempt = null, HirOperationId? result = null)
	{
		var frame = new ExitFrame(region.Id);
		_exitFrames.Add(frame);

		if (_dynamicDefers.TryGetValue(region.Id, out var candidates))
		{
			var useCount = candidates.Count == 1 && candidates[0].Defer.Captures.IsEmpty;

			foreach (var (defer, _) in candidates)
			{
				var action = CreateCleanup(defer.Action, defer.Scope, defer.Id, defer.Origin, isCounted: useCount, isStacked: !useCount);
				frame.Actions.Add(action);
				_dynamicActions.Add(defer.Id, action);
			}
		}

		foreach (var id in region.Statements)
		{
			var operation = _source.GetOperation(id);

			if (_builder.Current is null)
			{
				throw new UnsupportedOperation(operation.Origin, "Unreachable statement lowering is not supported in this slice.");
			}

			switch (operation)
			{
				case HirDeclaration declaration:
					LowerDeclaration(declaration);
					break;

				case HirHeapDeclaration allocation:
					LowerHeapDeclaration(allocation);
					break;

				case HirAssignment assignment:
					LowerAssignment(assignment);
					break;

				case HirCompoundAssignment compound:
					LowerCompound(compound);
					break;

				case HirOwnedReplace replacement:
					LowerReplacement(replacement);
					break;

				case HirOwnedExternalStore externalStore:
					LowerOwnedExternalStore(externalStore);
					break;

				case HirUnionStore store:
					LowerUnionStore(store);
					break;

				case HirConsoleFormat formatting:
					LowerConsoleFormat(formatting);
					break;

				case HirFormatterWrite write:
					LowerFormatterWrite(write);
					break;

				case HirExpressionStatement statement:
					LowerDiscard(statement.Value);
					break;

				case HirDiscard discard:
					LowerDiscard(discard.Value);
					break;

				case HirCatchDiscard discardedCatch:
					LowerCatchDiscard(discardedCatch);
					break;

				case HirReturn returned:
					LowerReturn(returned);
					break;

				case HirDefer defer:
					RegisterDefer(defer, region.Id);
					break;

				case HirTry attemptRegion:
					LowerTry(attemptRegion, region.Id);
					break;

				case HirTryStep step when attempt is not null:
					LowerTryStep(step, attempt);
					break;

				case HirIf conditional:
					LowerIf(conditional, region.Id);
					break;

				case HirSwitch dispatch:
					LowerSwitch(dispatch, region.Id);
					break;

				case HirWhile loop:
					LowerWhile(loop, region.Id);
					break;

				case HirFor loop:
					LowerFor(loop, region.Id);
					break;

				case HirForeach loop:
					LowerForeach(loop, region.Id);
					break;

				case HirJump jump:
					LowerJump(jump);
					break;

				case HirBlock block:
					LowerBlock(block, region.Id);
					break;

				default:
					throw Unsupported(operation);
			}
		}

		MirValueId? staged = null;

		if (_builder.Current is not null)
		{
			if (result is { } value)
			{
				staged = LowerValue(value);
			}

			var type = result is { } operand ? ((HirValue)_source.GetOperation(operand)).Type : null;
			staged = RouteThroughCleanups(
				frame.Actions
					.AsEnumerable()
					.Reverse(),
				region.Origin,
				staged,
				type);
		}

		_exitFrames.RemoveAt(_exitFrames.Count - 1);

		foreach (var action in frame.Actions)
		{
			FinishCleanup(action);
		}

		return staged;
	}

	/// <summary>
	/// Stages a return before the first exit action. Each nested lexical
	/// frame is discharged from inside out, preserving the actual value
	/// rather than reading its original source after cleanup.
	/// </summary>
	private void LowerReturn(HirReturn returned)
	{
		if (_cleanupDepth != 0)
			throw Unsupported(returned);

		MirValueId? value = returned.Value is { } operand ? LowerValue(operand) : null;
		var actions = _exitFrames
			.AsEnumerable()
			.Reverse()
			.SelectMany(frame => frame.Actions
				.AsEnumerable()
				.Reverse());
		value = RouteThroughCleanups(actions, returned.Origin, value, value.HasValue ? _source.Signature.ReturnType : null, returned.Id);

		if (_builder.Current is not null)
		{
			var transferredBackings = ImmutableArray.CreateBuilder<MirPlaceId>(returned.TransferredBackings.Length);

			foreach (var backing in returned.TransferredBackings)
			{
				if (!_heapReservations.TryGetValue(backing, out var reservation))
					throw Unsupported(returned);

				transferredBackings.Add(reservation);
			}

			_builder.Terminate(new MirReturn(returned.Origin, value, _builder.ExitPath())
			{
				TransferredBackings = transferredBackings.MoveToImmutable(),
				HasExactBackingSelection = returned.HasExactBackingSelection,
				SourceReturn = returned.Id
			});
		}
	}

	/// <summary>
	/// A targeted action belongs to the selected enclosing activation.
	/// A cross-scope scalar capture is admissible only through an ordered
	/// registration stack whose snapshot lifetime is independent of the child.
	/// </summary>
	private void RegisterDefer(HirDefer defer, HirRegionId scope)
	{
		if (_cleanupDepth != 0)
		{
			throw Unsupported(defer);
		}

		if (defer.Scope != scope)
		{
			if (!defer.IsTargeted)
				throw Unsupported(defer);

			if (!defer.Captures.IsEmpty && !_dynamicActions.ContainsKey(defer.Id))
				throw Unsupported(defer);
		}

		var frame = _exitFrames.LastOrDefault(candidate => candidate.Scope == defer.Scope);
		if (frame is null)
			throw Unsupported(defer);

		if (!_dynamicActions.TryGetValue(defer.Id, out var action))
		{
			if (!defer.OwnerCaptures.IsEmpty)
				throw Unsupported(defer);

			action = CreateCleanup(defer.Action, defer.Scope, defer.Id, defer.Origin);
			frame.Actions.Add(action);
		}

		var snapshots = ImmutableArray.CreateBuilder<MirDeferSnapshot>();

		foreach (var capture in defer.Captures)
		{
			var local = _source.Locals[capture.Ordinal];
			var transfer = defer.OwnerCaptures.SingleOrDefault(candidate => candidate.Source == capture);
			if (transfer is null && !ScalarPrimitiveFacts.IsScalar(local.Type))
				continue;

			var address = _builder.AppendPlace(new MirLocalAddress(defer.Origin, local.Type, false, capture));
			MirValueId value;

			if (transfer is null)
			{
				value = _builder.AppendValue(new MirRead(defer.Origin, local.Type, address));
			}
			else
			{
				var arrayState = _source.StorageShapes.GetValueOrDefault(local.Type) is HirArrayShape array
					? new OwnershipArrayStatePlan(array.Type, array.Element, array.Extent)
					: null;
				value = _builder.AppendValue(new MirStageMove(defer.Origin, local.Type, address, false) { ArrayState = arrayState });
			}

			snapshots.Add(new MirDeferSnapshot(capture, value)
			{
				Destination = transfer?.Destination,
				FieldStateCount = transfer is null ? 0 : HirDeferOwnerCapture.GetFieldStateCount(local.Type, _source.StorageShapes)
			});
		}

		_builder.Append(new MirDeferRegister(defer.Origin, defer.Id, action.Plan.Scope, defer.Captures)
		{
			Snapshots = snapshots.ToImmutable()
		});
	}

	/// <summary>
	/// Creates and registers one cleanup action region with its entry block and activation flags.
	/// </summary>
	private CleanupAction CreateCleanup(HirRegion region, HirRegionId owner, HirOperationId? registration, HirOrigin origin, bool isCounted = false, bool isStacked = false)
	{
		_builder.AddScope(region, owner);
		var plan = new MirCleanupAction(region.Id, _builder.CreateBlock(region.Id), registration, origin) { IsCounted = isCounted, IsStacked = isStacked };
		_builder.AddCleanupAction(plan);

		return new CleanupAction(region, owner, plan);
	}

	/// <summary>
	/// Connects each actual exit to the shared action graph, in logical
	/// order. Its continuation carries the original staged value through
	/// the action, if any. The shared body is lowered on first invocation
	/// so a nonreturning action never manufactures a normal continuation.
	/// </summary>
	private MirValueId? RouteThroughCleanups(IEnumerable<CleanupAction> actions, HirOrigin origin, MirValueId? staged, TypeIdentity? type, HirOperationId? transfer = null)
	{
		if (staged.HasValue != (type is not null))
			throw new InvalidOperationException("Cleanup continuation requires an exact staged type.");

		var ordered = actions.ToArray();
		var stacks = ordered
			.Where(action => action.Plan.IsStacked)
			.ToLookup(action => action.Owner);
		var drained = new HashSet<HirRegionId>();
		var ordinal = 0;

		foreach (var action in ordered)
		{
			if (action.Plan.IsStacked)
			{
				if (!drained.Contains(action.Owner))
				{
					drained.Add(action.Owner);
					staged = DrainStackedActions(action.Owner, stacks[action.Owner], origin, staged, type, NextBoundary());
				}

				continue;
			}

			if (action.Plan.IsCounted)
			{
				staged = DrainCountedAction(action, origin, staged, type, NextBoundary());

				continue;
			}

			PrepareCleanup(action);
			var invocation = _builder.Current ?? throw new InvalidOperationException("Cleanup invocation requires an open block.");
			var entry = _builder.Edge(action.Plan.Entry) with { CleanupBoundary = NextBoundary() };
			_builder.Terminate(new MirEnterCleanup(origin, action.Plan.Scope, entry, staged));

			if (action.Resume is null)
				return null;

			var continuation = _builder.CreateBlock(action.Owner);
			action.Routes.Add((invocation, continuation));
			_builder.SelectBlock(continuation);

			if (type is not null)
			{
				staged = _builder.AppendValue(new MirCleanupValue(origin, type, invocation));
			}
		}

		return staged;

		// <summary>
		// Creates the next cleanup boundary ordinal for the routed transfer, if any.
		// </summary>
		MirCleanupBoundary? NextBoundary()
		{
			if (transfer is not { } site)
				return null;

			return new MirCleanupBoundary(site, ordinal++);
		}
	}

	/// <summary>
	/// A counted drain carries the already staged continuation through
	/// every invocation. No return expression or action registration is
	/// evaluated again. The empty edge alone completes the drain.
	/// </summary>
	private MirValueId? DrainCountedAction(CleanupAction action, HirOrigin origin, MirValueId? staged, TypeIdentity? type, MirCleanupBoundary? boundary)
	{
		PrepareCleanup(action);
		var check = _builder.CreateBlock(action.Owner);
		var invoke = _builder.CreateBlock(action.Owner);
		var done = _builder.CreateBlock(action.Owner);
		Goto(origin, check, staged, boundary: boundary);

		_builder.SelectBlock(check);
		MirValueId? parameter = AppendCleanupBlockParameter(origin, type);
		var empty = _builder.Edge(done);

		if (parameter is { } value)
		{
			empty = empty with { Arguments = [value] };
		}

		_builder.Terminate(new MirDeferPending(origin, action.Plan.Scope, _builder.Edge(invoke), empty));
		_builder.SelectBlock(invoke);
		_builder.Terminate(new MirEnterCleanup(origin, action.Plan.Scope, _builder.Edge(action.Plan.Entry), parameter));

		if (action.Resume is not null)
		{
			var resume = _builder.CreateBlock(action.Owner);
			action.Routes.Add((invoke, resume));
			_builder.SelectBlock(resume);
			MirValueId? returned = AppendCleanupContinuationValue(origin, type, invoke);
			Goto(origin, check, returned);
		}

		_builder.SelectBlock(done);

		return AppendCleanupBlockParameter(origin, type);
	}

	/// <summary>
	/// All actions of the owner share one dispatch loop. A successful
	/// invocation returns to the same dispatch with the staged value;
	/// only the empty stack permits the owner exit to continue.
	/// </summary>
	private MirValueId? DrainStackedActions(HirRegionId owner, IEnumerable<CleanupAction> actions, HirOrigin origin, MirValueId? staged, TypeIdentity? type, MirCleanupBoundary? boundary)
	{
		var check = _builder.CreateBlock(owner);
		var done = _builder.CreateBlock(owner);
		var routes = new List<(CleanupAction Action, MirBlockId Invoke)>();

		foreach (var action in actions)
		{
			routes.Add((action, _builder.CreateBlock(owner)));
		}

		foreach (var (action, _) in routes)
		{
			PrepareCleanup(action);
		}

		Goto(origin, check, staged, boundary: boundary);

		_builder.SelectBlock(check);
		MirValueId? parameter = AppendCleanupBlockParameter(origin, type);
		var empty = _builder.Edge(done);

		if (parameter is { } value)
		{
			empty = empty with { Arguments = [value] };
		}

		var arms = ImmutableArray.CreateBuilder<MirDeferDispatchArm>();

		foreach (var route in routes)
		{
			arms.Add(new MirDeferDispatchArm(route.Action.Plan.Scope, _builder.Edge(route.Invoke)));
		}

		_builder.Terminate(new MirDeferDispatch(origin, owner, arms.ToImmutable(), empty));

		foreach (var (action, invoke) in routes)
		{
			_builder.SelectBlock(invoke);
			_builder.Terminate(new MirEnterCleanup(origin, action.Plan.Scope, _builder.Edge(action.Plan.Entry), parameter));

			if (action.Resume is null)
				continue;

			var resume = _builder.CreateBlock(owner);
			action.Routes.Add((invoke, resume));
			_builder.SelectBlock(resume);
			MirValueId? returned = AppendCleanupContinuationValue(origin, type, invoke);
			Goto(origin, check, returned);
		}

		_builder.SelectBlock(done);

		return AppendCleanupBlockParameter(origin, type);
	}

	/// <summary>
	/// Lower the action exactly once, retaining its open normal exit only
	/// if one exists. Invocation sites do not execute the action inline.
	/// </summary>
	private void PrepareCleanup(CleanupAction action)
	{
		if (action.Prepared)
			return;

		var previous = _builder.Current;
		_builder.SelectBlock(action.Plan.Entry);
		var previousDefer = _activeDefer;
		_activeDefer = action.Plan.Registration is { } registration ? (HirDefer)_source.GetOperation(registration) : null;
		_cleanupDepth++;

		try
		{
			if (_activeDefer is { } defer)
			{
				foreach (var capture in defer.OwnerCaptures)
				{
					var local = _source.Locals[capture.Destination.Ordinal];
					_builder.Append(new MirStorageBegin(local.Origin, local.Id));
					var ownerValue = _builder.AppendValue(new MirTakeDeferOwner(defer.Origin, local.Type, action.Plan.Scope, capture.Source)
					{
						FieldStateCount = HirDeferOwnerCapture.GetFieldStateCount(local.Type, _source.StorageShapes)
					});
					_builder.Append(new MirInitialize(local.Origin, local.Id, ownerValue));
				}
			}

			LowerRegion(action.Region);
		}
		finally
		{
			_cleanupDepth--;
			_activeDefer = previousDefer;
		}

		action.Resume = _builder.Current;
		action.Prepared = true;

		if (previous is { } continuation)
		{
			_builder.SelectBlock(continuation);
		}
	}

	/// <summary>
	/// Seal the shared normal exit after all invocation routes are known.
	/// A dormant action retains its independently checked body but has
	/// no outgoing invocation route. A nonreturning action has no resume.
	/// </summary>
	private void FinishCleanup(CleanupAction action)
	{
		var previous = _builder.Current;
		PrepareCleanup(action);

		if (action.Resume is not { } resume)
			return;

		_builder.SelectBlock(resume);
		var routes = ImmutableArray.CreateBuilder<MirCleanupRoute>();

		foreach (var route in action.Routes)
		{
			var invocation = route.Invocation;
			var edge = MarkNormalCompletion(_builder.Edge(route.Continuation), action.Region);
			routes.Add(new MirCleanupRoute(invocation, edge));
		}

		_builder.Terminate(new MirResumeCleanup(action.Plan.Origin, action.Plan.Scope, routes.ToImmutable()));

		if (previous is { } continuation)
		{
			_builder.SelectBlock(continuation);
		}
	}

	/// <summary>
	/// Appends and returns the typed block parameter used to carry a cleanup continuation value.
	/// </summary>
	private MirValueId? AppendCleanupBlockParameter(HirOrigin origin, TypeIdentity? type)
	{
		if (type is null)
			return null;

		return _builder.AppendValue(new MirBlockParameter(origin, type));
	}

	/// <summary>
	/// Appends and returns the typed value recovered after a cleanup invocation resumes.
	/// </summary>
	private MirValueId? AppendCleanupContinuationValue(HirOrigin origin, TypeIdentity? type, MirBlockId invocation)
	{
		if (type is null)
			return null;

		return _builder.AppendValue(new MirCleanupValue(origin, type, invocation));
	}

	/// <summary>
	/// Lowers a conditional branch, pattern-subject binding and optional else path into joined MIR blocks.
	/// </summary>
	private void LowerIf(HirIf conditional, HirRegionId scope)
	{
		MirValueId? subject = null;
		HirVariantTest? pattern = null;
		MirValueId condition;

		if (conditional.PatternBinding is not null)
		{
			pattern = (HirVariantTest)_source.GetOperation(conditional.Condition);
			subject = LowerPatternSubject(pattern.Operand, pattern.Union);
			condition = _builder.AppendValue(new MirVariantTest(pattern.Origin, subject.Value, pattern.VariantOrdinal));
		}
		else
		{
			condition = LowerValue(conditional.Condition);
		}

		_builder.AddScope(conditional.Then, scope);
		var thenEntry = _builder.CreateBlock(conditional.Then.Id);

		if (conditional.Else is not { } alternative)
		{
			var join = _builder.CreateBlock(scope);
			_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(thenEntry), _builder.Edge(join)));
			_builder.SelectBlock(thenEntry);
			BindPattern();
			LowerRegion(conditional.Then);

			if (_builder.Current is not null)
			{
				Goto(conditional.Origin, join, completedScope: conditional.Then);
			}

			_builder.SelectBlock(join);

			return;
		}

		_builder.AddScope(alternative, scope);
		var elseEntry = _builder.CreateBlock(alternative.Id);
		_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(thenEntry), _builder.Edge(elseEntry)));

		_builder.SelectBlock(thenEntry);
		BindPattern();
		LowerRegion(conditional.Then);
		var thenExit = _builder.Current;

		_builder.SelectBlock(elseEntry);
		LowerRegion(alternative);
		var elseExit = _builder.Current;
		if (thenExit is null && elseExit is null)
			return;

		var continuation = _builder.CreateBlock(scope);

		if (thenExit is { } thenBlock)
		{
			_builder.SelectBlock(thenBlock);
			Goto(conditional.Origin, continuation, completedScope: conditional.Then);
		}

		if (elseExit is { } elseBlock)
		{
			_builder.SelectBlock(elseBlock);
			Goto(conditional.Origin, continuation, completedScope: alternative);
		}

		_builder.SelectBlock(continuation);

		// <summary>
		// Initializes the pattern binding in the then branch when the condition binds a payload.
		// </summary>
		void BindPattern()
		{
			if (conditional.PatternBinding is { } binding)
			{
				// Pattern and subject are populated together when a pattern binding is present.
				InitializePattern(binding, pattern!.Origin, subject!.Value, pattern.Union, pattern.VariantOrdinal);
			}
		}
	}

	/// <summary>
	/// Validates the pattern subject owner and lowers the checked operand value.
	/// </summary>
	private MirValueId LowerPatternSubject(HirOperationId id, TypeIdentity owner)
	{
		var operand = (HirValue)_source.GetOperation(id);
		if (!Equals(MirTypeContracts.PatternOwner(operand.Type, _source.StorageShapes), owner))
		{
			throw Unsupported(operand);
		}

		return LowerValue(id);
	}

	/// <summary>
	/// Initializes one pattern-bound local from the extracted union payload without copying owned storage.
	/// </summary>
	private void InitializePattern(HirLocalId binding, HirOrigin origin, MirValueId subject, TypeIdentity owner, int variant)
	{
		var local = _source.Locals[binding.Ordinal];
		if (IsOwned(local.Type) && !local.Type.Equals(TypeSymbol.String.Identity))
		{
			throw new UnsupportedOperation(origin, "Pattern cannot copy owning storage.");
		}

		_builder.Append(new MirStorageBegin(origin, binding));
		var payload = _builder.AppendValue(new MirPatternPayload(origin, local.Type, subject, owner, variant));

		if (IsOwned(local.Type))
		{
			payload = _builder.AppendValue(new MirStringClone(origin, payload));
		}

		_builder.Append(new MirInitialize(origin, binding, payload));
	}

	/// <summary>
	/// Lowers an exhaustive switch on the checked subject, including arm bindings and unmatched traps.
	/// </summary>
	private void LowerSwitch(HirSwitch dispatch, HirRegionId scope)
	{
		var subject = LowerPatternSubject(dispatch.Subject, dispatch.SubjectType);
		var target = new JumpTarget(_exitFrames.Count, scope, null);
		var entries = new List<(HirSwitchArm Arm, MirBlockId Entry)>();

		foreach (var arm in dispatch.Arms)
		{
			_builder.AddScope(arm.Body, scope);
			entries.Add((arm, _builder.CreateBlock(arm.Body.Id)));
		}

		var cases = ImmutableArray.CreateBuilder<MirSwitchCase>();

		foreach (var entry in entries)
		{
			if (entry.Arm.VariantOrdinal is not { } variantOrdinal)
				continue;

			cases.Add(new MirSwitchCase(variantOrdinal, _builder.Edge(entry.Entry)));
		}

		var caseArray = cases.ToImmutable();
		var defaults = entries
			.Where(entry => entry.Arm.VariantOrdinal is null)
			.ToArray();
		if (defaults.Length > 1)
		{
			throw Unsupported(dispatch);
		}

		var distinctCaseCount = caseArray
			.Select(item => item.VariantOrdinal)
			.Distinct()
			.Count();
		if (distinctCaseCount != caseArray.Length)
		{
			throw Unsupported(dispatch);
		}

		MirBlockId otherwise;

		if (defaults.Length != 0)
		{
			otherwise = defaults[0].Entry;
		}
		else if (dispatch.TrapUnmatched)
		{
			otherwise = _builder.CreateBlock(scope);
		}
		else
		{
			otherwise = BreakDestination(target);
		}

		_builder.Terminate(new MirSwitch(dispatch.Origin, subject, dispatch.SubjectType, caseArray, _builder.Edge(otherwise), dispatch.TrapUnmatched));

		if (dispatch.TrapUnmatched)
		{
			_builder.SelectBlock(otherwise);
			_builder.Terminate(new MirTrap(dispatch.Origin, MirTrapKind.UnmatchedEnum));
		}

		_jumpTargets.Add(dispatch.Exit, target);

		foreach (var (arm, entry) in entries)
		{
			_builder.SelectBlock(entry);

			if (arm.Binding is { } binding)
			{
				// A bound switch arm always carries its selected variant ordinal.
				InitializePattern(binding, arm.Origin, subject, dispatch.SubjectType, arm.VariantOrdinal!.Value);
			}

			LowerRegion(arm.Body);

			if (_builder.Current is not null)
			{
				Goto(arm.Origin, BreakDestination(target), completedScope: arm.Body);
			}
		}

		_jumpTargets.Remove(dispatch.Exit);

		if (target.Break is { } continuation)
		{
			_builder.SelectBlock(continuation);
		}
	}

	/// <summary>
	/// Lowers a labeled block with a single shared exit for normal completion and breaks
	/// targeting its bound lexical region, including an optional unsafe scope boundary.
	/// </summary>
	private void LowerBlock(HirBlock block, HirRegionId scope)
	{
		_builder.AddScope(block.Body, scope, block.IsUnsafe);
		var entry = _builder.CreateBlock(block.Body.Id);
		Goto(block.Origin, entry);
		_builder.SelectBlock(entry);
		var target = new JumpTarget(_exitFrames.Count, scope, null);

		if (block.IsBreakTarget)
		{
			_jumpTargets.Add(block.Body.Id, target);
		}

		LowerRegion(block.Body);

		if (block.IsBreakTarget)
		{
			_jumpTargets.Remove(block.Body.Id);
		}

		if (_builder.Current is not null)
		{
			Goto(block.Origin, BreakDestination(target), completedScope: block.Body);
		}

		if (target.Break is { } continuation)
		{
			_builder.SelectBlock(continuation);
		}
	}

	/// <summary>
	/// Lowers a while loop into a condition block, body block and shared break continuation.
	/// </summary>
	private void LowerWhile(HirWhile loop, HirRegionId scope)
	{
		_builder.AddScope(loop.Body, scope);
		var test = _builder.CreateBlock(scope);
		var body = _builder.CreateBlock(loop.Body.Id);
		_builder.LabelBlock(body, "whilebody");
		var target = new JumpTarget(_exitFrames.Count, scope, scope) { Continue = test };

		Goto(loop.Origin, test);
		_builder.SelectBlock(test);

		if (_source.GetOperation(loop.Condition) is HirBoolean { Value: true })
		{
			Goto(loop.Origin, body);
		}
		else
		{
			var condition = LowerValue(loop.Condition);
			_builder.Terminate(new MirBranch(loop.Origin, condition, _builder.Edge(body), _builder.Edge(BreakDestination(target))));
		}

		_jumpTargets.Add(loop.Body.Id, target);
		_builder.SelectBlock(body);
		LowerRegion(loop.Body);
		_jumpTargets.Remove(loop.Body.Id);

		if (_builder.Current is not null)
		{
			Goto(loop.Origin, test, completedScope: loop.Body);
		}

		if (target.Break is { } continuation)
		{
			_builder.SelectBlock(continuation);
		}
	}

	/// <summary>
	/// Lowers a for loop with an isolated initializer scope: a continue preserves initializer
	/// storage and reaches the increment, while a break exits the initializer scope.
	/// </summary>
	private void LowerFor(HirFor loop, HirRegionId scope)
	{
		var initializer = _source.GetOperation(loop.Initializer);
		var local = initializer switch
		{
			HirDeclaration declaration => _source.Locals[declaration.Local.Ordinal],
			HirHeapDeclaration heap => _source.Locals[heap.Local.Ordinal],
			_ => throw Unsupported(initializer)
		};
		var cleanup = local.IsHeapAllocated || IsOwned(local.Type)
			? ImmutableArray.Create(local.Id)
			: ImmutableArray<HirLocalId>.Empty;
		var initializerRegion = new HirRegion(loop.InitializerScope, loop.Origin, []) { OwnedCleanup = cleanup };
		_builder.AddScope(initializerRegion, scope);
		_builder.AddScope(loop.Body, loop.InitializerScope);
		var initialization = _builder.CreateBlock(loop.InitializerScope);
		var test = _builder.CreateBlock(loop.InitializerScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, scope, loop.InitializerScope);

		Goto(loop.Origin, initialization);
		_builder.SelectBlock(initialization);

		if (initializer is HirHeapDeclaration allocation)
		{
			LowerHeapDeclaration(allocation);
		}
		else
		{
			LowerDeclaration((HirDeclaration)initializer);
		}

		Goto(loop.Origin, test);

		_builder.SelectBlock(test);

		if (_source.GetOperation(loop.Condition) is HirBoolean { Value: true })
		{
			Goto(loop.Origin, body);
		}
		else
		{
			var condition = LowerValue(loop.Condition);
			var exhausted = MarkNormalCompletion(_builder.Edge(BreakDestination(target)), initializerRegion);
			_builder.Terminate(new MirBranch(loop.Origin, condition, _builder.Edge(body), exhausted));
		}

		_jumpTargets.Add(loop.Body.Id, target);
		_builder.SelectBlock(body);
		LowerRegion(loop.Body);
		_jumpTargets.Remove(loop.Body.Id);

		if (_builder.Current is not null)
		{
			Goto(loop.Origin, ContinueDestination(target), completedScope: loop.Body);
		}

		if (target.Continue is { } increment)
		{
			_builder.SelectBlock(increment);
			var operation = _source.GetOperation(loop.Increment);

			switch (operation)
			{
				case HirAssignment assignment:
					LowerAssignment(assignment);
					break;

				case HirCompoundAssignment compound:
					LowerCompound(compound);
					break;

				case HirOwnedReplace replacement:
					LowerReplacement(replacement);
					break;

				case HirOwnedExternalStore externalStore:
					LowerOwnedExternalStore(externalStore);
					break;

				case HirUnionStore store:
					LowerUnionStore(store);
					break;

				case HirExpressionStatement statement:
					LowerDiscard(statement.Value);
					break;

				case HirDiscard discard:
					LowerDiscard(discard.Value);
					break;

				default:
					throw Unsupported(operation);
			}

			Goto(loop.Origin, test);
		}

		if (target.Break is { } continuation)
		{
			_builder.SelectBlock(continuation);
		}
	}

	/// <summary>
	/// Captures the selected collection place before entering the loop.
	/// The iterator, when present, has a separate lifetime from each item.
	/// Neither the collection nor the selected receiver is re-evaluated
	/// on a continue or a backedge.
	/// </summary>
	private void LowerForeach(HirForeach loop, HirRegionId parent)
	{
		if (loop.CollectionIsStringChars)
		{
			var decodedText = LowerValue(loop.Collection);
			var decodedCleanup = CreateIteratorCleanup(loop);
			_builder.AddScope(new HirRegion(loop.LoopScope, loop.Origin, []) { OwnedCleanup = decodedCleanup }, parent);
			_builder.AddScope(loop.Body, loop.LoopScope);
			var decodedEntry = _builder.CreateBlock(loop.LoopScope);
			Goto(loop.Origin, decodedEntry);
			_builder.SelectBlock(decodedEntry);
			LowerDecodedStringCharsForeach(loop, parent, decodedText);

			return;
		}

		if (loop.CollectionIsValue)
		{
			var viewSource = (HirValue)_source.GetOperation(loop.Collection);
			var viewValue = LowerValue(loop.Collection);

			if (_source.StorageShapes.GetValueOrDefault(viewSource.Type) is not HirSliceShape viewSlice)
			{
				throw Unsupported(loop);
			}

			var viewCleanup = CreateIteratorCleanup(loop);
			_builder.AddScope(new HirRegion(loop.LoopScope, loop.Origin, []) { OwnedCleanup = viewCleanup }, parent);
			_builder.AddScope(loop.Body, loop.LoopScope);
			var viewEntry = _builder.CreateBlock(loop.LoopScope);
			Goto(loop.Origin, viewEntry);
			_builder.SelectBlock(viewEntry);
			LowerSliceForeach(loop, parent, viewValue, viewSlice);

			return;
		}

		var source = (HirPlace)_source.GetOperation(loop.Collection);
		var collection = LowerPlace(loop.Collection);
		var collectionType = source.Type;
		var writable = IsWritableCollectionPlace(source);

		if (_source.StorageShapes.GetValueOrDefault(collectionType) is HirReferenceShape reference)
		{
			var referenceValue = _builder.AppendValue(new MirRead(source.Origin, collectionType, collection));
			collection = _builder.AppendPlace(new MirDereferenceAddress(source.Origin, reference.Referent, reference.IsMutable, referenceValue));
			collectionType = reference.Referent;
			writable = reference.IsMutable;
		}

		var cleanup = CreateIteratorCleanup(loop);
		_builder.AddScope(new HirRegion(loop.LoopScope, loop.Origin, []) { OwnedCleanup = cleanup }, parent);
		_builder.AddScope(loop.Body, loop.LoopScope);
		var entry = _builder.CreateBlock(loop.LoopScope);
		Goto(loop.Origin, entry);
		_builder.SelectBlock(entry);

		if (loop.Selection.Enumerator is { } enumerator)
		{
			LowerStructuralForeach(loop, parent, collection, enumerator);

			return;
		}

		if (_source.StorageShapes.GetValueOrDefault(collectionType) is HirSliceShape slice)
		{
			var sliceValue = _builder.AppendValue(new MirRead(loop.Origin, collectionType, collection));
			LowerSliceForeach(loop, parent, sliceValue, slice);

			return;
		}

		var collectionShape = _source.StorageShapes.GetValueOrDefault(collectionType);
		if (collectionShape is not HirArrayShape array)
		{
			throw Unsupported(loop);
		}

		if (loop.Selection.Extent != array.Extent)
		{
			throw Unsupported(loop);
		}

		if (IsOwned(array.Element))
		{
			throw Unsupported(loop);
		}

		LowerArrayForeach(loop, parent, collection, writable, array);
	}

	/// <summary>
	/// Creates the owned iterator cleanup list for a foreach loop that requires iterator cleanup.
	/// </summary>
	private static ImmutableArray<HirLocalId> CreateIteratorCleanup(HirForeach loop)
	{
		if (!loop.RequiresIteratorCleanup)
			return ImmutableArray<HirLocalId>.Empty;

		if (loop.Iterator is not { } iterator)
			throw new InvalidOperationException("Iterator cleanup requires a selected iterator local.");

		return ImmutableArray.Create(iterator);
	}

	/// <summary>
	/// Checks whether a foreach collection place is writable directly or through its local projection.
	/// </summary>
	private bool IsWritableCollectionPlace(HirPlace source)
	{
		if (source.IsWritable)
			return true;

		if (source is not HirLocalPlace local)
			return false;

		return _source.Locals[local.Local.Ordinal].AllowsProjectionWrite;
	}

	/// <summary>
	/// Sequentially decodes UTF-8 scalars from an immutable string payload.
	/// The induction value is a byte offset; each iteration reads one scalar
	/// and advances by that scalar's encoded width so every byte is visited once.
	/// </summary>
	private void LowerDecodedStringCharsForeach(HirForeach loop, HirRegionId parent, MirValueId text)
	{
		var byteLength = _builder.AppendValue(new MirStringByteLength(loop.Origin, text));
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope);
		var zero = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 0));
		Goto(loop.Origin, test, zero);

		_builder.SelectBlock(test);
		var offset = _builder.AppendValue(new MirBlockParameter(loop.Origin, TypeSymbol.Int.Identity));
		var inBounds = _builder.AppendValue(new MirScalarBinary(loop.Origin, TypeSymbol.Bool.Identity, TypeSymbol.Int.Identity,
			">", BuiltinBinaryOperatorKind.IntegerComparison, byteLength, offset, false));
		_builder.Terminate(new MirBranch(loop.Origin, inBounds, _builder.Edge(body), _builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var decoded = _builder.AppendValue(new MirStringScalarAtOffset(loop.Origin, text, offset));
		_builder.Append(new MirInitialize(loop.Origin, loop.Item, decoded));
		LowerIterationBody(loop, target);

		if (target.Continue is { } advance)
		{
			_builder.SelectBlock(advance);
			var width = _builder.AppendValue(new MirStringScalarWidthAt(loop.Origin, text, offset));
			var next = _builder.AppendValue(new MirScalarBinary(loop.Origin, TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
				"+", BuiltinBinaryOperatorKind.IntegerArithmetic, offset, width, false));
			Goto(loop.Origin, test, next);
		}

		SelectMaterializedBreakBlock(target);
	}

	/// <summary>
	/// Lowers array iteration with one captured collection place and a shared index induction value.
	/// </summary>
	private void LowerArrayForeach(HirForeach loop, HirRegionId parent, MirPlaceId collection, bool writable, HirArrayShape array)
	{
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope);
		var zero = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 0));
		Goto(loop.Origin, test, zero);

		_builder.SelectBlock(test);
		var index = _builder.AppendValue(new MirBlockParameter(loop.Origin, TypeSymbol.Int.Identity));
		_builder.Terminate(new MirArrayIterationBranch(
			loop.Origin,
			collection,
			index,
			array.Extent,
			_builder.Edge(body),
			_builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var element = _builder.AppendPlace(new MirIndexAddress(loop.Origin, array.Element, writable, collection, index, array.Extent));
		var loadedItem = loop.Selection.IsReferenceBinding
			? _builder.AppendValue(new MirBorrow(loop.Origin, loop.Selection.Binding, element, true))
			: _builder.AppendValue(new MirRead(loop.Origin, array.Element, element));
		_builder.Append(new MirInitialize(loop.Origin, loop.Item, loadedItem));
		LowerIterationBody(loop, target);

		if (target.Continue is { } advance)
		{
			_builder.SelectBlock(advance);
			var one = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 1));
			var next = _builder.AppendValue(new MirScalarBinary(loop.Origin, TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
				"+", BuiltinBinaryOperatorKind.IntegerArithmetic, index, one, false));
			Goto(loop.Origin, test, next);
		}

		SelectMaterializedBreakBlock(target);
	}

	/// <summary>
	/// Captures the slice descriptor and its dynamic extent once, then
	/// advances the same induction value on every normal or continue edge.
	/// </summary>
	private void LowerSliceForeach(HirForeach loop, HirRegionId parent, MirValueId slice, HirSliceShape shape)
	{
		var length = _builder.AppendValue(new MirSliceLength(loop.Origin, slice));
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope);
		var zero = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 0));
		Goto(loop.Origin, test, zero);

		_builder.SelectBlock(test);
		var index = _builder.AppendValue(new MirBlockParameter(loop.Origin, TypeSymbol.Int.Identity));
		_builder.Terminate(new MirSliceIterationBranch(
			loop.Origin,
			slice,
			index,
			length,
			_builder.Edge(body),
			_builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var element = _builder.AppendPlace(new MirSliceAddress(loop.Origin, shape.Element, slice, index, length));
		var loadedItem = loop.Selection.IsReferenceBinding
			? _builder.AppendValue(new MirBorrow(loop.Origin, loop.Selection.Binding, element, true))
			: _builder.AppendValue(new MirRead(loop.Origin, shape.Element, element));
		_builder.Append(new MirInitialize(loop.Origin, loop.Item, loadedItem));
		LowerIterationBody(loop, target);

		if (target.Continue is { } advance)
		{
			_builder.SelectBlock(advance);
			var one = _builder.AppendValue(new MirIntegerConstant(loop.Origin, TypeSymbol.Int.Identity, 1));
			var next = _builder.AppendValue(new MirScalarBinary(loop.Origin, TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
				"+", BuiltinBinaryOperatorKind.IntegerArithmetic, index, one, false));
			Goto(loop.Origin, test, next);
		}

		SelectMaterializedBreakBlock(target);
	}

	/// <summary>
	/// Lowers structural iterator foreach using explicit GetEnumerator, MoveNext and Current invocations.
	/// </summary>
	private void LowerStructuralForeach(HirForeach loop, HirRegionId parent, MirPlaceId collection, HirEnumeratorSelection selection)
	{
		// A structural enumerator selection always carries its iterator local in checked HIR.
		var iterator = loop.Iterator!.Value;
		_builder.Append(new MirStorageBegin(loop.Origin, iterator));
		var enumeratorValue = _builder.AppendValue(new MirIteratorInvoke(loop.Origin, selection.GetEnumerator.ReturnType, selection,
			MirIteratorPhase.GetEnumerator, collection, iterator));
		_builder.Append(new MirInitialize(loop.Origin, iterator, enumeratorValue));
		var receiver = _builder.AppendPlace(new MirLocalAddress(loop.Origin, selection.GetEnumerator.ReturnType, true, iterator));
		var test = _builder.CreateBlock(loop.LoopScope);
		var body = _builder.CreateBlock(loop.Body.Id);
		var target = new JumpTarget(_exitFrames.Count, parent, loop.LoopScope) { Continue = test };

		Goto(loop.Origin, test);
		_builder.SelectBlock(test);
		var condition = _builder.AppendValue(new MirIteratorInvoke(loop.Origin, TypeSymbol.Bool.Identity, selection,
			MirIteratorPhase.MoveNext, receiver, iterator));
		_builder.Terminate(new MirBranch(loop.Origin, condition, _builder.Edge(body), _builder.Edge(BreakDestination(target))));

		_builder.SelectBlock(body);
		_builder.Append(new MirStorageBegin(loop.Origin, loop.Item));
		var loadedItem = _builder.AppendValue(new MirIteratorInvoke(loop.Origin, selection.Current.ReturnType, selection,
			MirIteratorPhase.Current, receiver, iterator));

		if (loop.Selection.CurrentReturnsReference)
		{
			var reference = (HirReferenceShape)_source.StorageShapes[selection.Current.ReturnType];

			if (!loop.Selection.IsReferenceBinding)
			{
				var address = _builder.AppendPlace(new MirDereferenceAddress(loop.Origin, reference.Referent, reference.IsMutable, loadedItem));
				loadedItem = _builder.AppendValue(new MirRead(loop.Origin, reference.Referent, address));
			}
			else if (!selection.Current.ReturnType.Equals(loop.Selection.Binding))
			{
				loadedItem = _builder.AppendValue(new MirQualifyReference(loop.Origin, loop.Selection.Binding, selection.Current.ReturnType, loadedItem));
			}
		}

		_builder.Append(new MirInitialize(loop.Origin, loop.Item, loadedItem));
		LowerIterationBody(loop, target);
		SelectMaterializedBreakBlock(target);
	}

	/// <summary>
	/// Lowers the foreach body region and routes its normal completion to the loop continue destination.
	/// </summary>
	private void LowerIterationBody(HirForeach loop, JumpTarget target)
	{
		_jumpTargets.Add(loop.Body.Id, target);
		LowerRegion(loop.Body);
		_jumpTargets.Remove(loop.Body.Id);

		if (_builder.Current is not null)
		{
			Goto(loop.Origin, ContinueDestination(target), completedScope: loop.Body);
		}
	}

	/// <summary>
	/// Selects the break destination materialized by the loop condition branch before loop lowering finishes.
	/// </summary>
	private void SelectMaterializedBreakBlock(JumpTarget target)
	{
		if (target.Break is not { } breakBlock)
		{
			throw new InvalidOperationException("Loop lowering did not materialize a break destination.");
		}

		_builder.SelectBlock(breakBlock);
	}

	/// <summary>
	/// Routes a checked break or continue transfer through crossed exit frames and emits its jump edge.
	/// </summary>
	private void LowerJump(HirJump jump)
	{
		if (_cleanupDepth != 0)
			throw Unsupported(jump);

		if (!_jumpTargets.TryGetValue(jump.Target, out var target))
			throw Unsupported(jump);

		if (jump.IsContinue && target.ContinueScope is null)
			throw Unsupported(jump);

		var actions = _exitFrames
			.Skip(target.FrameDepth)
			.Reverse()
			.SelectMany(frame => frame.Actions
				.AsEnumerable()
				.Reverse())
			.ToArray();
		RouteThroughCleanups(actions, jump.Origin, null, null, jump.Id);

		if (_builder.Current is not null)
		{
			var destination = jump.IsContinue ? ContinueDestination(target) : BreakDestination(target);
			_builder.Terminate(new MirGoto(jump.Origin, _builder.Edge(destination))
			{
				SourceJump = jump.Id
			});
		}
	}

	/// <summary>
	/// Returns the break destination block for the target, creating it on first use.
	/// </summary>
	private MirBlockId BreakDestination(JumpTarget target)
	{
		return target.Break ??= _builder.CreateBlock(target.BreakScope);
	}

	/// <summary>
	/// Returns the continue destination block for the target, or throws when the target has no continue scope.
	/// </summary>
	private MirBlockId ContinueDestination(JumpTarget target)
	{
		if (target.ContinueScope is not { } continueScope)
		{
			throw new InvalidOperationException("Continue destination requires a continue scope.");
		}

		return target.Continue ??= _builder.CreateBlock(continueScope);
	}

	/// <summary>
	/// The operand is evaluated once. Only the Err successor evaluates the
	/// fallback, and the continuation receives one explicit typed value.
	/// </summary>
	private MirValueId LowerCatchValue(HirCatchValue catcher)
	{
		if (_source.GetOperation(catcher.Operand) is not HirValue operand)
		{
			throw Unsupported(catcher);
		}

		if (_source.StorageShapes.GetValueOrDefault(operand.Type) is not HirResultShape shape)
		{
			throw Unsupported(catcher);
		}

		if (!MirTypeContracts.SupportsValue(shape.Type, _source.StorageShapes))
		{
			throw Unsupported(catcher);
		}

		var result = LowerValue(catcher.Operand);
		var scope = _builder.CurrentScope;
		var ok = _builder.CreateBlock(scope);

		if (catcher.Handler is { } handler)
		{
			_builder.AddScope(handler, scope);
		}

		var err = _builder.CreateBlock(catcher.Handler?.Id ?? scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirResultBranch(catcher.Origin, result, _builder.Edge(ok), _builder.Edge(err)));

		_builder.SelectBlock(ok);
		var payload = _builder.AppendValue(new MirResultPayload(catcher.Origin, catcher.Type, result, shape.Ok.Ordinal));
		Goto(catcher.Origin, join, payload);

		_builder.SelectBlock(err);

		if (catcher.Handler is { } recovery && catcher.ErrorBinding is { } binding)
		{
			var error = _builder.AppendValue(new MirResultPayload(catcher.Origin, shape.Err.Payload, result, shape.Err.Ordinal));
			_builder.Append(new MirStorageBegin(catcher.Origin, binding));
			_builder.Append(new MirInitialize(catcher.Origin, binding, error));
			var fallback = LowerRegion(recovery, result: catcher.Fallback);

			if (_builder.Current is not null)
			{
				Goto(catcher.Origin, join, fallback ?? throw Unsupported(catcher));
			}
		}
		else
		{
			if (IsOwned(shape.Type))
			{
				_builder.Append(new MirDiscardOwner(catcher.Origin, result));
			}

			var fallback = LowerValue(catcher.Fallback);
			Goto(catcher.Origin, join, fallback);
		}

		_builder.SelectBlock(join);

		return _builder.AppendValue(new MirBlockParameter(catcher.Origin, catcher.Type));
	}

	/// <summary>
	/// A discarded Result takes the actual Err edge into a lexical handler.
	/// An owned success is consumed without extracting an unused Ok payload.
	/// An unbound owned error is consumed before the fallback runs.
	/// </summary>
	private void LowerCatchDiscard(HirCatchDiscard catcher)
	{
		var operand = (HirValue)_source.GetOperation(catcher.Operand);
		if (_source.StorageShapes.GetValueOrDefault(operand.Type) is not HirResultShape shape)
		{
			throw Unsupported(catcher);
		}

		if (!MirTypeContracts.SupportsValue(shape.Type, _source.StorageShapes))
		{
			throw Unsupported(catcher);
		}

		var result = LowerValue(catcher.Operand);
		var scope = _builder.CurrentScope;
		var owned = IsOwned(shape.Type);
		_builder.AddScope(catcher.Handler, scope);
		var err = _builder.CreateBlock(catcher.Handler.Id);
		var join = _builder.CreateBlock(scope);
		var ok = owned ? _builder.CreateBlock(scope) : join;
		_builder.Terminate(new MirResultBranch(catcher.Origin, result, _builder.Edge(ok), _builder.Edge(err)));

		if (owned)
		{
			_builder.SelectBlock(ok);
			_builder.Append(new MirDiscardOwner(catcher.Origin, result));
			Goto(catcher.Origin, join);
		}

		_builder.SelectBlock(err);

		if (catcher.ErrorBinding is { } binding)
		{
			var error = _builder.AppendValue(new MirResultPayload(catcher.Origin, shape.Err.Payload, result, shape.Err.Ordinal));
			_builder.Append(new MirStorageBegin(catcher.Origin, binding));
			_builder.Append(new MirInitialize(catcher.Origin, binding, error));
		}
		else if (owned)
		{
			_builder.Append(new MirDiscardOwner(catcher.Origin, result));
		}

		LowerRegion(catcher.Handler);

		if (_builder.Current is not null)
		{
			Goto(catcher.Origin, join);
		}

		_builder.SelectBlock(join);
	}

	/// <summary>
	/// Checked failures leave the success scope before nominal catch
	/// dispatch. Raw steps transport the complete Result without a branch.
	/// </summary>
	private void LowerTryStep(HirTryStep step, TryFrame attempt)
	{
		if (!MirTypeContracts.SupportsValue(step.Selection.Shape.Type, _source.StorageShapes))
		{
			throw Unsupported(step);
		}

		// The destination recipe is captured before the selected invocation.
		// On Err its storage remains unchanged; no replacement is begun.
		MirPlaceId? destination = step.Place is { } place ? LowerPlace(place) : null;
		var result = LowerValue(step.Call);

		if (step.Selection.Disposition == HirResultDisposition.Raw)
		{
			InstallStep(step, result, destination);

			return;
		}

		var shape = step.Selection.Shape;
		var scope = _builder.CurrentScope;
		var ok = _builder.CreateBlock(scope);
		var err = _builder.CreateBlock(scope);
		_builder.Terminate(new MirResultBranch(step.Origin, result, _builder.Edge(ok), _builder.Edge(err)));

		_builder.SelectBlock(err);
		var error = _builder.AppendValue(new MirResultPayload(step.Origin, shape.Err.Payload, result, shape.Err.Ordinal));
		var actions = _exitFrames[^1].Actions
			.AsEnumerable()
			.Reverse()
			.ToArray();
		var actualRegistrations = actions.Select(action => action.Plan.Registration);
		var expectedRegistrations = step.ErrorDefers.Select(id => (HirOperationId?)id);
		if (!actualRegistrations.SequenceEqual(expectedRegistrations))
		{
			throw Unsupported(step);
		}

		var actualErrorOrigins = actions.Select(action => action.Region.Origin);
		if (!actualErrorOrigins.SequenceEqual(step.Selection.ErrorCleanup))
		{
			throw Unsupported(step);
		}

		var staged = RouteThroughCleanups(actions, step.Origin, error, shape.Err.Payload);

		if (_builder.Current is not null)
		{
			var edge = _builder.Edge(attempt.Dispatch[shape.Err.Payload]);

			if (staged is { } argument)
			{
				edge = edge with { Arguments = [argument] };
			}

			_builder.Terminate(new MirGoto(step.Origin, edge) { SourceError = step.Id });
		}

		_builder.SelectBlock(ok);

		if (step.Selection.Disposition == HirResultDisposition.CheckedValue)
		{
			var payload = _builder.AppendValue(new MirResultPayload(step.Origin, shape.Ok.Payload, result, shape.Ok.Ordinal));
			InstallStep(step, payload, destination);
		}
		else if (IsOwned(shape.Type))
		{
			_builder.Append(new MirDiscardOwner(step.Origin, result));
		}
	}

	/// <summary>
	/// Installs one successfully lowered try-step value into its local or captured destination store.
	/// </summary>
	private void InstallStep(HirTryStep step, MirValueId value, MirPlaceId? captured)
	{
		if (step.Local is { } local)
		{
			_builder.Append(new MirStorageBegin(step.Origin, local));
			_builder.Append(new MirInitialize(step.Origin, local, value));
		}
		else if (step.Place is { } destination && captured is { } place)
		{
			var target = (HirPlace)_source.GetOperation(destination);
			if (IsOwned(target.Type))
			{
				var shape = _source.StorageShapes.GetValueOrDefault(target.Type);
				var cleanup = shape is HirOptionShape or HirResultShape or HirUnionShape
					? DestinationCleanupPlan.TagAwareUnionCleanup
					: DestinationCleanupPlan.ConditionalProjectionAware;
				Replace(step.Origin, place, value, null, cleanup, (shape as HirStructShape)?.Destructor);
			}
			else
			{
				_builder.Append(new MirStore(step.Origin, place, value));
			}
		}
		else
		{
			throw Unsupported(step);
		}
	}

	/// <summary>
	/// One dispatch block per nominal error type receives the actual Err
	/// payload from any checked step of that type. Handlers are lowered
	/// once in their own scopes; unmatched enum values continue normally.
	/// </summary>
	private void LowerTry(HirTry attempt, HirRegionId scope)
	{
		var control = attempt.ControlScope;
		_builder.AddScope(control, attempt.Origin, scope);
		_builder.AddScope(attempt.Body, control);
		var controlEntry = _builder.CreateBlock(control);
		var entry = _builder.CreateBlock(attempt.Body.Id);
		var dispatch = attempt.ErrorAlternatives.ToDictionary(error => error, _ => _builder.CreateBlock(control));
		var handlers = new Dictionary<HirRegionId, MirBlockId>();

		foreach (var handler in attempt.Catches)
		{
			_builder.AddScope(handler.Body, control);
			handlers.Add(handler.Body.Id, _builder.CreateBlock(handler.Body.Id));
		}

		var exits = new List<MirBlockId>();
		var finallyFrame = new ExitFrame(control);

		if (attempt.Finally is { } finallyRegion)
		{
			finallyFrame.Actions.Add(CreateCleanup(finallyRegion, control, null, finallyRegion.Origin));
		}

		_exitFrames.Add(finallyFrame);

		Goto(attempt.Origin, controlEntry);
		_builder.SelectBlock(controlEntry);

		if (finallyFrame.Actions.Count != 0)
		{
			_builder.Append(new MirFinallyActivate(attempt.Origin, finallyFrame.Actions[0].Plan.Scope));
		}

		Goto(attempt.Origin, entry);
		_builder.SelectBlock(entry);
		LowerRegion(attempt.Body, new TryFrame(dispatch));
		RecordExit(attempt.Body);

		foreach (var errorType in attempt.ErrorAlternatives)
		{
			_builder.SelectBlock(dispatch[errorType]);
			var error = _builder.AppendValue(new MirBlockParameter(attempt.Origin, errorType));

			foreach (var handler in attempt.Catches)
			{
				var pattern = handler.Pattern;
				if (pattern.Error is not null && !pattern.Error.Equals(errorType))
					continue;

				var target = handlers[handler.Body.Id];
				var edge = _builder.Edge(target);

				if (handler.Binding is not null)
				{
					edge = edge with { Arguments = [error] };
				}

				if (pattern.VariantOrdinal is { } variant)
				{
					var test = _builder.AppendValue(new MirEnumTest(pattern.Origin, error, variant));
					var next = _builder.CreateBlock(control);
					_builder.Terminate(new MirBranch(pattern.Origin, test, edge, _builder.Edge(next)));
					_builder.SelectBlock(next);
				}
				else
				{
					// An unbound checked error has no extended handler lifetime.
					// Consume the staged owner after the success-region cleanups,
					// before entering the selected handler's lexical scope.
					if (handler.Binding is null && IsOwned(errorType))
					{
						_builder.Append(new MirDiscardOwner(pattern.Origin, error));
					}

					_builder.Terminate(new MirGoto(pattern.Origin, edge));

					break;
				}
			}

			RecordExit();
		}

		foreach (var handler in attempt.Catches)
		{
			_builder.SelectBlock(handlers[handler.Body.Id]);

			if (handler.Binding is { } binding)
			{
				var bindingValue = _builder.AppendValue(new MirBlockParameter(handler.Pattern.Origin, _source.Locals[binding.Ordinal].Type));
				_builder.Append(new MirStorageBegin(handler.Pattern.Origin, binding));
				_builder.Append(new MirInitialize(handler.Pattern.Origin, binding, bindingValue));
			}

			LowerRegion(handler.Body);
			RecordExit(handler.Body);
		}

		_exitFrames.RemoveAt(_exitFrames.Count - 1);

		if (finallyFrame.Actions.Count != 0)
		{
			var cleanup = finallyFrame.Actions[0];
			var continuations = new List<MirBlockId>();

			foreach (var exit in exits)
			{
				_builder.SelectBlock(exit);
				RouteThroughCleanups(finallyFrame.Actions, attempt.Origin, null, null);

				if (_builder.Current is { } continuation)
				{
					continuations.Add(continuation);
				}
			}

			exits = continuations;
			FinishCleanup(cleanup);
		}

		if (exits.Count == 0)
			return;

		var join = _builder.CreateBlock(scope);

		foreach (var exit in exits)
		{
			_builder.SelectBlock(exit);
			Goto(attempt.Origin, join);
		}

		_builder.SelectBlock(join);

		// <summary>
		// Records the current block as an exit continuation, materializing a region completion block when needed.
		// </summary>
		void RecordExit(HirRegion? region = null)
		{
			if (_builder.Current is not { } block)
				return;

			// The compatibility source executes the success/handler block
			// cleanup before entering dispatch or finally. Retain that exact
			// lexical completion even when the control scope also exits.
			if (region is not null && RequiresRegionCompletionBlock(region))
			{
				var continuation = _builder.CreateBlock(control);
				Goto(region.Origin, continuation, completedScope: region);
				_builder.SelectBlock(continuation);
				block = continuation;
			}

			exits.Add(block);
		}
	}

	/// <summary>
	/// Checks whether a region completion must emit its own cleanup continuation block.
	/// </summary>
	private bool RequiresRegionCompletionBlock(HirRegion region)
	{
		if (_builder.CurrentScope != region.Id)
			return false;

		return region.OwnedCleanup.Any(local => _source.Locals[local.Ordinal].IsHeapAllocated);
	}

	/// <summary>
	/// Emits a goto terminator with an optional carried argument, completed-scope marker and cleanup boundary.
	/// </summary>
	private void Goto(HirOrigin origin, MirBlockId target, MirValueId? value = null, HirRegion? completedScope = null, MirCleanupBoundary? boundary = null)
	{
		var edge = _builder.Edge(target);

		if (value is { } argument)
		{
			edge = edge with { Arguments = [argument] };
		}

		if (completedScope is not null)
		{
			edge = MarkNormalCompletion(edge, completedScope);
		}

		_builder.Terminate(new MirGoto(origin, edge with { CleanupBoundary = boundary }));
	}

	/// <summary>
	/// A source block completion may consume only the backing obligations
	/// of its own activation. Multi-scope or routed exits need their own
	/// mapping and cannot be treated as this direct completion.
	/// </summary>
	private MirEdge MarkNormalCompletion(MirEdge edge, HirRegion scope)
	{
		if (edge.ExitedScopes.Length != 1)
			return edge;

		if (edge.ExitedScopes[0] != scope.Id)
			return edge;

		if (!scope.OwnedCleanup.Any(local => _source.Locals[local.Ordinal].IsHeapAllocated))
			return edge;

		return edge with { CompletedScope = scope.Id };
	}
}
