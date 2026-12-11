using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Revision-local may-write evidence for closed source bodies. The
/// supported subset has private scalar locals, stable borrowed parameter
/// slots and direct selected calls. Writes are summarized by the source
/// parameter ordinal, not linkage name or physical address. This is
/// not a termination, escape, general purity or artifact-trust proof.
/// </summary>
internal sealed class MirCallEffects
{
	private readonly ImmutableDictionary<TypeIdentity, MirBody> _candidates;
	private readonly ImmutableHashSet<HirBodyRevision> _sources;
	private readonly ImmutableDictionary<TypeIdentity, ImmutableHashSet<int>> _writes;

	private MirCallEffects(ImmutableDictionary<TypeIdentity, MirBody> candidates, ImmutableHashSet<HirBodyRevision> sources,
		ImmutableDictionary<TypeIdentity, ImmutableHashSet<int>> writes)
	{
		_candidates = candidates;
		_sources = sources;
		_writes = writes;
	}

	/// <summary>
	/// Builds evidence only from actual published source bodies in the
	/// completed binding universe. Missing or ambiguous targets stay
	/// opaque. Each candidate is lowered and independently verified
	/// without any inferred call effect assumptions.
	/// </summary>
	internal static MirCallEffects Analyze(BindingContext context, IEnumerable<FunctionDeclarationSyntax>? declarations = null)
	{
		var candidates = new Dictionary<TypeIdentity, MirBody>();
		var ambiguous = new HashSet<TypeIdentity>();
		var sources = ImmutableHashSet.CreateBuilder<HirBodyRevision>();
		if (!context.Diagnostics.HasErrors)
		{
			foreach (var declaration in (declarations ?? context.GetPublishedFunctionDeclarations()).Distinct())
			{
				var symbol = context.DeclaredFunctionSymbols.GetValueOrDefault(declaration) ?? context.FindDeclaredExtensionSymbol(declaration);
				if (symbol is null || symbol.IsExtern || symbol.IsNativeAbi || symbol.IsExported
					|| symbol.CallableKind is not (CallableKind.Free or CallableKind.InstanceExtension)
					|| symbol.DeclaringUnit is not { } unit || context.ExternalPackageUnits.Contains(unit)
					|| context.GetHirBodyResult(declaration) is not HirConcreteBody input)
					continue;

				sources.Add(input.Body.Revision);
				if (MirLowerer.Lower(input) is not MirLoweredBody lowered || !IsCandidate(lowered.Body))
					continue;

				var graph = lowered.Body;
				if (!candidates.TryAdd(graph.Signature.Callable, graph))
					ambiguous.Add(graph.Signature.Callable);
			}
		}

		foreach (var identity in ambiguous)
		{
			candidates.Remove(identity);
		}

		// Greatest closed subset of the locally verified candidates.
		// Recursive SCCs are permitted: any normally returning execution
		// uses only private storage or the admitted parameter accesses. An opaque dependency removes
		// every transitive caller, without an arbitrary iteration limit.
		bool changed;
		do
		{
			changed = false;
			foreach (var (identity, graph) in candidates.ToArray())
			{
				if (graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>())
					.All(call => Matches(candidates, call)))
					continue;

				candidates.Remove(identity);
				changed = true;
			}
		}
		while (changed);

