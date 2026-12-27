using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// A concrete MIR operation or exit not covered by the current native
/// operation-family transport. This is migration evidence, not an
/// executable authorization or a substitute for structural verification.
/// </summary>
internal readonly record struct MirPhysicalOperationGap(MirBlockId Block, int? Ordinal, string Operation)
{
	public override string ToString()
	{
		return Ordinal is { } ordinal ? $"{Operation}@{Block.Ordinal}:{ordinal}" : $"{Operation}@{Block.Ordinal}:exit";
	}
}

/// <summary>
/// Managed admission and physical transport inventory for the MIR
/// consumer. This plan is not executable authorization on its own:
/// parity can represent unresolved external and indirect boundaries.
/// VerifiedModule additionally requires closed verification evidence.
/// </summary>
internal sealed class MirScalarModulePlan
{
	private MirScalarModulePlan(ImmutableArray<Body> bodies, ImmutableDictionary<TypeIdentity, TypeSymbol> types,
		ImmutableDictionary<TypeIdentity, StructLayoutPlan> structures, ImmutableDictionary<TypeIdentity, NativeTarget> nativeTargets,
		ImmutableDictionary<TypeIdentity, AbiSignaturePlan> delegateAbi, ImmutableDictionary<string, Body> staticForwarders, TypeSymbol? formatter,
		ImmutableDictionary<TypeIdentity, ImportedTarget> importedTargets)
	{
		Bodies = bodies;
		Types = types;
		Structures = structures;
		NativeTargets = nativeTargets;
		DelegateAbi = delegateAbi;
		StaticForwarders = staticForwarders;
		Formatter = formatter;
		ImportedTargets = importedTargets;
		ByCallable = bodies.ToImmutableDictionary(body => body.Graph.Signature.Callable);
	}

	internal sealed record Body(string Name, MirBody Graph, AbiSignaturePlan Abi, MirDebugBody Debug, MirPhysicalControlPlan Control)
	{
		/// <summary>
		/// Exact operations of admitted whole-live replacement transactions
		/// that borrow an existing owner's storage without owning a state slot.
		/// </summary>
		internal ImmutableDictionary<MirInstruction, MirPlaceId> WholeLiveReplacements { get; init; }
			= ImmutableDictionary.Create<MirInstruction, MirPlaceId>(ReferenceEqualityComparer.Instance);

		/// <summary>
		/// Ownership/effect revision receipt issued for this exact graph. The
		/// emitter consumes this composed contract and never chooses a
		/// different cleanup or effect authority.
		/// </summary>
		internal MirEffectRevisionReceipt? EffectRevision { get; init; }
		/// <summary>
		/// Exact effect evidence bound to the same revision as the graph and
		/// receipt; retained so consumers can revalidate the cleanup contract
		/// without consulting source maps.
		/// </summary>
		internal MirCallEffects? Effects { get; init; }
	}
	internal sealed record NativeTarget(string Name, AbiSignaturePlan Abi);
	internal sealed record ImportedTarget(PreparedFunctionSignature Declaration, AbiSignaturePlan Abi, PackageArtifactAuthorization? Authorization, SdkInterfaceReceipt? Sdk = null);

	internal ImmutableArray<Body> Bodies { get; }
	internal ImmutableDictionary<TypeIdentity, TypeSymbol> Types { get; }
	internal ImmutableDictionary<TypeIdentity, StructLayoutPlan> Structures { get; }
	internal ImmutableDictionary<TypeIdentity, Body> ByCallable { get; }
	internal ImmutableDictionary<TypeIdentity, NativeTarget> NativeTargets { get; }
	internal ImmutableDictionary<TypeIdentity, ImportedTarget> ImportedTargets { get; }
	internal ImmutableDictionary<TypeIdentity, AbiSignaturePlan> DelegateAbi { get; }
	internal ImmutableDictionary<string, Body> StaticForwarders { get; }
	internal TypeSymbol? Formatter { get; }

