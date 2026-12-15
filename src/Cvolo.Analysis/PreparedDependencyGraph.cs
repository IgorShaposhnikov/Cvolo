using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Resolution of a dependency in the current prepared definition
/// schedule. External declaration availability is not a proof of
/// the imported implementation or its effects.
/// </summary>
internal enum PreparedDependencyResolution
{
	LocalMir,
	LocalUnavailable,
	ExternalDeclaration,
	Missing,
	Ambiguous,
	Indirect,
	GlobalDefinition,
	GlobalDeclaration,
	StorageMismatch,
	CallableMismatch
}

internal enum PreparedDependencyKind
{
	Call,
	NativeCall,
	Constructor,
	Iterator,
	Destructor,
	FunctionAddress,
	DelegateTarget,
	GeneratedBody,
	GlobalStorage,
	StaticRelocation,
	StaticForwarder,
	IndirectCall
}

/// <summary>
/// One dependency from a represented graph or a static initializer.
/// Local and generated edges retain the exact MIR object, not a
/// reconstructed signature or a separately lowered equivalent graph.
/// </summary>
internal sealed record PreparedDependency(PreparedDependencyKind Kind, TypeIdentity Target,
	PreparedDependencyResolution Resolution, MirBody? Body = null)
{
	internal HirSignature? Signature { get; init; }
	internal HirReceiver? Receiver { get; init; }
	internal HirGlobalStorage? Storage { get; init; }
	internal HirGlobalInitializer? StaticInitializer { get; init; }

	/// <summary>
	/// A resolved receipt must still describe the exact request retained
	/// by the originating graph. A resolution cannot convert a callable
	/// request into a satisfied storage or indirect dependency.
	/// </summary>
	internal bool MatchesRequest(PreparedDependency request)
	{
		if (Kind != request.Kind || !Target.Equals(request.Target)
			|| !ReferenceEquals(Signature, request.Signature) || !ReferenceEquals(Receiver, request.Receiver)
			|| !ReferenceEquals(Storage, request.Storage) || !ReferenceEquals(StaticInitializer, request.StaticInitializer))
			return false;

		if (Kind == PreparedDependencyKind.GeneratedBody)
			return Resolution == PreparedDependencyResolution.LocalMir && ReferenceEquals(Body, request.Body);

		if (Kind == PreparedDependencyKind.IndirectCall)
			return Resolution == PreparedDependencyResolution.Indirect && Body is null;

		if (Kind == PreparedDependencyKind.GlobalStorage)
			return Body is null && Resolution is (PreparedDependencyResolution.GlobalDefinition or PreparedDependencyResolution.GlobalDeclaration
				or PreparedDependencyResolution.Missing or PreparedDependencyResolution.Ambiguous or PreparedDependencyResolution.StorageMismatch);

		return Resolution is not (PreparedDependencyResolution.GlobalDefinition or PreparedDependencyResolution.GlobalDeclaration
			or PreparedDependencyResolution.StorageMismatch or PreparedDependencyResolution.Indirect)
			&& (Resolution == PreparedDependencyResolution.LocalMir || Body is null);
	}

	/// <summary>
	/// Checks the complete selected transport against the local definition.
	/// Invocation signatures exclude the synthetic receiver; formation,
	/// optional and iterator signatures include it. Source origin and
	/// display spelling are not part of the callee's transport contract.
	/// Identity-only cleanup and relocation edges retain their explicit
	/// narrower evidence.
	/// </summary>
	internal bool MatchesLocalSignature(HirSignature target, TypeIdentity? constructorOwner = null)
	{
		if (!Target.Equals(target.Callable) || (Kind == PreparedDependencyKind.Constructor) != (constructorOwner is not null))
			return false;

		if (Signature is not { } selected)
			return Receiver is null && constructorOwner is null;

		if (!selected.Callable.Equals(Target) || !Equals(selected.ReturnArrayState, target.ReturnArrayState))
			return false;

		// A constructor invocation produces the nominal value, but its
		// body initializes a supplied destination and returns void. The
		// exact owner and selected destination capability bind the two.
		if (constructorOwner is not null)
		{
			if (!selected.ReturnType.Equals(constructorOwner) || !target.ReturnType.Equals(TypeSymbol.Void.Identity)
				|| Receiver is not { PassingMode: HirPassingMode.MutableReference } destination
				|| destination.Source.Kind is not (HirReceiverKind.ConstructorDestination or HirReceiverKind.DelegatingDestination)
				|| !Equals(destination.Source.Type, constructorOwner) || !destination.ParameterType.MatchesReference(constructorOwner, true))
				return false;
		}
		else if (!selected.ReturnType.Equals(target.ReturnType))
		{
			return false;
		}

		var receiverCount = Receiver is null ? 0 : 1;
		if (target.Parameters.Length != selected.Parameters.Length + receiverCount)
			return false;

		if (Receiver is { } receiver && (!target.Parameters[0].Type.Equals(receiver.ParameterType)
			|| target.Parameters[0].PassingMode != receiver.PassingMode))
			return false;

		return Enumerable.SequenceEqual(target.Parameters.Skip(receiverCount), selected.Parameters);
	}
}

