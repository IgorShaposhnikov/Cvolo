using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Owns all mutation during construction of one graph. Blocks have no
/// implicit fallthrough; freezing an unfinished graph is an invariant failure.
/// </summary>
internal sealed class MirBuilder(HirBody source)
{
	/// <summary>
	/// Mutable draft block used only while the builder is open and frozen
	/// into an immutable block at publication.
	/// </summary>
	private sealed class Draft(MirBlockId id, HirRegionId scope)
	{
		internal MirBlockId Id { get; } = id;
		internal HirRegionId Scope { get; } = scope;
		internal List<MirInstruction> Instructions { get; } = [];
		internal MirTerminator? Terminator { get; set; }
		internal string? DisplayName { get; set; }
	}

	private readonly MirGraphRevision _revision = new();
	private readonly List<Draft> _blocks = [];
	private readonly Dictionary<HirRegionId, MirScope> _scopes = [];
	private readonly List<MirCleanupAction> _cleanupActions = [];
	private Draft? _current;
	private bool _frozen;

	/// <summary>
	/// Gets the selected open block identifier, or <see langword="null"/>
	/// when no block is currently open.
	/// </summary>
	internal MirBlockId? Current
	{
		get => _current?.Id;
	}

	/// <summary>
	/// Gets the lexical scope of the currently open block.
	/// </summary>
	internal HirRegionId CurrentScope
	{
		get => RequireCurrent().Scope;
	}

	/// <summary>
	/// Adds one lexical source region and its optional unsafe marker to the
	/// graph scope table.
	/// </summary>
	internal void AddScope(HirRegion region, HirRegionId? parent, bool isUnsafe = false)
	{
		AddScope(region.Id, region.Origin, parent);
		_scopes[region.Id] = _scopes[region.Id] with { OwnedCleanup = region.OwnedCleanup, IsUnsafe = isUnsafe };
	}

	/// <summary>
	/// Adds a lexical scope after verifying its revision, parent ordering
	/// and root identity rules.
	/// </summary>
	internal void AddScope(HirRegionId id, HirOrigin origin, HirRegionId? parent)
	{
		RequireMutable();

		if (!IsValidScopeParent(id, parent))
		{
			throw new InvalidOperationException("Invalid MIR lexical scope.");
		}

		_scopes.Add(id, new MirScope(id, parent, origin));
	}

	/// <summary>
	/// Registers one cleanup action after checking its entry block scope and
	/// uniqueness within the graph.
	/// </summary>
	internal void AddCleanupAction(MirCleanupAction action)
	{
		RequireMutable();

		if (!IsValidCleanupAction(action))
		{
			throw new InvalidOperationException("Invalid or duplicate MIR cleanup action.");
		}

		_cleanupActions.Add(action);
	}

	/// <summary>
	/// Creates a new open draft block attached to an existing lexical scope.
	/// </summary>
	internal MirBlockId CreateBlock(HirRegionId scope)
	{
		RequireMutable();

		if (!_scopes.ContainsKey(scope))
			throw new InvalidOperationException("Unknown MIR lexical scope.");

		var id = new MirBlockId(_revision, _blocks.Count);
		_blocks.Add(new Draft(id, scope));

		return id;
	}

	/// <summary>
	/// Selects an existing unterminated block as the insertion target for
	/// subsequent instructions.
	/// </summary>
	internal void SelectBlock(MirBlockId block)
	{
		RequireMutable();
		var draft = GetBlock(block);
		if (draft.Terminator is not null)
			throw new InvalidOperationException("Cannot reopen a terminated MIR block.");

		_current = draft;
	}

	/// <summary>
	/// Assigns a readable presentation label to an open block; control-flow
	/// identity and verification remain governed only by the block id.
	/// </summary>
	internal void LabelBlock(MirBlockId block, string name)
	{
		RequireMutable();

		if (string.IsNullOrWhiteSpace(name))
			throw new ArgumentException("A MIR block label must be nonempty.", nameof(name));

		var draft = GetBlock(block);
		if (draft.Terminator is not null)
			throw new InvalidOperationException("Cannot label a terminated MIR block.");

		draft.DisplayName = name;
	}

	/// <summary>
	/// Completes body metadata without synthesizing missing publication or
	/// environment identities. Sealing stamps the built graph state.
	/// </summary>
	internal MirBodyInstanceId? BodyInstanceId
	{
		get
		{
			if (source.BodyInstanceId.Snapshot is null)
			{
				return null;
			}

			if (source.BodyInstanceId.Ordinal < 0)
			{
				return null;
			}

			return new MirBodyInstanceId(source.BodyInstanceId, _revision);
		}
	}

