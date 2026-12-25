using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Owns all mutation during construction of one graph. Blocks have no
/// implicit fallthrough; freezing an unfinished graph is an invariant failure.
/// </summary>
internal sealed class MirBuilder(HirBody source)
{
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

	internal MirBlockId? Current => _current?.Id;
	internal HirRegionId CurrentScope => RequireCurrent().Scope;

	internal void AddScope(HirRegion region, HirRegionId? parent, bool isUnsafe = false)
	{
		AddScope(region.Id, region.Origin, parent);
		_scopes[region.Id] = _scopes[region.Id] with { OwnedCleanup = region.OwnedCleanup, IsUnsafe = isUnsafe };
	}

	internal void AddScope(HirRegionId id, HirOrigin origin, HirRegionId? parent)
	{
		RequireMutable();
		if (!ReferenceEquals(id.Revision, source.Revision)
			|| parent is { } enclosing && !_scopes.ContainsKey(enclosing)
			|| parent is null && id != source.Root.Id)
		{
			throw new InvalidOperationException("Invalid MIR lexical scope.");
		}

		_scopes.Add(id, new MirScope(id, parent, origin));
	}

	internal void AddCleanupAction(MirCleanupAction action)
	{
		RequireMutable();
		if (GetBlock(action.Entry).Scope != action.Scope || !_scopes.ContainsKey(action.Scope)
			|| _cleanupActions.Any(existing => existing.Scope == action.Scope))
			throw new InvalidOperationException("Invalid or duplicate MIR cleanup action.");

		_cleanupActions.Add(action);
	}

	internal MirBlockId CreateBlock(HirRegionId scope)
	{
		RequireMutable();
		if (!_scopes.ContainsKey(scope))
			throw new InvalidOperationException("Unknown MIR lexical scope.");

		var id = new MirBlockId(_revision, _blocks.Count);
		_blocks.Add(new Draft(id, scope));
		return id;
	}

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
			return source.BodyInstanceId.Snapshot is not null && source.BodyInstanceId.Ordinal >= 0
				? new MirBodyInstanceId(source.BodyInstanceId, _revision) : null;
		}
	}

	internal MirEnvironmentId? EnvironmentId
	{
		get
		{
			return source.EnvironmentId is { } environment ? new MirEnvironmentId(environment) : null;
		}
	}

	internal void BeginBody()
	{
		RequireMutable();
	}

	internal void EnterScope(HirRegion region, HirRegionId? parent, bool isUnsafe = false)
	{
		AddScope(region, parent, isUnsafe);
	}

	internal MirEdge LeaveScopeObligation(HirRegionId scope, MirBlockId target)
	{
		RequireMutable();
		if (!_scopes.ContainsKey(scope))
			throw new InvalidOperationException("Unknown MIR lexical scope.");

		return Edge(target);
	}

	internal MirBlockId CreateBlock(HirRegionId scope, ImmutableArray<MirBlockParameter> parameters)
	{
		RequireMutable();
		var block = CreateBlock(scope);
		if (parameters.IsDefault)
			throw new ArgumentException("Typed block parameters must be explicit.", nameof(parameters));

		foreach (var parameter in parameters)
		{
			if (parameter is null || parameter.Type is null || parameter.Type.IsDependent
				|| !MirTypeContracts.SupportsValue(parameter.Type, source.StorageShapes))
				throw new InvalidOperationException("Typed MIR block parameter is not admitted.");

			_blocks[block.Ordinal].Instructions.Add(parameter);
		}

		return block;
	}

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

	internal MirBody SealGraph(MirBlockId entry)
	{
		if (!ValidateTypedMergeInputs(entry))
			throw new InvalidOperationException("Typed MIR block parameters require matching incoming edge arguments.");

		return Freeze(entry);
	}

	private bool ValidateTypedMergeInputs(MirBlockId entry)
	{
		if (GetBlock(entry).Terminator is null)
			return false;

		foreach (var draft in _blocks)
		{
			if (draft.Terminator is null)
				return false;

			var parameters = draft.Instructions.TakeWhile(instruction => instruction is MirBlockParameter)
				.Cast<MirBlockParameter>().ToArray();
			foreach (var instruction in draft.Instructions.Skip(parameters.Length))
			{
				if (instruction is MirBlockParameter)
					return false;
			}

			if (parameters.Length > 0 && draft.Id == entry && draft.Scope == source.Root.Id)
				return false;
		}

		foreach (var draft in _blocks)
		{
			foreach (var edge in MirControlFlow.Successors(draft.Terminator!))
			{
				if (!ReferenceEquals(edge.Target.Revision, _revision) || edge.Target.Ordinal < 0 || edge.Target.Ordinal >= _blocks.Count)
					return false;

				var targetParameters = _blocks[edge.Target.Ordinal].Instructions.TakeWhile(instruction => instruction is MirBlockParameter)
					.Cast<MirBlockParameter>().ToArray();
				if (edge.Arguments.Length != targetParameters.Length)
					return false;

				for (var index = 0; index < targetParameters.Length; index++)
				{
					var argument = edge.Arguments[index];
					if (!ReferenceEquals(argument.Block.Revision, _revision)
						|| argument.Block.Ordinal < 0 || argument.Block.Ordinal >= _blocks.Count
						|| argument.Ordinal < 0
						|| argument.Ordinal >= _blocks[argument.Block.Ordinal].Instructions.Count
						|| _blocks[argument.Block.Ordinal].Instructions[argument.Ordinal] is not MirValueInstruction value
						|| !value.Type.Equals(targetParameters[index].Type))
						return false;

					if (argument.Block.Ordinal == draft.Id.Ordinal && argument.Ordinal >= draft.Instructions.Count)
						return false;
				}
			}
		}

		return true;
	}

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

	internal void Append(MirInstruction instruction)
	{
		RequireCurrent();
		if (!MirInstructionSchema.IsAdmitted(instruction))
			throw new InvalidOperationException($"Unknown MIR operation schema: {instruction.GetType().Name}.");

		RequireCurrent().Instructions.Add(instruction);
	}

	internal MirEdge Edge(MirBlockId target)
	{
		return MirScopeTransitions.Between(_scopes, RequireCurrent().Scope, GetBlock(target).Scope, target);
	}

	internal ImmutableArray<HirRegionId> ExitPath()
	{
		return MirScopeTransitions.ExitPath(_scopes, RequireCurrent().Scope);
	}

	internal void Terminate(MirTerminator terminator)
	{
		RequireMutable();
		if (!MirInstructionSchema.IsAdmitted(terminator))
			throw new InvalidOperationException($"Unknown MIR terminator schema: {terminator.GetType().Name}.");

		RequireCurrent().Terminator = terminator;
		_current = null;
	}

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
		return new MirBody(_revision, source.Revision, source.Signature, source.NativeIntegerBits, source.Locals,
			source.Root.Id, _scopes.Values.ToImmutableArray(), entry, blocks.MoveToImmutable())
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

	private Draft RequireCurrent()
	{
		RequireMutable();
		return _current ?? throw new InvalidOperationException("No open MIR block.");
	}

	private Draft GetBlock(MirBlockId id)
	{
		if (!ReferenceEquals(id.Revision, _revision) || id.Ordinal < 0 || id.Ordinal >= _blocks.Count)
			throw new ArgumentException("Block is outside this MIR revision.", nameof(id));

		return _blocks[id.Ordinal];
	}

	private void RequireMutable()
	{
		if (_frozen)
			throw new InvalidOperationException("MIR graph is already frozen.");
	}
}
