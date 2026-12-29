using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Resolution of a dependency in the current prepared definition
/// schedule. External declaration availability is not a proof of
/// the imported implementation or its effects.
/// </summary>
internal enum PreparedDependencyResolution
{
	/// <summary>
	/// Resolves to a local lowered MIR body.
	/// </summary>
	LocalMir,

	/// <summary>
	/// Matches a local callable but has no selected graph available.
	/// </summary>
	LocalUnavailable,

	/// <summary>
	/// Resolves only to an external declaration without a local implementation.
	/// </summary>
	ExternalDeclaration,

	/// <summary>
	/// Finds no local definition or external declaration.
	/// </summary>
	Missing,

	/// <summary>
	/// Finds multiple candidate definitions or conflicting external declarations.
	/// </summary>
	Ambiguous,

	/// <summary>
	/// Resolves through an indirect delegate invocation without a concrete target.
	/// </summary>
	Indirect,

	/// <summary>
	/// Matches a defined static or global storage symbol.
	/// </summary>
	GlobalDefinition,

	/// <summary>
	/// Matches only a declared static or global storage symbol.
	/// </summary>
	GlobalDeclaration,

	/// <summary>
	/// Matches the storage identity but not the requested storage object.
	/// </summary>
	StorageMismatch,

	/// <summary>
	/// Matches a callable identity whose signature or HIR revision disagrees.
	/// </summary>
	CallableMismatch
}

/// <summary>
/// Category of a request edge retained by the prepared dependency inventory.
/// </summary>
internal enum PreparedDependencyKind
{
	/// <summary>
	/// An ordinary callable invocation resolved through a selected signature.
	/// </summary>
	Call,

	/// <summary>
	/// A native callable invocation resolved through a selected signature.
	/// </summary>
	NativeCall,

	/// <summary>
	/// A constructor formation or destination-initializing invocation.
	/// </summary>
	Constructor,

	/// <summary>
	/// An iterator phase invocation on a selected iterator callable.
	/// </summary>
	Iterator,

	/// <summary>
	/// A destructor invocation selected by cleanup or replacement steps.
	/// </summary>
	Destructor,

	/// <summary>
	/// A function or native address request without immediate invocation.
	/// </summary>
	FunctionAddress,

	/// <summary>
	/// A delegate formation targeting one callable implementation.
	/// </summary>
	DelegateTarget,

	/// <summary>
	/// A compiler-generated body such as a thunk or lambda implementation.
	/// </summary>
	GeneratedBody,

	/// <summary>
	/// A frozen global storage declaration or definition.
	/// </summary>
	GlobalStorage,

	/// <summary>
	/// A static initializer relocation request.
	/// </summary>
	StaticRelocation,

	/// <summary>
	/// A static forwarding body request for an initialized global.
	/// </summary>
	StaticForwarder,

	/// <summary>
	/// A delegate invocation resolved indirectly through its dynamic target.
	/// </summary>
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
		if (Kind != request.Kind)
			return false;

		if (!Target.Equals(request.Target))
			return false;

		if (!ReferenceEquals(Signature, request.Signature))
			return false;

		if (!ReferenceEquals(Receiver, request.Receiver))
			return false;

		if (!ReferenceEquals(Storage, request.Storage))
			return false;

		if (!ReferenceEquals(StaticInitializer, request.StaticInitializer))
			return false;

		if (Kind == PreparedDependencyKind.GeneratedBody)
			return Resolution == PreparedDependencyResolution.LocalMir && ReferenceEquals(Body, request.Body);

		if (Kind == PreparedDependencyKind.IndirectCall)
			return Resolution == PreparedDependencyResolution.Indirect && Body is null;

		if (Kind == PreparedDependencyKind.GlobalStorage)
		{
			if (Body is not null)
				return false;

			return Resolution is PreparedDependencyResolution.GlobalDefinition
				or PreparedDependencyResolution.GlobalDeclaration
				or PreparedDependencyResolution.Missing
				or PreparedDependencyResolution.Ambiguous
				or PreparedDependencyResolution.StorageMismatch;
		}

		if (Resolution is PreparedDependencyResolution.GlobalDefinition
			or PreparedDependencyResolution.GlobalDeclaration
			or PreparedDependencyResolution.StorageMismatch
			or PreparedDependencyResolution.Indirect)
			return false;