	internal static MirScalarModulePlan Create(PreparedExecutableCompilation compilation)
	{
		if (compilation.Coverage.Gaps.Any(gap => !IsContractCheckedBoundary(gap)) || (compilation.Functions.IsEmpty && !compilation.HasDefinitionFilter)
			|| compilation.HasUnauthorizedExternalUnits
			|| compilation.VerifiedDemand.Globals.Any(global => !global.DefinesStorage && !global.SupportsForeignTransport && !SdkInterfaceReceipt.TryCaptureStorage(compilation, global, true, out _) && !global.SupportsImportedPackageStorage(compilation))
			|| compilation.PhysicalContracts.HasUnavailableContracts
			|| compilation.Coverage.Proofs.Length != compilation.Dependencies.Nodes.Length
			|| compilation.VerifiedDemand.Signatures.Any(signature => signature.Declaration is not (ExternDeclarationSyntax or ExternBlockFunctionSyntax)
				&& !signature.IsExternalDeclaration && !compilation.Functions.Any(definition => definition.CallableIdentity is not null
					&& definition.CallableIdentity.Equals(signature.CallableIdentity) && definition.EmissionName == signature.EmissionName)))
			throw new InvalidOperationException($"Scalar MIR module has unresolved or unsupported module demand: {string.Join(", ", compilation.Coverage.Gaps.Select(gap => $"{gap.Kind}:{gap.Definition?.EmissionName}").Distinct())}; {compilation.PhysicalContracts.DescribeUnavailableContracts()}.");

		var types = ImmutableDictionary.CreateBuilder<TypeIdentity, TypeSymbol>();
		types.Add(TypeSymbol.Void.Identity, TypeSymbol.Void);
		var bodies = ImmutableArray.CreateBuilder<Body>();
		var structures = ImmutableDictionary.CreateBuilder<TypeIdentity, StructLayoutPlan>();
		var nativeTargets = ImmutableDictionary.CreateBuilder<TypeIdentity, NativeTarget>();
		var importedTargets = CaptureImportedTargets(compilation);
		var nativeObjectTypes = compilation.VerifiedDemand.Globals.SelectMany(global => global.ForeignObjectTypes()).ToHashSet();
		var capturing = new HashSet<TypeIdentity>();
		var delegateAbi = ImmutableDictionary.CreateBuilder<TypeIdentity, AbiSignaturePlan>();
		foreach (var instruction in compilation.Dependencies.Nodes.SelectMany(node => node.Graph.Blocks).SelectMany(block => block.Instructions))
		{
			var target = instruction switch
			{
				MirNativeInvoke call => (call.Selection.Signature.Callable, call.Abi),
				MirNativeFunctionAddress address => (address.Target.Callable, address.Abi),
				_ => default
			};
			if (target.Item1 is null)
				continue;

			var names = compilation.VerifiedDemand.Signatures.Where(signature => Equals(signature.CallableIdentity, target.Item1))
				.Select(signature => signature.EmissionName).Distinct(StringComparer.Ordinal).ToArray();
			if (names.Length != 1 || !compilation.PhysicalContracts.NativeAbi.TryGetValue(target.Item2, out var receipt) || receipt is null
				|| nativeTargets.TryGetValue(target.Item1, out var existing) && !existing.Abi.IsCompatibleWith(receipt))
				throw new InvalidOperationException("MIR native operation has no unique prepared target and ABI.");

			nativeTargets[target.Item1] = new NativeTarget(names[0], receipt);
		}

		var releaseProofs = AdmitReleaseProofs(compilation);
		foreach (var root in compilation.Dependencies.Roots)
		{
			var graph = root.Graph;
			if (graph is null || root.Mir is not MirLoweredBody lowered || !ReferenceEquals(lowered.Body, graph)
				|| !releaseProofs.TryGetValue(graph, out var proof) || !ReferenceEquals(proof.Source, root.Hir))
				throw new InvalidOperationException("Scalar MIR root has no exact release proof.");
		}

		foreach (var node in compilation.Dependencies.Nodes)
		{
			var graph = node.Graph;
			if (!releaseProofs.TryGetValue(graph, out var proof))
				throw new InvalidOperationException("MIR generated or local body has no exact strict proof.");

			var root = compilation.Dependencies.Roots.SingleOrDefault(candidate => ReferenceEquals(candidate.Graph, graph));
			var generated = root is null;
			var name = root?.Definition.EmissionName ?? $"$mir.generated.{bodies.Count}";
			if (generated != (graph.LambdaOrigin is not null || graph.ForwardingThunk is not null)
				|| generated && proof.Source.LambdaOrigin is null && proof.Source.ForwardingThunk is null)
				throw new InvalidOperationException("MIR body kind does not match the prepared schedule.");

			var captured = new HashSet<TypeIdentity>();
			if (!SupportsForeignBooleanUses(graph))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {name} (foreign bool).");
			if (graph.CaptureSlots.Any(slot => !HirCopyableCallValue.SupportsCaptureStorage(slot.Type, graph.StorageShapes)
				|| !CaptureType(graph, slot.Type, captured)))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {name} (capture shape).");
			if (graph.GlobalStorage.Values.Any(global => global.IsForeign && !compilation.VerifiedDemand.Globals.Any(declaration => declaration.SupportsForeignTransport && declaration.Storage == global)
				|| !SupportsStaticType(graph, global.Type) && !(global.IsForeign && nativeObjectTypes.Contains(global.Type))
				|| !CaptureType(graph, global.Type, captured)))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {name} (global).");
			if (graph.Locals.Any(local => !CaptureType(graph, local.Type, captured)))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {name} (local).");
			if (!CaptureType(graph, graph.Signature.ReturnType, captured))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {name} (return).");
			if (graph.Signature.Parameters.Any(parameter => parameter.PassingMode is not (HirPassingMode.Value or HirPassingMode.ReadOnlyReference or HirPassingMode.MutableReference or HirPassingMode.RawPointer)
				|| !CaptureType(graph, parameter.Type, captured)))
				throw new InvalidOperationException($"Unsupported scalar MIR body: {name} (parameter).");

			if (graph.AllocationPlans.Any(plan => plan is null || !MirAllocationPlanValidator.IsValid(graph, plan))
			|| graph.PanicPlans.Any(plan => plan is null || !MirPanicPlanValidator.IsValid(graph, plan))
			|| graph.TextPlans.Any(plan => plan is null || !MirTextPlanValidator.IsValid(graph, plan)))
				throw new InvalidOperationException($"MIR body '{name}' has an invalid synthetic extension plan.");

			var wholeLiveReplacements = CaptureWholeLiveReplacements(graph);
			var control = MirPhysicalControlPlan.Capture(graph);
			var missingOperations = InspectOperationCoverage(graph, wholeLiveReplacements);
			if (!missingOperations.IsEmpty)
				throw new InvalidOperationException($"Unsupported scalar MIR operations in {name}: {string.Join(", ", missingOperations)}.");

			foreach (var block in graph.Blocks)
			{
				foreach (var instruction in block.Instructions)
				{
					if (instruction is MirValueInstruction value && !CaptureType(graph, value.Type, captured)
						|| instruction is MirPlaceInstruction place && !CaptureType(graph, place.Type, captured)
						|| instruction is MirHeapReserve reserve && (!CaptureType(graph, reserve.AllocatedType, captured)
							|| MirTypeContracts.IsOwned(reserve.Type, graph.StorageShapes) && !IsLeafOwner(graph, reserve.Type)))
						throw new InvalidOperationException($"Unsupported scalar MIR storage transport: {instruction.GetType().Name}.");

					if (instruction is MirHeapReserve heap)
					{
						var reservation = new MirPlaceId(block.Id, block.Instructions.IndexOf(instruction));
						var selectedPlan = graph.AllocationPlans.FirstOrDefault(plan => plan.Reservation == reservation);
						if (heap.Descriptor is not { } descriptor
							|| !descriptor.IsValid()
							|| !compilation.PhysicalContracts.TryGetStorage(heap.AllocatedType, out var receipt)
							|| receipt.Layout is not { } heapLayout
							|| !descriptor.MatchesLayout(heapLayout, compilation.Target.LayoutProvenance)
							|| selectedPlan is null || selectedPlan.Mode == MirAllocationMode.Synthetic
							|| !Equals(selectedPlan.Descriptor, descriptor))
							throw new InvalidOperationException($"MIR heap reservation differs from the authoritative layout: {name}.");
					}
				}
			}

			var signature = graph.Signature;
			AbiSignaturePlan abi;
			if (generated)
			{
				if (!compilation.PhysicalContracts.GeneratedAbi.TryGetValue(graph, out var generatedAbi) || generatedAbi is null)
					throw new InvalidOperationException("MIR generated callable has no prepared thunk ABI.");

				abi = generatedAbi;
			}
			else if (graph.ConstructorOwner is not null)
			{
				if (!compilation.PhysicalContracts.ConstructorAbi.TryGetValue(graph, out var constructorAbi) || constructorAbi is null)
					throw new InvalidOperationException("MIR constructor has no prepared destination ABI.");

				abi = constructorAbi;
			}
			else if (compilation.TryGetPreparedCallableAbi(signature.Callable, out var callableAbi))
			{
				abi = callableAbi;
			}
			else
			{
				throw new InvalidOperationException("MIR body has no exact prepared callable ABI.");
			}

			if (nativeTargets.TryGetValue(signature.Callable, out var nativeTarget) && !abi.IsCompatibleWith(nativeTarget.Abi))
				throw new InvalidOperationException("MIR native body and invocation disagree on transport.");

			if (abi.IsVariadic || abi.HasHiddenContext != generated
				|| abi.PhysicalParameterCount != signature.Parameters.Length + (abi.HasSRet ? 1 : 0) + (generated ? 1 : 0)
				|| !abi.Return.SemanticType.Identity.Equals(signature.ReturnType)
				|| !Enumerable.SequenceEqual(abi.Parameters.Select(parameter => parameter.SemanticType.Identity), signature.Parameters.Select(parameter => parameter.Type))
				|| !Equals(abi.Return.OwnershipState, signature.ReturnArrayState)
				|| !Enumerable.SequenceEqual(abi.Parameters.Select(parameter => parameter.OwnershipState), signature.Parameters.Select(parameter => parameter.ArrayState)))
				throw new InvalidOperationException("Scalar MIR body has no prepared direct ABI.");

			if (graph.NativeExport is { } export && (abi.Kind != AbiSignatureKind.Native || !export.Abi.Equals(abi.Identity)
				|| root is null || !compilation.VerifiedDemand.Signatures.Any(declaration => declaration.CallableIdentity?.Equals(signature.Callable) == true
					&& declaration.EmissionName == name && declaration.ExportAlias == export.LinkageName)))
				throw new InvalidOperationException("Native export has no exact verified declaration and ABI.");

			var debug = compilation.SourceSnapshot.CaptureDebug(graph);
			bodies.Add(new Body(name, graph, abi, debug, control)
			{
				WholeLiveReplacements = wholeLiveReplacements,
				EffectRevision = proof.Proof!.EffectRevision,
				Effects = proof.Effects
			});
		}

		foreach (var global in compilation.VerifiedDemand.Globals)
		{
			var identity = global.Type.Identity;
			if (ScalarPrimitiveFacts.IsScalar(identity) || global.Type is RawPointerTypeSymbol or DelegateTypeSymbol)
				continue;

			var graph = compilation.Dependencies.Nodes.Select(node => node.Graph)
				.FirstOrDefault(candidate => SupportsStaticType(candidate, identity)
					|| global.IsForeign && nativeObjectTypes.Contains(identity) && candidate.StorageShapes.ContainsKey(identity));
			if (graph is not null)
			{
				if (!CaptureType(graph, identity, new HashSet<TypeIdentity>()))
					throw new InvalidOperationException("Aggregate global disagrees with its represented concrete storage shape.");

				continue;
			}

			// Static formation is a distinct semantic root. An unused
			// definition must not require an unrelated executable body to
			// manufacture its storage contract.
			if (!global.SupportsDetachedStaticDefinition(compilation.PhysicalContracts)
				&& !global.SupportsIndependentForeignDeclaration(compilation.PhysicalContracts))
				throw new InvalidOperationException("Aggregate global has no admitted concrete storage shape.");
		}

		var staticForwarders = ImmutableDictionary.CreateBuilder<string, Body>(StringComparer.Ordinal);
		foreach (var global in compilation.VerifiedDemand.Globals.Where(global => global.DefinesStorage && global.BoundInitializer?.Callable is not null))
		{
			var initializer = global.BoundInitializer!;
			var relocation = compilation.Dependencies.StaticRelocations.Single(edge => edge.Kind == PreparedDependencyKind.StaticRelocation && ReferenceEquals(edge.StaticInitializer, initializer));
			var forwarder = compilation.Dependencies.StaticRelocations.Single(edge => edge.Kind == PreparedDependencyKind.StaticForwarder && ReferenceEquals(edge.StaticInitializer, initializer));
			var selected = bodies.Single(body => ReferenceEquals(body.Graph, forwarder.Body));
			if (global.Type is not DelegateTypeSymbol symbol || !compilation.PhysicalContracts.TryGetTypeRevision(symbol, out var revision)
				|| revision.IsNativeDelegate || relocation.Resolution != PreparedDependencyResolution.LocalMir
				|| !bodies.Any(body => ReferenceEquals(body.Graph, relocation.Body)) || forwarder.Resolution != PreparedDependencyResolution.LocalMir
				|| selected.Graph.ForwardingThunk is not { ContextReceiver: null } thunk || !thunk.DelegateType.Equals(symbol.Identity)
				|| !thunk.Target.Callable.Equals(relocation.Target)
				|| !selected.Abi.Return.SemanticType.Identity.Equals(revision.DelegateReturn)
				|| !Enumerable.SequenceEqual(selected.Abi.Parameters.Select(parameter => parameter.SemanticType.Identity), revision.DelegateParameters))
				throw new InvalidOperationException("MIR static delegate lacks its exact relocation and forwarding graph.");

			staticForwarders.Add(global.QualifiedName, selected);
		}

		TypeSymbol? formatter = null;
		if (compilation.Dependencies.Nodes.Any(node => node.Graph.Blocks.SelectMany(block => block.Instructions).Any(instruction => instruction is MirFormatSink)))
		{
			if (compilation.PhysicalContracts.Formatter is not { } identity
				|| compilation.PhysicalContracts.Storage.GetValueOrDefault(identity) is not { Symbol: StructTypeSymbol selected, Layout: not null }
				|| !compilation.PhysicalContracts.TryGetTypeRevision(selected, out var revision) || !revision.IsFormatter)
				throw new InvalidOperationException("MIR formatting has no unique prepared sink carrier.");

			formatter = selected;
		}

		var result = new MirScalarModulePlan(bodies.ToImmutable(), types.ToImmutable(), structures.ToImmutable(), nativeTargets.ToImmutable(),
			delegateAbi.ToImmutable(), staticForwarders.ToImmutable(), formatter, importedTargets);
		foreach (var node in compilation.Dependencies.Nodes)
		{
			foreach (var instruction in node.Graph.Blocks.SelectMany(block => block.Instructions))
			{
				var generated = instruction switch
				{
					MirFunctionDelegate formation => (formation.Type, formation.Thunk),
					MirBoundMethodDelegate formation => (formation.Type, formation.Thunk),
					MirLambda formation => (formation.Type, formation.Implementation),
					_ => default
				};
				if (generated.Item2 is not { } graph)
					continue;

				if (!result.ByCallable.TryGetValue(graph.Signature.Callable, out var selected) || !ReferenceEquals(selected.Graph, graph)
					|| !result.DelegateAbi.TryGetValue(generated.Item1, out var transport) || !transport.IsCompatibleWith(selected.Abi))
					throw new InvalidOperationException("Generated MIR callable does not match the nominal delegate ABI.");
			}

			foreach (var edge in node.Dependencies)
			{
				if (edge.Kind == PreparedDependencyKind.GlobalStorage && (edge.Resolution == PreparedDependencyResolution.GlobalDefinition
					|| edge.Resolution == PreparedDependencyResolution.GlobalDeclaration && compilation.VerifiedDemand.Globals.Any(global => (global.SupportsForeignTransport || SdkInterfaceReceipt.TryCaptureStorage(compilation, global, true, out _) || global.SupportsImportedPackageStorage(compilation)) && global.Storage == edge.Storage)))
					continue;

				if (edge.Kind == PreparedDependencyKind.IndirectCall && edge.Resolution == PreparedDependencyResolution.Indirect)
					continue;

				if (edge.Kind is (PreparedDependencyKind.NativeCall or PreparedDependencyKind.FunctionAddress) && result.NativeTargets.ContainsKey(edge.Target)
					&& edge.Resolution == PreparedDependencyResolution.ExternalDeclaration)
					continue;

				if (edge.Kind == PreparedDependencyKind.Call && edge.Resolution == PreparedDependencyResolution.ExternalDeclaration
					&& importedTargets.TryGetValue(edge.Target, out var imported) && MatchesImportedCall(node.Graph, edge, imported))
					continue;

				if (edge.Kind is not (PreparedDependencyKind.Call or PreparedDependencyKind.Destructor or PreparedDependencyKind.Constructor or PreparedDependencyKind.NativeCall
					or PreparedDependencyKind.FunctionAddress or PreparedDependencyKind.DelegateTarget or PreparedDependencyKind.GeneratedBody or PreparedDependencyKind.Iterator) || edge.Resolution != PreparedDependencyResolution.LocalMir
					|| !result.ByCallable.TryGetValue(edge.Target, out var target) || !ReferenceEquals(target.Graph, edge.Body)
					|| edge.Kind == PreparedDependencyKind.Call && target.Abi.Kind == AbiSignatureKind.Native)
					throw new InvalidOperationException("Scalar MIR dependency does not select an admitted local body.");
			}
		}

		return result;

		bool CaptureType(MirBody graph, TypeIdentity identity, HashSet<TypeIdentity> captured)
		{
			if (identity.Equals(TypeSymbol.Void.Identity) || captured.Contains(identity))
				return true;

			if (!capturing.Add(identity))
				return graph.StorageShapes.GetValueOrDefault(identity) is HirOptionShape { IsNpo: true }
					|| graph.StorageShapes.GetValueOrDefault(identity) is HirReferenceShape activeReference
						&& (capturing.Contains(activeReference.Referent) || captured.Contains(activeReference.Referent))
						&& HirCopyableCallValue.SupportsOrdinaryStorage(activeReference.Referent, graph.StorageShapes);

			if (!compilation.PhysicalContracts.Storage.TryGetValue(identity, out var receipt)
				|| receipt.Symbol is not { } symbol || receipt.Layout is null
				|| !compilation.PhysicalContracts.TryGetTypeRevision(symbol, out var revision))
				return false;

			if (!ScalarPrimitiveFacts.IsScalar(identity) && !identity.Equals(TypeSymbol.String.Identity))
			{
				var shapeContract = graph.StorageShapes.GetValueOrDefault(identity);
				if (!revision.MatchesShape(shapeContract))
					return false;

				var typeDescriptor = shapeContract is HirStructShape { Destructor: null } descriptor && descriptor.Fields.Length == 2
					&& descriptor.Fields[0].Name == "id" && descriptor.Fields[0].Type.Equals(TypeSymbol.UInt.Identity)
					&& descriptor.Fields[1].Name == "name" && descriptor.Fields[1].Type.Equals(TypeSymbol.String.Identity);
				var optionalDelegate = shapeContract is HirOptionShape { IsNpo: false } optional
					&& graph.StorageShapes.GetValueOrDefault(optional.Payload) is HirDelegateShape { NativeAbi: null };
				if (!optionalDelegate && !typeDescriptor && !nativeObjectTypes.Contains(identity) && shapeContract is not (HirFormatterShape or HirReferenceShape or HirSliceShape or HirRawPointerShape or HirRawUnionShape or HirDelegateShape or HirOptionShape { IsNpo: true } or HirResultShape)
					&& !HirCopyableCallValue.SupportsOrdinaryStorage(identity, graph.StorageShapes)
					&& !HirCopyableCallValue.SupportsReadonlyDescriptor(identity, graph.StorageShapes)
					&& !IsSupportedOwner(graph, identity)
					&& !(graph.DestructorOwner is { } destructorOwner && identity.Equals(destructorOwner)))
					return false;

				switch (shapeContract)
				{
					case HirFormatterShape:
						break;

					case HirDelegateShape callable:
						if (!CaptureType(graph, callable.ReturnType, captured)
							|| callable.Parameters.Any(parameter => !CaptureType(graph, parameter, captured)))
							return false;

						var transport = callable.NativeAbi is { } nativeIdentity
							? compilation.PhysicalContracts.NativeAbi.GetValueOrDefault(nativeIdentity)
							: compilation.PhysicalContracts.SafeDelegateAbi.GetValueOrDefault(identity);
						if (transport is null || transport.IsVariadic || transport.Return.OwnershipState is not null
							|| transport.Parameters.Any(parameter => parameter.OwnershipState is not null)
							|| delegateAbi.TryGetValue(identity, out var previous) && !previous.IsCompatibleWith(transport))
							return false;

						delegateAbi[identity] = transport;
						break;

					case HirRawPointerShape raw:
						if (!capturing.Contains(raw.Element) && !CaptureType(graph, raw.Element, captured))
							return false;

						break;

					case HirRawUnionShape rawUnion:
						if (receipt.Union?.Representation != UnionRepresentation.Raw
							|| rawUnion.Fields.Any(field => !CaptureType(graph, field.Type, captured)))
							return false;

						break;

					case HirReferenceShape reference:
						if (graph.StorageShapes.GetValueOrDefault(reference.Referent) is not HirFormatterShape
							&& !IsOptionalDelegateOption(graph.StorageShapes.GetValueOrDefault(reference.Referent), graph.StorageShapes)
							&& !HirCopyableCallValue.SupportsOrdinaryStorage(reference.Referent, graph.StorageShapes)
							&& !HirCopyableCallValue.SupportsReadonlyDescriptor(reference.Referent, graph.StorageShapes)
							&& !SupportsBorrowedNullableReference(graph, reference)
							&& !(graph.StorageShapes.GetValueOrDefault(reference.Referent) is not HirArrayShape && IsSupportedOwner(graph, reference.Referent))
							&& !(graph.DestructorOwner is { } bodyOwner && reference.Referent.Equals(bodyOwner))
							|| !capturing.Contains(reference.Referent) && !CaptureType(graph, reference.Referent, captured))
							return false;

						break;

					case HirSliceShape slice:
						if (!(ScalarPrimitiveFacts.IsScalar(slice.Element) || slice.Element.Equals(TypeSymbol.String.Identity)
							|| graph.StorageShapes.GetValueOrDefault(slice.Element) is HirEnumShape)
							|| !CaptureType(graph, slice.Element, captured))
							return false;

						break;

					case HirOptionShape option:
						if (receipt.Union?.Representation != (option.IsNpo ? UnionRepresentation.NullPointer : UnionRepresentation.Tagged)
							|| !CaptureType(graph, option.Payload, captured))
							return false;

						break;

					case HirResultShape resultShape:
						if (receipt.Union?.Representation != UnionRepresentation.Tagged
							|| !CaptureType(graph, resultShape.Ok.Payload, captured) || !CaptureType(graph, resultShape.Err.Payload, captured))
							return false;

						break;

					case HirUnionShape union:
						if (receipt.Union?.Representation != UnionRepresentation.Tagged || union.Variants.Length > 256
							|| union.Variants.Any(variant => !CaptureType(graph, variant.Type, captured)))
							return false;

						break;

					case HirEnumShape:
						break;

					case HirArrayShape array:
						if (!CaptureType(graph, array.Element, captured))
							return false;

						break;

					case HirStructShape shape when receipt.Structure is { } layout:
						if (shape.Fields.Length != layout.Fields.Count)
							return false;

						for (var ordinal = 0; ordinal < shape.Fields.Length; ordinal++)
						{
							var field = shape.Fields[ordinal];
							var physical = layout.Fields[ordinal];
							if (physical.DeclarationIndex != ordinal || physical.Name != field.Name || !CaptureType(graph, field.Type, captured))
								return false;
						}

						structures[identity] = layout;
						break;

					default:
						return false;
				}
			}

			types[identity] = symbol;
			captured.Add(identity);
			capturing.Remove(identity);
			return true;
		}
	}

