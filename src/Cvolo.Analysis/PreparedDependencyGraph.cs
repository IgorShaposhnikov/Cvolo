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

	/// <summary>
	/// A resolved receipt must still describe the exact request retained
	/// by the originating graph. A resolution cannot convert a callable
	/// request into a satisfied storage or indirect dependency.
	/// </summary>
	internal bool MatchesRequest(PreparedDependency request)
	{
		if (Kind != request.Kind || !Target.Equals(request.Target)
			|| !ReferenceEquals(Signature, request.Signature) || !ReferenceEquals(Receiver, request.Receiver)
			|| !ReferenceEquals(Storage, request.Storage))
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
		ImmutableArray<PreparedGlobalStorage> globals)
	{
		var entries = inventory.ToDictionary(entry => entry.Declaration, ReferenceEqualityComparer.Instance);
		var roots = definitions.Select(definition =>
		{
			var entry = entries.GetValueOrDefault(definition.Source);
			return new PreparedDependencyRoot(definition, (entry?.Hir as HirConcreteBody)?.Body,
				entry is { Selected: true } ? entry.Mir : null);
		}).ToImmutableArray();

		var local = roots.Where(root => root.Definition.CallableIdentity is not null)
			.ToLookup(root => root.Definition.CallableIdentity!);
		var external = new HashSet<TypeIdentity>();
		foreach (var signature in signatures)
		{
			if (!signature.IsExternalDeclaration && signature.Declaration is not (ExternDeclarationSyntax or ExternBlockFunctionSyntax))
				continue;

			if (signature.CallableIdentity is { } identity)
				external.Add(identity);
		}

		var storage = globals.ToLookup(global => global.Storage.Identity);
		var visited = new HashSet<MirBody>(ReferenceEqualityComparer.Instance);
		var pending = new Queue<MirBody>();
		var nodes = ImmutableArray.CreateBuilder<PreparedDependencyNode>();
		foreach (var root in roots)
		{
			if (root.Graph is { } graph)
				Enqueue(graph);
		}

		var relocations = ImmutableArray.CreateBuilder<PreparedDependency>();
		foreach (var global in globals)
		{
			if (global.DefinesStorage && global.BoundInitializer?.Callable is { } callable)
				relocations.Add(ResolveCallable(new PreparedDependency(PreparedDependencyKind.StaticRelocation, callable, PreparedDependencyResolution.Missing)));
		}

		while (pending.TryDequeue(out var graph))
		{
			var dependencies = ImmutableArray.CreateBuilder<PreparedDependency>();
			foreach (var request in PreparedDependencyGraph.CaptureRequests(graph))
			{
				if (request.Kind == PreparedDependencyKind.GeneratedBody)
				{
					Enqueue(request.Body!);
					dependencies.Add(request);
				}
				else if (request.Kind == PreparedDependencyKind.IndirectCall)
				{
					dependencies.Add(request);
				}
				else if (request.Storage is { } global)
				{
					var candidates = storage[global.Identity].ToArray();
					var resolution = candidates.Length switch
					{
						0 => PreparedDependencyResolution.Missing,
						> 1 => PreparedDependencyResolution.Ambiguous,
						_ when candidates[0].Storage != global => PreparedDependencyResolution.StorageMismatch,
						_ when candidates[0].DefinesStorage => PreparedDependencyResolution.GlobalDefinition,
						_ => PreparedDependencyResolution.GlobalDeclaration
					};
					dependencies.Add(request with { Resolution = resolution });
				}
				else
				{
					dependencies.Add(ResolveCallable(request));
				}
			}

			nodes.Add(new PreparedDependencyNode(graph, dependencies.ToImmutable()));
		}

		return new PreparedDependencyGraph(roots, nodes.ToImmutable(), relocations.ToImmutable());

		void Enqueue(MirBody graph)
		{
			if (visited.Add(graph))
				pending.Enqueue(graph);
		}

		PreparedDependency ResolveCallable(PreparedDependency edge)
		{
			var candidates = local[edge.Target].ToArray();
			var declaredExternally = external.Contains(edge.Target);
			if (candidates.Length > 1 || candidates.Length != 0 && declaredExternally)
				return edge with { Resolution = PreparedDependencyResolution.Ambiguous };

			if (candidates.Length == 1)
			{
				if (candidates[0].HasCallableMismatch
					|| candidates[0].Hir is { } hir && !edge.MatchesLocalSignature(hir.Signature, hir.ConstructorOwner))
					return edge with { Resolution = PreparedDependencyResolution.CallableMismatch };

				if (candidates[0].Graph is not { } graph)
					return edge with { Resolution = PreparedDependencyResolution.LocalUnavailable };

				if (!edge.MatchesLocalSignature(graph.Signature, graph.ConstructorOwner))
					return edge with { Resolution = PreparedDependencyResolution.CallableMismatch };

				Enqueue(graph);
				return edge with { Resolution = PreparedDependencyResolution.LocalMir, Body = graph };
			}

			return declaredExternally ? edge with { Resolution = PreparedDependencyResolution.ExternalDeclaration } : edge;
		}
	}
}