	/// <summary>
	/// Gets the source environment identity when the source declares one.
	/// </summary>
	internal MirEnvironmentId? EnvironmentId
	{
		get
		{
			return source.EnvironmentId is { } environment ? new MirEnvironmentId(environment) : null;
		}
	}

	/// <summary>
	/// Verifies that the builder is still mutable before body construction
	/// begins.
	/// </summary>
	internal void BeginBody()
	{
		RequireMutable();
	}

	/// <summary>
	/// Enters a source lexical region and forwards its unsafe marker to the
	/// scope table.
	/// </summary>
	internal void EnterScope(HirRegion region, HirRegionId? parent, bool isUnsafe = false)
	{
		AddScope(region, parent, isUnsafe);
	}

	/// <summary>
	/// Creates an edge that leaves the given scope and verifies that the
	/// scope is known to the builder.
	/// </summary>
	internal MirEdge LeaveScopeObligation(HirRegionId scope, MirBlockId target)
	{
		RequireMutable();

		if (!_scopes.ContainsKey(scope))
			throw new InvalidOperationException("Unknown MIR lexical scope.");

		return Edge(target);
	}

	/// <summary>
	/// Creates a block with ordered typed parameters admitted by finite MIR
	/// value storage rules.
	/// </summary>
	internal MirBlockId CreateBlock(HirRegionId scope, ImmutableArray<MirBlockParameter> parameters)
	{
		RequireMutable();
		var block = CreateBlock(scope);

		if (parameters.IsDefault)
			throw new ArgumentException("Typed block parameters must be explicit.", nameof(parameters));

		foreach (var parameter in parameters)
		{
			if (!IsAdmittedBlockParameter(parameter))
			{
				throw new InvalidOperationException("Typed MIR block parameter is not admitted.");
			}

			_blocks[block.Ordinal].Instructions.Add(parameter);
		}

		return block;
	}

	/// <summary>
	/// Selects the block that will receive subsequent instructions.
	/// </summary>
	internal void SetInsertionBlock(MirBlockId block)
	{
		SelectBlock(block);
	}

	/// <summary>
	/// Emits one schema-admitted operation and returns its typed result or
	/// continuation placeholder. No instruction may be emitted after a
	/// terminator because no block remains open for insertion.
	/// </summary>
	internal MirContinuationResult EmitOperation(MirInstruction instruction)
	{
		RequireCurrent();

		if (!MirInstructionSchema.IsAdmitted(instruction))
			throw new InvalidOperationException($"Unknown MIR operation schema: {instruction.GetType().Name}.");

		if (instruction is MirValueInstruction value)
		{
			var id = AppendValue(value);

			if (value is MirBlockParameter)
				throw new InvalidOperationException("Typed block parameters are created with their block.");

			return new MirContinuationResult(false, Value: id);
		}

		if (instruction is MirPlaceInstruction place)
		{
			var id = AppendPlace(place);

			return new MirContinuationResult(false, Place: id);
		}

		if (instruction is MirFormatSink sink)
		{
			var id = AppendFormatSink(sink);

			return new MirContinuationResult(false, FormatSink: id);
		}

		Append(instruction);

		return new MirContinuationResult(false);
	}

	/// <summary>
	/// Seals the graph only when typed block parameters match all incoming
	/// edge arguments.
	/// </summary>
	internal MirBody SealGraph(MirBlockId entry)
	{
		if (!ValidateTypedMergeInputs(entry))
			throw new InvalidOperationException("Typed MIR block parameters require matching incoming edge arguments.");

		return Freeze(entry);
	}