	/// <summary>
	/// Imported detached interfaces have no local body receipt. Admit only
	/// direct by-value calls with the archive's exact persisted ABI and
	/// the existing conservative call-effect contract.
	/// </summary>
	private static ImmutableDictionary<TypeIdentity, ImportedTarget> CaptureImportedTargets(PreparedExecutableCompilation compilation)
	{
		var result = ImmutableDictionary.CreateBuilder<TypeIdentity, ImportedTarget>();
		var names = compilation.Functions.Select(function => function.EmissionName)
			.Concat(compilation.VerifiedDemand.Signatures.Where(signature => !signature.IsExternalDeclaration)
				.Select(signature => signature.SelectedSymbol?.ImportName ?? signature.EmissionName))
			.ToHashSet(StringComparer.Ordinal);

		foreach (var signature in compilation.VerifiedDemand.Signatures.Where(signature => signature.IsExternalDeclaration))
		{
			if (signature.CallableIdentity is not { } identity || !compilation.TryGetPreparedCallableAbi(identity, out var abi) || abi.Kind != AbiSignatureKind.Internal
				|| !ReferenceEquals(abi.Target, compilation.Target) || abi.IsVariadic || abi.HasSRet || abi.HasHiddenContext
				|| !names.Add(signature.EmissionName))
				throw new InvalidOperationException("Imported callable has no unique authorized detached interface.");

			ImportedTarget target;
			if (SdkInterfaceReceipt.TryCaptureCallable(compilation, signature, abi, true, out var sdk))
			{
				target = new ImportedTarget(signature, abi, null, sdk);
			}
			else if (signature.Declaration is FunctionDeclarationSyntax { HasBody: false }
				&& compilation.TryGetImportedCallableAuthorization(signature, abi, out var authorization)
				&& SupportsValue(abi.Return, authorization, allowVoid: true)
				&& abi.Parameters.All(parameter => SupportsValue(parameter, authorization)))
			{
				target = new ImportedTarget(signature, abi, authorization);
			}
			else
			{
				throw new InvalidOperationException("Imported callable has no authorized package or SDK interface.");
			}

			if (!result.TryAdd(identity, target))
				throw new InvalidOperationException("Imported callable appears more than once.");
		}

		return result.ToImmutable();

		bool SupportsValue(AbiValuePlan value, PackageArtifactAuthorization authorization, bool allowVoid = false)
		{
			if (value.OwnershipState is not null || value.PassingMode != AbiPassingMode.Direct)
				return false;

			var type = value.SemanticType;
			return ScalarPrimitiveFacts.IsScalar(type.Identity) || type.Identity.Equals(TypeSymbol.String.Identity)
				|| allowVoid && type.Identity.Equals(TypeSymbol.Void.Identity)
				|| type is EnumTypeSymbol enumeration && compilation.PhysicalContracts.TryGetStorage(enumeration.Identity, out var enumReceipt)
					&& ReferenceEquals(enumReceipt.Symbol, enumeration) && enumReceipt.Layout is not null
				|| type is PointerTypeSymbol reference && (ScalarPrimitiveFacts.IsScalar(reference.ReferencedType.Identity)
						|| reference.ReferencedType is EnumTypeSymbol or StructTypeSymbol)
				|| type is StructTypeSymbol structure && authorization.MatchesStruct(structure, compilation.PhysicalContracts, value);
		}
	}