		return Resolution == PreparedDependencyResolution.LocalMir || Body is null;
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
		if (constructorOwner is null)
		{
			if (!selected.ReturnType.Equals(target.ReturnType))
				return false;
		}
		else
		{
			if (!selected.ReturnType.Equals(constructorOwner))
				return false;

			if (!target.ReturnType.Equals(TypeSymbol.Void.Identity))
				return false;

			if (Receiver is not { PassingMode: HirPassingMode.MutableReference } destination)
				return false;

			if (destination.Source.Kind is not (HirReceiverKind.ConstructorDestination or HirReceiverKind.DelegatingDestination))
				return false;

			if (!Equals(destination.Source.Type, constructorOwner))
				return false;

			if (!destination.ParameterType.MatchesReference(constructorOwner, true))
				return false;
		}

		var receiverCount = Receiver is null ? 0 : 1;
		if (target.Parameters.Length != selected.Parameters.Length + receiverCount)
			return false;

		if (Receiver is { } receiver)
		{
			if (!target.Parameters[0].Type.Equals(receiver.ParameterType))
				return false;

			if (target.Parameters[0].PassingMode != receiver.PassingMode)
				return false;
		}

		return Enumerable.SequenceEqual(target.Parameters.Skip(receiverCount), selected.Parameters);
	}
}

/// <summary>
/// One scheduled definition together with its published HIR and selected MIR.
/// </summary>
internal sealed record PreparedDependencyRoot(PreparedFunctionBody Definition, HirBody? Hir, MirLoweringResult? Mir)
{
	/// <summary>
	/// A represented body must belong to this exact scheduled callable
	/// and HIR revision, not merely share its signature or source spelling.
	/// </summary>
	internal bool HasCallableMismatch
	{
		get
		{
			if (Hir is not null && !Hir.Signature.Callable.Equals(Definition.CallableIdentity))
				return true;

			if (Mir is not MirLoweredBody lowered)
				return false;

			if (Hir is null)
				return true;

			if (!ReferenceEquals(lowered.Body.SourceRevision, Hir.Revision))
				return true;

			return !lowered.Body.Signature.Callable.Equals(Definition.CallableIdentity);
		}
	}

	internal MirBody? Graph => HasCallableMismatch ? null : (Mir as MirLoweredBody)?.Body;
}