internal sealed record PreparedDependencyRoot(PreparedFunctionBody Definition, HirBody? Hir, MirLoweringResult? Mir)
{
	/// <summary>
	/// A represented body must belong to this exact scheduled callable
	/// and HIR revision, not merely share its signature or source spelling.
	/// </summary>
	internal bool HasCallableMismatch => Hir is not null && !Hir.Signature.Callable.Equals(Definition.CallableIdentity)
		|| Mir is MirLoweredBody lowered && (Hir is null || !ReferenceEquals(lowered.Body.SourceRevision, Hir.Revision)
			|| !lowered.Body.Signature.Callable.Equals(Definition.CallableIdentity));

	internal MirBody? Graph => HasCallableMismatch ? null : (Mir as MirLoweredBody)?.Body;
}

internal sealed record PreparedDependencyNode(MirBody Graph, ImmutableArray<PreparedDependency> Dependencies);

/// <summary>
/// Inventory of represented transitive dependencies rooted in the
/// actual prepared definition schedule and static storage demand.
/// Missing roots, unavailable local targets, indirect calls and
/// external declarations remain distinct; this is not a capability
/// to emit a fully verified module.
/// </summary>
internal sealed class PreparedDependencyGraph
{
	internal PreparedDependencyGraph(ImmutableArray<PreparedDependencyRoot> roots,
		ImmutableArray<PreparedDependencyNode> nodes, ImmutableArray<PreparedDependency> staticRelocations)
	{
		Roots = roots;
		Nodes = nodes;
		StaticRelocations = staticRelocations;
	}

	internal ImmutableArray<PreparedDependencyRoot> Roots { get; }
	internal ImmutableArray<PreparedDependencyNode> Nodes { get; }
	internal ImmutableArray<PreparedDependency> StaticRelocations { get; }

	/// <summary>
	/// Reconstructs the root requests from the selected source
	/// publication inventory. The closure must not make a different
	/// HIR or MIR object a member merely because its callable matches.
	/// </summary>
	internal static ImmutableArray<PreparedDependencyRoot> CaptureRoots(ImmutableArray<PreparedFunctionBody> definitions,
		ImmutableArray<PreparedBodyEntry> inventory)
	{
		var entries = inventory.ToDictionary(entry => entry.Declaration, ReferenceEqualityComparer.Instance);
		return definitions.Select(definition =>
		{
			var entry = entries.GetValueOrDefault(definition.Source);
			return new PreparedDependencyRoot(definition, (entry?.Hir as HirConcreteBody)?.Body,
				entry is { Selected: true } ? entry.Mir : null);
		}).ToImmutableArray();
	}