	private static bool MatchesImportedCall(MirBody graph, PreparedDependency edge, ImportedTarget imported)
	{
		return edge.Receiver is null && edge.Signature is { } signature
			&& signature.Callable.Equals(edge.Target) && signature.ReturnType.Equals(imported.Abi.Return.SemanticType.Identity)
			&& signature.ReturnArrayState is null
			&& signature.Parameters.All(parameter => parameter.ArrayState is null && SupportsImportedParameter(graph, parameter))
			&& (signature.ReturnType.Equals(TypeSymbol.Void.Identity) || signature.ReturnType.Equals(TypeSymbol.String.Identity)
				|| HirCopyableCallValue.SupportsDetachedStorage(signature.ReturnType, graph.StorageShapes)
				|| graph.StorageShapes.GetValueOrDefault(signature.ReturnType) is HirReferenceShape)
			&& Enumerable.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type), imported.Abi.Parameters.Select(parameter => parameter.SemanticType.Identity))
			&& graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>()
				.Any(call => ReferenceEquals(call.Selection.Signature, signature) && call.Receiver is null && call.Selection.Receiver is null);

		static bool SupportsImportedParameter(MirBody graph, HirParameter parameter)
		{
			if (graph.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference)
				return parameter.PassingMode == (reference.IsMutable ? HirPassingMode.MutableReference : HirPassingMode.ReadOnlyReference);

			return parameter.PassingMode == HirPassingMode.Value
				&& (parameter.Type.Equals(TypeSymbol.String.Identity)
					|| HirCopyableCallValue.SupportsDetachedStorage(parameter.Type, graph.StorageShapes));
		}
	}

	/// <summary>
	/// C boolean objects occupy a byte. Only direct reads and stores are
	/// supported until pointer transport carries the foreign representation.
	/// </summary>
	private static bool SupportsForeignBooleanUses(MirBody graph)
	{
		var bytePlaces = graph.Blocks.SelectMany(block => block.Instructions.Select((instruction, ordinal) => (block, instruction, ordinal)))
			.Where(entry => entry.instruction is MirGlobalAddress address && graph.GlobalStorage[address.Global].ForeignLinkage is { IsByteBoolean: true })
			.Select(entry => new MirPlaceId(entry.block.Id, entry.ordinal)).ToHashSet();
		if (bytePlaces.Count == 0)
			return true;

		return graph.Blocks.All(block => !MirOperandUses.Places(block.Terminator).Any(bytePlaces.Contains)
			&& block.Instructions.All(instruction => instruction is MirRead or MirStore || !MirOperandUses.Places(instruction).Any(bytePlaces.Contains)));
	}

	/// <summary>
	/// Static aggregates must be detached from independent ownership and
	/// lifetime state. Their immutable initializer is encoded using the
	/// same captured physical layout as ordinary MIR storage.
	/// </summary>
	private static bool SupportsStaticType(MirBody graph, TypeIdentity type)
	{
		return ScalarPrimitiveFacts.IsScalar(type)
			|| graph.StorageShapes.GetValueOrDefault(type) is HirRawPointerShape or HirDelegateShape or HirReferenceShape
			|| HirCopyableCallValue.SupportsOrdinaryStorage(type, graph.StorageShapes);
	}

	/// <summary>
	/// Admits only complete release bodies with an exact revision-scoped
	/// structural, semantic, cleanup and backing receipt for the prepared target.
	/// </summary>
	private static ImmutableDictionary<MirBody, PreparedMirProof> AdmitReleaseProofs(PreparedExecutableCompilation compilation)
	{
		var proofs = ImmutableDictionary.CreateBuilder<MirBody, PreparedMirProof>(
			(IEqualityComparer<MirBody>)ReferenceEqualityComparer.Instance);
		foreach (var proof in compilation.Coverage.Proofs)
		{
			if (proof?.Graph is not { } graph || !proofs.TryAdd(graph, proof))
				throw new InvalidOperationException("Executable verification has duplicate or missing proof identities.");
		}

		if (proofs.Count != compilation.Dependencies.Nodes.Length
			|| compilation.Dependencies.Nodes.Any(node => !proofs.ContainsKey(node.Graph)))
			throw new InvalidOperationException("Executable verification has an incomplete release proof inventory.");

		foreach (var node in compilation.Dependencies.Nodes)
		{
			var graph = node.Graph;
			var proof = proofs[graph];
			if (proof.Proof is not { } finalProof
				|| !ReferenceEquals(finalProof.Target, compilation.Target)
				|| !proof.MatchesGraph()
				|| !MirEffectRevisionBoundary.MatchesCleanupContract(graph, proof.Effects, finalProof.EffectRevision)
				|| finalProof.EffectRevision.FinalFacts is not { AllocationBinding: { } allocationBinding }
				|| !allocationBinding.Matches(graph, compilation.Target)
				|| !allocationBinding.Matches(graph))
				throw new InvalidOperationException("Executable verification requires an exact revision-scoped proof receipt.");

			if (graph.GraphState != MirGraphState.Verified || graph.CleanupReceipt is null
				|| !MirStructuralVerifier.IsStructurallyValid(graph)
				|| !MirSemanticVerifier.IsValid(graph, proof.Effects))
				throw new InvalidOperationException("Executable verification requires a fully verified final graph.");

			if (!ReferenceEquals(proof.Source.Revision, graph.SourceRevision)
				|| !ReferenceEquals(proof.Source.Signature, graph.Signature))
				throw new InvalidOperationException("Executable verification proof belongs to a different source instance.");

			try
			{
				if (!new MirCleanupElaboration(graph, proof.Effects).IsValid())
					throw new InvalidOperationException("Executable verification has a stale cleanup elaboration receipt.");
			}
			catch (InvalidOperationException)
			{
				throw new InvalidOperationException("Executable verification has an invalid cleanup elaboration receipt.");
			}
		}

		return proofs.ToImmutable();
	}

	/// <summary>
	/// Records all unsupported physical operation families in one exact
	/// graph rather than stopping at the first instruction. The caller
	/// must still verify its source, target, types, layout, dependencies
	/// and backing receipts before granting executable admission.
	/// </summary>
	internal static ImmutableArray<MirPhysicalOperationGap> InspectOperationCoverage(MirBody graph)
	{
		return InspectOperationCoverage(graph, CaptureWholeLiveReplacements(graph));
	}

	private static ImmutableArray<MirPhysicalOperationGap> InspectOperationCoverage(MirBody graph,
		ImmutableDictionary<MirInstruction, MirPlaceId> wholeLiveReplacements)
	{
		var gaps = ImmutableArray.CreateBuilder<MirPhysicalOperationGap>();
		foreach (var block in graph.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (!MirInstructionSchema.IsAdmitted(instruction)
					|| !SupportsInstruction(graph, instruction, wholeLiveReplacements)
					|| !SupportsValueStateTransport(graph, instruction))
					gaps.Add(new MirPhysicalOperationGap(block.Id, ordinal, instruction.GetType().Name));
			}

			if (!MirInstructionSchema.IsAdmitted(block.Terminator)
				|| !SupportsTerminator(graph, block.Terminator)
				|| MirControlFlow.Successors(block.Terminator).Any(edge => !SupportsCleanup(graph, edge.CleanupOperations)))
				gaps.Add(new MirPhysicalOperationGap(block.Id, null, block.Terminator.GetType().Name));
		}

		return gaps.ToImmutable();
	}

	/// <summary>
	/// Release admission allows only contract-checked external declaration,
	/// indirect dispatch and foreign storage boundaries. Every other gap
	/// remains a hard module rejection.
	/// </summary>
	internal static bool IsContractCheckedBoundary(PreparedModuleGap gap)
	{
		return gap.Kind switch
		{
			PreparedModuleGapKind.ExternalBoundary => gap.Dependency is
			{
				Kind: PreparedDependencyKind.NativeCall or PreparedDependencyKind.FunctionAddress or PreparedDependencyKind.Call,
				Resolution: PreparedDependencyResolution.ExternalDeclaration,
				Body: null
			},
			PreparedModuleGapKind.IndirectBoundary => gap.Dependency is
			{
				Kind: PreparedDependencyKind.IndirectCall,
				Resolution: PreparedDependencyResolution.Indirect,
				Body: null
			},
			PreparedModuleGapKind.ExternalStorage => gap.Dependency is
			{
				Kind: PreparedDependencyKind.GlobalStorage,
				Resolution: PreparedDependencyResolution.GlobalDeclaration,
				Body: null
			},
			_ => false
		};
	}

	/// <summary>
	/// Finite detached values, tagged storage and proven non-owning
	/// references and slices. Composite resources use the proven logical
	/// field and variant contracts; partial arrays retain the direct ABI.
	/// </summary>
	/// <summary>
	/// Canonical default constants require a scalar slot, string payload,
	/// existing enum constant, or a formation recipe with no active cleanup.
	/// </summary>
	private static bool SupportsDefaultConstant(MirBody graph, MirDefaultConstant constant)
	{
		if (ScalarPrimitiveFacts.IsScalar(constant.Type))
			return true;

		if (constant.Value.Kind == BoundDefaultArgumentKind.String)
			return constant.Type.Equals(TypeSymbol.String.Identity);

		if (constant.Value.Kind == BoundDefaultArgumentKind.EnumValue)
			return graph.StorageShapes.GetValueOrDefault(constant.Type) is HirEnumShape;

		return constant.Value.Kind == BoundDefaultArgumentKind.DefaultValue
			&& HirDefaultRecipe.IsSupported(constant.Type, graph.StorageShapes)
			&& (!MirTypeContracts.IsOwned(constant.Type, graph.StorageShapes)
				|| HirDefaultRecipe.FormsWithoutActiveResources(constant.Type, graph.StorageShapes));
	}

	private static bool SupportsInstruction(MirBody graph, MirInstruction instruction, ImmutableDictionary<MirInstruction, MirPlaceId> wholeLiveReplacements)
	{
		return instruction switch
		{
			MirIntegerConstant or MirBooleanConstant or MirFloatingConstant or MirCharacterConstant or MirBlockParameter
				or MirLocalAddress or MirGlobalAddress or MirFieldAddress or MirIndexAddress or MirStructValue or MirArrayValue
				or MirDereferenceAddress or MirQualifyReference or MirRebindReference
				or MirRawNull or MirRawAddress or MirRawCast or MirRawBinary or MirRawDereference or MirRawIndex
				or MirRawUnionAddress or MirRawUnionValue or MirStringConstant or MirStringComparison or MirStringConcatenation or MirStringView or MirStringLength
				or MirStringClone or MirStringAsCString or MirStringAsUtf8Pointer or MirStringTryAsCString or MirStringByteView or MirStringScalarAt
				or MirStringByteLength or MirStringScalarAtOffset or MirStringScalarWidthAt
				or MirTypeDescriptor or MirStringConstant or MirStringComparison or MirStringView
				or MirConstructionAddress or MirConstruct or MirOptionalInvoke
				or MirFunctionDelegate or MirBoundMethodDelegate or MirLambda or MirNativeFunctionAddress or MirDelegateInvoke
				or MirSliceView or MirSliceLength or MirSliceAddress
				or MirHeapReserve or MirHeapInitializeField or MirHeapPublish or MirHeapInitializeElements
				or MirAllocationSucceeded or MirAllocationErrorCode
				or MirFinallyActivate or MirDeferCaptureAddress or MirCleanupValue or MirIteratorInvoke or MirTakeDeferOwner
				or MirTaggedValue or MirResultValue or MirResultPayload or MirOptionPayload
				or MirVariantTest or MirPatternPayload or MirPayloadAddress or MirValueField
				or MirEnumConstant or MirEnumBinary or MirEnumTest or MirStorageBegin or MirInitialize or MirIntegerConvert => true,
			MirIntrinsic intrinsic => intrinsic.Selection.Intrinsic is { } selected
				&& MirIntrinsicContract.IsClosedOperation(selected.Operation) && selected.Matches(intrinsic.Selection),
			MirNativeInvoke native => native.Abi.MatchesNativeSourceSignature(native.Selection.Signature.ReturnType,
				native.Selection.Signature.Parameters.Select(parameter => parameter.Type), native.Selection.IsVariadic)
				&& native.VariadicConversions.Length
					== native.Arguments.Length - native.Selection.Signature.Parameters.Length,
			MirFormatSink sink => (sink.Context is FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine
				or FormattingContextKind.StringInterpolation) && sink.Receiver is null
				|| sink.Context == FormattingContextKind.FormatterWrite && sink.Receiver is not null,
			MirFormatText text => text.Text is not null,
			MirFormatPart part => part.Selection is not null,
			MirFormatStringFinish finish => finish.Type.Equals(TypeSymbol.String.Identity),
			MirInlineAsm assembly => assembly.Template is not null && !assembly.Operands.IsDefault
				&& !assembly.Clobbers.IsDefault
				&& (assembly.Options & ~(AsmOptions.Volatile | AsmOptions.AlignStack | AsmOptions.Intel)) == 0
				&& assembly.Clobbers.All(InlineAsmValidator.IsValidClobber)
				&& assembly.Operands.All(operand => ScalarPrimitiveFacts.IsScalar(operand.Type)
					&& !string.IsNullOrWhiteSpace(operand.Constraint) && InlineAsmValidator.IsValidConstraint(operand.Constraint)),
			MirRead read => !MirTypeContracts.IsOwned(read.Type, graph.StorageShapes)
				|| read.Type.Equals(TypeSymbol.String.Identity) || read.BorrowOnly,
			MirStore store => SupportsDestination(graph, store.Place) || IsConstructorTaggedStore(graph, store),
			MirOwnedExternalStore externalStore => SupportsExternalStoreDestination(graph, externalStore.Place),
			MirStageMove move => SupportsOwnerPlace(graph, move.Source),
			MirIsLive => true,
			MirBeginReplacement begin => SupportsOwnerPlace(graph, begin.Destination) || wholeLiveReplacements.ContainsKey(begin),
			MirBeginConstructorReplacement begin => SupportsOwnerPlace(graph, begin.Destination) || wholeLiveReplacements.ContainsKey(begin),
			MirConstructInto construct => SupportsOwnerPlace(graph, construct.Destination) || wholeLiveReplacements.ContainsKey(construct),
			MirDestroyOld destroy => wholeLiveReplacements.ContainsKey(destroy)
				|| SupportsOwnerPlace(graph, destroy.Destination) && SupportsCleanup(graph, destroy.Operations),
			MirInstallReplacement install => SupportsOwnerPlace(graph, install.Destination) || wholeLiveReplacements.ContainsKey(install),
			MirPublishReplacement publish => SupportsOwnerPlace(graph, publish.Destination) || wholeLiveReplacements.ContainsKey(publish),
			MirDiscardOwner discard => SupportsCleanup(graph, discard.Operations),
			MirDeferRegister register => register.Snapshots.All(snapshot => snapshot.Destination is null
				|| IsSupportedOwner(graph, graph.Locals[snapshot.Local.Ordinal].Type)),
			MirBorrow => true,
			MirEnumUnary unary => unary.Kind is EnumUnaryKind.FlagsComplement or EnumUnaryKind.EnumToInteger or EnumUnaryKind.EnumToEnum or EnumUnaryKind.CheckedIntegerToEnum or EnumUnaryKind.UncheckedIntegerToEnum,
			MirDefaultConstant constant => SupportsDefaultConstant(graph, constant),
			MirFormDefault formation => !MirTypeContracts.IsOwned(formation.Type, graph.StorageShapes)
				|| HirDefaultRecipe.FormsWithoutActiveResources(formation.Type, graph.StorageShapes),
			MirFloatingConvert conversion => conversion.Kind is BinaryNumericConversionKind.IntegerToFloating or BinaryNumericConversionKind.FloatToDouble,
			MirScalarUnary unary => unary.Selection.Kind is ScalarUnaryKind.Plus or ScalarUnaryKind.Negate
				or ScalarUnaryKind.BitwiseNot or ScalarUnaryKind.LogicalNot or ScalarUnaryKind.IntegerCast or ScalarUnaryKind.NumericCast,
			MirScalarBinary binary => binary.Builtin switch
			{
				BuiltinBinaryOperatorKind.IntegerArithmetic or BuiltinBinaryOperatorKind.FloatingArithmetic => binary.Operator is "+" or "-" or "*" or "/" or "%",
				BuiltinBinaryOperatorKind.IntegerComparison or BuiltinBinaryOperatorKind.BooleanComparison or BuiltinBinaryOperatorKind.FloatingComparison => binary.Operator is "==" or "!=" or "<" or ">" or "<=" or ">=",
				BuiltinBinaryOperatorKind.IntegerBitwise => binary.Operator is "&" or "|" or "^",
				BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical => true,
				_ => false
			},
			MirInvoke call => (call.Receiver is not null || call.Selection.Kind is CallableKind.Free or CallableKind.Associated)
				&& !call.Selection.IsNative && !call.Selection.IsDelegate && !call.Selection.IsVariadic && call.Selection.Intrinsic is null,
			_ => false
		};
	}

	/// <summary>
	/// Every owning array producer needs an explicit availability mask.
	/// The generic value emitter must never invent one for an operation
	/// that has no physical state transport.
	/// </summary>
	private static bool SupportsValueStateTransport(MirBody graph, MirInstruction instruction)
	{
		if (instruction is not MirValueInstruction value
			|| graph.StorageShapes.GetValueOrDefault(value.Type) is not HirArrayShape
			|| !MirTypeContracts.IsOwned(value.Type, graph.StorageShapes))
			return true;

		return instruction is MirBlockParameter or MirStageMove or MirTakeDeferOwner
			or MirInvoke or MirCleanupValue or MirArrayValue or MirOptionPayload or MirResultPayload or MirFormDefault;
	}

	/// <summary>
	/// Captures physical transport for the exact four-operation transactions
	/// already checked by MIR ownership verification. A borrowed destination
	/// and a destructor's direct child have no independent state slot.
	/// No authority is granted to other uses of the same address.
	/// </summary>
	internal static ImmutableDictionary<MirInstruction, MirPlaceId> CaptureWholeLiveReplacements(MirBody graph)
	{
		var result = ImmutableDictionary.CreateBuilder<MirInstruction, MirPlaceId>(ReferenceEqualityComparer.Instance);
		foreach (var block in graph.Blocks)
		{
			for (var index = 0; index < block.Instructions.Length; index++)
			{
				var instruction = block.Instructions[index];
				var destination = instruction switch
				{
					MirBeginReplacement begin when begin.PreviousState == DestinationOwnershipState.WholeLive
						&& begin.Cleanup == DestinationCleanupPlan.WholeLive => (MirPlaceId?)begin.Destination,
					MirBeginConstructorReplacement begin when begin.PreviousState == DestinationOwnershipState.WholeLive
						&& begin.Cleanup == DestinationCleanupPlan.WholeLive => begin.Destination,
					_ => null
				};
				if (destination is not { } placeId)
					continue;

				var place = graph.Blocks[placeId.Block.Ordinal].Instructions[placeId.Ordinal] as MirPlaceInstruction;
				if (place is not { IsWritable: true } || !IsLeafOwner(graph, place.Type)
					|| graph.StorageShapes.GetValueOrDefault(place.Type) is not HirStructShape leaf
					|| !leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
					continue;

				var borrowed = place is MirDereferenceAddress;
				var child = instruction is MirBeginReplacement && MirCallEffects.IsDestructorChildReplacementPlace(graph, placeId);
				if (!borrowed && !child)
					continue;

				if (index + 3 >= block.Instructions.Length
					|| block.Instructions[index + 1] is not MirDestroyOld destroy || destroy.Destination != placeId
					|| destroy.Origin != instruction.Origin
					|| block.Instructions[index + 3] is not MirPublishReplacement publish || publish.Destination != placeId
					|| publish.Origin != instruction.Origin
					|| !MatchesInstallation(instruction, block.Instructions[index + 2], placeId)
					|| !MatchesWholeLiveDrop(graph, destroy, place.Type))
					throw new InvalidOperationException("Invalid whole-live replacement transport.");

				for (var offset = 0; offset < 4; offset++)
				{
					result.Add(block.Instructions[index + offset], placeId);
				}

				index += 3;
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Retains the evaluated staged value or exact selected constructor
	/// and arguments; a transaction cannot substitute its installation.
	/// </summary>
	private static bool MatchesInstallation(MirInstruction begin, MirInstruction install, MirPlaceId destination)
	{
		if (begin is MirBeginReplacement staged && install is MirInstallReplacement value)
			return value.Destination == destination && value.Staged == staged.Staged && value.Origin == begin.Origin;

		if (begin is MirBeginConstructorReplacement constructor && install is MirConstructInto construct)
			return construct.Destination == destination && ReferenceEquals(construct.Selection, constructor.Selection)
				&& Enumerable.SequenceEqual(construct.Arguments, constructor.Arguments) && construct.Origin == begin.Origin;

		return false;
	}

	/// <summary>
	/// The physical whole-live drop must exactly reproduce the verified
	/// canonical recipe, bound solely to this transaction's destination.
	/// </summary>
	private static bool MatchesWholeLiveDrop(MirBody graph, MirDestroyOld destroy, TypeIdentity type)
	{
		var recipe = graph.DropRecipes[type];
		if (destroy.Operations.Length != recipe.Length)
			return false;

		for (var index = 0; index < recipe.Length; index++)
		{
			var operation = destroy.Operations[index];
			if (operation.Step != recipe[index] || operation.Place != destroy.Destination
				|| operation.Local is not null || operation.Value is not null || operation.Receiver is not null
				|| operation.Reservation is not null)
				return false;
		}

		return true;
	}

	/// <summary>
	/// A leaf owner has a single lifetime obligation, even when its
	/// detached payload contains aggregates. Independent child ownership
	/// or reference provenance still requires another state contract.
	/// </summary>
	private static bool IsLeafOwner(MirBody graph, TypeIdentity type)
	{
		return graph.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: not null } structure
			&& structure.Fields.All(field => HirCopyableCallValue.SupportsDetachedStorage(field.Type, graph.StorageShapes))
			&& graph.DropRecipes.TryGetValue(type, out var recipe)
			&& recipe.Count(step => step.Kind == MirDropStepKind.InvokeDestructor) == 1
			&& recipe.All(step => step.Kind is not (MirDropStepKind.SelectField or MirDropStepKind.SelectActiveVariant or MirDropStepKind.RequiresChildAuthority));
	}

	/// <summary>
	/// Direct array slots carry one availability bit for a complete
	/// element. Its recursive recipe may include independent fields,
	/// active tagged variants and complete nested arrays. Partial child
	/// masks must be checked before an element crosses this boundary.
	/// </summary>
	private static bool IsWholeArrayElement(MirBody graph, TypeIdentity type)
	{
		return IsSupportedOwner(graph, type);
	}

	private static bool IsSupportedOwner(MirBody graph, TypeIdentity type)
	{
		if (!MirTypeContracts.IsOwned(type, graph.StorageShapes)
			|| !graph.DropRecipes.TryGetValue(type, out var recipe)
			|| recipe.Any(step => step.Kind == MirDropStepKind.RequiresChildAuthority))
			return false;

		if (type.Equals(TypeSymbol.String.Identity))
			return true;

		return graph.StorageShapes.GetValueOrDefault(type) switch
		{
			HirArrayShape array => array.Extent > 0 && SupportsCompletePayload(array.Element),
			HirStructShape { Destructor: null } structure
				=> !OwnershipStructStatePlan.Create(type, graph.StorageShapes).IsEmpty
					&& structure.Fields.All(field => SupportsCompletePayload(field.Type)),
			HirStructShape structure => structure.Fields.All(field => SupportsCompletePayload(field.Type)),
			HirOptionShape { IsNpo: false } option => SupportsCompletePayload(option.Payload),
			HirResultShape result => SupportsCompletePayload(result.Ok.Payload) && SupportsCompletePayload(result.Err.Payload),
			HirUnionShape union => union.Variants.All(variant => SupportsCompletePayload(variant.Type)),
			_ => false
		};

		bool SupportsCompletePayload(TypeIdentity payload)
		{
			return payload.Equals(TypeSymbol.Void.Identity)
				|| HirCopyableCallValue.SupportsDetachedStorage(payload, graph.StorageShapes)
				|| IsSupportedOwner(graph, payload);
		}
	}

	private static bool IsConstructorTaggedStore(MirBody graph, MirStore store)
	{
		if (graph.ConstructorOwner is not { } owner || graph.Receiver is not { } receiver || receiver != graph.Locals[0].Id)
			return false;

		var value = graph.Blocks[store.Value.Block.Ordinal].Instructions[store.Value.Ordinal];

		var taggedType = value switch
		{
			MirTaggedValue tagged => (TypeIdentity?)tagged.Type,
			MirResultValue result => result.Type,
			_ => null
		};

		if (taggedType is not { } type || !type.Equals(owner)
			|| graph.Blocks[store.Place.Block.Ordinal].Instructions[store.Place.Ordinal] is not MirDereferenceAddress dereference
			|| !dereference.IsWritable || !dereference.Type.Equals(owner)
			|| graph.Blocks[dereference.Reference.Block.Ordinal].Instructions[dereference.Reference.Ordinal] is not MirRead read
			|| graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal] is not MirLocalAddress slot
			|| slot.Local != receiver)
			return false;

		return true;
	}

	private static bool SupportsDestination(MirBody graph, MirPlaceId id)
	{
		var place = (MirPlaceInstruction)graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
		return !MirTypeContracts.IsOwned(place.Type, graph.StorageShapes) || SupportsOwnerPlace(graph, id);
	}

	/// <summary>
	/// External owner stores address a writable place supplied by a borrowed
	/// reference, so the local-owner place grammar does not apply. The
	/// destination type still must have a complete machine representation.
	/// </summary>
	private static bool SupportsExternalStoreDestination(MirBody graph, MirPlaceId id)
	{
		var place = (MirPlaceInstruction)graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
		return MirTypeContracts.SupportsValue(place.Type, graph.StorageShapes);
	}

	private static bool SupportsOwnerPlace(MirBody graph, MirPlaceId id)
	{
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] switch
		{
			MirLocalAddress local => IsSupportedOwner(graph, local.Type),
			MirFieldAddress field => IsSupportedOwner(graph, field.Type)
				&& graph.Blocks[field.Receiver.Block.Ordinal].Instructions[field.Receiver.Ordinal] is MirPlaceInstruction receiver
				&& receiver is MirLocalAddress or MirFieldAddress
				&& graph.StorageShapes.GetValueOrDefault(receiver.Type) is HirStructShape { Destructor: null }
				&& SupportsOwnerPlace(graph, field.Receiver),
			MirIndexAddress index => IsWholeArrayElement(graph, index.Type)
				&& graph.Blocks[index.Receiver.Block.Ordinal].Instructions[index.Receiver.Ordinal] is MirLocalAddress,
			_ => false
		};
	}

	/// <summary>
	/// Strict verification establishes the canonical order. Admit only
	/// complete backing triples and proven recursive drop recipes. Explicit
	/// destructor-child entries retain their receiver authority.
	/// </summary>
	internal static bool SupportsCleanup(MirBody graph, ImmutableArray<MirBoundCleanupStep> operations)
	{
		for (var index = 0; index < operations.Length;)
		{
			var root = operations[index];
			if (root.Step.Kind == MirDropStepKind.GuardBacking)
			{
				if (index + 2 >= operations.Length || root.Local is not { } local
					|| !ReferenceEquals(local.Revision, graph.SourceRevision)
					|| local.Ordinal < 0 || local.Ordinal >= graph.Locals.Length
					|| graph.Locals[local.Ordinal] is not { IsHeapAllocated: true } owner || owner.Id != local
					|| root.Step.Parent != -1 || root.Step.Type != owner.Type
					|| root.Step.Slot is not null || root.Step.Callable is not null
					|| !Equals(root.Origin, owner.Origin)
					|| graph.Scopes.Count(scope => scope.Id == root.Scope && scope.OwnedCleanup.Contains(local)) != 1
					|| root.Place is not null || root.Value is not null || root.Receiver is not null
					|| root.Reservation is not { } reservation
					|| !ReferenceEquals(reservation.Block.Revision, graph.Revision)
					|| reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= graph.Blocks.Length
					|| reservation.Ordinal < 0 || reservation.Ordinal >= graph.Blocks[reservation.Block.Ordinal].Instructions.Length
					|| graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal] is not MirHeapReserve reserve
					|| reserve.Local != local || reserve.Type != owner.Type)
					return false;

				for (var offset = 1; offset <= 2; offset++)
				{
					var step = operations[index + offset];
					if (step.Step.Kind != (offset == 1 ? MirDropStepKind.ReleaseBacking : MirDropStepKind.DischargeBacking)
						|| step.Step.Parent != index || step.Step.Type != root.Step.Type
						|| step.Step.Slot is not null || step.Step.Callable is not null
						|| step.Scope != root.Scope || step.Origin != root.Origin
						|| step.Local != local || step.Reservation != reservation
						|| step.Place is not null || step.Value is not null || step.Receiver is not null)
						return false;
				}

				index += 3;
				continue;
			}

			if (!IsSupportedOwner(graph, root.Step.Type) || root.Step.Parent != -1
				|| !graph.DropRecipes.TryGetValue(root.Step.Type, out var recipe))
				return false;

			var parent = -1;
			if (root.Step.Kind == MirDropStepKind.SelectDestructorChild)
			{
				if (graph.DestructorOwner is not { } owner || graph.Receiver is null || root.Receiver != graph.Receiver
					|| root.Step.Callable != graph.Signature.Callable || root.Step.Slot is not { } field
					|| graph.StorageShapes.GetValueOrDefault(owner) is not HirStructShape structure
					|| field < 0 || field >= structure.Fields.Length || !structure.Fields[field].Type.Equals(root.Step.Type)
					|| root.Local is not null || root.Place is not null || root.Value is not null)
					return false;

				parent = index++;
			}
			else if (root.Receiver is not null || root.Local is null && root.Place is null && root.Value is null
				|| root.Place is { } place && !SupportsOwnerPlace(graph, place))
			{
				return false;
			}

			if (index + recipe.Length > operations.Length)
				return false;

			for (var ordinal = 0; ordinal < recipe.Length; ordinal++)
			{
				var step = recipe[ordinal];
				var actual = operations[index + ordinal];
				if (actual.Step != (step with { Parent = step.Parent < 0 ? parent : index + step.Parent })
					|| actual.Local != root.Local || actual.Place != root.Place || actual.Value != root.Value || actual.Receiver != root.Receiver)
					return false;
			}

			index += recipe.Length;
		}

		return true;
	}

	/// <summary>
	/// Readonly nullable descriptors may be observed through a checked
	/// loan of their storage. Mutable payloads retain the existing
	/// stricter admission boundary until their independent loan evidence
	/// can be transported by this route.
	/// </summary>
	private static bool IsOptionalDelegateOption(HirStorageShape? shape, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		return shape is HirOptionShape { IsNpo: false } option && shapes.GetValueOrDefault(option.Payload) is HirDelegateShape { NativeAbi: null };
	}

	private static bool SupportsBorrowedNullableReference(MirBody graph, HirReferenceShape reference)
	{
		return graph.StorageShapes.GetValueOrDefault(reference.Referent) is HirOptionShape { IsNpo: true } option
			&& graph.StorageShapes.GetValueOrDefault(option.Payload) is HirReferenceShape { IsMutable: false }
			&& HirCopyableCallValue.SupportsReadonlyDescriptor(reference.Referent, graph.StorageShapes);
	}

	/// <summary>
	/// All switch representations are checked by the exact physical
	/// control plan. Other terminators retain their operation-specific
	/// storage and cleanup admission conditions.
	/// </summary>
	private static bool SupportsTerminator(MirBody graph, MirTerminator terminator)
	{
		return terminator switch
		{
			MirGoto or MirBranch or MirIntegerBranch or MirFloatCastBranch or MirBoundsBranch or MirArrayIterationBranch
				or MirSliceBoundsBranch or MirSliceIterationBranch or MirOptionBranch or MirResultBranch
				or MirEnterCleanup or MirResumeCleanup or MirDeferPending or MirDeferDispatch or MirIndexConflictBranch
				or MirTrap { Kind: MirTrapKind.UnavailableOwner or MirTrapKind.IntegerDomain or MirTrapKind.FloatingIntegerRange or MirTrapKind.Bounds or MirTrapKind.UnmatchedEnum or MirTrapKind.IndexConflict or MirTrapKind.AllocationFailure or MirTrapKind.InteriorNul } => true,
			MirLiveBranch live => SupportsOwnerPlace(graph, live.Place),
			MirSwitch => true,
			MirReturn returned => SupportsCleanup(graph, returned.CleanupOperations)
				&& (returned.TransferredBackings.IsEmpty || returned.HasExactBackingSelection
					&& returned.TransferredBackings.All(id => graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is MirHeapReserve reserve
						&& !MirTypeContracts.IsOwned(reserve.Type, graph.StorageShapes))),
			_ => false
		};
	}
}
