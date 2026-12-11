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

	internal MirValueId AppendValue(MirValueInstruction instruction)
	{
		var block = RequireCurrent();
		var id = new MirValueId(block.Id, block.Instructions.Count);
		block.Instructions.Add(instruction);
		return id;
	}

	internal MirPlaceId AppendPlace(MirPlaceInstruction instruction)
	{
		var block = RequireCurrent();
		var id = new MirPlaceId(block.Id, block.Instructions.Count);
		block.Instructions.Add(instruction);
		return id;
	}

	internal MirFormatSinkId AppendFormatSink(MirFormatSink instruction)
	{
		var block = RequireCurrent();
		var id = new MirFormatSinkId(block.Id, block.Instructions.Count);
		block.Instructions.Add(instruction);
		return id;
	}

	internal void Append(MirInstruction instruction)
	{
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

			blocks.Add(new MirBlock(block.Id, block.Scope, block.Instructions.ToImmutableArray(), block.Terminator));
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
			ForwardingThunk = source.ForwardingThunk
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