/// <summary>
/// One represented MIR graph and its captured dependency requests.
/// </summary>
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
	/// <summary>
	/// Captures the captured root, node and static relocation inventories.
	/// </summary>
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
		var entries = inventory.ToDictionary<PreparedBodyEntry, SyntaxNode>(entry => entry.Declaration, ReferenceEqualityComparer.Instance);

		return definitions
			.Select(CreateRoot)
			.ToImmutableArray();

		// <summary>
		// Resolves the published HIR and selected MIR entry for one scheduled definition.
		// </summary>
		PreparedDependencyRoot CreateRoot(PreparedFunctionBody definition)
		{
			var entry = entries.GetValueOrDefault(definition.Source);

			return new PreparedDependencyRoot(definition, (entry?.Hir as HirConcreteBody)?.Body,
				entry is { Selected: true } ? entry.Mir : null);
		}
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
				result.Add(new PreparedDependency(
					PreparedDependencyKind.StaticForwarder,
					source?.Signature.Callable ?? callable,
					graph is null ? PreparedDependencyResolution.LocalUnavailable : PreparedDependencyResolution.LocalMir,
					graph)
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
						? PreparedDependencyKind.Constructor
						: PreparedDependencyKind.Call;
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
					var selectedSignature = call.Phase switch
					{
						MirIteratorPhase.GetEnumerator => call.Selection.GetEnumerator,
						MirIteratorPhase.MoveNext => call.Selection.MoveNext,
						MirIteratorPhase.Current => call.Selection.Current,
						_ => throw new InvalidOperationException("Unknown verified iterator phase.")
					};
					AddCallable(PreparedDependencyKind.Iterator, selectedSignature);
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
					{
						dependencies.Add(new PreparedDependency(PreparedDependencyKind.Destructor, destructor, PreparedDependencyResolution.Missing));
					}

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
					dependencies.Add(new PreparedDependency(
						PreparedDependencyKind.IndirectCall,
						call.Selection.Signature.Callable,
						PreparedDependencyResolution.Indirect)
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
			{
				dependencies.Add(new PreparedDependency(PreparedDependencyKind.Destructor, destructor, PreparedDependencyResolution.Missing));
			}
		}

		return dependencies.ToImmutable();

		// <summary>
		// Records one unresolved callable dependency for later schedule resolution.
		// </summary>
		void AddCallable(PreparedDependencyKind kind, HirSignature signature, HirReceiver? receiver = null)
		{
			dependencies.Add(new PreparedDependency(kind, signature.Callable, PreparedDependencyResolution.Missing)
			{
				Signature = signature,
				Receiver = receiver
			});
		}

		// <summary>
		// Records one generated body request against its exact MIR graph.
		// </summary>
		void AddGenerated(MirBody generated)
		{
			dependencies.Add(new PreparedDependency(
				PreparedDependencyKind.GeneratedBody,
				generated.Signature.Callable,
				PreparedDependencyResolution.LocalMir,
				generated));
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
			{
				Enqueue(graph);
			}
		}

		foreach (var global in globals)
		{
			if (global.DefinesStorage && global.BoundInitializer?.ForwardingBody is { } forwarder)
			{
				inspection.Lower(forwarder);
			}
		}

		var relocations = PreparedDependencyGraph.CaptureStaticRequests(globals, inspection)
			.Select(resolver.Resolve)
			.ToImmutableArray();

		foreach (var relocation in relocations)
		{
			if (relocation.Body is { } graph)
			{
				Enqueue(graph);
			}
		}

		while (pending.TryDequeue(out var graph))
		{
			var dependencies = ImmutableArray.CreateBuilder<PreparedDependency>();

			foreach (var request in PreparedDependencyGraph.CaptureRequests(graph))
			{
				var resolved = resolver.Resolve(request);
				if (resolved.Body is { } target)
				{
					Enqueue(target);
				}

				dependencies.Add(resolved);
			}

			nodes.Add(new PreparedDependencyNode(graph, dependencies.ToImmutable()));
		}

		return new PreparedDependencyGraph(roots, nodes.ToImmutable(), relocations);

		// <summary>
		// Enqueues each reached MIR graph once so recursive call cycles terminate.
		// </summary>
		void Enqueue(MirBody graph)
		{
			if (visited.Add(graph))
			{
				pending.Enqueue(graph);
			}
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

	/// <summary>
	/// Indexes local roots, external declarations and storage slots once.
	/// </summary>
	internal PreparedDependencyResolver(ImmutableArray<PreparedDependencyRoot> roots,
		ImmutableArray<PreparedFunctionSignature> signatures, ImmutableArray<PreparedGlobalStorage> globals)
	{
		_local = roots
			.Where(root => root.Definition.CallableIdentity is not null)
			.ToLookup(root => root.Definition.CallableIdentity!);
		_storage = globals.ToLookup(global => global.Storage.Identity);

		foreach (var signature in signatures)
		{
			if (!IsExternalDeclaration(signature))
				continue;

			if (signature.CallableIdentity is { } identity)
			{
				_external.Add(identity);
			}
		}
	}

	/// <summary>
	/// Resolves one frozen dependency request against the captured schedules.
	/// </summary>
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

		if (HasAmbiguousCandidates())
			return request with { Resolution = PreparedDependencyResolution.Ambiguous };

		if (candidates.Length == 1)
		{
			var candidate = candidates[0];
			if (candidate.HasCallableMismatch)
				return request with { Resolution = PreparedDependencyResolution.CallableMismatch };

			if (candidate.Hir is { } hir)
			{
				if (!request.MatchesLocalSignature(hir.Signature, hir.ConstructorOwner))
					return request with { Resolution = PreparedDependencyResolution.CallableMismatch };
			}

			if (candidate.Graph is not { } graph)
				return request with { Resolution = PreparedDependencyResolution.LocalUnavailable };

			if (!request.MatchesLocalSignature(graph.Signature, graph.ConstructorOwner))
				return request with { Resolution = PreparedDependencyResolution.CallableMismatch };

			return request with { Resolution = PreparedDependencyResolution.LocalMir, Body = graph };
		}

		return declaredExternally ? request with { Resolution = PreparedDependencyResolution.ExternalDeclaration } : request;

		// <summary>
		// Reports whether multiple or externally conflicting candidates make resolution ambiguous.
		// </summary>
		bool HasAmbiguousCandidates()
		{
			if (candidates.Length > 1)
				return true;

			return candidates.Length != 0 && declaredExternally;
		}
	}

	/// <summary>
	/// Checks whether a signature is explicitly declared as an external import.
	/// </summary>
	private static bool IsExternalDeclaration(PreparedFunctionSignature signature)
	{
		if (signature.IsExternalDeclaration)
			return true;

		return signature.Declaration is ExternDeclarationSyntax or ExternBlockFunctionSyntax;
	}
}