	/// <summary>
	/// Checks that every block is terminated and that every edge supplies
	/// typed arguments matching the target block parameter list.
	/// </summary>
	private bool ValidateTypedMergeInputs(MirBlockId entry)
	{
		if (GetBlock(entry).Terminator is null)
			return false;

		foreach (var draft in _blocks)
		{
			if (draft.Terminator is null)
				return false;

			var parameters = CollectLeadingBlockParameters(draft.Instructions);

			foreach (var instruction in draft.Instructions.Skip(parameters.Length))
			{
				if (instruction is MirBlockParameter)
				{
					return false;
				}
			}

			if (parameters.Length > 0 && draft.Id == entry && draft.Scope == source.Root.Id)
			{
				return false;
			}
		}

		foreach (var draft in _blocks)
		{
			foreach (var edge in MirControlFlow.Successors(draft.Terminator!))
			{
				if (!ReferenceEquals(edge.Target.Revision, _revision))
				{
					return false;
				}

				if (edge.Target.Ordinal < 0 || edge.Target.Ordinal >= _blocks.Count)
				{
					return false;
				}

				var targetParameters = CollectLeadingBlockParameters(_blocks[edge.Target.Ordinal].Instructions);
				if (edge.Arguments.Length != targetParameters.Length)
					return false;

				for (var index = 0; index < targetParameters.Length; index++)
				{
					var argument = edge.Arguments[index];
					if (!ReferenceEquals(argument.Block.Revision, _revision))
					{
						return false;
					}

					if (argument.Block.Ordinal < 0 || argument.Block.Ordinal >= _blocks.Count)
					{
						return false;
					}

					if (argument.Ordinal < 0)
					{
						return false;
					}

					if (argument.Ordinal >= _blocks[argument.Block.Ordinal].Instructions.Count)
					{
						return false;
					}

					var argumentInstruction = _blocks[argument.Block.Ordinal].Instructions[argument.Ordinal];
					if (argumentInstruction is not MirValueInstruction value)
					{
						return false;
					}

					if (!value.Type.Equals(targetParameters[index].Type))
					{
						return false;
					}

					if (argument.Block.Ordinal == draft.Id.Ordinal)
					{
						if (argument.Ordinal >= draft.Instructions.Count)
						{
							return false;
						}
					}
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Collects the leading block parameter prefix of one instruction list
	/// without accepting parameters after ordinary instructions.
	/// </summary>
	private static MirBlockParameter[] CollectLeadingBlockParameters(List<MirInstruction> instructions)
	{
		return instructions
			.TakeWhile(instruction => instruction is MirBlockParameter)
			.Cast<MirBlockParameter>()
			.ToArray();
	}

	/// <summary>
	/// Appends an admitted typed value instruction and returns its new value
	/// identifier within the current block.
	/// </summary>
	internal MirValueId AppendValue(MirValueInstruction instruction)
	{
		RequireCurrent();

		if (!MirInstructionSchema.IsAdmitted(instruction))
			throw new InvalidOperationException($"Unknown MIR operation schema: {instruction.GetType().Name}.");

		var block = RequireCurrent();
		var id = new MirValueId(block.Id, block.Instructions.Count);
		block.Instructions.Add(instruction);

		return id;
	}

	/// <summary>
	/// Appends an admitted place instruction and returns its new place
	/// identifier within the current block.
	/// </summary>
	internal MirPlaceId AppendPlace(MirPlaceInstruction instruction)
	{
		RequireCurrent();

		if (!MirInstructionSchema.IsAdmitted(instruction))
			throw new InvalidOperationException($"Unknown MIR operation schema: {instruction.GetType().Name}.");

		var block = RequireCurrent();
		var id = new MirPlaceId(block.Id, block.Instructions.Count);
		block.Instructions.Add(instruction);

		return id;
	}

	/// <summary>
	/// Appends an admitted format-sink instruction and returns its new sink
	/// identifier within the current block.
	/// </summary>
	internal MirFormatSinkId AppendFormatSink(MirFormatSink instruction)
	{
		RequireCurrent();

		if (!MirInstructionSchema.IsAdmitted(instruction))
			throw new InvalidOperationException($"Unknown MIR operation schema: {instruction.GetType().Name}.");

		var block = RequireCurrent();
		var id = new MirFormatSinkId(block.Id, block.Instructions.Count);
		block.Instructions.Add(instruction);

		return id;
	}

	/// <summary>
	/// Appends one admitted instruction without a typed continuation result.
	/// </summary>
	internal void Append(MirInstruction instruction)
	{
		RequireCurrent();

		if (!MirInstructionSchema.IsAdmitted(instruction))
			throw new InvalidOperationException($"Unknown MIR operation schema: {instruction.GetType().Name}.");

		RequireCurrent().Instructions.Add(instruction);
	}

	/// <summary>
	/// Creates a control-flow edge from the current block to the target with
	/// lexical scope transitions recorded.
	/// </summary>
	internal MirEdge Edge(MirBlockId target)
	{
		return MirScopeTransitions.Between(_scopes, RequireCurrent().Scope, GetBlock(target).Scope, target);
	}

	/// <summary>
	/// Computes the ordered lexical scopes exited when leaving the current
	/// block scope.
	/// </summary>
	internal ImmutableArray<HirRegionId> ExitPath()
	{
		return MirScopeTransitions.ExitPath(_scopes, RequireCurrent().Scope);
	}

	/// <summary>
	/// Terminates the current block with one admitted terminator and closes
	/// it for further insertion.
	/// </summary>
	internal void Terminate(MirTerminator terminator)
	{
		RequireMutable();

		if (!MirInstructionSchema.IsAdmitted(terminator))
			throw new InvalidOperationException($"Unknown MIR terminator schema: {terminator.GetType().Name}.");

		RequireCurrent().Terminator = terminator;
		_current = null;
	}

	/// <summary>
	/// Freezes all draft blocks and body metadata into one immutable MIR
	/// graph stamped as built.
	/// </summary>
	internal MirBody Freeze(MirBlockId entry)
	{
		RequireMutable();
		GetBlock(entry);
		var blocks = ImmutableArray.CreateBuilder<MirBlock>(_blocks.Count);

		foreach (var block in _blocks)
		{
			if (block.Terminator is null)
				throw new InvalidOperationException("Cannot freeze a MIR block without a terminator.");

			blocks.Add(new MirBlock(block.Id, block.Scope, block.Instructions.ToImmutableArray(), block.Terminator)
			{
				DisplayName = block.DisplayName
			});
		}

		_frozen = true;

		return new MirBody(
			_revision,
			source.Revision,
			source.Signature,
			source.NativeIntegerBits,
			source.Locals,
			source.Root.Id,
			_scopes.Values.ToImmutableArray(),
			entry,
			blocks.MoveToImmutable())
		{
			StorageShapes = source.StorageShapes,
			CleanupActions = _cleanupActions.ToImmutableArray(),
			GlobalStorage = source.GlobalStorage,
			Receiver = source.Receiver,
			ConstructorOwner = source.ConstructorOwner,
			DestructorOwner = source.DestructorOwner,
			HasDelegation = source.Delegation is not null,
			AllowsUnsafe = source.AllowsUnsafe,
			NativeExport = source.NativeExport,
			LambdaOrigin = source.LambdaOrigin,
			CaptureSlots = source.CaptureSlots,
			ForwardingThunk = source.ForwardingThunk,
			BodyInstanceId = BodyInstanceId,
			EnvironmentId = EnvironmentId,
			GraphState = MirGraphState.Built
		};
	}

	/// <summary>
	/// Checks that a scope identifier and parent satisfy revision, parent
	/// existence and root identity rules.
	/// </summary>
	private bool IsValidScopeParent(HirRegionId id, HirRegionId? parent)
	{
		if (!ReferenceEquals(id.Revision, source.Revision))
		{
			return false;
		}

		if (parent is { } enclosing)
		{
			return _scopes.ContainsKey(enclosing);
		}

		return id == source.Root.Id;
	}

	/// <summary>
	/// Checks that a cleanup action targets an existing scope, an entry block
	/// in that scope and a unique action scope.
	/// </summary>
	private bool IsValidCleanupAction(MirCleanupAction action)
	{
		if (GetBlock(action.Entry).Scope != action.Scope)
		{
			return false;
		}

		if (!_scopes.ContainsKey(action.Scope))
		{
			return false;
		}

		return !_cleanupActions.Any(existing => existing.Scope == action.Scope);
	}

	/// <summary>
	/// Checks that a block parameter has admitted non-dependent finite
	/// value storage under the source storage shapes.
	/// </summary>
	private bool IsAdmittedBlockParameter(MirBlockParameter? parameter)
	{
		if (parameter is null)
		{
			return false;
		}

		if (parameter.Type is null)
		{
			return false;
		}

		if (parameter.Type.IsDependent)
		{
			return false;
		}

		return MirTypeContracts.SupportsValue(parameter.Type, source.StorageShapes);
	}

	/// <summary>
	/// Returns the current open block after verifying that the builder is
	/// still mutable and has an active insertion block.
	/// </summary>
	private Draft RequireCurrent()
	{
		RequireMutable();

		return _current ?? throw new InvalidOperationException("No open MIR block.");
	}

	/// <summary>
	/// Resolves a block identifier belonging to this revision and validates
	/// its ordinal within the current draft block array.
	/// </summary>
	private Draft GetBlock(MirBlockId id)
	{
		if (!ReferenceEquals(id.Revision, _revision) || id.Ordinal < 0 || id.Ordinal >= _blocks.Count)
		{
			throw new ArgumentException("Block is outside this MIR revision.", nameof(id));
		}

		return _blocks[id.Ordinal];
	}

	/// <summary>
	/// Rejects any mutation once the graph has been frozen.
	/// </summary>
	private void RequireMutable()
	{
		if (_frozen)
			throw new InvalidOperationException("MIR graph is already frozen.");
	}
}