		// A second, ascending fixed point propagates possible writes
		// through the actual argument-to-parameter mapping. Recursive
		// components start with their local writes, not opaque effects.
		var writes = candidates.ToDictionary(pair => pair.Key, pair => DirectWrites(pair.Value));
		do
		{
			changed = false;
			foreach (var (identity, graph) in candidates)
			{
				var next = writes[identity];
				foreach (var call in graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()))
				{
					foreach (var ordinal in writes[call.Selection.Signature.Callable])
					{
						var target = ParameterTarget(graph, call, ordinal);
						if (target is >= 0)
							next = next.Add(target.Value);
					}
				}

				if (!next.SetEquals(writes[identity]))
				{
					writes[identity] = next;
					changed = true;
				}
			}
		}
		while (changed);

		return new MirCallEffects(candidates.ToImmutableDictionary(), sources.ToImmutable(), writes.ToImmutableDictionary());
	}

	/// <summary>
	/// Evidence applies only to a caller from the analyzed source
	/// publication and to the exact selected callable and signature.
	/// A spelling, scalar argument list or native ABI is not evidence.
	/// </summary>
	internal bool PreservesLocalFacts(MirBody caller, MirInvoke call)
	{
		return WrittenParameters(caller, call) is { IsEmpty: true };
	}

	/// <summary>
	/// Null is an opaque call; an empty set preserves caller storage.
	/// A nonempty set permits targeted invalidation of evaluated arguments.
	/// </summary>
	internal ImmutableHashSet<int>? WrittenParameters(MirBody caller, MirInvoke call)
	{
		return _sources.Contains(caller.SourceRevision) && Matches(_candidates, call)
			? _writes[call.Selection.Signature.Callable] : null;
	}

	private static bool Matches(IReadOnlyDictionary<TypeIdentity, MirBody> candidates, MirInvoke call)
	{
		var selected = call.Selection;
		if (selected.IsNative || selected.IsDelegate || selected.IsVariadic || selected.Intrinsic is not null
			|| selected.Kind is not (CallableKind.Free or CallableKind.InstanceExtension)
			|| !candidates.TryGetValue(selected.Signature.Callable, out var target))
			return false;

		var receiverCount = selected.ReceiverParameterCount;
		if ((selected.Kind == CallableKind.InstanceExtension) != target.Receiver.HasValue
			|| receiverCount != (target.Receiver.HasValue ? 1 : 0))
			return false;

		if (receiverCount == 1)
		{
			if (call.Receiver is null || selected.Receiver is not { } receiver || target.Signature.Parameters.IsEmpty)
				return false;

			var parameter = target.Signature.Parameters[0];
			if (!parameter.Type.Equals(receiver.ParameterType) || parameter.PassingMode != receiver.PassingMode)
				return false;
		}
		else if (call.Receiver is not null || selected.Receiver is not null)
		{
			return false;
		}

		var signature = selected.Signature;
		return target.Signature.ReturnType.Equals(signature.ReturnType)
			&& Equals(target.Signature.ReturnArrayState, signature.ReturnArrayState)
			&& target.Signature.Parameters.Skip(receiverCount).SequenceEqual(signature.Parameters);
	}

	/// <summary>
	/// Fails closed for every operation outside the proved scalar family.
	/// Global storage, raw access, allocation, destructor, delegate
	/// invocation, formatting and foreign calls remain opaque. Stable
	/// reference parameters may access scalar contents or scalar fields.
	/// </summary>
	private static bool IsCandidate(MirBody body)
	{
		if (body.AllowsUnsafe || body.NativeExport is not null
			|| body.ConstructorOwner is not null || body.DestructorOwner is not null || body.LambdaOrigin is not null
			|| body.ForwardingThunk is not null || !body.CleanupActions.IsEmpty || !body.ExitCleanup.IsEmpty
			|| body.Scopes.Any(scope => scope.IsUnsafe || !scope.OwnedCleanup.IsEmpty)
			|| body.Locals.Any(local => local.IsHeapAllocated || !ScalarPrimitiveFacts.IsScalar(local.Type)
				&& !(local.IsParameter && local.Id.Ordinal < body.Signature.Parameters.Length
					&& body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape))
			|| !(ScalarPrimitiveFacts.IsScalar(body.Signature.ReturnType) || body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			|| body.Signature.Parameters.Any(parameter => !IsSupportedParameter(body, parameter)))
			return false;

		foreach (var block in body.Blocks)
		{
			if (block.Terminator is not (MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch or MirReturn or MirTrap))
				return false;

			foreach (var instruction in block.Instructions)
			{
				if (!IsLocalOperation(body, instruction))
					return false;
			}
		}

		return true;
	}

	private static bool IsSupportedParameter(MirBody body, HirParameter parameter)
	{
		return parameter.PassingMode switch
		{
			HirPassingMode.Value => ScalarPrimitiveFacts.IsScalar(parameter.Type),
			HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference =>
				body.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference
				&& (ScalarPrimitiveFacts.IsScalar(reference.Referent) || body.StorageShapes.GetValueOrDefault(reference.Referent) is HirStructShape),
			_ => false
		};
	}

	private static bool IsLocalOperation(MirBody body, MirInstruction instruction)
	{
		return instruction switch
		{
			MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant
				or MirDefaultConstant or MirFormDefault or MirBlockParameter or MirIntegerConvert or MirFloatingConvert
				or MirScalarUnary or MirScalarBinary => instruction is MirValueInstruction value && ScalarPrimitiveFacts.IsScalar(value.Type),
			MirStorageBegin begin => ScalarPrimitiveFacts.IsScalar(body.Locals[begin.Local.Ordinal].Type),
			MirInitialize initialize => ScalarPrimitiveFacts.IsScalar(body.Locals[initialize.Local.Ordinal].Type),
			MirLocalAddress => true,
			MirDereferenceAddress dereference => ReferenceTarget(body, dereference.Reference).HasValue,
			MirFieldAddress field => PlaceTarget(body, field.Receiver).HasValue,
			MirBorrow borrow => PlaceTarget(body, borrow.Place).HasValue,
			MirQualifyReference qualify => ReferenceTarget(body, qualify.Operand).HasValue,
			MirRead read when body.StorageShapes.GetValueOrDefault(read.Type) is HirReferenceShape => ParameterSlot(body, read.Place).HasValue,
			MirRead read => ScalarPrimitiveFacts.IsScalar(read.Type) && PlaceTarget(body, read.Place).HasValue,
			MirStore store => Instruction(body, store.Place) is MirPlaceInstruction place
				&& ScalarPrimitiveFacts.IsScalar(place.Type) && PlaceTarget(body, store.Place).HasValue,
			MirIntrinsic intrinsic => intrinsic.Selection.Intrinsic is { } selected && selected.Matches(intrinsic.Selection),
			MirInvoke call => call.Arguments.Length == call.Selection.Signature.Parameters.Length
				&& (call.Receiver is not { } receiver || PlaceTarget(body, receiver).HasValue)
				&& call.Selection.Signature.Parameters.Select((parameter, index) => (parameter, index)).All(entry =>
					entry.parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(entry.parameter.Type)
					|| (entry.parameter.PassingMode is HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference)
						&& ReferenceTarget(body, call.Arguments[entry.index]).HasValue),
			_ => false
		};
	}

	/// <summary>
	/// Maps the target body's parameter ordinal to the caller's actual
	/// receiver place or evaluated argument. Receiver slot zero is not
	/// part of the declared argument vector in a selected instance call.
	/// </summary>
	private static int? ParameterTarget(MirBody body, MirInvoke call, int ordinal)
	{
		var receiverCount = call.Selection.ReceiverParameterCount;
		if (ordinal < receiverCount)
			return call.Receiver is { } receiver ? PlaceTarget(body, receiver) : null;

		return ReferenceTarget(body, call.Arguments[ordinal - receiverCount]);
	}

	private static ImmutableHashSet<int> DirectWrites(MirBody body)
	{
		var writes = ImmutableHashSet.CreateBuilder<int>();
		foreach (var store in body.Blocks.SelectMany(block => block.Instructions.OfType<MirStore>()))
		{
			var target = PlaceTarget(body, store.Place);
			if (target is >= 0)
				writes.Add(target.Value);
		}

		return writes.ToImmutable();
	}

	/// <summary>
	/// Resolves only stable parameter descriptor reads, qualifications
	/// and reborrows. No reference slot mutation or phi of references
	/// is admitted. Minus one denotes private scalar storage.
	/// </summary>
	private static int? ReferenceTarget(MirBody body, MirValueId value)
	{
		return Instruction(body, value) switch
		{
			MirRead read => ParameterSlot(body, read.Place),
			MirQualifyReference qualify => ReferenceTarget(body, qualify.Operand),
			MirBorrow borrow => PlaceTarget(body, borrow.Place),
			_ => null
		};
	}

	private static int? PlaceTarget(MirBody body, MirPlaceId place)
	{
		return Instruction(body, place) switch
		{
			MirLocalAddress local when ScalarPrimitiveFacts.IsScalar(local.Type) => -1,
			MirDereferenceAddress dereference => ReferenceTarget(body, dereference.Reference),
			MirFieldAddress field => PlaceTarget(body, field.Receiver),
			_ => null
		};
	}

	private static int? ParameterSlot(MirBody body, MirPlaceId place)
	{
		return Instruction(body, place) is MirLocalAddress local
			&& local.Local.Ordinal < body.Signature.Parameters.Length
			&& body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape
			? local.Local.Ordinal : null;
	}

	private static MirInstruction Instruction(MirBody body, MirPlaceId place)
	{
		return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
	}

	private static MirInstruction Instruction(MirBody body, MirValueId value)
	{
		return body.Blocks[value.Block.Ordinal].Instructions[value.Ordinal];
	}
}