	/// <summary>
	/// A defined static relocation belongs to its exact initializer, not
	/// only to its callable. Two storage slots may select the same target.
	/// Imported declarations contribute no initializer demand.
	/// </summary>
	internal static ImmutableArray<PreparedDependency> CaptureStaticRequests(ImmutableArray<PreparedGlobalStorage> globals, PreparedMirInspection inspection)
	{
		var result = ImmutableArray.CreateBuilder<PreparedDependency>();
		foreach (var global in globals)
		{
			if (global.DefinesStorage && global.BoundInitializer is { Callable: { } callable } initializer)
			{
				result.Add(new PreparedDependency(PreparedDependencyKind.StaticRelocation, callable, PreparedDependencyResolution.Missing)
				{
					StaticInitializer = initializer
				});

				var source = initializer.ForwardingBody;
				var graph = source is null ? null : inspection.FindCheckedGraph(source);
				result.Add(new PreparedDependency(PreparedDependencyKind.StaticForwarder, source?.Signature.Callable ?? callable,
					graph is null ? PreparedDependencyResolution.LocalUnavailable : PreparedDependencyResolution.LocalMir, graph)
				{
					StaticInitializer = initializer,
					Signature = source?.Signature
				});
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Enumerates the represented requests directly from a graph, without
	/// consulting a mutable registry or resolving any new overloads.
	/// Both closure construction and completeness inspection consume this
	/// sequence; generated bodies retain their exact graph identities.
	/// </summary>
	internal static ImmutableArray<PreparedDependency> CaptureRequests(MirBody graph)
	{
		var dependencies = ImmutableArray.CreateBuilder<PreparedDependency>();
		foreach (var instruction in graph.Blocks.SelectMany(block => block.Instructions))
		{
			switch (instruction)
			{
				case MirInvoke call:
					var kind = call.Selection.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination
						? PreparedDependencyKind.Constructor : PreparedDependencyKind.Call;
					AddCallable(kind, call.Selection.Signature, call.Selection.Receiver);
					break;
				case MirNativeInvoke call:
					AddCallable(PreparedDependencyKind.NativeCall, call.Selection.Signature, call.Selection.Receiver);
					break;
				case MirFormatPart { Selection: HirMemberFormatting member }:
					AddCallable(PreparedDependencyKind.Call, member.Target);
					break;
				case MirOptionalInvoke call:
					AddCallable(PreparedDependencyKind.Call, call.Signature);
					break;
				case MirIteratorInvoke call:
					AddCallable(PreparedDependencyKind.Iterator, call.Phase switch
					{
						MirIteratorPhase.GetEnumerator => call.Selection.GetEnumerator,
						MirIteratorPhase.MoveNext => call.Selection.MoveNext,
						MirIteratorPhase.Current => call.Selection.Current,
						_ => throw new InvalidOperationException("Unknown verified iterator phase.")
					});
					break;
				case MirConstruct construct:
					AddCallable(PreparedDependencyKind.Constructor, construct.Selection.Signature, construct.Selection.Receiver);
					break;
				case MirConstructInto construct:
					AddCallable(PreparedDependencyKind.Constructor, construct.Selection.Signature, construct.Selection.Receiver);
					break;
				case MirBeginConstructorReplacement replacement:
					AddCallable(PreparedDependencyKind.Constructor, replacement.Selection.Signature, replacement.Selection.Receiver);
					if (replacement.Destructor is { } destructor)
						dependencies.Add(new PreparedDependency(PreparedDependencyKind.Destructor, destructor, PreparedDependencyResolution.Missing));
					break;
				case MirNativeFunctionAddress address:
					AddCallable(PreparedDependencyKind.FunctionAddress, address.Target);
					break;
				case MirFunctionDelegate formation:
					AddCallable(PreparedDependencyKind.DelegateTarget, formation.Target);
					AddGenerated(formation.Thunk);
					break;
				case MirBoundMethodDelegate formation:
					AddCallable(PreparedDependencyKind.DelegateTarget, formation.Target);
					AddGenerated(formation.Thunk);
					break;
				case MirLambda formation:
					AddGenerated(formation.Implementation);
					break;
				case MirDelegateInvoke call:
					dependencies.Add(new PreparedDependency(PreparedDependencyKind.IndirectCall,
						call.Selection.Signature.Callable, PreparedDependencyResolution.Indirect)
					{
						Signature = call.Selection.Signature
					});
					break;
			}
		}

		// The frozen storage contracts and destruction recipes are
		// conservative demand: they may contain a dormant alternative.
		foreach (var global in graph.GlobalStorage.Values)
		{
			dependencies.Add(new PreparedDependency(PreparedDependencyKind.GlobalStorage, global.Identity, PreparedDependencyResolution.Missing)
			{
				Storage = global
			});
		}

		foreach (var step in graph.DropRecipes.Values.SelectMany(recipe => recipe))
		{
			if (step.Kind == MirDropStepKind.InvokeDestructor && step.Callable is { } destructor)
				dependencies.Add(new PreparedDependency(PreparedDependencyKind.Destructor, destructor, PreparedDependencyResolution.Missing));
		}

		return dependencies.ToImmutable();

		void AddCallable(PreparedDependencyKind kind, HirSignature signature, HirReceiver? receiver = null)
		{
			dependencies.Add(new PreparedDependency(kind, signature.Callable, PreparedDependencyResolution.Missing)
			{
				Signature = signature,
				Receiver = receiver
			});
		}

		void AddGenerated(MirBody generated)
		{
			dependencies.Add(new PreparedDependency(PreparedDependencyKind.GeneratedBody,
				generated.Signature.Callable, PreparedDependencyResolution.LocalMir, generated));
		}
	}
}

public sealed partial class BindingContext
{
	/// <summary>
	/// Connects exact callable and storage identities without repeating
	/// overload resolution. Every selected definition remains a root,
	/// including bodies with no concrete HIR. The traversal follows
	/// embedded MIR graphs and terminates on recursive call cycles.
	/// </summary>
	internal PreparedDependencyGraph InspectExecutableDependencies(ImmutableArray<PreparedFunctionBody> definitions,
		ImmutableArray<PreparedFunctionSignature> signatures, ImmutableArray<PreparedBodyEntry> inventory,
		ImmutableArray<PreparedGlobalStorage> globals, PreparedMirInspection inspection)
	{
		var roots = PreparedDependencyGraph.CaptureRoots(definitions, inventory);

		var resolver = new PreparedDependencyResolver(roots, signatures, globals);
		var visited = new HashSet<MirBody>(ReferenceEqualityComparer.Instance);
		var pending = new Queue<MirBody>();
		var nodes = ImmutableArray.CreateBuilder<PreparedDependencyNode>();
		foreach (var root in roots)
		{
			if (root.Graph is { } graph)
				Enqueue(graph);
		}

		foreach (var global in globals)
		{
			if (global.DefinesStorage && global.BoundInitializer?.ForwardingBody is { } forwarder)
				inspection.Lower(forwarder);
		}

		var relocations = PreparedDependencyGraph.CaptureStaticRequests(globals, inspection).Select(resolver.Resolve).ToImmutableArray();
		foreach (var relocation in relocations)
		{
			if (relocation.Body is { } graph)
				Enqueue(graph);
		}

		while (pending.TryDequeue(out var graph))
		{
			var dependencies = ImmutableArray.CreateBuilder<PreparedDependency>();
			foreach (var request in PreparedDependencyGraph.CaptureRequests(graph))
			{
				var resolved = resolver.Resolve(request);
				if (resolved.Body is { } target)
					Enqueue(target);

				dependencies.Add(resolved);
			}

			nodes.Add(new PreparedDependencyNode(graph, dependencies.ToImmutable()));
		}

		return new PreparedDependencyGraph(roots, nodes.ToImmutable(), relocations);

		void Enqueue(MirBody graph)
		{
			if (visited.Add(graph))
				pending.Enqueue(graph);
		}
	}
}

/// <summary>
/// Resolves only frozen requests against the same prepared schedules.
/// Closure construction and coverage inspection share this resolver;
/// it never consults a live registry, binds syntax or lowers another body.
/// </summary>
internal sealed class PreparedDependencyResolver
{
	private readonly ILookup<TypeIdentity, PreparedDependencyRoot> _local;
	private readonly HashSet<TypeIdentity> _external = [];
	private readonly ILookup<TypeIdentity, PreparedGlobalStorage> _storage;

	internal PreparedDependencyResolver(ImmutableArray<PreparedDependencyRoot> roots,
		ImmutableArray<PreparedFunctionSignature> signatures, ImmutableArray<PreparedGlobalStorage> globals)
	{
		_local = roots.Where(root => root.Definition.CallableIdentity is not null).ToLookup(root => root.Definition.CallableIdentity!);
		_storage = globals.ToLookup(global => global.Storage.Identity);
		foreach (var signature in signatures)
		{
			if (!signature.IsExternalDeclaration && signature.Declaration is not (ExternDeclarationSyntax or ExternBlockFunctionSyntax))
				continue;

			if (signature.CallableIdentity is { } identity)
				_external.Add(identity);
		}
	}

	internal PreparedDependency Resolve(PreparedDependency request)
	{
		if (request.Kind is PreparedDependencyKind.GeneratedBody or PreparedDependencyKind.IndirectCall or PreparedDependencyKind.StaticForwarder)
			return request;

		if (request.Kind == PreparedDependencyKind.GlobalStorage)
		{
			var storage = _storage[request.Target].ToArray();
			var resolution = storage.Length switch
			{
				0 => PreparedDependencyResolution.Missing,
				> 1 => PreparedDependencyResolution.Ambiguous,
				_ when storage[0].Storage != request.Storage => PreparedDependencyResolution.StorageMismatch,
				_ when storage[0].DefinesStorage => PreparedDependencyResolution.GlobalDefinition,
				_ => PreparedDependencyResolution.GlobalDeclaration
			};
			return request with { Resolution = resolution };
		}

		var candidates = _local[request.Target].ToArray();
		var declaredExternally = _external.Contains(request.Target);
		if (candidates.Length > 1 || candidates.Length != 0 && declaredExternally)
			return request with { Resolution = PreparedDependencyResolution.Ambiguous };

		if (candidates.Length == 1)
		{
			if (candidates[0].HasCallableMismatch
				|| candidates[0].Hir is { } hir && !request.MatchesLocalSignature(hir.Signature, hir.ConstructorOwner))
				return request with { Resolution = PreparedDependencyResolution.CallableMismatch };

			if (candidates[0].Graph is not { } graph)
				return request with { Resolution = PreparedDependencyResolution.LocalUnavailable };

			if (!request.MatchesLocalSignature(graph.Signature, graph.ConstructorOwner))
				return request with { Resolution = PreparedDependencyResolution.CallableMismatch };

			return request with { Resolution = PreparedDependencyResolution.LocalMir, Body = graph };
		}

		return declaredExternally ? request with { Resolution = PreparedDependencyResolution.ExternalDeclaration } : request;
	}
}
