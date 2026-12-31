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
	/// <summary>
	/// Formats the gap with its block, optional instruction ordinal, and operation name.
	/// </summary>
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
	/// <summary>
	/// Captures the admitted module bodies, transport tables, and checked auxiliary targets.
	/// </summary>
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

	/// <summary>
	/// One admitted MIR body with its prepared ABI, debug mapping, control plan, and effect receipts.
	/// </summary>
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

	/// <summary>
	/// Prepared native target name and ABI receipt used by admitted native operations.
	/// </summary>
	internal sealed record NativeTarget(string Name, AbiSignaturePlan Abi);

	/// <summary>
	/// Authorized imported callable declaration with its detached ABI and authorization receipt.
	/// </summary>
	internal sealed record ImportedTarget(PreparedFunctionSignature Declaration, AbiSignaturePlan Abi, PackageArtifactAuthorization? Authorization, SdkInterfaceReceipt? Sdk = null);

	/// <summary>
	/// Admitted executable bodies in preparation order.
	/// </summary>
	internal ImmutableArray<Body> Bodies { get; }

	/// <summary>
	/// Captured type symbols keyed by their bound type identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, TypeSymbol> Types { get; }

	/// <summary>
	/// Captured struct layout plans keyed by type identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, StructLayoutPlan> Structures { get; }

	/// <summary>
	/// Admitted bodies keyed by their selected callable identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, Body> ByCallable { get; }

	/// <summary>
	/// Admitted native targets keyed by callable identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, NativeTarget> NativeTargets { get; }

	/// <summary>
	/// Authorized imported interfaces keyed by callable identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, ImportedTarget> ImportedTargets { get; }

	/// <summary>
	/// Prepared delegate ABI plans keyed by delegate type identity.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, AbiSignaturePlan> DelegateAbi { get; }

	/// <summary>
	/// Prepared static forwarding bodies keyed by qualified global name.
	/// </summary>
	internal ImmutableDictionary<string, Body> StaticForwarders { get; }

	/// <summary>
	/// Prepared formatting carrier symbol when the module formats values.
	/// </summary>
	internal TypeSymbol? Formatter { get; }

	/// <summary>
	/// Admits and captures the complete scalar MIR module from the prepared compilation.
	/// </summary>
	internal static MirScalarModulePlan Create(PreparedExecutableCompilation compilation)
	{
		if (HasUnsupportedModuleDemand(compilation))
		{
			var gaps = string.Join(", ", compilation.Coverage.Gaps
				.Select(gap => $"{gap.Kind}:{gap.Definition?.EmissionName}")
				.Distinct());
			var unavailableContracts = compilation.PhysicalContracts.DescribeUnavailableContracts();
			var message = $"Scalar MIR module has unresolved or unsupported module demand: {gaps}; {unavailableContracts}.";

			throw new InvalidOperationException(message);
		}

		var types = ImmutableDictionary.CreateBuilder<TypeIdentity, TypeSymbol>();
		types.Add(TypeSymbol.Void.Identity, TypeSymbol.Void);
		var bodies = ImmutableArray.CreateBuilder<Body>();
		var structures = ImmutableDictionary.CreateBuilder<TypeIdentity, StructLayoutPlan>();
		var nativeTargets = ImmutableDictionary.CreateBuilder<TypeIdentity, NativeTarget>();
		var importedTargets = CaptureImportedTargets(compilation);
		var nativeObjectTypes = compilation.VerifiedDemand.Globals
			.SelectMany(global => global.ForeignObjectTypes())
			.ToHashSet();
		var capturing = new HashSet<TypeIdentity>();
		var delegateAbi = ImmutableDictionary.CreateBuilder<TypeIdentity, AbiSignaturePlan>();
		var moduleInstructions = compilation.Dependencies.Nodes
			.SelectMany(node => node.Graph.Blocks)
			.SelectMany(block => block.Instructions);
		foreach (var instruction in moduleInstructions)
		{
			var target = instruction switch
			{
				MirNativeInvoke call => (call.Selection.Signature.Callable, call.Abi),
				MirNativeFunctionAddress address => (address.Target.Callable, address.Abi),
				_ => default
			};
			if (target.Item1 is null)
			{
				continue;
			}

			var names = compilation.VerifiedDemand.Signatures
				.Where(signature => Equals(signature.CallableIdentity, target.Item1))
				.Select(signature => signature.EmissionName)
				.Distinct(StringComparer.Ordinal)
				.ToArray();
			var receipt = ResolveNativeTargetReceipt(compilation, target.Item2, target.Item1, names, nativeTargets);
			nativeTargets[target.Item1] = new NativeTarget(names[0], receipt);
		}

		var releaseProofs = AdmitReleaseProofs(compilation);

		foreach (var root in compilation.Dependencies.Roots)
		{
			RequireExactRootReleaseProof(root, releaseProofs);
		}

		foreach (var node in compilation.Dependencies.Nodes)
		{
			var graph = node.Graph;
			if (!releaseProofs.TryGetValue(graph, out var proof))
				throw new InvalidOperationException("MIR generated or local body has no exact strict proof.");

			var root = compilation.Dependencies.Roots.SingleOrDefault(candidate => ReferenceEquals(candidate.Graph, graph));
			var generated = root is null;
			var name = root?.Definition.EmissionName ?? $"$mir.generated.{bodies.Count}";

			if (!MatchesPreparedBodyKind(generated, graph, proof))
			{
				throw new InvalidOperationException("MIR body kind does not match the prepared schedule.");
			}

			var captured = new HashSet<TypeIdentity>();

			if (!SupportsForeignBooleanUses(graph))
			{
				throw CreateUnsupportedScalarBodyException(name, "foreign bool");
			}

			var hasUnsupportedCapture = graph.CaptureSlots.Any(slot =>
				!HirCopyableCallValue.SupportsCaptureStorage(slot.Type, graph.StorageShapes)
				|| !CaptureType(graph, slot.Type, captured));
			if (hasUnsupportedCapture)
			{
				throw CreateUnsupportedScalarBodyException(name, "capture shape");
			}

			foreach (var global in graph.GlobalStorage.Values)
			{
				if (global.IsForeign && !compilation.VerifiedDemand.Globals.Any(declaration =>
					declaration.SupportsForeignTransport && declaration.Storage == global))
				{
					throw CreateUnsupportedScalarBodyException(name, "global");
				}

				if (!SupportsStaticType(graph, global.Type))
				{
					if (!global.IsForeign || !nativeObjectTypes.Contains(global.Type))
					{
						throw CreateUnsupportedScalarBodyException(name, "global");
					}
				}

				if (!CaptureType(graph, global.Type, captured))
				{
					throw CreateUnsupportedScalarBodyException(name, "global");
				}
			}

			if (graph.Locals.Any(local => !CaptureType(graph, local.Type, captured)))
			{
				throw CreateUnsupportedScalarBodyException(name, "local");
			}

			if (!CaptureType(graph, graph.Signature.ReturnType, captured))
			{
				throw CreateUnsupportedScalarBodyException(name, "return");
			}

			var hasUnsupportedParameter = graph.Signature.Parameters.Any(parameter =>
				parameter.PassingMode is not (HirPassingMode.Value or HirPassingMode.ReadOnlyReference
					or HirPassingMode.MutableReference or HirPassingMode.RawPointer)
				|| !CaptureType(graph, parameter.Type, captured));
			if (hasUnsupportedParameter)
			{
				throw CreateUnsupportedScalarBodyException(name, "parameter");
			}

			if (HasInvalidSyntheticPlan(graph))
			{
				var message = $"MIR body '{name}' has an invalid synthetic extension plan.";

				throw new InvalidOperationException(message);
			}

			var wholeLiveReplacements = CaptureWholeLiveReplacements(graph);
			var control = MirPhysicalControlPlan.Capture(graph);
			var missingOperations = InspectOperationCoverage(graph, wholeLiveReplacements);
			if (!missingOperations.IsEmpty)
			{
				var missing = string.Join(", ", missingOperations);
				var message = $"Unsupported scalar MIR operations in {name}: {missing}.";

				throw new InvalidOperationException(message);
			}

			foreach (var block in graph.Blocks)
			{
				foreach (var instruction in block.Instructions)
				{
					if (instruction is MirValueInstruction value && !CaptureType(graph, value.Type, captured))
					{
						throw CreateUnsupportedStorageTransportException(instruction);
					}

					if (instruction is MirPlaceInstruction place && !CaptureType(graph, place.Type, captured))
					{
						throw CreateUnsupportedStorageTransportException(instruction);
					}

					if (instruction is MirHeapReserve reserve)
					{
						if (!CaptureType(graph, reserve.AllocatedType, captured))
						{
							throw CreateUnsupportedStorageTransportException(instruction);
						}

						if (MirTypeContracts.IsOwned(reserve.Type, graph.StorageShapes) && !IsLeafOwner(graph, reserve.Type))
						{
							throw CreateUnsupportedStorageTransportException(instruction);
						}
					}

					if (instruction is MirHeapReserve heap)
					{
						var reservation = new MirPlaceId(block.Id, block.Instructions.IndexOf(instruction));
						var selectedPlan = graph.AllocationPlans.FirstOrDefault(plan => plan.Reservation == reservation);

						if (heap.Descriptor is not { } descriptor)
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (!descriptor.IsValid())
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (!compilation.PhysicalContracts.TryGetStorage(heap.AllocatedType, out var receipt))
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (receipt.Layout is not { } heapLayout)
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (!descriptor.MatchesLayout(heapLayout, compilation.Target.LayoutProvenance))
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (selectedPlan is null)
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (selectedPlan.Mode == MirAllocationMode.Synthetic)
						{
							throw CreateInvalidHeapLayoutException(name);
						}

						if (!Equals(selectedPlan.Descriptor, descriptor))
						{
							throw CreateInvalidHeapLayoutException(name);
						}
					}
				}
			}

			var signature = graph.Signature;
			var abi = ResolvePreparedBodyAbi(compilation, graph, signature, generated);
			if (nativeTargets.TryGetValue(signature.Callable, out var nativeTarget) && !abi.IsCompatibleWith(nativeTarget.Abi))
			{
				throw new InvalidOperationException("MIR native body and invocation disagree on transport.");
			}

			if (!MatchesPreparedDirectAbi(abi, signature, generated))
			{
				throw new InvalidOperationException("Scalar MIR body has no prepared direct ABI.");
			}

			if (!MatchesNativeExport(compilation, graph, signature, name, abi, root))
			{
				throw new InvalidOperationException("Native export has no exact verified declaration and ABI.");
			}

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
			{
				continue;
			}

			var graph = compilation.Dependencies.Nodes
				.Select(node => node.Graph)
				.FirstOrDefault(candidate => IsStaticGlobalGraph(candidate, identity, global, nativeObjectTypes));
			if (graph is not null)
			{
				if (!CaptureType(graph, identity, new HashSet<TypeIdentity>()))
				{
					throw new InvalidOperationException("Aggregate global disagrees with its represented concrete storage shape.");
				}

				continue;
			}

			// Static formation is a distinct semantic root. An unused
			// definition must not require an unrelated executable body to
			// manufacture its storage contract.
			if (!global.SupportsDetachedStaticDefinition(compilation.PhysicalContracts))
			{
				if (!global.SupportsIndependentForeignDeclaration(compilation.PhysicalContracts))
				{
					throw new InvalidOperationException("Aggregate global has no admitted concrete storage shape.");
				}
			}
		}

		var staticForwarders = ImmutableDictionary.CreateBuilder<string, Body>(StringComparer.Ordinal);

		foreach (var global in compilation.VerifiedDemand.Globals.Where(global => global.DefinesStorage && global.BoundInitializer?.Callable is not null))
		{
			var initializer = global.BoundInitializer!;
			var relocation = compilation.Dependencies.StaticRelocations.Single(edge => edge.Kind == PreparedDependencyKind.StaticRelocation && ReferenceEquals(edge.StaticInitializer, initializer));
			var forwarder = compilation.Dependencies.StaticRelocations.Single(edge => edge.Kind == PreparedDependencyKind.StaticForwarder && ReferenceEquals(edge.StaticInitializer, initializer));
			var selected = bodies.Single(body => ReferenceEquals(body.Graph, forwarder.Body));
			if (!MatchesStaticDelegateForwarder(compilation, global, selected, relocation, forwarder, bodies))
			{
				throw new InvalidOperationException("MIR static delegate lacks its exact relocation and forwarding graph.");
			}

			staticForwarders.Add(global.QualifiedName, selected);
		}

		TypeSymbol? formatter = null;

		if (compilation.Dependencies.Nodes.Any(node => ContainsFormatSink(node.Graph)))
		{
			if (compilation.PhysicalContracts.Formatter is not { } identity)
			{
				throw CreateInvalidFormatterException();
			}

			if (compilation.PhysicalContracts.Storage.GetValueOrDefault(identity) is not { Symbol: StructTypeSymbol selected, Layout: not null })
			{
				throw CreateInvalidFormatterException();
			}

			if (!compilation.PhysicalContracts.TryGetTypeRevision(selected, out var revision) || !revision.IsFormatter)
			{
				throw CreateInvalidFormatterException();
			}

			formatter = selected;
		}

		var result = new MirScalarModulePlan(bodies.ToImmutable(), types.ToImmutable(), structures.ToImmutable(), nativeTargets.ToImmutable(),
			delegateAbi.ToImmutable(), staticForwarders.ToImmutable(), formatter, importedTargets);
		foreach (var node in compilation.Dependencies.Nodes)
		{
			ValidateGeneratedCallables(result, node.Graph);
			ValidateDependencies(result, compilation, importedTargets, node);
		}

		return result;

		// <summary>
		// Checks whether a type is captured together with all recursively reachable storage shapes.
		// </summary>
		bool CaptureType(MirBody graph, TypeIdentity identity, HashSet<TypeIdentity> captured)
		{
			if (identity.Equals(TypeSymbol.Void.Identity) || captured.Contains(identity))
			{
				return true;
			}

			if (!capturing.Add(identity))
			{
				var cycleShape = graph.StorageShapes.GetValueOrDefault(identity);
				if (cycleShape is HirOptionShape { IsNpo: true })
				{
					return true;
				}

				if (cycleShape is not HirReferenceShape activeReference)
				{
					return false;
				}

				if (!capturing.Contains(activeReference.Referent) && !captured.Contains(activeReference.Referent))
				{
					return false;
				}

				return HirCopyableCallValue.SupportsOrdinaryStorage(activeReference.Referent, graph.StorageShapes);
			}

			if (!compilation.PhysicalContracts.Storage.TryGetValue(identity, out var receipt))
			{
				return false;
			}

			if (receipt.Symbol is not { } symbol || receipt.Layout is null)
			{
				return false;
			}

			if (!compilation.PhysicalContracts.TryGetTypeRevision(symbol, out var revision))
			{
				return false;
			}

			if (!ScalarPrimitiveFacts.IsScalar(identity) && !identity.Equals(TypeSymbol.String.Identity))
			{
				var shapeContract = graph.StorageShapes.GetValueOrDefault(identity);
				if (!revision.MatchesShape(shapeContract))
				{
					return false;
				}

				if (!IsAdmittedCapturedShape(graph, identity, shapeContract, nativeObjectTypes))
				{
					return false;
				}

				switch (shapeContract)
				{
					case HirFormatterShape:
						break;

					case HirDelegateShape callable:
						if (!CaptureType(graph, callable.ReturnType, captured))
						{
							return false;
						}

						if (callable.Parameters.Any(parameter => !CaptureType(graph, parameter, captured)))
						{
							return false;
						}

						var transport = callable.NativeAbi is { } nativeIdentity
							? compilation.PhysicalContracts.NativeAbi.GetValueOrDefault(nativeIdentity)
							: compilation.PhysicalContracts.SafeDelegateAbi.GetValueOrDefault(identity);
						if (transport is null)
						{
							return false;
						}

						if (transport.IsVariadic)
						{
							return false;
						}

						if (transport.Return.OwnershipState is not null)
						{
							return false;
						}

						if (transport.Parameters.Any(parameter => parameter.OwnershipState is not null))
						{
							return false;
						}

						if (delegateAbi.TryGetValue(identity, out var previous) && !previous.IsCompatibleWith(transport))
						{
							return false;
						}

						delegateAbi[identity] = transport;

						break;

					case HirRawPointerShape raw:
						if (!capturing.Contains(raw.Element) && !CaptureType(graph, raw.Element, captured))
						{
							return false;
						}

						break;

					case HirRawUnionShape rawUnion:
						if (receipt.Union?.Representation != UnionRepresentation.Raw)
						{
							return false;
						}

						if (rawUnion.Fields.Any(field => !CaptureType(graph, field.Type, captured)))
						{
							return false;
						}

						break;

					case HirReferenceShape reference:
						if (!IsAcceptedReferenceReferent(graph, reference))
						{
							return false;
						}

						if (!capturing.Contains(reference.Referent) && !CaptureType(graph, reference.Referent, captured))
						{
							return false;
						}

						break;

					case HirSliceShape slice:
						var hasScalarSliceElement = ScalarPrimitiveFacts.IsScalar(slice.Element)
							|| slice.Element.Equals(TypeSymbol.String.Identity)
							|| graph.StorageShapes.GetValueOrDefault(slice.Element) is HirEnumShape or HirOptionShape;

						if (!hasScalarSliceElement)
						{
							return false;
						}

						if (!CaptureType(graph, slice.Element, captured))
						{
							return false;
						}

						break;

					case HirOptionShape option:
						if (receipt.Union?.Representation != (option.IsNpo ? UnionRepresentation.NullPointer : UnionRepresentation.Tagged))
						{
							return false;
						}

						if (!CaptureType(graph, option.Payload, captured))
						{
							return false;
						}

						break;

					case HirResultShape resultShape:
						if (receipt.Union?.Representation != UnionRepresentation.Tagged)
						{
							return false;
						}

						if (!CaptureType(graph, resultShape.Ok.Payload, captured))
						{
							return false;
						}

						if (!CaptureType(graph, resultShape.Err.Payload, captured))
						{
							return false;
						}

						break;

					case HirUnionShape union:
						if (receipt.Union?.Representation != UnionRepresentation.Tagged)
						{
							return false;
						}

						if (union.Variants.Length > 256)
						{
							return false;
						}

						if (union.Variants.Any(variant => !CaptureType(graph, variant.Type, captured)))
						{
							return false;
						}

						break;

					case HirEnumShape:
						break;

					case HirArrayShape array:
						if (!CaptureType(graph, array.Element, captured))
						{
							return false;
						}

						break;

					case HirStructShape shape when receipt.Structure is { } layout:
						if (shape.Fields.Length != layout.Fields.Count)
						{
							return false;
						}

						for (var ordinal = 0; ordinal < shape.Fields.Length; ordinal++)
						{
							var field = shape.Fields[ordinal];
							var physical = layout.Fields[ordinal];
							if (physical.DeclarationIndex != ordinal)
							{
								return false;
							}

							if (physical.Name != field.Name)
							{
								return false;
							}

							if (!CaptureType(graph, field.Type, captured))
							{
								return false;
							}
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
		var names = compilation.Functions
			.Select(function => function.EmissionName)
			.Concat(compilation.VerifiedDemand.Signatures
				.Where(signature => !signature.IsExternalDeclaration)
				.Select(signature => signature.SelectedSymbol?.ImportName ?? signature.EmissionName))
			.ToHashSet(StringComparer.Ordinal);

		foreach (var signature in compilation.VerifiedDemand.Signatures.Where(signature => signature.IsExternalDeclaration))
		{
			if (signature.CallableIdentity is not { } identity)
			{
				throw CreateInvalidImportedInterfaceException();
			}

			if (!compilation.TryGetPreparedCallableAbi(identity, out var abi))
			{
				throw CreateInvalidImportedInterfaceException();
			}

			if (abi.Kind != AbiSignatureKind.Internal)
			{
				throw CreateInvalidImportedInterfaceException();
			}

			if (!ReferenceEquals(abi.Target, compilation.Target))
			{
				throw CreateInvalidImportedInterfaceException();
			}

			if (abi.IsVariadic || abi.HasSRet || abi.HasHiddenContext)
			{
				throw CreateInvalidImportedInterfaceException();
			}

			if (!names.Add(signature.EmissionName))
			{
				throw CreateInvalidImportedInterfaceException();
			}

			ImportedTarget target;

			if (SdkInterfaceReceipt.TryCaptureCallable(compilation, signature, abi, true, out var sdk))
			{
				target = new ImportedTarget(signature, abi, null, sdk);
			}
			else
			{
				if (signature.Declaration is not FunctionDeclarationSyntax { HasBody: false })
				{
					throw CreateUnauthorizedImportedInterfaceException();
				}

				if (!compilation.TryGetImportedCallableAuthorization(signature, abi, out var authorization))
				{
					throw CreateUnauthorizedImportedInterfaceException();
				}

				if (!SupportsValue(abi.Return, authorization, allowVoid: true))
				{
					throw CreateUnauthorizedImportedInterfaceException();
				}

				if (!abi.Parameters.All(parameter => SupportsValue(parameter, authorization)))
				{
					throw CreateUnauthorizedImportedInterfaceException();
				}

				target = new ImportedTarget(signature, abi, authorization);
			}

			if (!result.TryAdd(identity, target))
			{
				throw new InvalidOperationException("Imported callable appears more than once.");
			}
		}

		return result.ToImmutable();

		// <summary>
		// Checks whether an imported value's transport and ownership form is permitted by its authorization.
		// </summary>
		bool SupportsValue(AbiValuePlan value, PackageArtifactAuthorization authorization, bool allowVoid = false)
		{
			if (value.OwnershipState is not null || value.PassingMode != AbiPassingMode.Direct)
			{
				return false;
			}

			var type = value.SemanticType;
			if (ScalarPrimitiveFacts.IsScalar(type.Identity) || type.Identity.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			if (allowVoid && type.Identity.Equals(TypeSymbol.Void.Identity))
			{
				return true;
			}

			if (type is EnumTypeSymbol enumeration)
			{
				if (!compilation.PhysicalContracts.TryGetStorage(enumeration.Identity, out var enumReceipt))
				{
					return false;
				}

				return ReferenceEquals(enumReceipt.Symbol, enumeration) && enumReceipt.Layout is not null;
			}

			if (type is PointerTypeSymbol reference)
			{
				if (ScalarPrimitiveFacts.IsScalar(reference.ReferencedType.Identity))
				{
					return true;
				}

				return reference.ReferencedType is EnumTypeSymbol or StructTypeSymbol;
			}

			return type is StructTypeSymbol structure && authorization.MatchesStruct(structure, compilation.PhysicalContracts, value);
		}
	}

	/// <summary>
	/// Checks whether an imported call site matches its authorized detached signature and ABI.
	/// </summary>
	private static bool MatchesImportedCall(MirBody graph, PreparedDependency edge, ImportedTarget imported)
	{
		if (edge.Receiver is not null)
		{
			return false;
		}

		if (edge.Signature is not { } signature)
		{
			return false;
		}

		if (!signature.Callable.Equals(edge.Target))
		{
			return false;
		}

		if (!signature.ReturnType.Equals(imported.Abi.Return.SemanticType.Identity))
		{
			return false;
		}

		if (signature.ReturnArrayState is not null)
		{
			return false;
		}

		if (!signature.Parameters.All(parameter => parameter.ArrayState is null && SupportsImportedParameter(graph, parameter)))
		{
			return false;
		}

		var hasSupportedReturn = signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			|| signature.ReturnType.Equals(TypeSymbol.String.Identity)
			|| HirCopyableCallValue.SupportsDetachedStorage(signature.ReturnType, graph.StorageShapes)
			|| graph.StorageShapes.GetValueOrDefault(signature.ReturnType) is HirReferenceShape;
		if (!hasSupportedReturn)
		{
			return false;
		}

		if (!Enumerable.SequenceEqual(signature.Parameters.Select(parameter => parameter.Type), imported.Abi.Parameters.Select(parameter => parameter.SemanticType.Identity)))
		{
			return false;
		}

		return graph.Blocks
			.SelectMany(block => block.Instructions)
			.OfType<MirInvoke>()
			.Any(call => ReferenceEquals(call.Selection.Signature, signature)
				&& call.Receiver is null
				&& call.Selection.Receiver is null);

		// <summary>
		// Checks whether one imported parameter passes value or matching reference transport.
		// </summary>
		static bool SupportsImportedParameter(MirBody graph, HirParameter parameter)
		{
			if (graph.StorageShapes.GetValueOrDefault(parameter.Type) is HirReferenceShape reference)
			{
				return parameter.PassingMode == (reference.IsMutable ? HirPassingMode.MutableReference : HirPassingMode.ReadOnlyReference);
			}

			if (parameter.PassingMode != HirPassingMode.Value)
			{
				return false;
			}

			if (parameter.Type.Equals(TypeSymbol.String.Identity))
			{
				return true;
			}

			return HirCopyableCallValue.SupportsDetachedStorage(parameter.Type, graph.StorageShapes);
		}
	}

	/// <summary>
	/// C boolean objects occupy a byte. Only direct reads and stores are
	/// supported until pointer transport carries the foreign representation.
	/// </summary>
	private static bool SupportsForeignBooleanUses(MirBody graph)
	{
		var bytePlaces = graph.Blocks
			.SelectMany(block => block.Instructions
				.Select((instruction, ordinal) => (block, instruction, ordinal)))
			.Where(entry => entry.instruction is MirGlobalAddress address
				&& graph.GlobalStorage[address.Global].ForeignLinkage is { IsByteBoolean: true })
			.Select(entry => new MirPlaceId(entry.block.Id, entry.ordinal))
			.ToHashSet();
		if (bytePlaces.Count == 0)
		{
			return true;
		}

		foreach (var block in graph.Blocks)
		{
			if (MirOperandUses.Places(block.Terminator).Any(bytePlaces.Contains))
			{
				return false;
			}

			foreach (var instruction in block.Instructions)
			{
				if (instruction is not (MirRead or MirStore))
				{
					if (MirOperandUses.Places(instruction).Any(bytePlaces.Contains))
					{
						return false;
					}
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Static aggregates must be detached from independent ownership and
	/// lifetime state. Their immutable initializer is encoded using the
	/// same captured physical layout as ordinary MIR storage.
	/// </summary>
	private static bool SupportsStaticType(MirBody graph, TypeIdentity type)
	{
		if (ScalarPrimitiveFacts.IsScalar(type))
		{
			return true;
		}

		if (graph.StorageShapes.GetValueOrDefault(type) is HirRawPointerShape or HirDelegateShape or HirReferenceShape)
		{
			return true;
		}

		return HirCopyableCallValue.SupportsOrdinaryStorage(type, graph.StorageShapes);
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
			{
				throw new InvalidOperationException("Executable verification has duplicate or missing proof identities.");
			}
		}

		if (proofs.Count != compilation.Dependencies.Nodes.Length)
		{
			throw new InvalidOperationException("Executable verification has an incomplete release proof inventory.");
		}

		if (compilation.Dependencies.Nodes.Any(node => !proofs.ContainsKey(node.Graph)))
		{
			throw new InvalidOperationException("Executable verification has an incomplete release proof inventory.");
		}

		foreach (var node in compilation.Dependencies.Nodes)
		{
			var graph = node.Graph;
			var proof = proofs[graph];
			if (!HasValidRevisionProof(compilation, graph, proof))
			{
				throw new InvalidOperationException("Executable verification requires an exact revision-scoped proof receipt.");
			}

			if (!HasVerifiedFinalGraph(graph, proof.Effects))
			{
				throw new InvalidOperationException("Executable verification requires a fully verified final graph.");
			}

			if (!MatchesProofSource(graph, proof))
			{
				throw new InvalidOperationException("Executable verification proof belongs to a different source instance.");
			}

			try
			{
				if (!new MirCleanupElaboration(graph, proof.Effects).IsValid())
				{
					throw new InvalidOperationException("Executable verification has a stale cleanup elaboration receipt.");
				}
			}
			catch (InvalidOperationException)
			{
				throw new InvalidOperationException("Executable verification has an invalid cleanup elaboration receipt.");
			}
		}

		return proofs.ToImmutable();
	}

	/// <summary>
	/// Checks that the proof carries the exact target, cleanup contract, and allocation binding for the graph.
	/// </summary>
	private static bool HasValidRevisionProof(PreparedExecutableCompilation compilation, MirBody graph, PreparedMirProof proof)
	{
		if (proof.Proof is not { } finalProof)
		{
			return false;
		}

		if (!ReferenceEquals(finalProof.Target, compilation.Target))
		{
			return false;
		}

		if (!proof.MatchesGraph())
		{
			return false;
		}

		if (!MirEffectRevisionBoundary.MatchesCleanupContract(graph, proof.Effects, finalProof.EffectRevision))
		{
			return false;
		}

		if (finalProof.EffectRevision.FinalFacts is not { AllocationBinding: { } allocationBinding })
		{
			return false;
		}

		if (!allocationBinding.Matches(graph, compilation.Target))
		{
			return false;
		}

		return allocationBinding.Matches(graph);
	}

	/// <summary>
	/// Checks that the final graph passed structural and semantic verification with its stored effects.
	/// </summary>
	private static bool HasVerifiedFinalGraph(MirBody graph, MirCallEffects? effects)
	{
		if (graph.GraphState != MirGraphState.Verified || graph.CleanupReceipt is null)
		{
			return false;
		}

		if (!MirStructuralVerifier.IsStructurallyValid(graph))
		{
			return false;
		}

		return MirSemanticVerifier.IsValid(graph, effects);
	}

	/// <summary>
	/// Checks that the proof source revision and signature are the exact graph instances.
	/// </summary>
	private static bool MatchesProofSource(MirBody graph, PreparedMirProof proof)
	{
		if (!ReferenceEquals(proof.Source.Revision, graph.SourceRevision))
		{
			return false;
		}

		return ReferenceEquals(proof.Source.Signature, graph.Signature);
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

	/// <summary>
	/// Collects every unsupported instruction and terminator gap with the supplied whole-live transactions.
	/// </summary>
	private static ImmutableArray<MirPhysicalOperationGap> InspectOperationCoverage(MirBody graph,
		ImmutableDictionary<MirInstruction, MirPlaceId> wholeLiveReplacements)
	{
		var gaps = ImmutableArray.CreateBuilder<MirPhysicalOperationGap>();

		foreach (var block in graph.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (!MirInstructionSchema.IsAdmitted(instruction))
				{
					gaps.Add(new MirPhysicalOperationGap(block.Id, ordinal, instruction.GetType().Name));

					continue;
				}

				if (!SupportsInstruction(graph, instruction, wholeLiveReplacements))
				{
					gaps.Add(new MirPhysicalOperationGap(block.Id, ordinal, instruction.GetType().Name));

					continue;
				}

				if (!SupportsValueStateTransport(graph, instruction))
				{
					gaps.Add(new MirPhysicalOperationGap(block.Id, ordinal, instruction.GetType().Name));
				}
			}

			if (!MirInstructionSchema.IsAdmitted(block.Terminator))
			{
				gaps.Add(new MirPhysicalOperationGap(block.Id, null, block.Terminator.GetType().Name));

				continue;
			}

			if (!SupportsTerminator(graph, block.Terminator))
			{
				gaps.Add(new MirPhysicalOperationGap(block.Id, null, block.Terminator.GetType().Name));

				continue;
			}

			if (MirControlFlow.Successors(block.Terminator).Any(edge => !SupportsCleanup(graph, edge.CleanupOperations)))
			{
				gaps.Add(new MirPhysicalOperationGap(block.Id, null, block.Terminator.GetType().Name));
			}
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
	/// Canonical default constants require a scalar slot, string payload,
	/// existing enum constant, or a formation recipe with no active cleanup.
	/// </summary>
	private static bool SupportsDefaultConstant(MirBody graph, MirDefaultConstant constant)
	{
		if (ScalarPrimitiveFacts.IsScalar(constant.Type))
		{
			return true;
		}

		if (constant.Value.Kind == BoundDefaultArgumentKind.String)
		{
			return constant.Type.Equals(TypeSymbol.String.Identity);
		}

		if (constant.Value.Kind == BoundDefaultArgumentKind.EnumValue)
		{
			return graph.StorageShapes.GetValueOrDefault(constant.Type) is HirEnumShape;
		}

		if (constant.Value.Kind != BoundDefaultArgumentKind.DefaultValue)
		{
			return false;
		}

		if (!HirDefaultRecipe.IsSupported(constant.Type, graph.StorageShapes))
		{
			return false;
		}

		if (!MirTypeContracts.IsOwned(constant.Type, graph.StorageShapes))
		{
			return true;
		}

		return HirDefaultRecipe.FormsWithoutActiveResources(constant.Type, graph.StorageShapes);
	}

	/// <summary>
	/// Checks whether one MIR instruction belongs to the admitted physical operation family.
	/// </summary>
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
				or MirTypeDescriptor or MirConstructionAddress or MirConstruct or MirOptionalInvoke
				or MirFunctionDelegate or MirBoundMethodDelegate or MirLambda or MirNativeFunctionAddress or MirDelegateInvoke
				or MirSliceView or MirSliceLength or MirSliceAddress
				or MirHeapReserve or MirHeapInitializeField or MirHeapPublish or MirHeapInitializeElements
				or MirAllocationSucceeded or MirAllocationErrorCode
				or MirFinallyActivate or MirDeferCaptureAddress or MirCleanupValue or MirIteratorInvoke or MirTakeDeferOwner
				or MirTaggedValue or MirResultValue or MirResultPayload or MirOptionPayload
				or MirVariantTest or MirPatternPayload or MirPayloadAddress or MirValueField
				or MirEnumConstant or MirEnumBinary or MirEnumTest or MirStorageBegin or MirInitialize or MirIntegerConvert => true,
			MirIntrinsic intrinsic => SupportsIntrinsicInstruction(intrinsic),
			MirNativeInvoke native => SupportsNativeInvoke(native),
			MirFormatSink sink => SupportsFormatSink(sink),
			MirFormatText text => text.Text is not null,
			MirFormatPart part => part.Selection is not null,
			MirFormatStringFinish finish => finish.Type.Equals(TypeSymbol.String.Identity),
			MirInlineAsm assembly => SupportsInlineAsm(assembly),
			MirRead read => SupportsReadInstruction(graph, read),
			MirStore store => SupportsDestination(graph, store.Place) || IsConstructorTaggedStore(graph, store),
			MirOwnedExternalStore externalStore => SupportsExternalStoreDestination(graph, externalStore.Place),
			MirStageMove move => SupportsOwnerPlace(graph, move.Source),
			MirIsLive => true,
			MirBeginReplacement begin => SupportsOwnerPlace(graph, begin.Destination) || wholeLiveReplacements.ContainsKey(begin),
			MirBeginConstructorReplacement begin => SupportsOwnerPlace(graph, begin.Destination) || wholeLiveReplacements.ContainsKey(begin),
			MirConstructInto construct => SupportsOwnerPlace(graph, construct.Destination) || wholeLiveReplacements.ContainsKey(construct),
			MirDestroyOld destroy => SupportsDestroyOldInstruction(graph, destroy, wholeLiveReplacements),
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
			MirInvoke call => SupportsInvokeInstruction(call),
			_ => false
		};
	}

	/// <summary>
	/// Checks whether a closed intrinsic selection matches its catalog contract.
	/// </summary>
	private static bool SupportsIntrinsicInstruction(MirIntrinsic intrinsic)
	{
		if (intrinsic.Selection.Intrinsic is not { } selected)
		{
			return false;
		}

		if (!MirIntrinsicContract.IsClosedOperation(selected.Operation))
		{
			return false;
		}

		return selected.Matches(intrinsic.Selection);
	}

	/// <summary>
	/// Checks whether a native invocation matches its source signature and variadic promotions.
	/// </summary>
	private static bool SupportsNativeInvoke(MirNativeInvoke native)
	{
		if (!native.Abi.MatchesNativeSourceSignature(
			native.Selection.Signature.ReturnType,
			native.Selection.Signature.Parameters.Select(parameter => parameter.Type),
			native.Selection.IsVariadic))
		{
			return false;
		}

		return native.VariadicConversions.Length == native.Arguments.Length - native.Selection.Signature.Parameters.Length;
	}

	/// <summary>
	/// Checks whether a formatting sink context and receiver capability are admitted.
	/// </summary>
	private static bool SupportsFormatSink(MirFormatSink sink)
	{
		if (sink.Context is FormattingContextKind.ConsoleWrite
			or FormattingContextKind.ConsoleWriteLine
			or FormattingContextKind.StringInterpolation)
		{
			if (sink.Receiver is null)
			{
				return true;
			}
		}

		return sink.Context == FormattingContextKind.FormatterWrite && sink.Receiver is not null;
	}

	/// <summary>
	/// Checks whether an inline assembly operation has a template, operands, and admitted constraints.
	/// </summary>
	private static bool SupportsInlineAsm(MirInlineAsm assembly)
	{
		if (assembly.Template is null)
		{
			return false;
		}

		if (assembly.Operands.IsDefault || assembly.Clobbers.IsDefault)
		{
			return false;
		}

		if ((assembly.Options & ~(AsmOptions.Volatile | AsmOptions.AlignStack | AsmOptions.Intel)) != 0)
		{
			return false;
		}

		if (!assembly.Clobbers.All(InlineAsmValidator.IsValidClobber))
		{
			return false;
		}

		return assembly.Operands.All(operand =>
			ScalarPrimitiveFacts.IsScalar(operand.Type)
			&& !string.IsNullOrWhiteSpace(operand.Constraint)
			&& InlineAsmValidator.IsValidConstraint(operand.Constraint));
	}

	/// <summary>
	/// Checks whether a read stays non-owning or copies detached string data.
	/// </summary>
	private static bool SupportsReadInstruction(MirBody graph, MirRead read)
	{
		if (!MirTypeContracts.IsOwned(read.Type, graph.StorageShapes))
		{
			return true;
		}

		return read.Type.Equals(TypeSymbol.String.Identity) || read.BorrowOnly;
	}

	/// <summary>
	/// Checks whether old-owner destruction is part of an admitted whole-live transaction or owner cleanup.
	/// </summary>
	private static bool SupportsDestroyOldInstruction(MirBody graph, MirDestroyOld destroy,
		ImmutableDictionary<MirInstruction, MirPlaceId> wholeLiveReplacements)
	{
		if (wholeLiveReplacements.ContainsKey(destroy))
		{
			return true;
		}

		if (!SupportsOwnerPlace(graph, destroy.Destination))
		{
			return false;
		}

		return SupportsCleanup(graph, destroy.Operations);
	}

	/// <summary>
	/// Checks whether an invocation uses an admitted receiver or associated form and plain call transport.
	/// </summary>
	private static bool SupportsInvokeInstruction(MirInvoke call)
	{
		if (call.Receiver is null && call.Selection.Kind is not (CallableKind.Free or CallableKind.Associated))
		{
			return false;
		}

		if (call.Selection.IsNative || call.Selection.IsDelegate || call.Selection.IsVariadic)
		{
			return false;
		}

		return call.Selection.Intrinsic is null;
	}

	/// <summary>
	/// Every owning array producer needs an explicit availability mask.
	/// The generic value emitter must never invent one for an operation
	/// that has no physical state transport.
	/// </summary>
	private static bool SupportsValueStateTransport(MirBody graph, MirInstruction instruction)
	{
		if (instruction is not MirValueInstruction value)
		{
			return true;
		}

		if (graph.StorageShapes.GetValueOrDefault(value.Type) is not HirArrayShape)
		{
			return true;
		}

		if (!MirTypeContracts.IsOwned(value.Type, graph.StorageShapes))
		{
			return true;
		}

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
				{
					continue;
				}

				var place = graph.Blocks[placeId.Block.Ordinal].Instructions[placeId.Ordinal] as MirPlaceInstruction;
				if (place is not { IsWritable: true })
				{
					continue;
				}

				if (!IsLeafOwner(graph, place.Type))
				{
					continue;
				}

				if (graph.StorageShapes.GetValueOrDefault(place.Type) is not HirStructShape leaf)
				{
					continue;
				}

				if (!leaf.Fields.All(field => ScalarPrimitiveFacts.IsScalar(field.Type)))
				{
					continue;
				}

				var borrowed = place is MirDereferenceAddress;
				var child = instruction is MirBeginReplacement && MirCallEffects.IsDestructorChildReplacementPlace(graph, placeId);
				if (!borrowed && !child)
				{
					continue;
				}

				if (!MatchesWholeLiveReplacementTransaction(graph, block, index, placeId, place.Type, instruction))
				{
					throw new InvalidOperationException("Invalid whole-live replacement transport.");
				}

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
	/// Checks the exact four-operation whole-live replacement sequence around one begin instruction.
	/// </summary>
	private static bool MatchesWholeLiveReplacementTransaction(MirBody graph, MirBlock block, int index,
		MirPlaceId placeId, TypeIdentity placeType, MirInstruction begin)
	{
		if (index + 3 >= block.Instructions.Length)
		{
			return false;
		}

		if (block.Instructions[index + 1] is not MirDestroyOld destroy)
		{
			return false;
		}

		if (destroy.Destination != placeId)
		{
			return false;
		}

		if (destroy.Origin != begin.Origin)
		{
			return false;
		}

		if (block.Instructions[index + 3] is not MirPublishReplacement publish)
		{
			return false;
		}

		if (publish.Destination != placeId)
		{
			return false;
		}

		if (publish.Origin != begin.Origin)
		{
			return false;
		}

		if (!MatchesInstallation(begin, block.Instructions[index + 2], placeId))
		{
			return false;
		}

		return MatchesWholeLiveDrop(graph, destroy, placeType);
	}

	/// <summary>
	/// Retains the evaluated staged value or exact selected constructor
	/// and arguments; a transaction cannot substitute its installation.
	/// </summary>
	private static bool MatchesInstallation(MirInstruction begin, MirInstruction install, MirPlaceId destination)
	{
		if (begin is MirBeginReplacement staged && install is MirInstallReplacement value)
		{
			if (value.Destination != destination || value.Staged != staged.Staged)
			{
				return false;
			}

			return value.Origin == begin.Origin;
		}

		if (begin is MirBeginConstructorReplacement constructor && install is MirConstructInto construct)
		{
			if (construct.Destination != destination || !ReferenceEquals(construct.Selection, constructor.Selection))
			{
				return false;
			}

			if (!Enumerable.SequenceEqual(construct.Arguments, constructor.Arguments))
			{
				return false;
			}

			return construct.Origin == begin.Origin;
		}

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
		{
			return false;
		}

		for (var index = 0; index < recipe.Length; index++)
		{
			var operation = destroy.Operations[index];
			if (operation.Step != recipe[index] || operation.Place != destroy.Destination)
			{
				return false;
			}

			if (operation.Local is not null)
			{
				return false;
			}

			if (operation.Value is not null)
			{
				return false;
			}

			if (operation.Receiver is not null)
			{
				return false;
			}

			if (operation.Reservation is not null)
			{
				return false;
			}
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
		if (graph.StorageShapes.GetValueOrDefault(type) is not HirStructShape { Destructor: not null } structure)
		{
			return false;
		}

		if (!structure.Fields.All(field => HirCopyableCallValue.SupportsDetachedStorage(field.Type, graph.StorageShapes)))
		{
			return false;
		}

		if (!graph.DropRecipes.TryGetValue(type, out var recipe))
		{
			return false;
		}

		if (recipe.Count(step => step.Kind == MirDropStepKind.InvokeDestructor) != 1)
		{
			return false;
		}

		return recipe.All(step => step.Kind is not (MirDropStepKind.SelectField
			or MirDropStepKind.SelectActiveVariant
			or MirDropStepKind.RequiresChildAuthority));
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

	/// <summary>
	/// Checks whether a type has an admitted recursive ownership recipe and complete payload layout.
	/// </summary>
	private static bool IsSupportedOwner(MirBody graph, TypeIdentity type)
	{
		if (!MirTypeContracts.IsOwned(type, graph.StorageShapes))
		{
			return false;
		}

		if (!graph.DropRecipes.TryGetValue(type, out var recipe))
		{
			return false;
		}

		if (recipe.Any(step => step.Kind == MirDropStepKind.RequiresChildAuthority))
		{
			return false;
		}

		if (type.Equals(TypeSymbol.String.Identity))
		{
			return true;
		}

		return graph.StorageShapes.GetValueOrDefault(type) switch
		{
			HirArrayShape array => array.Extent > 0 && SupportsCompletePayload(graph, array.Element),
			HirStructShape { Destructor: null } structure
				=> !OwnershipStructStatePlan.Create(type, graph.StorageShapes).IsEmpty
					&& structure.Fields.All(field => SupportsCompletePayload(graph, field.Type)),
			HirStructShape structure => structure.Fields.All(field => SupportsCompletePayload(graph, field.Type)),
			HirOptionShape { IsNpo: false } option => SupportsCompletePayload(graph, option.Payload),
			HirResultShape result => SupportsCompletePayload(graph, result.Ok.Payload)
				&& SupportsCompletePayload(graph, result.Err.Payload),
			HirUnionShape union => union.Variants.All(variant => SupportsCompletePayload(graph, variant.Type)),
			_ => false
		};
	}

	/// <summary>
	/// Checks whether a payload is void, detached storage, or an admitted recursive owner.
	/// </summary>
	private static bool SupportsCompletePayload(MirBody graph, TypeIdentity payload)
	{
		if (payload.Equals(TypeSymbol.Void.Identity))
		{
			return true;
		}

		if (HirCopyableCallValue.SupportsDetachedStorage(payload, graph.StorageShapes))
		{
			return true;
		}

		return IsSupportedOwner(graph, payload);
	}

	/// <summary>
	/// Checks whether a store initializes a tagged constructor destination from its exact receiver slot.
	/// </summary>
	private static bool IsConstructorTaggedStore(MirBody graph, MirStore store)
	{
		if (graph.ConstructorOwner is not { } owner)
		{
			return false;
		}

		if (graph.Receiver is not { } receiver)
		{
			return false;
		}

		if (receiver != graph.Locals[0].Id)
		{
			return false;
		}

		var value = graph.Blocks[store.Value.Block.Ordinal].Instructions[store.Value.Ordinal];

		var taggedType = value switch
		{
			MirTaggedValue tagged => (TypeIdentity?)tagged.Type,
			MirResultValue result => result.Type,
			_ => null
		};

		if (taggedType is not { } type)
		{
			return false;
		}

		if (!type.Equals(owner))
		{
			return false;
		}

		if (graph.Blocks[store.Place.Block.Ordinal].Instructions[store.Place.Ordinal] is not MirDereferenceAddress dereference)
		{
			return false;
		}

		if (!dereference.IsWritable || !dereference.Type.Equals(owner))
		{
			return false;
		}

		if (graph.Blocks[dereference.Reference.Block.Ordinal].Instructions[dereference.Reference.Ordinal] is not MirRead read)
		{
			return false;
		}

		if (graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal] is not MirLocalAddress slot)
		{
			return false;
		}

		return slot.Local == receiver;
	}

	/// <summary>
	/// Checks whether a store destination is non-owning or an admitted owner place.
	/// </summary>
	private static bool SupportsDestination(MirBody graph, MirPlaceId id)
	{
		var place = (MirPlaceInstruction)graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
		if (!MirTypeContracts.IsOwned(place.Type, graph.StorageShapes))
		{
			return true;
		}

		return SupportsOwnerPlace(graph, id);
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

	/// <summary>
	/// Checks whether a place belongs to the admitted local owner address grammar.
	/// </summary>
	private static bool SupportsOwnerPlace(MirBody graph, MirPlaceId id)
	{
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] switch
		{
			MirLocalAddress local => IsSupportedOwner(graph, local.Type),
			MirFieldAddress field => SupportsOwnerFieldPlace(graph, field),
			MirIndexAddress index => SupportsOwnerElementPlace(graph, index),
			_ => false
		};
	}

	/// <summary>
	/// Checks that a struct field projects from an admitted destructor-free owner chain.
	/// </summary>
	private static bool SupportsOwnerFieldPlace(MirBody graph, MirFieldAddress field)
	{
		if (!IsSupportedOwner(graph, field.Type))
		{
			return false;
		}

		if (graph.Blocks[field.Receiver.Block.Ordinal].Instructions[field.Receiver.Ordinal] is not MirPlaceInstruction receiver)
		{
			return false;
		}

		if (receiver is not (MirLocalAddress or MirFieldAddress))
		{
			return false;
		}

		if (graph.StorageShapes.GetValueOrDefault(receiver.Type) is not HirStructShape { Destructor: null })
		{
			return false;
		}

		return SupportsOwnerPlace(graph, field.Receiver);
	}

	/// <summary>
	/// Checks that an array element projects directly from an admitted array root.
	/// </summary>
	private static bool SupportsOwnerElementPlace(MirBody graph, MirIndexAddress index)
	{
		if (!IsWholeArrayElement(graph, index.Type))
		{
			return false;
		}

		return graph.Blocks[index.Receiver.Block.Ordinal].Instructions[index.Receiver.Ordinal] is MirLocalAddress;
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
				if (!MatchesBackingGuard(graph, operations, index, root))
				{
					return false;
				}

				index += 3;

				continue;
			}

			if (!IsSupportedOwner(graph, root.Step.Type))
			{
				return false;
			}

			if (root.Step.Parent != -1)
			{
				return false;
			}

			if (!graph.DropRecipes.TryGetValue(root.Step.Type, out var recipe))
			{
				return false;
			}

			var parent = -1;

			if (root.Step.Kind == MirDropStepKind.SelectDestructorChild)
			{
				if (!MatchesDestructorChildSelection(graph, root))
				{
					return false;
				}

				parent = index++;
			}
			else if (!MatchesNonDestructorChildRoot(graph, root))
			{
				return false;
			}

			if (index + recipe.Length > operations.Length)
			{
				return false;
			}

			for (var ordinal = 0; ordinal < recipe.Length; ordinal++)
			{
				var step = recipe[ordinal];
				var actual = operations[index + ordinal];
				if (actual.Step != (step with { Parent = step.Parent < 0 ? parent : index + step.Parent }))
				{
					return false;
				}

				if (actual.Local != root.Local || actual.Place != root.Place)
				{
					return false;
				}

				if (actual.Value != root.Value || actual.Receiver != root.Receiver)
				{
					return false;
				}
			}

			index += recipe.Length;
		}

		return true;
	}

	/// <summary>
	/// Checks a complete backing guard triple and its matching heap reservation.
	/// </summary>
	private static bool MatchesBackingGuard(MirBody graph, ImmutableArray<MirBoundCleanupStep> operations,
		int index, MirBoundCleanupStep root)
	{
		if (index + 2 >= operations.Length)
		{
			return false;
		}

		if (root.Local is not { } local)
		{
			return false;
		}

		if (!ReferenceEquals(local.Revision, graph.SourceRevision))
		{
			return false;
		}

		if (local.Ordinal < 0 || local.Ordinal >= graph.Locals.Length)
		{
			return false;
		}

		if (graph.Locals[local.Ordinal] is not { IsHeapAllocated: true } owner)
		{
			return false;
		}

		if (owner.Id != local)
		{
			return false;
		}

		if (root.Step.Parent != -1 || root.Step.Type != owner.Type)
		{
			return false;
		}

		if (root.Step.Slot is not null || root.Step.Callable is not null)
		{
			return false;
		}

		if (!Equals(root.Origin, owner.Origin))
		{
			return false;
		}

		if (graph.Scopes.Count(scope => scope.Id == root.Scope && scope.OwnedCleanup.Contains(local)) != 1)
		{
			return false;
		}

		if (root.Place is not null || root.Value is not null || root.Receiver is not null)
		{
			return false;
		}

		if (root.Reservation is not { } reservation)
		{
			return false;
		}

		if (!ReferenceEquals(reservation.Block.Revision, graph.Revision))
		{
			return false;
		}

		if (reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= graph.Blocks.Length)
		{
			return false;
		}

		if (reservation.Ordinal < 0 || reservation.Ordinal >= graph.Blocks[reservation.Block.Ordinal].Instructions.Length)
		{
			return false;
		}

		if (graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal] is not MirHeapReserve reserve)
		{
			return false;
		}

		if (reserve.Local != local || reserve.Type != owner.Type)
		{
			return false;
		}

		for (var offset = 1; offset <= 2; offset++)
		{
			var step = operations[index + offset];
			if (step.Step.Kind != (offset == 1 ? MirDropStepKind.ReleaseBacking : MirDropStepKind.DischargeBacking))
			{
				return false;
			}

			if (step.Step.Parent != index || step.Step.Type != root.Step.Type)
			{
				return false;
			}

			if (step.Step.Slot is not null || step.Step.Callable is not null)
			{
				return false;
			}

			if (step.Scope != root.Scope || step.Origin != root.Origin)
			{
				return false;
			}

			if (step.Local != local || step.Reservation != reservation)
			{
				return false;
			}

			if (step.Place is not null || step.Value is not null || step.Receiver is not null)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Checks the explicit destructor-child selection header against the destructor receiver shape.
	/// </summary>
	private static bool MatchesDestructorChildSelection(MirBody graph, MirBoundCleanupStep root)
	{
		if (graph.DestructorOwner is not { } owner)
		{
			return false;
		}

		if (graph.Receiver is null || root.Receiver != graph.Receiver)
		{
			return false;
		}

		if (root.Step.Callable != graph.Signature.Callable)
		{
			return false;
		}

		if (root.Step.Slot is not { } field)
		{
			return false;
		}

		if (graph.StorageShapes.GetValueOrDefault(owner) is not HirStructShape structure)
		{
			return false;
		}

		if (field < 0 || field >= structure.Fields.Length)
		{
			return false;
		}

		if (!structure.Fields[field].Type.Equals(root.Step.Type))
		{
			return false;
		}

		if (root.Local is not null || root.Place is not null || root.Value is not null)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Checks that a non-destructor-child root uses an admitted owner owner place or scope root.
	/// </summary>
	private static bool MatchesNonDestructorChildRoot(MirBody graph, MirBoundCleanupStep root)
	{
		if (root.Receiver is not null)
		{
			return false;
		}

		if (root.Local is null && root.Place is null && root.Value is null)
		{
			return false;
		}

		if (root.Place is { } place && !SupportsOwnerPlace(graph, place))
		{
			return false;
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
		if (shape is not HirOptionShape { IsNpo: false } option)
		{
			return false;
		}

		return shapes.GetValueOrDefault(option.Payload) is HirDelegateShape { NativeAbi: null };
	}

	/// <summary>
	/// Checks whether a referent is a readonly descriptor wrapped in a non-pointer nullable Option.
	/// </summary>
	private static bool SupportsBorrowedNullableReference(MirBody graph, HirReferenceShape reference)
	{
		if (graph.StorageShapes.GetValueOrDefault(reference.Referent) is not HirOptionShape { IsNpo: true } option)
		{
			return false;
		}

		if (graph.StorageShapes.GetValueOrDefault(option.Payload) is not HirReferenceShape { IsMutable: false })
		{
			return false;
		}

		return HirCopyableCallValue.SupportsReadonlyDescriptor(reference.Referent, graph.StorageShapes);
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
			MirReturn returned => SupportsReturnTerminator(graph, returned),
			_ => false
		};
	}

	/// <summary>
	/// Checks that a return carries admitted cleanup and exact transferred heap-reserve backings.
	/// </summary>
	private static bool SupportsReturnTerminator(MirBody graph, MirReturn returned)
	{
		if (!SupportsCleanup(graph, returned.CleanupOperations))
		{
			return false;
		}

		if (returned.TransferredBackings.IsEmpty)
		{
			return true;
		}

		if (!returned.HasExactBackingSelection)
		{
			return false;
		}

		return returned.TransferredBackings.All(id => IsNonOwningHeapReserve(graph, id));
	}

	/// <summary>
	/// Checks whether a transferred backing identity resolves to a non-owning heap reservation.
	/// </summary>
	private static bool IsNonOwningHeapReserve(MirBody graph, MirPlaceId id)
	{
		if (graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is not MirHeapReserve reserve)
		{
			return false;
		}

		return !MirTypeContracts.IsOwned(reserve.Type, graph.StorageShapes);
	}

	/// <summary>
	/// Checks whether the prepared compilation has a gap or unresolved module demand that blocks admission.
	/// </summary>
	private static bool HasUnsupportedModuleDemand(PreparedExecutableCompilation compilation)
	{
		if (compilation.Coverage.Gaps.Any(gap => !IsContractCheckedBoundary(gap)))
		{
			return true;
		}

		if (compilation.Functions.IsEmpty && !compilation.HasDefinitionFilter)
		{
			return true;
		}

		if (compilation.HasUnauthorizedExternalUnits)
		{
			return true;
		}

		if (compilation.VerifiedDemand.Globals.Any(global =>
			!global.DefinesStorage
			&& !global.SupportsForeignTransport
			&& !SdkInterfaceReceipt.TryCaptureStorage(compilation, global, true, out _)
			&& !global.SupportsImportedPackageStorage(compilation)))
		{
			return true;
		}

		if (compilation.PhysicalContracts.HasUnavailableContracts)
		{
			return true;
		}

		if (compilation.Coverage.Proofs.Length != compilation.Dependencies.Nodes.Length)
		{
			return true;
		}

		return compilation.VerifiedDemand.Signatures.Any(signature => HasUnresolvedSignature(compilation, signature));
	}

	/// <summary>
	/// Checks whether a demanded signature lacks an external declaration marker or exact local definition.
	/// </summary>
	private static bool HasUnresolvedSignature(PreparedExecutableCompilation compilation, PreparedFunctionSignature signature)
	{
		if (signature.Declaration is ExternDeclarationSyntax or ExternBlockFunctionSyntax)
		{
			return false;
		}

		if (signature.IsExternalDeclaration)
		{
			return false;
		}

		return !compilation.Functions.Any(definition =>
			definition.CallableIdentity is not null
			&& definition.CallableIdentity.Equals(signature.CallableIdentity)
			&& definition.EmissionName == signature.EmissionName);
	}

	/// <summary>
	/// Resolves and validates the unique native target receipt for an operation ABI.
	/// </summary>
	private static AbiSignaturePlan ResolveNativeTargetReceipt(PreparedExecutableCompilation compilation,
		AbiSignatureIdentity abi, TypeIdentity callable, string[] names,
		ImmutableDictionary<TypeIdentity, NativeTarget>.Builder nativeTargets)
	{
		if (names.Length != 1)
		{
			throw CreateInvalidNativeTargetException();
		}

		if (!compilation.PhysicalContracts.NativeAbi.TryGetValue(abi, out var receipt) || receipt is null)
		{
			throw CreateInvalidNativeTargetException();
		}

		if (nativeTargets.TryGetValue(callable, out var existing) && !existing.Abi.IsCompatibleWith(receipt))
		{
			throw CreateInvalidNativeTargetException();
		}

		return receipt;
	}

	/// <summary>
	/// Validates that a dependency root carries its exact lowered graph and release proof.
	/// </summary>
	private static void RequireExactRootReleaseProof(PreparedDependencyRoot root,
		ImmutableDictionary<MirBody, PreparedMirProof> releaseProofs)
	{
		if (HasExactRootReleaseProof(root, releaseProofs))
		{
			return;
		}

		throw new InvalidOperationException("Scalar MIR root has no exact release proof.");
	}

	/// <summary>
	/// Checks that a root graph matches its lowered body, proof entry, and checked HIR source.
	/// </summary>
	private static bool HasExactRootReleaseProof(PreparedDependencyRoot root,
		ImmutableDictionary<MirBody, PreparedMirProof> releaseProofs)
	{
		var graph = root.Graph;
		if (graph is null)
		{
			return false;
		}

		if (root.Mir is not MirLoweredBody lowered || !ReferenceEquals(lowered.Body, graph))
		{
			return false;
		}

		if (!releaseProofs.TryGetValue(graph, out var proof))
		{
			return false;
		}

		return ReferenceEquals(proof.Source, root.Hir);
	}

	/// <summary>
	/// Checks that a generated body kind agrees with its graph origin and source proof.
	/// </summary>
	private static bool MatchesPreparedBodyKind(bool generated, MirBody graph, PreparedMirProof proof)
	{
		var hasGeneratedOrigin = graph.LambdaOrigin is not null || graph.ForwardingThunk is not null;
		if (generated != hasGeneratedOrigin)
		{
			return false;
		}

		if (!generated)
		{
			return true;
		}

		return proof.Source.LambdaOrigin is not null || proof.Source.ForwardingThunk is not null;
	}

	/// <summary>
	/// Checks whether any synthetic allocation, panic, or text extension plan fails validation.
	/// </summary>
	private static bool HasInvalidSyntheticPlan(MirBody graph)
	{
		if (graph.AllocationPlans.Any(plan => plan is null || !MirAllocationPlanValidator.IsValid(graph, plan)))
		{
			return true;
		}

		if (graph.PanicPlans.Any(plan => plan is null || !MirPanicPlanValidator.IsValid(graph, plan)))
		{
			return true;
		}

		return graph.TextPlans.Any(plan => plan is null || !MirTextPlanValidator.IsValid(graph, plan));
	}

	/// <summary>
	/// Resolves the prepared ABI plan for a generated, constructor, or ordinary body.
	/// </summary>
	private static AbiSignaturePlan ResolvePreparedBodyAbi(PreparedExecutableCompilation compilation,
		MirBody graph, HirSignature signature, bool generated)
	{
		if (generated)
		{
			if (!compilation.PhysicalContracts.GeneratedAbi.TryGetValue(graph, out var generatedAbi) || generatedAbi is null)
			{
				throw new InvalidOperationException("MIR generated callable has no prepared thunk ABI.");
			}

			return generatedAbi;
		}

		if (graph.ConstructorOwner is not null)
		{
			if (!compilation.PhysicalContracts.ConstructorAbi.TryGetValue(graph, out var constructorAbi) || constructorAbi is null)
			{
				throw new InvalidOperationException("MIR constructor has no prepared destination ABI.");
			}

			return constructorAbi;
		}

		if (compilation.TryGetPreparedCallableAbi(signature.Callable, out var callableAbi))
		{
			return callableAbi;
		}

		throw new InvalidOperationException("MIR body has no exact prepared callable ABI.");
	}

	/// <summary>
	/// Checks that the prepared ABI matches the checked signature, generated convention, and ownership states.
	/// </summary>
	private static bool MatchesPreparedDirectAbi(AbiSignaturePlan abi, HirSignature signature, bool generated)
	{
		if (abi.IsVariadic)
		{
			return false;
		}

		if (abi.HasHiddenContext != generated)
		{
			return false;
		}

		var expectedParameterCount = signature.Parameters.Length + (abi.HasSRet ? 1 : 0) + (generated ? 1 : 0);
		if (abi.PhysicalParameterCount != expectedParameterCount)
		{
			return false;
		}

		if (!abi.Return.SemanticType.Identity.Equals(signature.ReturnType))
		{
			return false;
		}

		if (!Enumerable.SequenceEqual(
			abi.Parameters.Select(parameter => parameter.SemanticType.Identity),
			signature.Parameters.Select(parameter => parameter.Type)))
		{
			return false;
		}

		if (!Equals(abi.Return.OwnershipState, signature.ReturnArrayState))
		{
			return false;
		}

		return Enumerable.SequenceEqual(
			abi.Parameters.Select(parameter => parameter.OwnershipState),
			signature.Parameters.Select(parameter => parameter.ArrayState));
	}

	/// <summary>
	/// Checks that a native export declaration and ABI match the admitted graph.
	/// </summary>
	private static bool MatchesNativeExport(PreparedExecutableCompilation compilation, MirBody graph,
		HirSignature signature, string name, AbiSignaturePlan abi, PreparedDependencyRoot? root)
	{
		if (graph.NativeExport is not { } export)
		{
			return true;
		}

		if (abi.Kind != AbiSignatureKind.Native)
		{
			return false;
		}

		if (!export.Abi.Equals(abi.Identity))
		{
			return false;
		}

		if (root is null)
		{
			return false;
		}

		return compilation.VerifiedDemand.Signatures.Any(declaration =>
			declaration.CallableIdentity?.Equals(signature.Callable) == true
			&& declaration.EmissionName == name
			&& declaration.ExportAlias == export.LinkageName);
	}

	/// <summary>
	/// Checks whether a dependency graph can represent the selected static global type.
	/// </summary>
	private static bool IsStaticGlobalGraph(MirBody graph, TypeIdentity identity, PreparedGlobalStorage global,
		HashSet<TypeIdentity> nativeObjectTypes)
	{
		if (SupportsStaticType(graph, identity))
		{
			return true;
		}

		if (!global.IsForeign)
		{
			return false;
		}

		if (!nativeObjectTypes.Contains(identity))
		{
			return false;
		}

		return graph.StorageShapes.ContainsKey(identity);
	}

	/// <summary>
	/// Checks the exact relocation, resolution, and forwarding thunk of a static delegate initializer.
	/// </summary>
	private static bool MatchesStaticDelegateForwarder(PreparedExecutableCompilation compilation, PreparedGlobalStorage global,
		Body selected, PreparedDependency relocation, PreparedDependency forwarder, IEnumerable<Body> bodies)
	{
		if (global.Type is not DelegateTypeSymbol symbol)
		{
			return false;
		}

		if (!compilation.PhysicalContracts.TryGetTypeRevision(symbol, out var revision))
		{
			return false;
		}

		if (revision.IsNativeDelegate)
		{
			return false;
		}

		if (relocation.Resolution != PreparedDependencyResolution.LocalMir)
		{
			return false;
		}

		if (!bodies.Any(body => ReferenceEquals(body.Graph, relocation.Body)))
		{
			return false;
		}

		if (forwarder.Resolution != PreparedDependencyResolution.LocalMir)
		{
			return false;
		}

		if (selected.Graph.ForwardingThunk is not { ContextReceiver: null } thunk)
		{
			return false;
		}

		if (!thunk.DelegateType.Equals(symbol.Identity))
		{
			return false;
		}

		if (!thunk.Target.Callable.Equals(relocation.Target))
		{
			return false;
		}

		if (!selected.Abi.Return.SemanticType.Identity.Equals(revision.DelegateReturn))
		{
			return false;
		}

		return Enumerable.SequenceEqual(
			selected.Abi.Parameters.Select(parameter => parameter.SemanticType.Identity),
			revision.DelegateParameters);
	}

	/// <summary>
	/// Checks whether any block in the graph contains a formatting sink instruction.
	/// </summary>
	private static bool ContainsFormatSink(MirBody graph)
	{
		foreach (var block in graph.Blocks)
		{
			if (block.Instructions.Any(instruction => instruction is MirFormatSink))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Validates that every formed delegate body resolves to its exact generated callable and nominal ABI.
	/// </summary>
	private static void ValidateGeneratedCallables(MirScalarModulePlan plan, MirBody body)
	{
		foreach (var instruction in body.Blocks.SelectMany(block => block.Instructions))
		{
			var generated = instruction switch
			{
				MirFunctionDelegate formation => (formation.Type, formation.Thunk),
				MirBoundMethodDelegate formation => (formation.Type, formation.Thunk),
				MirLambda formation => (formation.Type, formation.Implementation),
				_ => default
			};
			if (generated.Item2 is not { } graph)
			{
				continue;
			}

			if (!plan.ByCallable.TryGetValue(graph.Signature.Callable, out var selected))
			{
				throw CreateGeneratedDelegateMismatchException();
			}

			if (!ReferenceEquals(selected.Graph, graph))
			{
				throw CreateGeneratedDelegateMismatchException();
			}

			if (!plan.DelegateAbi.TryGetValue(generated.Item1, out var transport))
			{
				throw CreateGeneratedDelegateMismatchException();
			}

			if (!transport.IsCompatibleWith(selected.Abi))
			{
				throw CreateGeneratedDelegateMismatchException();
			}
		}
	}

	/// <summary>
	/// Validates every dependency edge of one node against the admitted local and external targets.
	/// </summary>
	private static void ValidateDependencies(MirScalarModulePlan plan, PreparedExecutableCompilation compilation,
		ImmutableDictionary<TypeIdentity, ImportedTarget> importedTargets, PreparedDependencyNode node)
	{
		foreach (var edge in node.Dependencies)
		{
			if (IsAdmittedGlobalStorageDependency(compilation, edge))
			{
				continue;
			}

			if (edge.Kind == PreparedDependencyKind.IndirectCall && edge.Resolution == PreparedDependencyResolution.Indirect)
			{
				continue;
			}

			if (edge.Kind is PreparedDependencyKind.NativeCall or PreparedDependencyKind.FunctionAddress)
			{
				if (plan.NativeTargets.ContainsKey(edge.Target))
				{
					if (edge.Resolution == PreparedDependencyResolution.ExternalDeclaration)
					{
						continue;
					}
				}
			}

			if (edge.Kind == PreparedDependencyKind.Call && edge.Resolution == PreparedDependencyResolution.ExternalDeclaration)
			{
				if (importedTargets.TryGetValue(edge.Target, out var imported))
				{
					if (MatchesImportedCall(node.Graph, edge, imported))
					{
						continue;
					}
				}
			}

			if (edge.Kind is not (PreparedDependencyKind.Call
				or PreparedDependencyKind.Destructor
				or PreparedDependencyKind.Constructor
				or PreparedDependencyKind.NativeCall
				or PreparedDependencyKind.FunctionAddress
				or PreparedDependencyKind.DelegateTarget
				or PreparedDependencyKind.GeneratedBody
				or PreparedDependencyKind.Iterator))
			{
				throw CreateInvalidDependencyException();
			}

			if (edge.Resolution != PreparedDependencyResolution.LocalMir)
			{
				throw CreateInvalidDependencyException();
			}

			if (!plan.ByCallable.TryGetValue(edge.Target, out var target))
			{
				throw CreateInvalidDependencyException();
			}

			if (!ReferenceEquals(target.Graph, edge.Body))
			{
				throw CreateInvalidDependencyException();
			}

			if (edge.Kind == PreparedDependencyKind.Call && target.Abi.Kind == AbiSignatureKind.Native)
			{
				throw CreateInvalidDependencyException();
			}
		}
	}

	/// <summary>
	/// Checks whether a global-storage dependency selects a defined or admitted foreign or package storage.
	/// </summary>
	private static bool IsAdmittedGlobalStorageDependency(PreparedExecutableCompilation compilation, PreparedDependency edge)
	{
		if (edge.Kind != PreparedDependencyKind.GlobalStorage)
		{
			return false;
		}

		if (edge.Resolution == PreparedDependencyResolution.GlobalDefinition)
		{
			return true;
		}

		if (edge.Resolution != PreparedDependencyResolution.GlobalDeclaration)
		{
			return false;
		}

		return compilation.VerifiedDemand.Globals.Any(global =>
			IsAdmittedExternalStorage(compilation, global) && global.Storage == edge.Storage);
	}

	/// <summary>
	/// Checks whether a global storage has an admitted foreign, SDK, or imported package boundary.
	/// </summary>
	private static bool IsAdmittedExternalStorage(PreparedExecutableCompilation compilation, PreparedGlobalStorage global)
	{
		if (global.SupportsForeignTransport)
		{
			return true;
		}

		if (SdkInterfaceReceipt.TryCaptureStorage(compilation, global, true, out _))
		{
			return true;
		}

		return global.SupportsImportedPackageStorage(compilation);
	}

	/// <summary>
	/// Checks whether a storage shape can be captured by scalar module admission.
	/// </summary>
	private static bool IsAdmittedCapturedShape(MirBody graph, TypeIdentity identity, HirStorageShape? shapeContract,
		HashSet<TypeIdentity> nativeObjectTypes)
	{
		var typeDescriptor = IsTypeDescriptorShape(shapeContract);
		var optionalDelegate = IsOptionalDelegateShape(graph, shapeContract);
		if (optionalDelegate || typeDescriptor)
		{
			return true;
		}

		if (nativeObjectTypes.Contains(identity))
		{
			return true;
		}

		if (shapeContract is HirFormatterShape
			or HirReferenceShape
			or HirSliceShape
			or HirRawPointerShape
			or HirRawUnionShape
			or HirDelegateShape
			or HirOptionShape { IsNpo: true }
			or HirResultShape)
		{
			return true;
		}

		if (HirCopyableCallValue.SupportsOrdinaryStorage(identity, graph.StorageShapes))
		{
			return true;
		}

		if (HirCopyableCallValue.SupportsReadonlyDescriptor(identity, graph.StorageShapes))
		{
			return true;
		}

		if (IsSupportedOwner(graph, identity))
		{
			return true;
		}

		return graph.DestructorOwner is { } destructorOwner && identity.Equals(destructorOwner);
	}

	/// <summary>
	/// Recognizes the two-field runtime type descriptor shape.
	/// </summary>
	private static bool IsTypeDescriptorShape(HirStorageShape? shape)
	{
		if (shape is not HirStructShape { Destructor: null } descriptor)
		{
			return false;
		}

		if (descriptor.Fields.Length != 2)
		{
			return false;
		}

		if (descriptor.Fields[0].Name != "id" || !descriptor.Fields[0].Type.Equals(TypeSymbol.UInt.Identity))
		{
			return false;
		}

		return descriptor.Fields[1].Name == "name" && descriptor.Fields[1].Type.Equals(TypeSymbol.String.Identity);
	}

	/// <summary>
	/// Recognizes an option wrapping a detached safe delegate shape.
	/// </summary>
	private static bool IsOptionalDelegateShape(MirBody graph, HirStorageShape? shape)
	{
		if (shape is not HirOptionShape { IsNpo: false } optional)
		{
			return false;
		}

		return graph.StorageShapes.GetValueOrDefault(optional.Payload) is HirDelegateShape { NativeAbi: null };
	}

	/// <summary>
	/// Checks whether a reference referent has an admitted attached, borrowed, or external representation.
	/// </summary>
	private static bool IsAcceptedReferenceReferent(MirBody graph, HirReferenceShape reference)
	{
		if (graph.StorageShapes.GetValueOrDefault(reference.Referent) is HirFormatterShape)
		{
			return true;
		}

		if (IsOptionalDelegateOption(
			graph.StorageShapes.GetValueOrDefault(reference.Referent),
			graph.StorageShapes))
		{
			return true;
		}

		if (HirCopyableCallValue.SupportsOrdinaryStorage(reference.Referent, graph.StorageShapes))
		{
			return true;
		}

		if (HirCopyableCallValue.SupportsReadonlyDescriptor(reference.Referent, graph.StorageShapes))
		{
			return true;
		}

		if (SupportsBorrowedNullableReference(graph, reference))
		{
			return true;
		}

		if (graph.StorageShapes.GetValueOrDefault(reference.Referent) is not HirArrayShape)
		{
			if (IsSupportedOwner(graph, reference.Referent))
			{
				return true;
			}
		}

		return graph.DestructorOwner is { } bodyOwner && reference.Referent.Equals(bodyOwner);
	}

	/// <summary>
	/// Creates the exception for an invalid scalar body with its checked reason label.
	/// </summary>
	private static InvalidOperationException CreateUnsupportedScalarBodyException(string name, string detail)
	{
		return new InvalidOperationException($"Unsupported scalar MIR body: {name} ({detail}).");
	}

	/// <summary>
	/// Creates the exception for an unsupported scalar storage transport instruction.
	/// </summary>
	private static InvalidOperationException CreateUnsupportedStorageTransportException(MirInstruction instruction)
	{
		return new InvalidOperationException($"Unsupported scalar MIR storage transport: {instruction.GetType().Name}.");
	}

	/// <summary>
	/// Creates the exception for a heap reservation whose descriptor disagrees with the authoritative layout.
	/// </summary>
	private static InvalidOperationException CreateInvalidHeapLayoutException(string name)
	{
		return new InvalidOperationException($"MIR heap reservation differs from the authoritative layout: {name}.");
	}

	/// <summary>
	/// Creates the exception for a native operation without a unique prepared target and ABI.
	/// </summary>
	private static InvalidOperationException CreateInvalidNativeTargetException()
	{
		return new InvalidOperationException("MIR native operation has no unique prepared target and ABI.");
	}

	/// <summary>
	/// Creates the exception for an imported callable without an authorized package or SDK interface.
	/// </summary>
	private static InvalidOperationException CreateUnauthorizedImportedInterfaceException()
	{
		return new InvalidOperationException("Imported callable has no authorized package or SDK interface.");
	}

	/// <summary>
	/// Creates the exception for an imported callable without a unique authorized detached interface.
	/// </summary>
	private static InvalidOperationException CreateInvalidImportedInterfaceException()
	{
		return new InvalidOperationException("Imported callable has no unique authorized detached interface.");
	}

	/// <summary>
	/// Creates the exception for a module with formatting sinks but no unique prepared sink carrier.
	/// </summary>
	private static InvalidOperationException CreateInvalidFormatterException()
	{
		return new InvalidOperationException("MIR formatting has no unique prepared sink carrier.");
	}

	/// <summary>
	/// Creates the exception for a generated callable whose body or ABI disagrees with its nominal delegate.
	/// </summary>
	private static InvalidOperationException CreateGeneratedDelegateMismatchException()
	{
		return new InvalidOperationException("Generated MIR callable does not match the nominal delegate ABI.");
	}

	/// <summary>
	/// Creates the exception for a dependency that does not select an admitted local body.
	/// </summary>
	private static InvalidOperationException CreateInvalidDependencyException()
	{
		return new InvalidOperationException("Scalar MIR dependency does not select an admitted local body.");
	}
}
